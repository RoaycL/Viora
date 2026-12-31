// Rust engine adapter shared by the Windows shell and the cross-platform loopback test.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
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

// Snapshots and progress arrive on different paths. A legitimate restart can
// decrease the byte count, so order them by the transfer sequence instead.
internal readonly record struct DownloadPulse(string Id, long AddedMs, ulong Sequence, long Received, long? Total)
{
    internal DownloadEntry Merge(DownloadEntry row) =>
        row.State == DownloadState.Downloading && row.Id == Id && row.AddedMs == AddedMs && Sequence > row.ProgressSeq
            ? row with { ProgressSeq = Sequence, Received = Received, Total = Total } : row;
}

/// <summary>One stream for the system player plus what the progress reports need.</summary>
internal sealed record TrialPlayback(
    string Title, string Url, IReadOnlyDictionary<string, string> Headers, long StartMs,
    MediaSource Source, string? PlaySessionId, MediaItem Item, PlaybackSession? Session, DownloadEntry? Download = null,
    IReadOnlyList<ServerSubtitle>? Subtitles = null, ServerAccount? Restored = null)
{
    public bool Offline => Download is not null;
    public string ServerId => Download?.ServerId ?? Session?.ServerId ?? throw new FormException("播放来源已失效");
}

/// <summary>One version selection. Switching the shell's server cannot redirect its requests
/// or let an old window's stop callback shut down the next stream.</summary>
internal sealed class PlaybackSession(string server, ServerAccount account, MediaItem item, PlaybackInfo info, ClientIdentity identity, ServerAccount? origin) : IDisposable
{
    public ServerAccount? Origin => origin;
    public string ServerId => server;
    public ServerAccount Account => account;
    public MediaItem Item => item;
    public PlaybackInfo Info => info;
    public bool ExplicitVersion { get; set; }
    public bool RememberChoice { get; set; } = true;
    public string? LineId { get; init; }
    // A temporary route belongs to this viewing only. Never replace the shell's
    // login, persist an automatic fallback or close a still playing stream.
    public ServerAccount? Route { get; init; }
    public ServerAccount Transport => Route ?? Account;
    public bool InfoCacheHit { get; init; }
    private PreparedHead? _head;
    public PreparedHead? Head { init => _head = value; }
    public long InfoReady { get; } = Environment.TickCount64;
    public MediaSource[] Sources => info.Sources;
    private readonly List<LocalStream> _relays = [];
    private volatile bool _closed;

    public void RequireOpen() => ObjectDisposedException.ThrowIf(_closed, this);

    // The relay records a 429 against its upstream URL, not the localhost
    // address handed to mpv. A decoder fallback keeps the original session.
    private string? _transcodeSource;

    public async Task<string> TranscodeAddress(TrialPlayback fallback)
    {
        var address = await Address(fallback.Url, fallback.Headers);
        _transcodeSource = fallback.Url;
        return address;
    }

    public uint RetrySeconds(string direct, bool transcoded) =>
        VioraEngineMethods.StreamRetrySeconds(transcoded ? _transcodeSource ?? direct : direct);

    public async Task<string> VideoAddress(TrialPlayback playback)
    {
        RequireOpen();
        var head = Interlocked.Exchange(ref _head, null);
        if (head is not null && ReferenceEquals(playback.Session, this) &&
            head.Match(playback, Environment.TickCount64) is { } prefix)
        {
            try { return Retain(await VioraEngineMethods.PreloadedStream(head.Request, identity, prefix)); }
            catch (EngineException e)
            {
                AppLog.Write($"operation=preload stage=relay outcome=miss errorCode={e.GetType().Name}");
            }
        }
        return await Address(playback.Url, playback.Headers);
    }

    // Windows can't send token headers itself. Both the video and its external subtitles
    // keep their relays through a transcode and let go of them together on stop.
    public async Task<string> Address(string url, IReadOnlyDictionary<string, string> headers)
    {
        RequireOpen();
        if (headers.Keys.All(k => k.Equals("User-Agent", StringComparison.OrdinalIgnoreCase)
                               || k.Equals("Accept-Language", StringComparison.OrdinalIgnoreCase))) return url;
        var relay = await VioraEngineMethods.LocalStream(
            new PlaybackRequest(url, headers.Select(h => new Header(h.Key, h.Value)).ToArray()), identity);
        return Retain(relay);
    }

    private string Retain(LocalStream relay)
    {
        lock (_relays)
        {
            if (!_closed)
            {
                _relays.Add(relay);
                return relay.Url();
            }
        }
        relay.Dispose();
        throw new ObjectDisposedException(nameof(PlaybackSession));
    }

    public void Dispose()
    {
        lock (_relays)
        {
            _closed = true;
            _head = null;
            // The last UniFFI handle drops LocalStream, which stops the listener.
            foreach (var relay in _relays) relay.Dispose();
            _relays.Clear();
            Route?.Dispose();
        }
    }
}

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
    private volatile string? _indexed;
    private const string Pw = "pw.";
    private const string SessionKey = "session.";

    private readonly Store _store;
    private readonly ISecretVault _secrets;
    private readonly ClientIdentity _identity;
    private ServerAccount? _account;
    // A cold restore may still be waiting when SignOut sees a null account.
    private volatile object _loginScope = new();
    /// <summary>Other saved servers signed in for a search across servers: id to (account, user id).</summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, (ServerAccount Account, string? UserId)> _others = new();
    private static readonly TimeSpan SideTimeout = TimeSpan.FromSeconds(8);
    private static readonly long SideIndexMaxAgeMs = (long)TimeSpan.FromHours(6).TotalMilliseconds;

    /// <summary>Servers the last search couldn't reach, by name.</summary>
    public IReadOnlyList<string> SearchMissed { get; private set; } = [];

    public string? ServerId { get; private set; }

    /// <summary>Proxy, UA, TMDB, subtitles, ratings, kids mode: the stable app's settings, in the engine.</summary>
    public EngineSettings Settings { get; }

    /// <summary>The display version, including the beta suffix used to compare release tags.</summary>
    public string AppVersion => _identity.AppVersion;
    private readonly string _deviceName;

    private readonly string _storePath;

    public string? MigrationNotice { get; }
    private readonly bool _existingNative;

    public EngineTrialSession(string storePath, string appVersion, string deviceName, ISecretVault secrets, string? flutterPrefs = null)
    {
        _storePath = storePath;
        // Preview, beta and stable share this database. Flutter and native
        // builds have shipped with identical version numbers.
        _existingNative = new FileInfo(storePath) is { Exists: true, Length: > 0 };
        AppLog.Listen();
        _store = Store.Open(storePath);
        AppLog.Observe(_store);
        _secrets = secrets;
        _deviceName = deviceName;
        // Import the old device id before generating one. The parental PIN
        // and the first screen's filtering depend on it.
        if (flutterPrefs is not null) MigrationNotice = ImportStableOnce(flutterPrefs);
        Settings = new EngineSettings(_store, secrets, _store.DeviceId());
        Settings.ApplyParental();
        _identity = new ClientIdentity(
            ClientName: "Viora Windows", DeviceName: deviceName, InstallId: _store.DeviceId(),
            AppVersion: appVersion, UserAgent: $"Viora/{appVersion} (Windows)");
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
        if (id is null || await Probe(id, 4000) is not { } updated) return null;
        return (updated, updated.Lines);
    }

    /// <summary>Picks a line (null = automatic, the fastest); the next sign-in uses it.</summary>
    public void ChooseLine(string? lineId)
    {
        var id = ServerId ?? _store.Setting(LastServerKey);
        if (id is not null) ChooseLine(id, lineId);
    }

    // ---- One-time migration from Flutter. ----

    /// <summary>Where the stable Windows app keeps its settings (%APPDATA%\Viora\Viora).</summary>
    public static string StablePrefsPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Viora", "Viora", "shared_preferences.json");

    private const string StableImportedKey = "stable.imported";
    private const string MigrationPendingKey = "stable.migration.pending";
    private const string MediaImportedKey = "stable.localMedia.v1";

    [DllImport("shell32.dll", ExactSpelling = true)]
    private static extern int SHGetKnownFolderPath(in Guid folder, uint flags, IntPtr token, out IntPtr path);

    /// <summary>Only the replacement app takes ownership of the stable app's offline files.
    /// Resolve Downloads through the shell because it can be relocated to a different drive.</summary>
    public void ImportStableMedia()
    {
        if (!OfficialBuild || !OperatingSystem.IsWindows() || _store.Setting(MigrationPendingKey) != "media") return;
        _ = Task.Run(() =>
        {
            try
            {
                if (_store.Setting(MediaImportedKey) is not null)
                {
                    _store.SetSetting(MigrationPendingKey, null);
                    return;
                }
                var prefs = StablePrefsPath;
                var support = Path.GetDirectoryName(prefs)!;
                var index = Path.Combine(support, "downloads.json");
                var roots = new List<string> { Path.Combine(support, "Viora") };
                var downloads = new Guid("374DE290-123F-4565-9164-39C4925E467B");
                // A redirected volume can be offline. Ask for its configured location without probing it.
                const uint KF_FLAG_DONT_VERIFY = 0x00004000;
                var result = SHGetKnownFolderPath(in downloads, KF_FLAG_DONT_VERIFY, IntPtr.Zero, out var path);
                try
                {
                    if (result == 0 && Marshal.PtrToStringUni(path) is { Length: > 0 } folder && Path.IsPathFullyQualified(folder))
                        roots.Add(Path.Combine(folder, "Viora"));
                    else if (File.Exists(index))
                        // Never let Rust commit the one-time import with only the fallback root.
                        throw new DriveNotFoundException("The configured Downloads folder could not be resolved.");
                }
                finally { Marshal.FreeCoTaskMem(path); }
                var message = _store.ImportLegacyMedia(prefs, index, roots.ToArray());
                _store.SetSetting(MigrationPendingKey, null);
                if (message is not null) WarnPlayback(message);
            }
            catch (ObjectDisposedException) { /* Closed while the worker was queued. */ }
            catch (Exception e)
            {
                AppLog.Write($"operation=stableMediaImport outcome=failed errorCode={e.GetType().Name}");
                WarnPlayback("旧版标记和离线下载导入失败，原文件保留，下次启动重试");
            }
        });
    }

    /// <summary>Only the first native launch or an interrupted migration may read legacy files.</summary>
    internal string? ImportStableOnce(string path, IReadOnlyDictionary<string, string>? vault = null)
    {
        if (_store.Setting(StableImportedKey) is not null || _store.Setting(MediaImportedKey) is not null ||
            _existingNative && _store.Setting(MigrationPendingKey) != "settings") return null;
        if (!File.Exists(path)) return null;
        try
        {
            _store.SetSetting(MigrationPendingKey, "settings");
            var prefs = File.ReadAllText(path);
            using var json = JsonDocument.Parse(prefs);
            var root = json.RootElement;
            if (root.ValueKind != JsonValueKind.Object) throw new JsonException();
            if (!root.EnumerateObject().Any(p => p.Name.StartsWith("flutter.viora.", StringComparison.Ordinal) ||
                p.Name.StartsWith("flutter.update.", StringComparison.Ordinal) || p.Name == "flutter.segments.settings.v1"))
            {
                _store.SetSetting(MigrationPendingKey, null);
                return null;
            }
            if (root.TryGetProperty("flutter.viora.config.v1", out var config) && config.ValueKind != JsonValueKind.String)
                throw new JsonException();
            vault ??= StableVault.Read(Path.Combine(Path.GetDirectoryName(path)!, StableVault.FileName));
            var message = Import(prefs, root, vault);
            _store.SetSetting(MigrationPendingKey, OfficialBuild ? "media" : null);
            _store.SetSetting(StableImportedKey, "1");
            return message;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or EngineException or JsonException)
        {
            AppLog.Write($"operation=stableImport stage=read outcome=failed errorCode={e.GetType().Name}");
            return "旧版配置导入失败，原文件已保留，下次启动会重试";
        }
    }

    /// <summary>
    /// Imports servers, settings, play times and unsent reports (existing ones stay), and moves the
    /// passwords, sign-ins and keys into the vault: from the file, or from the stable app's
    /// credential store beside it. A server without any asks for the password.
    /// </summary>
    private string? Import(string prefs, JsonElement root, IReadOnlyDictionary<string, string> vault)
    {
        // Credential Manager can reject a write without the vault adapter throwing.
        // Keep migration pending unless the exact value is readable afterwards.
        bool SaveMissing(string key, string value)
        {
            if (!string.IsNullOrEmpty(_secrets.Get(key))) return false;
            _secrets.Put(key, value);
            if (_secrets.Get(key) == value) return true;
            AppLog.Write("operation=stableImport stage=vault outcome=failed errorCode=WriteNotConfirmed");
            throw new IOException("The imported credential was not saved");
        }

        var summary = _store.ImportFlutterPrefs(prefs, new Dictionary<string, string>(vault));
        ImportPins(root);
        var moved = 0;
        HashSet<string> signedIn = [], wanting = [];
        foreach (var secret in summary.Secrets)
        {
            if (secret.Field == "token")
            {
                // Still signed in where the stable app was; a refused token falls back to the password.
                if (secret is { ServerId: { } server, Value: { Length: > 0 } token } && _store.Server(server)?.UserId is { Length: > 0 } user)
                {
                    if (SaveMissing(SessionKey + server, JsonSerializer.Serialize(new { userId = user, token })) || SavedSession(server)?.UserId == user)
                        signedIn.Add(server);
                }
                continue;
            }
            var key = secret.Field switch
            {
                "password" when secret.ServerId is { } id => Pw + id,
                "webdav_password" => "webdav.password",
                "webdav_passphrase" => "webdav.passphrase",
                "opensubtitles_password" => EngineSettings.OsPassword,
                "tmdb_api_key" => EngineSettings.TmdbKey,
                "assrt_token" => EngineSettings.AssrtToken,
                "danmaku_servers" => EngineSettings.DanmakuServers,
                { } own when own.StartsWith("segments.", StringComparison.Ordinal) || own.StartsWith("ratings.", StringComparison.Ordinal) => own,
                _ => null,
            };
            if (key is null) continue;
            if (secret.Value is { Length: > 0 } value)
            {
                if (SaveMissing(key, value)) moved++;
            }
            else if (secret is { Field: "password", ServerId: { } id }) wanting.Add(id);
        }
        // The app opens on an imported server.
        if (_store.Setting(LastServerKey) is null && _store.Servers().FirstOrDefault() is { } first) _store.SetSetting(LastServerKey, first.Id);
        if (summary.ServersAdded + summary.Settings + summary.PlayTimes + summary.PendingReports == 0 && moved == 0) return null;
        var parts = new List<string> { $"服务器 {summary.ServersAdded} 台" };
        if (summary.ServersSkipped > 0) parts.Add($"已有的 {summary.ServersSkipped} 台没动");
        parts.Add($"设置 {summary.Settings} 项");
        if (summary.PlayTimes > 0) parts.Add($"播放时间 {summary.PlayTimes} 条");
        if (moved > 0) parts.Add($"{moved} 个密码或 Key 已存进凭据管理器");
        var text = "已从旧版 Viora 导入：" + string.Join("，", parts);
        // Some have no password at all (Plex, or an account without one): being signed in is enough.
        wanting.ExceptWith(signedIn);
        if (wanting.Count > 0) text += $"。{wanting.Count} 台服务器的密码没能读出来，登录时再输一次";
        return text;
    }

    // Only official packages may offer GitHub installers. A preview with no manifest stays offline.
#if VIORA_RELEASE
    public static bool OfficialBuild => true;
#else
    public static bool OfficialBuild => false;
#endif
    public bool HasUpdateSource => OfficialBuild || UpdateManifest.Length > 0;

    private const string UpdateManifestKey = "update.manifest_url";
    private const string UpdateBetaKey = "update.include_beta";

    public string UpdateManifest
    {
        get => _store.Setting(UpdateManifestKey)?.Trim() ?? "";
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
        if (manifest.Length == 0 && !OfficialBuild) throw new InvalidOperationException("预览版需要先在「接口与网络」填写更新地址");
        var current = VioraEngineMethods.AppVersionParse(_identity.AppVersion)
                      ?? throw new InvalidOperationException($"读不出这个版本号：{_identity.AppVersion}");
        return await VioraEngineMethods.UpdateCheck(_identity,
            new UpdateConfig("RoaycL", "Viora", manifest, UpdateBeta, Settings.ProxyBase, UpdateProxied), UpdatePlatform.Windows, null, current);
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
        if (!Settings.Danmaku.Enabled) return null;
        var target = VioraEngineMethods.DanmakuTarget(playback.ServerId, playback.Item);
        if ((await InitialDanmaku(playback, target))?.Track is not { Comments.Length: > 0 } track) return null;
        return (track, DanmakuShiftOf(target));
    }

    public static bool HasComments(TrialPlayback playback) =>
        playback.Download?.Attachments.Any(a => a is { Role: AttachmentRole.Danmaku, State: AttachmentState.Ready }) == true;

    public async Task<DanmakuReport?> InitialDanmaku(TrialPlayback playback, DanmakuTarget target)
    {
        if (playback.Download is { } file && HasComments(playback))
            return new DanmakuReport(await _store.DownloadComments(file.Id, file.AddedMs), []);
        return await MatchDanmaku(target);
    }

    public async Task<DanmakuReport?> MatchDanmaku(DanmakuTarget target, bool ignoreChoice = false, string[]? retry = null)
    {
        if (DanmakuSources() is not { } config) return null;
        return await VioraEngineMethods.DanmakuReport(_store, config, target, ignoreChoice, retry ?? []);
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
        // The sources know an episode by its series' ids and its numbers, never by the episode's own id.
        var title = episode ? null : item;
        if (episode && item.SeriesId is { } series && !playback.Offline)
        {
            try { title = await Owner(playback).Item(series); }
            catch (EngineException e) { System.Diagnostics.Debug.WriteLine($"series: {e.GetType().Name}"); }
        }
        var query = new SubtitleQuery(
            episode ? item.SeriesName ?? title?.Name ?? item.Name : item.Name, title?.OriginalTitle, title?.Year,
            long.TryParse(title?.TmdbId, out var tmdb) ? tmdb : null, title?.ImdbId,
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
    internal (object, object, string) DownloadAudience => (_loginScope, _feedAudience, Settings.ParentalScope);

    internal DownloadEntry? CurrentDownload(string dir, DownloadEntry shown)
    {
        var current = Downloads(dir).Find(shown.ServerId, shown.Item.Id, shown.Account, shown.Source.Id);
        return current?.Id == shown.Id && current.AddedMs == shown.AddedMs &&
            AllowsDownload(current, Settings.Parental(), new()) ? current : null;
    }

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

    /// <summary>SRT / WebVTT / TTML: what the Windows player draws itself.</summary>
    public static bool WindowsShowsSubtitle(string? codec) =>
        codec?.ToLowerInvariant() is "srt" or "subrip" or "vtt" or "webvtt" or "ttml";

    // Local only. A slow store must not delay opening the file.
    public async Task<SkipSegment?> StartupIntro(TrialPlayback playback)
    {
        var (server, item, source) = (playback.ServerId, playback.Item, playback.Source);
        var length = source.RuntimeMs is > 0 ? source.RuntimeMs : item.RuntimeMs;
        if (length is not > 0 || item.Kind is not (ItemKind.Movie or ItemKind.Episode)) return null;
        var modes = Player.Skips;
        if (modes.Intro != SkipMode.Auto) return null;
        var account = PlaybackAccount(playback);
        return await Task.Run(async () =>
        {
            var mark = Mark(server, item);
            SkipSegment[] cached = [];
            try { if (account is not null) cached = await account.CachedSegments(_store, item, source.Id, length.Value, Settings.SegmentLookup()); }
            catch (EngineException) { /* Manual marks still apply. */ }
            using var session = modes.Session(item);
            session.SetSegments(mark.Over(cached, length.Value).ToArray());
            return session.AutoIntro();
        }).WaitAsync(TimeSpan.FromMilliseconds(500));
    }

    /// <summary>Intro / recap / credits / preview for what is playing (server markers, intro databases, chapter names).</summary>
    public async Task<SkipSegment[]> Segments(TrialPlayback playback, long durationMs)
    {
        if (PlaybackAccount(playback) is not { } account) return [];
        var config = Settings.SegmentLookup();
        if (playback.Offline)
        {
            var cached = await account.CachedSegments(_store, playback.Item, playback.Source.Id, durationMs, config);
            if (cached.Length > 0) return cached;
        }
        var result = await account.Segments(_store, playback.Item, playback.Source.Id, durationMs, config);
        return result.Segments;
    }

    public static string SkipLabel(SegmentType kind) => kind switch
    {
        SegmentType.Intro => "跳过片头",
        SegmentType.Recap => "跳过前情提要",
        SegmentType.Credits => "跳过片尾",
        _ => "跳过预告",
    };

    /// <summary>A local file keeps the original server, item and version for reporting.</summary>
    public static TrialPlayback Offline(DownloadEntry entry) => new(
        Caption(entry.Item) + " · 已下载", new Uri(entry.Path).AbsoluteUri, new Dictionary<string, string>(),
        entry.Played ? 0 : entry.PositionMs, entry.Source, null, entry.Item, Session: null, Download: entry,
        Subtitles: entry.Attachments.Where(a => a is { State: AttachmentState.Ready, LocalPath: not null } && a.Role != AttachmentRole.Danmaku)
            .OrderBy(a => a.Role).Select(a => new ServerSubtitle(new Uri(a.LocalPath!).AbsoluteUri, new Dictionary<string, string>(),
                a.Language, a.Role == AttachmentRole.Primary ? "离线主字幕" : "离线副字幕", a.Role == AttachmentRole.Primary)).ToArray());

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
            var id = Remember(kind, url, user, password);
            if (id is not null)
            {
                _secrets.Put(SessionKey + id, JsonSerializer.Serialize(new { userId = session.UserId, token = session.Token }));
                // The index and manual marks must agree on the same signed-in account.
                Change(id, record => record with { UserId = session.UserId });
            }
            (_account, _userId, ServerId) = (next, session.UserId, id);
            if (id is not null) _ = ReplayPlayback(id, next);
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
    public Task<MediaLibrary[]?> Resume() => _store.Setting(LastServerKey) is { } id
        ? OpenSaved(id) : Task.FromResult<MediaLibrary[]?>(null);

    private async Task<MediaLibrary[]?> OpenSaved(string id)
    {
        if (Record(id) is not { } record) return null;
        var previous = _account;
        var scope = _loginScope;
        bool Current() => scope == _loginScope && ReferenceEquals(previous, _account) && SameConfiguration(record, Record(id));
        if (await OpenSide(record, Current, primary: true) is not { } opened) return null;
        lock (_probes)
        {
            if (!Current())
            {
                opened.Account.Dispose();
                return null;
            }
            SignOut();
            Take(id, opened.Account, opened.UserId);
            return opened.Libraries;
        }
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
        // Move the UniFFI future poll and SyncHost.Apply callbacks off the UI context.
        return await Task.Run(() => VioraEngineMethods.WebdavSync(_store, config, new Host(this), mode));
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

    // LAN, file and WebDAV imports bypass local edits. Refresh the shell without queuing another sync.
    public event Action? ServersImported;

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
            if (applied.Servers is not null) session.ServersImported?.Invoke();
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

    /// <summary>A TMDB image (poster "w342", backdrop "w1280"), through the proxy when that is on.</summary>
    public string TmdbImage(string path, string size) => VioraEngineMethods.TmdbImageUrl(TmdbSettingsForEngine(), path, size);

    private static MediaItem LibraryAsItem(MediaLibrary library) => new(library.Id, library.Name, null, ItemKind.Other, null, [], null, null, null, null,
        null, null, null, null, library.PrimaryImageTag, null, null, null, null, null, null, null, null);

    // Home and search may resume together. Share their automatic refresh only
    // for this exact login; a manual full sync still supersedes it.
    private readonly Dictionary<(ServerAccount, string), Lazy<Task<IndexSync>>> _refreshing = new();
    // A sync holds a complete snapshot through validation and commit. Keep
    // sign-in, live search and playback independent of the bulk-read budget.
    private const int IndexConcurrency = 2;
    private readonly System.Threading.SemaphoreSlim _indexSlots = new(IndexConcurrency, IndexConcurrency);

    // An automatic refresh that failed (server down, 522, a page it can't
    // read) waits before the next page visit tries again: every Home, search
    // or player return used to start another 20 s request against the same
    // server. Manual syncs from settings always run.
    private readonly Dictionary<string, (long Until, long Delay)> _indexBackoff = new();
    private static readonly long IndexRetryFirstMs = (long)TimeSpan.FromMinutes(2).TotalMilliseconds;
    private static readonly long IndexRetryMaxMs = (long)TimeSpan.FromMinutes(30).TotalMilliseconds;

    private bool IndexBackingOff(string scope)
    {
        lock (_refreshing)
            return _indexBackoff.TryGetValue(scope, out var b) && b.Until > Environment.TickCount64;
    }

    private void IndexFailed(string scope, Exception error)
    {
        long delay;
        lock (_refreshing)
        {
            delay = _indexBackoff.TryGetValue(scope, out var b) ? Math.Min(b.Delay * 2, IndexRetryMaxMs) : IndexRetryFirstMs;
            _indexBackoff[scope] = (Environment.TickCount64 + delay, delay);
        }
        AppLog.Write($"operation=sync_index stage=backoff retryInMs={delay} errorCode={error.GetType().Name}");
    }

    private Task<IndexSync> RefreshIndex(ServerAccount account, string id, string scope, bool full = false, bool automaticPrimary = false,
        bool manual = false)
    {
        var key = (account, scope);
        Lazy<Task<IndexSync>>? request = null;
        lock (_refreshing)
        {
            if (!manual && !full && !_refreshing.ContainsKey(key) && IndexBackingOff(scope))
                return Task.FromResult(new IndexSync(false, 0, false));
            // The bind in EnsureIndex may have overlapped another completed sync.
            // Manual incremental requests must still run after an automatic one.
            if (automaticPrimary && _indexed == scope) return Task.FromResult(new IndexSync(false, 0, false));
            if (!full && _refreshing.TryGetValue(key, out var current)) request = current;
            else _refreshing[key] = request = new(Run);
        }
        return request.Value;

        async Task<IndexSync> Run()
        {
            var written = false;
            var started = false;
            await _indexSlots.WaitAsync();
            try
            {
                // A queued request must not claim a newer Rust write ticket
                // after removal, a different login, or a manual rebuild.
                lock (_refreshing)
                    if (_refreshing.GetValueOrDefault(key) != request || !ReferenceEquals(account, AccountOf(id)))
                        return new IndexSync(full, 0, false);
                // Removal can dispose the login between the identity check and
                // cloning its Rust handle. Only a failed acquisition is stale.
                ServerAccount retained;
                try { retained = account.CallWithPointer(pointer => new ServerAccount(pointer)); }
                catch (ObjectDisposedException) { return new IndexSync(full, 0, false); }
                using var owner = retained;
                started = true;
                AppLog.Syncing(true);
                // UniFFI polls the Rust future on its caller's context, including
                // the SQLite commit. Move the initial call off the UI thread too.
                var result = await Task.Run(() =>
                {
                    // A later manual rebuild may reach the pool first. Serialize
                    // only the initial poll per login, never the network wait.
                    lock (account)
                    {
                        lock (_refreshing)
                            if (_refreshing.GetValueOrDefault(key) != request)
                                return Task.FromResult(new IndexSync(full, 0, false));
                        return VioraEngineMethods.SyncIndex(_store, owner, id, scope, full);
                    }
                });
                written = result.Written;
                if (written) lock (_refreshing) _indexBackoff.Remove(scope);
                return result;
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                IndexFailed(scope, error);
                throw;
            }
            finally
            {
                lock (_refreshing)
                {
                    if (_refreshing.GetValueOrDefault(key) == request)
                    {
                        if (written && ReferenceEquals(_account, account) && ServerId == id) _indexed = scope;
                        _refreshing.Remove(key);
                    }
                }
                _indexSlots.Release();
                if (started) AppLog.Syncing(false);
            }
        }
    }

    /// <returns>True if a refresh was attempted and local results may have changed.</returns>
    private async Task<bool> EnsureIndex()
    {
        var account = Account;
        var id = ServerId ?? throw new InvalidOperationException("Sign in first.");
        if (_store.Server(id) is not { IndexEnabled: true } current || !VioraEngineMethods.ParentalServerVisible(current)) return false;
        var scope = VioraEngineMethods.AccountScope(id, current.Kind, current.Username, _userId);
        if (_indexed == scope) return false;
        // Every known server stays bound, so the current one's sync keeps the others' indexes.
        _store.BindIndexAccounts(IndexScopes());
        await RefreshIndex(account, id, scope, automaticPrimary: true);
        return true;
    }

    private string? LocalUser(string id) => id == ServerId ? _userId
        : _others.TryGetValue(id, out var side) ? side.UserId : SavedSession(id)?.UserId;

    /// <summary>Index identity of every saved server whose user is known (signed in now, or a saved session).</summary>
    private Dictionary<string, string> IndexScopes(Dictionary<string, string>? readable = null)
    {
        var scopes = new Dictionary<string, string>();
        foreach (var record in _store.Servers().Where(r => r.IndexEnabled))
        {
            var user = LocalUser(record.Id);
            // A synced user id alone preserves an index but does not authorize showing it.
            var signedIn = !string.IsNullOrEmpty(user);
            if (!signedIn && record.Id != ServerId && !_others.ContainsKey(record.Id)) user ??= record.UserId;
            if (record.Id != ServerId && string.IsNullOrEmpty(user)) continue;
            scopes[record.Id] = VioraEngineMethods.AccountScope(record.Id, record.Kind, record.Username, user);
            if (signedIn && readable is not null && VioraEngineMethods.ParentalServerVisible(record))
                readable.Add(record.Id, scopes[record.Id]);
        }
        return scopes;
    }

    // Check ownership before reading even when restoring a session is still in flight.
    // Bind all accounts, including hidden ones, to avoid deleting their indexes.
    private Dictionary<string, string> BoundVisibleIndexes()
    {
        var readable = new Dictionary<string, string>();
        _store.BindIndexAccounts(IndexScopes(readable));
        return readable;
    }

    /// <summary>Restores a saved session and hands the engine the saved password, so a token that
    /// stops working later signs in again by itself (the stable app's 401 → login → retry).</summary>
    private async Task RestoreSaved(ServerAccount account, string id, (string UserId, string Token) saved)
    {
        await account.Restore(saved.UserId, saved.Token);
        if (_secrets.Get(Pw + id) is { Length: > 0 } password) await account.RememberPassword(password);
    }

    private (string UserId, string Token)? SavedSession(string id)
    {
        if (_secrets.Get(SessionKey + id) is not { } json) return null;
        try
        {
            using var saved = JsonDocument.Parse(json);
            var root = saved.RootElement;
            if (root.ValueKind == JsonValueKind.Object &&
                root.TryGetProperty("userId", out var user) && user.ValueKind == JsonValueKind.String &&
                root.TryGetProperty("token", out var token) && token.ValueKind == JsonValueKind.String &&
                user.GetString() is { Length: > 0 } uid && token.GetString() is { Length: > 0 } value)
                return (uid, value);
        }
        catch (JsonException) { }
        AppLog.Write("operation=signIn stage=readSession outcome=failed errorCode=InvalidFormat");
        return null;
    }

    /// <summary>Another saved server signed in without asking: saved session, else saved password. Null if neither works.</summary>
    private async Task<(ServerAccount Account, string? UserId, MediaLibrary[]? Libraries)?> OpenSide(ServerRecord record, Func<bool> stillWanted,
        bool primary = false)
    {
        var address = Saved(record).Address;
        if (address.Length == 0) return null;
        if (SavedSession(record.Id) is { } saved)
        {
            var next = new ServerAccount(record.Kind, address, record.Username, IdentityFor(record));
            try
            {
                await RestoreSaved(next, record.Id, saved);
                var libraries = await next.Libraries();
                // The token had run out and the engine signed in again: keep the new one.
                if (await next.Session() is { } renewed && renewed.Token != saved.Token && renewed.UserId == saved.UserId)
                    lock (_probes)
                        if (stillWanted() && SavedSession(record.Id) == saved)
                            _secrets.Put(SessionKey + record.Id, JsonSerializer.Serialize(new { userId = renewed.UserId, token = renewed.Token }));
                return (next, saved.UserId, libraries);
            }
            catch (EngineException.AuthRejected)
            {
                next.Dispose();
                lock (_probes)
                {
                    if (!stillWanted() || SavedSession(record.Id) != saved) return null;
                    _secrets.Put(SessionKey + record.Id, null);
                }
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                next.Dispose();
                AppLog.Write($"operation=signIn stage=restore provider={record.Kind} outcome=failed errorCode={error.GetType().Name}");
                Unreached(record.Id, error, "restore");
                if (primary) throw;
                _sideRetryAt[record.Id] = Environment.TickCount64 + SideRetryMs;
                return null; // A temporary outage must not trigger a password login.
            }
        }
        if (!stillWanted() || _secrets.Get(Pw + record.Id) is not { } password) return null;
        var fresh = new ServerAccount(record.Kind, address, record.Username, IdentityFor(record));
        try
        {
            var session = await fresh.Login(password);
            var libraries = primary ? await fresh.Libraries() : null;
            lock (_probes)
            {
                if (!stillWanted())
                {
                    fresh.Dispose();
                    return null;
                }
                _secrets.Put(SessionKey + record.Id, JsonSerializer.Serialize(new { userId = session.UserId, token = session.Token }));
            }
            return (fresh, session.UserId, libraries);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            fresh.Dispose();
            AppLog.Write($"operation=signIn stage=login provider={record.Kind} outcome=failed errorCode={error.GetType().Name}");
            Unreached(record.Id, error, "login");
            if (primary) throw;
            return null;
        }
    }

    private sealed record IndexReply(bool Changed, ServerRecord? Missed = null);

    // A slow login must not keep another server from refreshing or publishing its index.
    private Task<IndexReply>[] PrepareOtherServers(bool all, string? primary = null, HashSet<string>? skipped = null, bool reportStale = false)
    {
        var records = VisibleServers().Where(r => r.IndexEnabled && (all || r.Aggregate) && r.Id != (primary ?? ServerId)
            && skipped?.Contains(r.Id) != true && !Offline(r.Id)).ToArray();
        if (records.Length == 0) return [];
        var scopes = IndexScopes();
        _store.BindIndexAccounts(scopes);
        async Task<IndexReply> Refresh(ServerRecord record)
        {
            var opening = !_others.ContainsKey(record.Id);
            if (!await SignInOther(record) || !_others.TryGetValue(record.Id, out var side))
                return new(false, record);
            var scope = VioraEngineMethods.AccountScope(record.Id, record.Kind, record.Username, side.UserId);
            if (scopes.GetValueOrDefault(record.Id) != scope)
            {
                // A password login can resolve a different user. Bind the new account first.
                var current = IndexScopes();
                _store.BindIndexAccounts(current);
                if (current.GetValueOrDefault(record.Id) != scope) return new(true, record);
            }
            var at = _store.IndexSyncedAt(record.Id);
            if (at is { } t && DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - t < SideIndexMaxAgeMs)
                return new(opening);
            var sync = RefreshIndex(side.Account, record.Id, scope);
            try
            {
                if ((await sync.WaitAsync(SideTimeout * 4)).Written) return new(true);
            }
            catch (TimeoutException) { _ = sync.ContinueWith(t => _ = t.Exception, TaskScheduler.Default); }
            catch (EngineException) { } // Keep showing a previously complete index.
            return new(opening, reportStale || at is null ? record : null);
        }
        return records.Select(Refresh).ToArray();
    }

    private async Task<string[]> PrepareOtherServers() =>
        (await Task.WhenAll(PrepareOtherServers(all: false))).Select(r => r.Missed).OfType<ServerRecord>().Select(NameOf).ToArray();

    private Task<IndexReply>[] RefreshIndexes(Task<bool> ready, string? primary, HashSet<string>? skipped = null, bool all = true, bool reportStale = false)
    {
        async Task<IndexReply> Primary()
        {
            if (primary is not null && skipped?.Contains(primary) == true || !await ready || ServerId != primary || !all && (primary is null || Record(primary)?.Aggregate != true))
                return new(false, reportStale && primary is not null ? Record(primary) : null);
            return new(await EnsureIndex());
        }
        return [Primary(), .. PrepareOtherServers(all, primary, skipped, reportStale)];
    }

    /// <summary>
    /// Title search on the signed-in server through the engine's local index (pinyin
    /// and initials work). The first search of a session brings the index up to date.
    /// </summary>
    public async Task<ServerItem[]> Search(string query)
    {
        var turn = ResetSearch();
        var id = ServerId ?? throw new InvalidOperationException("Sign in first.");
        await EnsureIndex();
        var missed = await PrepareOtherServers();
        lock (_searchGate)
            if (turn == _searchTurn) SearchMissed = missed;
        // Item IDs are only unique within a server. Keep the owner on each
        // result, including after another search or a primary server change.
        return _store.SearchIndex(query, SearchLimit)
            .Select(title => title.Copies.FirstOrDefault(c => c.ServerId == id)
                ?? title.Copies.FirstOrDefault(c => _others.ContainsKey(c.ServerId)))
            .OfType<ServerItem>().ToArray();
    }

    public string ServerName(string id) => _store.Server(id) is { } r ? (r.Name.Length > 0 ? r.Name : r.Username) : "";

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
        // Commit LastServerKey only after the selected login is still current.
        return await OpenSaved(id);
    }

    /// <summary>The newest titles of one library, for the server page's 最新 rows.</summary>
    public Task<MediaItem[]> Latest(string libraryId, int count) => Account.Latest(libraryId, count);

    public async Task<MediaLibrary[]> SwitchTo(string id)
    {
        if (!_others.TryGetValue(id, out var next)) throw new FormException("这台服务器没有登录");
        var libraries = await next.Account.Libraries();
        MakeCurrent(id, next.Account);
        return libraries;
    }

    private void MakeCurrent(string id, ServerAccount account)
    {
        // A slow library listing or decoder must never restore a replaced login.
        if (!_others.TryGetValue(id, out var next) || !ReferenceEquals(account, next.Account))
            throw new FormException("服务器登录已变更，请重新选择");
        _store.SetSetting(LastServerKey, id);
        _others.TryRemove(id, out _);
        if (_account is { } previous && ServerId is { } previousId) _others[previousId] = (previous, _userId);
        else _account?.Dispose();
        _playbackInfo.Clear();
        _account = next.Account;
        ServerId = id;
        _userId = next.UserId;
        _indexed = null;
    }

    public Task<MediaItem[]> Episodes(MediaItem series) => Account.Episodes(series.Id, null);

    /// <summary>Bind the picker and all subsequent requests to the selected server and sign-in.</summary>
    public async Task<PlaybackSession> Versions(ServerItem selected, bool allowSide = false, bool nextEpisode = false,
        bool refresh = false, string? lineId = null)
    {
        if (!allowSide && selected.ServerId != ServerId) throw new FormException("请先切换到影片所在的服务器");
        // A signed-in side can already serve results while the primary is offline.
        var account = await CardAccount(selected.ServerId) ?? throw new FormException("这台服务器没有登录");
        var origin = _account;
        if (lineId is not null) return await OnPlaybackLine(selected, account, lineId);
        var prepared = _playbackInfo.Take(account, selected.Item.Id, nextEpisode, out var head);
        var cached = !refresh && Options.Preload ? prepared : null;
        PlaybackInfo? info = null;
        if (cached is not null)
        {
            // A prepared answer that failed or came back empty is asked for again, never shown as an error.
            try { info = await cached; }
            catch (EngineException) { }
            if (info is not { Sources.Length: > 0 }) (info, cached) = (null, null);
        }
        info ??= await account.PlaybackInfo(selected.Item.Id, true);
        if (info.Sources.Length == 0) throw new FormException("服务器没有可播放的版本");
        var session = new PlaybackSession(selected.ServerId, account, selected.Item, info, _identity, origin)
        {
            LineId = Record(selected.ServerId) is { } server ? VioraEngineMethods.BestLine(server)?.Id : null,
            InfoCacheHit = cached is not null,
            Head = cached is not null ? head : null,
        };
        CheckCurrent(session);
        return session;
    }

    private async Task<PlaybackSession> OnPlaybackLine(ServerItem selected, ServerAccount account, string lineId)
    {
        var id = selected.ServerId;
        if (id != ServerId || Record(id) is not { } server || !VioraEngineMethods.ParentalServerVisible(server)
            || server.Lines.FirstOrDefault(l => l.Id == lineId) is not { } line)
            throw new FormException("线路已变更，请重新选择");
        if (SavedSession(id) is not { } login || login.UserId != _userId)
            throw new FormException("登录信息已变更，请重新登录后再切换线路");
        var address = VioraEngineMethods.LineAddress(line, Settings.ProxyBase);
        var route = new ServerAccount(server.Kind, address, server.Username, IdentityFor(server));
        try
        {
            await RestoreSaved(route, id, login).WaitAsync(SideTimeout);
            var info = await route.PlaybackInfo(selected.Item.Id, true).WaitAsync(SideTimeout);
            if (info.Sources.Length == 0) throw new FormException("此线路没有可播放的版本");
            var session = new PlaybackSession(id, account, selected.Item, info, _identity, account)
            {
                LineId = line.Id, Route = route,
            };
            CheckCurrent(session);
            if (Record(id) is not { } current || !current.Lines.Any(l => l.Id == line.Id && l.Url == line.Url && l.Proxied == line.Proxied))
                throw new FormException("线路已变更，请重新选择");
            return session;
        }
        catch { route.Dispose(); throw; }
    }

    public void ActivatePlayback(PlaybackSession session)
    {
        CheckCurrent(session);
        if (session.ServerId != ServerId) MakeCurrent(session.ServerId, session.Account);
    }

    private ServerAccount Owner(TrialPlayback playback) =>
        playback.Session is { } session && ReferenceEquals(session.Account, AccountOf(session.ServerId))
            ? session.Transport : throw new FormException("原播放账号已退出，请重新打开影片");

    /// <summary>Only an unspecified version may default to the first one.</summary>
    private static MediaSource SelectSource(PlaybackInfo info, string? sourceId) =>
        info.Sources.FirstOrDefault(s => sourceId is null || s.Id == sourceId)
        ?? throw new VersionUnavailable();

    public void CheckCurrent(PlaybackSession session)
    {
        session.RequireOpen();
        if (!ReferenceEquals(session.Origin, _account) || !ReferenceEquals(session.Account, AccountOf(session.ServerId)))
            throw new FormException("播放账号已切换，请重新选择影片");
    }

    public async Task<TrialPlayback> Open(PlaybackSession session, string? sourceId = null, long? atMs = null)
    {
        CheckCurrent(session);
        var account = session.Transport;
        var item = session.Item;
        var info = session.Info;
        var source = SelectSource(info, sourceId);
        var request = ForPlayback(session.ServerId, await account.StreamRequest(source, info.PlaySessionId));
        var resume = atMs is { } at ? Math.Max(0, at) : ResumePosition(session.ServerId, item, source);
        var subtitles = new List<ServerSubtitle>();
        var tracks = source.Streams.Where(s => s.Kind == StreamKind.Subtitle && s.IsExternal && WindowsShowsSubtitle(s.Codec)).ToArray();
        // Marshal the track list once, not once per external subtitle.
        var files = tracks.Length == 0 ? [] : await account.SubtitleRequests(source with { Streams = tracks });
        for (int i = 0; i < tracks.Length; i++)
        {
            if (files[i] is not { } sub) continue;
            var stream = tracks[i];
            subtitles.Add(new ServerSubtitle(sub.Url, sub.Headers.ToDictionary(h => h.Name, h => h.Value), stream.Language,
                stream.Title ?? stream.Language ?? $"外挂字幕 {stream.Index}", stream.IsDefault));
        }
        return new TrialPlayback(
            Caption(item), request.Url, request.Headers.ToDictionary(h => h.Name, h => h.Value), resume,
            source, info.PlaySessionId, item, session, Subtitles: subtitles);
    }

    /// <summary>The same version transcoded to H.264/AAC (for files Windows can't decode).</summary>
    public async Task<TrialPlayback> Transcoded(TrialPlayback playback, long atMs)
    {
        playback.Session?.RequireOpen();
        var request = ForPlayback(playback.Session?.ServerId, await Owner(playback).TranscodeRequest(playback.Source, playback.PlaySessionId, null, 0));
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

    public void SignOut()
    {
        _playbackInfo.Clear();
        _loginScope = new();
        ResetSearch();
        lock (_feedWrites) _feedWrites.Clear();
        _restoring = null;
        _primaryId = null;
        _account?.Dispose();
        _account = null;
        foreach (var side in _others.Values) side.Account.Dispose();
        _others.Clear();
        _opening.Clear();
        ServerId = null;
        _userId = null;
        _indexed = null;
    }

    /// <summary>Signs out and forgets the saved password and session of the current (or last) server.</summary>
    public void ForgetCurrent()
    {
        if ((ServerId ?? _store.Setting(LastServerKey)) is { } id)
        {
            foreach (var kind in Enum.GetValues<FeedKind>()) ForgetFeed(id, kind);
            _secrets.Put(Pw + id, null);
            _secrets.Put(SessionKey + id, null);
        }
        SignOut();
    }

    public void Dispose()
    {
        StopRechecks();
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
        EngineException.InvalidResponse e when e.Message.Contains("安装包校验失败", StringComparison.Ordinal) =>
            "安装包校验失败，已停止安装。请重新下载。",
        EngineException.InvalidResponse e when e.Message.Contains("更新包大小不符", StringComparison.Ordinal)
            || e.Message.Contains("更新包超出声明大小", StringComparison.Ordinal) =>
            "安装包大小与更新说明不符，已停止安装。请重新下载。",
        EngineException.InvalidResponse e when e.Message.Contains("reason=body_too_large", StringComparison.Ordinal) && e.Message.Contains("danmaku", StringComparison.OrdinalIgnoreCase) =>
            "弹幕源返回的数据超过 64 MiB，请换一个弹幕源或减少服务端合并的平台",
        EngineException.InvalidResponse e when e.Message.Contains("reason=catalog_too_large", StringComparison.Ordinal) =>
            "媒体库数据量过大或有异常条目，已停止读取。请检查服务器上的异常条目",
        EngineException.InvalidResponse e when e.Message.Contains("stage=page", StringComparison.Ordinal) =>
            e.Message switch
            {
                var m when m.Contains("reason=total_exceeds_limit") => "媒体库条目数超过同步上限，请将内容拆分到多个媒体库",
                var m when m.Contains("reason=total_changed") || m.Contains("reason=duplicate_id") =>
                    "读取时媒体库内容有变化，请在服务器扫描结束后重试",
                var m when m.Contains("reason=missing_total") || m.Contains("reason=invalid_total") =>
                    "服务器没有返回有效的条目总数，请检查媒体库后重试",
                _ => "服务器返回的分页数据不完整，请重新同步。详情见导出日志",
            },
        EngineException.InvalidResponse => "服务器返回的数据格式异常，请稍后重试",
        EngineException.Unsupported e => $"这个服务器不支持：{e.Message}",
        EngineException.ServerException e => $"服务器出错：{e.Message}",
        EngineException e => $"出错了：{e.GetType().Name} {e.Message}",
        FormException => failure.Message,
        _ => $"出错了：{failure.Message}",
    };
}
