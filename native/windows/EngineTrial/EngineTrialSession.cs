// Debug-only trial of the Rust engine on Windows; same steps as the TV trial
// page (native/android-tv/.../EngineBrowser.kt). No WinUI here, so the JVM-like
// loopback test (tests/EngineTrial) can run it on any OS.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using System.Text.Json.Nodes;
using uniffi.viora_engine;

namespace Viora.WinUI.EngineTrial;

/// <summary>Passwords and session tokens; Windows Credential Manager in the app.</summary>
internal interface ISecretVault
{
    string? Get(string key);

    /// <summary>Null or empty removes the entry.</summary>
    void Put(string key, string? value);

    /// <summary>Names of the saved entries (never the values).</summary>
    IReadOnlyCollection<string> Keys();
}

internal sealed class MemoryVault : ISecretVault
{
    private readonly Dictionary<string, string> _values = new();

    public string? Get(string key)
    {
        lock (_values) return _values.TryGetValue(key, out var v) ? v : null;
    }

    public void Put(string key, string? value)
    {
        lock (_values)
        {
            if (string.IsNullOrEmpty(value)) _values.Remove(key);
            else _values[key] = value;
        }
    }

    public IReadOnlyCollection<string> Keys()
    {
        lock (_values) return _values.Keys.ToArray();
    }
}

internal sealed record SavedServer(ServerKind Kind, string Address, string Username);

/// <summary>One line of the home page: a title, a server item, or a TMDB card with this server's copy.</summary>
internal abstract record HomeEntry
{
    internal sealed record Header(string Text) : HomeEntry;
    internal sealed record Item(MediaItem Value) : HomeEntry;
    internal sealed record Card(TmdbCard Value, MediaItem? OnServer) : HomeEntry;
}

/// <summary>One stream for the system player plus what the progress reports need.</summary>
/// <summary>One card on home: a title on the server, or a TMDB title (with this server's copy when there is one).</summary>
internal abstract record HomeTile
{
    internal sealed record Item(MediaItem Value) : HomeTile;
    internal sealed record Card(TmdbCard Value, MediaItem? OnServer) : HomeTile;
}

internal sealed record HomeShelf(string Title, IReadOnlyList<HomeTile> Tiles);

internal sealed record HomePage(IReadOnlyList<HomeTile> Hero, string HeroBadge, IReadOnlyList<HomeShelf> Shelves, IReadOnlyList<string> Notes)
{
    /// <summary>热门人物 and 播出平台 (stable home rows 7 and 8); empty without TMDB.</summary>
    internal IReadOnlyList<TmdbPerson> People { get; init; } = [];
    internal IReadOnlyList<TmdbNetwork> Networks { get; init; } = [];
}

internal sealed record TrialPlayback(
    string Title, string Url, IReadOnlyDictionary<string, string> Headers, long StartMs,
    MediaSource Source, string? PlaySessionId, MediaItem Item, bool Offline = false, string? SubtitlePath = null,
    IReadOnlyList<ServerSubtitle>? Subtitles = null);

/// <summary>An external subtitle file on the server that the Windows player can show (SRT / WebVTT / TTML).</summary>
internal sealed record ServerSubtitle(string Url, IReadOnlyDictionary<string, string> Headers, string? Language, string Label, bool IsDefault);

/// <summary>
/// The engine does network and storage; this keeps the signed-in account.
/// Passwords and tokens go to the vault, never to the engine's SQLite store.
/// </summary>
internal sealed partial class EngineTrialSession : IDisposable
{
    private const string LastServerKey = "trial.last_server";
    private const int HistoryLimit = 60;
    private const uint SearchLimit = 100;
    private string? _userId;
    private string? _indexed;
    private const string Pw = "pw.";
    private const string SessionKey = "session.";

    private readonly Store _store;
    private readonly ISecretVault _secrets;
    private readonly ClientIdentity _identity;
    private ServerAccount? _account;
    /// <summary>Other saved servers signed in for a search across servers: id to (account, user id).</summary>
    private readonly Dictionary<string, (ServerAccount Account, string? UserId)> _others = new();
    /// <summary>Search results that live on another server than the current one: item id to server id.</summary>
    private readonly Dictionary<string, string> _itemServer = new();
    private static readonly TimeSpan SideTimeout = TimeSpan.FromSeconds(8);
    private static readonly long SideIndexMaxAgeMs = (long)TimeSpan.FromHours(6).TotalMilliseconds;

    /// <summary>Servers the last search couldn't reach, by name.</summary>
    public IReadOnlyList<string> SearchMissed { get; private set; } = [];

    public string? ServerId { get; private set; }

    /// <summary>Proxy, UA, TMDB, subtitles, ratings, kids mode: the stable app's settings, in the engine.</summary>
    public EngineSettings Settings { get; }

    /// <summary>This app's version as the engine reads it (major.minor.patch).</summary>
    public string AppVersion => _identity.AppVersion;
    private readonly string _deviceName;

    private readonly string _storePath;

    public EngineTrialSession(string storePath, string appVersion, string deviceName, ISecretVault secrets)
    {
        _storePath = storePath;
        _store = Store.Open(storePath);
        _secrets = secrets;
        _deviceName = deviceName;
        Settings = new EngineSettings(_store, secrets, _store.DeviceId());
        Settings.ApplyParental();
        _identity = new ClientIdentity(
            ClientName: "Viora Windows", DeviceName: deviceName, InstallId: _store.DeviceId(),
            AppVersion: appVersion, UserAgent: $"Viora/{appVersion} (Windows)");
        AppLog.Listen();
    }

    /// <summary>Every server in the store (after a sync or a LAN import), with the password if one is known.</summary>
    public (SavedServer Saved, string? Password)[] SavedServers() =>
        _store.Servers().Select(r => (Saved(r), _secrets.Get(Pw + r.Id))).ToArray();

    public SavedServer? LastServer()
    {
        var id = _store.Setting(LastServerKey);
        var record = id is null ? null : _store.Server(id);
        return record is null ? null : Saved(record);
    }

    /// <summary>The line to use: the user's pick, else the fastest measured, else the first (through the proxy when marked).</summary>
    private SavedServer Saved(ServerRecord record)
    {
        var line = VioraEngineMethods.BestLine(record);
        string address = "";
        if (line is not null)
        {
            try { address = VioraEngineMethods.LineAddress(line, Settings.ProxyBase); }
            catch (EngineException) { address = line.Url; }
        }
        return new SavedServer(record.Kind, address, record.Username);
    }

    /// <summary>The current (or last) server's lines with a fresh latency each (null = can't be reached).</summary>
    public async Task<(ServerRecord Record, ServerLine[] Lines)?> ProbeServerLines()
    {
        var id = ServerId ?? _store.Setting(LastServerKey);
        var record = id is null ? null : _store.Server(id);
        if (id is null || record is null) return null;
        string? userId = null, token = null;
        try
        {
            if (_secrets.Get(SessionKey + id) is { } json && JsonNode.Parse(json) is JsonObject o)
            {
                userId = o["userId"]?.GetValue<string>();
                token = o["token"]?.GetValue<string>();
            }
        }
        catch (JsonException) { }
        var probed = await VioraEngineMethods.ProbeLines(
            new LineProbe(record.Kind, record.Username, record.Lines, Settings.ProxyBase, userId, token, 4000), IdentityFor(record));
        var updated = record with { Lines = probed };
        _store.SaveServer(updated);
        return (updated, probed);
    }

    /// <summary>Picks a line (null = automatic, the fastest); the next sign-in uses it.</summary>
    public void ChooseLine(string? lineId)
    {
        var id = ServerId ?? _store.Setting(LastServerKey);
        if (id is null || _store.Server(id) is not { } record) return;
        _store.SaveServer(record with { ActiveLineId = lineId });
    }

    // ---- 从稳定版导入: the stable (Flutter) app's settings file on this PC. ----

    /// <summary>Where the stable Windows app keeps its settings (%APPDATA%\Viora\Viora).</summary>
    public static string StablePrefsPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Viora", "Viora", "shared_preferences.json");

    /// <summary>
    /// Imports servers, settings, play times and unsent reports (existing ones stay), and moves
    /// the secrets that sat in the file in plain text into the vault. Secrets the stable app kept
    /// in its own encrypted store can't be read here: those servers ask for the password again.
    /// </summary>
    public string ImportStable(string path)
    {
        var summary = _store.ImportFlutterPrefs(File.ReadAllText(path));
        int moved = 0, missing = 0;
        foreach (var secret in summary.Secrets)
        {
            var key = secret.Field switch
            {
                "password" when secret.ServerId is { } id => Pw + id,
                "webdav_password" => "webdav.password",
                "webdav_passphrase" => "webdav.passphrase",
                "opensubtitles_password" => EngineSettings.OsPassword,
                "tmdb_api_key" => EngineSettings.TmdbKey,
                "assrt_token" => EngineSettings.AssrtToken,
                "danmaku_servers" => EngineSettings.DanmakuServers,
                _ => null, // tokens: a fresh sign-in makes a new one
            };
            if (key is null) continue;
            if (secret.Value is { Length: > 0 } value)
            {
                if (string.IsNullOrEmpty(_secrets.Get(key))) _secrets.Put(key, value);
                moved++;
            }
            else if (secret.Field == "password") missing++;
        }
        var parts = new List<string> { $"服务器 {summary.ServersAdded} 台" };
        if (summary.ServersSkipped > 0) parts.Add($"已有的 {summary.ServersSkipped} 台没动");
        parts.Add($"设置 {summary.Settings} 项");
        if (summary.PlayTimes > 0) parts.Add($"播放时间 {summary.PlayTimes} 条");
        if (moved > 0) parts.Add($"{moved} 个密码或 Key 已存进凭据管理器");
        var text = "已导入：" + string.Join("，", parts);
        if (missing > 0) text += $"。稳定版把 {missing} 台服务器的密码加密存着，这里读不到，登录时再输一次";
        return text;
    }

    // ---- 检查更新: a latest.json address only. The GitHub releases hold the stable (Flutter)
    // app, whose installers and version numbers are not this app's, so they are never offered.

    private const string UpdateManifestKey = "update.manifest_url";
    private const string UpdateBetaKey = "update.include_beta";

    public string UpdateManifest
    {
        get => _store.Setting(UpdateManifestKey) ?? "";
        set => _store.SetSetting(UpdateManifestKey, string.IsNullOrWhiteSpace(value) ? null : value.Trim());
    }

    public bool UpdateBeta
    {
        get => _store.Setting(UpdateBetaKey) == "1";
        set => _store.SetSetting(UpdateBetaKey, value ? "1" : null);
    }

    /// <summary>A newer installer for Windows, or null when up to date.</summary>
    public async Task<UpdateInfo?> CheckUpdate()
    {
        var manifest = UpdateManifest;
        if (manifest.Length == 0) throw new InvalidOperationException("还没有填更新地址");
        var current = VioraEngineMethods.AppVersionParse(_identity.AppVersion)
                      ?? throw new InvalidOperationException($"读不出这个版本号：{_identity.AppVersion}");
        return await VioraEngineMethods.UpdateCheck(_identity,
            new UpdateConfig("", "", manifest, UpdateBeta, Settings.ProxyBase, UpdateProxied), UpdatePlatform.Windows, null, current);
    }

    private sealed class UpdateProgressSink(Action<long, long?> report) : UpdateProgress
    {
        public void Progress(long received, long? total) => report(received, total);
    }

    /// <summary>Downloads the installer into <paramref name="dir"/> and checks its SHA-256; returns its path.</summary>
    public Task<string> DownloadUpdate(UpdateInfo info, string dir, Action<long, long?> progress) =>
        VioraEngineMethods.UpdateDownload(_identity, info, Settings.ProxyBase, dir, new UpdateProgressSink(progress));

    // ---- 弹幕: the engine finds and filters; the window only draws. ----

    /// <summary>One playing episode's danmaku and the viewer's time shift; null when off or nothing fits.</summary>
    public async Task<(DanmakuTrack Track, long ShiftMs)?> Danmaku(TrialPlayback playback)
    {
        if (ServerId is not { } server || !Settings.Danmaku.Enabled || DanmakuSources() is not { } config) return null;
        var target = VioraEngineMethods.DanmakuTarget(server, playback.Item);
        if (await VioraEngineMethods.DanmakuResolve(_store, config, target) is not { } track) return null;
        return (track, VioraEngineMethods.DanmakuChoice(_store, target.Key)?.ShiftMs ?? 0);
    }

    // ---- Online subtitles (OpenSubtitles, 射手网) for what is playing. ----

    private SubtitleSearch SubtitleSearch()
    {
        var own = Settings.Subtitles;
        return new SubtitleSearch(new SubtitleSourcesConfig(own.OsUsername, own.OsPassword, own.AssrtToken), _identity.AppVersion);
    }

    /// <summary>By TMDB / IMDb id when the server knows them, else by title, season and episode. Failed sources come back as lines.</summary>
    public async Task<SubtitleSearchResult> OnlineSubtitles(TrialPlayback playback, SubtitleLanguage language = SubtitleLanguage.Chinese)
    {
        var item = playback.Item;
        var episode = item.Kind == ItemKind.Episode;
        var query = new SubtitleQuery(
            episode ? item.SeriesName ?? item.Name : item.Name, item.OriginalTitle, item.Year,
            long.TryParse(item.TmdbId, out var tmdb) ? tmdb : null, item.ImdbId,
            episode ? item.SeasonNumber : null, episode ? item.EpisodeNumber : null);
        using var search = SubtitleSearch();
        return await search.Search(query, language);
    }

    /// <summary>Downloads one online subtitle into <paramref name="dir"/> and returns the file's path.</summary>
    public async Task<string> DownloadSubtitle(OnlineSubtitle online, string dir)
    {
        using var search = SubtitleSearch();
        var file = await search.Download(online);
        return VioraEngineMethods.SubtitleSave(dir, file);
    }

    // ---- Downloads: one engine downloader per store for the whole process; it keeps going. ----

    private static readonly Dictionary<string, Downloads> Downloaders = new();

    public Downloads Downloads(string dir)
    {
        lock (Downloaders)
        {
            if (Downloaders.TryGetValue(_storePath, out var d)) return d;
            Downloaders[_storePath] = d = new Downloads(_store, dir);
            if (uint.TryParse(_store.Setting(SpeedKey), out var limit)) d.SetSpeedLimit(limit);
            if (!PauseWhilePlaying) _ = d.SetPauseWhilePlaying(false);
            return d;
        }
    }

    // Kept on this device, as in the stable app.
    private const string SpeedKey = "downloads.speed_limit", PauseKey = "downloads.pause_while_playing";

    /// <summary>「播放时暂停下载」: on unless switched off.</summary>
    public bool PauseWhilePlaying => _store.Setting(PauseKey) != "0";

    public async Task SetPauseWhilePlaying(bool on, string dir)
    {
        _store.SetSetting(PauseKey, on ? null : "0");
        await Downloads(dir).SetPauseWhilePlaying(on);
    }

    /// <summary>MB/s; 0 = no limit.</summary>
    public void SetSpeedLimit(uint limit, string dir)
    {
        _store.SetSetting(SpeedKey, limit == 0 ? null : limit.ToString(System.Globalization.CultureInfo.InvariantCulture));
        Downloads(dir).SetSpeedLimit(limit);
    }

    /// <summary>Stops this store's downloader and lets go of the database (tests; the app keeps it for the process).</summary>
    public void CloseDownloads()
    {
        lock (Downloaders)
        {
            if (Downloaders.Remove(_storePath, out var d)) d.Dispose();
        }
    }

    private string Scope(string id)
    {
        var record = _store.Server(id) ?? throw new InvalidOperationException("server gone");
        return VioraEngineMethods.AccountScope(id, record.Kind, record.Username, _userId);
    }

    /// <summary>Starts (or resumes) downloading one version from the signed-in server.</summary>
    public async Task<DownloadEntry> Download(MediaItem item, PlaybackInfo info, MediaSource source, string dir)
    {
        var account = Account;
        var id = ServerId ?? throw new InvalidOperationException("Sign in first.");
        var request = ForPlayback(id, await account.StreamRequest(source, info.PlaySessionId));
        return await Downloads(dir).Add(id, Scope(id), item, source, request);
    }

    /// <summary>Continues a paused or failed download with a fresh address from its own server.</summary>
    public async Task ResumeDownload(DownloadEntry entry, string dir)
    {
        var account = Account;
        if (entry.ServerId != ServerId) throw new InvalidOperationException("先登录这个下载所在的服务器");
        await Downloads(dir).Resume(entry.Id, ForPlayback(entry.ServerId, await account.StreamRequest(entry.Source, null)));
    }

    /// <summary>
    /// The address to give the Windows player. A URL source can't send request headers, so a
    /// stream that needs them (fnOS: Authorization) goes through the engine's loopback relay,
    /// which lives until <see cref="ReleaseRelay"/> or the next playback.
    /// </summary>
    public async Task<string> PlayerUrl(TrialPlayback playback)
    {
        ReleaseRelay();
        // User-Agent / Accept-Language are courtesy; only a stream that needs more (a token) is relayed.
        if (playback.Offline || playback.Headers.Keys.All(k => k.Equals("User-Agent", StringComparison.OrdinalIgnoreCase)
                                                             || k.Equals("Accept-Language", StringComparison.OrdinalIgnoreCase)))
            return playback.Url;
        _relay = await VioraEngineMethods.LocalStream(
            new PlaybackRequest(playback.Url, playback.Headers.Select(h => new Header(h.Key, h.Value)).ToArray()), _identity);
        return _relay.Url();
    }

    private LocalStream? _relay;
    private readonly List<LocalStream> _subtitleRelays = [];

    public void ReleaseRelay()
    {
        _relay?.Stop();
        _relay?.Dispose();
        _relay = null;
        foreach (var r in _subtitleRelays) { r.Stop(); r.Dispose(); }
        _subtitleRelays.Clear();
    }

    /// <summary>SRT / WebVTT / TTML: what the Windows player draws itself.</summary>
    public static bool WindowsShowsSubtitle(string? codec) =>
        codec?.ToLowerInvariant() is "srt" or "subrip" or "vtt" or "webvtt" or "ttml";

    /// <summary>A server subtitle's address for the player (relayed when it needs a token header, like fnOS).</summary>
    public async Task<string> PlayerSubtitleUrl(ServerSubtitle subtitle)
    {
        if (subtitle.Headers.Keys.All(k => k.Equals("User-Agent", StringComparison.OrdinalIgnoreCase)
                                           || k.Equals("Accept-Language", StringComparison.OrdinalIgnoreCase)))
            return subtitle.Url;
        var relay = await VioraEngineMethods.LocalStream(
            new PlaybackRequest(subtitle.Url, subtitle.Headers.Select(h => new Header(h.Key, h.Value)).ToArray()), _identity);
        _subtitleRelays.Add(relay);
        return relay.Url();
    }

    /// <summary>Intro / recap / credits / preview for what is playing (server markers, intro databases, chapter names).</summary>
    public async Task<SkipSegment[]> Segments(TrialPlayback playback, long durationMs)
    {
        if (playback.Offline) return [];
        var result = await Account.Segments(_store, playback.Item, playback.Source.Id, durationMs, Settings.SegmentLookup());
        return result.Segments;
    }

    public static string SkipLabel(SegmentType kind) => kind switch
    {
        SegmentType.Intro => "跳过片头",
        SegmentType.Recap => "跳过前情提要",
        SegmentType.Credits => "跳过片尾",
        _ => "跳过预告",
    };

    /// <summary>A finished download as a local playback (nothing reported to the server).</summary>
    public static TrialPlayback Offline(DownloadEntry entry) => new(
        Caption(entry.Item) + " · 已下载", new Uri(entry.Path).AbsoluteUri, new Dictionary<string, string>(),
        entry.Played ? 0 : entry.PositionMs, entry.Source, null, entry.Item, Offline: true);

    public static string DownloadCaption(DownloadEntry entry)
    {
        var percent = entry.Total is long total && total > 0 ? $" {entry.Received * 100 / total}%" : "";
        var state = entry.State switch
        {
            DownloadState.Queued => "排队中",
            DownloadState.Downloading => "下载中" + percent,
            DownloadState.Paused => "已暂停" + percent,
            DownloadState.Done => "已下载",
            _ => "失败：" + entry.Error,
        };
        return $"{Caption(entry.Item)} · {state}";
    }

    private Dictionary<string, string> Passwords()
    {
        var map = new Dictionary<string, string>();
        foreach (var record in _store.Servers())
            if (_secrets.Get(Pw + record.Id) is { } pw) map[record.Id] = pw;
        return map;
    }

    /// <summary>Signs in and lists the libraries. A failed sign-in keeps no account.</summary>
    public async Task<MediaLibrary[]> SignIn(ServerKind kind, string address, string username, string password)
    {
        SignOut();
        var url = address.Trim().TrimEnd('/');
        var user = username.Trim();
        var next = new ServerAccount(kind, url, user, Named());
        try
        {
            var session = await next.Login(password);
            var libraries = await next.Libraries();
            _account = next;
            _userId = session.UserId;
            ServerId = Remember(kind, url, user, password);
            if (ServerId is not null)
                _secrets.Put(SessionKey + ServerId, JsonSerializer.Serialize(new { userId = session.UserId, token = session.Token }));
            return libraries;
        }
        catch
        {
            next.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Signs in to the last server again without asking: its saved session first (no
    /// password sent), else its saved password. Null when nothing is saved.
    /// </summary>
    public async Task<MediaLibrary[]?> Resume()
    {
        var id = _store.Setting(LastServerKey);
        var record = id is null ? null : _store.Server(id);
        if (id is null || record is null) return null;
        var address = Saved(record).Address;
        string? userId = null, token = null;
        try
        {
            if (_secrets.Get(SessionKey + id) is { } json && JsonNode.Parse(json) is JsonObject o)
            {
                userId = o["userId"]?.GetValue<string>();
                token = o["token"]?.GetValue<string>();
            }
        }
        catch (JsonException) { }
        if (!string.IsNullOrEmpty(userId) && !string.IsNullOrEmpty(token))
        {
            var next = new ServerAccount(record.Kind, address, record.Username, IdentityFor(record));
            try
            {
                await next.Restore(userId, token);
                var libraries = await next.Libraries();
                SignOut();
                _account = next;
                ServerId = id;
                _userId = userId;
                return libraries;
            }
            catch (EngineException.AuthRejected)
            {
                next.Dispose();
                _secrets.Put(SessionKey + id, null);
            }
            catch
            {
                next.Dispose();
                throw;
            }
        }
        var password = _secrets.Get(Pw + id);
        return password is null ? null : await SignIn(record.Kind, address, record.Username, password);
    }

    private ServerAccount Account => _account ?? throw new InvalidOperationException("Sign in first.");

    public Task<MediaItem[]> Items(string libraryId) => Account.LibraryItems(libraryId);

    /// <summary>The WebDAV form as last used; password and passphrase come from the vault.</summary>
    public WebDavConfig WebDav()
    {
        var o = Settings.Read(SettingsSection.Webdav);
        string Text(string key, string fallback = "") =>
            o[key] is JsonValue v && v.TryGetValue<string>(out var t) && t.Length > 0 ? t : fallback;
        return new WebDavConfig(Text("url"), Text("path", "Viora/viora-config.json"), Text("username"),
            _secrets.Get("webdav.password") ?? "", _secrets.Get("webdav.passphrase") ?? "");
    }

    /// <summary>One WebDAV sync of servers and every settings section (the stable app's cloud file).</summary>
    public async Task<SyncOutcome> Sync(WebDavConfig config, SyncMode mode = SyncMode.Auto)
    {
        // Saved first: the WebDAV section is part of what syncs, so the next run sees no change.
        var o = Settings.Read(SettingsSection.Webdav);
        o["url"] = config.Url.Trim();
        o["path"] = config.Path.Trim();
        o["username"] = config.Username.Trim();
        VioraEngineMethods.SettingsSet(_store, SettingsSection.Webdav, o.ToJsonString());
        _secrets.Put("webdav.password", config.Password);
        _secrets.Put("webdav.passphrase", config.Passphrase);
        return await VioraEngineMethods.WebdavSync(_store, config, new Host(this), mode);
    }

    /// <summary>The vault as the sync sees it: server.&lt;id&gt; passwords and the shared keys.</summary>
    private Dictionary<string, string> SyncSecrets()
    {
        var map = new Dictionary<string, string>();
        foreach (var key in _secrets.Keys())
        {
            if (key.StartsWith(SessionKey, StringComparison.Ordinal)) continue;
            if (_secrets.Get(key) is not { } value) continue;
            map[key.StartsWith(Pw, StringComparison.Ordinal) ? "server." + key[Pw.Length..] : key] = value;
        }
        return map;
    }

    /// <summary>
    /// 局域网接收配置 (the stable app's protocol): a phone browser or another Viora sends
    /// servers and settings with the code on screen; merged like a sync, servers kept.
    /// <paramref name="changed"/> and <paramref name="imported"/> run on a background thread.
    /// </summary>
    public Task<LanReceiver> LanReceive(Action changed, Action<string> imported, ushort[]? ports = null) =>
        VioraEngineMethods.LanReceive($"Viora · {Named().DeviceName}", _identity.AppVersion, new LanHandler(this, changed, imported), ports);

    /// <summary>Devices on this network with 接收配置 open.</summary>
    public Task<LanTarget[]> LanDiscover() => VioraEngineMethods.LanDiscover(700, null, null);

    /// <summary>Sends every server and setting to <paramref name="address"/> with the other screen's code.</summary>
    public Task<string> LanSend(string address, string code) => VioraEngineMethods.LanSend(address, code, new Host(this).Payload());

    /// <summary>LAN sync failures are already worded for people: the part after the category.</summary>
    public static string LanMessage(Exception failure)
    {
        var m = failure.Message;
        var i = m.IndexOf(": ", StringComparison.Ordinal);
        return i >= 0 ? m[(i + 2)..] : Describe(failure);
    }

    private sealed class LanHandler(EngineTrialSession session, Action changed, Action<string> imported) : LanImportHandler
    {
        public LanImportReply Import(string payload, string from)
        {
            try
            {
                var summary = new Host(session).Apply(payload, false);
                imported(from.Length == 0 ? summary : $"来自{from}：{summary}");
                return new LanImportReply(true, summary);
            }
            catch (Exception e)
            {
                return new LanImportReply(false, LanMessage(e));
            }
        }

        public void Changed() => changed();
    }

    private sealed class Host(EngineTrialSession session) : SyncHost
    {
        public string Payload() => Payload(Enum.GetValues<SyncSection>());

        public string Payload(SyncSection[] sections) => VioraEngineMethods.SyncBuildPayload(session._store, sections,
            session.SyncSecrets(), $"Windows · {session.Named().DeviceName}");

        public string Apply(string remote, bool replaceServers)
        {
            var applied = VioraEngineMethods.SyncApplyPayload(session._store, remote, session.SyncSecrets(), replaceServers);
            if (applied.Servers is { } merge)
            {
                // A new password makes the old session useless: sign in with the new one next time.
                foreach (var credential in merge.Credentials)
                {
                    session._secrets.Put(Pw + credential.ServerId, credential.Password);
                    session._secrets.Put(SessionKey + credential.ServerId, null);
                }
                foreach (var id in merge.RemovedIds)
                {
                    session._secrets.Put(Pw + id, null);
                    session._secrets.Put(SessionKey + id, null);
                }
            }
            foreach (var (key, value) in applied.Secrets)
                session._secrets.Put(key.StartsWith("server.", StringComparison.Ordinal) ? Pw + key["server.".Length..] : key, value);
            return applied.Summary.Length > 0 ? applied.Summary : "没有变化";
        }
    }

    public static string Describe(SyncOutcome outcome)
    {
        var where = outcome.From is { } from ? $"云端（{from}）" : "云端";
        return outcome.Action switch
        {
            SyncAction.Unchanged => "已是最新",
            SyncAction.Created => "云端还没有配置，已上传本机的服务器和设置",
            SyncAction.Uploaded => "已上传本机的修改",
            SyncAction.Downloaded => $"已从{where}下载：{outcome.Applied}",
            _ => $"已合并{where}的配置并上传：{outcome.Applied}",
        };
    }

    private const int HomeRow = 20;
    /// <summary>The stable app's TMDB shelves on home, in its order (row numbers 3–6, 9).</summary>
    private static readonly (TmdbRow Row, string Title)[] TmdbRows =
        [(TmdbRow.NowPlaying, "正在热映"), (TmdbRow.OnTheAir, "正在播出"), (TmdbRow.TrendingWeek, "本周趋势"),
         (TmdbRow.AnimeToday, "今日动漫"), (TmdbRow.TopRatedTv, "高分剧集")];

    private TmdbConfig TmdbSettingsForEngine()
    {
        var tmdb = Settings.Tmdb;
        var kids = Settings.Parental();
        return new TmdbConfig(tmdb.ApiKey, tmdb.BaseUrl, tmdb.UseProxy ? Settings.ProxyBase : "", kids.Enabled ? kids.MaxAge : null,
            (int)TimeZoneInfo.Local.GetUtcOffset(DateTime.UtcNow).TotalMinutes);
    }

    /// <summary>
    /// The stable app's home. Hero: TMDB 今日趋势 (titles with a backdrop), else the newest
    /// arrivals. Shelves: 继续观看, 最近入库, then the TMDB rows when a TMDB key (own or
    /// built-in) is there. A TMDB title found on this server (local index) plays from it.
    /// </summary>
    public async Task<HomePage> HomePage()
    {
        var account = Account;
        var shelves = new List<HomeShelf>();
        var notes = new List<string>();
        var resume = await account.Resume(HomeRow);
        var latest = await account.Latest(null, HomeRow);
        if (resume.Length > 0) shelves.Add(new HomeShelf("继续观看", resume.Select(i => (HomeTile)new HomeTile.Item(i)).ToList()));
        if (latest.Length > 0) shelves.Add(new HomeShelf("最近入库", latest.Select(i => (HomeTile)new HomeTile.Item(i)).ToList()));
        var hero = new List<HomeTile>();
        var heroBadge = "最近入库";
        TmdbPerson[] people = [];
        TmdbNetwork[] networks = [];
        var config = TmdbSettingsForEngine();
        if (VioraEngineMethods.TmdbEnabled(config))
        {
            var failed = new List<string>();
            using var tmdb = new TmdbClient(_store, _identity, config);
            try
            {
                foreach (var card in (await tmdb.Row(TmdbRow.TrendingDay)).Where(c => !string.IsNullOrEmpty(c.BackdropPath)).Take(8))
                    hero.Add(new HomeTile.Card(card, await OnServer(card)));
                heroBadge = "今日趋势";
            }
            catch (EngineException) { failed.Add("今日推荐"); }
            foreach (var (row, title) in TmdbRows)
            {
                TmdbCard[] cards;
                try { cards = await tmdb.Row(row); }
                catch (EngineException) { failed.Add(title); continue; }
                if (cards.Length == 0) continue;
                var tiles = new List<HomeTile>();
                foreach (var card in cards.Take(HomeRow)) tiles.Add(new HomeTile.Card(card, await OnServer(card)));
                shelves.Add(new HomeShelf(title, tiles));
            }
            try { people = (await tmdb.PopularPeople()).Take(HomeRow).ToArray(); }
            catch (EngineException) { failed.Add("热门人物"); }
            networks = VioraEngineMethods.TmdbNetworks();
            if (failed.Count > 0) notes.Add($"TMDB 暂时读不到：{string.Join("、", failed)}");
        }
        if (hero.Count == 0) hero.AddRange(latest.Take(8).Select(i => (HomeTile)new HomeTile.Item(i)));
        return new HomePage(hero, heroBadge, shelves, notes) { People = people, Networks = networks };
    }

    /// <summary>A person's work on TMDB, each with this server's copy when it has one.</summary>
    public async Task<List<HomeTile>> PersonCredits(long id)
    {
        using var tmdb = new TmdbClient(_store, _identity, TmdbSettingsForEngine());
        var tiles = new List<HomeTile>();
        foreach (var card in (await tmdb.Person(id)).Credits) tiles.Add(new HomeTile.Card(card, await OnServer(card)));
        return tiles;
    }

    /// <summary>A network's shows on TMDB, each with this server's copy when it has one.</summary>
    public async Task<List<HomeTile>> NetworkTitles(long id)
    {
        using var tmdb = new TmdbClient(_store, _identity, TmdbSettingsForEngine());
        var tiles = new List<HomeTile>();
        foreach (var card in await tmdb.Network(id)) tiles.Add(new HomeTile.Card(card, await OnServer(card)));
        return tiles;
    }

    /// <summary>The same home as flat rows (header, then its titles), for the list page.</summary>
    public async Task<List<HomeEntry>> Home()
    {
        var page = await HomePage();
        var output = new List<HomeEntry>();
        foreach (var shelf in page.Shelves)
        {
            output.Add(new HomeEntry.Header(shelf.Title));
            foreach (var tile in shelf.Tiles)
                output.Add(tile switch
                {
                    HomeTile.Item i => new HomeEntry.Item(i.Value),
                    HomeTile.Card c => new HomeEntry.Card(c.Value, c.OnServer),
                    _ => throw new InvalidOperationException(),
                });
        }
        output.AddRange(page.Notes.Select(n => new HomeEntry.Header(n)));
        return output;
    }

    /// <summary>A TMDB image (poster "w342", backdrop "w1280"), through the proxy when that is on.</summary>
    public string TmdbImage(string path, string size) => VioraEngineMethods.TmdbImageUrl(TmdbSettingsForEngine(), path, size);

    /// <summary>A library's own picture (the server page's wide cards); the server sizes it like a poster.</summary>
    public async Task<PlaybackRequest?> LibraryImageRequest(MediaLibrary library, uint width) =>
        _account is null || string.IsNullOrEmpty(library.PrimaryImageTag) ? null
            : await _account.ImageRequest(LibraryAsItem(library), width);

    private static MediaItem LibraryAsItem(MediaLibrary library) => new(library.Id, library.Name, null, ItemKind.Other, null, [], null, null, null, null,
        null, null, null, null, library.PrimaryImageTag, null, null, null, null, null, null, null, null);

    /// <summary>The wide backdrop of a server title, sized on the server.</summary>
    public async Task<PlaybackRequest?> BackdropRequest(MediaItem item, uint width)
    {
        var account = _itemServer.TryGetValue(item.Id, out var other) && _others.TryGetValue(other, out var side) ? side.Account : _account;
        return account is null ? null : await account.BackdropRequest(item, width);
    }

    /// <summary>This server's copy of a TMDB title, through the local index.</summary>
    public async Task<MediaItem?> OnServer(TmdbCard card)
    {
        if (ServerId is not { } id) return null;
        await EnsureIndex();
        var kind = card.IsTv ? ItemKind.Series : ItemKind.Movie;
        return _store.IndexByTmdb(kind, card.Id.ToString(System.Globalization.CultureInfo.InvariantCulture), null)
            .FirstOrDefault(c => c.ServerId == id)?.Item;
    }

    private async Task EnsureIndex()
    {
        var account = Account;
        var id = ServerId ?? throw new InvalidOperationException("Sign in first.");
        var scopes = IndexScopes();
        if (!scopes.TryGetValue(id, out var scope) || _indexed == scope) return;
        // Every known server stays bound, so the current one's sync keeps the others' indexes.
        _store.BindIndexAccounts(scopes);
        await VioraEngineMethods.SyncIndex(_store, account, id, scope, false);
        _indexed = scope;
    }

    /// <summary>Index identity of every saved server whose user is known (signed in now, or a saved session).</summary>
    private Dictionary<string, string> IndexScopes()
    {
        var scopes = new Dictionary<string, string>();
        foreach (var record in _store.Servers().Where(r => r.IndexEnabled))
        {
            var user = record.Id == ServerId ? _userId
                : _others.TryGetValue(record.Id, out var side) ? side.UserId
                : SavedSession(record.Id)?.UserId ?? record.UserId;
            if (record.Id != ServerId && string.IsNullOrEmpty(user)) continue;
            scopes[record.Id] = VioraEngineMethods.AccountScope(record.Id, record.Kind, record.Username, user);
        }
        return scopes;
    }

    private (string UserId, string Token)? SavedSession(string id)
    {
        try
        {
            if (_secrets.Get(SessionKey + id) is { } json && JsonNode.Parse(json) is JsonObject o
                && o["userId"]?.GetValue<string>() is { Length: > 0 } user && o["token"]?.GetValue<string>() is { Length: > 0 } token)
                return (user, token);
        }
        catch (JsonException) { }
        return null;
    }

    /// <summary>Another saved server signed in without asking: saved session, else saved password. Null if neither works.</summary>
    private async Task<(ServerAccount Account, string? UserId)?> OpenSide(ServerRecord record)
    {
        var address = Saved(record).Address;
        if (address.Length == 0) return null;
        if (SavedSession(record.Id) is { } saved)
        {
            var next = new ServerAccount(record.Kind, address, record.Username, IdentityFor(record));
            try
            {
                await next.Restore(saved.UserId, saved.Token);
                await next.Libraries();
                return (next, saved.UserId);
            }
            catch (Exception) { next.Dispose(); }
        }
        if (_secrets.Get(Pw + record.Id) is not { } password) return null;
        var fresh = new ServerAccount(record.Kind, address, record.Username, IdentityFor(record));
        try
        {
            var session = await fresh.Login(password);
            _secrets.Put(SessionKey + record.Id, JsonSerializer.Serialize(new { userId = session.UserId, token = session.Token }));
            return (fresh, session.UserId);
        }
        catch (Exception)
        {
            fresh.Dispose();
            return null;
        }
    }

    private static async Task<T?> WithTimeout<T>(Task<T?> task, TimeSpan limit) where T : struct =>
        await Task.WhenAny(task, Task.Delay(limit)) == task ? await task : null;

    /// <summary>
    /// Signs the other saved servers in (once per session) and refreshes their indexes
    /// when older than six hours. A server that can't be reached in time is left out and
    /// named in <see cref="SearchMissed"/>; the search still runs.
    /// </summary>
    /// <param name="all">Also the servers left out of 聚合搜索: the 搜索 page asks every one.</param>
    private async Task PrepareOtherServers(bool all = false)
    {
        var records = _store.Servers().Where(r => r.IndexEnabled && (all || r.Aggregate) && r.Id != ServerId).ToArray();
        var missed = await SignInOthers(records);
        var scopes = IndexScopes();
        _store.BindIndexAccounts(scopes);
        var syncing = records.Where(r => _others.ContainsKey(r.Id) && scopes.ContainsKey(r.Id)).Select(async record =>
        {
            var at = _store.IndexSyncedAt(record.Id);
            if (at is { } t && DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - t < SideIndexMaxAgeMs) return null;
            var sync = VioraEngineMethods.SyncIndex(_store, _others[record.Id].Account, record.Id, scopes[record.Id], false);
            var done = await Task.WhenAny(sync, Task.Delay(SideTimeout * 4)) == sync && sync.IsCompletedSuccessfully;
            if (!done) _ = sync.ContinueWith(x => _ = x.Exception, TaskScheduler.Default);
            return done || at is not null ? null : (record.Name.Length > 0 ? record.Name : record.Username);
        });
        missed.AddRange((await Task.WhenAll(syncing)).OfType<string>());
        SearchMissed = missed;
    }

    /// <summary>继续观看 first, then what was played recently, without repeats.</summary>
    public async Task<MediaItem[]> History()
    {
        var resume = await Account.Resume(HistoryLimit);
        var seen = new HashSet<string>(resume.Select(i => i.Id));
        var recent = await Account.RecentlyPlayed(HistoryLimit);
        return resume.Concat(recent.Where(i => seen.Add(i.Id))).ToArray();
    }

    public Task<MediaItem[]> Favorites() => Account.Favorites();

    /// <summary>
    /// Title search on the signed-in server through the engine's local index (pinyin
    /// and initials work). The first search of a session brings the index up to date.
    /// </summary>
    public async Task<MediaItem[]> Search(string query)
    {
        var id = ServerId ?? throw new InvalidOperationException("Sign in first.");
        await EnsureIndex();
        await PrepareOtherServers();
        _itemServer.Clear();
        var output = new List<MediaItem>();
        foreach (var title in _store.SearchIndex(query, SearchLimit))
        {
            // The current server's copy when it has one, else a copy on a server signed in now.
            var copy = title.Copies.FirstOrDefault(c => c.ServerId == id) ?? title.Copies.FirstOrDefault(c => _others.ContainsKey(c.ServerId));
            if (copy is null) continue;
            if (copy.ServerId != id) _itemServer[copy.Item.Id] = copy.ServerId;
            output.Add(copy.Item);
        }
        return output.ToArray();
    }

    /// <summary>A poster sized on the server (from the server the title came from, for a search result).</summary>
    public async Task<PlaybackRequest?> PosterRequest(MediaItem item, uint width)
    {
        var account = _itemServer.TryGetValue(item.Id, out var other) && _others.TryGetValue(other, out var side) ? side.Account : _account;
        return account is null ? null : await account.ImageRequest(item, width);
    }

    /// <summary>The other server a search result lives on, or null when it's on the current one.</summary>
    public string? ServerOf(MediaItem item) => _itemServer.TryGetValue(item.Id, out var id) ? id : null;

    public string ServerName(string id) => _store.Server(id) is { } r ? (r.Name.Length > 0 ? r.Name : r.Username) : "";

    /// <summary>
    /// Makes a server signed in for search the current one (the old current one stays
    /// signed in on the side) and lists its libraries.
    /// </summary>
    /// <summary>Every saved server, for 资源库's server cards (name, kind, title counts).</summary>
    public ServerRecord[] Servers() => _store.Servers();

    /// <summary>
    /// 资源库 → a server: the current one as is, a side account (search) by switching, any other
    /// by its saved session or password. Null when nothing saved can sign in.
    /// </summary>
    public async Task<MediaLibrary[]?> OpenServer(string id)
    {
        if (id == ServerId) return await Account.Libraries();
        if (_others.ContainsKey(id)) return await SwitchTo(id);
        var previous = _store.Setting(LastServerKey);
        _store.SetSetting(LastServerKey, id);
        try
        {
            if (await Resume() is { } libraries) return libraries;
        }
        catch
        {
            if (previous is not null) _store.SetSetting(LastServerKey, previous);
            throw;
        }
        if (previous is not null) _store.SetSetting(LastServerKey, previous);
        return null;
    }

    /// <summary>The newest titles of one library, for the server page's 最新 rows.</summary>
    public Task<MediaItem[]> Latest(string libraryId, int count) => Account.Latest(libraryId, count);

    /// <summary>The current server's 继续观看.</summary>
    public Task<MediaItem[]> ResumeItems(int count) => Account.Resume(count);

    public async Task<MediaLibrary[]> SwitchTo(string id)
    {
        if (!_others.Remove(id, out var next)) throw new InvalidOperationException("That server is not signed in.");
        MediaLibrary[] libraries;
        try { libraries = await next.Account.Libraries(); }
        catch { next.Account.Dispose(); throw; }
        if (_account is { } previous && ServerId is { } previousId) _others[previousId] = (previous, _userId);
        else _account?.Dispose();
        _account = next.Account;
        ServerId = id;
        _userId = next.UserId;
        _indexed = null;
        _store.SetSetting(LastServerKey, id);
        foreach (var key in _itemServer.Where(p => p.Value == id).Select(p => p.Key).ToList()) _itemServer.Remove(key);
        return libraries;
    }

    public Task<MediaItem[]> Episodes(MediaItem series) => Account.Episodes(series.Id, null);

    /// <summary>The versions the server offers; at least one, or an error naming the title.</summary>
    public async Task<PlaybackInfo> Versions(MediaItem item)
    {
        var info = await Account.PlaybackInfo(item.Id, true);
        if (info.Sources.Length == 0)
            throw new EngineException.ItemUnavailable($"{item.Name}: the server offers no playable version");
        return info;
    }

    /// <summary>Opens one version from the saved position.</summary>
    public async Task<TrialPlayback> Open(MediaItem item, PlaybackInfo info, MediaSource source)
    {
        var account = Account;
        var request = ForPlayback(ServerId, await account.StreamRequest(source, info.PlaySessionId));
        var resume = item.UserData is { Played: false } data ? Math.Max(0, data.PositionMs) : 0L;
        var subtitles = new List<ServerSubtitle>();
        foreach (var stream in source.Streams)
        {
            if (stream.Kind != StreamKind.Subtitle || !stream.IsExternal || !WindowsShowsSubtitle(stream.Codec)) continue;
            if (await account.SubtitleRequest(source, stream) is not { } sub) continue;
            subtitles.Add(new ServerSubtitle(sub.Url, sub.Headers.ToDictionary(h => h.Name, h => h.Value), stream.Language,
                stream.Title ?? stream.Language ?? $"外挂字幕 {stream.Index}", stream.IsDefault));
        }
        return new TrialPlayback(
            Caption(item), request.Url, request.Headers.ToDictionary(h => h.Name, h => h.Value), resume,
            source, info.PlaySessionId, item, Subtitles: subtitles);
    }

    /// <summary>The same version transcoded to H.264/AAC (for files Windows can't decode).</summary>
    public async Task<TrialPlayback> Transcoded(TrialPlayback playback, long atMs)
    {
        var request = ForPlayback(ServerId, await Account.TranscodeRequest(playback.Source, playback.PlaySessionId, null, 0));
        return playback with
        {
            Url = request.Url,
            Headers = request.Headers.ToDictionary(h => h.Name, h => h.Value),
            StartMs = Math.Max(0, atMs),
        };
    }

    /// <summary>A title's details: the server's facts, TMDB (overview, cast) and external ratings when available.</summary>
    public async Task<(string Title, List<string> Lines)> Detail(MediaItem item)
    {
        var lines = new List<string>();
        var facts = new List<string?>
        {
            item.Year?.ToString(),
            item.RuntimeMs is > 0 and var ms ? $"{ms / 60_000} 分钟" : null,
            item.OfficialRating,
            item.CommunityRating is double cr && cr > 0 ? $"服务器评分 {cr:0.0}" : null,
            item.Genres.Length > 0 ? string.Join(" / ", item.Genres) : null,
        }.Where(f => !string.IsNullOrEmpty(f)).ToList();
        if (facts.Count > 0) lines.Add(string.Join(" · ", facts));
        var overview = item.Overview?.Trim() ?? "";
        var config = TmdbSettingsForEngine();
        if (long.TryParse(item.TmdbId, out var tmdbId) && item.Kind != ItemKind.Episode && VioraEngineMethods.TmdbEnabled(config))
        {
            try
            {
                using var tmdb = new TmdbClient(_store, _identity, config);
                var d = await tmdb.Title(item.Kind == ItemKind.Series, tmdbId);
                if (!string.IsNullOrWhiteSpace(d.Tagline)) lines.Add($"「{d.Tagline}」");
                if (overview.Length == 0) overview = d.Card.Overview;
                if (d.Cast.Length > 0)
                    lines.Add("演员：" + string.Join("、", d.Cast.Take(8).Select(p => p.Name + (string.IsNullOrWhiteSpace(p.Role) ? "" : $"（{p.Role}）"))));
                if (d.Seasons is { } seasons) lines.Add($"共 {seasons} 季");
            }
            catch (Exception e) when (e is EngineException or ObjectDisposedException)
            {
                System.Diagnostics.Debug.WriteLine($"detail tmdb: {e.GetType().Name}");
            }
        }
        var ratings = await Ratings(item);
        if (ratings.Count > 0) lines.Add("评分：" + string.Join("　", ratings));
        if (overview.Length > 0) lines.Add(overview);
        return (Caption(item), lines);
    }

    /// <summary>TMDB cast (with photos) and 相似推荐 for the detail page's rows; empty without TMDB.</summary>
    public async Task<(TmdbPerson[] Cast, List<HomeTile> Similar, string? Logo)> DetailRows(MediaItem item)
    {
        var config = TmdbSettingsForEngine();
        if (!long.TryParse(item.TmdbId, out var tmdbId) || item.Kind == ItemKind.Episode || !VioraEngineMethods.TmdbEnabled(config))
            return ([], [], null);
        using var tmdb = new TmdbClient(_store, _identity, config);
        var d = await tmdb.Title(item.Kind == ItemKind.Series, tmdbId);
        var similar = new List<HomeTile>();
        foreach (var card in d.Recommendations) similar.Add(new HomeTile.Card(card, await OnServer(card)));
        return (d.Cast, similar, string.IsNullOrWhiteSpace(d.LogoPath) ? null : d.LogoPath);
    }

    private async Task<List<string>> Ratings(MediaItem item) =>
        (await RatingsOf(item)).Select(r => $"{RatingLabel(r.Source)} {r.Formatted}").ToList();

    private static RatingQuery? RatingQueryOf(MediaItem item, MediaItem? series)
    {
        RatingKind? kind = item.Kind switch
        {
            ItemKind.Movie => RatingKind.Movie,
            ItemKind.Series => RatingKind.Series,
            ItemKind.Episode => RatingKind.Episode,
            _ => null,
        };
        if (kind is not { } k || (item.ImdbId ?? item.TmdbId ?? series?.ImdbId ?? series?.TmdbId) is null) return null;
        var episode = k == RatingKind.Episode;
        return new RatingQuery(k, item.ImdbId, long.TryParse(item.TmdbId, out var t) ? t : null,
            series?.ImdbId, long.TryParse(series?.TmdbId, out var st) ? st : null,
            episode ? item.SeasonNumber : null, episode ? item.EpisodeNumber : null);
    }

    public static string RatingLabel(RatingSource source) => source switch
    {
        RatingSource.Imdb => "IMDb",
        RatingSource.RottenTomatoes => "烂番茄",
        RatingSource.Metacritic => "Metacritic",
        _ => "Trakt",
    };

    /// <summary>Adds to or removes from the server's favorites (Plex servers have none).</summary>
    public Task SetFavorite(MediaItem item, bool favorite) => Account.SetFavorite(item.Id, favorite);

    /// <summary>Marks watched or unwatched on the server.</summary>
    public Task SetPlayed(MediaItem item, bool played) => Account.SetPlayed(item.Id, played);

    public Task Report(ReportKind kind, TrialPlayback playback, long positionMs, bool paused) =>
        playback.Offline ? Task.CompletedTask
            : Reported(kind, playback, positionMs, paused);

    private Task Reported(ReportKind kind, TrialPlayback playback, long positionMs, bool paused)
    {
        // The server may not say when a title was watched (fnOS): this device's own time fills in.
        if (kind != ReportKind.Progress && ServerId is { } here)
            _store.RecordPlayed(Scope(here), playback.Item.Id, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        return Account.Report(kind, playback.Source, Math.Max(0, positionMs), playback.PlaySessionId, paused);
    }

    public void SignOut()
    {
        _account?.Dispose();
        _account = null;
        foreach (var side in _others.Values) side.Account.Dispose();
        _others.Clear();
        _opening.Clear();
        _itemServer.Clear();
        ServerId = null;
        _userId = null;
        _indexed = null;
    }

    /// <summary>Signs out and forgets the saved password and session of the current (or last) server.</summary>
    public void ForgetCurrent()
    {
        if ((ServerId ?? _store.Setting(LastServerKey)) is { } id)
        {
            _secrets.Put(Pw + id, null);
            _secrets.Put(SessionKey + id, null);
        }
        SignOut();
    }

    public void Dispose()
    {
        StopAutoSync();
        SignOut();
        _store.Dispose();
    }

    /// <summary>Adds or updates the server with the sync merge rules, so a synced copy is not duplicated.</summary>
    private string? Remember(ServerKind kind, string address, string username, string password)
    {
        var server = new JsonArray(new JsonObject
        {
            ["type"] = kind.ToString().ToLowerInvariant(),
            ["name"] = "",
            ["lines"] = new JsonArray(new JsonObject { ["name"] = "主线路", ["url"] = address }),
            ["username"] = username,
            ["password"] = password,
        });
        VioraEngineMethods.SyncMergeServers(_store, server.ToJsonString(), Passwords(), false);
        var id = _store.Servers().FirstOrDefault(r =>
            r.Kind == kind && r.Username == username &&
            r.Lines.Any(l => string.Equals(l.Url.TrimEnd('/'), address.TrimEnd('/'), StringComparison.OrdinalIgnoreCase)))?.Id;
        if (id is null) return null;
        // A Plex account token (PIN sign-in) is not a password to sync.
        _secrets.Put(Pw + id, kind != ServerKind.Plex || username.Length > 0 ? password : null);
        _store.SetSetting(LastServerKey, id);
        return id;
    }

    public static string Caption(MediaItem item) =>
        item.Kind == ItemKind.Episode && item.EpisodeNumber is { } e
            ? $"S{item.SeasonNumber ?? 0}E{e} {item.Name}"
            : item.Year is { } y ? $"{item.Name} ({y})" : item.Name;

    /// <summary>A Chinese headline plus the engine's detail text.</summary>
    public static string Describe(Exception failure) => failure switch
    {
        EngineException.AuthRejected => "用户名或密码不对",
        EngineException.InvalidAddress e => $"地址不对：{e.Message}",
        EngineException.Timeout => "连接超时，检查地址和网络",
        EngineException.Transport e => $"连不上服务器：{e.Message}",
        EngineException.ItemUnavailable e => $"找不到这个条目：{e.Message}",
        EngineException.Unsupported e => $"这个服务器不支持：{e.Message}",
        EngineException.ServerException e => $"服务器出错：{e.Message}",
        EngineException e => $"出错了：{e.GetType().Name} {e.Message}",
        FormException => failure.Message,
        _ => $"出错了：{failure.Message}",
    };
}
