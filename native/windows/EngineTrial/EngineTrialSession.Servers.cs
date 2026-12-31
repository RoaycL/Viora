// 资源库 and the pages over every server: each server's own speed test, line, sign-in and place;
// the add / edit form; 收藏, 观看记录 and 搜索 from all of them together. No WinUI here.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using uniffi.viora_engine;

namespace Viora.WinUI.EngineTrial;

/// <summary>Something the person can put right; the message is shown as it is.</summary>
internal class FormException(string message) : Exception(message);
internal sealed class VersionUnavailable() : FormException("所选版本已不可用，请重新选择版本");
internal sealed record WallPlace(int Sort = 0, string? Item = null, int Start = 0, double Offset = 0);

/// <summary>What the 添加服务器 form holds. Lines are (name, address) as typed.</summary>
internal sealed record ServerDraft(
    string? Id, ServerKind Kind, string Name, IReadOnlyList<(string Name, string Url)> Lines, bool Https,
    string Username, string Password, string UserAgent, bool Proxied, bool Adult)
{
    private static readonly Regex Scheme = new("^[a-zA-Z][a-zA-Z0-9+.-]*://", RegexOptions.CultureInvariant);

    public static string WithoutScheme(string url) => Scheme.Replace(url.Trim(), "");

    /// <summary>An address with its protocol typed or pasted: whether that is https. Null without one.</summary>
    public static bool? SchemeIn(string text) =>
        Regex.Match(text, @"(?:^|[|\s])(https?)://", RegexOptions.IgnoreCase) is { Success: true } m ? m.Groups[1].Value.Equals("https", StringComparison.OrdinalIgnoreCase) : null;

    /// <summary>Every (name, address): several lines or 「名称 | 地址」 pasted into one box come apart.</summary>
    public static IReadOnlyList<(string Name, string Url)> Split(IEnumerable<(string Name, string Url)> typed)
    {
        var found = new List<(string, string)>();
        foreach (var (name, box) in typed)
        {
            var parts = Regex.Split(box, "[\r\n;；]+").Select(p => p.Trim()).Where(p => p.Length > 0).ToArray();
            for (var i = 0; i < parts.Length; i++)
            {
                var bar = parts[i].IndexOf('|');
                found.Add(bar >= 0 ? (parts[i][..bar].Trim(), parts[i][(bar + 1)..].Trim()) : (i == 0 ? name.Trim() : "", parts[i]));
            }
        }
        return found;
    }

    public bool HasLan => Split(Lines).Any(l =>
        Uri.TryCreate("http://" + WithoutScheme(l.Url), UriKind.Absolute, out var u) && VioraEngineMethods.IsLanHost(u.Host));

    /// <summary>The lines to save; one that was there before keeps its id.</summary>
    public ServerLine[] Parse(IReadOnlyList<ServerLine> before)
    {
        var result = new List<ServerLine>();
        var ids = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var line in before) ids.TryAdd(line.Url.TrimEnd('/'), line.Id);
        var used = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (name, typed) in Split(Lines))
        {
            var url = $"{(Https ? "https" : "http")}://{WithoutScheme(typed)}".TrimEnd('/');
            if (!VioraEngineMethods.LineUrlValid(url)) throw new FormException($"第 {result.Count + 1} 条线路地址无效，请检查主机名和端口");
            if (!used.Add(url)) throw new FormException($"第 {result.Count + 1} 条线路地址重复，请保留一条");
            result.Add(new ServerLine(ids.GetValueOrDefault(url) ?? Guid.NewGuid().ToString("N"),
                name.Length > 0 ? name : result.Count == 0 ? "主线路" : $"线路 {result.Count + 1}", url, Proxied, null));
        }
        return result.Count > 0 ? result.ToArray() : throw new FormException("请至少填写一个服务器地址");
    }
}

internal sealed partial class EngineTrialSession
{
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, Lazy<Task<bool>>> _opening = new();
    private sealed record ProbeRun(ServerRecord Server, string Proxy, ClientIdentity Identity, long OfflineUntil = 0);
    private readonly Dictionary<string, ProbeRun> _probes = [];

    public static string NameOf(ServerRecord r) => r.Name.Length > 0 ? r.Name
        : r.Lines.Length > 0 && Uri.TryCreate(r.Lines[0].Url, UriKind.Absolute, out var u) ? u.Host : r.Username;

    /// <summary>The servers to show: in kids mode without the ones marked R18.</summary>
    public ServerRecord[] VisibleServers() => _store.Servers().Where(VioraEngineMethods.ParentalServerVisible).ToArray();

    public ServerRecord? Record(string id) => _store.Server(id);

    private bool SameTarget(ProbeRun run, ServerRecord current) =>
        run.Server.Kind == current.Kind && run.Server.Username == current.Username &&
        run.Server.Lines.SequenceEqual(current.Lines) && run.Proxy == Settings.ProxyBase && run.Identity == IdentityFor(current);

    /// <summary>Left out of Home, search and aggregation: a speed test found no line in the last
    /// minute, or a request timed out / couldn't connect and the background check hasn't found it again.</summary>
    public bool Offline(string id)
    {
        lock (_probes)
            if (_probes.TryGetValue(id, out var run) && run.OfflineUntil > Environment.TickCount64
                && Record(id) is { } current && SameTarget(run, current)) return true;
        return Unreachable(id);
    }

    public bool HasPassword(string id) => _secrets.Get(Pw + id) is { Length: > 0 };

    public string PasswordOf(string id) => _secrets.Get(Pw + id) ?? "";

    private void Change(string id, Func<ServerRecord, ServerRecord> change)
    {
        lock (_probes)
        {
            if (_store.Server(id) is not { } record) return;
            var next = change(record);
            _store.SaveServer(next);
            if (next with { LastAccessMs = record.LastAccessMs } != record) Settings.Touch();
        }
    }

    public void Touch(string id) => Change(id, r => r with { LastAccessMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() });

    // ---- signing in on the side ----

    // The home rows and live search can ask for the same login. Register the task before
    // it starts, even without a UI synchronization context. A late login is still useful.
    // A side server that just timed out or answered 5xx is left alone for a
    // minute, so switching pages doesn't queue another 20 s sign-in each time.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, long> _sideRetryAt = new();
    private static readonly long SideRetryMs = (long)TimeSpan.FromMinutes(1).TotalMilliseconds;

    private async Task<bool> SignInOther(ServerRecord record, bool manual = false)
    {
        if (AccountOf(record.Id) is not null) return true;
        if (!manual && _sideRetryAt.TryGetValue(record.Id, out var at) && at > Environment.TickCount64) return false;
        var opening = _opening.GetOrAdd(record.Id, id => Opening(id, OpenMode.Side));
        try { return await opening.Value.WaitAsync(SideTimeout); }
        catch (TimeoutException e)
        {
            // The login goes on and may still land; until then pages stop waiting for it.
            Unreached(record.Id, e, "signIn");
            return false;
        }
    }

    private enum OpenMode { Side, Primary, Reconnect }

    // Bind the task to its own slot before starting. Looking it up when the
    // lazy delegate runs could give a superseded request the newer one's slot.
    private Lazy<Task<bool>> Opening(string id, OpenMode mode)
    {
        Lazy<Task<bool>>? request = null;
        return request = new(() => OpenOther(id, mode, request!));
    }

    private async Task<bool> OpenOther(string id, OpenMode mode, Lazy<Task<bool>> request)
    {
        try
        {
            if (_opening.GetValueOrDefault(id) != request || Record(id) is not { } record) return false;
            bool Wanted() => _opening.GetValueOrDefault(id) == request && (mode switch
            {
                OpenMode.Primary => ServerId is null,
                OpenMode.Side => id != ServerId,
                _ => SameConfiguration(record, Record(id)),
            });
            if (mode != OpenMode.Reconnect && AccountOf(id) is not null) return true;
            var opened = await OpenSide(record, Wanted, mode == OpenMode.Primary);
            // Signed out, edited or opened as the current server meanwhile.
            lock (_probes)
            {
                if (!Wanted())
                {
                    opened?.Account.Dispose();
                    AppLog.Write($"operation=signIn stage=commit mode={mode} outcome=discarded reason=superseded");
                    return mode != OpenMode.Reconnect && AccountOf(id) is not null;
                }
                if (opened is not { } login) return false;
                _sideRetryAt.TryRemove(id, out _);
                if (mode != OpenMode.Side) Take(id, login.Account, login.UserId);
                else if (_others.TryAdd(id, (login.Account, login.UserId))) _ = ReplayPlayback(id, login.Account);
                else
                {
                    login.Account.Dispose();
                    return AccountOf(id) is not null;
                }
            }
            return true;
        }
        finally { _opening.TryRemove(new(id, request)); }
    }

    private readonly object _restoreGate = new();
    private Task<bool>? _restoring;
    private string? _primaryId;

    /// <summary>Share only an in-flight restore between rows, searches and artwork requests.</summary>
    public Task<bool> Ready() => Ready(null);

    private HashSet<string> OfflineServers() => VisibleServers().Where(r => Offline(r.Id)).Select(r => r.Id).ToHashSet();

    public Task<bool> HomeReady() => Ready(OfflineServers());

    private Task<bool> Ready(HashSet<string>? skipped)
    {
        lock (_restoreGate)
        {
            if (_restoring is { IsCompleted: false })
                return _primaryId is { } opening && skipped?.Contains(opening) == true ? Task.FromResult(false) : _restoring;
            if (ServerId is { } id && Record(id) is { } current && VioraEngineMethods.ParentalServerVisible(current))
            {
                _primaryId = id;
                return Task.FromResult(skipped?.Contains(id) != true);
            }
            var last = _store.Setting(LastServerKey);
            var visible = VisibleServers();
            var primary = visible.FirstOrDefault(r => r.Id == last) ?? visible.FirstOrDefault();
            _primaryId = primary?.Id;
            if (primary is null || skipped?.Contains(primary.Id) == true) return Task.FromResult(false);
            return _restoring = RestoreVisible(primary);
        }
    }

    private async Task<bool> RestoreVisible(ServerRecord primary)
    {
        if (ServerId is not null || _others.ContainsKey(primary.Id)) return await OpenServer(primary.Id) is not null;
        // Cold start: an explicit Resume would sign out the side accounts that
        // have just answered. This opening is invalidated by the same sign-out
        // and edit paths as any other in-flight login.
        var opening = _opening.GetOrAdd(primary.Id, id => Opening(id, OpenMode.Primary));
        return await opening.Value && ServerId == primary.Id;
    }

    internal sealed record ServerReply(string Id, ServerAccount? Owner, MediaItem[]? Items, EngineException? Error = null);

    private async Task<ServerReply> ReadServer(ServerRecord record, Func<ServerAccount, Task<MediaItem[]>> read, TimeSpan timeout,
        Task<bool>? primaryReady, bool manual = false)
    {
        try
        {
            if (primaryReady is null) await SignInOther(record, manual);
            else if (!await primaryReady || ServerId != record.Id) return new(record.Id, null, null);
        }
        catch (EngineException e) { return new(record.Id, null, null, e); }
        if (AccountOf(record.Id) is not { } account) return new(record.Id, null, null);
        var asking = read(account);
        try
        {
            var items = await asking.WaitAsync(timeout);
            Reached(record.Id, "read");
            return new(record.Id, account, items);
        }
        catch (TimeoutException e)
        {
            _ = asking.ContinueWith(t => _ = t.Exception, TaskScheduler.Default);
            Unreached(record.Id, e, "read");
            return new(record.Id, account, null);
        }
        catch (EngineException.Unsupported) { return new(record.Id, account, []); } // Plex has no favorites
        catch (EngineException e)
        {
            Unreached(record.Id, e, "read");
            return new(record.Id, account, null, e);
        }
    }

    private bool Current(ServerReply reply) => reply.Items is not null && ReferenceEquals(reply.Owner, AccountOf(reply.Id));

    // ---- 收藏 / 观看记录 / 搜索 ----

    /// <summary>When a title was last watched: what its server says, else this device's own note. 0 when unknown.</summary>
    public long LastPlayedOf(ServerItem o) => o.Item.UserData?.LastPlayedMs ?? _store.LastPlayed(ScopeOf(o.ServerId), o.Item.Id) ?? 0;

    private string ScopeOf(string id)
    {
        var record = _store.Server(id);
        if (record is null) return "";
        var user = id == ServerId ? _userId : _others.TryGetValue(id, out var side) ? side.UserId : SavedSession(id)?.UserId ?? record.UserId;
        return VioraEngineMethods.AccountScope(id, record.Kind, record.Username, user);
    }

    /// <summary>Movies and series marked as favorites anywhere; the same title on several servers is one.</summary>
    public Task<(IReadOnlyList<AggregatedTitle> Titles, IReadOnlyList<string> Missed)> FavoritesEverywhere(
        Action<IReadOnlyList<AggregatedTitle>>? partial = null) =>
        Everywhere<IReadOnlyList<AggregatedTitle>>(FeedKind.Favorites, a => a.Favorites(), VioraEngineMethods.GroupTitles, partial);

    public Task<(ServerItem[] Rows, IReadOnlyList<string> Missed)> FavoriteCopies(Action<ServerItem[]> partial) =>
        Everywhere(FeedKind.Favorites, a => a.Favorites(), rows => rows, partial);

    // Filtering after grouping can hide a second library's unplayed copy,
    // or let a hidden copy influence the identity of a visible title.
    public static AggregatedTitle[] FilterFavorites(ServerItem[] rows, string? server, bool unwatched) =>
        VioraEngineMethods.GroupTitles(server is null && !unwatched ? rows : rows.Where(row =>
            (server is null || row.ServerId == server) && (!unwatched || row.Item.UserData?.Played != true)).ToArray());

    public static bool ProgressDiffers(AggregatedTitle title) => title.Copies.Skip(1).Any(copy =>
        (copy.Item.UserData?.Played == true, copy.Item.UserData?.PositionMs ?? 0) !=
        (title.Copies[0].Item.UserData?.Played == true, title.Copies[0].Item.UserData?.PositionMs ?? 0));

    private static Task<MediaItem[]> ReadHistory(ServerAccount account) => account.WatchHistory(HistoryLimit);

    private static List<ServerItem> Newest(ServerItem[] items) =>
        items.OrderByDescending(entry => entry.Item.UserData?.LastPlayedMs ?? 0).ToList();

    /// <summary>没看完的 and 看完的, newest first on each side, one entry per series.</summary>
    public async Task<(IReadOnlyList<ServerItem> Resume, IReadOnlyList<ServerItem> Played, IReadOnlyList<string> Missed)> HistoryEverywhere(
        Action<IReadOnlyList<ServerItem>, IReadOnlyList<ServerItem>>? partial = null)
    {
        (IReadOnlyList<ServerItem>, IReadOnlyList<ServerItem>) Sort(ServerItem[] f)
        {
            var newest = Newest(f);
            static bool Going(ServerItem i) => i.Item.UserData is { Played: false, PositionMs: > 0 };
            return (PlayerRules.OncePerTitle(newest.Where(Going)), PlayerRules.OncePerTitle(newest.Where(i => !Going(i))));
        }
        var ((resume, played), missed) = await Everywhere(FeedKind.History, ReadHistory, Sort,
            partial is null ? null : rows => partial(rows.Item1, rows.Item2));
        return (resume, played, missed);
    }

    private const int LiveLimit = 20, RenamedLimit = 10;
    private static readonly TimeSpan LiveTimeout = TimeSpan.FromSeconds(5);

    // UniFFI materializes a fresh Genres array on each read. Compare that field by
    // content and keep the old result only when all the remaining metadata matches.
    private static bool SameMedia(MediaItem a, MediaItem b) =>
        a == b || a.Genres.SequenceEqual(b.Genres) && (a with { Genres = b.Genres }) == b;

    private static bool SameMedia(MediaItem[] before, MediaItem[] after) =>
        before.Length == after.Length && before.Zip(after, SameMedia).All(same => same);

    internal static bool SameItem(ServerItem a, ServerItem b) =>
        a.ServerId == b.ServerId && SameMedia(a.Item, b.Item);

    internal static bool SameItems(IReadOnlyList<ServerItem> before, IReadOnlyList<ServerItem> after)
    {
        if (before.Count != after.Count) return false;
        for (var n = 0; n < after.Count; n++)
            if (!SameItem(before[n], after[n])) return false;
        return true;
    }

    // Keep only the last incomplete query. Buttons from an old page must never
    // send the new query or revive replies from a different login.
    private sealed record SearchRetry(int Turn, string Query, (string Servers, TmdbConfig Tmdb) Scope,
        HashSet<string> Missed, ServerReply[] Replies, TmdbCard[] Aliases, ServerItem[] Rows, AggregatedTitle[] Titles);
    private SearchRetry? _searchRetry;
    private SearchRetry? _localOnly;
    public int? SearchRetryTurn => _searchRetry?.Turn;
    public int? SearchSupplementTurn => _localOnly?.Turn;
    public string SearchCoverage { get; private set; } = "";
    private readonly object _searchGate = new();
    private volatile int _searchTurn;

    /// <summary>Invalidate pending results and release this page's retained replies.</summary>
    public int ResetSearch()
    {
        lock (_searchGate)
        {
            _searchRetry = null;
            _localOnly = null;
            SearchCoverage = "";
            SearchMissed = [];
            return ++_searchTurn;
        }
    }

    private void CheckRetry(SearchRetry retry)
    {
        if (retry.Scope != HomeScope || !retry.Replies.All(Current))
            throw new FormException("服务器或登录账号已变更，请重新搜索");
    }

    /// <summary>Explicitly try the failed server IDs again, even during an offline probe's cooldown.</summary>
    public Task<IReadOnlyList<AggregatedTitle>> RetryFailedSearch(int turn)
    {
        SearchRetry retry;
        int next;
        lock (_searchGate)
        {
            if ((_searchRetry ?? _localOnly) is not { } pending || pending.Turn != turn)
                throw new FormException("搜索结果已过期，请重新搜索");
            retry = pending;
            next = ResetSearch();
        }
        CheckRetry(retry);
        return SearchAll(retry.Query, next, null, retry);
    }

    public bool SearchEnabled(string id) => !Local("search_excluded." + id);

    public void SetSearchEnabled(string id, bool enabled)
    {
        SetLocal("search_excluded." + id, !enabled);
        ResetSearch();
    }

    /// <summary>Local results first, then live matches and TMDB aliases as their sources answer.</summary>
    public Task<IReadOnlyList<AggregatedTitle>> SearchEverywhere(string query, Action<IReadOnlyList<AggregatedTitle>>? partial = null) =>
        SearchAll(query.Trim(), ResetSearch(), partial, null);

    private async Task<IReadOnlyList<AggregatedTitle>> SearchAll(string query, int turn, Action<IReadOnlyList<AggregatedTitle>>? partial,
        SearchRetry? retry)
    {
        if (query.Length == 0) return [];
        // A single text element is strictly local, even on a cold start. The index
        // already grouped these results; do not flatten and send them back to Rust.
        var visible = VisibleServers();
        var servers = visible.Where(r => SearchEnabled(r.Id)).ToArray();
        var single = new System.Globalization.StringInfo(query).LengthInTextElements == 1;
        if (single && retry is null)
        {
            var bound = BoundVisibleIndexes();
            var readyIds = servers.Where(r => bound.ContainsKey(r.Id) && _store.IndexSyncedAt(r.Id) is not null)
                .Select(r => r.Id).ToHashSet();
            var matches = _store.SearchIndexFor(query, SearchLimit, readyIds.ToArray());
            var unavailable = servers.Where(r => !readyIds.Contains(r.Id)).ToArray();
            var disabled = unavailable.Count(r => !r.IndexEnabled);
            var note = visible.Length == 0 ? "没有可见的服务器，到「资源库」添加一台"
                : servers.Length == 0 ? "没有参与搜索的服务器，请在「媒体服务器」开启搜索"
                : $"单字搜索 · 本地索引 {readyIds.Count}/{servers.Length} 台"
                    + (disabled > 0 ? $" · {disabled} 台关闭索引" : "")
                    + (unavailable.Length > disabled ? $" · {unavailable.Length - disabled} 台索引未就绪" : "")
                    + (visible.Length > servers.Length ? $" · 已排除 {visible.Length - servers.Length} 台" : "");
            var extra = unavailable.Length == 0 ? null : new SearchRetry(turn, query, HomeScope,
                unavailable.Select(r => r.Id).ToHashSet(), [], [], [], matches);
            lock (_searchGate)
            {
                if (turn != _searchTurn) return [];
                _localOnly = extra;
                SearchCoverage = note;
            }
            partial?.Invoke(matches);
            return matches;
        }

        if (servers.Length == 0)
            throw new FormException(visible.Length == 0 ? "还没有登录媒体服务器，到「资源库」添加一台" : "没有参与搜索的服务器，请在「媒体服务器」开启搜索");
        var live = retry?.Replies.ToDictionary(r => r.Id) ?? [];
        var missed = new HashSet<string>();
        var owners = new Dictionary<string, string>();
        ServerItem[] local = [], renamed = [], previous = retry?.Rows ?? [];
        AggregatedTitle[] indexed = [], found = retry?.Titles ?? [];
        TmdbCard[] aliases = retry?.Aliases ?? [];
        EngineException? failure = null;
        var refresh = true;
        var lookupAliases = false;

        bool Merge(bool checkAccounts = false)
        {
            if (refresh || checkAccounts)
            {
                var current = BoundVisibleIndexes().Where(pair => servers.Any(s => s.Id == pair.Key)).ToDictionary();
                if (refresh || !owners.SequenceEqual(current))
                {
                    owners = current;
                    indexed = _store.SearchIndexFor(query, SearchLimit, owners.Keys.ToArray());
                    local = indexed.SelectMany(t => t.Copies).ToArray();
                    lookupAliases = true;
                }
                refresh = false;
            }
            if (lookupAliases)
            {
                renamed = aliases.Take(RenamedLimit).SelectMany(c => _store.IndexByTmdb(c.IsTv ? ItemKind.Series : ItemKind.Movie,
                    c.Id.ToString(System.Globalization.CultureInfo.InvariantCulture), null)).Where(c => owners.ContainsKey(c.ServerId)).ToArray();
                lookupAliases = false;
            }
            var remote = servers.Where(r => live.TryGetValue(r.Id, out var reply) && Current(reply))
                .SelectMany(r => live[r.Id].Items!.Select(i => new ServerItem(r.Id, i)));
            var rows = local.Concat(renamed).Concat(remote).DistinctBy(c => (c.ServerId, c.Item.Id)).ToArray();
            if (SameItems(previous, rows)) return false;
            previous = rows;
            found = rows.Length == local.Length ? indexed : VioraEngineMethods.GroupTitles(rows);
            return true;
        }

        async Task<TmdbCard[]> Rename()
        {
            var asking = Tmdb(t => t.Search(query));
            try { return await asking.WaitAsync(LiveTimeout); }
            catch (EngineException) { return []; }
            catch (TimeoutException)
            {
                _ = asking.ContinueWith(t => _ = t.Exception, TaskScheduler.Default);
                return [];
            }
        }

        // Keep local copies and the missed-server notice even when all lines failed.
        var skipped = VisibleServers().Where(r => !servers.Any(s => s.Id == r.Id) || (retry is null ? Offline(r.Id) : !retry.Missed.Contains(r.Id))).Select(r => r.Id).ToHashSet();
        Dictionary<string, ProbeRun>? probes = null;
        if (retry is not null)
            lock (_probes) probes = _probes.Where(p => retry.Missed.Contains(p.Key)).ToDictionary();
        var ready = Ready(skipped);
        var primary = _primaryId;
        // Explicit one-character completion queries only the missing servers, never TMDB or a full index refresh.
        var pending = single ? new List<Task>() : new List<Task>(RefreshIndexes(ready, primary, skipped));
        if (partial is not null && turn == _searchTurn && Merge()) partial(found);
        pending.AddRange(servers.Where(r => !skipped.Contains(r.Id) && !live.ContainsKey(r.Id))
            .Select(r => ReadServer(r, a => a.Search(query, LiveLimit), LiveTimeout, r.Id == primary ? ready : null)));
        // Aliases can only resolve into a readable index or one about to sign in.
        if (retry is null && TmdbOn && servers.Any(r => r.IndexEnabled &&
            (owners.ContainsKey(r.Id) || (partial is null && LocalUser(r.Id) is { Length: > 0 }) || HasPassword(r.Id))))
            pending.Add(Rename());
        await foreach (var task in Task.WhenEach(pending))
        {
            try
            {
                switch (task)
                {
                    case Task<IndexReply> index:
                        var result = await index;
                        if (result.Missed is { } missing) missed.Add(missing.Id);
                        if (!result.Changed) continue;
                        refresh = true;
                        break;
                    case Task<ServerReply> server:
                        var reply = await server;
                        live.Add(reply.Id, reply);
                        if (reply.Items is not { Length: > 0 }) continue;
                        break;
                    case Task<TmdbCard[]> alias:
                        aliases = await alias;
                        if (aliases.Length == 0) continue;
                        lookupAliases = true;
                        break;
                }
            }
            catch (EngineException e) { failure ??= e; continue; }
            if (partial is not null && turn == _searchTurn && pending.Any(t => !t.IsCompleted) && Merge()) partial(found);
        }

        if (turn != _searchTurn) return [];
        if (retry is not null) CheckRetry(retry);
        Merge(checkAccounts: true);
        foreach (var server in servers)
            if ((!single || !skipped.Contains(server.Id)) && (!live.TryGetValue(server.Id, out var reply) || !Current(reply))) missed.Add(server.Id);
        lock (_searchGate)
        {
            if (turn != _searchTurn) return [];
            SearchCoverage = $"{(single ? "本地与在线补查" : "聚合搜索")} · {servers.Length - missed.Count}/{servers.Length} 台已完成"
                + (visible.Length > servers.Length ? $" · 已排除 {visible.Length - servers.Length} 台" : "");
        }
        if (missed.Count > 0)
        {
            var next = new SearchRetry(turn, query, HomeScope, missed, live.Values.Where(Current).ToArray(), aliases, previous, found);
            lock (_searchGate)
            {
                if (turn != _searchTurn) return [];
                _searchRetry = next;
                SearchMissed = servers.Where(r => missed.Contains(r.Id)).Select(NameOf).ToArray();
            }
        }
        if (probes is not null)
            lock (_probes)
                foreach (var (id, run) in probes)
                    if (!missed.Contains(id) && ReferenceEquals(_probes.GetValueOrDefault(id), run)) _probes.Remove(id);
        if (!single && found.Length == 0 && !live.Values.Any(Current))
        {
            if (failure is not null) throw failure;
            if ((primary is null || !skipped.Contains(primary)) && (!ready.IsCompletedSuccessfully || !ready.Result))
                throw new FormException("还没有登录媒体服务器，到「资源库」添加一台");
        }
        return found;
    }

    // ---- one server: speed test, line, sign-in, index, place ----

    /// <summary>Measures every line and brings the card's numbers up to date.</summary>
    public Task<ServerRecord?> Probe(string id) => Probe(id, 5000);

    private async Task<ServerRecord?> Probe(string id, uint timeout)
    {
        ProbeRun run;
        lock (_probes)
        {
            if (Record(id) is not { } current) return null;
            var until = _probes.TryGetValue(id, out var last) && SameTarget(last, current) ? last.OfflineUntil : 0;
            run = new(current, Settings.ProxyBase, IdentityFor(current), until);
            _probes[id] = run;
        }
        var record = run.Server;
        var saved = SavedSession(id);
        Task<ServerLine[]> Measure(string? user, string? token) => Task.Run(() => VioraEngineMethods.ProbeLines(
            new LineProbe(record.Kind, record.Username, record.Lines, run.Proxy, user, token, timeout), run.Identity));
        var lines = await Measure(saved?.UserId, saved?.Token);
        // A saved sign-in that ran out reads as "no line works": only the addresses then.
        if (saved is not null && lines.All(l => l.LatencyMs is null)) lines = await Measure(null, null);
        var down = lines.Length > 0 && lines.All(l => l.LatencyMs is null);
        string? name = null;
        if (!down && record.Name.Length == 0 && AccountOf(id) is { } account)
        {
            try { name = (await account.PublicInfo()).ServerName; }
            catch (EngineException e) { System.Diagnostics.Debug.WriteLine($"server name: {e.GetType().Name}"); }
        }
        lock (_probes)
        {
            var current = Record(id);
            if (current is null || !ReferenceEquals(_probes.GetValueOrDefault(id), run) || !SameTarget(run, current))
                return current;
            if (down) _probes[id] = run with { Server = current with { Lines = lines }, OfflineUntil = Environment.TickCount64 + 60_000 };
            else _probes.Remove(id);
            if (down) Unreached(id, new TimeoutException(), "probe");
            else Reached(id, "probe");
            var before = Saved(current).Address;
            Change(id, r => r with { Lines = lines, Name = r.Name.Length == 0 ? name ?? "" : r.Name });
            Count(id);
            // The stable app picks the fastest line for every request: an open sign-in on a line
            // that stopped answering moves to the one that answers now (the user's pick stays).
            if (!down && Record(id) is { } after && Saved(after).Address != before && AccountOf(id) is not null
                && !lines.Any(l => l.LatencyMs is not null && SameAddress(l, before)))
            {
                AppLog.Write("operation=line stage=switch reason=probe");
                _ = SwitchLine(id, after.ActiveLineId);
            }
            return Record(id);
        }
    }

    private bool SameAddress(ServerLine line, string address)
    {
        try { return VioraEngineMethods.LineAddress(line, Settings.ProxyBase) == address; }
        catch (EngineException) { return line.Url == address; }
    }

    private async Task SwitchLine(string id, string? lineId)
    {
        try { await Reconnect(id, fresh: false, lineId); }
        catch (Exception e) when (e is EngineException or FormException)
        {
            AppLog.Write($"operation=line stage=switch outcome=failed errorCode={e.GetType().Name}");
        }
    }

    private int _probedAtStart;

    /// <summary>The stable app's start-up speed test (probeAllServers): a second after the start every
    /// server's lines are timed, at most 8 at once, so requests go to the fastest line that answers and
    /// servers that answer on no line are left out right away.</summary>
    public async Task ProbeAllAtStart()
    {
        if (Interlocked.Exchange(ref _probedAtStart, 1) == 1) return;
        await Task.Delay(1000);
        using var slots = new SemaphoreSlim(8);
        await Task.WhenAll(VisibleServers().Select(async s =>
        {
            await slots.WaitAsync();
            try { await Probe(s.Id); }
            catch (Exception e) when (e is EngineException or FormException) { AppLog.Write($"operation=probe stage=start errorCode={e.GetType().Name}"); }
            finally { slots.Release(); }
        }));
    }

    /// <summary>电影 / 剧集 on the card come from the server's index.</summary>
    private void Count(string id)
    {
        if (_store.IndexSyncedAt(id) is null) return;
        var counts = _store.IndexCounts(id);
        Change(id, r => r with { MovieCount = (int)counts.Movies, SeriesCount = (int)counts.Series });
    }

    private void ChooseLine(string id, string? lineId)
    {
        lock (_probes)
        {
            Change(id, r => lineId is not null && !r.Lines.Any(line => line.Id == lineId)
                ? throw new FormException("这条线路已不存在，请重新选择") : r with { ActiveLineId = lineId });
            if (_opening.TryRemove(id, out _) && _primaryId == id) _restoring = null;
        }
    }

    /// <summary>Uses this line from now on (null = the fastest).</summary>
    public Task UseLine(string id, string? lineId) => Reconnect(id, fresh: false, lineId);

    /// <summary>A new sign-in with the saved password.</summary>
    public Task SignInAgain(string id) => Reconnect(id, fresh: true);

    /// <summary>Replaces this server's open account with a new one, at the line now in use.</summary>
    private async Task Reconnect(string id, bool fresh, string? lineId = null)
    {
        Lazy<Task<bool>> request;
        lock (_probes)
        {
            if (fresh)
            {
                if (!HasPassword(id)) throw new FormException("没有保存密码，请在「编辑」里填上再保存");
                _secrets.Put(SessionKey + id, null);
            }
            else
            {
                ChooseLine(id, lineId);
                if (AccountOf(id) is null) return;
            }
            _opening[id] = request = Opening(id, OpenMode.Reconnect);
        }
        if (!await request.Value) throw new FormException("登录未完成，请确认服务器、账号及线路是否已变更");
    }

    private void Take(string id, ServerAccount account, string? userId)
    {
        if (AccountOf(id) is { } previous) _playbackInfo.Clear(previous);
        _opening.TryRemove(id, out _);
        if (id == ServerId || ServerId is null)
        {
            _account?.Dispose();
            (_account, _userId, ServerId, _indexed) = (account, userId, id, null);
            _store.SetSetting(LastServerKey, id);
        }
        else
        {
            if (_others.TryRemove(id, out var old)) old.Account.Dispose();
            _others[id] = (account, userId);
        }
        _ = ReplayPlayback(id, account);
    }

    /// <summary>Reads the whole server into the local index again.</summary>
    public async Task SyncAgain(string id, bool full = true)
    {
        if (_store.Server(id) is not { IndexEnabled: true } record) return;
        if (AccountOf(id) is null && !await ReadyFor(record, manual: true)) throw new FormException("连不上这台服务器");
        var scopes = IndexScopes();
        if (!scopes.TryGetValue(id, out var scope)) return;
        _store.BindIndexAccounts(scopes);
        var account = On(id);
        var result = await RefreshIndex(account, id, scope, full, manual: true);
        if (!result.Written || !ReferenceEquals(account, AccountOf(id)))
            throw new FormException("账号已切换或有更新的同步任务，本次结果未采用");
        Count(id);
    }

    private async Task<bool> ReadyFor(ServerRecord record, bool manual = false)
    {
        if (!VioraEngineMethods.ParentalServerVisible(record)) return false;
        if (AccountOf(record.Id) is not null) return true;
        if ((manual || _restoring is { IsCompleted: false }) && _primaryId != record.Id) return await SignInOther(record, manual);
        await Ready();
        return await SignInOther(record, manual);
    }

    public void Move(string id, int by)
    {
        var ids = _store.Servers().Select(r => r.Id).ToList();
        // Past the next one that shows: a hidden server between two cards must not swallow the step.
        var shown = VisibleServers().Select(r => r.Id).ToList();
        var to = shown.IndexOf(id) + by;
        if (to >= 0 && to < shown.Count && shown.Contains(id)) MoveTo(ids, id, shown[to]);
    }

    /// <summary>Puts one card where another is; the ones between move up.</summary>
    public void MoveTo(string id, string target) => MoveTo(_store.Servers().Select(r => r.Id).ToList(), id, target);

    private void MoveTo(List<string> ids, string id, string target)
    {
        int from = ids.IndexOf(id), to = ids.IndexOf(target);
        if (from < 0 || to < 0 || from == to) return;
        ids.RemoveAt(from);
        ids.Insert(to, id);
        _store.ReorderServers(ids.ToArray());
        Settings.Touch();
    }

    /// <summary>Forgets a server: its sign-in, password and index. Nothing changes on the server.</summary>
    public void RemoveServer(string id)
    {
        lock (_probes)
        {
            _store.RemoveServer(id);
            _feedAudience = new();
            _probes.Remove(id);
            _reach.Forget(id);
            Drop(id);
            _secrets.Put(Pw + id, null);
            _secrets.Put(SessionKey + id, null);
        }
        foreach (var kind in Enum.GetValues<FeedKind>()) ForgetFeed(id, kind);
        Settings.Touch();
        if (_store.Setting(LastServerKey) == id) _store.SetSetting(LastServerKey, _store.Servers().FirstOrDefault()?.Id);
        if (PinnedIds().Contains(id)) Pin(id, false);
    }

    // ---- servers kept on the navigation rail ----

    private const string PinnedKey = "local.pinned_servers";

    private string[] PinnedIds()
    {
        try { return JsonSerializer.Deserialize<string[]>(_store.Setting(PinnedKey) ?? "[]") ?? []; }
        catch (JsonException) { return []; }
    }

    /// <summary>The servers on the rail, in the order they were put there; those kids mode hides are left out.</summary>
    public ServerRecord[] PinnedServers() => PinnedServers(out _);

    // The shell's status light and pinned rows share one store read and the same parental filter.
    public ServerRecord[] PinnedServers(out ServerRecord[] visible)
    {
        var servers = visible = VisibleServers();
        return PinnedIds().Select(id => servers.FirstOrDefault(s => s.Id == id)).OfType<ServerRecord>().ToArray();
    }

    public void Pin(string id, bool on) =>
        _store.SetSetting(PinnedKey, JsonSerializer.Serialize(on ? [.. PinnedIds().Where(p => p != id), id] : PinnedIds().Where(p => p != id).ToArray()));

    /// <summary>The stable app's rail servers come along with its servers; pins already here stay first.</summary>
    private void ImportPins(JsonElement root)
    {
        if (!root.TryGetProperty("flutter.viora.window.pinnedServers", out var list) || list.ValueKind != JsonValueKind.Array) return;
        var known = _store.Servers().Select(s => s.Id).ToHashSet();
        foreach (var id in list.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString()!))
            if (known.Contains(id) && !PinnedIds().Contains(id)) Pin(id, true);
    }

    /// <summary>The signed-in user's picture on a server; null when it can't be reached or has none to give.</summary>
    public async Task<PlaybackRequest?> Avatar(string id, uint width)
    {
        if (AccountOf(id) is null && Record(id) is { } record) await SignInOther(record);
        return AccountOf(id) is { } account ? await account.AvatarRequest(width) : null;
    }

    // ---- 添加 / 编辑 ----

    public ServerDraft Draft(string? id)
    {
        if (id is null || _store.Server(id) is not { } r)
            return new ServerDraft(null, ServerKind.Emby, "", [("", "")], false, "", "", "", false, false);
        return new ServerDraft(r.Id, r.Kind, r.Name, r.Lines.Select(l => (l.Name, ServerDraft.WithoutScheme(l.Url))).ToList(),
            r.Lines.Length > 0 && r.Lines[0].Url.StartsWith("https://", StringComparison.OrdinalIgnoreCase), r.Username, PasswordOf(r.Id),
            r.UserAgent ?? "", r.Lines.Any(l => l.Proxied), r.Adult);
    }

    // Probes, title counts and navigation may complete during an edit.
    // Ignore only those fields. In particular SaveServer is an upsert, so a
    // deleted server must never reach it via a stale login response.
    private static bool SameConfiguration(ServerRecord before, ServerRecord? now) =>
        now is not null && now == before with
        {
            Lines = now.Lines, MovieCount = now.MovieCount, SeriesCount = now.SeriesCount, LastAccessMs = now.LastAccessMs,
        } && before.Lines.Length == now.Lines.Length &&
        before.Lines.Zip(now.Lines).All(p => p.First with { LatencyMs = p.Second.LatencyMs } == p.Second);

    /// <summary>Measures the lines, signs in and saves. Nothing is saved when that fails.</summary>
    public async Task<ServerRecord> SaveServer(ServerDraft draft)
    {
        var before = draft.Id is { } known ? _store.Server(known) : null;
        if (draft.Id is not null && before is null) throw new FormException("这台服务器已删除，请返回资源库");
        if (before is not null && before.Kind != draft.Kind) throw new FormException("服务器类型已变更，请重新打开编辑页");
        var oldPassword = before is null ? null : PasswordOf(before.Id);
        var lines = draft.Parse(before?.Lines ?? []);
        var user = draft.Username.Trim();
        if (draft.Proxied && Settings.ProxyBase.Length == 0 && lines.Any(l => !VioraEngineMethods.IsLanHost(new Uri(l.Url).Host)))
            throw new FormException("线路要走反向代理，但还没有在「设置 → 接口与网络」填写反向代理地址");
        var record = (before ?? new ServerRecord(Guid.NewGuid().ToString("N"), draft.Kind, "", [], null, user, null, null, false, true, true, null, null, null, null)) with
        {
            Name = draft.Name.Trim(), Lines = lines, Username = user, Adult = draft.Adult,
            UserAgent = draft.UserAgent.Trim() is { Length: > 0 } ua ? ua : null, LastAccessMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
        };
        if (record.ActiveLineId is { } active && lines.All(l => l.Id != active)) record = record with { ActiveLineId = null };
        var probe = new LineProbe(record.Kind, user, lines, Settings.ProxyBase, null, null, 8000);
        var identity = IdentityFor(record);
        var probed = await Task.Run(() => VioraEngineMethods.ProbeLines(probe, identity));
        if (probed.All(l => l.LatencyMs is null)) throw new FormException("所有线路都连不上，请检查地址、端口或代理设置");
        record = record with { Lines = probed };

        var account = new ServerAccount(record.Kind, Saved(record).Address, user, IdentityFor(record));
        try
        {
            // The same name and password: the saved sign-in goes on, no new device on the server.
            var same = before is not null && before.Username == user && oldPassword == draft.Password ? SavedSession(before.Id) : null;
            string? newSession = null;
            string? userId;
            if (same is not { } session || !await Works(account, session))
            {
                var fresh = await account.Login(draft.Password);
                newSession = JsonSerializer.Serialize(new { userId = fresh.UserId, token = fresh.Token });
                userId = fresh.UserId;
            }
            else userId = session.UserId;
            if (record.Name.Length == 0)
            {
                try { record = record with { Name = (await account.PublicInfo()).ServerName }; }
                catch (EngineException e) { System.Diagnostics.Debug.WriteLine($"server name: {e.GetType().Name}"); }
            }
            lock (_probes)
            {
                if (before is not null)
                {
                    var current = Record(record.Id);
                    if (!SameConfiguration(before, current) || oldPassword != PasswordOf(record.Id))
                    {
                        AppLog.Write($"operation=serverEdit stage=commit outcome=discarded reason={(current is null ? "removed" : "changed")}");
                        throw new FormException("保存期间服务器已删除或已变更，请返回资源库重新选择");
                    }
                    record = record with { MovieCount = current!.MovieCount, SeriesCount = current.SeriesCount };
                }
                record = record with { UserId = userId };
                _store.SaveServer(record);
                if (before is not null && (before.UserId != userId || before.Username != user ||
                    before.Kind != record.Kind || before.Adult != record.Adult)) _feedAudience = new();
                _probes.Remove(record.Id);
                if (newSession is not null) _secrets.Put(SessionKey + record.Id, newSession);
                _secrets.Put(Pw + record.Id, draft.Password);
                Take(record.Id, account, userId);
            }
            if (draft.Password is { Length: > 0 } typed) await account.RememberPassword(typed);
        }
        catch
        {
            if (!ReferenceEquals(account, AccountOf(record.Id))) account.Dispose();
            throw;
        }
        Settings.Touch();
        return record;

        static async Task<bool> Works(ServerAccount account, (string UserId, string Token) session)
        {
            try
            {
                await account.Restore(session.UserId, session.Token);
                await account.Libraries();
                return true;
            }
            catch (EngineException.AuthRejected) { return false; }
        }
    }

    // ---- plex.tv/link ----

    public Task<PlexPin> PlexPin() => VioraEngineMethods.PlexCreatePin(Named());

    /// <summary>The account's token once the code was typed in; null while waiting.</summary>
    public Task<string?> PlexToken(long pin) => VioraEngineMethods.PlexCheckPin(Named(), pin);

    // ---- 最近搜索 ----

    // The old shared list has no owner. Leave it intact without exposing it to a different family member.
    internal string RecentKey
    {
        get
        {
            var accounts = VisibleServers().Where(r => SearchEnabled(r.Id)).Select(r =>
                VioraEngineMethods.AccountScope(r.Id, r.Kind, r.Username, LocalUser(r.Id))).Order(StringComparer.Ordinal);
            var scope = Settings.ParentalScope + "/" + string.Join("/", accounts);
            return "search.recent.v2." + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(scope)));
        }
    }
    private const int RecentLimit = 10;

    public IReadOnlyList<string> RecentSearches() => RecentSearches(RecentKey);
    private string[] RecentSearches(string key)
    {
        try
        {
            var saved = JsonSerializer.Deserialize<string[]>(_store.Setting(key) ?? "[]");
            return saved?.Where(q => !string.IsNullOrWhiteSpace(q)).Take(RecentLimit).ToArray() ?? [];
        }
        catch (JsonException) { return []; }
    }

    public void RememberSearch(string query)
    {
        var key = RecentKey;
        _store.SetSetting(key, JsonSerializer.Serialize(RecentSearches(key).Where(q =>
            !q.Equals(query, StringComparison.OrdinalIgnoreCase)).Prepend(query).Take(RecentLimit)));
    }

    public void ForgetSearches(string? query = null)
    {
        var key = RecentKey;
        _store.SetSetting(key, query is null ? null : JsonSerializer.Serialize(RecentSearches(key).Where(q => q != query)));
    }

    /// <summary>Goes on with a stopped download from its own server.</summary>
    public async Task ResumeAnywhere(DownloadEntry entry, string dir)
    {
        if (_store.Server(entry.ServerId) is not { } record) throw new FormException("服务器已删除，无法继续下载");
        if (AccountOf(entry.ServerId) is null && !await ReadyFor(record)) throw new FormException("连不上这个下载所在的服务器");
        if (ScopeOf(entry.ServerId) != entry.Account) throw new FormException("下载账号已切换，请使用原账号继续");
        var account = On(entry.ServerId);
        var request = await account.StreamRequest(entry.Source, null);
        if (!ReferenceEquals(account, AccountOf(entry.ServerId))) throw new FormException("下载账号已切换，请使用原账号继续");
        await Downloads(dir).Resume(entry.Id, ForPlayback(entry.ServerId, request));
    }

    // Check again at playback time. A tile may predate a sign-in or change in kids mode.
    private bool AllowsDownload(DownloadEntry entry, ParentalConfig parental, Dictionary<string, string?> scopes)
    {
        if (!scopes.TryGetValue(entry.ServerId, out var account))
        {
            if (_store.Server(entry.ServerId) is not { } server) return !parental.Enabled;
            scopes[entry.ServerId] = account = VioraEngineMethods.ParentalServerVisible(server) ? ScopeOf(entry.ServerId) : null;
        }
        return !string.IsNullOrEmpty(account) && account == entry.Account &&
            (!parental.Enabled || VioraEngineMethods.ParentalAllowsItem(parental, entry.Item, null));
    }

    /// <summary>Downloads to list, newest first: of the account now used on each server, and what kids mode allows.</summary>
    public IReadOnlyList<DownloadEntry> DownloadsShown(string dir)
    {
        var parental = Settings.Parental();
        var scopes = new Dictionary<string, string?>();
        return Downloads(dir).Entries().Where(e => AllowsDownload(e, parental, scopes))
            .OrderByDescending(e => e.AddedMs).ToList();
    }

    // ---- a server's own page ----

    /// <summary>One server's libraries, without making it the current one.</summary>
    public async Task<MediaLibrary[]> LibrariesOf(string id)
    {
        if (_store.Server(id) is not { } record) throw new FormException("服务器不存在");
        if (AccountOf(id) is null && !await ReadyFor(record))
            throw new FormException(HasPassword(id) || SavedSession(id) is not null ? "连不上这台服务器，或者登录已经失效" : "这台服务器没有保存的密码，请在资源库右键它，选「编辑」填上");
        return await On(id).Libraries();
    }

    public async Task<MediaItem[]> ResumeOf(string id, int count, Action<MediaItem[]>? partial = null)
    {
        MediaItem[] Items(ServerItem[] rows) => rows.Take(count).Select(o => o.Item).ToArray();
        var feed = await Everywhere(FeedKind.Resume, a => a.Resume(count), Items, partial, only: id);
        if (feed.Missed.Count > 0 && feed.Items.Length == 0 && FeedOwner(id) is not null) throw new InvalidOperationException("服务器没有响应");
        return feed.Items;
    }

    public Task<MediaItem[]> LatestOf(string id, string library, int count) => On(id).Latest(library, count);

    public string WallKey(string server, string library) => $"wall.{ScopeOf(server)}.{Settings.ParentalScope}.{library}";

    public WallPlace ReadWall(string key)
    {
        try
        {
            var raw = LocalText(key);
            if (raw.Length > 0 && JsonSerializer.Deserialize<WallPlace>(raw) is { Sort: >= 0 and <= 3 } saved)
                return saved is { Start: >= 0 and <= int.MaxValue - 300, Item.Length: > 0, Offset: >= -4096 and <= 4096 }
                    ? saved : new(saved.Sort);
        }
        catch (JsonException) { }
        return new();
    }

    public void SaveWall(string key, WallPlace place) => SetLocalText(key, JsonSerializer.Serialize(place));

    public static MediaItem[] WallOrder(MediaItem[] items, LibrarySort sort)
    {
        var names = StringComparer.CurrentCulture;
        var sorted = sort switch
        {
            LibrarySort.Name => items.OrderBy(i => i.Name, names),
            LibrarySort.Release => items.OrderByDescending(PlayerRules.Released).ThenBy(i => i.Name, names),
            LibrarySort.Rating => items.OrderByDescending(i => i.CommunityRating).ThenBy(i => i.Name, names),
            _ => items.OrderByDescending(i => i.AddedMs).ThenBy(i => i.Name, names),
        };
        return sorted.ThenBy(i => i.Id, StringComparer.Ordinal).ToArray();
    }

    public async Task<LibraryPage> LibraryPageOf(string id, MediaLibrary library, LibrarySort sort, int start)
    {
        var account = On(id);
        var page = await account.LibraryPage(library, sort, start, 100);
        if (account != AccountOf(id)) throw new InvalidOperationException("服务器账号已切换，请重新打开媒体库");
        return page;
    }

    public async Task<PlaybackRequest?> LibraryPicture(string id, MediaLibrary library, uint width) =>
        string.IsNullOrEmpty(library.PrimaryImageTag) || AccountOf(id) is not { } account ? null : await account.ImageRequest(LibraryAsItem(library), width);
}
