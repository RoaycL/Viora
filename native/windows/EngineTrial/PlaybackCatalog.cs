using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using uniffi.viora_engine;

namespace Viora.WinUI.EngineTrial;

// Item IDs (including episodes) are only unique within an account.
internal sealed record QueueEpisode(string ServerId, string Owner, MediaItem Item, string ServerName = "")
{
    public bool Is(string server, string id) => ServerId == server && Item.Id == id;
    // Display bucket only. Never use the fallback for identity or autoplay.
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
    public bool Incomplete { get; }
    private readonly HashSet<QueueEpisode> _ambiguous;
    private readonly HashSet<QueueEpisode> _homeOnly;
    private readonly Dictionary<QueueEpisode, QueueEpisode[]> _copies;
    private readonly HashSet<int?> _unknownEnds;

    // This is one playback queue. Advancing to the next row does not need
    // another complete round of Episodes requests on every library.
    private EpisodeQueue(EpisodeQueue previous, QueueEpisode current)
    {
        Current = current;
        Items = previous.Items;
        _ambiguous = previous._ambiguous;
        _homeOnly = previous._homeOnly;
        _copies = previous._copies;
        _unknownEnds = previous._unknownEnds;
        (Previous, Next, AfterGap) = Neighbours();
    }

    internal EpisodeQueue? At(QueueEpisode episode)
    {
        if (Incomplete) return null;
        var row = Items.FirstOrDefault(r => r.Is(episode.ServerId, episode.Item.Id) && r.Owner == episode.Owner &&
            r.Item.SeriesId == episode.Item.SeriesId && r.Item.SeasonNumber == episode.Item.SeasonNumber && r.Number == episode.Number);
        return row is null ? null : new EpisodeQueue(this, row);
    }

    public EpisodeQueue(QueueEpisode current, IEnumerable<QueueEpisode> episodes, string? preferred, bool incomplete = false)
    {
        Current = current;
        Incomplete = incomplete;
        // Stable order independent of network completion. Keep unnumbered entries available
        // for manual selection on the originating server, never for unattended playback.
        // A playback snapshot may lack IDs the episode listing supplies later.
        // One row per file for the panel, but all observations for identity checks.
        static (string, string, string) FileKey(QueueEpisode row) => (row.ServerId, row.Owner, row.Item.Id);
        var reports = episodes.Prepend(current).Where(x => x.Item.Kind == ItemKind.Episode).ToLookup(FileKey);
        var all = reports.Select(file => file.First())
            .OrderByDescending(x => x == current)
            .ThenByDescending(x => x.ServerId == preferred)
            .ThenByDescending(x => x.ServerId == current.ServerId)
            .ThenBy(x => x.ServerId, StringComparer.Ordinal).ThenBy(x => x.Item.Id, StringComparer.Ordinal).ToArray();
        // Even rows omitted from the panel (an unnumbered copy on a peer)
        // can disprove a season boundary. A missing season is never season 1.
        static bool Numbered(QueueEpisode e) => e.Item.SeasonNumber is >= 0 && e.Number is > 0;
        _unknownEnds = all.Where(e => !Numbered(e))
            .Select(e => e.Item.SeasonNumber is >= 0 ? e.Item.SeasonNumber : null).ToHashSet();
        var slots = all.Where(Numbered).GroupBy(x => (x.Item.SeasonNumber, x.Number));
        _ambiguous = [];
        _homeOnly = [];
        _copies = [];
        var chosen = new List<QueueEpisode>();
        foreach (var group in slots)
        {
            var first = group.First();
            if (ConflictingIds(group.SelectMany(row => reports[FileKey(row)]), first))
            {
                // Conflicting peer data may not override a sound local listing. Never
                // follow those peers or bridge incompatible IDs through an unknown ID.
                var local = group.Where(x => x.ServerId == current.ServerId && x.Owner == current.Owner).ToArray();
                if (local.Length == 1 && !ConflictingIds(reports[FileKey(local[0])], local[0]))
                {
                    first = local[0];
                    _homeOnly.Add(first);
                }
                else _ambiguous.Add(first);
            }
            else if (group.Count() > 1)
            {
                // The playing group sorts first. A conflicting report for that
                // group mustn't let a preferred peer hide the valid local next.
                if (_homeOnly.Contains(current))
                    first = group.FirstOrDefault(x => x.ServerId == current.ServerId && x.Owner == current.Owner) ?? first;
                _copies.Add(first, group.OrderByDescending(x => x == first).ToArray());
            }
            chosen.Add(first);
        }
        Items = chosen.Concat(all.Where(x => x.ServerId == current.ServerId && !Numbered(x)))
            .OrderBy(x => x.Season == 0 ? int.MaxValue : x.Season).ThenBy(x => x.Number ?? int.MaxValue).ToArray();
        (Previous, Next, AfterGap) = Neighbours();
    }

    // The row is a display choice. Fallback must stay in its exact, verified slot.
    public QueueEpisode[] CopiesFor(QueueEpisode episode)
    {
        if (_homeOnly.Contains(Current) || !_copies.TryGetValue(episode, out var copies)) return [episode];
        return copies;
    }

    public bool IsNext(string server, string item, Func<QueueEpisode, bool> allowed) =>
        Next is { } next && allowed(Current) && CopiesFor(next).Any(e => e.Is(server, item) && allowed(e));

    private static bool ConflictingIds(IEnumerable<QueueEpisode> group, QueueEpisode first)
    {
        string? tmdb = null, imdb = null, tvdb = null;
        foreach (var row in group)
            if (row.Item.SeasonNumber != first.Item.SeasonNumber || row.Number != first.Number ||
                Conflict(ref tmdb, row.Item.TmdbId) || Conflict(ref imdb, row.Item.ImdbId) ||
                Conflict(ref tvdb, row.Item.TvdbId)) return true;
        return false;

        static bool Conflict(ref string? known, string? value)
        {
            if (string.IsNullOrWhiteSpace(value)) return false;
            return (known ??= value.Trim()) != value.Trim();
        }
    }

    private (QueueEpisode? Previous, QueueEpisode? Next, QueueEpisode? Gap) Neighbours()
    {
        if (Current.Number is not > 0 || Current.Season < 0) return default;
        var index = Array.IndexOf(Items, Current);
        if (index < 0) return default;
        var previous = index > 0 ? Items[index - 1] : null;
        if (previous is null || !Adjacent(previous, Current) || _ambiguous.Contains(Current) || _ambiguous.Contains(previous))
            previous = null;
        var next = Items.Skip(index + 1).FirstOrDefault(e => (e.Season == 0) == (Current.Season == 0) && e.Number > 0);
        if (next is null) return (previous, null, null);
        return Adjacent(Current, next) && !_ambiguous.Contains(Current) && !_ambiguous.Contains(next)
            ? (previous, next, null) : (previous, null, next);
    }

    private bool Adjacent(QueueEpisode a, QueueEpisode b)
    {
        if (a.Item.SeasonNumber is not int from || b.Item.SeasonNumber is not int to ||
            a.Number is not > 0 || b.Number is not > 0) return false;
        if ((_homeOnly.Contains(a) || _homeOnly.Contains(b)) &&
            (a.ServerId != b.ServerId || a.Owner != b.Owner)) return false;
        if (from == to) return (long?)a.Number + 1 == b.Number;
        return !Incomplete && from > 0 && (long)from + 1 == to && b.Number == 1
            && !_unknownEnds.Contains(null) && !_unknownEnds.Contains(from);
    }
}

internal sealed record SourceBatch(PlayerSource[] Options, string[] Missed, bool RetryAll = false)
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
                // The origin title failed before any targets were selected.
                Current = Current with { Missed = [playback.ServerId], RetryAll = true };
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
        QueueEpisode[] Episodes, PlayerSource[] Sources, bool Incomplete);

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
        var name = NameOf(server);
        var copies = indexed.Where(c => c.ServerId == id).ToArray();
        if (copies.Length == 0 && !here)
        {
            var remote = await account.SearchCopies(probe).WaitAsync(stop);
            copies = VioraEngineMethods.ConfirmedCopies(probe, remote.Select(i => new ServerItem(id, i)).ToArray());
        }
        var episodes = new List<QueueEpisode>();
        var sources = new List<PlayerSource>();
        var incomplete = false;
        foreach (var copy in copies)
        {
            if (here && copy.Item.Id == title.Item.Id || !VioraEngineMethods.SamePlaybackItem(title.Item, copy.Item, false)) continue;
            // Two editions on one server can fail independently. Retain good
            // versions even if a later request exhausts the server's deadline.
            try
            {
                stop.ThrowIfCancellationRequested();
                if (title.Item.Kind != ItemKind.Series) { await Add(copy.Item); continue; }
                var list = await account.Episodes(copy.Item.Id, null).WaitAsync(stop);
                foreach (var row in list)
                {
                    if (row.Kind != ItemKind.Episode || row.SeriesId is { Length: > 0 } parent && parent != copy.Item.Id) continue;
                    var episode = row.SeriesId == copy.Item.Id ? row : row with { SeriesId = copy.Item.Id };
                    if (queue) episodes.Add(new(id, owner, episode, name));
                    else if (episode.EpisodeNumber == current.EpisodeNumber &&
                        VioraEngineMethods.SamePlaybackItem(current, episode, true)) await Add(episode);
                }
            }
            catch (Exception ex) when (ex is EngineException or OperationCanceledException or TimeoutException)
            {
                incomplete = true;
                AppLog.Write($"operation=playback_sources stage=copy serverId={id} outcome=partial errorCode={ex.GetType().Name}");
                if (stop.IsCancellationRequested) break;
            }
        }
        return new(id, owner, account, [.. episodes], [.. sources], incomplete);

        async Task Add(MediaItem item)
        {
            var info = await _playbackInfo.Request(account, item.Id).WaitAsync(stop);
            foreach (var source in info.Sources)
                sources.Add(new PlayerSource(id, name, server.Kind, item, source) { Owner = owner });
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
        // Other servers that stopped answering are skipped until a background check finds them.
        var visible = VisibleServers().Where(s => (s.Aggregate || s.Id == title.ServerId)
            && (only is null || only.Contains(s.Id)) && (s.Id == title.ServerId || only is not null || !Offline(s.Id))).ToArray();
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
                if (server.Id != title.ServerId) Reached(server.Id, "sources");
                return (server.Id, reply);
            }
            catch (Exception e) when (e is EngineException or InvalidOperationException or OperationCanceledException or TimeoutException or FormException)
            {
                if (server.Id != title.ServerId && !stop.IsCancellationRequested)
                    Unreached(server.Id, e is OperationCanceledException ? new TimeoutException() : e, "sources");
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
                VioraEngineMethods.ParentalServerVisible(latest))
            {
                accept(result);
                if (result.Incomplete) missed(id);
            }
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
        }, id => { failed.Add(id); update?.Invoke(Snapshot()); }, stop, retry?.RetryAll == true ? null : retry?.Missed);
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

    // A queued online episode may resolve to its already downloaded copy.
    // Recheck its owner and episode coordinates before carrying subtitle-off.
    public bool VerifiedNext(EpisodeQueue? queue, TrialPlayback from, TrialPlayback to)
    {
        if (queue is null || from.ServerId == to.ServerId || !queue.Current.Is(from.ServerId, from.Item.Id)) return false;
        return queue.IsNext(to.ServerId, to.Item.Id, row =>
        {
            var actual = ReferenceEquals(row, queue.Current) ? from : to;
            if (!EpisodeAllowed(row, from.ServerId) || row.Item.SeriesId != actual.Item.SeriesId ||
                row.Item.SeasonNumber != actual.Item.SeasonNumber || !VioraEngineMethods.SamePlaybackItem(row.Item, actual.Item, true))
                return false;
            return actual.Download is { } file
                ? file.Account == row.Owner && AllowsPlayback(actual)
                : actual.Session is { } session && ReferenceEquals(AccountOf(row.ServerId), session.Account);
        });
    }

    // early: this server's own episodes, shown while other libraries are still being asked
    // (an aggregate read can take a server's whole deadline). Marked incomplete, so it never
    // continues a queue or bridges seasons on its own.
    public async Task<EpisodeQueue> PlaybackQueue(TrialPlayback playback, CancellationToken stop = default,
        EpisodeQueue? previous = null, Action<EpisodeQueue>? early = null)
    {
        var here = playback.ServerId;
        stop.ThrowIfCancellationRequested();
        var current = new QueueEpisode(here, ScopeOf(here), playback.Item, ServerName(here));
        if (previous?.At(current) is { } continued &&
            continued.Items.DistinctBy(e => (e.ServerId, e.Owner)).All(e => EpisodeAllowed(e, here)))
            return continued;
        var others = new List<QueueEpisode>();
        var incomplete = false;
        var own = Local();
        async Task<(MediaItem[] Items, bool FromServer)> Local()
        {
            try { return await OwnEpisodes(playback).WaitAsync(SideTimeout, stop); }
            catch (Exception e) when (e is EngineException or TimeoutException)
            {
                AppLog.Write($"operation=playback_queue stage=current errorCode={e.GetType().Name}");
                return ([], false);
            }
        }
        var wide = Wide();
        async Task Wide()
        {
            try
            {
                if (!playback.Offline && VisibleServers().Any(s => s.Id != here && s.Aggregate))
                    await ReadPlaybackLibraries(playback, true, x => { lock (others) others.AddRange(x.Episodes); }, _ => incomplete = true, stop);
            }
            catch (Exception e) when (e is EngineException or TimeoutException or FormException)
            {
                incomplete = true;
                AppLog.Write($"operation=playback_queue stage=series errorCode={e.GetType().Name}");
            }
        }
        var (list, fromServer) = await own;
        stop.ThrowIfCancellationRequested();
        if (!EpisodeAllowed(current, here)) throw new FormException("播放账号已变更，请重新打开剧集");
        if (!fromServer || !list.Any(e => e.Id == current.Item.Id && (string.IsNullOrEmpty(e.SeriesId) || e.SeriesId == current.Item.SeriesId)))
            incomplete = true;
        var local = list.Where(i => string.IsNullOrEmpty(i.SeriesId) || i.SeriesId == current.Item.SeriesId)
            .Select(i => new QueueEpisode(here, current.Owner, i, current.ServerName)).ToArray();
        string? Pinned() => Options is { Order: SourceOrder.Server } selected ? selected.PinnedServer : null;
        if (early is not null && !wide.IsCompleted && local.Length > 0)
        {
            QueueEpisode[] sofar;
            lock (others) sofar = [.. others];
            var pinned = Pinned();
            early(await Task.Run(() => new EpisodeQueue(current, local.Concat(sofar), pinned, true), stop));
        }
        await wide;
        stop.ThrowIfCancellationRequested();
        if (!EpisodeAllowed(current, here)) throw new FormException("播放账号已变更，请重新打开剧集");
        var final = Pinned();
        return await Task.Run(() => new EpisodeQueue(current, local.Concat(others), final, incomplete), stop);
    }
}
