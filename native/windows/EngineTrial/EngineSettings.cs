// The stable app's settings sections, kept in the engine (config.<section>, the
// stable app's JSON, so WebDAV sync carries them) with every key and password in
// the vault under the engine's sync names (tmdb.apiKey, ratings.omdb...).
// Same rules as the TV app's EngineSettings.kt. No WinUI here.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using uniffi.viora_engine;

namespace Viora.WinUI.EngineTrial;

internal sealed record TmdbSettings(string ApiKey, bool UseProxy, string BaseUrl = "");
internal sealed record SubtitleSettings(string OsUsername, string OsPassword, string AssrtToken);
internal sealed record DanmakuSettings(bool Enabled, string[] Servers, bool UseBuiltin)
{
    public int[] DisabledServers { get; init; } = [];
    public string[] ActiveServers => Servers.Where((_, i) => !DisabledServers.Contains(i)).ToArray();

    public DanmakuSettings SetActive(int index, bool active) => this with
    {
        DisabledServers = active ? DisabledServers.Except([index]).ToArray() : DisabledServers.Union([index]).ToArray()
    };

    public DanmakuSettings EditSource(int index, string url)
    {
        if (index < 0 || index > Servers.Length || index >= 3) throw new FormException("最多可添加三个自定义弹幕源");
        url = VioraEngineMethods.DanmakuNormalizeServer(url);
        if (url.Length == 0)
        {
            if (index == Servers.Length) throw new FormException("请填写弹幕源地址");
            return this with
            {
                Servers = Servers.Where((_, i) => i != index).ToArray(),
                DisabledServers = DisabledServers.Where(i => i != index).Select(i => i > index ? i - 1 : i).ToArray()
            };
        }
        if (Servers.Where((_, i) => i != index).Contains(url)) throw new FormException("该弹幕源已经添加");
        var updated = Servers.ToList();
        if (index == updated.Count) updated.Add(url);
        else updated[index] = url;
        return this with { Servers = updated.ToArray() };
    }
}
/// <summary>One 片头片尾 database: switch, address and personal key (the key lives in the vault).</summary>
internal sealed record SegmentSource(string Id, bool Enabled, string BaseUrl, string ApiKey)
{
    public string Label => EngineSettings.SegmentLabels.TryGetValue(Id, out var l) ? l : Id;
}
internal sealed record SegmentSettings(SegmentSource[] Sources, bool ServerMarkers, bool ChapterNames, bool UseProxy);

internal sealed class EngineSettings(Store store, ISecretVault secrets, string deviceId)
{
    public const string TmdbKey = "tmdb.apiKey";
    public const string OsPassword = "subtitles.osPassword";
    public const string AssrtToken = "subtitles.assrtToken";
    /// <summary>danmu_api addresses carry a token: a JSON array in the vault, the sync's format.</summary>
    public const string DanmakuServers = "danmaku.servers";
    public static readonly (string Id, RatingProviderId Provider)[] RatingIds =
        [("omdb", RatingProviderId.Omdb), ("trakt", RatingProviderId.Trakt), ("mdblist", RatingProviderId.Mdblist)];

    public JsonObject Read(SettingsSection section)
    {
        try
        {
            return VioraEngineMethods.SettingsGet(store, section) is { } json && JsonNode.Parse(json) is JsonObject o ? o : new JsonObject();
        }
        catch (System.Text.Json.JsonException)
        {
            return new JsonObject();
        }
    }

    public void Edit(SettingsSection section, Action<JsonObject> change)
    {
        var o = Read(section);
        change(o);
        VioraEngineMethods.SettingsSet(store, section, o.ToJsonString());
        Touch();
    }

    /// <summary>Something that syncs was changed here.</summary>
    public event Action? Changed;
    public void Touch() => Changed?.Invoke();

    private static string Text(JsonObject o, string key) =>
        o[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : "";

    private static bool Flag(JsonObject o, string key, bool fallback = false) =>
        o[key] is JsonValue v && v.TryGetValue<bool>(out var b) ? b : fallback;

    /// <summary>反向代理的完整地址；空 = 不用。</summary>
    public string ProxyBase
    {
        get => Text(Read(SettingsSection.Proxy), "baseUrl").Trim();
        set => Edit(SettingsSection.Proxy, o => o["baseUrl"] = value.Trim());
    }

    /// <summary>播放请求的 User-Agent；空 = 用 Viora 自己的。</summary>
    public string UserAgent
    {
        get => Text(Read(SettingsSection.Playback), "userAgent").Trim();
        set => Edit(SettingsSection.Playback, o => o["userAgent"] = value.Trim());
    }

    public TmdbSettings Tmdb
    {
        get => Read(SettingsSection.Tmdb) is var o ? new(secrets.Get(TmdbKey) ?? "", Flag(o, "useProxy"), Text(o, "baseUrl").Trim()) : null!;
        set
        {
            Edit(SettingsSection.Tmdb, o => (o["useProxy"], o["baseUrl"]) = (value.UseProxy, value.BaseUrl.Trim()));
            secrets.Put(TmdbKey, value.ApiKey.Trim());
        }
    }

    public DanmakuSettings Danmaku
    {
        get
        {
            var saved = Read(SettingsSection.Danmaku);
            string[] servers = [];
            try
            {
                if (secrets.Get(DanmakuServers) is { Length: > 0 } raw && JsonNode.Parse(raw) is JsonArray a)
                    servers = a.Select(n => n?.GetValue<string>()?.Trim() ?? "").Where(x => x.Length > 0).ToArray();
            }
            catch (Exception e) when (e is System.Text.Json.JsonException or InvalidOperationException) { }
            var disabled = saved["disabledServers"] as JsonArray;
            return new DanmakuSettings(Flag(saved, "enabled", true), servers, Flag(saved, "useBuiltin", true))
            {
                DisabledServers = disabled?.OfType<JsonValue>()
                    .Select(v => v.TryGetValue<int>(out var i) ? i : -1)
                    .Where(i => i >= 0 && i < servers.Length).Distinct().ToArray() ?? []
            };
        }
        set
        {
            var servers = new List<string>();
            var disabled = new JsonArray();
            for (var i = 0; i < value.Servers.Length; i++)
            {
                var url = VioraEngineMethods.DanmakuNormalizeServer(value.Servers[i]);
                if (url.Length == 0 || servers.Contains(url)) continue;
                if (servers.Count == 3) throw new FormException("最多可添加三个自定义弹幕源");
                if (value.DisabledServers.Contains(i)) disabled.Add(servers.Count);
                servers.Add(url);
            }
            var before = secrets.Get(DanmakuServers);
            var next = servers.Count == 0 ? null : System.Text.Json.JsonSerializer.Serialize(servers);
            if (before != next) secrets.Put(DanmakuServers, next);
            try
            {
                Edit(SettingsSection.Danmaku, o =>
                {
                    o["enabled"] = value.Enabled;
                    o["useBuiltin"] = value.UseBuiltin;
                    o["disabledServers"] = disabled;
                });
            }
            catch
            {
                if (before != next) secrets.Put(DanmakuServers, before);
                throw;
            }
        }
    }

    /// <summary>The services in the saved order; one never saved is on when it has a key, own or built in.</summary>
    public RatingService[] Ratings()
    {
        var saved = (Read(SettingsSection.Ratings)["providers"] as JsonArray)?.OfType<JsonObject>().ToList() ?? [];
        return RatingIds.OrderBy(r => saved.FindIndex(p => Text(p, "id") == r.Id) is >= 0 and var at ? at : saved.Count).Select(r =>
        {
            var before = saved.FirstOrDefault(p => Text(p, "id") == r.Id);
            return new RatingService(r.Id, r.Provider, before is null || Flag(before, "enabled", true), before is null ? "" : Text(before, "baseUrl").Trim(), secrets.Get("ratings." + r.Id) ?? "");
        }).ToArray();
    }

    public void SaveRatings(IEnumerable<RatingService> sources)
    {
        var list = sources.ToList();
        Edit(SettingsSection.Ratings, o => o["providers"] = new JsonArray(list.Select(p => (JsonNode)new JsonObject
        {
            ["id"] = p.Id, ["enabled"] = p.Enabled, ["baseUrl"] = p.BaseUrl.Trim(),
        }).ToArray()));
        foreach (var p in list) secrets.Put("ratings." + p.Id, p.ApiKey);
    }

    public bool RatingsProxied { get => Flag(Read(SettingsSection.Ratings), "useProxy"); set => Edit(SettingsSection.Ratings, o => o["useProxy"] = value); }

    /// <summary>The saved order, switches and addresses; a service without any key stays off.</summary>
    public RatingsConfig RatingsConfig() => new(
        Ratings().Select(p => new RatingProviderConfig(p.Provider, p.Enabled && p.Configured, p.BaseUrl, p.ApiKey)).ToArray(),
        RatingsProxied ? ProxyBase : "");

    public static readonly Dictionary<string, string> SegmentLabels = new()
    {
        ["theintrodb"] = "TheIntroDB", ["introdb"] = "IntroDB", ["publicmetadb"] = "PublicMetaDB（需要个人 Key）",
    };

    private Dictionary<string, string> SegmentKeys() => SegmentLabels.Keys
        .Select(id => (id, key: secrets.Get("segments." + id) ?? ""))
        .Where(p => p.key.Length > 0).ToDictionary(p => p.id, p => p.key);

    /// <summary>片头片尾 data sources, in priority order, as the stable app saves them (synced as is).</summary>
    public SegmentSettings Segments()
    {
        var config = VioraEngineMethods.SegmentConfigFromSettings(VioraEngineMethods.SettingsGet(store, SettingsSection.Segments), SegmentKeys(), "");
        return new SegmentSettings(
            config.Providers.Select(p => new SegmentSource(p.Id, p.Enabled, p.BaseUrl, p.ApiKey)).ToArray(),
            config.ServerMarkers, config.ChapterNames, Flag(Read(SettingsSection.Segments), "use_proxy"));
    }

    /// <summary>Keeps the stable app's other fields (skip modes and friends) as they are.</summary>
    public void SaveSegments(SegmentSettings value)
    {
        Edit(SettingsSection.Segments, o =>
        {
            o["providers"] = new JsonArray(value.Sources.Select(p => (JsonNode)new JsonObject
            {
                ["id"] = p.Id, ["base_url"] = p.BaseUrl.Trim(), ["enabled"] = p.Enabled,
            }).ToArray());
            o["server_markers"] = value.ServerMarkers;
            o["chapter_names"] = value.ChapterNames;
            o["use_proxy"] = value.UseProxy;
        });
        foreach (var p in value.Sources) secrets.Put("segments." + p.Id, p.ApiKey.Trim() is { Length: > 0 } k ? k : null);
    }

    /// <summary>What playback looks up: saved order and switches, keys from the vault, the proxy when chosen.</summary>
    public SegmentConfig SegmentLookup() =>
        VioraEngineMethods.SegmentConfigFromSettings(VioraEngineMethods.SettingsGet(store, SettingsSection.Segments), SegmentKeys(), ProxyBase);

    public SubtitleSettings Subtitles
    {
        get => new(Text(Read(SettingsSection.Subtitles), "osUsername"), secrets.Get(OsPassword) ?? "", secrets.Get(AssrtToken) ?? "");
        set
        {
            Edit(SettingsSection.Subtitles, o => o["osUsername"] = value.OsUsername.Trim());
            secrets.Put(OsPassword, value.OsPassword);
            secrets.Put(AssrtToken, value.AssrtToken.Trim());
        }
    }

    public bool RatingsSyncKeys() => Flag(Read(SettingsSection.Ratings), "syncKeys");
    public void SetRatingsSyncKeys(bool on) => Edit(SettingsSection.Ratings, o => o["syncKeys"] = on);

    /// <summary>Keys are normalized (a pasted URL or apikey= works); a provider with a key is switched on.</summary>
    public void SaveRatings(IReadOnlyDictionary<string, string> keys, bool syncKeys)
    {
        var normalized = RatingIds.ToDictionary(r => r.Id, r =>
        {
            var raw = keys.TryGetValue(r.Id, out var k) ? k.Trim() : "";
            return raw.Length == 0 ? "" : VioraEngineMethods.RatingNormalizeKey(r.Provider, raw);
        });
        Edit(SettingsSection.Ratings, o =>
        {
            var old = (o["providers"] as JsonArray)?.OfType<JsonObject>().ToList() ?? [];
            var list = new JsonArray();
            foreach (var (id, _) in RatingIds)
            {
                var before = old.FirstOrDefault(p => Text(p, "id") == id);
                list.Add(new JsonObject
                {
                    ["id"] = id,
                    ["enabled"] = normalized[id].Length > 0 || (before is not null && Flag(before, "enabled")),
                    ["baseUrl"] = before is null ? "" : Text(before, "baseUrl"),
                });
            }
            o["providers"] = list;
            o["syncKeys"] = syncKeys;
        });
        foreach (var (id, key) in normalized) secrets.Put("ratings." + id, key);
    }

    public ParentalConfig Parental()
    {
        var o = Read(SettingsSection.Parental);
        var age = o["maxAge"] is JsonValue v && v.TryGetValue<int>(out var a) && a is 7 or 12 or 16 ? a : 12;
        return new ParentalConfig(Flag(o, "enabled"), age, Text(o, "pinHash"), Flag(o, "blockUnrated"));
    }

    /// <summary>The age and the unrated switch, chosen before kids mode is on.</summary>
    public void SaveParentalChoices(int maxAge, bool blockUnrated) => Write(Parental() with { MaxAge = maxAge, BlockUnrated = blockUnrated });

    /// <summary>Turns kids mode on with a new 4-digit PIN; every engine list is filtered from now on.</summary>
    public void EnableParental(int maxAge, string pin, bool blockUnrated)
    {
        pin = pin.Trim();
        if (pin.Length != 4 || !pin.All(char.IsAsciiDigit)) throw new ArgumentException("PIN 要 4 位数字");
        Write(new ParentalConfig(true, maxAge, VioraEngineMethods.ParentalHashPin(pin, deviceId), blockUnrated));
    }

    /// <summary>Leaves kids mode; false when the PIN is wrong.</summary>
    public bool DisableParental(string pin)
    {
        var current = Parental();
        if (current.Enabled && !VioraEngineMethods.ParentalCheckPin(current, pin, deviceId)) return false;
        Write(current with { Enabled = false });
        return true;
    }

    private void Write(ParentalConfig config)
    {
        Edit(SettingsSection.Parental, o =>
        {
            o["enabled"] = config.Enabled;
            o["maxAge"] = config.MaxAge;
            o["pinHash"] = config.PinHash;
            o["blockUnrated"] = config.BlockUnrated;
        });
        ApplyParental(config);
    }

    // The active filter also scopes disk snapshots and queued UI notifications.
    // It never contains the PIN hash.
    private volatile string _parentalScope = "";
    internal string ParentalScope => _parentalScope;

    private void ApplyParental(ParentalConfig config)
    {
        VioraEngineMethods.SetParental(config);
        _parentalScope = $"{config.Enabled}-{config.MaxAge}-{config.BlockUnrated}";
    }

    /// <summary>Applies the saved kids mode at startup or after restoring settings.</summary>
    public void ApplyParental() => ApplyParental(Parental());
}
