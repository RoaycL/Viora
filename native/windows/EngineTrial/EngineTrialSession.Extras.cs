// More of what the player page asks its server for: pictures for the timeline, chapters, and
// subtitles (the server's own plugins next to OpenSubtitles and 射手网). No WinUI here.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using uniffi.viora_engine;

namespace Viora.WinUI.EngineTrial;

/// <summary>One subtitle a search found. <see cref="Fetch"/> gives a file or an address the player can open;
/// null when the server has it but doesn't list it yet.</summary>
internal sealed record FoundSubtitle(string Label, Func<string, Task<string?>> Fetch);

internal sealed record FoundSubtitles(IReadOnlyList<FoundSubtitle> Found, IReadOnlyList<string> Errors, bool Denied);

internal sealed partial class EngineTrialSession
{
    private const int SubtitlesPerSource = 30;

    /// <summary>The timeline's pictures for one version; null when its server made none.</summary>
    public async Task<Previews?> PreviewsOf(TrialPlayback playback) =>
        PlaybackAccount(playback) is { } account ? await account.Previews(playback.Item.Id, playback.Source.Id) : null;

    /// <summary>The chapters its server knows; empty when fewer than two.</summary>
    public async Task<Chapter[]> ChaptersOf(TrialPlayback playback) =>
        PlaybackAccount(playback) is { } account ? await account.Chapters(playback.Item.Id) : [];

    /// <summary>The server's subtitle plugins and the online sources, asked at once; the server's come first.</summary>
    public async Task<FoundSubtitles> FindSubtitles(TrialPlayback playback, SubtitleLanguage language)
    {
        var account = playback.Offline ? null : Owner(playback);
        var denied = false;
        async Task<RemoteSubtitle[]> Server()
        {
            if (account is null) return [];
            try { return await account.SearchSubtitles(playback.Item.Id, language == SubtitleLanguage.Chinese ? "chi" : "eng"); }
            // No plugin there, or this account may not: only said when nothing else is found.
            catch (EngineException.AuthRejected) { denied = true; return []; }
            catch (EngineException e) { System.Diagnostics.Debug.WriteLine($"server subtitles: {e.GetType().Name}"); return []; }
        }
        var asked = Server();
        SubtitleSearchResult online;
        try { online = await OnlineSubtitles(playback, language); }
        finally { await asked; }

        static string Line(params string?[] parts) => string.Join(" · ", parts.Where(p => !string.IsNullOrEmpty(p)));
        static string? Times(long? n) => n is { } count ? $"{count} 次下载" : null;
        var found = (await asked).Take(SubtitlesPerSource).Select(r => new FoundSubtitle(
                Line(r.Name, r.Provider.Length == 0 ? "服务器" : $"服务器 · {r.Provider}", r.Format?.ToUpperInvariant(), Times(r.Downloads)),
                _ => FromServer(playback, r.Id)))
            .Concat(online.Subtitles.Select(o => new FoundSubtitle(
                Line(o.Name, o.Provider, o.Language, o.Format?.ToUpperInvariant(), Times(o.Downloads)),
                async dir => await DownloadSubtitle(o, dir))));
        return new FoundSubtitles(found.ToList(), online.Errors, denied);
    }

    /// <summary>The server fetches it and keeps it next to the video, then it plays like its other subtitles.</summary>
    private async Task<string?> FromServer(TrialPlayback playback, string id)
    {
        var account = Owner(playback);
        var source = playback.Source;
        if (await account.FetchSubtitle(source, id) is not { } stream || await account.SubtitleRequest(source, stream) is not { } sub) return null;
        return await playback.Session!.Address(sub.Url, sub.Headers.ToDictionary(h => h.Name, h => h.Value));
    }
}
