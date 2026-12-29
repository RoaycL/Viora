using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using uniffi.viora_engine;

namespace Viora.WinUI.EngineTrial;

// 首页: 继续观看 and 最近入库 over every server, and TMDB's rows (lib/features/home/home_page.dart).
internal sealed partial class EngineTrialSession
{
    /// <summary>Limit distinct titles so a run of episodes cannot hide the next title.</summary>
    private const int ContinueLimit = 40;
    /// <summary>最近入库's length; every server is sure of its share (the engine's balanced list).</summary>
    private const uint LatestLimit = 24;

    public bool HomeTrailersEnabled
    {
        get => Local("home_local_trailers");
        set => SetLocal("home_local_trailers", value);
    }

    // A slow trailer lookup must never start another sign-in or pile up behind
    // the carousel. Drop late responses after switching accounts or profiles.
    private int _trailerPending;
    public async Task<PlaybackRequest?> HomeTrailer(string serverId, string itemId)
    {
        if (string.IsNullOrWhiteSpace(itemId) || !HomeTrailersEnabled ||
            AccountOf(serverId) is not { } account || Record(serverId) is not { Kind: ServerKind.Emby or ServerKind.Jellyfin } server ||
            !VioraEngineMethods.ParentalServerVisible(server) ||
            System.Threading.Interlocked.Exchange(ref _trailerPending, 1) != 0) return null;
        try
        {
            var parental = Settings.Parental();
            var trailer = await account.LocalTrailer(itemId);
            if (trailer is null || !ReferenceEquals(account, AccountOf(serverId)) ||
                !HomeTrailersEnabled || parental != Settings.Parental() ||
                Record(serverId) is not { } current || !VioraEngineMethods.ParentalServerVisible(current)) return null;
            return ForPlayback(serverId, trailer);
        }
        finally { System.Threading.Volatile.Write(ref _trailerPending, 0); }
    }

    /// <summary>
    /// 继续观看: what was begun and what was finished on any server, newest first, one card a series.
    /// <paramref name="partial"/> gets saved rows first, then changes as each server replies.
    /// </summary>
    public async Task<IReadOnlyList<ServerItem>> ContinueWatching(Action<IReadOnlyList<ServerItem>>? partial = null,
        Task<bool>? homeReady = null, Action<int>? missed = null)
    {
        IReadOnlyList<ServerItem> Sort(ServerFeed feed) => PlayerRules.OncePerTitle(Newest(feed), ContinueLimit);
        var feed = await Everywhere(FeedKind.History, ReadHistory, partial is null ? null : f => partial(Sort(f)), homeReady);
        missed?.Invoke(feed.Missed.Count);
        return Sort(feed);
    }

    /// <summary>
    /// 最近入库 from the local indexes, the same title on several servers once. <paramref name="partial"/> gets
    /// what is indexed already; the indexes are then brought up to date.
    /// </summary>
    public async Task<IReadOnlyList<ServerItem>> RecentlyAdded(Action<IReadOnlyList<ServerItem>>? partial = null,
        Task<bool>? homeReady = null)
    {
        ServerItem[] latest = [];
        Dictionary<string, string>? owners = null;
        bool Read(bool changed)
        {
            var current = BoundVisibleIndexes();
            if (!changed && owners is not null && owners.SequenceEqual(current)) return false;
            owners = current;
            var rows = _store.IndexLatestFor(LatestLimit, owners.Keys.ToArray()).Select(t => t.Copies[0]).ToArray();
            if (SameItems(latest, rows)) return false;
            latest = rows;
            return true;
        }

        // Join refreshes before the first read. Otherwise a concurrent search
        // can finish in between and report "already current" for a stale row.
        var offline = OfflineServers();
        var ready = homeReady ?? Ready(offline);
        var pending = RefreshIndexes(ready, _primaryId, offline);
        if (partial is not null && Read(true) && latest.Length > 0) partial(latest);
        EngineException? failure = null;
        var changed = owners is null;
        await foreach (var task in Task.WhenEach(pending))
        {
            try { changed |= (await task).Changed; }
            catch (EngineException e) { failure ??= e; continue; }
            if (!changed || partial is null || !pending.Any(t => !t.IsCompleted)) continue;
            if (Read(true) && latest.Length > 0) partial(latest);
            changed = false;
        }
        Read(changed);
        if (failure is not null && latest.Length == 0) throw failure;
        return latest;
    }

    /// <summary>Which servers and which TMDB 首页 is drawn from; what it kept is only good for the same.</summary>
    public (string Servers, TmdbConfig Tmdb) HomeScope => (string.Join("\n", VisibleServers().Select(r =>
        $"{VioraEngineMethods.AccountScope(r.Id, r.Kind, r.Username, LocalUser(r.Id))}:{r.Aggregate}:{r.IndexEnabled}:{NameOf(r)}")) + $"\nblockUnrated={Settings.Parental().BlockUnrated}", TmdbSettingsForEngine());

    // ---- TMDB ----

    /// <summary>With a key of the user's own or the built-in one.</summary>
    public bool TmdbOn => VioraEngineMethods.TmdbEnabled(TmdbSettingsForEngine());

    private TmdbConfig TmdbSettingsForEngine()
    {
        var tmdb = Settings.Tmdb;
        var kids = Settings.Parental();
        return new TmdbConfig(tmdb.ApiKey, tmdb.BaseUrl, tmdb.UseProxy ? Settings.ProxyBase : "", kids.Enabled ? kids.MaxAge : null,
            (int)TimeZoneInfo.Local.GetUtcOffset(DateTime.UtcNow).TotalMinutes);
    }

    private async Task<T> Tmdb<T>(Func<TmdbClient, Task<T>> read)
    {
        using var tmdb = new TmdbClient(_store, _identity, TmdbSettingsForEngine());
        return await read(tmdb);
    }

    public Task<TmdbCard[]> TmdbTitles(TmdbRow row) => Tmdb(t => t.Row(row));

    public Task<TmdbPerson[]> PopularPeople() => Tmdb(t => t.PopularPeople());

    /// <summary>A person's work on TMDB.</summary>
    public async Task<TmdbCard[]> PersonCredits(long id) => (await Tmdb(t => t.Person(id))).Credits;

    /// <summary>A network's shows on TMDB.</summary>
    public Task<TmdbCard[]> NetworkTitles(long id) => Tmdb(t => t.Network(id));
}
