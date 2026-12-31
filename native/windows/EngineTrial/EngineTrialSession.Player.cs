// What the player page asks for while something plays: the same title on every server, the
// danmaku search and time shift, hand-made 片头 / 片尾 marks and the player's own settings.
// No WinUI here.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using uniffi.viora_engine;

namespace Viora.WinUI.EngineTrial;

/// <summary>One version of what is playing, on one server.</summary>
internal sealed record PlayerSource(string ServerId, string ServerName, ServerKind Kind, MediaItem Item, MediaSource Source)
{
    public string? Owner { get; init; }
    public MediaItem? Parent { get; init; }
    public bool SharesTimeline(PlayerSource other)
    {
        if (ServerId == other.ServerId && Item.Id == other.Item.Id) return Owner is null || other.Owner is null || Owner == other.Owner;
        var related = Item.Kind == ItemKind.Episode && Parent is not null && other.Parent is not null &&
            VioraEngineMethods.SamePlaybackItem(Parent, other.Parent, false);
        return VioraEngineMethods.SamePlaybackItem(Item, other.Item, related);
    }

    // A Plex part ID (or an episode's source ID) is local to the server and item.
    public string VersionKey => KeyFor(ServerId, Item, Source);
    public long? RuntimeMs => Source.RuntimeMs is > 0 ? Source.RuntimeMs : Item.RuntimeMs;

    public static string KeyFor(string serverId, MediaItem item, MediaSource source) =>
        $"{Uri.EscapeDataString(serverId)}/{Uri.EscapeDataString(item.Id)}/{Uri.EscapeDataString(source.Id)}";

    // TMDB lists movies and series, while the selected version can be an episode.
    public ServerItem? LibraryCopy(IReadOnlyList<ServerItem> copies)
    {
        var titleId = Item.Kind == ItemKind.Episode ? Item.SeriesId : Item.Id;
        ServerItem? fallback = null;
        foreach (var copy in copies)
        {
            if (copy.ServerId != ServerId) continue;
            if (copy.Item.Id == titleId) return copy;
            fallback ??= copy;
        }
        return fallback;
    }
}

internal enum DownloadAction { Started, Paused, Resumed, OpenDownloads, VideoOnly }

/// <summary>字幕样式, as the stable app saves it.</summary>
internal sealed record SubtitleLook(uint Color, string Edge, double Outline)
{
    public static readonly (uint, string)[] Colors = [(0xFFFFFFFF, "白"), (0xFFFFE15A, "黄"), (0xFFD9D9D9, "浅灰")];
    public static readonly (string, string)[] Edges = [("auto", "默认"), ("outline", "描边"), ("shadow", "阴影"), ("box", "背景框")];
    public static readonly (double, string)[] Outlines = [(0.6, "细"), (1, "标准"), (1.6, "粗"), (2.2, "特粗")];

    public string Label
    {
        get
        {
            var parts = new List<string>();
            if (Color != 0xFFFFFFFF) parts.Add(PlayerPreferences.Label(Colors, Color));
            if (Edge != "auto") parts.Add(PlayerPreferences.Label(Edges, Edge));
            if (Outline != 1 && Edge != "box") parts.Add(PlayerPreferences.Label(Outlines, Outline));
            return parts.Count == 0 ? "默认" : string.Join(" · ", parts);
        }
    }
}

/// <summary>
/// The player's settings, in the stable app's JSON (config.playback, config.danmaku,
/// config.segments), so an imported or synced configuration carries over.
/// </summary>
internal sealed class PlayerPreferences(EngineSettings settings)
{
    public static readonly (double, string)[] SubtitleScales = [(0.75, "小"), (1, "标准"), (1.25, "大"), (1.5, "特大")];
    public static readonly (double, string)[] HdrBrightness = [(1, "100%（原样）"), (0.85, "85%"), (0.7, "70%"), (0.55, "55%")];
    public static readonly (double, string)[] DanmakuFonts = [(28, "小"), (34, "中"), (40, "大"), (48, "特大")];
    public static readonly (double, string)[] DanmakuOpacities = [(0.4, "40%"), (0.6, "60%"), (0.85, "85%"), (1, "100%")];
    public static readonly (double, string)[] DanmakuAreas = [(0.25, "1/4 屏"), (0.5, "半屏"), (0.75, "3/4 屏"), (1, "全屏")];
    public static readonly (double, string)[] DanmakuSpeeds = [(12, "慢"), (9, "正常"), (6, "快")];

    public static string Label<T>((T, string)[] options, T value)
    {
        foreach (var (v, label) in options) if (EqualityComparer<T>.Default.Equals(v, value)) return label;
        return $"{value}";
    }

    private double Number(SettingsSection section, string key, double fallback, double min, double max) =>
        settings.Read(section)[key] is JsonValue v && v.GetValueKind() == System.Text.Json.JsonValueKind.Number
            ? Math.Clamp(v.GetValue<double>(), min, max) : fallback;

    private bool Flag(SettingsSection section, string key, bool fallback) =>
        settings.Read(section)[key] is JsonValue v && v.TryGetValue<bool>(out var b) ? b : fallback;

    private string Word(SettingsSection section, string key) =>
        settings.Read(section)[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : "";

    private void Put(SettingsSection section, string key, JsonNode value) => settings.Edit(section, o => o[key] = value);

    public double Volume { get => Number(SettingsSection.Playback, "volume", 1, 0, PlayerRules.MaxVolume); set => Put(SettingsSection.Playback, "volume", value); }
    public bool Muted { get => Flag(SettingsSection.Playback, "muted", false); set => Put(SettingsSection.Playback, "muted", value); }
    public double SubtitleScale { get => Number(SettingsSection.Playback, "subtitleScale", 1, 0.5, 2); set => Put(SettingsSection.Playback, "subtitleScale", value); }
    public double SecondSubtitleScale { get => Number(SettingsSection.Playback, "secondarySubtitleScale", 1, 0.5, 2); set => Put(SettingsSection.Playback, "secondarySubtitleScale", value); }
    public double SubtitleGap { get => Number(SettingsSection.Playback, "subtitleGap", 0, 0, 8); set => Put(SettingsSection.Playback, "subtitleGap", value); }
    /// <summary>100 = the usual place at the bottom; lower numbers are higher up (1 = 1% of the picture).</summary>
    public int SubtitlePosition { get => (int)Number(SettingsSection.Playback, "subtitlePosition", 100, 0, 150); set => Put(SettingsSection.Playback, "subtitlePosition", value); }
    public double HdrSubtitleBrightness { get => Number(SettingsSection.Playback, "hdrSubtitleBrightness", 1, 0.2, 1); set => Put(SettingsSection.Playback, "hdrSubtitleBrightness", value); }
    public double HdrGraphicBrightness { get => Number(SettingsSection.Playback, "hdrGraphicBrightness", 1, 0.2, 1); set => Put(SettingsSection.Playback, "hdrGraphicBrightness", value); }
    public double HdrTranslationBrightness { get => Number(SettingsSection.Playback, "hdrTranslationBrightness", 1, 0.2, 1); set => Put(SettingsSection.Playback, "hdrTranslationBrightness", value); }
    public void ResetSubtitleBrightness() => settings.Edit(SettingsSection.Playback, o =>
    {
        o.Remove("hdrSubtitleBrightness");
        o.Remove("hdrGraphicBrightness");
        o.Remove("hdrTranslationBrightness");
    });
    public bool HardwareDecoding { get => Flag(SettingsSection.Playback, "mpvHardwareDecoding", true); set => Put(SettingsSection.Playback, "mpvHardwareDecoding", value); }
    /// <summary>音画同步 in ms (positive = sound later).</summary>
    public int AudioDelayMs { get => (int)Number(SettingsSection.Playback, "audioDelayMs", 0, -3000, 3000); set => Put(SettingsSection.Playback, "audioDelayMs", value); }

    public SubtitleLook SubtitleLook
    {
        get => new((uint)(long)Number(SettingsSection.Playback, "subtitleColor", 0xFFFFFFFF, 0, uint.MaxValue),
            Word(SettingsSection.Playback, "subtitleEdge") is var e && SubtitleLook.Edges.Any(x => x.Item1 == e) ? e : "auto",
            Number(SettingsSection.Playback, "subtitleOutline", 1, 0.2, 4));
        set => settings.Edit(SettingsSection.Playback, o =>
        {
            o["subtitleColor"] = (long)value.Color;
            o["subtitleEdge"] = value.Edge;
            o["subtitleOutline"] = value.Outline;
        });
    }

    public double DanmakuFont { get => Number(SettingsSection.Danmaku, "fontSize", 34, 10, 120); set => Put(SettingsSection.Danmaku, "fontSize", value); }
    public double DanmakuOpacity { get => Number(SettingsSection.Danmaku, "opacity", 0.85, 0, 1); set => Put(SettingsSection.Danmaku, "opacity", value); }
    public double DanmakuArea { get => Number(SettingsSection.Danmaku, "area", 0.5, 0.05, 1); set => Put(SettingsSection.Danmaku, "area", value); }
    /// <summary>Seconds one comment takes across the picture.</summary>
    public double DanmakuSpeed { get => Number(SettingsSection.Danmaku, "speed", 9, 2, 60); set => Put(SettingsSection.Danmaku, "speed", value); }

    public SkipModes Skips
    {
        get
        {
            // Before version 2 「显示按钮」 was only the default, not a choice (the stable app upgrades it the same way).
            var old = Number(SettingsSection.Segments, "defaults_version", 1, 0, 1000) < 2;
            SkipMode Mode(string key, SkipMode fallback) => Word(SettingsSection.Segments, key) switch
            {
                "auto" => SkipMode.Auto, "off" => SkipMode.Off,
                "button" => old && fallback == SkipMode.Auto ? SkipMode.Auto : SkipMode.Button, _ => fallback,
            };
            return new SkipModes(Mode("intro", SkipMode.Auto), Mode("recap", SkipMode.Button), Mode("credits", SkipMode.Auto),
                Flag(SettingsSection.Segments, "first_episode_exception", true));
        }
        set => settings.Edit(SettingsSection.Segments, o =>
        {
            static string Name(SkipMode mode) => mode switch { SkipMode.Auto => "auto", SkipMode.Off => "off", _ => "button" };
            (o["intro"], o["recap"], o["credits"]) = (Name(value.Intro), Name(value.Recap), Name(value.Credits));
            o["first_episode_exception"] = value.FirstEpisodeException;
            // From here on 「显示按钮」 is a choice.
            if (o["defaults_version"] is not JsonValue v || !v.TryGetValue<int>(out var n) || n < 2) o["defaults_version"] = 2;
        });
    }
}

internal sealed partial class EngineTrialSession
{
    /// <summary>What the player calls itself to the server: the user's own text, else Viora's.</summary>
    public string PlayerUserAgent(string server) => PlaybackUserAgent(_store.Server(server));

    public PlayerPreferences Player => new(Settings);

    /// <summary>The versions already known, as the panel shows them.</summary>
    public IReadOnlyList<PlayerSource> SourcesHere(PlaybackSession session)
    {
        var id = session.ServerId;
        var name = ServerName(id);
        var kind = KindOf(id);
        var owner = ScopeOf(id);
        return session.Sources.Select(s => new PlayerSource(id, name, kind, session.Item, s) { Owner = owner }).ToList();
    }

    private ServerKind KindOf(string id) => _store.Server(id)?.Kind ?? ServerKind.Emby;

    /// <summary>The title drawn as art (TMDB); null without one, or without TMDB.</summary>
    public async Task<string?> TmdbLogo(bool tv, long id)
    {
        var config = TmdbSettingsForEngine();
        if (!VioraEngineMethods.TmdbEnabled(config)) return null;
        using var tmdb = new TmdbClient(_store, _identity, config);
        return (await tmdb.Title(tv, id)).LogoPath is { Length: > 0 } path ? path : null;
    }

    // ---- 详情: the same title on every server, TMDB's seasons and episodes, ratings. ----

    private TmdbClient? Tmdb()
    {
        var config = TmdbSettingsForEngine();
        return VioraEngineMethods.TmdbEnabled(config) ? new TmdbClient(_store, _identity, config) : null;
    }

    /// <summary>TMDB's page of the title, or null without TMDB.</summary>
    public async Task<TmdbDetail?> TmdbTitle(bool tv, long id)
    {
        using var tmdb = Tmdb();
        return tmdb is null ? null : await tmdb.Title(tv, id);
    }

    public async Task<TmdbEpisode[]> TmdbSeason(long id, int season)
    {
        using var tmdb = Tmdb();
        return tmdb is null ? [] : await tmdb.Season(id, season);
    }

    internal static TitleProbe DetailProbe(ServerItem? home, bool series, string? tmdbId, string? imdbId, TmdbCard? card)
    {
        var item = home?.Item;
        return new(series ? ItemKind.Series : ItemKind.Movie, card?.Title ?? item?.Name ?? "",
            card?.OriginalTitle ?? item?.OriginalTitle, card?.Year ?? item?.Year,
            tmdbId ?? item?.TmdbId, imdbId ?? item?.ImdbId, item?.TvdbId);
    }

    internal IReadOnlyList<ServerItem> LocalCopiesOf(ServerItem? home, TitleProbe probe)
    {
        var visible = VisibleServers();
        var found = new List<ServerItem>();
        if (home is not null && visible.Any(r => r.Id == home.ServerId)) found.Add(home);
        var owners = BoundVisibleIndexes();
        var eligible = visible.Where(r => r.Aggregate && owners.ContainsKey(r.Id) && !Offline(r.Id)).Select(r => r.Id).ToHashSet();
        foreach (var copy in _store.IndexCopies(probe))
            if (eligible.Contains(copy.ServerId) && (home is null || copy.ServerId != home.ServerId || copy.Item.Id != home.Item.Id))
                found.Add(copy);
        return ConfirmCopies(home, probe, found);
    }

    private static ServerItem[] ConfirmCopies(ServerItem? home, TitleProbe probe, IEnumerable<ServerItem> rows)
    {
        var candidates = rows.ToArray();
        var matched = VioraEngineMethods.ConfirmedCopies(probe, candidates);
        // A directly opened item can lack IDs, a name, or a season. Never lose the explicit pick.
        return home is not null && candidates.Contains(home) && !matched.Any(c => c.ServerId == home.ServerId && c.Item.Id == home.Item.Id) ? [home, .. matched] : matched;
    }

    internal sealed class CopyLookup
    {
        public readonly Dictionary<string, ServerReply> Replies = [];
        public readonly HashSet<string> Failed = [];
    }

    public async Task<IReadOnlyList<ServerItem>> CopiesOf(ServerItem? home, bool series, string? tmdbId, string? imdbId,
        Action<IReadOnlyList<ServerItem>>? partial = null, TmdbCard? card = null, CopyLookup? lookup = null)
    {
        var probe = DetailProbe(home, series, tmdbId, imdbId, card);
        var retry = lookup?.Failed.Count > 0;
        var offline = retry ? new HashSet<string>() : OfflineServers();
        var servers = VisibleServers().Where(r => r.Aggregate).ToArray();
        var live = lookup?.Replies ?? [];
        var missed = lookup?.Failed ?? [];
        foreach (var s in servers)
            if (s.Id != home?.ServerId && offline.Contains(s.Id)) missed.Add(s.Id);
        ServerItem[] Read()
        {
            var remote = servers.Where(r => live.TryGetValue(r.Id, out var reply) && Current(reply) &&
                Record(r.Id) is { Aggregate: true } current && VioraEngineMethods.ParentalServerVisible(current))
                .SelectMany(r => live[r.Id].Items!.Select(item => new ServerItem(r.Id, item)));
            return ConfirmCopies(home, probe, LocalCopiesOf(home, probe).Concat(remote));
        }
        var shown = Read();
        if (shown.Length > 0) partial?.Invoke(shown);
        var ready = Ready(offline);
        var primary = _primaryId;
        var pending = retry ? new List<Task>() : new List<Task>(RefreshIndexes(ready, primary, offline, all: false));
        if (!string.IsNullOrWhiteSpace(probe.Name) || !string.IsNullOrWhiteSpace(probe.OriginalTitle))
            pending.AddRange(servers.Where(r => r.Id != home?.ServerId && !offline.Contains(r.Id) && (!retry || missed.Contains(r.Id)))
                .Select(r => ReadServer(r, a => a.SearchCopies(probe), SideTimeout + TimeSpan.FromSeconds(1), r.Id == primary ? ready : null)));
        await foreach (var task in Task.WhenEach(pending))
        {
            try
            {
                if (task is Task<ServerReply> reply)
                {
                    var result = await reply;
                    if (!Current(result)) { missed.Add(result.Id); continue; }
                    missed.Remove(result.Id);
                    if (result.Items!.Length == 0) continue;
                    live[result.Id] = result;
                }
                else if (!(await (Task<IndexReply>)task).Changed) continue;
            }
            catch (Exception e) when (e is EngineException or InvalidOperationException or TimeoutException)
            {
                AppLog.Write($"operation=detailCopies errorCode={e.GetType().Name}");
                continue;
            }
            if (partial is null || !pending.Any(t => !t.IsCompleted)) continue;
            var next = Read();
            if (!SameItems(shown, next)) partial(shown = next);
        }
        return Read();
    }

    internal ServerAccount? AccountOf(string server) => server == ServerId ? _account : _others.TryGetValue(server, out var side) ? side.Account : null;

    public async Task<MediaItem[]> EpisodesOf(ServerItem series)
    {
        var server = series.ServerId;
        var scope = ScopeOf(server);
        var local = await Task.Run(() => _store.DownloadedEpisodes(server, scope, series.Item.Id));
        async Task<MediaItem[]> Remote()
        {
            if (await CardAccount(server) is not { } account) throw new FormException("剧集来源不可用");
            var rows = await account.Episodes(series.Item.Id, null);
            if (!ReferenceEquals(account, AccountOf(server))) throw new FormException("剧集账号已变更");
            return rows.Where(row => row.Kind == ItemKind.Episode && (string.IsNullOrEmpty(row.SeriesId) || row.SeriesId == series.Item.Id))
                .Select(row => row.SeriesId == series.Item.Id ? row : row with { SeriesId = series.Item.Id }).ToArray();
        }
        if (local.Length == 0) return await Remote();
        try
        {
            var remote = await Remote().WaitAsync(TimeSpan.FromSeconds(3));
            if (remote.Length > 0) return remote;
        }
        catch (Exception e) when (e is EngineException or TimeoutException or FormException) { }
        return ScopeOf(server) == scope && _store.Server(server) is { } record && VioraEngineMethods.ParentalServerVisible(record)
            ? local : [];
    }

    /// <summary>The versions of several titles on one server, read without preparing playback. Null when the server did not answer.</summary>
    public async Task<MediaSource[]?> VersionsOf(string server, IReadOnlyList<string> ids)
    {
        try
        {
            if (await CardAccount(server) is not { } account) return null;
            var sources = await account.VersionsOf(ids.ToArray());
            return ReferenceEquals(account, AccountOf(server)) ? sources : null;
        }
        catch (Exception e) when (e is EngineException or TimeoutException or FormException) { return null; }
    }

    /// <summary>The versions of one movie or episode on its server.</summary>
    public async Task<PlayerSource[]> SourcesOf(string server, MediaItem item)
    {
        if (await CardAccount(server) is not { } account) throw new FormException("无法连接片源服务器，请重试");
        var info = await _playbackInfo.Request(account, item.Id);
        if (!ReferenceEquals(account, AccountOf(server))) throw new FormException("片源账号已变更，请重新选择");
        var owner = ScopeOf(server);
        var name = ServerName(server);
        var kind = KindOf(server);
        return info.Sources.Select(s => new PlayerSource(server, name, kind, item, s) { Owner = owner }).ToArray();
    }

    // A title keeps its own server while another one plays, so these name the server.

    private ServerAccount On(string server) => AccountOf(server) ?? throw new InvalidOperationException("这台服务器没有登录");

    // An indexed card may already be on screen while its saved session is
    // still being restored. Artwork and clicks can join that same operation.
    private async Task<ServerAccount?> CardAccount(string server)
    {
        if (AccountOf(server) is { } active) return active;
        if (_store.Server(server) is not { } record || !VioraEngineMethods.ParentalServerVisible(record)
            || LocalUser(server) is not { Length: > 0 } user) return null;
        var scope = VioraEngineMethods.AccountScope(server, record.Kind, record.Username, user);
        if (!await ReadyFor(record) || ScopeOf(server) != scope) return null;
        return AccountOf(server);
    }

    public async Task<MediaItem?> NextUp(string server, string series) =>
        await CardAccount(server) is { } account ? await account.NextUp(series) : null;

    public async Task<MediaItem> Item(string server, string id)
    {
        var account = await CardAccount(server) ?? throw new FormException("服务器已断开或账号已切换，请重新选择影片");
        return await account.Item(id);
    }

    public Task SetFavorite(string server, MediaItem item, bool favorite) =>
        SetItemMark(server, item, favorite, isFavorite: true);

    public Task SetPlayed(string server, MediaItem item, bool played) =>
        SetItemMark(server, item, played, isFavorite: false);

    public async Task<PlaybackRequest?> Picture(string server, MediaItem item, uint width, bool backdrop = false) => await CardAccount(server) is not { } account ? null
        : backdrop ? await account.BackdropRequest(item, width) : await account.ImageRequest(item, width);

    /// <summary>The title as a picture, from its server.</summary>
    public async Task<PlaybackRequest?> Logo(string server, MediaItem item, uint width) => await CardAccount(server) is { } account ? await account.LogoRequest(item, width) : null;

    /// <summary>This version's download on its own server's account, if there is one.</summary>
    public DownloadEntry? DownloadOf(PlayerSource o, string dir)
    {
        var known = Downloads(dir).Find(o.ServerId, o.Item.Id, ScopeOf(o.ServerId), o.Source.Id);
        return known?.Source.Id == o.Source.Id ? known : null;
    }

    /// <summary>Resolve a completed copy locally, even when its server is offline.</summary>
    public async Task<DownloadAction> ToggleDownload(PlayerSource o, string dir, DownloadSelection? selection = null)
    {
        if (!SourceAllowed(o, o.ServerId)) throw new FormException("下载账号已切换，请重新选择版本");
        switch (DownloadOf(o, dir))
        {
            case { State: DownloadState.Downloading or DownloadState.Queued } running:
                Downloads(dir).Pause(running.Id);
                return DownloadAction.Paused;
            case { State: DownloadState.Paused or DownloadState.Failed } stopped:
                await ResumeAnywhere(stopped, dir);
                return DownloadAction.Resumed;
            case { State: DownloadState.Done }:
                return DownloadAction.OpenDownloads;
        }
        var account = On(o.ServerId);
        var info = await account.PlaybackInfo(o.Item.Id, true);
        var source = SelectSource(info, o.Source.Id);
        var request = ForPlayback(o.ServerId, await account.StreamRequest(source, info.PlaySessionId));
        var parental = Settings.Parental();
        if (!ReferenceEquals(account, AccountOf(o.ServerId)) || !SourceAllowed(o, o.ServerId) ||
            parental.Enabled && !VioraEngineMethods.ParentalAllowsItem(parental, o.Item, null))
            throw new FormException("下载账号或可见范围已变更，请重新选择版本");
        var entry = await Downloads(dir).Add(o.ServerId, ScopeOf(o.ServerId), o.Item, source, request);
        if (selection is not null)
        {
            try { await SaveAttachments(entry, dir, selection, o.Source, source); }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                AppLog.Fault("Download.Attachments", error);
                return DownloadAction.VideoOnly;
            }
        }
        return DownloadAction.Started;
    }

    public Task<IReadOnlyList<ExternalRating>> RatingsOf(MediaItem item, MediaItem? series = null) => Rate(RatingQueryOf(item, series));

    public Task<IReadOnlyList<ExternalRating>> RatingsOf(TmdbDetail title) =>
        Rate(new RatingQuery(title.Card.IsTv ? RatingKind.Series : RatingKind.Movie, title.ImdbId, title.Card.Id, null, null, null, null));

    private async Task<IReadOnlyList<ExternalRating>> Rate(RatingQuery? asked)
    {
        if (asked is not { } query) return [];
        var found = new List<ExternalRating>();
        using var resolver = new RatingsResolver(_store, _identity, Settings.RatingsConfig());
        foreach (var provider in resolver.Active())
        {
            // One service down does not hide the others.
            try { found.AddRange((await resolver.Resolve(provider, query)).Data.Ratings); }
            catch (EngineException e) { System.Diagnostics.Debug.WriteLine($"rating: {e.GetType().Name}"); }
        }
        return found.DistinctBy(r => r.Source).ToList();
    }

    /// <summary>Downloaded episodes are a subset, even when they include the current file.</summary>
    private async Task<(MediaItem[] Items, bool FromServer)> OwnEpisodes(TrialPlayback playback)
    {
        if (playback.Item.SeriesId is not { Length: > 0 } id) return ([], false);
        var account = PlaybackAccount(playback);
        if (playback.Download is not { } entry)
            return account is null ? ([], false) : (await account.Episodes(id, null), true);
        if (!AllowsPlayback(playback)) return ([], false);
        if (account is not null)
        {
            try
            {
                var episodes = await account.Episodes(id, null).WaitAsync(TimeSpan.FromSeconds(3));
                if (!AllowsPlayback(playback)) return ([], false);
                if (episodes.Any(e => e.Id == entry.Item.Id)) return (episodes, true);
            }
            catch (Exception e) when (e is EngineException or TimeoutException) { }
        }
        return (await Task.Run(() => _store.DownloadedEpisodes(entry.ServerId, entry.Account, id)), false);
    }

    // ---- 弹幕: search by hand, pick an episode, shift. ----

    /// <summary>The danmaku servers in use, or null when none is set.</summary>
    private DanmakuConfig? DanmakuSources()
    {
        var s = Settings.Danmaku;
        var sources = s.ActiveServers;
        return sources.Length == 0 && !(s.UseBuiltin && VioraEngineMethods.DanmakuBuiltinAvailable()) ? null
            : new DanmakuConfig(sources, s.UseBuiltin, Options.Convert, Options.Colors, Options.BlockWords, Options.SearchBlockWords, Options.DanmakuCount);
    }

    public bool DanmakuReady => DanmakuSources() is not null;

    public Task<DanmakuAnime[]> DanmakuFind(DanmakuTarget target, string keyword) => DanmakuSources() is { } config
        ? VioraEngineMethods.DanmakuSearch(config, keyword, target.Season, target.Movie) : Task.FromResult<DanmakuAnime[]>([]);

    public Task<DanmakuEpisode[]> DanmakuEpisodesOf(DanmakuAnime anime) => VioraEngineMethods.DanmakuEpisodes(anime);

    public async Task<DanmakuReport?> DownloadDanmaku(DanmakuAnime anime, DanmakuEpisode episode)
    {
        var config = DanmakuSources() ?? throw new InvalidOperationException("还没有配置弹幕服务器");
        return new(await VioraEngineMethods.DanmakuLoad(config, anime.Server, episode.EpisodeId, $"{anime.Title} · {episode.Title}"), []);
    }

    public void RememberDanmaku(DanmakuTarget target, DanmakuAnime anime, DanmakuEpisode episode, int index, long shift)
    {
        var offset = target.Episode is { } number ? (episode.Number ?? index + 1) - number : 0;
        VioraEngineMethods.DanmakuSetChoice(_store, target.Key,
            new DanmakuChoice(anime.Server, anime.AnimeId, anime.Title, offset, shift));
    }

    public long DanmakuShiftOf(DanmakuTarget target) => VioraEngineMethods.DanmakuChoice(_store, target.Key)?.ShiftMs ?? 0;

    public void SetDanmakuShift(DanmakuTarget target, long ms)
    {
        var before = VioraEngineMethods.DanmakuChoice(_store, target.Key);
        VioraEngineMethods.DanmakuSetChoice(_store, target.Key,
            before is null ? new DanmakuChoice(null, null, null, 0, ms) : before with { ShiftMs = ms });
    }

    // ---- 片头片尾标记 (one per season or movie, on this device like the stable app). ----

    public ManualMark Mark(string serverId, MediaItem item)
    {
        var mark = _store.SegmentMark(serverId, item);
        return new ManualMark(mark.IntroStartMs, mark.IntroEndMs, mark.CreditsFromEndMs);
    }

    public void SaveMark(string serverId, MediaItem item, ManualMark mark) =>
        _store.SaveSegmentMark(serverId, item, new SegmentMark(mark.IntroStartMs, mark.IntroEndMs, mark.CreditsFromEndMs));
}
