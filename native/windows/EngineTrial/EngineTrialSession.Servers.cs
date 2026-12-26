// 资源库 and the pages over every server: each server's own speed test, line, sign-in and place;
// the add / edit form; 收藏, 观看记录 and 搜索 from all of them together. No WinUI here.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using uniffi.viora_engine;

namespace Viora.WinUI.EngineTrial;

/// <summary>Something the person can put right; the message is shown as it is.</summary>
internal sealed class FormException(string message) : Exception(message);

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
        foreach (var (name, typed) in Split(Lines))
        {
            var url = $"{(Https ? "https" : "http")}://{WithoutScheme(typed)}".TrimEnd('/');
            if (!VioraEngineMethods.LineUrlValid(url)) throw new FormException($"线路地址无效：{typed}");
            result.Add(new ServerLine(before.FirstOrDefault(l => l.Url.TrimEnd('/') == url)?.Id ?? Guid.NewGuid().ToString("N"),
                name.Length > 0 ? name : result.Count == 0 ? "主线路" : $"线路 {result.Count + 1}", url, Proxied, null));
        }
        return result.Count > 0 ? result.ToArray() : throw new FormException("请至少填写一个服务器地址");
    }
}

/// <summary>Titles from every server; <see cref="Missed"/> names the ones that didn't answer.</summary>
internal sealed record ServerFeed(IReadOnlyList<ServerItem> Items, IReadOnlyList<string> Missed);

internal sealed partial class EngineTrialSession
{
    private readonly Dictionary<string, Task<bool>> _opening = new();
    private readonly HashSet<string> _offline = [];

    public static string NameOf(ServerRecord r) => r.Name.Length > 0 ? r.Name
        : r.Lines.Length > 0 && Uri.TryCreate(r.Lines[0].Url, UriKind.Absolute, out var u) ? u.Host : r.Username;

    /// <summary>The servers to show: in kids mode without the ones marked R18.</summary>
    public ServerRecord[] VisibleServers() => _store.Servers().Where(VioraEngineMethods.ParentalServerVisible).ToArray();

    public ServerRecord? Record(string id) => _store.Server(id);

    /// <summary>Tested since the start, and no line answered.</summary>
    public bool Offline(string id) => _offline.Contains(id);

    public bool HasPassword(string id) => _secrets.Get(Pw + id) is { Length: > 0 };

    public string PasswordOf(string id) => _secrets.Get(Pw + id) ?? "";

    private void Change(string id, Func<ServerRecord, ServerRecord> change)
    {
        if (_store.Server(id) is not { } record) return;
        var next = change(record);
        _store.SaveServer(next);
        if (next with { LastAccessMs = record.LastAccessMs } != record) Settings.Touch();
    }

    public void Touch(string id) => Change(id, r => r with { LastAccessMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() });

    // ---- signing in on the side ----

    /// <summary>Signs these servers in side by side; the names of those that don't answer in time. A late one still counts for the next time.</summary>
    private async Task<List<string>> SignInOthers(IEnumerable<ServerRecord> records)
    {
        var asked = records.Where(r => r.Id != ServerId && !_others.ContainsKey(r.Id)).ToArray();
        var missed = await Task.WhenAll(asked.Select(async record =>
        {
            if (!_opening.TryGetValue(record.Id, out var opening)) _opening[record.Id] = opening = OpenOther(record);
            var ok = await Task.WhenAny(opening, Task.Delay(SideTimeout)) == opening && await opening;
            return ok ? null : NameOf(record);
        }));
        return missed.OfType<string>().ToList();
    }

    private async Task<bool> OpenOther(ServerRecord record)
    {
        await Task.Yield(); // the caller notes this task first
        var opening = _opening.GetValueOrDefault(record.Id);
        var side = await OpenSide(record);
        // Signed out, edited or opened as the current server meanwhile: this account is no longer wanted.
        var wanted = opening is not null && _opening.TryGetValue(record.Id, out var now) && ReferenceEquals(now, opening);
        if (wanted) _opening.Remove(record.Id);
        if (side is not { } opened) return false;
        if (!wanted || record.Id == ServerId || _others.ContainsKey(record.Id))
        {
            opened.Account.Dispose();
            return AccountOf(record.Id) is not null;
        }
        _others[record.Id] = opened;
        _ = ReplayPlayback(record.Id, opened.Account);
        return true;
    }

    /// <summary>The last server signed in, when none is yet. False when nothing saved works.</summary>
    public async Task<bool> Ready()
    {
        if (ServerId is not null) return true;
        return LastServer() is not null && await Resume() is not null;
    }

    /// <summary>
    /// One list from every server. <paramref name="partial"/> gets what the current server said, so a page
    /// has something to show while the slower ones answer.
    /// </summary>
    private async Task<ServerFeed> Everywhere(Func<ServerAccount, Task<MediaItem[]>> read, Action<ServerFeed>? partial = null)
    {
        var missed = new List<string>();
        var records = VisibleServers().Where(r => r.Aggregate).ToArray();
        Exception? failure = null;
        try { await Ready(); }
        catch (EngineException e) { failure = e; }
        var items = new Dictionary<string, MediaItem[]>();
        async Task Ask(ServerRecord record)
        {
            if (AccountOf(record.Id) is not { } account) return;
            try
            {
                var asking = read(account);
                if (await Task.WhenAny(asking, Task.Delay(SideTimeout * 2)) == asking) { items[record.Id] = await asking; return; }
                _ = asking.ContinueWith(t => _ = t.Exception, TaskScheduler.Default);
            }
            catch (EngineException.Unsupported) { items[record.Id] = []; return; } // Plex has no favorites
            catch (EngineException e) { failure = e; }
            missed.Add(NameOf(record));
        }
        ServerFeed Feed() => new(records.Where(r => items.ContainsKey(r.Id)).SelectMany(r => items[r.Id].Select(i => new ServerItem(r.Id, i))).ToList(), missed);

        var here = records.Where(r => r.Id == ServerId).ToArray();
        await Task.WhenAll(here.Select(Ask));
        var others = records.Except(here).ToArray();
        if (others.Length > 0)
        {
            if (items.Count > 0) partial?.Invoke(Feed());
            missed.AddRange(await SignInOthers(others));
            await Task.WhenAll(others.Select(Ask));
        }
        if (items.Count == 0 && failure is not null) throw failure;
        return Feed();
    }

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
    public async Task<(IReadOnlyList<AggregatedTitle> Titles, IReadOnlyList<string> Missed)> FavoritesEverywhere(
        Action<IReadOnlyList<AggregatedTitle>>? partial = null)
    {
        static AggregatedTitle[] Group(ServerFeed f) => VioraEngineMethods.GroupTitles(f.Items.ToArray());
        var feed = await Everywhere(a => a.Favorites(), partial is null ? null : f => partial(Group(f)));
        return (Group(feed), feed.Missed);
    }

    private static async Task<MediaItem[]> ReadHistory(ServerAccount account)
    {
        var asked = await Task.WhenAll(account.Resume(HistoryLimit), account.RecentlyPlayed(HistoryLimit));
        return asked[0].Concat(asked[1]).ToArray();
    }

    private List<ServerItem> Newest(ServerFeed feed) =>
        feed.Items.DistinctBy(i => (i.ServerId, i.Item.Id)).OrderByDescending(LastPlayedOf).ToList();

    /// <summary>没看完的 and 看完的, newest first on each side, one entry per series.</summary>
    public async Task<(IReadOnlyList<ServerItem> Resume, IReadOnlyList<ServerItem> Played, IReadOnlyList<string> Missed)> HistoryEverywhere(
        Action<IReadOnlyList<ServerItem>, IReadOnlyList<ServerItem>>? partial = null)
    {
        (IReadOnlyList<ServerItem>, IReadOnlyList<ServerItem>) Sort(ServerFeed f)
        {
            var newest = Newest(f);
            static bool Going(ServerItem i) => i.Item.UserData is { Played: false, PositionMs: > 0 };
            return (PlayerRules.OncePerTitle(newest.Where(Going)), PlayerRules.OncePerTitle(newest.Where(i => !Going(i))));
        }
        var feed = await Everywhere(ReadHistory, partial is null ? null : f => { var (r, p) = Sort(f); partial(r, p); });
        var (resume, played) = Sort(feed);
        return (resume, played, feed.Missed);
    }

    private const int LiveLimit = 20, RenamedLimit = 10;
    private static readonly TimeSpan LiveTimeout = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Titles by name, pinyin or initials on every server (lib/features/search/search_page.dart). What the local
    /// indexes know shows at once through <paramref name="partial"/>; then each server is asked itself, which finds
    /// what is not indexed, and TMDB for the other names of a title.
    /// </summary>
    public async Task<IReadOnlyList<AggregatedTitle>> SearchEverywhere(string query, Action<IReadOnlyList<AggregatedTitle>>? partial = null)
    {
        if (!await Ready()) throw new FormException("还没有登录媒体服务器，到「资源库」添加一台");
        var servers = VisibleServers().ToArray();
        var visible = servers.Select(r => r.Id).ToHashSet();
        ServerItem[] Indexed() => _store.SearchIndex(query, SearchLimit).SelectMany(t => t.Copies).Where(c => visible.Contains(c.ServerId)).ToArray();
        var local = Indexed();
        ServerItem[] renamed = [];
        var live = new Dictionary<string, MediaItem[]>();
        EngineException? failure = null;
        // A server that is not signed in can't show or play what it has.
        AggregatedTitle[] All() => VioraEngineMethods.GroupTitles(local.Concat(renamed).Concat(servers.Where(r => live.ContainsKey(r.Id)).SelectMany(r => live[r.Id].Select(i => new ServerItem(r.Id, i))))
            .Where(c => AccountOf(c.ServerId) is not null).ToArray());
        partial?.Invoke(All());

        async Task<T?> InTime<T>(Task<T> asking) where T : class
        {
            try { if (await Task.WhenAny(asking, Task.Delay(LiveTimeout)) == asking) return await asking; }
            catch (EngineException) { return null; }
            _ = asking.ContinueWith(t => _ = t.Exception, TaskScheduler.Default);
            return null;
        }
        async Task Ask(ServerRecord record)
        {
            if (AccountOf(record.Id) is { } account && await InTime(account.Search(query, LiveLimit)) is { } found) live[record.Id] = found;
        }
        async Task Rename()
        {
            var cards = await InTime(Tmdb(t => t.Search(query))) ?? [];
            renamed = cards.Take(RenamedLimit).SelectMany(c => _store.IndexByTmdb(c.IsTv ? ItemKind.Series : ItemKind.Movie, c.Id.ToString(System.Globalization.CultureInfo.InvariantCulture), null))
                .Where(c => visible.Contains(c.ServerId)).ToArray();
        }
        async Task Refresh()
        {
            await EnsureIndex();
            local = Indexed();
            partial?.Invoke(All());
            await PrepareOtherServers(all: true);
            local = Indexed();
        }
        // One letter matches half a library: only the indexes answer that.
        var worth = new System.Globalization.StringInfo(query.Trim()).LengthInTextElements >= 2;
        var asked = new List<Task> { Refresh() };
        if (worth)
        {
            if (TmdbOn) asked.Add(Rename());
            asked.AddRange(servers.Select(async record =>
            {
                if (AccountOf(record.Id) is null) await SignInOthers([record]);
                await Ask(record);
            }));
        }
        for (var left = asked; left.Count > 0;)
        {
            var one = await Task.WhenAny(left);
            left.Remove(one);
            try { await one; }
            catch (EngineException e) { failure = e; }
            if (left.Count > 0) partial?.Invoke(All());
        }
        var found = All();
        if (found.Length == 0 && failure is not null) throw failure;
        SearchMissed = SearchMissed.Concat(servers.Where(r => AccountOf(r.Id) is null).Select(NameOf)).Distinct().ToArray();
        return found;
    }

    // ---- one server: speed test, line, sign-in, index, place ----

    /// <summary>Measures every line and brings the card's numbers up to date.</summary>
    public async Task<ServerRecord?> Probe(string id)
    {
        if (_store.Server(id) is not { } record) return null;
        var saved = SavedSession(id);
        Task<ServerLine[]> Measure(string? user, string? token) => VioraEngineMethods.ProbeLines(
            new LineProbe(record.Kind, record.Username, record.Lines, Settings.ProxyBase, user, token, 5000), IdentityFor(record));
        var lines = await Measure(saved?.UserId, saved?.Token);
        // A saved sign-in that ran out reads as "no line works": only the addresses then.
        if (saved is not null && lines.All(l => l.LatencyMs is null)) lines = await Measure(null, null);
        if (lines.All(l => l.LatencyMs is null)) _offline.Add(id); else _offline.Remove(id);
        Change(id, r => r with { Lines = r.Lines.Select(l => lines.FirstOrDefault(m => m.Id == l.Id) is { } m ? l with { LatencyMs = m.LatencyMs } : l).ToArray() });
        if (!Offline(id) && _store.Server(id) is { Name.Length: 0 }) await ReadName(id);
        Count(id);
        return _store.Server(id);
    }

    private async Task ReadName(string id)
    {
        try
        {
            if (AccountOf(id) is { } account && (await account.PublicInfo()).ServerName is { Length: > 0 } name) Change(id, r => r.Name.Length > 0 ? r : r with { Name = name });
        }
        catch (EngineException e) { System.Diagnostics.Debug.WriteLine($"server name: {e.GetType().Name}"); }
    }

    /// <summary>电影 / 剧集 on the card come from the server's index.</summary>
    private void Count(string id)
    {
        if (_store.IndexSyncedAt(id) is null) return;
        var counts = _store.IndexCounts(id);
        Change(id, r => r with { MovieCount = (int)counts.Movies, SeriesCount = (int)counts.Series });
    }

    /// <summary>Uses this line from now on (null = the fastest).</summary>
    public async Task UseLine(string id, string? lineId)
    {
        Change(id, r => r with { ActiveLineId = lineId });
        if (AccountOf(id) is not null) await Reconnect(id);
    }

    /// <summary>A new sign-in with the saved password.</summary>
    public async Task SignInAgain(string id)
    {
        if (!HasPassword(id)) throw new FormException("没有保存密码，请在「编辑」里填上再保存");
        _secrets.Put(SessionKey + id, null);
        await Reconnect(id);
    }

    /// <summary>Replaces this server's open account with a new one, at the line now in use.</summary>
    private async Task Reconnect(string id)
    {
        if (_store.Server(id) is not { } record) return;
        _opening.Remove(id);
        if (await OpenSide(record) is not { } opened) throw new FormException("登录失败：连不上这台服务器，或者用户名、密码不对");
        Take(id, opened.Account, opened.UserId);
    }

    private void Take(string id, ServerAccount account, string? userId)
    {
        _opening.Remove(id);
        if (id == ServerId || ServerId is null)
        {
            _account?.Dispose();
            (_account, _userId, ServerId, _indexed) = (account, userId, id, null);
            _store.SetSetting(LastServerKey, id);
        }
        else
        {
            if (_others.Remove(id, out var old)) old.Account.Dispose();
            _others[id] = (account, userId);
        }
        _ = ReplayPlayback(id, account);
    }

    /// <summary>Reads the whole server into the local index again.</summary>
    public async Task SyncAgain(string id, bool full = true)
    {
        if (_store.Server(id) is not { IndexEnabled: true } record) return;
        if (AccountOf(id) is null && !await ReadyFor(record)) throw new FormException("连不上这台服务器");
        var scopes = IndexScopes();
        if (!scopes.TryGetValue(id, out var scope)) return;
        _store.BindIndexAccounts(scopes);
        var account = On(id);
        var result = await VioraEngineMethods.SyncIndex(_store, account, id, scope, full);
        if (!result.Written || !ReferenceEquals(account, AccountOf(id)))
            throw new FormException("账号已切换或有更新的同步任务，本次结果未采用");
        Count(id);
    }

    private async Task<bool> ReadyFor(ServerRecord record)
    {
        await Ready();
        return record.Id == ServerId || (await SignInOthers([record])).Count == 0;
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
        _opening.Remove(id);
        if (_others.Remove(id, out var side)) side.Account.Dispose();
        if (id == ServerId)
        {
            _account?.Dispose();
            (_account, _userId, ServerId, _indexed) = (null, null, null, null);
        }
        _secrets.Put(Pw + id, null);
        _secrets.Put(SessionKey + id, null);
        _store.RemoveServer(id);
        Settings.Touch();
        _offline.Remove(id);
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
    public ServerRecord[] PinnedServers()
    {
        var servers = VisibleServers();
        return PinnedIds().Select(id => servers.FirstOrDefault(s => s.Id == id)).OfType<ServerRecord>().ToArray();
    }

    public void Pin(string id, bool on) =>
        _store.SetSetting(PinnedKey, JsonSerializer.Serialize(on ? [.. PinnedIds().Where(p => p != id), id] : PinnedIds().Where(p => p != id).ToArray()));

    /// <summary>The stable app's rail servers come along with its servers; pins already here stay first.</summary>
    private void ImportPins(string prefs)
    {
        try
        {
            using var file = JsonDocument.Parse(prefs);
            if (!file.RootElement.TryGetProperty("flutter.viora.window.pinnedServers", out var list) || list.ValueKind != JsonValueKind.Array) return;
            var known = _store.Servers().Select(s => s.Id).ToHashSet();
            foreach (var id in list.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString()!))
                if (known.Contains(id) && !PinnedIds().Contains(id)) Pin(id, true);
        }
        catch (JsonException) { } // the engine already said what it could read
    }

    /// <summary>The signed-in user's picture on a server; null when it can't be reached or has none to give.</summary>
    public async Task<PlaybackRequest?> Avatar(string id, uint width)
    {
        if (AccountOf(id) is null && Record(id) is { } record) await SignInOthers([record]);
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

    /// <summary>Measures the lines, signs in and saves. Nothing is saved when that fails.</summary>
    public async Task<ServerRecord> SaveServer(ServerDraft draft)
    {
        var before = draft.Id is { } known ? _store.Server(known) : null;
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
        var probed = await VioraEngineMethods.ProbeLines(
            new LineProbe(record.Kind, user, lines, Settings.ProxyBase, null, null, 8000), IdentityFor(record));
        if (probed.All(l => l.LatencyMs is null)) throw new FormException("所有线路都连不上，请检查地址、端口或代理设置");
        record = record with { Lines = probed };

        var account = new ServerAccount(record.Kind, Saved(record).Address, user, IdentityFor(record));
        string? userId;
        try
        {
            // The same name and password: the saved sign-in goes on, no new device on the server.
            var same = before is not null && before.Username == user && PasswordOf(before.Id) == draft.Password ? SavedSession(before.Id) : null;
            if (same is not { } session || !await Works(account, session))
            {
                var fresh = await account.Login(draft.Password);
                _secrets.Put(SessionKey + record.Id, JsonSerializer.Serialize(new { userId = fresh.UserId, token = fresh.Token }));
                userId = fresh.UserId;
            }
            else userId = session.UserId;
            if (record.Name.Length == 0)
            {
                try { record = record with { Name = (await account.PublicInfo()).ServerName }; }
                catch (EngineException e) { System.Diagnostics.Debug.WriteLine($"server name: {e.GetType().Name}"); }
            }
        }
        catch
        {
            account.Dispose();
            throw;
        }
        _store.SaveServer(record with { UserId = userId });
        // An empty password is a real one for some servers; the vault can't hold it, so the sign-in alone stays.
        _secrets.Put(Pw + record.Id, draft.Password);
        _offline.Remove(record.Id);
        Settings.Touch();
        Take(record.Id, account, userId);
        return _store.Server(record.Id)!;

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

    private const string RecentKey = "search.recent";
    private const int RecentLimit = 10;

    public IReadOnlyList<string> RecentSearches()
    {
        try { return JsonSerializer.Deserialize<string[]>(_store.Setting(RecentKey) ?? "[]") ?? []; }
        catch (JsonException) { return []; }
    }

    public void RememberSearch(string query) => _store.SetSetting(RecentKey,
        JsonSerializer.Serialize(RecentSearches().Where(q => !q.Equals(query, StringComparison.OrdinalIgnoreCase)).Prepend(query).Take(RecentLimit)));

    public void ForgetSearches() => _store.SetSetting(RecentKey, null);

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

    /// <summary>Downloads to list, newest first: of the account now used on each server, and what kids mode allows.</summary>
    public IReadOnlyList<DownloadEntry> DownloadsShown(string dir)
    {
        var kids = Settings.Parental().Enabled;
        var visible = VisibleServers().Select(r => r.Id).ToHashSet();
        return Downloads(dir).Entries().Where(e => _store.Server(e.ServerId) is null ? !kids : visible.Contains(e.ServerId) && ScopeOf(e.ServerId) == e.Account)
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

    public Task<MediaItem[]> ResumeOf(string id, int count) => On(id).Resume(count);

    public Task<MediaItem[]> LatestOf(string id, string library, int count) => On(id).Latest(library, count);

    public Task<MediaItem[]> ItemsOf(string id, string library) => On(id).LibraryItems(library);

    public async Task<PlaybackRequest?> LibraryPicture(string id, MediaLibrary library, uint width) =>
        string.IsNullOrEmpty(library.PrimaryImageTag) || AccountOf(id) is not { } account ? null : await account.ImageRequest(LibraryAsItem(library), width);
}
