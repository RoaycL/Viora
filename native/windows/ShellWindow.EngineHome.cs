#if VIORA_ENGINE
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using uniffi.viora_engine;
using Viora.WinUI.EngineTrial;
using Viora.WinUI.Mpv;

namespace Viora.WinUI;

// 首页 on a media server, in the stable app's look: the big backdrop with title, summary and
// facts, then the rows. The engine supplies the data; EngineHomeSurface draws it
// (详情: ShellWindow.EngineDetail.cs).
internal sealed partial class ShellWindow
{
    private const uint HomePosterWidth = 440;   // 220 design px cards at up to 200% scaling
    private const uint HomeBackdropWidth = 1920;
    private EngineTrialSession? _engine;
    private PosterCache? _engineImages;

    private EngineTrialSession Engine
    {
        get
        {
            if (_engine is null)
            {
                ObjectDisposedException.ThrowIf(_exiting, this);
                var engine = _engine = EnginePlaces.NewSession();
                var queue = DispatcherQueue;
                void Warn(string message) => queue.TryEnqueue(() => { if (!_exiting) SayOnHome(message); });
                engine.PlaybackWarning += Warn;
                Closed += (_, _) =>
                {
                    _engineHome?.StopTrailer();
                    ClearHomeNotice();
                    _homeWarm?.Cancel();
                    foreach (var layer in _layers) layer.Detail?.Close();
                    _stopServerStatus?.Invoke();
                    _stopServerStatus = null;
                    _observedDownloads?.SetListener(null);
                    _observedDownloads = null;
                    engine.PlaybackWarning -= Warn;
                    if (_enginePage is SettingsPage settings) settings.Leave();
                    engine.Dispose();
                    _engine = null;
                };
                if (engine.MigrationNotice is { } imported)
                    queue.TryEnqueue(() => { if (!_exiting) { RefreshPins(); SayOnHome(imported); } });
                engine.ImportStableMedia();
            }
            return _engine;
        }
    }

    private PosterCache EngineImages => _engineImages ??= new PosterCache(
        System.IO.Path.Combine(EnginePlaces.DataDir, "images"), Engine.Picture);

    private EngineHomeSurface? _engineHome;

    /// <summary>What 首页 showed last: it is there at once the next time and refreshed behind it.</summary>
    private sealed class HomeKept
    {
        public required (string Servers, TmdbConfig Tmdb) Scope { get; init; }
        public required Dictionary<string, string> Names { get; init; }
        public IReadOnlyList<ServerItem> Resume { get; set; } = [];
        public IReadOnlyList<ServerItem> Recent { get; set; } = [];
        public DateTimeOffset? ResumeAt, RecentAt;
        public (string Row, double Offset)? Anchor;
        public required HashSet<string> Visible { get; init; }
        // Keep only display text, scoped to this set of signed-in accounts.
        public Dictionary<string, string> Quality { get; } = [];
        public HashSet<string> QualityAsked { get; } = [];
        public Dictionary<TmdbRow, TmdbCard[]> Titles { get; } = [];
        public TmdbPerson[] People { get; set; } = [];
    }

    private HomeKept? _homeKept;
    private int _resumeTurn;

    private const string ResumeRow = "resume", RecentRow = "recent", PeopleRow = "people", NetworkRow = "networks";
    /// <summary>The stable app's rows in its order.</summary>
    private static readonly string[] HomeOrder =
        [ResumeRow, RecentRow, nameof(TmdbRow.NowPlaying), nameof(TmdbRow.OnTheAir), nameof(TmdbRow.TrendingWeek), nameof(TmdbRow.AnimeToday), PeopleRow, NetworkRow, nameof(TmdbRow.TopRatedTv)];
    private static readonly (TmdbRow Row, string Title)[] TmdbHomeRows =
        [(TmdbRow.NowPlaying, "正在热映"), (TmdbRow.OnTheAir, "正在播出"), (TmdbRow.TrendingWeek, "本周趋势"), (TmdbRow.AnimeToday, "今日动漫"), (TmdbRow.TopRatedTv, "高分剧集")];

    private static string HomeTitle(string id) => id switch
    {
        ResumeRow => "继续观看", RecentRow => "最近入库", PeopleRow => "热门人物", NetworkRow => "播出平台",
        _ => TmdbHomeRows.First(r => r.Row.ToString() == id).Title,
    };

    private static string HomeHeading(string title, bool syncing, int missed, DateTimeOffset? at)
    {
        if (syncing) return title + " · 同步中";
        if (missed == 0) return title;
        var prior = at?.ToLocalTime();
        return title + $" · {missed} 台未更新" + (prior is null ? "" : $" · 上次更新 {prior:MM-dd HH:mm}");
    }

    /// <summary>首页: every row has its place at once and fills when its own source answers.</summary>
    private void ShowEngineHome()
    {
        var rows = HomeOrder.Where(Engine.HomeRowVisible).ToHashSet();
        var home = new EngineHomeSurface(HomeOrder, ResumeRow);
        if (Engine.HomeTrailersEnabled) home.TrailerRequest = ResolveTrailer;
        Task<PlaybackRequest?> ResolveTrailer(string server, string item) =>
            !_exiting && !_openingStream && _mpvPage is null && _playerWindow is null &&
            ReferenceEquals(TopRows, home) && GetForegroundWindow() == WinRT.Interop.WindowNative.GetWindowHandle(this) &&
            Engine.HomeTrailersEnabled
                ? Engine.HomeTrailer(server, item) : Task.FromResult<PlaybackRequest?>(null);
        _view.Visibility = Visibility.Collapsed;
        _welcomeBackdrop.Visibility = Visibility.Collapsed;
        _engineHome = home;
        UpdateHomeRotation();
        AddAccelerator(home, Windows.System.VirtualKey.O, Windows.System.VirtualKeyModifiers.Control, () => OpenPlayer());

        var scope = Engine.HomeScope;
        var visible = Engine.VisibleServers();
        if (_homeKept is not { } kept || kept.Scope != scope || !kept.Visible.SetEquals(rows)) _homeKept = kept = new HomeKept
        {
            Scope = scope,
            Visible = rows,
            Names = visible.ToDictionary(r => r.Id, r => r.Name.Length > 0 ? r.Name : r.Username),
        };
        home.Quality = kept.Quality;
        // Restore before the first proximity check, otherwise a deep return
        // launches requests for the first screen as well as the target rows.
        home.PendingAnchor = kept.Anchor;
        bool Alive() => ReferenceEquals(_engineHome, home) && !_exiting;
        var tmdb = Engine.TmdbOn;
        var servers = visible.Length > 0;
        void ToSettings() => SelectPage(ShellPage.Settings);

        // ---- the top: 今日趋势, else what came in last, else why there is nothing ----
        var trendingFailed = false;
        var trendingAsked = false;
        void ShowTop()
        {
            var trending = kept.Titles.GetValueOrDefault(TmdbRow.TrendingDay) ?? [];
            var features = trending.Where(c => !string.IsNullOrEmpty(c.BackdropPath)).Take(8).Select(c => TmdbFeature(c, "今日趋势")).ToList();
            if (features.Count == 0)
                features = kept.Recent.Where(o => !string.IsNullOrEmpty(o.Item.BackdropImageTag)).Take(8).Select(o => ServerFeature(o, "最近入库")).ToList();
            if (features.Count > 0) home.Features(features);
            else if (!tmdb) home.Welcome(servers ? null : () => { SelectPage(ShellPage.Library); EditServer(null); }, ToSettings);
            else if (trendingFailed) home.TopNote("今日推荐", "推荐加载失败", "重试", () => _ = FillTrending());
            else if (trendingAsked) home.TopNote("今日推荐", "暂无今日推荐", "重试", () => _ = FillTrending());
            else home.TopWaiting();
        }
        async Task FillTrending()
        {
            trendingFailed = trendingAsked = false;
            ShowTop();
            try
            {
                var titles = await Engine.TmdbTitles(TmdbRow.TrendingDay);
                if (Alive()) kept.Titles[TmdbRow.TrendingDay] = titles;
            }
            catch (Exception e) when (Expected(e)) { trendingFailed = true; }
            trendingAsked = true;
            if (Alive()) ShowTop();
        }

        async Task FillRecent(Task<bool>? ready, IReadOnlySet<string>? retry = null)
        {
            string[] missed = [];
            void Retry() { if (Alive()) _ = ThenBadges(FillRecent(null, missed.ToHashSet())); }
            void Show(IReadOnlyList<ServerItem> items, bool syncing = true)
            {
                if (!Alive()) return;
                if (items.Count == 0 && missed.Length > 0)
                {
                    home.Missing(RecentRow, "最近入库", MediaCardShape.Poster, $"{missed.Length} 台服务器的索引暂时不可用", "重试", Retry);
                    return;
                }
                var changed = !EngineTrialSession.SameItems(kept.Recent, items);
                kept.Recent = items;
                home.Row(RecentRow, new MediaRow(HomeHeading("最近入库", syncing, missed.Length, kept.RecentAt), MediaCardShape.Poster, items.Select(o => PosterCard(o) with
                    { Feature = ServerFeature(o, "最近入库", kept.Names.GetValueOrDefault(o.ServerId, "")) }).ToList()), missed.Length > 0 ? Retry : null);
                if (changed && kept.Titles.GetValueOrDefault(TmdbRow.TrendingDay)?.Any(c => !string.IsNullOrEmpty(c.BackdropPath)) != true) ShowTop();
            }
            if (kept.Recent.Count > 0) Show(kept.Recent);
            else home.Waiting(RecentRow, "最近入库", MediaCardShape.Poster);
            try
            {
                var items = await Engine.RecentlyAdded(p => { if (p.Count > 0) Show(p); }, ready, (failed, at) =>
                {
                    missed = failed;
                    if (Alive()) kept.RecentAt = PlayerRules.TimeOf(at);
                }, retry);
                Show(items, false);
            }
            catch (Exception e) when (Expected(e))
            {
                if (!Alive()) return;
                AppLog.Fault("Home.Recent", e);
                missed = visible.Where(r => r.IndexEnabled && (retry is null || retry.Contains(r.Id))).Select(r => r.Id).ToArray();
                Show(kept.Recent, false);
            }
        }

        async Task FillTitles(TmdbRow row, string title)
        {
            var id = row.ToString();
            void Show(TmdbCard[] cards, string heading) => home.Row(id, new MediaRow(heading, MediaCardShape.Poster, cards.Select(c => TitleCard(c) with { Feature = TmdbFeature(c, title) }).ToList()));
            var before = kept.Titles.GetValueOrDefault(row) ?? [];
            if (before.Length > 0) Show(before, title);
            else home.Waiting(id, title, MediaCardShape.Poster);
            try
            {
                var cards = await Engine.TmdbTitles(row);
                if (!Alive()) return;
                kept.Titles[row] = cards;
                if (cards.Length > 0) Show(cards, title);
                else home.Missing(id, title, MediaCardShape.Poster, "暂无推荐内容", "重试", () => _ = FillTitles(row, title));
            }
            catch (Exception e) when (Expected(e))
            {
                if (!Alive()) return;
                if (before.Length > 0) Show(before, title + " · 暂未刷新");
                else home.Missing(id, title, MediaCardShape.Poster, "推荐加载失败", "重试", () => _ = FillTitles(row, title));
            }
        }

        async Task FillPeople()
        {
            void Show() => home.Row(PeopleRow, new MediaRow("热门人物", MediaCardShape.Person, kept.People.Select(PersonCard).ToList()));
            if (kept.People.Length > 0) Show();
            else home.Waiting(PeopleRow, "热门人物", MediaCardShape.Person);
            var failed = false;
            try
            {
                var people = await Engine.PopularPeople();
                if (Alive()) kept.People = people;
            }
            catch (Exception e) when (Expected(e)) { failed = true; }
            if (!Alive()) return;
            if (kept.People.Length > 0) Show();
            else home.Missing(PeopleRow, "热门人物", MediaCardShape.Person, failed ? "人物加载失败" : "暂无人物推荐", "重试", () => _ = FillPeople());
        }

        if (servers && (rows.Contains(ResumeRow) || rows.Contains(RecentRow)))
        {
            // Both rows start immediately, but only one may restore the account.
            // A later visit or post-playback refresh checks its own session.
            // Each row asks for its badges as soon as it is final, not after the slower one.
            var ready = Engine.HomeReady();
            if (rows.Contains(ResumeRow)) _ = ThenBadges(FillResume(home, kept, ready));
            if (rows.Contains(RecentRow)) _ = ThenBadges(FillRecent(ready));
        }
        async Task ThenBadges(Task row)
        {
            await row;
            FillHomeQuality(home, kept);
        }
        if (tmdb)
        {
            _ = FillTrending();
            foreach (var (row, title) in TmdbHomeRows)
            {
                var id = row.ToString();
                if (!rows.Contains(id)) continue;
                home.Waiting(id, title, MediaCardShape.Poster);
                home.WhenNear(id, () => { if (Alive()) _ = FillTitles(row, title); });
            }
            if (rows.Contains(PeopleRow))
            {
                home.Waiting(PeopleRow, "热门人物", MediaCardShape.Person);
                home.WhenNear(PeopleRow, () => { if (Alive()) _ = FillPeople(); });
            }
            if (rows.Contains(NetworkRow)) home.Row(NetworkRow, new MediaRow("播出平台", MediaCardShape.Brand, VioraEngineMethods.TmdbNetworks().Select(n => new MediaCard($"network-{n.Id}", n.Name,
                () => ShowEngineCards(n.Name, "正在播出的剧", () => Engine.NetworkTitles(n.Id))) { Picture = () => TmdbArt(n.LogoPath, "w300", 300) }).ToList()));
        }
        else
        {
            ShowTop();
            const string note = "配置 TMDB 后显示（设置 → 接口与网络）";
            foreach (var (row, title) in TmdbHomeRows)
                if (rows.Contains(row.ToString())) home.Missing(row.ToString(), title, MediaCardShape.Poster, note, "设置 TMDB", ToSettings);
            if (rows.Contains(PeopleRow)) home.Missing(PeopleRow, "热门人物", MediaCardShape.Person, note, "设置 TMDB", ToSettings);
        }

        _root.Children.Insert(Math.Max(0, _root.Children.IndexOf(_railShade)), home);
        WhenLoaded(home, () =>
        {
            if (!Alive() || _layers.Count != 0 || _enginePage is not null) return;
            home.FocusFirst(_keyboard ? FocusState.Keyboard : FocusState.Programmatic);
        });
    }

    private static bool Expected(Exception e) => e is EngineException or InvalidOperationException or ObjectDisposedException;

    private async Task FillResume(EngineHomeSurface home, HomeKept kept, Task<bool>? ready = null, IReadOnlySet<string>? retry = null)
    {
        var turn = ++_resumeTurn;
        IReadOnlyList<string> missed = [];
        bool Alive() => turn == _resumeTurn && ReferenceEquals(_engineHome, home) && !_exiting;
        void Retry() { if (Alive()) _ = FillResume(home, kept, retry: missed.ToHashSet()); }
        void Show(IReadOnlyList<ServerItem> items, bool syncing)
        {
            if (!Alive()) return;
            kept.Resume = items;
            if (!syncing && missed.Count == 0) kept.ResumeAt = DateTimeOffset.Now;
            if (items.Count == 0 && missed.Count > 0)
            {
                home.Missing(ResumeRow, "继续观看", MediaCardShape.Landscape, $"{missed.Count} 台服务器的观看记录暂时不可用", "重试", Retry);
                return;
            }
            home.Row(ResumeRow, new MediaRow(HomeHeading("继续观看", syncing, missed.Count, kept.ResumeAt), MediaCardShape.Landscape,
                items.Select(o => ResumeCard(o, kept.Names.GetValueOrDefault(o.ServerId, ""))).ToList()), missed.Count > 0 ? Retry : null);
        }
        if (kept.Resume.Count > 0) Show(kept.Resume, true);
        else home.Waiting(ResumeRow, "继续观看", MediaCardShape.Landscape);
        try { Show(await Engine.ContinueWatching(p => Show(p, true), ready, ids => missed = ids, retry), false); }
        catch (Exception e) when (Expected(e))
        {
            if (!Alive()) return;
            missed = Engine.VisibleServers().Where(r => retry is null || retry.Contains(r.Id)).Select(r => r.Id).ToArray();
            Show(kept.Resume, false);
            if (Alive()) SayOnHome("服务器暂时连不上：" + EngineTrialSession.Describe(e));
        }
    }

    /// <summary>After playing: the title moves to the front of 继续观看, once the server has heard where it stopped.</summary>
    private async void RefreshResume()
    {
        if (_engineHome is not { } home || _homeKept is not { } kept || !kept.Visible.Contains(ResumeRow)) return;
        var turn = ++_resumeTurn;
        await Task.Delay(TimeSpan.FromSeconds(1.5));
        if (turn != _resumeTurn || !ReferenceEquals(_engineHome, home) || _exiting) return;
        await FillResume(home, kept);
        FillHomeQuality(home, kept);
    }

    /// <summary>观看记录's card, with the title at the top of the page while it is in focus. A finished one opens at what comes next.</summary>
    private MediaCard ResumeCard(ServerItem o, string server) => WatchedCard(o, server) with
    {
        Open = () => { if (o.Item.UserData?.Played == true) OpenWatched(o.Item, o.ServerId, next: true); else PlayOn(o); },
        Feature = ServerFeature(o, "继续观看", server), Rest = o.Item.UserData?.Played == true ? null : () => WarmUp(o),
    };

    private CancellationTokenSource? _homeWarm;

    private void FillHomeQuality(EngineHomeSurface home, HomeKept owner)
    {
        bool Alive() => ReferenceEquals(_engineHome, home) && ReferenceEquals(_homeKept, owner) && !_exiting;
        if (!Alive()) return;
        bool Ask(ServerItem card)
        {
            var key = KeyOf(card);
            return !owner.Quality.ContainsKey(key) && owner.QualityAsked.Add(key);
        }

        // Leave room for both rows even when one server fills all of 继续观看.
        var cards = owner.Resume.Take(20).Concat(owner.Recent).Concat(owner.Resume.Skip(20));
        foreach (var group in cards.Where(o => o.Item.Kind is ItemKind.Movie or ItemKind.Episode).GroupBy(o => o.ServerId))
        {
            var batch = group.Where(Ask).Take(40).ToArray();
            if (batch.Length > 0) _ = Fill(group.Key, batch);
        }

        async Task Fill(string server, ServerItem[] batch)
        {
            // Not answered, or answered after 首页 was left, is not "no quality": the next visit to 首页 asks again.
            void Release() { foreach (var card in batch) owner.QualityAsked.Remove(KeyOf(card)); }
            try
            {
                var versions = await Engine.VersionsOf(server, batch.Select(o => o.Item.Id).ToArray());
                if (versions is null || !Alive())
                {
                    Release();
                    return;
                }
                // A detail or playback request may have filled the badge meanwhile.
                foreach (var card in batch)
                    if (!owner.Quality.ContainsKey(KeyOf(card))) HomeQuality(owner, server, card.Item, versions);
            }
            catch (Exception e) when (Expected(e)) { Release(); }
        }
    }

    // 首页 reads one metadata batch per server. Player, detail and preload responses can update it too.
    // Never resolve a stream or infer quality from a title or poster.
    private static string? HomeQualityLabel(string itemId, IEnumerable<MediaSource> versions)
    {
        // The highest-width version and its own range, never a mix of two files.
        var best = versions.Where(s => s.ItemId == itemId && PlayerRules.Video(s) is { Width: > 0 })
            .MaxBy(s => PlayerRules.Video(s)!.Width);
        if (best is null) return null;
        var resolution = PlayerRules.Resolution(best);
        var range = PlayerRules.Range(best);
        return range == "SDR" ? resolution : $"{resolution} · {range}";
    }

    private void HomeQuality(HomeKept? owner, string server, MediaItem item, IEnumerable<MediaSource> versions)
    {
        if (owner is null || !ReferenceEquals(owner, _homeKept) || _exiting ||
            item.Kind is not (ItemKind.Movie or ItemKind.Episode)) return;
        var key = KeyOf(new ServerItem(server, item));
        var label = HomeQualityLabel(item.Id, versions);
        if (label is null)
        {
            if (!owner.Quality.Remove(key)) return;
        }
        else
        {
            if (owner.Quality.GetValueOrDefault(key) == label) return;
            // Keep the current shelves even after browsing a long series in a detail page.
            if (owner.Quality.Count >= 128)
                foreach (var stale in owner.Quality.Keys.Except(owner.Resume.Concat(owner.Recent).Select(KeyOf)).ToArray())
                    owner.Quality.Remove(stale);
            owner.Quality[key] = label;
        }
        if (_engineHome is { } home)
            home.DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
            {
                if (!_exiting && ReferenceEquals(home, _engineHome)) home.QualityChanged(key);
            });
    }

    /// <summary>播放预加载: a title somebody stays on is likely the next one to play.</summary>
    private async void WarmUp(ServerItem o)
    {
        if (_exiting || _openingStream || _mpvPage is not null || _engineHome is not { } home || !ReferenceEquals(home, TopRows)) return;
        _homeWarm?.Cancel();
        using var stop = _homeWarm = new CancellationTokenSource();
        try
        {
            var engine = Engine;
            var owner = _homeKept;
            if (engine.Options.Preload && await engine.DownloadedSource(o.ServerId, o.Item.Id) is null &&
                !stop.IsCancellationRequested && await engine.SourcesOf(o.ServerId, o.Item) is [var first, ..] sources &&
                !stop.IsCancellationRequested && ReferenceEquals(home, TopRows))
            {
                HomeQuality(owner, o.ServerId, o.Item, sources.Select(s => s.Source));
                await engine.Preload(first, engine.ResumeAt([first], first), stop.Token);
            }
        }
        catch (Exception e) when (e is EngineException or InvalidOperationException or FormException or TimeoutException) { Viora.WinUI.Mpv.MpvTrace.Write($"preload: {e.GetType().Name}"); }
        finally { if (ReferenceEquals(stop, _homeWarm)) _homeWarm = null; }
    }

    private MediaCard PersonCard(TmdbPerson p) => new($"person-{p.Id}", p.Name, () => ShowEngineCards(p.Name, "参与的作品", () => Engine.PersonCredits(p.Id)))
    {
        Subtitle = p.Role, Picture = p.ProfilePath is { Length: > 0 } face ? () => TmdbArt(face, "w185", 320) : null,
    };

    /// <summary>A TMDB title only shows what it is; its page looks for it on the servers.</summary>
    private MediaCard TitleCard(TmdbCard c) => new($"tmdb-{c.Id}", c.Title, () => Open(new EngineDetail(this, c)))
    {
        Subtitle = PlayerRules.PosterLine(c), Picture = c.PosterPath is { Length: > 0 } poster ? () => TmdbArt(poster, "w500", (int)HomePosterWidth) : null,
    };

    private HomeFeature TmdbFeature(TmdbCard card, string badge) =>
        new($"tmdb-{card.Id}", card.Title, badge, card.IsTv ? "剧集" : "电影", () => Open(new EngineDetail(this, card)))
        {
            LatinTitle = card.OriginalTitle, Year = card.Year, Genres = card.Genres, Rating = card.Rating, Overview = card.Overview,
            Artwork = (card.BackdropPath, card.PosterPath),
            Backdrop = card.BackdropPath is { Length: > 0 } path ? () => TmdbArt(path, "w1280", (int)HomeBackdropWidth) : null,
            Logo = () => TitleArt(card.IsTv, card.Id),
        };

    private HomeFeature ServerFeature(ServerItem o, string badge, string server = "")
    {
        var item = o.Item;
        var episode = item.Kind == ItemKind.Episode;
        var kind = item.Kind switch { ItemKind.Series => "剧集", ItemKind.Episode => "单集", _ => "电影" };
        return new HomeFeature(KeyOf(o), episode ? item.SeriesName ?? item.Name : item.Name, badge, server.Length > 0 ? $"{kind} · {server}" : kind, () => OpenOn(o))
        {
            LatinTitle = episode ? $"{PlayerRules.EpisodeCode(item)}  {item.Name}".Trim() : item.OriginalTitle,
            Year = item.Year, Genres = item.Genres, Rating = item.CommunityRating is > 0 ? item.CommunityRating : null, Overview = item.Overview ?? "",
            Play = item.Kind == ItemKind.Series ? () => OpenOn(o) : () => PlayOn(o),
            TrailerMovie = item.Kind == ItemKind.Movie ? (o.ServerId, item.Id) : null,
            Artwork = (item.BackdropImageTag, item.PrimaryImageTag),
            Backdrop = () => ServerArt(o.ServerId, item, (int)HomeBackdropWidth, backdrop: true),
            Logo = episode ? null : async () => await ServerLogo(o) ?? (Engine.TmdbOn && long.TryParse(item.TmdbId, out var tmdb) ? await TitleArt(item.Kind == ItemKind.Series, tmdb) : null),
        };
    }

    private Border? _homeNotice;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _homeNoticeTimer;

    private void ShowRemoved(string name) => SayOnHome($"已删除「{name}」", seconds: 3);

    private void ClearHomeNotice()
    {
        _homeNoticeTimer?.Stop();
        _homeNoticeTimer = null;
        if (!_exiting && _homeNotice is { } note) Motion.NoteOut(note, () => _root.Children.Remove(note));
        _homeNotice = null;
    }

    private void SayOnHome(string text, int seconds = 5)
    {
        if (_exiting) return;
        // A note already showing is replaced in place with a nudge; a new one rises in.
        var showing = _homeNotice is not null;
        if (_homeNotice is { } old) { _homeNoticeTimer?.Stop(); _homeNoticeTimer = null; _root.Children.Remove(old); _homeNotice = null; }
        var words = new TextBlock { Text = text, FontFamily = BodyFont, FontSize = 18, Foreground = White, TextWrapping = TextWrapping.Wrap, MaxWidth = 620, VerticalAlignment = VerticalAlignment.Center };
        var note = PlayerUi.Note(words, new Border { Width = 22, Height = 22, VerticalAlignment = VerticalAlignment.Center, Child = PlayerUi.NoteMark(text, 22) }, 24);
        (note.HorizontalAlignment, note.VerticalAlignment, note.Margin, note.IsHitTestVisible) =
            (HorizontalAlignment.Center, VerticalAlignment.Bottom, new Thickness(0, 0, 0, 60), false);
        note.Tag = text;
        Motion.NoteIn(note, showing);
        Canvas.SetZIndex(note, 40);
        _homeNotice = note;
        _root.Children.Add(note);
        var timer = _homeNoticeTimer = DispatcherQueue.CreateTimer();
        timer.Interval = TimeSpan.FromSeconds(seconds);
        timer.IsRepeating = false;
        timer.Tick += (_, _) =>
        {
            // A tick already queued by the previous timer must not dismiss its replacement.
            if (ReferenceEquals(_homeNotice, note)) ClearHomeNotice();
        };
        timer.Start();
    }

    private async Task<MediaArt?> TmdbArt(string path, string size, int width) =>
        await EngineImages.File($"tmdb|{path}|{size}", () => Task.FromResult<PlaybackRequest?>(new PlaybackRequest(Engine.TmdbImage(path, size), []))) is { } file
            ? new MediaArt(file, width) : null;

    private async Task<DecodedArt?> TitleArt(bool tv, long id) =>
        await Engine.TmdbLogo(tv, id) is { } path && await TmdbArt(path, "w500", 620) is { } art ? await art.Decode() : null;

    private bool _openingStream;

    private async Task PlayOnEngine(ServerItem selected, string? sourceId = null, long? atMs = null, bool ask = true, bool manual = false)
    {
        if (await PrepareStream(selected, sourceId, atMs, ask, manual: manual) is { } stream)
            OpenServerPlayer(stream);
    }

    // Resolution may take seconds. Neither the current login nor its player is
    // touched until the caller explicitly adopts the returned stream.
    private async Task<ServerStream?> PrepareStream(ServerItem selected, string? sourceId = null, long? atMs = null, bool ask = false, bool nextEpisode = false, DownloadEntry? requested = null, MediaSource? previous = null, bool refresh = false, string? lineId = null, bool manual = false)
    {
        var started = Environment.TickCount64;
        if (_exiting) return null;
        if (_openingStream) throw new FormException("正在打开视频，请稍后重试");
        _engineHome?.StopTrailer();
        _homeWarm?.Cancel();
        var engine = Engine;
        _openingStream = true;
        var page = _mpvPage;
        var window = _playerWindow;
        var origin = TopRows;
        var home = _homeKept;
        bool Cancelled() => _exiting || !ReferenceEquals(page, _mpvPage) || !ReferenceEquals(window, _playerWindow) ||
            (page is null && window is null && !ReferenceEquals(origin, TopRows));
        PlaybackSession? session = null;
        try
        {
            var local = refresh ? null : await engine.LocalPlayback(selected, sourceId, atMs, requested);
            if (local is not null)
            {
                try
                {
                    if (Cancelled()) return null;
                    var disk = BuildStream(engine, local, new Uri(local.Url), (local.Subtitles ?? []).Select(s => new Uri(s.Url)).ToList(), started);
                    local = null; // The recorder owns any restored account.
                    return disk;
                }
                finally { local?.Restored?.Dispose(); }
            }
            if (Cancelled()) return null;
            session = await engine.Versions(selected, allowSide: true, nextEpisode: nextEpisode, refresh: refresh, lineId: lineId);
            if (Cancelled()) return null;
            HomeQuality(home, selected.ServerId, selected.Item, session.Sources);
            if (ask && sourceId is null && session.Sources.Length > 1 && !Watched)
            {
                // Resolving sources may outlive the page. Never silently play the first
                // version when the owner of the chooser has disappeared.
                if (origin is not { IsLoaded: true, XamlRoot: { IsHostVisible: true } root } ||
                    !ReferenceEquals(root, _root.XamlRoot)) return null;
                var list = new ListView { ItemsSource = session.Sources.Select(SourceCaption).ToList(), SelectedIndex = 0 };
                try
                {
                    var dialog = PlayerUi.Dress(new ContentDialog { Title = "选择版本", Content = list, PrimaryButtonText = "播放", CloseButtonText = "取消", XamlRoot = root });
                    if (await dialog.ShowAsync() != ContentDialogResult.Primary) return null;
                }
                catch (Exception e) when (e.HResult == unchecked((int)0x80070490))
                {
                    AppLog.Fault("Player.VersionDialog", e);
                    if (!Cancelled() && origin.IsLoaded) SayOnHome("无法打开版本选择，请重新点击播放");
                    return null;
                }
                if (Cancelled() || !origin.IsLoaded || !ReferenceEquals(origin.XamlRoot, root) || list.SelectedIndex < 0) return null;
                sourceId = session.Sources[list.SelectedIndex].Id;
                manual = true;
            }
            if (nextEpisode && sourceId is null && session.Sources.Length > 1)
                sourceId = PlayerRules.EpisodeSourceId(previous, engine.SourcesHere(session), engine.Options.Order);
            if (refresh && !manual && previous is not null && sourceId is not null && !session.Sources.Any(s => s.Id == sourceId))
            {
                var fresh = await session.Transport.Item(selected.Item.Id);
                if (Cancelled()) return null;
                engine.CheckCurrent(session);
                sourceId = PlayerRules.Replacement(selected.Item, previous, fresh, engine.SourcesHere(session), engine.Options.Order)
                    ?? throw new VersionUnavailable();
                session.RememberChoice = false;
            }
            session.ExplicitVersion = manual;
            var playback = await engine.Open(session, sourceId, atMs);
            if (Cancelled()) return null;
            var url = new Uri(await session.VideoAddress(playback));
            var subtitles = new List<Uri>();
            foreach (var sub in playback.Subtitles ?? [])
            {
                if (Cancelled()) return null;
                try { subtitles.Add(new Uri(await session.Address(sub.Url, sub.Headers))); }
                catch (Exception e) when (e is not OutOfMemoryException)
                {
                    AppLog.Write($"operation=playback stage=subtitle outcome=failed errorCode={e.GetType().Name}");
                }
            }
            if (Cancelled()) return null;
            engine.CheckCurrent(session);
            var stream = BuildStream(engine, playback, url, subtitles, started);
            session = null; // The recorder owns all relays from here.
            return stream;
        }
        finally
        {
            _openingStream = false;
            session?.Dispose();
        }
    }

    private ServerStream BuildStream(EngineTrialSession engine, TrialPlayback playback, Uri url, List<Uri> subtitles, long started)
    {
        var session = playback.Session;
        var server = playback.ServerId;
        var item = playback.Item;
        var source = playback.Source;
        IReadOnlyList<PlayerSource> sources = playback.Download is { } file ? [engine.SourceOf(file)]
            : session is not null ? engine.SourcesHere(session) : [];
        var agent = engine.PlayerUserAgent(server);
        var stream = new ServerStream(url, PlayerRules.Title(item), playback.StartMs, engine.BeginPlayback(playback),
            at => PrepareStream(new ServerItem(server, item), source.Id, at, requested: playback.Download, manual: session?.ExplicitVersion == true),
            session is null ? null : async at =>
            {
                var fallback = await engine.Transcoded(playback, at);
                return new Uri(await session.TranscodeAddress(fallback));
            })
        {
            Activate = session is null ? null : () => engine.ActivatePlayback(session),
            Subtitles = subtitles,
            Segments = async duration => (await engine.Segments(playback, duration))
                .Select(s => new ServerSkip(s.StartMs, s.EndMs, EngineTrialSession.SkipLabel(s.Kind))).ToList(),
            Danmaku = async () => await engine.Danmaku(playback) is { } found ? (found.Track.Comments, found.ShiftMs) : null,
            OnlineSubtitles = () => OnlineSubtitlesFor(playback, SubtitleLanguage.Chinese),
            Context = new PlayerContext(item, server, source)
            {
                Playback = playback,
                Sources = sources,
                Listed = ListedSources,
                Reopen = session is null ? null : line => ReferenceEquals(engine.AccountOf(server), session.Account)
                    ? PrepareStream(new ServerItem(server, item), source.Id, 0, previous: source, refresh: true, lineId: line, manual: session.ExplicitVersion)
                    : Task.FromException<ServerStream?>(new FormException("播放账号已切换，请重新打开影片")),
                PrepareSource = option => engine.SourceAllowed(option, server)
                    ? PrepareStream(new ServerItem(option.ServerId, option.Item), option.Source.Id, 0, manual: true)
                    : Task.FromException<ServerStream?>(new FormException("片源账号或可见性已变更，请重新选择")),
                PrepareEpisode = episode => engine.AllowsPlayback(playback) && engine.EpisodeAllowed(episode, server)
                    ? PrepareStream(new ServerItem(episode.ServerId, episode.Item), nextEpisode: true, previous: source)
                    : Task.FromException<ServerStream?>(new FormException("剧集来源已变更，请重新选择")),
                Picture = episode => engine.EpisodeAllowed(episode, server)
                    ? EngineImages.File(episode.ServerId, episode.Item, HomePosterWidth) : Task.FromResult<string?>(null),
                Segments = duration => engine.Segments(playback, duration),
                Subtitles = language => OnlineSubtitlesFor(playback, language),
                Previews = () => engine.PreviewsOf(playback),
                Chapters = () => engine.ChaptersOf(playback),
                UserAgent = agent,
            },
        };
        stream.Recorder.Startup = new(started, session?.InfoReady ?? started, Environment.TickCount64,
            session?.InfoCacheHit == true, playback.Offline, sources.Count > 0 ? sources[0].Kind : null);
        return stream;
    }

    private async Task<ServerOnlineSubtitles> OnlineSubtitlesFor(TrialPlayback playback, SubtitleLanguage language)
    {
        var search = await Engine.FindSubtitles(playback, language);
        return new ServerOnlineSubtitles(search.Found.Select(f => f.Label).ToList(), search.Errors, index =>
        {
            var dir = System.IO.Path.Combine(EnginePlaces.DataDir, "subtitles");
            System.IO.Directory.CreateDirectory(dir);
            return search.Found[index].Fetch(dir);
        }) { Denied = search.Denied };
    }

    private static string SourceCaption(uniffi.viora_engine.MediaSource source)
    {
        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(source.Name)) parts.Add(source.Name!);
        parts.Add(source.Container.ToUpperInvariant());
        if (source.Size is { } size) parts.Add($"{size / 1_000_000_000.0:0.0} GB");
        return string.Join(" · ", parts);
    }
}
#endif
