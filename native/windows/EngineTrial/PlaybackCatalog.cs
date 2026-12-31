using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using uniffi.viora_engine;

namespace Viora.WinUI.EngineTrial;

// Item IDs (including episodes) are only unique within an account.
internal sealed record QueueEpisode(string ServerId, string Owner, MediaItem Item)
{
    public bool Is(string server, string id) => ServerId == server && Item.Id == id;
    public int Season => Item.SeasonNumber ?? 1;
    public int? Number => Item.EpisodeNumber;
}

internal sealed class EpisodeQueue
{
    public QueueEpisode[] Items { get; }
    public QueueEpisode Current { get; }
    public QueueEpisode? Next { get; }
    public QueueEpisode? Previous { get; }
    public QueueEpisode? AfterGap { get; }

    public EpisodeQueue(QueueEpisode current, IEnumerable<QueueEpisode> episodes, string? preferred)
    {
        Current = current;
        // Stable order independent of network completion. Keep unnumbered entries available
        // for manual selection on the originating server, never for unattended playback.
        var all = episodes.Prepend(current).DistinctBy(x => (x.ServerId, x.Item.Id))
            .Where(x => x.Item.Kind == ItemKind.Episode)
            .OrderByDescending(x => x == current)
            .ThenByDescending(x => x.ServerId == preferred)
            .ThenByDescending(x => x.ServerId == current.ServerId)
            .ThenBy(x => x.ServerId, StringComparer.Ordinal).ThenBy(x => x.Item.Id, StringComparer.Ordinal).ToArray();
        var slots = all.Where(x => x.Season >= 0 && x.Number is > 0).GroupBy(x => (x.Season, x.Number));
        var ambiguous = new HashSet<QueueEpisode>();
        var chosen = new List<QueueEpisode>();
        foreach (var group in slots)
        {
            var entries = group.ToArray();
            var first = entries[0];
            if (entries.Where((left, i) => entries.Skip(i + 1).Any(right =>
                !VioraEngineMethods.SamePlaybackItem(left.Item, right.Item, true))).Any())
            {
                ambiguous.UnionWith(entries);
                chosen.AddRange(group);
            }
            else chosen.Add(first);
        }
        Items = chosen.Concat(all.Where(x => x.ServerId == current.ServerId && x.Number is null or <= 0))
            .OrderBy(x => x.Season == 0 ? int.MaxValue : x.Season).ThenBy(x => x.Number ?? int.MaxValue).ToArray();
        if (current.Number is not > 0 || current.Season < 0) return;
        var regular = Items.Where(x => (x.Season == 0) == (current.Season == 0) && x.Number > 0).ToArray();
        var index = Array.IndexOf(regular, current);
        if (index < 0) return;
        if (index > 0 && !ambiguous.Contains(current) && !ambiguous.Contains(regular[index - 1]) && Adjacent(regular[index - 1], current)) Previous = regular[index - 1];
        if (index + 1 >= regular.Length) return;
        var next = regular[index + 1];
        if (Adjacent(current, next) && !ambiguous.Contains(current) && !ambiguous.Contains(next)) Next = next;
        else AfterGap = next;
    }

    private static bool Adjacent(QueueEpisode a, QueueEpisode b) => a.Season == b.Season
        ? (long?)a.Number + 1 == b.Number : a.Season > 0 && (long)a.Season + 1 == b.Season && b.Number == 1;
}

internal sealed record SourceBatch(PlayerSource[] Options, string[] Missed)
{
    public static readonly SourceBatch Empty = new([], []);
}

// A search belongs to one playback. Both the panel and failover can observe it.
// No UI object is retained once its cancellation token is signalled.
internal sealed class SourceSearch
{
    private TaskCompletionSource _next = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly CancellationTokenSource _cancel = new();
    public SourceBatch Current { get; private set; } = SourceBatch.Empty;
    public Task Completion { get; }
    public bool Finished { get; private set; }
    public Task Changed => _next.Task;

    public SourceSearch(EngineTrialSession engine, TrialPlayback playback, SourceBatch? retry = null)
    {
        Current = retry ?? SourceBatch.Empty;
        Completion = Run();
        async Task Run()
        {
            try
            {
                Current = await engine.DiscoverSources(playback, Publish, _cancel.Token, retry);
            }
            catch (OperationCanceledException) when (_cancel.IsCancellationRequested) { }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                AppLog.Write($"operation=playback_sources stage=lookup outcome=failed errorCode={e.GetType().Name}");
                Current = Current with { Missed = [playback.ServerId] };
            }
            finally { Finished = true; _next.TrySetResult(); }
        }
    }

    private void Publish(SourceBatch result)
    {
        var done = _next;
        Current = result;
        _next = new(TaskCreationOptions.RunContinuationsAsynchronously);
        done.TrySetResult();
    }

    public void Cancel()
    {
        if (!_cancel.IsCancellationRequested) _cancel.Cancel();
    }
}

internal sealed partial class EngineTrialSession
{
    private sealed record LibraryReply(string Server, string Scope, ServerAccount Account,
        QueueEpisode[] Episodes, PlayerSource[] Sources);

    private async Task<ServerItem?> PlaybackTitle(TrialPlayback playback)
    {
        var item = playback.Item;
        var id = playback.ServerId;
        if (item.Kind == ItemKind.Movie) return new(id, item);
        if (item.Kind != ItemKind.Episode || item.SeriesId is not { Length: > 0 } series) return null;
        var title = await Task.Run(() => BoundVisibleIndexes().ContainsKey(id) ? _store.IndexItem(id, series) : null);
        title ??= await Item(id, series).WaitAsync(SideTimeout);
        return title.Kind == ItemKind.Series && title.Id == series ? new(id, title) : null;
    }

    // A lookup never starts a library sync. Ask a signed-in server directly when its
    // index is disabled, empty or doesn't yet contain this title.
    private async Task<LibraryReply> ReadPlaybackLibrary(ServerRecord server, ServerItem title,
        TitleProbe probe, ServerItem[] indexed, MediaItem current, bool queue, CancellationToken stop)
    {
        var id = server.Id;
        if (!await ReadyFor(server).WaitAsync(stop) || AccountOf(id) is not { } account)
            throw new FormException("无法连接这台服务器");
        var owner = ScopeOf(id);
        var here = id == title.ServerId;
        var copies = indexed.Where(c => c.ServerId == id).ToArray();
        if (copies.Length == 0 && !here)
        {
            var remote = await account.SearchCopies(probe).WaitAsync(stop);
            copies = VioraEngineMethods.ConfirmedCopies(probe, remote.Select(i => new ServerItem(id, i)).ToArray());
        }
        var episodes = new List<QueueEpisode>();
        var sources = new List<PlayerSource>();
        foreach (var copy in copies)
        {
            stop.ThrowIfCancellationRequested();
            if (here && copy.Item.Id == title.Item.Id || !VioraEngineMethods.SamePlaybackItem(title.Item, copy.Item, false)) continue;
            if (title.Item.Kind == ItemKind.Series)
            {
                var list = await account.Episodes(copy.Item.Id, null).WaitAsync(stop);
                foreach (var row in list)
                {
                    if (row.Kind != ItemKind.Episode || row.SeriesId is { Length: > 0 } parent && parent != copy.Item.Id) continue;
                    var episode = row.SeriesId == copy.Item.Id ? row : row with { SeriesId = copy.Item.Id };
                    if (queue) episodes.Add(new(id, owner, episode));
                    else if (episode.EpisodeNumber == current.EpisodeNumber &&
                        VioraEngineMethods.SamePlaybackItem(current, episode, true)) await Add(episode);
                }
            }
            else await Add(copy.Item);
        }
        return new(id, owner, account, [.. episodes], [.. sources]);

        async Task Add(MediaItem item)
        {
            var info = await _playbackInfo.Request(account, item.Id).WaitAsync(stop);
            foreach (var source in info.Sources)
                sources.Add(new PlayerSource(id, NameOf(server), server.Kind, item, source) { Owner = owner });
        }
    }

    private async Task ReadPlaybackLibraries(TrialPlayback playback, bool queue, Action<LibraryReply> accept,
        Action<string> missed, CancellationToken stop, string[]? only = null)
    {
        if (playback.Offline || !AllowsPlayback(playback)) return;
        _ = Owner(playback);
        var origin = playback.Session!.Account;
        var title = await PlaybackTitle(playback).WaitAsync(stop);
        if (title is null || !ReferenceEquals(origin, AccountOf(playback.ServerId))) return;
        // Don't let a name-only anchor bridge conflicting IDs on independent servers.
        if (string.IsNullOrWhiteSpace(title.Item.TmdbId) && string.IsNullOrWhiteSpace(title.Item.TvdbId)
            && string.IsNullOrWhiteSpace(title.Item.ImdbId)) return;
        var probe = DetailProbe(title, queue || playback.Item.Kind == ItemKind.Episode, null, null, null);
        var visible = VisibleServers().Where(s => (s.Aggregate || s.Id == title.ServerId)
            && (only is null || only.Contains(s.Id))).ToArray();
        var (owners, indexed) = await Task.Run(() => (BoundVisibleIndexes(), _store.IndexCopies(probe)), stop);
        indexed = VioraEngineMethods.ConfirmedCopies(probe, indexed.Where(x => owners.ContainsKey(x.ServerId)
            && visible.Any(s => s.Id == x.ServerId)).ToArray());
        var started = Environment.TickCount64;
        async Task<(string Id, LibraryReply? Reply)> Read(ServerRecord server)
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(stop);
            limit.CancelAfter(SideTimeout);
            try
            {
                var matches = owners.GetValueOrDefault(server.Id) == ScopeOf(server.Id) ? indexed : [];
                var reply = await ReadPlaybackLibrary(server, title, probe, matches, playback.Item, queue, limit.Token);
                return (server.Id, reply);
            }
            catch (Exception e) when (e is EngineException or InvalidOperationException or OperationCanceledException or TimeoutException or FormException)
            {
                if (!stop.IsCancellationRequested)
                    AppLog.Write($"operation=playback_sources stage={(queue ? "episodes" : "versions")} serverId={server.Id} elapsedMs={Environment.TickCount64 - started} errorCode={e.GetType().Name}");
                return (server.Id, null);
            }
        }
        await foreach (var done in Task.WhenEach(visible.Select(Read)))
        {
            stop.ThrowIfCancellationRequested();
            if (!ReferenceEquals(origin, AccountOf(title.ServerId))) return;
            var (id, result) = await done;
            if (result is null) { missed(id); continue; }
            if (ReferenceEquals(AccountOf(id), result.Account) && ScopeOf(id) == result.Scope &&
                Record(id) is { } latest && (id == title.ServerId || latest.Aggregate) &&
                VioraEngineMethods.ParentalServerVisible(latest)) accept(result);
        }
    }

    public async Task<SourceBatch> DiscoverSources(TrialPlayback playback, Action<SourceBatch>? update = null,
        CancellationToken stop = default, SourceBatch? retry = null)
    {
        var options = (retry?.Options ?? []).Where(o => SourceAllowed(o, playback.ServerId)).ToList();
        var failed = new HashSet<string>();
        SourceBatch Snapshot() => new([.. options.DistinctBy(o => o.VersionKey)], [.. failed]);
        await ReadPlaybackLibraries(playback, false, reply =>
        {
            if (reply.Sources.Length == 0) return;
            options.AddRange(reply.Sources);
            update?.Invoke(Snapshot());
        }, id => { failed.Add(id); update?.Invoke(Snapshot()); }, stop, retry?.Missed);
        stop.ThrowIfCancellationRequested();
        options.RemoveAll(o => !SourceAllowed(o, playback.ServerId));
        if (failed.Count > 0) AppLog.Write($"operation=playback_sources outcome=partial received={options.Count} missed={failed.Count}");
        return Snapshot();
    }

    public bool SourceAllowed(PlayerSource option, string current) =>
        Record(option.ServerId) is { } r && (option.ServerId == current || r.Aggregate)
        && VioraEngineMethods.ParentalServerVisible(r) && (option.Owner is null || ScopeOf(r.Id) == option.Owner);

    public bool EpisodeAllowed(QueueEpisode episode, string current) =>
        Record(episode.ServerId) is { } r && (episode.ServerId == current || r.Aggregate)
        && VioraEngineMethods.ParentalServerVisible(r) && ScopeOf(r.Id) == episode.Owner;

    public async Task<EpisodeQueue> PlaybackQueue(TrialPlayback playback, CancellationToken stop = default)
    {
        var here = playback.ServerId;
        var current = new QueueEpisode(here, ScopeOf(here), playback.Item);
        var others = new List<QueueEpisode>();
        var own = Local();
        async Task<MediaItem[]> Local()
        {
            try { return await OwnEpisodes(playback).WaitAsync(SideTimeout, stop); }
            catch (Exception e) when (e is EngineException or TimeoutException)
            {
                AppLog.Write($"operation=playback_queue stage=current errorCode={e.GetType().Name}");
                return [];
            }
        }
        try
        {
            if (!playback.Offline && VisibleServers().Any(s => s.Id != here && s.Aggregate))
                await ReadPlaybackLibraries(playback, true, x => others.AddRange(x.Episodes), _ => { }, stop);
        }
        catch (Exception e) when (e is EngineException or TimeoutException or FormException)
        {
            AppLog.Write($"operation=playback_queue stage=series errorCode={e.GetType().Name}");
        }
        var list = await own;
        stop.ThrowIfCancellationRequested();
        if (!EpisodeAllowed(current, here)) throw new FormException("播放账号已变更，请重新打开剧集");
        var selected = Options;
        var local = list.Where(i => string.IsNullOrEmpty(i.SeriesId) || i.SeriesId == current.Item.SeriesId)
            .Select(i => new QueueEpisode(here, current.Owner, i));
        var pinned = selected.Order == SourceOrder.Server ? selected.PinnedServer : null;
        return await Task.Run(() => new EpisodeQueue(current, local.Concat(others), pinned), stop);
    }
}
