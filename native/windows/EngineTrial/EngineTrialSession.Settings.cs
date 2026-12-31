// What the 设置 page reads and changes beyond EngineSettings' sections: playback choices, danmaku
// filters, per-server switches, connection tests, WebDAV with its automatic runs, backups and the
// log. Same JSON as the stable app (config.<section>); choices of this PC alone are plain store
// settings. No WinUI here.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using uniffi.viora_engine;

namespace Viora.WinUI.EngineTrial;

/// <summary>资源排序: which of a title's versions comes first.</summary>
internal enum SourceOrder { Quality, Speed, Server, Bitrate, Hdr, Subtitle, Bilingual }

/// <summary>默认字幕, by the stable app's names.</summary>
internal enum SubtitleDefault { Auto, ZhHans, ZhHant, En, Off }

/// <summary>设置 → 播放 and 弹幕, in the stable app's JSON.</summary>
internal sealed class PlaybackOptions(EngineSettings settings)
{
    public static readonly int[] BufferChoices = [64, 256, 512, 1024, 2048], WarmChoices = [2, 8, 32, 128], SeekChoices = [5, 10, 15, 30], DanmakuCounts = [1000, 3000, 5000, 0];
    /// <summary>Past this the buffer goes to the disk.</summary>
    public const int MemoryLimitMb = 256;

    private const SettingsSection P = SettingsSection.Playback, D = SettingsSection.Danmaku;

    private int Pick(SettingsSection section, string key, int[] among, int fallback) =>
        settings.Read(section)[key] is JsonValue v && v.TryGetValue<int>(out var n) && among.Contains(n) ? n : fallback;
    private bool Flag(SettingsSection section, string key, bool fallback) =>
        settings.Read(section)[key] is JsonValue v && v.TryGetValue<bool>(out var b) ? b : fallback;
    private string Word(SettingsSection section, string key) =>
        settings.Read(section)[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : "";
    private void Put(SettingsSection section, string key, JsonNode? value) => settings.Edit(section, o => o[key] = value);

    // Enum names are the stable app's, with a small first letter (「zhHans」).
    private T Named<T>(SettingsSection section, string key, T fallback) where T : struct, Enum =>
        Enum.TryParse<T>(Word(section, key), ignoreCase: true, out var v) && Enum.IsDefined(v) ? v : fallback;
    private void Name<T>(SettingsSection section, string key, T value) where T : struct, Enum
    {
        var name = value.ToString();
        Put(section, key, char.ToLowerInvariant(name[0]) + name[1..]);
    }

    public int BufferMb { get => Pick(P, "bufferMb", BufferChoices, 256); set => Put(P, "bufferMb", value); }
    /// <summary>播放预加载: the first <see cref="WarmMb"/> of a title are read before it is started.</summary>
    public bool Preload { get => Flag(P, "preload", true); set => Put(P, "preload", value); }
    public int WarmMb { get => Pick(P, "warmMb", WarmChoices, 2); set => Put(P, "warmMb", value); }
    public int SeekSeconds { get => Pick(P, "seekStepSeconds", SeekChoices, 10); set => Put(P, "seekStepSeconds", value); }
    public SourceOrder Order { get => Named(P, "sourceOrder", SourceOrder.Quality); set => Name(P, "sourceOrder", value); }
    public string? PinnedServer { get => Word(P, "pinnedServerId") is { Length: > 0 } id ? id : null; set => Put(P, "pinnedServerId", value); }
    public SubtitleDefault Subtitle { get => Named(P, "subtitlePreference", SubtitleDefault.Auto); set => Name(P, "subtitlePreference", value); }
    public bool AskStillWatching { get => Flag(P, "askStillWatching", true); set => Put(P, "askStillWatching", value); }
    public bool ClearCacheOnExit { get => Flag(P, "clearCacheOnExit", true); set => Put(P, "clearCacheOnExit", value); }

    /// <summary>What the media servers are told this app and this PC are called; empty = the usual names.</summary>
    public string ClientName { get => Word(P, "clientName").Trim(); set => Put(P, "clientName", value.Trim()); }
    public string DeviceName { get => Word(P, "deviceName").Trim(); set => Put(P, "deviceName", value.Trim()); }
    /// <summary>The 播放 UA for API and picture requests too, not only for the video.</summary>
    public bool UaForApi { get => Flag(P, "uaForApi", false); set => Put(P, "uaForApi", value); }

    /// <summary>Comments per episode; 0 = all.</summary>
    public int DanmakuCount { get => Pick(D, "maxCount", DanmakuCounts, 3000); set => Put(D, "maxCount", value); }
    public bool DanmakuFixed { get => Flag(D, "showFixed", true); set => Put(D, "showFixed", value); }
    public DanmakuConvert Convert { get => Named(D, "convert", DanmakuConvert.None); set => Name(D, "convert", value); }
    public DanmakuColorMode Colors { get => Named(D, "colorMode", DanmakuColorMode.None); set => Name(D, "colorMode", value); }
    public string BlockWords => Word(D, "blockWords");
    public string SearchBlockWords => settings.Read(D)["searchBlockWords"] is null ? "解说,手语" : Word(D, "searchBlockWords");

    public void SaveBlockWords(string words, string search) => settings.Edit(D, o =>
    {
        o["blockWords"] = words.Trim();
        o["searchBlockWords"] = search.Trim();
    });

    public int BlockedCount => new[] { BlockWords, SearchBlockWords }.Sum(w => w.Split([',', '，', ';', '；', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Length);
}

/// <summary>One 评分 service: its place in the order, switch, address and key.</summary>
internal sealed record RatingService(string Id, RatingProviderId Provider, bool Enabled, string BaseUrl, string ApiKey)
{
    public bool BuiltIn => VioraEngineMethods.RatingBuiltinKeyAvailable(Provider);
    public bool Configured => ApiKey.Length > 0 || BuiltIn;
}

internal sealed record WebDavState(bool Running, string? Message, bool Failed, DateTimeOffset? At);

internal sealed partial class EngineTrialSession
{
    public PlaybackOptions Options => new(Settings);

    // ---- this PC's own switches (never synced) ----

    public bool Local(string key, bool fallback = false) => _store.Setting("local." + key) is { } v ? v == "1" : fallback;
    public void SetLocal(string key, bool value) => _store.SetSetting("local." + key, value ? "1" : "0");
    public string LocalText(string key) => _store.Setting("local." + key) ?? "";
    public void SetLocalText(string key, string value) => _store.SetSetting("local." + key, value);

    // ---- 资源排序 ----

    private const string WatchedOnKey = "local.watched_on";
    private const int LastServersKept = 500;

    private static string PreferenceKey(MediaItem item, string owner)
    {
        var key = VioraEngineMethods.PlaybackTitleKey(item);
        return key.Length == 0 ? "" : owner + "|" + key;
    }

    private JsonObject LastServers()
    {
        try { return _store.Setting(WatchedOnKey) is { } json && JsonNode.Parse(json) is JsonObject o ? o : []; }
        catch (JsonException) { return []; }
    }

    /// <summary>This title (for an episode its series) plays from <paramref name="serverId"/>: that server's versions come first next time.</summary>
    public void RememberServer(MediaItem item, string serverId)
    {
        var key = PreferenceKey(item, ScopeOf(serverId));
        if (key.Length == 0) return;
        var all = LastServers();
        if (all[key] is JsonValue now && now.TryGetValue<string>(out var same) && same == serverId) return;
        all.Remove(key);
        while (all.Count >= LastServersKept) all.Remove(all.First().Key);
        all[key] = serverId;
        _store.SetSetting(WatchedOnKey, all.ToJsonString());
    }

    // The configured line, never the fastest unused backup. Recent playback
    // measurements influence speed sorting only. Keep the displayed RTT literal.
    private readonly Dictionary<(string Server, string Line), (long At, int Start, int Stalls)> _lineSamples = [];

    public int? Latency(string server) => LineCost(server, false);

    public void SampleLine(TrialPlayback playback, long? startupMs)
    {
        if (playback.Offline || playback.Session is not { } session || !ReferenceEquals(session.Account, AccountOf(session.ServerId))
            || session.LineId is not { } line) return;
        var id = (session.ServerId, line);
        var now = Environment.TickCount64;
        var old = _lineSamples.GetValueOrDefault(id);
        if (now - old.At > 600_000) old = default;
        var start = startupMs is long ms ? (int)Math.Clamp(ms, 0, 30_000) : old.Start;
        _lineSamples[id] = (now, start, startupMs is null ? Math.Min(5, old.Stalls + 1) : old.Stalls / 2);
    }

    private int? LineCost(string server, bool recent)
    {
        if (Record(server) is not { } r || VioraEngineMethods.BestLine(r) is not { } line) return null;
        if (!recent || !_lineSamples.TryGetValue((server, line.Id), out var sample) ||
            Environment.TickCount64 - sample.At > 600_000) return line.LatencyMs;
        // A startup includes decoding. Only penalise slow starts and actual rebuffering.
        return (int)Math.Min(int.MaxValue, (long)(line.LatencyMs ?? sample.Start) +
            Math.Max(0, sample.Start - 1000) / 4 + sample.Stalls * 500);
    }

    /// <summary>A title's versions in the order 设置 → 播放 asks for; <paramref name="home"/> is the server being browsed.</summary>
    public IReadOnlyList<PlayerSource> Ranked(IReadOnlyCollection<PlayerSource> options, string? home) =>
        Ranked(options, home, out _);

    public IReadOnlyList<PlayerSource> Ranked(IReadOnlyCollection<PlayerSource> options, string? home, out string reason)
    {
        reason = "当前版本";
        // An empty or single-source list has no sorting decision. Return a
        // snapshot as usual, without reading the store for preferences or RTTs.
        if (options.Count <= 1) return options.ToArray();
        var o = Options;
        var servers = options.Select(x => x.ServerId).Distinct().ToArray();
        var known = servers.ToDictionary(s => s, s => LineCost(s, o.Order == SourceOrder.Speed));
        var owners = new Dictionary<string, string>();
        // Translated titles can differ by server. Conflicting preferences
        // fall back to policy instead of letting network order decide.
        var saved = LastServers();
        string? remembered = null;
        if (saved.Count != 0)
        {
            foreach (var option in options)
            {
                if (!owners.TryGetValue(option.ServerId, out var owner)) owners[option.ServerId] = owner = ScopeOf(option.ServerId);
                if (saved[PreferenceKey(option.Item, owner)] is not JsonValue v || !v.TryGetValue<string>(out var id)
                    || id != option.ServerId) continue;
                if (remembered != null && remembered != id) { remembered = null; break; }
                remembered = id;
            }
        }
        var ranked = PlayerRules.Rank(options, home, o.Order, o.PinnedServer, remembered, s => known[s]);
        var first = ranked[0];
        reason = o.Order == SourceOrder.Server && first.ServerId == o.PinnedServer ? "指定服务器" :
            first.ServerId == remembered ? "上次播放" : o.Order switch
            {
                SourceOrder.Speed when known[first.ServerId] is not null => "线路表现",
                SourceOrder.Bitrate when first.Source.Bitrate > 0 => "高码率",
                SourceOrder.Hdr when PlayerRules.Range(first.Source) != "SDR" => PlayerRules.Range(first.Source),
                SourceOrder.Subtitle when PlayerRules.Preference(first.Source, o.Order) > 0 => "中文字幕",
                SourceOrder.Bilingual when PlayerRules.Preference(first.Source, o.Order) > 0 => "双语字幕",
                SourceOrder.Quality when first.ServerId == home => "当前服务器",
                _ => "综合画质",
            };
        return ranked;
    }

    // ---- what the servers are told ----

    private const string DefaultClient = "Viora";
    public string DefaultDevice => _deviceName;
    public string DefaultUserAgent => _identity.UserAgent;

    private ClientIdentity Named() => _identity with
    {
        ClientName = Options.ClientName is { Length: > 0 } client ? client : DefaultClient,
        DeviceName = Options.DeviceName is { Length: > 0 } device ? device : _deviceName,
    };

    private string PlaybackUserAgent(ServerRecord? record) =>
        record?.UserAgent is { Length: > 0 } own ? own : Settings.UserAgent is { Length: > 0 } general ? general : _identity.UserAgent;

    /// <summary>
    /// What this server is told the app is. API and picture requests keep Viora's own UA unless 设置 says otherwise;
    /// 飞牛 signs its cloud links for the UA that asked, so there both are always the same.
    /// </summary>
    private ClientIdentity IdentityFor(ServerRecord record) =>
        record.Kind == ServerKind.Fnos || Options.UaForApi ? Named() with { UserAgent = PlaybackUserAgent(record) } : Named();

    /// <summary>A stream's headers with the 播放 UA of its server.</summary>
    private PlaybackRequest ForPlayback(string? serverId, PlaybackRequest request)
    {
        var agent = PlaybackUserAgent(serverId is null ? null : _store.Server(serverId));
        return request with
        {
            Headers = request.Headers.Where(h => !h.Name.Equals("User-Agent", StringComparison.OrdinalIgnoreCase)).Append(new Header("User-Agent", agent)).ToArray(),
        };
    }

    /// <summary>The names or the UA changed: every server signs in again with them the next time it is needed.</summary>
    public void Reconnect() => SignOut();

    // ---- servers ----

    /// <summary>Whether the server is asked when a title's versions are looked for.</summary>
    public void SetAggregate(string id, bool on) => Change(id, r => r with { Aggregate = on });

    public async Task<(long Before, long After)> CompactIndex()
    {
        // Reserve all writer slots without waiting on a sync. Future syncs queue
        // behind the maintenance operation, never behind the foreground DB lock.
        var held = 0;
        var started = Environment.TickCount64;
        try
        {
            lock (_refreshing)
            {
                if (_refreshing.Count != 0) throw new FormException("正在同步索引，请等同步结束后再压缩");
                while (held < IndexConcurrency && _indexSlots.Wait(0)) held++;
                if (held != IndexConcurrency) throw new FormException("正在整理索引，请稍后再试");
            }
            return await Task.Run(() =>
            {
                long Bytes() => new FileInfo(_storePath).Length + (new FileInfo(_storePath + "-wal") is { Exists: true } wal ? wal.Length : 0);
                var before = Bytes();
                var drive = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(_storePath))!);
                var required = checked(2 * before + 64L * 1024 * 1024);
                if (drive.AvailableFreeSpace < required)
                    throw new FormException($"空间不足，压缩前请留出至少 {PlayerRules.FileSize(required)} 可用空间");
                var rows = _store.CompactIndex();
                var after = Bytes();
                AppLog.Write($"operation=compact_index outcome=ok rows={rows} beforeBytes={before} afterBytes={after} elapsedMs={Environment.TickCount64 - started}");
                return (before, after);
            });
        }
        catch (EngineException.Storage e)
        {
            AppLog.Write($"operation=compact_index outcome=failed errorCode=Storage elapsedMs={Environment.TickCount64 - started}");
            throw new FormException(e.Message.Contains("locked", StringComparison.OrdinalIgnoreCase) || e.Message.Contains("正在使用")
                ? "数据库正在使用，请等播放和后台任务结束后重试"
                : "数据库压缩未完成，请检查磁盘空间和写入权限");
        }
        finally
        {
            if (held > 0) _indexSlots.Release(held);
        }
    }

    /// <summary>Off drops the server's local index; on reads the whole library again.</summary>
    public async Task SetIndexed(string id, bool on)
    {
        Change(id, r => r with { IndexEnabled = on });
        if (on) await SyncAgain(id);
        else
        {
            // Servers left out of the list lose their index.
            _store.BindIndexAccounts(IndexScopes());
            if (ServerId == id) _indexed = null;
        }
    }

    public void SetLineProxied(string id, string lineId, bool on)
    {
        Change(id, r => r with { Lines = r.Lines.Select(l => l.Id == lineId ? l with { Proxied = on, LatencyMs = null } : l).ToArray() });
        Drop(id);
    }

    /// <summary>Forgets the open connection, not the sign-in: the next use opens it again as the server is saved now.</summary>
    private void Drop(string id)
    {
        if (AccountOf(id) is { } previous) _playbackInfo.Clear(previous);
        _opening.TryRemove(id, out _);
        if (_others.TryRemove(id, out var side)) side.Account.Dispose();
        if (id != ServerId) return;
        _account?.Dispose();
        (_account, _userId, ServerId, _indexed) = (null, null, null, null);
    }

    // ---- 反向代理 ----

    /// <summary>「emby.a.com/proxy」 as typed becomes 「https://emby.a.com/proxy/」. Throws when it is no address.</summary>
    public static string ProxyAddress(string typed)
    {
        var text = typed.Trim();
        if (text.Length == 0) return "";
        if (!text.Contains("://")) text = "https://" + text;
        if (!Uri.TryCreate(text, UriKind.Absolute, out var url) || url.Scheme is not ("http" or "https") || url.Host.Length == 0 || url.Query.Length > 0 || url.Fragment.Length > 0)
            throw new FormException("反向代理地址不对，应该像 https://proxy.example.com/");
        return text.TrimEnd('/') + "/";
    }

    public bool UpdateProxied { get => Local("update_proxy"); set => SetLocal("update_proxy", value); }

    // ---- TMDB, 评分, 在线字幕, 片头片尾 ----

    /// <summary>Asks TMDB for one well-known film with what is saved.</summary>
    public async Task TestTmdb()
    {
        using var tmdb = Tmdb() ?? throw new FormException("还没有填写 API Key");
        await tmdb.Title(false, 550);
    }

    /// <summary>How the service answers for one film; null when it gave ratings.</summary>
    public async Task<string?> TestRating(RatingProviderId id)
    {
        var config = Settings.RatingsConfig();
        using var resolver = new RatingsResolver(_store, _identity, config with { Providers = config.Providers.Where(p => p.Id == id).ToArray() });
        var result = await resolver.Resolve(id, new RatingQuery(RatingKind.Movie, "tt3896198", null, null, null, null, null));
        return result.Error ?? (result.Data.Ratings.Length == 0 ? "测试作品暂无评分" : null);
    }

    public async Task<long?> TestAssrt()
    {
        using var search = SubtitleSearch();
        return await search.AssrtQuota();
    }

    public async Task TestOpenSubtitles()
    {
        using var search = SubtitleSearch();
        await search.TestOpensubtitlesLogin();
    }

    // ---- 手动标记 ----

    public int MarkCount => _store.SegmentMarkCount();
    public void ClearMarks() => _store.ClearSegmentMarks();

    // ---- WebDAV ----

    private int _syncing;
    private Timer? _syncTimer;
    private string? _syncedHash;
    private DateTimeOffset _syncPausedUntil;
    private bool _checkRemote;

    /// <summary>Runs on a background thread too.</summary>
    public event Action? WebDavChanged;
    public WebDavState WebDavNow { get; private set; } = new(false, null, false, null);

    private bool WebDavFlag(string key) => Settings.Read(SettingsSection.Webdav)[key] is not JsonValue v || !v.TryGetValue<bool>(out var b) || b;
    public bool WebDavEnabled
    {
        get => WebDavFlag("enabled");
        set
        {
            Settings.Edit(SettingsSection.Webdav, o => o["enabled"] = value);
            if (value) ScheduleSync(TimeSpan.FromSeconds(2), checkRemote: true);
        }
    }
    public bool WebDavAuto => WebDavFlag("autoSync");

    /// <summary>Checks the address and keeps it. Another place or passphrase is a first sync: both sides are merged.</summary>
    public async Task SaveWebDav(WebDavConfig next, bool auto)
    {
        next = next with { Url = next.Url.Trim(), Username = next.Username.Trim(), Path = next.Path.Trim() is { Length: > 0 } p ? p : "Viora/viora-config.json" };
        if (next.Url.Length > 0) await Task.Run(() => VioraEngineMethods.WebdavTest(next));
        var before = WebDav();
        if (before.Url != next.Url || before.Username != next.Username || before.Path != next.Path || before.Passphrase != next.Passphrase)
            VioraEngineMethods.WebdavReset(_store, next);
        Settings.Edit(SettingsSection.Webdav, o =>
        {
            (o["url"], o["path"], o["username"], o["autoSync"]) = (next.Url, next.Path, next.Username, auto);
            o["enabled"] ??= true;
        });
        _secrets.Put("webdav.password", next.Password);
        _secrets.Put("webdav.passphrase", next.Passphrase);
    }

    /// <summary>One sync; what it did, in words. Only one runs at a time.</summary>
    public async Task<string> SyncNow(SyncMode mode)
    {
        if (WebDav().Url.Length == 0) throw new FormException("还没有填写 WebDAV 地址");
        if (!WebDavEnabled) throw new FormException("WebDAV 同步已关闭");
        if (Interlocked.Exchange(ref _syncing, 1) == 1) return "正在同步…";
        Say(WebDavNow with { Running = true });
        try
        {
            var webdav = WebDav();
            var outcome = await Task.Run(() => VioraEngineMethods.WebdavSync(_store, webdav, new Host(this), mode));
            var text = mode switch
            {
                SyncMode.Upload => "已用本机配置覆盖云端",
                SyncMode.Download => $"已用云端配置覆盖本机：{outcome.Applied ?? "没有变化"}",
                _ => Describe(outcome),
            };
            _syncedHash = PayloadHash();
            _syncPausedUntil = default;
            Say(new WebDavState(false, text, false, DateTimeOffset.Now));
            return text;
        }
        catch (Exception e)
        {
            Say(new WebDavState(false, LanMessage(e), true, DateTimeOffset.Now));
            throw;
        }
        finally { Volatile.Write(ref _syncing, 0); }

        void Say(WebDavState state)
        {
            WebDavNow = state;
            WebDavChanged?.Invoke();
        }
    }

    /// <summary>自动同步: one run soon after the start, then 8 s after the last change here.</summary>
    public void StartAutoSync()
    {
        _syncTimer = new Timer(_ => _ = AutoSync());
        Settings.Changed += () => ScheduleSync(TimeSpan.FromSeconds(8));
        ScheduleSync(TimeSpan.FromSeconds(3), checkRemote: true);
    }

    private void ScheduleSync(TimeSpan delay, bool checkRemote = false)
    {
        _checkRemote |= checkRemote;
        try { _syncTimer?.Change(delay, Timeout.InfiniteTimeSpan); }
        catch (ObjectDisposedException) { }
    }

    private async Task AutoSync()
    {
        try
        {
            if (!WebDavEnabled || !WebDavAuto || WebDav().Url.Length == 0) return;
            var asked = _checkRemote;
            _checkRemote = false;
            // Unchanged here, or it just failed: the server is left alone.
            if (!asked && (DateTimeOffset.UtcNow < _syncPausedUntil || PayloadHash() == _syncedHash)) return;
            await SyncNow(SyncMode.Auto);
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            _syncPausedUntil = DateTimeOffset.UtcNow.AddMinutes(30);
            AppLog.Write($"webdav auto sync: {e.GetType().Name}, paused for 30 minutes");
        }
    }

    private void StopAutoSync() => _syncTimer?.Dispose();

    /// <summary>What would be synced, without the fields that differ every time.</summary>
    private string PayloadHash()
    {
        var payload = JsonNode.Parse(new Host(this).Payload(Enum.GetValues<SyncSection>().Except([SyncSection.Webdav]).ToArray()))!.AsObject();
        foreach (var key in new[] { "from", "rev", "updatedAt" }) payload.Remove(key);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(payload.ToJsonString())));
    }

    // ---- 发送 / 备份 ----

    /// <summary>Sends the chosen parts to <paramref name="address"/> with the other screen's code.</summary>
    public Task<string> LanSend(string address, string code, IEnumerable<SyncSection> sections) =>
        VioraEngineMethods.LanSend(address, code, new Host(this).Payload(sections.ToArray()));

    /// <summary>Everything, passwords included, in the format 发送到电视 and the stable app's backups use.</summary>
    public string Backup() => JsonNode.Parse(new Host(this).Payload())!.ToJsonString(new JsonSerializerOptions
    {
        WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    });

    /// <summary>Merges a backup; nothing here is removed.</summary>
    public string Restore(string json)
    {
        try
        {
            if (JsonNode.Parse(json) is not JsonObject o || o["viora"] is null) throw new FormException("不是 Viora 的备份文件");
        }
        catch (JsonException) { throw new FormException("不是 Viora 的备份文件"); }
        var done = new Host(this).Apply(json, false);
        Settings.ApplyParental();
        return done;
    }
}

/// <summary>默认字幕: which track fits the choice (lib/player/subtitle_pick.dart).</summary>
internal static class SubtitlePick
{
    private const RegexOptions I = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
    private static readonly Regex Hant = new("繁|cht|big5|traditional|zh[-_ ]?(tw|hk|hant)", I), Hans = new("简|chs|gb|simplified|zh[-_ ]?(cn|hans)", I),
        Zh = new("中|chinese|国语|普通话", I), En = new("english|英", I);
    private static readonly HashSet<string> ZhLangs = ["chi", "zho", "zh", "chs", "zhs", "cmn", "zh-cn", "zh-hans", "zh-sg"],
        HantLangs = ["cht", "zht", "zh-tw", "zh-hk", "zh-hant", "zh-mo", "yue"], EnLangs = ["eng", "en", "en-us", "en-gb"];

    /// <summary>
    /// Change: whether to touch the file's own choice; Id: the track, null for none. A language the file lacks changes nothing.
    /// </summary>
    public static (bool Change, long? Id) Pick(IEnumerable<(long Id, string? Title, string? Language, bool External)> tracks, SubtitleDefault wanted)
    {
        if (wanted == SubtitleDefault.Auto) return (false, null);
        if (wanted == SubtitleDefault.Off) return (true, null);
        // Of two equal ones the file's own goes first.
        var best = tracks.Select(t => (t.Id, Score: Score(t.Title ?? "", t.Language, wanted) is > 0 and var s ? s * 2 + (t.External ? 0 : 1) : 0))
            .Where(t => t.Score > 0).OrderByDescending(t => t.Score).Select(t => (long?)t.Id).FirstOrDefault();
        return (best is not null, best);
    }

    private static int Score(string title, string? language, SubtitleDefault wanted)
    {
        var lang = (language ?? "").ToLowerInvariant().Replace('_', '-');
        bool hant = Hant.IsMatch(title) || HantLangs.Contains(lang), hans = Hans.IsMatch(title);
        var zh = hans || hant || ZhLangs.Contains(lang) || Zh.IsMatch(title);
        return wanted switch
        {
            SubtitleDefault.ZhHans => hans ? hant ? 2 : 4 : zh && !hant ? 3 : 0,
            SubtitleDefault.ZhHant => hant ? hans ? 2 : 4 : 0,
            SubtitleDefault.En => EnLangs.Contains(lang) || En.IsMatch(title) ? zh ? 1 : 4 : 0,
            _ => 0,
        };
    }
}
