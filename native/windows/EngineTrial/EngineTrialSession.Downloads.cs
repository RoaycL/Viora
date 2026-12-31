using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using uniffi.viora_engine;

namespace Viora.WinUI.EngineTrial;

internal sealed record EpisodeDownload(MediaItem Item, PlayerSource? Source, DownloadState? Existing)
{
    public bool Available => Source is not null && Existing is null;
    public bool Preselected(int? from) => Available && (from is null ? Item.UserData?.Played != true : Item.EpisodeNumber >= from);

    public string Label => $"{PlayerRules.EpisodeCode(Item)}  {Item.Name}  ·  " + (Existing switch
    {
        DownloadState.Done => "已下载",
        DownloadState.Failed => "下载失败，可在下载页重试",
        DownloadState.Paused => "已暂停",
        not null => "已在下载队列",
        _ when Source is null => "片源暂不可用",
        _ => PlayerRules.Resolution(Source.Source) + " · " +
            (Source.Source.Size is > 0 and var size ? PlayerRules.FileSize(size) : "大小未知"),
    }) + (Item.UserData?.Played == true ? "  ·  已看" : "");
}

internal sealed record SeasonDownload(EpisodeDownload[] Rows, long? Free)
{
    public static SeasonDownload Preview(PlayerSource selected, IEnumerable<MediaItem> season,
        IEnumerable<MediaSource> sources, IEnumerable<DownloadEntry> existing, long? free, SourceOrder order)
    {
        var anchor = selected.Item;
        var jobs = existing.Where(e => e.ServerId == selected.ServerId && e.Account == selected.Owner)
            .GroupBy(e => e.Item.Id).ToDictionary(g => g.Key, g => g.OrderByDescending(e => e.State == DownloadState.Done).First());
        var byItem = sources.Where(s => !s.IsRemote).ToLookup(s => s.ItemId);
        var episodes = season.Append(anchor).Where(e => e.Kind == ItemKind.Episode && e.SeriesId == anchor.SeriesId &&
            (e.SeasonNumber ?? 1) == (anchor.SeasonNumber ?? 1) && e.EpisodeNumber.HasValue)
            .GroupBy(e => e.Id).Select(g => g.FirstOrDefault(e => e.UserData?.Played == true) ?? g.First())
            .GroupBy(e => e.EpisodeNumber).OrderBy(g => g.Key);
        var rows = new List<EpisodeDownload>();
        foreach (var group in episodes)
        {
            // Prefer the explicit version, and never auto-download an ambiguous duplicate.
            var episode = group.FirstOrDefault(e => e.Id == anchor.Id) ?? group.First();
            var known = group.Select(e => jobs.GetValueOrDefault(e.Id)).Where(j => j is not null)
                .OrderByDescending(j => j!.State == DownloadState.Done).FirstOrDefault();
            if (group.Any(e => e.UserData?.Played == true)) episode = episode with { UserData = group.First(e => e.UserData?.Played == true).UserData };
            var options = byItem[episode.Id].Select(s => selected with { Item = episode, Source = s }).ToArray();
            var choice = episode.Id == anchor.Id ? selected : group.Count() > 1 ? null :
                PlayerRules.EpisodeSourceId(selected.Source, options, order) is { } sourceId ? options.First(o => o.Source.Id == sourceId)
                : PlayerRules.Rank(options, selected.ServerId, order).FirstOrDefault();
            rows.Add(new(episode, known is null ? choice : null, known?.State));
        }
        return new(rows.ToArray(), free);
    }

    public PlayerSource[] Selected(IEnumerable<string> ids)
    {
        var wanted = ids.ToHashSet(StringComparer.Ordinal);
        return Rows.Where(r => r.Available && wanted.Contains(r.Item.Id)).Select(r => r.Source!).ToArray();
    }

    public static (bool Allowed, string Message) Budget(IReadOnlyList<PlayerSource> selected, long? free)
    {
        if (selected.Count == 0) return (false, "请选择要下载的剧集");
        long bytes = 0;
        bool unknown = false;
        foreach (var row in selected)
        {
            if (row.Source.Size is not > 0) { unknown = true; continue; }
            var size = row.Source.Size.Value;
            if (size > long.MaxValue - bytes) return (false, "所选文件总大小超出可用空间");
            bytes += size;
        }
        var needed = bytes == 0 ? "文件大小未知" : (unknown ? "至少 " : "") + PlayerRules.FileSize(bytes);
        var summary = $"已选 {selected.Count} 集 · {needed}";
        if (free is null) return (true, summary + " · 无法读取可用空间，请确认后再下载");
        if (free <= 0 || bytes > free) return (false, summary + " · 空间不足，请减少勾选");
        return (true, summary + $" · 可用 {PlayerRules.FileSize(free.Value)}" + (unknown ? " · 部分大小未知" : ""));
    }

    public static long? FreeSpace(string dir)
    {
        try { return new DriveInfo(Path.GetPathRoot(Path.GetFullPath(dir))!).AvailableFreeSpace; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return null; }
    }
}

internal sealed partial class EngineTrialSession
{
    public async Task SaveAttachments(DownloadEntry entry, string dir, DownloadSelection? selection = null,
        MediaSource? initial = null, MediaSource? fresh = null)
    {
        if (!AllowsDownload(entry, Settings.Parental(), new())) throw new FormException("下载账号已切换，请重新选择");
        var subtitles = selection is null
            ? entry.Attachments.Any(a => a.Role != AttachmentRole.Danmaku && a.State == AttachmentState.Failed)
            : selection.Primary is not null || selection.Secondary is not null;
        var version = initial ?? entry.Source;
        PlaybackRequest?[] requests = [];
        if (subtitles) try
        {
            var account = await CardAccount(entry.ServerId) ?? throw new FormException("原服务器暂不可用，请稍后补下字幕");
            fresh ??= SelectSource(await account.PlaybackInfo(entry.Item.Id, true), entry.Source.Id);
            version = initial ?? fresh;
            var files = await account.SubtitleRequests(fresh);
            // The picker used the detail page snapshot. Signed URLs and stream
            // order may have changed before confirmation. Reject ambiguous IDs.
            var byTrack = fresh.Streams.Select((s, i) => (s, i)).Where(t => t.s.Kind == StreamKind.Subtitle && t.s.IsExternal)
                .ToLookup(t => (t.s.Index, t.s.Guid, t.s.Codec, t.s.Language, t.s.Title), t => files[t.i]);
            requests = version.Streams.Select(s =>
            {
                var matches = byTrack[(s.Index, s.Guid, s.Codec, s.Language, s.Title)];
                return matches.Count() == 1 && matches.First() is { } file ? ForPlayback(entry.ServerId, file) : null;
            }).ToArray();
            if (!ReferenceEquals(account, AccountOf(entry.ServerId)) || entry.Account != ScopeOf(entry.ServerId))
                throw new FormException("下载账号已切换，请重新选择");
        }
        catch (Exception e) when (selection is null && e is EngineException or FormException or TimeoutException &&
            entry.Attachments.Any(a => a is { Role: AttachmentRole.Danmaku, State: AttachmentState.Failed }))
        {
            // A failed media server must not prevent a separate comments service from recovering.
            if (!AllowsDownload(entry, Settings.Parental(), new())) throw;
            AppLog.Write($"operation=download stage=retrySubtitles outcome=deferred errorCode={e.GetType().Name}");
            selection = new(null, null, true);
            version = entry.Source;
            requests = [];
        }
        await Downloads(dir).SaveAttachments(entry.Id, entry.AddedMs, version, requests, selection, DanmakuSources());
    }

    public async Task<SeasonDownload> PreviewSeason(PlayerSource current, MediaItem[] known, string dir, Func<bool> visible)
    {
        var server = current.ServerId;
        if (current.Item.SeriesId is not { Length: > 0 } series || !SourceAllowed(current, server))
            throw new FormException("剧集来源已变更，请重新选择");
        var owner = ScopeOf(server);
        var local = await Task.Run(() => (DownloadsShown(dir), SeasonDownload.FreeSpace(dir)));
        if (!visible()) throw new OperationCanceledException();
        if (Offline(server)) throw new FormException("所选服务器离线，请恢复连接后重试");
        if (known.Length == 0)
        {
            var account = await CardAccount(server) ?? throw new FormException("无法连接所选服务器");
            if (!visible()) throw new OperationCanceledException();
            known = await account.Episodes(series, null);
        }
        if (!visible()) throw new OperationCanceledException();
        var season = known.Where(e => e.SeriesId == series && (e.SeasonNumber ?? 1) == (current.Item.SeasonNumber ?? 1)).ToArray();
        var ids = season.Select(e => e.Id).Where(id => id != current.Item.Id).Distinct().ToArray();
        var sources = new List<MediaSource>();
        if (current.Kind == ServerKind.Fnos)
        {
            // fnOS has no batch metadata call. Only a confirmed selection starts an actual stream.
            foreach (var batch in season.Where(e => e.Id != current.Item.Id).DistinctBy(e => e.Id).Chunk(3))
            {
                if (!visible()) throw new OperationCanceledException();
                if (Offline(server) || owner != ScopeOf(server)) break;
                var choices = await Task.WhenAll(batch.Select(async episode =>
                {
                    try { return (await SourcesOf(server, episode)).Select(o => o.Source).ToArray(); }
                    catch (Exception e) when (e is EngineException or FormException or TimeoutException) { return []; }
                }));
                sources.AddRange(choices.SelectMany(group => group));
            }
        }
        else
            foreach (var batch in ids.Chunk(50))
            {
                if (!visible()) throw new OperationCanceledException();
                if (Offline(server) || owner != ScopeOf(server)) break;
                var found = await VersionsOf(server, batch);
                if (found is null) break;
                sources.AddRange(found);
            }
        if (!visible()) throw new OperationCanceledException();
        if (owner != ScopeOf(server) || !SourceAllowed(current, server)) throw new FormException("账号已切换，请重新选择");
        var order = Options.Order;
        return await Task.Run(() => SeasonDownload.Preview(current with { Owner = owner }, season, sources, local.Item1, local.Item2, order));
    }

    public async Task<(int Added, int Skipped, int Failed, int TooLarge)> EnqueueSeason(
        SeasonDownload preview, IEnumerable<string> ids, string dir, Func<bool> visible)
    {
        var selected = preview.Selected(ids);
        var remaining = await Task.Run(() => SeasonDownload.FreeSpace(dir));
        var budget = SeasonDownload.Budget(selected, remaining);
        if (!budget.Allowed) throw new FormException(budget.Message);
        // Reserve space for subsequent known sizes before admitting a version
        // whose real size was only available from fresh PlaybackInfo.
        long reserved = selected.Sum(o => Math.Max(0L, o.Source.Size ?? 0L));
        int added = 0, skipped = 0, failed = 0, tooLarge = 0;
        var queue = Downloads(dir);
        foreach (var o in selected)
        {
            if (!visible()) break;
            reserved -= Math.Max(0L, o.Source.Size ?? 0L);
            try
            {
                if (!SourceAllowed(o, o.ServerId) || Offline(o.ServerId) || o.Owner is null) throw new FormException("服务器或账号已变更");
                var account = On(o.ServerId);
                var info = await account.PlaybackInfo(o.Item.Id, true);
                if (!visible()) break;
                var source = SelectSource(info, o.Source.Id);
                if (source.IsRemote || source.ItemId != o.Item.Id || source.Size != o.Source.Size && o.Source.Size is > 0)
                    throw new FormException("下载版本已变更");
                var size = Math.Max(0L, source.Size ?? 0L);
                if (remaining is long free && (free <= 0 || size > free - reserved))
                {
                    tooLarge++;
                    failed++;
                    continue;
                }
                var request = ForPlayback(o.ServerId, await account.StreamRequest(source, info.PlaySessionId));
                if (!visible()) break;
                var parental = Settings.Parental();
                if (!ReferenceEquals(account, AccountOf(o.ServerId)) || !SourceAllowed(o, o.ServerId) ||
                    parental.Enabled && !VioraEngineMethods.ParentalAllowsItem(parental, o.Item, null))
                    throw new FormException("账号或可见范围已变更");
                if (await queue.AddNew(o.ServerId, o.Owner, o.Item, source, request))
                {
                    added++;
                    remaining -= size;
                }
                else skipped++;
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                failed++;
                AppLog.Write($"operation=download stage=season episode={o.Item.EpisodeNumber} outcome=failed errorCode={error.GetType().Name}");
                if (error is EngineException.Transport or EngineException.Timeout or TimeoutException || Offline(o.ServerId))
                    return (added, skipped, selected.Length - added - skipped, tooLarge);
            }
        }
        return (added, selected.Length - added - failed, failed, tooLarge);
    }
}
