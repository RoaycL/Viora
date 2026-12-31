using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace Viora.WinUI.Mpv;

/// <summary>One track as mpv lists it (track-list/N/...).</summary>
internal sealed record MpvTrack(long Id, string Type, string? Title, string? Language, string? Codec, bool Selected, bool External, int? Channels,
    string? Layout = null, bool Commentary = false, bool Descriptive = false)
{
    /// <summary>Only text can be a second subtitle; PGS, VobSub and DVB are pictures.</summary>
    public bool IsText => Codec is not ("hdmv_pgs_subtitle" or "dvd_subtitle" or "dvb_subtitle" or "xsub");

    public string Label
    {
        get
        {
            var parts = new List<string>();
            if (!string.IsNullOrWhiteSpace(Title)) parts.Add(Title!.Trim());
            if (!string.IsNullOrWhiteSpace(Language) && Language != "und") parts.Add(Language!);
            if (!string.IsNullOrWhiteSpace(Codec)) parts.Add(Codec!.ToUpperInvariant());
            if (Channels is > 0 and var ch) parts.Add(ch switch { 1 => "单声道", 2 => "立体声", 6 => "5.1", 8 => "7.1", _ => $"{ch} 声道" });
            if (External) parts.Add("外挂");
            return parts.Count == 0 ? $"轨道 {Id}" : string.Join(" · ", parts);
        }
    }
}

/// <summary>mpv does not permit the same track in both slots. Release it before moving it.</summary>
internal readonly record struct SubtitlePair(long? Main, long? Second)
{
    public bool Apply(Func<SubtitlePair> read, Func<string, string, bool> set)
    {
        var before = read();
        if (Main is not null && Main == Second) return false;
        if (Change(before, this) && read() == this) return true;
        Change(read(), before);
        return false;

        bool Change(SubtitlePair current, SubtitlePair to)
        {
            static string Value(long? id) => id?.ToString(CultureInfo.InvariantCulture) ?? "no";
            if (current.Second is not null && current.Second == to.Main)
            {
                if (!set("secondary-sid", "no")) return false;
                current = current with { Second = null };
            }
            if (current.Main != to.Main && !set("sid", Value(to.Main))) return false;
            return current.Second == to.Second || set("secondary-sid", Value(to.Second));
        }
    }
}

/// <summary>Remember the viewer's intent within a series. IDs are only valid in the current file.</summary>
internal sealed class SubtitleSession
{
    private enum AudioRole { Main, Commentary, Description }

    private static AudioRole Role(MpvTrack track)
    {
        var title = track.Title?.Trim().ToLowerInvariant() ?? "";
        if (track.Commentary || title.Contains("commentary") || title.Contains("评论") || title.Contains("評論") ||
            title.Contains("导演解说") || title.Contains("導演解說") || title.Contains("コメンタリー")) return AudioRole.Commentary;
        if (track.Descriptive || title is "ad" or "dvs" || title.Contains("audio description") || title.Contains("descriptive") ||
            title.Contains("described") || title.Contains("视障") || title.Contains("視障") || title.Contains("口述影像") ||
            title.Contains("无障碍") || title.Contains("無障礙")) return AudioRole.Description;
        return AudioRole.Main;
    }

    private sealed record Choice(string? Language, string? Title, bool External, AudioRole RoleHint, int? Channels, string? Layout)
    {
        private static string? LanguageOf(MpvTrack track) =>
            track.Language?.Trim().ToLowerInvariant().Replace('_', '-') switch
            {
                "chi" or "zho" or "cmn" or "zh" or "zh-cn" or "zh-sg" or "zh-hans" or "chs" or "zhs" => "zh",
                "zh-hk" or "zh-tw" or "zh-hant" or "cht" or "zht" => "zh-hant",
                "eng" or "en-us" or "en-gb" => "en",
                "jpn" => "ja",
                "kor" => "ko",
                "" or "und" => null,
                var code => code,
            };

        public static Choice? Of(MpvTrack? track) => track is null ? null :
            new(LanguageOf(track), track.Title?.Trim(), track.External, Role(track), track.Channels, track.Layout);

        public long? Find(IReadOnlyList<MpvTrack> tracks, bool secondary, long? exclude = null, string type = "sub")
        {
            long? match = null;
            int best = 0;
            foreach (var track in tracks)
            {
                if (track.Type != type || secondary && !track.IsText || track.Id == exclude) continue;
                if (type == "audio" && Role(track) != RoleHint) continue;
                bool title = !string.IsNullOrWhiteSpace(Title) &&
                    string.Equals(track.Title?.Trim(), Title, StringComparison.OrdinalIgnoreCase);
                if (Language is null ? !title : LanguageOf(track) != Language) continue;
                int score = 1 + (title ? 2 : 0) + (track.External == External ? 1 : 0);
                if (type == "audio")
                {
                    if (Channels is > 0 && track.Channels == Channels) score += 4;
                    if (!string.IsNullOrEmpty(Layout) && track.Layout == Layout) score += 8;
                }
                if (score > best) (match, best) = (track.Id, score);
            }
            return match;
        }
    }

    private (string Server, object? Account, string Title)? _scope;
    private Choice? _main, _second, _audio;
    public void RememberAudio(MpvTrack audio) => _audio = Choice.Of(audio);
    public long? AudioFor(IReadOnlyList<MpvTrack> tracks) => _audio?.Find(tracks, false, type: "audio");
    public bool HasAudioChoice => _audio is not null;
    private bool _remember;
    public bool PickedHere { get; private set; }

    public void BeginFile((string Server, object? Account, string Title)? scope, bool verifiedNext = false)
    {
        PickedHere = false;
        if (scope is null || !Equals(_scope, scope))
        {
            // Only an explicit "all off" can follow a confirmed episode on another library.
            _remember = verifiedNext && _remember && _main is null && _second is null &&
                _scope is { } previous && scope is { } next && previous.Server != next.Server;
            _main = _second = _audio = null;
        }
        _scope = scope;
    }

    public void Remember(MpvTrack? main, MpvTrack? second)
    {
        PickedHere = _remember = true;
        _main = Choice.Of(main);
        _second = Choice.Of(second);
    }

    // Late sub-add replies must not trigger an automatic switch, even after the import timed out.
    public void ImportStarted() => PickedHere = true;

    // An external track can arrive later. Keep re-evaluating until a manual selection on this file.
    public SubtitlePair Restore(IReadOnlyList<MpvTrack> tracks, SubtitlePair current, long? defaultId)
    {
        if (PickedHere) return current;
        if (!_remember) return new(defaultId, current.Second == defaultId ? null : current.Second);
        var main = _main is null ? null : _main.Find(tracks, false) ?? defaultId;
        return new(main, _second?.Find(tracks, true, main));
    }
}
