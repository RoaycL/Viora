#if VIORA_ENGINE
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using uniffi.viora_engine;
using Viora.WinUI.EngineTrial;

namespace Viora.WinUI;

// 首页 on a media server, in the stable app's look: the big backdrop with title, summary and
// facts, then the rows. The engine supplies the data; EngineHomeSurface draws it, and
// LegacyDetailSurface (ported from the stable app) the detail.
internal sealed partial class ShellWindow
{
    private const uint HomePosterWidth = 440;   // 220 design px cards at up to 200% scaling
    private const uint HomeBackdropWidth = 1920;
    private EngineTrialSession? _engine;
    private PosterCache? _engineImages;
    private int _engineHomeGeneration;
    private TextBlock? _engineHomeStatus;

    private EngineTrialSession Engine
    {
        get
        {
            if (_engine is null)
            {
                _engine = EngineTrialWindow.NewSession();
                Closed += (_, _) => { _engine?.Dispose(); _engine = null; };
            }
            return _engine;
        }
    }

    private PosterCache EngineImages => _engineImages ??= new PosterCache(
        System.IO.Path.Combine(EngineTrialWindow.DataDir, "images"), Engine.PosterRequest);

    /// <summary>On 首页 with a saved server: sign in with what was saved, then mount the server's home.</summary>
    private void LoadEngineHome()
    {
        int generation = ++_engineHomeGeneration;
        if (Engine.LastServer() is null) return;
        _engineHomeStatus = new TextBlock { Text = "正在读取服务器首页…", FontFamily = BodyFont, Foreground = Secondary, FontSize = 19 };
        _view.Children.Add(_engineHomeStatus);
        _ = Load();

        async Task Load()
        {
            try
            {
                if (Engine.ServerId is null && await Engine.Resume() is null)
                {
                    SetEngineHomeStatus(generation, "保存的登录信息不能用了，请在「服务器首页」里重新登录。");
                    return;
                }
                var page = await Engine.HomePage();
                if (generation != _engineHomeGeneration || _selected != ShellPage.Home || _engineHome is not null) return;
                if (page.Hero.Count == 0 && page.Shelves.Count == 0)
                {
                    SetEngineHomeStatus(generation, "这个服务器上还没有内容。");
                    return;
                }
                MountEngineHome(page, generation);
            }
            catch (Exception e)
            {
                SetEngineHomeStatus(generation, "服务器首页 · " + EngineTrialSession.Describe(e));
            }
        }
    }

    private void SetEngineHomeStatus(int generation, string text)
    {
        if (generation == _engineHomeGeneration && _engineHomeStatus is { } status) status.Text = text;
    }

    private EngineHomeSurface? _engineHome;

    private void MountEngineHome(HomePage page, int generation)
    {
        var fallback = Brush(0xFF172336);
        var here = Engine.ServerId is { } id ? Engine.ServerName(id) : "";

        HomeFeature Feature(HomeTile tile, string badge)
        {
            void Open() => OpenEngineDetail(tile, fallback);
            async Task<ImageSource?> Backdrop() => await BackdropFile(tile) is { } path ? Bitmap(path, (int)HomeBackdropWidth) : null;
            if (tile is HomeTile.Card { Value: var card })
                return new HomeFeature($"tmdb-{card.Id}", card.Title, badge, card.IsTv ? "剧集" : "电影", Open)
                {
                    LatinTitle = card.OriginalTitle, Year = card.Year, Genres = card.Genres, Rating = card.Rating, Overview = card.Overview,
                    Backdrop = Backdrop, Logo = () => TitleArt(card.IsTv, card.Id),
                };
            var item = ((HomeTile.Item)tile).Value;
            var episode = item.Kind == ItemKind.Episode;
            var kind = item.Kind switch { ItemKind.Series => "剧集", ItemKind.Episode => "单集", _ => "电影" };
            return new HomeFeature(item.Id, episode ? item.SeriesName ?? item.Name : item.Name, badge, here.Length > 0 ? $"{kind} · {here}" : kind, Open)
            {
                LatinTitle = episode ? $"S{item.SeasonNumber ?? 0}E{item.EpisodeNumber ?? 0}  {item.Name}" : item.OriginalTitle,
                Year = item.Year, Genres = item.Genres, Rating = item.CommunityRating is > 0 ? item.CommunityRating : null, Overview = item.Overview ?? "",
                Play = item.Kind == ItemKind.Series ? Open : () => PlayFromHome(item),
                Backdrop = Backdrop,
                Logo = !episode && long.TryParse(item.TmdbId, out var tmdb) ? () => TitleArt(item.Kind == ItemKind.Series, tmdb) : null,
            };
        }

        MediaCard Poster(HomeTile tile, string badge)
        {
            var (title, _, key) = TileText(tile);
            return new MediaCard(key, title, () => OpenEngineDetail(tile, fallback))
            {
                Subtitle = tile switch
                {
                    HomeTile.Item { Value: var i } => PlayerRules.PosterLine(i),
                    HomeTile.Card { Value: var c } => PlayerRules.PosterLine(c), _ => null,
                },
                Play = tile is HomeTile.Item { Value: { Kind: ItemKind.Movie or ItemKind.Episode } playable } ? () => PlayFromHome(playable) : null,
                Picture = () => PosterArt(tile), Feature = Feature(tile, badge),
            };
        }

        // 观看记录's look: how far it was watched on the picture, the episode after the title.
        MediaCard Resume(MediaItem item)
        {
            var at = item.UserData?.PositionMs ?? 0;
            var played = item.UserData?.Played == true;
            var left = item.RuntimeMs is { } length && at > 0 ? length - at : 0;
            var tile = new HomeTile.Item(item);
            return new MediaCard(item.Id, item.Kind == ItemKind.Episode ? item.SeriesName ?? item.Name : item.Name,
                () => { if (played) OpenEngineDetail(tile, fallback); else PlayFromHome(item); })
            {
                Suffix = item is { Kind: ItemKind.Episode, SeasonNumber: { } season, EpisodeNumber: { } number } ? $"第 {season} 季 · {number} 集" : null,
                Subtitle = string.Join(" · ", new[] { left > 0 ? "剩 " + PlayerRules.Duration(left) : "", here }.Where(s => s.Length > 0)),
                Caption = played ? "已看完" : at > 0 ? "看到 " + PlayerRules.Clock(at / 1000.0) : null,
                Progress = played ? 1 : item.RuntimeMs is > 0 and var total && at > 0 ? (double)at / total : null,
                Play = () => PlayFromHome(item), Menu = () => OpenEngineDetail(tile, fallback),
                Picture = async () => await EngineBackdropFile(item, 800) is { } path ? Bitmap(path, 800) : await PosterArt(tile),
                Feature = Feature(tile, "继续观看"),
            };
        }

        MediaRow Shelf(EngineTrial.HomeShelf shelf) => shelf.Title == "继续观看"
            ? new MediaRow(shelf.Title, MediaCardShape.Landscape, PlayerRules.OncePerTitle(shelf.Tiles.OfType<HomeTile.Item>().Select(t => t.Value)).Select(Resume).ToList())
            : new MediaRow(shelf.Title, MediaCardShape.Poster, shelf.Tiles.Select(t => Poster(t, shelf.Title)).ToList());

        // The stable order: 高分剧集 comes after 热门人物 and 播出平台.
        const string last = "高分剧集";
        var rows = page.Shelves.Where(s => s.Title != last).Select(Shelf).ToList();
        rows.Add(new MediaRow("热门人物", MediaCardShape.Person, page.People.Select(p => new MediaCard($"person-{p.Id}", p.Name,
            () => ShowEngineCards(p.Name, "参与的作品", () => Engine.PersonCredits(p.Id)))
        {
            Subtitle = p.Role, Picture = p.ProfilePath is { Length: > 0 } face ? () => TmdbArt(face, "w185", 320) : null,
        }).ToList()));
        rows.Add(new MediaRow("播出平台", MediaCardShape.Brand, page.Networks.Select(n => new MediaCard($"network-{n.Id}", n.Name,
            () => ShowEngineCards(n.Name, "正在播出的剧", () => Engine.NetworkTitles(n.Id))) { Picture = () => TmdbArt(n.LogoPath, "w300", 300) }).ToList()));
        rows.AddRange(page.Shelves.Where(s => s.Title == last).Select(Shelf));

        var home = new EngineHomeSurface(page.Hero.Select(t => Feature(t, page.HeroBadge)).ToList(), rows);
        _view.Children.Remove(_engineHomeStatus);
        _engineHomeStatus = null;
        _view.Visibility = Visibility.Collapsed;
        _welcomeBackdrop.Visibility = Visibility.Collapsed;
        _root.Children.Insert(Math.Max(0, _root.Children.IndexOf(_railShade)), home);
        _engineHome = home;
        home.Loaded += Once;
        void Once(object sender, RoutedEventArgs args)
        {
            home.Loaded -= Once;
            if (generation == _engineHomeGeneration && _populatedDetail is null) home.FocusHero(_keyboard ? FocusState.Keyboard : FocusState.Programmatic);
        }
    }

    private async void PlayFromHome(MediaItem item)
    {
        try { await PlayOnEngine(item); }
        catch (Exception e) { SayOnHome("播放失败：" + EngineTrialSession.Describe(e)); }
    }

    /// <summary>A line over the home for a few seconds.</summary>
    private void SayOnHome(string text)
    {
        var words = new TextBlock { Text = text, FontFamily = BodyFont, FontSize = 18, Foreground = White, TextWrapping = TextWrapping.Wrap };
        var note = new Border
        {
            Child = words, Background = Brush(0xE61C1E25), CornerRadius = new CornerRadius(20), Padding = new Thickness(24, 12, 24, 12), MaxWidth = 700,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(0, 0, 0, 60), IsHitTestVisible = false,
        };
        Canvas.SetZIndex(note, 40);
        _root.Children.Add(note);
        var timer = DispatcherQueue.CreateTimer();
        timer.Interval = TimeSpan.FromSeconds(5);
        timer.IsRepeating = false;
        timer.Tick += (_, _) => _root.Children.Remove(note);
        timer.Start();
    }

    private async Task<ImageSource?> TmdbArt(string path, string size, int width) =>
        await EngineImages.File($"tmdb|{path}|{size}", () => Task.FromResult<PlaybackRequest?>(new PlaybackRequest(Engine.TmdbImage(path, size), []))) is { } file
            ? Bitmap(file, width) : null;

    private async Task<ImageSource?> TitleArt(bool tv, long id) => await Engine.TmdbLogo(tv, id) is { } path ? await TmdbArt(path, "w500", 620) : null;

    private async Task<ImageSource?> PosterArt(HomeTile tile) => tile switch
    {
        HomeTile.Item { Value: var item } => await EngineImages.File(item, HomePosterWidth) is { } path ? Bitmap(path, (int)HomePosterWidth) : null,
        HomeTile.Card { Value.PosterPath: { Length: > 0 } poster } => await TmdbArt(poster, "w500", (int)HomePosterWidth),
        _ => null,
    };

    private static (string Title, string? Subtitle, string Id) TileText(HomeTile tile) => tile switch
    {
        HomeTile.Item { Value: var item } => (item.Kind == ItemKind.Episode && item.SeriesName is { } series ? series : item.Name,
            item.Kind == ItemKind.Episode
                ? $"S{item.SeasonNumber ?? 0}E{item.EpisodeNumber ?? 0} {item.Name}"
                : item.Year?.ToString(), item.Id),
        HomeTile.Card { Value: var card } => (card.Title, card.Year?.ToString(), $"tmdb-{card.Id}"),
        _ => ("", null, ""),
    };

    private Task<string?> EngineBackdropFile(MediaItem item, uint width) => item.BackdropImageTag is { Length: > 0 } tag
        ? EngineImages.File($"{item.Id}|backdrop|{tag}|{width}", () => Engine.BackdropRequest(item, width)) : Task.FromResult<string?>(null);

    private Task<string?> BackdropFile(HomeTile tile) => tile switch
    {
        HomeTile.Item { Value: var item } => EngineBackdropFile(item, HomeBackdropWidth),
        HomeTile.Card { Value: { BackdropPath: { Length: > 0 } path } } =>
            EngineImages.File($"tmdb|{path}|w1280", () => Task.FromResult<PlaybackRequest?>(new PlaybackRequest(Engine.TmdbImage(path, "w1280"), []))),
        HomeTile.Card { OnServer: { } item } => BackdropFile(new HomeTile.Item(item)),
        _ => Task.FromResult<string?>(null),
    };

    private static BitmapImage Bitmap(string path, int width) => new() { DecodePixelWidth = width, UriSource = new Uri(path) };

    // ---- 详情 ----

    private void OpenEngineDetail(HomeTile tile, Brush fallback)
    {
        // An engine page (a person's work) can lie over Home: the detail goes over the top one.
        FrameworkElement? home = _enginePage ?? _engineHome ?? (FrameworkElement?)_populatedHome;
        if (home is null || _populatedDetail is not null) return;
        var item = tile switch { HomeTile.Item ti => ti.Value, HomeTile.Card tc => tc.OnServer, _ => null };
        var (title, _, _) = TileText(tile);
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 16 };
        var below = new StackPanel { Spacing = 18, Margin = new Thickness(0, 0, 96, 0) };
        var facts = new TextBlock { FontFamily = BodyFont, Foreground = Secondary, FontSize = 20, TextWrapping = TextWrapping.Wrap };
        below.Children.Add(facts);
        var detail = new LegacyDetailSurface(null, fallback, title, actions, below);

        Button Action(string caption, bool primary, Func<Task> run)
        {
            var button = new Button
            {
                Content = caption, FontFamily = BodyFont, FontSize = 22, Height = 60, CornerRadius = new CornerRadius(30),
                Padding = new Thickness(28, 0, 28, 0),
                Background = Brush(primary ? 0xFFF8F8F8 : 0x33FFFFFF), Foreground = Brush(primary ? 0xFF141414 : 0xFFFFFFFF),
            };
            button.Click += async (_, _) =>
            {
                try { await run(); }
                catch (Exception e) { facts.Text = EngineTrialSession.Describe(e); }
            };
            actions.Children.Add(button);
            return button;
        }

        Button first;
        if (item is null)
        {
            first = Action("返回", true, () => { ClosePopulatedDetail(); return Task.CompletedTask; });
            facts.Text = "这个服务器上没有这部作品。";
            if (tile is HomeTile.Card { Value: var card })
                below.Children.Add(Paragraph(string.Join(" · ", new[] { card.Year?.ToString(), card.Rating is > 0 ? $"TMDB {card.Rating:0.0}" : null, string.Join(" / ", card.Genres) }.Where(s => !string.IsNullOrEmpty(s))) + "\n\n" + card.Overview));
        }
        else
        {
            var resume = item.UserData is { Played: false, PositionMs: > 0 } d ? d.PositionMs : 0;
            first = item.Kind == ItemKind.Series
                ? Action("选集", true, () => { ShowEpisodes(item, below); return Task.CompletedTask; })
                : Action(resume > 0 ? $"继续播放 {TimeSpan.FromMilliseconds(resume):h\\:mm\\:ss}" : "播放", true, () => PlayOnEngine(item));
            bool favorite = item.UserData?.Favorite == true;
            Button? fav = null;
            fav = Action(favorite ? "已收藏" : "收藏", false, async () =>
            {
                await Engine.SetFavorite(item, !favorite);
                favorite = !favorite;
                fav!.Content = favorite ? "已收藏" : "收藏";
            });
            bool played = item.UserData?.Played == true;
            Button? mark = null;
            mark = Action(played ? "标为未看" : "标为已看", false, async () =>
            {
                await Engine.SetPlayed(item, !played);
                played = !played;
                mark!.Content = played ? "标为未看" : "标为已看";
            });
            if (item.Kind is ItemKind.Movie or ItemKind.Episode)
                Action("下载", false, async () => facts.Text = await DownloadOnEngine(item));
            _ = FillDetail(item, facts, below);
            if (item.Kind == ItemKind.Series) ShowEpisodes(item, below);
        }

        _detailLogo = null;
        _returnPosterFocus = _root.XamlRoot is { } root && FocusManager.GetFocusedElement(root) is Control c && IsDescendant(c, home) ? c : null;
        _populatedDetail = detail;
        _root.Children.Add(detail);
        home.Visibility = Visibility.Collapsed;
        detail.UpdateLayout();
        first.Focus(_keyboard ? FocusState.Keyboard : FocusState.Programmatic);
        _ = PaintDetailBackdrop(tile, detail, fallback, title, actions, below);
    }

    /// <summary>The backdrop arrives after the page opens; the page is rebuilt around it only while it is still open.</summary>
    private async Task PaintDetailBackdrop(HomeTile tile, LegacyDetailSurface detail, Brush fallback, string title, StackPanel actions, StackPanel below)
    {
        var path = await BackdropFile(tile);
        if (path is null || !ReferenceEquals(_populatedDetail, detail)) return;
        var focused = _root.XamlRoot is { } root ? FocusManager.GetFocusedElement(root) as Control : null;
        var painted = new LegacyDetailSurface(Bitmap(path, (int)HomeBackdropWidth), fallback, title, Detach(actions), Detach(below));
        if (_detailLogo is { } logo) painted.ShowTitleArt(Detach(logo));
        int index = _root.Children.IndexOf(detail);
        _root.Children[index] = painted;
        _populatedDetail = painted;
        painted.UpdateLayout();
        focused?.Focus(FocusState.Programmatic);
    }

    private static T Detach<T>(T element) where T : FrameworkElement
    {
        switch (element.Parent)
        {
            case Panel panel: panel.Children.Remove(element); break;
            case Border border: border.Child = null; break;
            case ContentControl content: content.Content = null; break;
        }
        return element;
    }

    private async Task FillDetail(MediaItem item, TextBlock facts, StackPanel below)
    {
        try
        {
            var (_, lines) = await Engine.Detail(item);
            facts.Text = lines.FirstOrDefault() ?? "";
            int at = below.Children.IndexOf(facts);
            // The cast gets its own row of photos below (演职员), as on the stable detail page.
            foreach (var line in lines.Skip(1).Where(l => !l.StartsWith("演员："))) below.Children.Insert(++at, Paragraph(line));
        }
        catch (Exception e)
        {
            facts.Text = EngineTrialSession.Describe(e);
        }
        try
        {
            var (cast, similar, logo) = await Engine.DetailRows(item);
            if (!below.IsLoaded && below.Parent is null) return;
            if (logo is not null && _populatedDetail is LegacyDetailSurface surface)
            {
                // TMDB's title art in place of the title text (stable detail page); kept across the backdrop repaint.
                var art = new Image { Height = 200, MaxWidth = 620, Stretch = Stretch.Uniform, HorizontalAlignment = HorizontalAlignment.Left };
                await TmdbPicture(art, logo, "w500", 500);
                if (art.Source is not null && _populatedDetail is LegacyDetailSurface current && current.Contains(below))
                {
                    _detailLogo = art;
                    current.ShowTitleArt(art);
                }
            }
            if (cast.Length > 0)
            {
                var buttons = cast.Select(PersonButton).ToList();
                foreach (var b in buttons) b.Click += (_, _) => ClosePopulatedDetail();
                below.Children.Add(TmdbRow("演职员", buttons));
            }
            if (similar.Count > 0)
            {
                var buttons = similar.Select(t => (Tile: t, Button: TileButton(t))).ToList();
                foreach (var (tile, b) in buttons)
                    b.Click += (_, _) => { ClosePopulatedDetail(); OpenEngineDetail(tile, Brush(0xFF172336)); };
                below.Children.Add(TmdbRow("相似推荐", buttons.Select(x => x.Button)));
            }
        }
        catch (Exception e) { System.Diagnostics.Debug.WriteLine($"detail rows: {e.GetType().Name}"); }
    }

    private Image? _detailLogo;

    private TextBlock Paragraph(string text) => new()
    {
        Text = text, FontFamily = BodyFont, Foreground = White, FontSize = 20, TextWrapping = TextWrapping.Wrap,
        MaxWidth = 1100, HorizontalAlignment = HorizontalAlignment.Left,
    };

    /// <summary>A series' episodes as a poster rail under the summary; each plays.</summary>
    private void ShowEpisodes(MediaItem series, StackPanel below)
    {
        if (below.Children.OfType<LegacyMediaPosterRail>().Any()) return;
        _ = Load();
        async Task Load()
        {
            var episodes = await Engine.Episodes(series);
            if (below.Children.OfType<LegacyMediaPosterRail>().Any() || episodes.Length == 0) return;
            var fallback = Brush(0xFF172336);
            var cards = episodes.Select(e => new LegacyPoster(
                $"S{e.SeasonNumber ?? 0}E{e.EpisodeNumber ?? 0}", e.Name, null, fallback, null,
                () => _ = PlayOnEngine(e), CatalogNoCoverPalette: LegacyMediaPosterRail.CatalogNoCoverPalette(e.Id))).ToArray();
            var rail = new LegacyMediaPosterRail($"分集 · {episodes.Length} 集", cards);
            below.Children.Add(rail);
            for (int i = 0; i < episodes.Length; i++)
            {
                int index = i;
                if (await EngineImages.File(episodes[i], HomePosterWidth) is { } path && rail.Parent is not null)
                    rail.SetArtwork(index, Bitmap(path, (int)HomePosterWidth));
            }
        }
    }

    /// <summary>
    /// Plays a movie or episode in the shell's player window (the stable app's player chrome),
    /// on the shell's session: the engine opens the stream (fnOS through its local relay),
    /// hears progress every 10 s and on close, and transcodes once when Windows can't decode.
    /// </summary>
    /// <param name="sourceId">This version, without asking; also set when the player goes on by itself.</param>
    /// <param name="atMs">Goes on from here instead of the saved position (another version of the same title).</param>
    private async Task PlayOnEngine(MediaItem item, string? sourceId = null, long? atMs = null, bool ask = true)
    {
        Viora.WinUI.Mpv.MpvTrace.Write("play: start");
        if (Engine.ServerOf(item) is { } other) await Engine.SwitchTo(other);
        var info = await Engine.Versions(item);
        var source = info.Sources.FirstOrDefault(s => s.Id == sourceId) ?? info.Sources[0];
        Viora.WinUI.Mpv.MpvTrace.Write($"play: {info.Sources.Length} versions");
        if (ask && info.Sources.Length > 1 && _root.XamlRoot is { } root && Environment.GetEnvironmentVariable("VIORA_SHOTS_DIR") is not { Length: > 0 })
        {
            var list = new ListView { ItemsSource = info.Sources.Select(SourceCaption).ToList(), SelectedIndex = 0 };
            var dialog = new ContentDialog { Title = "选择版本", Content = list, PrimaryButtonText = "播放", CloseButtonText = "取消", XamlRoot = root };
            if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
            source = info.Sources[Math.Max(0, list.SelectedIndex)];
        }
        var playback = await Engine.Open(item, info, source);
        if (atMs is { } at) playback = playback with { StartMs = Math.Max(0, at) };
        Viora.WinUI.Mpv.MpvTrace.Write("play: opened");
        var url = await Engine.PlayerUrl(playback);
        Viora.WinUI.Mpv.MpvTrace.Write("play: address ready");
        var subtitles = new List<Uri>();
        foreach (var subtitle in playback.Subtitles ?? [])
        {
            try { subtitles.Add(new Uri(await Engine.PlayerSubtitleUrl(subtitle))); }
            catch (Exception e) { System.Diagnostics.Debug.WriteLine($"subtitle: {e.GetType().Name}"); }
        }
        var current = playback;
        async Task Report(ReportKind kind, long at, bool paused)
        {
            try { await Engine.Report(kind, current, at, paused); }
            catch (Exception e) { System.Diagnostics.Debug.WriteLine($"report {kind}: {e.GetType().Name}"); }
        }
        _ = Report(ReportKind.Start, playback.StartMs, false);
        OpenServerPlayer(new ServerStream(new Uri(url), PlayerRules.Title(item), playback.StartMs,
            (at, paused) => Report(ReportKind.Progress, at, paused),
            async at =>
            {
                Engine.ReleaseRelay();
                await Report(ReportKind.Stopped, at, false);
            },
            async at =>
            {
                current = await Engine.Transcoded(current, at);
                return new Uri(await Engine.PlayerUrl(current));
            })
        {
            Subtitles = subtitles,
            Segments = async duration => (await Engine.Segments(current, duration))
                .Select(s => new ServerSkip(s.StartMs, s.EndMs, EngineTrialSession.SkipLabel(s.Kind))).ToList(),
            Danmaku = async () => await Engine.Danmaku(current) is { } found ? (found.Track.Comments, found.ShiftMs) : null,
            OnlineSubtitles = () => OnlineSubtitlesFor(current, SubtitleLanguage.Chinese),
            Context = Engine.ServerId is not { } server ? null : new PlayerContext(item, server, source)
            {
                Sources = Engine.SourcesHere(item, info),
                PlaySource = async (option, position) =>
                {
                    if (option.ServerId != Engine.ServerId) await Engine.SwitchTo(option.ServerId);
                    await PlayOnEngine(option.Item, option.Source.Id, position, ask: false);
                },
                PlayEpisode = episode => PlayOnEngine(episode, ask: false),
                Picture = episode => EngineImages.File(episode, HomePosterWidth),
                Danmaku = () => Engine.Danmaku(current),
                Segments = duration => Engine.Segments(current, duration),
                Subtitles = language => OnlineSubtitlesFor(current, language),
                UserAgent = Engine.PlayerUserAgent,
            },
        });
    }

    private async Task<ServerOnlineSubtitles> OnlineSubtitlesFor(TrialPlayback playback, SubtitleLanguage language)
    {
        var found = await Engine.OnlineSubtitles(playback, language);
        var labels = found.Subtitles.Select(o =>
            $"{o.Name} · {o.Provider}{(o.Language is { } l ? " · " + l : "")}{(o.Format is { } f ? " · " + f : "")}").ToList();
        return new ServerOnlineSubtitles(labels, found.Errors, async index =>
        {
            var dir = System.IO.Path.Combine(EngineTrialWindow.DataDir, "subtitles");
            System.IO.Directory.CreateDirectory(dir);
            return await Engine.DownloadSubtitle(found.Subtitles[index], dir);
        });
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
