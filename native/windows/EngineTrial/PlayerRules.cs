// The stable player's rules (lib/features/player, lib/player/segment_skip_controller.dart),
// without any UI: titles, labels, volume steps, seeking while a key is held, and what to do
// inside a 片头 / 片尾. No WinUI here, so the Linux test runs them.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using uniffi.viora_engine;

namespace Viora.WinUI.EngineTrial;

internal enum SkipMode { Auto, Button, Off }

/// <summary>What the player does about 片头 / 前情 / 片尾 (settings → 片头片尾).</summary>
internal sealed record SkipModes(SkipMode Intro, SkipMode Recap, SkipMode Credits, bool FirstEpisodeException)
{
    public SegmentSession Session(MediaItem? item)
    {
        static SegmentMode Mode(SkipMode mode) => mode switch
        {
            SkipMode.Auto => SegmentMode.Auto, SkipMode.Button => SegmentMode.Button, _ => SegmentMode.Off,
        };
        return new SegmentSession(item, Mode(Intro), Mode(Recap), Mode(Credits), FirstEpisodeException);
    }
}

internal static class PlayerRules
{
    public static (int First, int End) VisibleCards(double offset, double width, double pitch, int count) =>
        (Math.Clamp((int)(offset / pitch) - 2, 0, count), Math.Clamp((int)((offset + width) / pitch) + 3, 0, count));

    // The controls and both subtitle lines share the bottom of the picture.
    // Reserve their union, including the text above the highest baseline.
    public static double CommentHeight(double controls, double baseline, double scale, int lines)
    {
        var bottom = 1 - controls;
        if (lines > 0) bottom = Math.Min(bottom, baseline / 100 - 0.05 * lines * scale - 0.025);
        return Math.Clamp(bottom, 0, 1);
    }

    /// <summary>The day a title came out, else its year's first; what says neither goes last.</summary>
    public static long Released(MediaItem item) => item.PremiereMs
        ?? (item.Year is > 0 and < 10_000 and { } year ? new DateTimeOffset(year, 1, 1, 0, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds() : long.MinValue);

    public static readonly double[] Rates = [0.5, 0.75, 1, 1.25, 1.5, 2, 3];
    public const double MaxVolume = 2;

    /// <summary>「剧名 第 2 季 第 3 集 - 集名」 or 「片名 (年份)」.</summary>
    public static string Title(MediaItem item)
    {
        if (item.Kind != ItemKind.Episode) return item.Year is { } y ? $"{item.Name} ({y})" : item.Name;
        var number = string.Join(" ", new[]
        {
            item.SeasonNumber is > 1 ? $"第 {item.SeasonNumber} 季" : "",
            item.EpisodeNumber is { } e ? $"第 {e} 集" : "",
        }.Where(s => s.Length > 0));
        return string.Join(" ", new[]
        {
            item.SeriesName ?? "", number,
            item.Name.Length > 0 && !item.Name.Contains('第') ? $"- {item.Name}" : "",
        }.Where(s => s.Length > 0));
    }

    /// <summary>An episode's card: its number, and its name unless that is just 「第 N 集」.</summary>
    public static string EpisodeLabel(MediaItem item)
    {
        var name = item.Name.Trim();
        return string.Join("  ", new[]
        {
            item.EpisodeNumber is { } e ? $"第 {e} 集" : "",
            Regex.IsMatch(name, @"^第\s*\d+\s*[集话話]$") ? "" : name,
        }.Where(s => s.Length > 0));
    }

    private static string EpisodeNumber(MediaItem episode, MediaItem? current)
    {
        var season = episode.SeasonNumber ?? 1;
        return string.Join(" ", new[]
        {
            current is not null && (current.SeasonNumber ?? 1) != season ? SeasonLabel(season) : "",
            episode.EpisodeNumber is { } e ? $"第 {e} 集" : "",
        }.Where(s => s.Length > 0));
    }

    public static string EpisodeShort(MediaItem episode, MediaItem? current) =>
        episode.EpisodeNumber is null ? "下一集" : EpisodeNumber(episode, current);

    /// <summary>
    /// The notice while the player moves to another episode: 「即将播放 第 3 集 · 集名」, with its
    /// season when that changes (「第 2 季 第 1 集」, 「特别篇 第 1 集」).
    /// </summary>
    public static string Switching(MediaItem episode, MediaItem? current)
    {
        var name = episode.Name.Trim();
        var plain = Regex.IsMatch(name, @"^第\s*\d+\s*[集话話]$");
        var number = EpisodeNumber(episode, current);
        var label = string.Join(" · ", new[] { number, plain && number.Length > 0 ? "" : name }.Where(s => s.Length > 0));
        return label.Length > 0 ? $"即将播放 {label}" : "正在打开视频…";
    }

    public static string SeasonLabel(int season) => season == 0 ? "特别篇" : $"第 {season} 季";

    /// <summary>In order, 特别篇 last.</summary>
    public static int[] Seasons(IEnumerable<MediaItem> episodes) =>
        episodes.Select(e => e.SeasonNumber ?? 1).Distinct().OrderBy(s => s == 0 ? int.MaxValue : s).ToArray();

    /// <summary>The episode <paramref name="step"/> places on in season order (特别篇 are only followed by 特别篇).</summary>
    public static MediaItem? Neighbour(IReadOnlyList<MediaItem> episodes, string currentId, int step)
    {
        var current = episodes.FirstOrDefault(e => e.Id == currentId);
        if (current is null) return null;
        var special = current.SeasonNumber == 0;
        var order = episodes.Where(e => (e.SeasonNumber == 0) == special)
            .OrderBy(e => e.SeasonNumber ?? 1).ThenBy(e => e.EpisodeNumber ?? int.MaxValue).ToList();
        var at = order.FindIndex(e => e.Id == currentId) + step;
        return at >= 0 && at < order.Count ? order[at] : null;
    }

    public static MediaStream? Video(MediaSource source) => source.Streams.FirstOrDefault(s => s.Kind == StreamKind.Video);

    // A fresh PlaybackInfo may no longer include the automatically chosen version.
    // Recheck the item too: a local file ID can be reused after a server rescan.
    public static string? Replacement(MediaItem previous, MediaSource cut, MediaItem fresh,
        IReadOnlyList<PlayerSource> choices, SourceOrder order)
    {
        if (previous.Id != fresh.Id || previous.Kind != fresh.Kind) return null;
        var episode = previous.Kind == ItemKind.Episode;
        if (episode && (previous.SeasonNumber is null || fresh.SeasonNumber != previous.SeasonNumber ||
                string.IsNullOrEmpty(previous.SeriesId) || previous.SeriesId != fresh.SeriesId)) return null;
        if (!VioraEngineMethods.SamePlaybackItem(previous, fresh, episode)) return null;
        var before = cut.RuntimeMs is > 0 ? cut.RuntimeMs : previous.RuntimeMs;
        if (before is not > 0) return null;
        var eligible = choices.Where(o => o.Source.ItemId == previous.Id && o.Source.Id != cut.Id &&
            (o.Source.RuntimeMs is > 0 ? o.Source.RuntimeMs : fresh.RuntimeMs) is > 0 and var after &&
            VioraEngineMethods.CompatibleResume(0, before, after)).ToArray();
        return EpisodeSourceId(cut, eligible, order) ?? Rank(eligible, null, order).FirstOrDefault()?.Source.Id;
    }

    // Metadata preferences use the same ranking as the panel, even if a
    // different cut has the previous codec. Otherwise preserve the last
    // edition's resolution and dynamic range, breaking ties by panel order.
    public static string? EpisodeSourceId(MediaSource? previous, IReadOnlyList<PlayerSource> choices, SourceOrder order)
    {
        if (choices.Count < 2) return null;
        var ranked = Rank(choices, null, order);
        if (order is SourceOrder.Subtitle or SourceOrder.Bilingual or SourceOrder.Hdr or SourceOrder.Bitrate)
            return ranked[0].Source.Id;
        if (previous is null || Video(previous) is not { Width: > 0 } video) return null;
        var resolution = Resolution(previous);
        MediaSource? best = null;
        foreach (var option in ranked)
        {
            var source = option.Source;
            if (Video(source) is not { } candidate || candidate.Range != video.Range || Resolution(source) != resolution) continue;
            best ??= source;
            if (string.Equals(video.Codec, candidate.Codec, StringComparison.OrdinalIgnoreCase)) return source.Id;
        }
        return best?.Id;
    }

    public static string Resolution(MediaSource source)
    {
        if (Video(source) is not { Width: { } w } video) return "未知";
        var h = video.Height ?? 0;
        return w >= 3200 || h >= 1800 ? "4K" : w >= 1800 || h >= 1000 ? "1080P" : w >= 1200 || h >= 700 ? "720P" : "SD";
    }

    /// <summary>The panel's groups.</summary>
    public static string ResolutionGroup(MediaSource source) => Resolution(source) is var r and ("4K" or "1080P") ? r : "其他";

    public static string Range(MediaSource source) => (Video(source)?.Range ?? VideoRange.Sdr) switch
    {
        VideoRange.Hdr10 => "HDR10", VideoRange.Hdr10Plus => "HDR10+", VideoRange.Hlg => "HLG",
        VideoRange.DolbyVision => "杜比视界", _ => "SDR",
    };

    public static string Rate(double rate) => rate.ToString("0.##", CultureInfo.InvariantCulture);

    /// <summary>
    /// Whether a hand-picked version can start at this time: before its end, with
    /// room to watch. An unknown length can only be found out by playing.
    /// </summary>
    public static bool FitsIn(long positionMs, long? runtimeMs) =>
        positionMs == 0 || positionMs > 0 && (runtimeMs is not > 0 || positionMs < runtimeMs.Value - 30_000);

    /// <summary>1:02:03 or 02:03.</summary>
    public static string Clock(double seconds)
    {
        if (!double.IsFinite(seconds) || seconds < 0 || seconds >= TimeSpan.MaxValue.TotalSeconds) return "00:00";
        var t = TimeSpan.FromSeconds(seconds);
        return t.TotalHours >= 1 ? $"{(int)t.TotalHours}:{t.Minutes:00}:{t.Seconds:00}" : $"{t.Minutes:00}:{t.Seconds:00}";
    }

    /// <summary>「1 小时 05 分」 or 「48 分钟」.</summary>
    public static string Duration(long ms)
    {
        var minutes = ms / 60000;
        return minutes >= 60 ? $"{minutes / 60} 小时 {minutes % 60:00} 分" : $"{minutes} 分钟";
    }

    /// <summary>Under a poster: 「2020 · ★ 7.8 · 3 季」.</summary>
    public static string PosterLine(MediaItem item) => string.Join(" · ", new[]
    {
        item.Year is { } y ? $"{y}" : "",
        item.CommunityRating is > 0 and var r ? "★ " + r.ToString("0.0", CultureInfo.InvariantCulture) : "",
        item.Kind == ItemKind.Series && item.ChildCount is { } n ? $"{n} 季" : "",
    }.Where(s => s.Length > 0));

    public static string PosterLine(TmdbCard card) => string.Join(" · ", new[]
    {
        card.Year is { } y ? $"{y}" : "",
        card.Rating is { } r ? "★ " + r.ToString("0.0", CultureInfo.InvariantCulture) : "",
        card.Year is null && card.Rating is null ? card.IsTv ? "剧集" : "电影" : "",
    }.Where(s => s.Length > 0));

    /// <summary>One card a series in 继续观看: its newest.</summary>
    public static IReadOnlyList<MediaItem> OncePerTitle(IEnumerable<MediaItem> items) =>
        items.DistinctBy(item => TitleKey(null, item)).ToList();

    public static IReadOnlyList<ServerItem> OncePerTitle(IEnumerable<ServerItem> items, int limit = int.MaxValue) =>
        items.DistinctBy(i => TitleKey(i.ServerId, i.Item)).Take(limit).ToList();

    // A series ID is local to a server. Episodes without either series field
    // are distinct items, not a single nameless series.
    private static (ItemKind, string?, string, string, int?) TitleKey(string? server, MediaItem item)
    {
        if (item.Kind == ItemKind.Episode)
        {
            if (!string.IsNullOrWhiteSpace(item.SeriesId)) return (item.Kind, server, "series", item.SeriesId, null);
        }
        else
        {
            if (!string.IsNullOrWhiteSpace(item.TmdbId)) return (item.Kind, null, "tmdb", item.TmdbId, null);
            if (!string.IsNullOrWhiteSpace(item.Name)) return (item.Kind, null, "name", item.Name, item.Year);
        }
        return (item.Kind, server, "item", item.Id, null);
    }

    /// <summary>Where a series goes on: the last episode begun, or the one after the last one finished. Null when nothing was watched.</summary>
    public static MediaItem? StartEpisode(IReadOnlyList<MediaItem> episodes)
    {
        static (int Season, int Episode) Number(MediaItem e) => (e.SeasonNumber ?? 1, e.EpisodeNumber!.Value);
        var regular = episodes.Where(e => (e.SeasonNumber ?? 1) > 0 && e.EpisodeNumber is not null);
        var last = regular.Where(e => e.UserData is { } d && (d.Played || d.PositionMs > 0))
            .MaxBy(e => (e.UserData!.LastPlayedMs ?? 0, Number(e)));
        if (last?.UserData?.Played != true) return last;
        // Copies from multiple servers can share an episode number or reuse a local ID.
        var current = Number(last);
        return regular.Where(e => Number(e).CompareTo(current) > 0).MinBy(Number) ?? last;
    }

    /// <summary>TMDB's episodes of a season and the server's own on top (aired ahead, or not on TMDB yet).</summary>
    public static IReadOnlyList<TmdbEpisode> SeasonEpisodes(IEnumerable<TmdbEpisode> listed, IEnumerable<MediaItem> library, int season)
    {
        var all = new SortedDictionary<int, TmdbEpisode>();
        foreach (var e in listed.Where(e => e.Season == season)) all[e.Number] = e;
        foreach (var item in library.Where(i => (i.SeasonNumber ?? 1) == season && i.EpisodeNumber is not null))
            all.TryAdd(item.EpisodeNumber!.Value, new TmdbEpisode(season, item.EpisodeNumber!.Value, item.Name, item.Overview ?? "", null, null,
                item.RuntimeMs is { } ms ? (int)(ms / 60000) : null));
        return all.Values.ToList();
    }

    /// <summary>Seasons in order, 特别篇 last; one only a server has keeps its number as its name.</summary>
    public static IReadOnlyList<(int Number, string Name)> SeasonList(IEnumerable<TmdbSeason> listed, IEnumerable<MediaItem> library)
    {
        var all = new Dictionary<int, string>();
        foreach (var s in listed) all.TryAdd(s.Number, s.Name.Length > 0 ? s.Name : SeasonLabel(s.Number));
        foreach (var n in library.Select(e => e.SeasonNumber ?? 1).Distinct()) all.TryAdd(n, SeasonLabel(n));
        return all.OrderBy(s => s.Key == 0 ? int.MaxValue : s.Key).Select(s => (s.Key, s.Value)).ToList();
    }

    private static bool[] SubtitlePreferences(IEnumerable<MediaSource> sources, SourceOrder order) =>
        VioraEngineMethods.PreferredSubtitleSources(sources.Select(source => new SubtitleSourceHints(
            source.Streams.Where(s => s.Kind == StreamKind.Subtitle)
                .Select(s => new SubtitleHint(s.Language, s.Title, s.IsExternal)).ToArray())).ToArray(),
            order == SourceOrder.Bilingual);

    internal static long Preference(MediaSource source, SourceOrder order, bool? subtitleMatch = null) => order switch
    {
        SourceOrder.Bitrate => Math.Max(0, source.Bitrate ?? 0),
        SourceOrder.Hdr => Range(source) != "SDR" ? 1 : 0,
        SourceOrder.Subtitle or SourceOrder.Bilingual => (subtitleMatch ?? SubtitlePreferences([source], order)[0]) ? 1 : 0,
        _ => 0,
    };

    /// <summary>
    /// 指定服务器优先于该作品的上次选择，再按资源偏好排序。
    /// 画质: resolution, line speed, bitrate, with the server being browsed first; 速度: line speed first; 指定服务器: that one first.
    /// Lines within 80 ms of the fastest remaining measurement share a band.
    /// </summary>
    public static IReadOnlyList<PlayerSource> Rank(IEnumerable<PlayerSource> options, string? home, SourceOrder order = SourceOrder.Quality,
        string? pinned = null, string? remembered = null, Func<string, int?>? latency = null)
    {
        if (!Enum.IsDefined(order)) throw new ArgumentOutOfRangeException(nameof(order), order, "未知的资源排序方式");
        var first = remembered ?? (order == SourceOrder.Quality ? home : null);
        // Match native/core/src/sources.rs. Pairwise "within 80 ms" is not
        // transitive, so network arrival order used to change the selected source.
        var unique = options.DistinctBy(o => (o.ServerId, o.Item.Id, o.Source.Id));
        bool[]? matches = null;
        if (order is SourceOrder.Subtitle or SourceOrder.Bilingual)
        {
            unique = unique.ToArray();
            matches = SubtitlePreferences(unique.Select(o => o.Source), order);
        }
        var rows = unique.Select((o, index) =>
        {
            var quality = Resolution(o.Source) switch { "4K" => 3, "1080P" => 2, "720P" => 1, _ => 0 };
            var priority = (order == SourceOrder.Server && o.ServerId == pinned, o.ServerId == first,
                Preference(o.Source, order, matches?[index]), order == SourceOrder.Speed ? 0 : quality);
            long ms = latency?.Invoke(o.ServerId) is >= 0 and int measured ? measured : long.MaxValue;
            return (Source: o, Priority: priority, Ms: ms, Quality: quality);
        }).ToArray();
        rows.AsSpan().Sort(static (a, b) =>
            b.Priority.CompareTo(a.Priority) is var order and not 0 ? order : a.Ms.CompareTo(b.Ms));
        for (int start = 0, end; start < rows.Length; start = end)
        {
            var anchor = rows[start];
            end = start + 1;
            while (end < rows.Length && rows[end].Priority == anchor.Priority && rows[end].Ms - anchor.Ms <= 80) end++;
            rows.AsSpan(start, end - start).Sort(static (a, b) =>
            {
                if (b.Quality.CompareTo(a.Quality) is var size and not 0) return size;
                var x = a.Source;
                var y = b.Source;
                if ((y.Source.Bitrate ?? 0).CompareTo(x.Source.Bitrate ?? 0) is var rate and not 0) return rate;
                if (string.CompareOrdinal(x.ServerId, y.ServerId) is var server and not 0) return server;
                if (string.CompareOrdinal(x.Item.Id, y.Item.Id) is var item and not 0) return item;
                return string.CompareOrdinal(x.Source.Id, y.Source.Id);
            });
        }
        return Array.ConvertAll(rows, static row => row.Source);
    }

    /// <summary>「S1E3」.</summary>
    public static string? EpisodeCode(MediaItem item) =>
        item is { Kind: ItemKind.Episode, EpisodeNumber: { } number } ? $"S{item.SeasonNumber ?? 1}E{number}" : null;

    public static bool Chinese(string? text) => text?.Any(c => c is >= '\u4e00' and <= '\u9fff') == true;

    // Timestamps from a server or a restored library may use another unit.
    public static DateTimeOffset? TimeOf(long? ms) =>
        ms is long value && value >= DateTimeOffset.MinValue.ToUnixTimeMilliseconds() && value <= DateTimeOffset.MaxValue.ToUnixTimeMilliseconds()
            ? DateTimeOffset.FromUnixTimeMilliseconds(value) : null;

    /// <summary>「5 小时前」 on a card.</summary>
    public static string Ago(long? ms, DateTimeOffset now)
    {
        if (ms is not > 0 || TimeOf(ms) is not { } utc) return "";
        var span = now - utc;
        if (span.TotalDays >= 30)
        {
            var at = utc.ToOffset(now.Offset);
            return at.Year == now.Year ? $"{at.Month} 月 {at.Day} 日" : $"{at.Year} 年 {at.Month} 月";
        }
        return span.TotalMinutes < 1 ? "刚刚" : span.TotalHours < 1 ? $"{(int)span.TotalMinutes} 分钟前" : span.TotalDays < 1 ? $"{(int)span.TotalHours} 小时前"
            : $"{(int)span.TotalDays} 天前";
    }

    /// <summary>As 下载 counts: down to KB.</summary>
    public static string FileSize(long bytes) => bytes < 1L << 20 ? $"{bytes / 1024.0:0} KB" : bytes >= 1L << 30 ? Size(bytes)
        : (bytes / (double)(1 << 20)).ToString("0.0", CultureInfo.InvariantCulture) + " MB";

    public static string Size(long bytes) => bytes >= 1L << 30
        ? (bytes / (double)(1L << 30)).ToString("0.00", CultureInfo.InvariantCulture) + " GB" : $"{Math.Round(bytes / (double)(1 << 20))} MB";

    public static string Bitrate(long bps) => (bps / 1e6).ToString(bps >= 10_000_000 ? "0.0" : "0.00", CultureInfo.InvariantCulture) + " Mbps";

    public static string Fps(double f) => f.ToString(f % 1 == 0 ? "0" : "0.000", CultureInfo.InvariantCulture) + " fps";

    public static string Channels(int c) => c >= 6 ? $"{c - 1}.1" : $"{c}.0";

    public static string Language(string? code) => code?.ToLowerInvariant() switch
    {
        null => "", "chi" or "zho" or "zh" => "中文", "chs" => "简体中文", "cht" => "繁体中文", "eng" or "en" => "英语", "jpn" or "ja" => "日语",
        "kor" or "ko" => "韩语", "fre" or "fra" => "法语", "ger" or "deu" => "德语", "spa" => "西班牙语", "ita" => "意大利语", "rus" => "俄语",
        "tha" => "泰语", "und" => "未知", _ => code!,
    };

    /// <summary>「HEVC · 10bit · 23.976 fps · TRUEHD 7.1」.</summary>
    public static string Specs(MediaSource source)
    {
        var v = Video(source);
        var a = source.Streams.Where(s => s.Kind == StreamKind.Audio).OrderByDescending(s => s.IsDefault).FirstOrDefault();
        return string.Join(" · ", new[]
        {
            // Servers that could not read the file send 0 for what they don't know.
            v?.Codec?.ToUpperInvariant() ?? "", v?.BitDepth is > 0 and var d ? $"{d}bit" : "", v?.FrameRate is > 0 and var f ? Fps(f) : "",
            a is null ? "" : $"{a.Codec?.ToUpperInvariant()} {(a.Channels is > 0 and var c ? Channels(c) : "")}".Trim(),
        }.Where(s => s.Length > 0));
    }

    public static string Speed(double bytesPerSecond) => bytesPerSecond >= 1 << 20
        ? (bytesPerSecond / (1 << 20)).ToString("0.0", CultureInfo.InvariantCulture) + " MB/s"
        : $"{Math.Round(bytesPerSecond / 1024)} KB/s";

    /// <summary>
    /// Players download in bursts: a full buffer stops and shows speed 0, which is not a lost
    /// connection. So with 5 s or more ahead, 0 reads 「已缓冲 …」.
    /// </summary>
    public static string? DownloadStatus(double? bytesPerSecond, double aheadSeconds)
    {
        if (bytesPerSecond is not { } speed) return null;
        if (speed > 0 || aheadSeconds < 5) return Speed(Math.Max(0, speed));
        int m = (int)aheadSeconds / 60, s = (int)aheadSeconds % 60;
        return "已缓冲 " + (m > 0 ? s == 0 ? $"{m} 分" : $"{m} 分 {s} 秒" : $"{s} 秒");
    }

    /// <summary>Past 100% is a boost: coming from below stops at 100% first, and a held key never goes past it.</summary>
    public static double Volume(double now, double wanted, bool held)
    {
        var v = Math.Clamp(Math.Round(wanted * 100), 0, MaxVolume * 100) / 100;
        return v > 1 && (now < 1 || held && now <= 1) ? 1 : v;
    }

    /// <summary>A held arrow key speeds up: about 1, 4, then 16 minutes a second, whatever the key repeat rate.</summary>
    public static double HoldSeconds(TimeSpan held, TimeSpan sinceLast)
    {
        var speed = held < TimeSpan.FromSeconds(1.5) ? 60 : held < TimeSpan.FromSeconds(4) ? 240 : 960;
        return Math.Clamp(speed * Math.Clamp(sinceLast.TotalMilliseconds, 0, 250), 1000, 60000) / 1000;
    }

    public static double StepRate(double rate, int direction)
    {
        var at = Array.FindIndex(Rates, r => r >= rate - 0.001);
        return Rates[Math.Clamp((at < 0 ? Rates.Length - 1 : at) + direction, 0, Rates.Length - 1)];
    }

    /// <summary>「推后 1.5 秒」 / 「提前 0.3 秒」 / 「不偏移」.</summary>
    public static string Shift(double seconds, string later, string earlier) => Math.Abs(seconds) < 0.05
        ? "不偏移"
        : $"{(seconds > 0 ? later : earlier)} {Math.Abs(seconds).ToString("0.0", CultureInfo.InvariantCulture)} 秒";

    public static string AudioDelay(double seconds)
    {
        var ms = (int)Math.Round(seconds * 1000);
        return ms == 0 ? "不偏移" : $"声音{(ms > 0 ? "推后" : "提前")} {Math.Abs(ms)} 毫秒";
    }

    public static string SubtitleLift(int position) => Math.Clamp(100 - position, 0, 60) is > 0 and var lift ? $"上移 {lift}%" : "默认";

    // Keep the prediction inside the three-minute PlaybackInfo lifetime,
    // allowing for playback speed and a jump at the start of the credits.
    public static (bool Warm, long NeedMs) NextPreload(double position, double duration, double? credits, bool warmed, bool checkDue, double rate = 1)
    {
        if (!double.IsFinite(duration) || !double.IsFinite(position) || duration <= 0 || position < 0) return default;
        if (!double.IsFinite(rate) || rate <= 0) rate = 1;
        var remaining = (duration - position) / rate;
        var toCredits = credits is > 0 && credits < duration ? (credits.Value - position) / rate : double.PositiveInfinity;
        var warm = !warmed && (position >= duration * 0.85 && remaining <= 120 || toCredits <= 60);
        if (!warm && (!checkDue || remaining > 90 && toCredits > 0)) return default;
        // Don't evict a ready prefix at precisely the moment the player skips
        // long credits. If the viewer stays, normal checks resume afterwards.
        var need = toCredits is <= 0 and > -15 ? 0 : Math.Clamp(remaining, 0, warm ? 120 : 90);
        return (warm, (long)(need * 1000) + 30_000);
    }

    public static string SegmentName(SegmentType kind) => kind switch
    {
        SegmentType.Intro => "片头", SegmentType.Recap => "前情提要", SegmentType.Credits => "片尾", _ => "预告",
    };

    public static string ProviderName(string provider) => provider switch
    {
        "manual" => "手动标记", "server" => "媒体服务器", "chapters" => "章节名", "theintrodb" => "TheIntroDB",
        "introdb" => "IntroDB", "publicmetadb" => "PublicMetaDB", _ => provider,
    };
}

/// <summary>片头 / 片尾 marked by hand; one mark serves a whole season (times from the start, the credits from the end).</summary>
internal sealed record ManualMark(long? IntroStartMs = null, long? IntroEndMs = null, long? CreditsFromEndMs = null)
{
    public bool IsEmpty => IntroEndMs is null && CreditsFromEndMs is null;

    public IReadOnlyList<SkipSegment> For(long durationMs)
    {
        var list = new List<SkipSegment>();
        if (IntroEndMs is { } end && end > 0 && end < durationMs)
            list.Add(new SkipSegment(SegmentType.Intro, IntroStartMs is { } start && start >= 0 && start < end ? start : 0, end, "manual", 1));
        if (CreditsFromEndMs is { } fromEnd && fromEnd > 0 && fromEnd < durationMs && (IntroEndMs is null || durationMs - fromEnd > IntroEndMs))
            list.Add(new SkipSegment(SegmentType.Credits, durationMs - fromEnd, durationMs, "manual", 1));
        return list;
    }

    /// <summary>Marks replace what the sources found of the same kind.</summary>
    public IReadOnlyList<SkipSegment> Over(IReadOnlyList<SkipSegment> found, long durationMs)
    {
        var mine = For(durationMs);
        return found.Where(s => mine.All(m => m.Kind != s.Kind)).Concat(mine).OrderBy(s => s.StartMs).ToList();
    }
}
