#if VIORA_ENGINE
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using uniffi.viora_engine;
using Viora.WinUI.EngineTrial;
using Viora.WinUI.Mpv;
using Windows.Foundation;

namespace Viora.WinUI;

// The stable app's pages over the servers (lib/features/library/library_page.dart, browse/server_page.dart,
// collections/collections_pages.dart, search/search_page.dart).
internal sealed partial class ShellWindow
{
    private void ShowEngineLibrary() => Go(new LibraryPage(this));
    private void ShowEngineFavorites() => Go(new FavoritesPage(this));
    private void ShowEngineHistory() => Go(new HistoryPage(this));
    private void ShowEngineSearch() => Go(new SearchPage(this));

    // ---- cards ----

    private void OpenOn(ServerItem o) => Open(new EngineDetail(this, o));

    /// <summary>Plays from the title's own server; that one becomes the current one.</summary>
    private async void PlayOn(ServerItem o)
    {
        try { await PlayOnEngine(o); }
        catch (Exception e) { SayOnHome("播放失败：" + EngineTrialSession.Describe(e)); }
    }

    private static string KeyOf(ServerItem o) => $"{o.ServerId}/{o.Item.Id}";

    private MediaCard PosterCard(ServerItem o)
    {
        var item = o.Item;
        return new MediaCard(KeyOf(o), item.Kind == ItemKind.Episode ? item.SeriesName ?? item.Name : item.Name, () => OpenOn(o))
        {
            Subtitle = PlayerRules.PosterLine(item), Picture = () => ServerArt(o.ServerId, item, (int)HomePosterWidth),
            Play = item.Kind is ItemKind.Movie or ItemKind.Episode ? () => PlayOn(o) : null,
        };
    }

    /// <summary>观看记录's card: how far on the picture, when and where below. Right click opens the series at that episode.</summary>
    private MediaCard WatchedCard(ServerItem o, string server = "")
    {
        var item = o.Item;
        var at = item.UserData?.PositionMs ?? 0;
        var played = item.UserData?.Played == true;
        var left = item.RuntimeMs is { } length && at > 0 && !played ? length - at : 0;
        // Feed reads already merged the local bookmark on a worker.
        var when = PlayerRules.Ago(item.UserData?.LastPlayedMs ?? 0, DateTimeOffset.Now);
        return new MediaCard(KeyOf(o), item.Kind == ItemKind.Episode ? item.SeriesName ?? item.Name : item.Name, () => PlayOn(o))
        {
            Suffix = item is { Kind: ItemKind.Episode, SeasonNumber: { } season, EpisodeNumber: { } number } ? $"第 {season} 季 · {number} 集" : null,
            Subtitle = string.Join(" · ", new[] { when.Length > 0 ? when : left > 0 ? "剩 " + PlayerRules.Duration(left) : "", server }.Where(s => s.Length > 0)),
            Caption = played ? "已看完" : at > 0 ? "看到 " + PlayerRules.Clock(at / 1000.0) : null,
            Progress = played ? 1 : item.RuntimeMs is > 0 and var total && at > 0 ? (double)at / total : null,
            Play = () => PlayOn(o), Menu = () => OpenWatched(item, o.ServerId), Picture = () => WideArt(o),
        };
    }

    private async Task<MediaArt?> WideArt(ServerItem o) =>
        await ServerArt(o.ServerId, o.Item, 800, backdrop: true) ?? await ServerArt(o.ServerId, o.Item, 800);

    // ---- 资源库 ----

    /// <summary>Every server is measured once, quietly, when 资源库 is first opened.</summary>
    private bool _probedServers;
    private readonly HashSet<string> _indexing = [];

    /// <summary>Reads a server into the index in the background; its card says so meanwhile.</summary>
    private async Task Reindex(string id, bool full)
    {
        if (!_indexing.Add(id)) return;
        try
        {
            (_enginePage as LibraryPage)?.Draw();
            await Engine.SyncAgain(id, full);
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            // A late failure for a removed server must not replace the deletion notice.
            if (!_exiting && Engine.Record(id) is { IndexEnabled: true } server && VioraEngineMethods.ParentalServerVisible(server))
                SayOnHome($"「{EngineTrialSession.NameOf(server)}」索引未更新：{EngineTrialSession.Describe(e)}");
        }
        finally
        {
            _indexing.Remove(id);
            if (!_exiting) (_enginePage as LibraryPage)?.Draw();
        }
    }

    private static readonly Dictionary<ServerKind, string> KindNames = new()
    {
        [ServerKind.Emby] = "Emby", [ServerKind.Jellyfin] = "Jellyfin", [ServerKind.Plex] = "Plex", [ServerKind.Fnos] = "飞牛影视",
    };

    /// <summary>The server type's own mark; Plex's is drawn (an amber chevron).</summary>
    internal static FrameworkElement KindLogo(ServerKind kind, double size)
    {
        if (kind == ServerKind.Plex)
        {
            var points = new PointCollection();
            foreach (var (x, y) in new[] { (.22, .1), (.5, .1), (.82, .5), (.5, .9), (.22, .9), (.54, .5) }) points.Add(new Point(x * size, y * size));
            return new Grid { Width = size, Height = size, Children = { new Microsoft.UI.Xaml.Shapes.Polygon { Points = points, Fill = Brush(0xFFE5A00D) } } };
        }
        var name = kind switch { ServerKind.Emby => "emby", ServerKind.Jellyfin => "jellyfin", _ => "fnos" };
        var side = kind == ServerKind.Fnos ? size * .88 : size;
        return new Border
        {
            Width = side, Height = side, CornerRadius = new CornerRadius(kind == ServerKind.Fnos ? side * .22 : 0),
            Child = new Image { Stretch = Stretch.Uniform, Source = new Microsoft.UI.Xaml.Media.Imaging.BitmapImage(new Uri($"ms-appx:///Assets/Images/{name}_logo.png")) { DecodePixelWidth = 128 } },
        };
    }

    private readonly Dictionary<string, Task<string?>> _portraits = [];

    private sealed class LibraryPage(ShellWindow shell) : EngineListPage(CreateLibraryAmbient(), bottom: 160)
    {
        private const int PerRow = 4;
        private const double Gap = 28;
        private readonly Dictionary<string, FrameworkElement> _cards = [];
        private StackPanel? _head, _body;
        private bool _probing;

        private EngineTrialSession Engine => shell.Engine;

        /// <summary>Server cards, four a row; the keys walk them as a grid.</summary>
        private sealed class CardsLine(string id, FrameworkElement view) : Line(id, view)
        {
            public override Control? Next(int stop, Windows.System.VirtualKey key)
            {
                var to = key switch
                {
                    Windows.System.VirtualKey.Left => stop % PerRow == 0 ? -1 : stop - 1,
                    Windows.System.VirtualKey.Right => stop % PerRow == PerRow - 1 ? -1 : stop + 1,
                    Windows.System.VirtualKey.Up => stop - PerRow,
                    _ => stop / PerRow == (Stops.Count - 1) / PerRow ? -1 : Math.Min(stop + PerRow, Stops.Count - 1),
                };
                return to >= 0 && to < Stops.Count ? Stops[to].Target : null;
            }

            public override FrameworkElement Shown(Control target) => target;
        }

        public override void Start()
        {
            _head = Section("head");
            _body = Section("servers");
            BuildLocal();
            Draw();
            if (shell._probedServers) return;
            shell._probedServers = true;
            _ = ProbeAll(quiet: true);
        }

        public override void Return() => Draw();

        protected override void Fit(double width, double height)
        {
            base.Fit(width, height);
            Draw();
        }

        public void Draw()
        {
            if (_head is null || _body is null || !shell.Showing(this)) return;
            var servers = Engine.VisibleServers();
            FirstLine = servers.Length > 0 ? "servers" : "head";
            DrawHead(servers);
            _cards.Clear();
            if (servers.Length == 0)
            {
                RemoveRow("servers", _body);
                _body.Children.Add(Nothing());
                return;
            }
            var width = (Room - Gap * (PerRow - 1)) / PerRow;
            var grid = new Grid { ColumnSpacing = Gap, RowSpacing = Gap, HorizontalAlignment = HorizontalAlignment.Left };
            for (var i = 0; i < PerRow; i++) grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(width) });
            var hint = Words("单击进入 · 右键：测速、切换线路、编辑、删除 · 按住卡片拖动可以调整顺序", 18, Muted);
            hint.Margin = new Thickness(0, 28, 0, 0);
            var view = new StackPanel { Children = { grid, hint } };
            AddMargin(view);
            var line = new CardsLine("servers", view);
            for (var i = 0; i < servers.Length; i++)
            {
                if (i % PerRow == 0) grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                var (slot, button) = Card(servers[i], width);
                SetColumn(slot, i % PerRow);
                SetRow(slot, i / PerRow);
                grid.Children.Add(slot);
                _cards[servers[i].Id] = slot;
                line.Stops.Add((servers[i].Id, button));
            }
            Set(_body, line);
        }

        private void DrawHead(ServerRecord[] servers)
        {
            var movies = servers.Sum(s => (long)(s.MovieCount ?? 0));
            var series = servers.Sum(s => (long)(s.SeriesCount ?? 0));
            static Button ActionPill(string text, string icon, Action? click)
            {
                var button = Pill(text, icon, click);
                // Both actions reserve five characters, including during a speed test.
                button.Width = 224;
                PillLine(button).HorizontalAlignment = HorizontalAlignment.Center;
                return button;
            }
            var add = ActionPill("添加服务器", PlayerIcons.Add, () => shell.EditServer(null));
            var stops = new List<(string, Control)> { ("add", add) };
            if (servers.Length > 0)
                stops.Add(("probe", ActionPill(_probing ? "测速中…" : "测速全部", PlayerIcons.Speed, _probing ? null : () => _ = ProbeAll(quiet: false))));
            var (view, _) = Header("资源库", servers.Length > 0 ? $"{servers.Length} 台服务器 · 电影 {movies:N0} · 剧集 {series:N0}" : "", 24, 40, stops.Select(s => s.Item2).ToArray());
            Set(_head!, Placed("head", view, stops, toTop: true));
        }

        private FrameworkElement Nothing()
        {
            var text = Words("添加 Emby、Jellyfin、Plex 或飞牛影视服务器后，就能在这里浏览媒体库并播放。一台服务器可以填写多条线路，Viora 会自动测速选择最快的一条。",
                24, PlayerUi.TextSecondary, wrap: true);
            text.LineHeight = 38;
            text.Margin = new Thickness(0, 16, 0, 0);
            var panel = PlayerUi.Glass(24, new Thickness(44), new StackPanel { Children = { Words("还没有媒体服务器", 32, bold: true), text } });
            panel.Width = 1000;
            panel.HorizontalAlignment = HorizontalAlignment.Left;
            AddMargin(panel);
            return panel;
        }

        // The local videos of the native app stay, under the servers.
        private void BuildLocal()
        {
            var heading = Words("本地视频", 24, bold: true);
            AddMargin(heading, 48, 16);
            Column.Children.Add(heading);
            var place = Section("local");
            var add = Pill("添加本地视频", PlayerIcons.VideoLibraryOutlined, () => { });
            add.IsEnabled = !shell._choosingLibraryFile;
            add.Click += async (_, _) => await shell.ChooseLocalVideo(add);
            shell._localLibraryAdd = add;
            var buttons = new List<(string, Control)> { ("add", add) };
            foreach (var path in shell._library.Paths) buttons.Add((path, Pill(System.IO.Path.GetFileName(path), PlayerIcons.PlayArrow, () => shell.OpenPlayer(path))));
            Set(place, Buttons("local", buttons, 16));
        }

        // ---- one card ----

        private static (uint From, uint To) Tint(ServerKind kind) => kind switch
        {
            ServerKind.Emby => (0x7EE07A, 0x2E8B2A), ServerKind.Jellyfin => (0xAA5CC3, 0x00A4DC), ServerKind.Plex => (0xF5C04A, 0xCC7B19), _ => (0x5B8CFF, 0x1F4FD8),
        };

        private (FrameworkElement Slot, Button Button) Card(ServerRecord s, double width)
        {
            var reachable = s.Lines.Where(l => l.LatencyMs is not null).OrderBy(l => l.LatencyMs).ToArray();
            var active = s.Lines.FirstOrDefault(l => l.Id == s.ActiveLineId);
            var line = active ?? reachable.FirstOrDefault();
            var note = line is null ? s.Lines.Length > 1 ? $"{s.Lines.Length} 条线路 · 未连通" : "未连通"
                : string.Join(" · ", new[] { line.Name, line.Proxied ? "代理" : "直连", line.LatencyMs is { } ms ? $"{ms}ms" : null, active is null && s.Lines.Length > 1 ? "自动" : null }.OfType<string>());
            var dot = Engine.Offline(s.Id) || s.Lines.Length == 0 ? Bad : reachable.Length == 0 ? Muted : (active ?? s.Lines[0]).LatencyMs is null && active is not null ? Warn : Good;
            var name = EngineTrialSession.NameOf(s);

            var top = new Grid { Height = 52 };
            for (var i = 0; i < 5; i++) top.ColumnDefinitions.Add(new ColumnDefinition { Width = i == 2 ? new GridLength(1, GridUnitType.Star) : GridLength.Auto });
            void At(int column, FrameworkElement view) { SetColumn(view, column); top.Children.Add(view); }
            var face0 = new Border
            {
                Width = 52, Height = 52, CornerRadius = new CornerRadius(14), Background = Brush(0xFF1C1F27),
                Child = new Border { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Child = KindLogo(s.Kind, 34) },
            };
            At(0, face0);
            face0.Loaded += (_, _) => _ = Portrait(s, face0);
            var tag = Words(KindNames[s.Kind].ToUpperInvariant(), 14, 0xB3FFFFFF);
            tag.CharacterSpacing = 70;
            At(1, new Border { Child = tag, Background = Brush(0x1AFFFFFF), CornerRadius = new CornerRadius(6), Padding = new Thickness(8, 3, 8, 3), Margin = new Thickness(12, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center });
            At(3, Words(PlayerRules.Ago(s.LastAccessMs, DateTimeOffset.Now), 16, PlayerUi.TextTertiary));
            At(4, new Border { Width = 10, Height = 10, CornerRadius = new CornerRadius(5), Background = Brush(dot), Margin = new Thickness(10, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center });

            // Start can run before the page has a measured width. Let the badge take its
            // natural width first and trim the name in the remaining space.
            var title = new Grid { Margin = new Thickness(0, 16, 0, 0), HorizontalAlignment = HorizontalAlignment.Left };
            title.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            title.Children.Add(Words(name, 26, bold: true));
            if (s.Adult)
            {
                title.ColumnSpacing = 10;
                title.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                var mark = new Border { Child = Words("R18", 14, 0xFFFF8FA3), BorderBrush = Brush(0x99FF788C), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(6), Padding = new Thickness(8, 2, 8, 2), VerticalAlignment = VerticalAlignment.Center };
                SetColumn(mark, 1);
                title.Children.Add(mark);
            }
            var where = Words(note, 18, PlayerUi.TextTertiary);
            where.Margin = new Thickness(0, 8, 0, 0);

            var counts = PlayerUi.Text(18, color: 0xBFFFFFFF);
            void Count(string label, int? n)
            {
                counts.Inlines.Add(new Microsoft.UI.Xaml.Documents.Run { Text = label });
                counts.Inlines.Add(new Microsoft.UI.Xaml.Documents.Run { Text = n?.ToString("N0") ?? "—", FontFamily = PlayerUi.Bold, Foreground = White });
            }
            Count("电影 ", s.MovieCount);
            Count("    剧集 ", s.SeriesCount);
            var foot = new StackPanel { VerticalAlignment = VerticalAlignment.Bottom, Spacing = 6 };
            if (shell._indexing.Contains(s.Id)) foot.Children.Add(Words("正在同步索引…", 16, Accent));
            foot.Children.Add(counts);

            var (from, to) = Tint(s.Kind);
            var glow = new RadialGradientBrush();
            glow.GradientStops.Add(new GradientStop { Offset = 0, Color = PlayerUi.Argb(0x50000000 | from) });
            glow.GradientStops.Add(new GradientStop { Offset = .45, Color = PlayerUi.Argb(0x2C000000 | to) });
            glow.GradientStops.Add(new GradientStop { Offset = 1, Color = PlayerUi.Argb(to) });
            var face = new Grid { Height = 236, Width = width, CornerRadius = new CornerRadius(24), BorderThickness = new Thickness(1) };
            face.Children.Add(new Microsoft.UI.Xaml.Shapes.Ellipse
            {
                Width = 400, Height = 400, Fill = glow, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(0, -150, -150, 0), IsHitTestVisible = false,
            });
            face.Children.Add(new Grid { Margin = new Thickness(25, 23, 25, 23), Children = { new StackPanel { Children = { top, title, where } }, foot } });

            var button = Bare(name);
            button.CornerRadius = new CornerRadius(24);
            button.Content = face;
            AutomationProperties.SetHelpText(button, $"{KindNames[s.Kind]}，{note}");
            var place = new CompositeTransform();
            var slot = new Grid { Children = { button }, RenderTransform = place, RenderTransformOrigin = new Point(.5, .5) };
            Watch(button, on =>
            {
                face.Background = Brush(on ? 0x26FFFFFFu : 0x0FFFFFFFu);
                face.BorderBrush = Brush(button.FocusState == FocusState.Keyboard ? 0xFFFFFFFFu : 0x1AFFFFFFu);
                if (Motion) place.ScaleX = place.ScaleY = on ? 1.03 : 1;
            });
            var drag = new Drag(this, s.Id, slot, place, button);
            button.Click += (_, _) => { if (!drag.Took()) Enter(s); };
            button.RightTapped += (_, e) => { e.Handled = true; OpenMenu(name, () => Menu(s.Id), button, PointOf(e)); };
            // The menu key and Shift+F10.
            button.ContextRequested += (_, e) => { if (e.TryGetPosition(button, out var at)) return; e.Handled = true; OpenMenu(name, () => Menu(s.Id), button); };
            return (slot, button);
        }

        /// <summary>The account's own picture over the server's logo, when it has one.</summary>
        private async Task Portrait(ServerRecord s, Border over)
        {
            if (s.Kind is not (ServerKind.Emby or ServerKind.Jellyfin)) return;
            // Its address doesn't change with the picture: asked for once a run, fetched anew every week.
            var week = DateTimeOffset.UtcNow.ToUnixTimeSeconds() / 604800;
            var known = $"{s.Id}|{s.Username}|avatar|{week}";
            if (!shell._portraits.TryGetValue(known, out var asked))
                shell._portraits[known] = asked = shell.EngineImages.File(known, () => Engine.Avatar(s.Id, 160));
            bool Current() => shell.Showing(this) && over.IsLoaded && over.XamlRoot is { } root && ReferenceEquals(root, XamlRoot);
            if (await asked is not { } path || !Current() || await new MediaArt(path, 160).Decode() is not { } avatar) return;
            if (!Current()) { avatar.Dispose(); return; }
            // The tile stays under it: some pictures are transparent.
            var brush = new ImageBrush { ImageSource = avatar.Source, Stretch = Stretch.UniformToFill };
            over.Child = new Border { CornerRadius = over.CornerRadius, Background = brush };
            over.Unloaded += Release;
            void Release(object sender, RoutedEventArgs args)
            {
                over.Unloaded -= Release;
                brush.ImageSource = null;
                avatar.Dispose();
            }
        }

        private void Enter(ServerRecord s)
        {
            Engine.Touch(s.Id);
            shell.Go(new ServerPage(shell, s.Id), deeper: true);
        }

        /// <summary>Hold a card for a moment, drag it onto another: it takes that one's place.</summary>
        private sealed class Drag
        {
            private readonly DispatcherTimer _hold = new() { Interval = TimeSpan.FromMilliseconds(350) };
            private Point _from;
            private bool _pressed, _dragging, _took;
            private string? _over;

            public Drag(LibraryPage page, string id, FrameworkElement slot, CompositeTransform place, Button button)
            {
                bool Current() => slot.IsLoaded && page._cards.TryGetValue(id, out var active) && ReferenceEquals(slot, active);
                Point Where(PointerRoutedEventArgs e) => e.GetCurrentPoint(page.Column).Position;
                void Mark(string? over)
                {
                    if (over == _over) return;
                    if (_over is not null && page._cards.TryGetValue(_over, out var old)) old.Opacity = 1;
                    _over = over;
                    if (over is not null) page._cards[over].Opacity = .45;
                }
                void Stop()
                {
                    _hold.Stop();
                    (_pressed, _dragging) = (false, false);
                    (place.TranslateX, place.TranslateY, slot.Opacity) = (0, 0, 1);
                    Canvas.SetZIndex(slot, 0);
                    Mark(null);
                }
                void Hold(object? sender, object args)
                {
                    _hold.Stop();
                    if (!_pressed || page._cards.Count < 2 || !Current()) return;
                    _dragging = true;
                    slot.Opacity = .9;
                    Canvas.SetZIndex(slot, 10);
                }
                button.Loaded += (_, _) => _hold.Tick += Hold;
                button.AddHandler(PointerPressedEvent, new PointerEventHandler((_, e) =>
                {
                    _took = false;
                    if (!e.GetCurrentPoint(button).Properties.IsLeftButtonPressed) return;
                    (_from, _pressed) = (Where(e), true);
                    _hold.Start();
                }), true);
                button.AddHandler(PointerMovedEvent, new PointerEventHandler((_, e) =>
                {
                    if (!_pressed || !Current()) return;
                    var at = Where(e);
                    if (!_dragging)
                    {
                        // Moving off before the hold is over is not a drag.
                        if (Math.Abs(at.X - _from.X) + Math.Abs(at.Y - _from.Y) > 16) _hold.Stop();
                        return;
                    }
                    _took = true;
                    (place.TranslateX, place.TranslateY) = (at.X - _from.X, at.Y - _from.Y);
                    Mark(page._cards.Where(c => c.Key != id && new Rect(c.Value.TransformToVisual(page.Column).TransformPoint(new Point(0, 0)),
                        new Size(c.Value.ActualWidth, c.Value.ActualHeight)).Contains(at)).Select(c => c.Key).FirstOrDefault());
                }), true);
                button.AddHandler(PointerReleasedEvent, new PointerEventHandler((_, _) =>
                {
                    var target = _dragging && Current() ? _over : null;
                    Stop();
                    if (target is null) return;
                    page.Engine.MoveTo(id, target);
                    page.DispatcherQueue.TryEnqueue(page.Draw);
                }), true);
                button.PointerCaptureLost += (_, _) => { if (_pressed) Stop(); };
                button.Unloaded += (_, _) => { _hold.Tick -= Hold; if (_pressed) Stop(); };
            }

            /// <summary>The press that just ended was a drag, not a click.</summary>
            public bool Took() => _took;
        }

        private IReadOnlyList<PlayerMenuItem> Menu(string id)
        {
            var record = Engine.Record(id);
            if (record is null) return [];
            var name = EngineTrialSession.NameOf(record);
            var ids = Engine.VisibleServers().Select(r => r.Id).ToList();
            var place = ids.IndexOf(id);
            var items = new List<PlayerMenuItem> { new("测速", PlayerIcons.Speed, () => _ = Probe(id)) { ClosesAll = true } };
            if (record.Lines.Length > 1)
                items.Add(PlayerMenuItem.Sub("切换线路", PlayerIcons.AltRoute, "选择线路", () =>
                {
                    var now = Engine.Record(id) ?? record;
                    var lines = new List<PlayerMenuItem> { PlayerMenuItem.Option("自动（测速最快）", now.ActiveLineId is null, () => _ = Use(id, null)) };
                    lines.AddRange(now.Lines.Select(l => PlayerMenuItem.Option(l.Name, now.ActiveLineId == l.Id, () => _ = Use(id, l.Id))
                        with { Value = l.LatencyMs is { } ms ? $"{ms}ms" : "不可用" }));
                    return lines;
                }));
            items.Add(new("编辑", PlayerIcons.Edit, () => shell.EditServer(id)) { ClosesAll = true });
            items.Add(Engine.PinnedServers().Any(p => p.Id == id)
                ? new("从侧边栏移除", PlayerIcons.PushPinOutlined, () => shell.Unpin(id)) { ClosesAll = true }
                : new("添加到侧边栏", PlayerIcons.PushPin, () => shell.PinServer(id, name)) { ClosesAll = true });
            items.Add(new("重新同步索引", PlayerIcons.Sync, () => { shell.SayOnHome($"正在重建「{name}」的索引…"); _ = shell.Reindex(id, full: true); }) { ClosesAll = true });
            items.Add(new("重新登录", PlayerIcons.Login, () => _ = SignIn(id)) { ClosesAll = true });
            if (place > 0) items.Add(new("向前移动", PlayerIcons.ArrowBack, () => { Engine.Move(id, -1); Draw(); }) { ClosesAll = true });
            if (place >= 0 && place < ids.Count - 1) items.Add(new("向后移动", PlayerIcons.ArrowForward, () => { Engine.Move(id, 1); Draw(); }) { ClosesAll = true });
            items.Add(new("删除", PlayerIcons.DeleteOutline, () => _ = Remove(id, name)) { ClosesAll = true });
            return items;
        }

#if DEBUG
        /// <summary>For the screenshots of a CI run.</summary>
        public void ShotMenu() => OpenMenu("demo", () => Menu(Engine.VisibleServers()[0].Id), _cards.Values.First());

        public void ShotAsk(string name = "demo") => _ = Ask($"删除「{name}」？", "会删除这台服务器的登录信息和聚合索引，服务器上的内容和观看记录不受影响。", "删除", PlayerIcons.DeleteForever, dangerous: true);
#endif

        private async Task Run(Func<Task<string?>> work, string failed)
        {
            string? said;
            try { said = await work(); }
            catch (Exception e) when (e is not OutOfMemoryException) { said = failed + EngineTrialSession.Describe(e); }
            if (shell._exiting) return;
            if (said is not null) shell.SayOnHome(said);
            Draw();
        }

        private Task Probe(string id)
        {
            shell.SayOnHome("正在测速…");
            return Run(async () => await Engine.Probe(id) is { } r ? $"测速完成：{r.Lines.Count(l => l.LatencyMs is not null)} / {r.Lines.Length} 条线路可用" : null, "测速失败：");
        }

        private Task Use(string id, string? line) => Run(async () => { await Engine.UseLine(id, line); return null; }, "");

        private Task SignIn(string id) => Run(async () => { await Engine.SignInAgain(id); return "登录成功"; }, "");

        private async Task ProbeAll(bool quiet)
        {
            var servers = Engine.VisibleServers();
            if (_probing || servers.Length == 0) return;
            _probing = true;
            DrawHead(servers);
            if (!quiet) shell.SayOnHome($"正在测速 {servers.Length} 台服务器…");
            await Task.WhenAll(servers.Select(async s =>
            {
                try { await Engine.Probe(s.Id); }
                catch (EngineException e) { System.Diagnostics.Debug.WriteLine($"probe: {e.GetType().Name}"); }
            }));
            _probing = false;
            if (shell._exiting) return;
            Draw();
            if (!quiet) shell.SayOnHome("测速完成");
        }

        private async Task Remove(string id, string name)
        {
            if (!await Ask($"删除「{name}」？", "会删除这台服务器的登录信息和聚合索引，服务器上的内容和观看记录不受影响。", "删除", PlayerIcons.DeleteForever, dangerous: true)) return;
            Engine.RemoveServer(id);
            shell.RefreshPins();
            Draw();
            shell.ShowRemoved(name);
        }
    }

    // ---- a server ----

    private sealed class ServerPage(ShellWindow shell, string id) : EngineListPage(bottom: 400)
    {
        public string Server => id;
        private StackPanel? _resume, _libraries;
        private int _generation, _resumeTurn;
        private ServerItem[] _shownResume = [];
        // A library grid temporarily detaches this page. Keep incoming rows for Back,
        // but stop as soon as the user leaves this navigation stack.
        private bool Active => !shell._exiting && _generation == shell._enginePageGeneration &&
            (shell.Showing(this) || shell._enginePage is WallPage page && page.Server == id);

        public override void Start()
        {
            var record = shell.Engine.Record(id);
            if (record is null)
            {
                Column.Children.Add(Hint(PlayerIcons.CloudOff, "服务器不存在", "请返回资源库，选择其他服务器。", 80));
                return;
            }
            _generation = shell._enginePageGeneration;
            Column.Children.Add(Header(EngineTrialSession.NameOf(record), KindNames[record.Kind], 20, 24).View);
            _resume = Section("resume");
            _libraries = Section("libraries");
            FirstLine = "libraries";
            _ = Fill();
        }

        public override void Return() => _ = RefreshResume();

        private async Task RefreshResume()
        {
            if (_resume is not { } place || !Active) return;
            var turn = ++_resumeTurn;
            void Show(MediaItem[] items)
            {
                if (turn != _resumeTurn || !Active) return;
                var rows = items.Select(item => new ServerItem(id, item)).ToArray();
                if (EngineTrialSession.SameItems(_shownResume, rows)) return;
                if (rows.Length == 0) RemoveRow("resume", place);
                else Set(place, Cards("resume", new MediaRow("继续观看", MediaCardShape.Landscape, rows.Select(Going).ToList())));
                _shownResume = rows;
            }
            try
            {
                // A snapshot can fill the row early. Only a successful refresh can clear it.
                var fresh = await shell.Engine.ResumeOf(id, 16, cached => { if (cached.Length > 0) Show(cached); });
                Show(fresh);
            }
            catch (Exception e) when (e is EngineException or FormException or InvalidOperationException)
            {
                AppLog.Write($"operation=serverResume outcome=failed errorCode={e.GetType().Name}");
            }
        }

        private async Task Fill()
        {
            _ = RefreshResume();
            RemoveRow("libraries", _libraries!);
            var waiting = Waiting(MediaCardShape.Library, 1);
            waiting.Margin = new Thickness(Leading, 48 + Bleed, 0, 0);
            _libraries!.Children.Add(waiting);
            MediaLibrary[] libraries;
            try { libraries = await shell.Engine.LibrariesOf(id); }
            catch (Exception e) when (e is EngineException or FormException or InvalidOperationException)
            {
                if (Active) Set(_libraries, Failure("libraries", EngineTrialSession.Describe(e), () => _ = Fill()));
                return;
            }
            if (!Active) return;
            if (libraries.Length == 0)
            {
                _libraries.Children.Clear();
                _libraries.Children.Add(Hint(PlayerIcons.VideoLibraryOutlined, "没有媒体库", "这个账号在服务器上看不到任何媒体库", 80));
                return;
            }
            Set(_libraries, Cards("libraries", new MediaRow("媒体库", MediaCardShape.Library, libraries.Select(l => new MediaCard(l.Id, l.Name, () => shell.Go(new WallPage(shell, id, l), deeper: true))
            {
                Picture = string.IsNullOrEmpty(l.PrimaryImageTag) ? null : async () => await shell.EngineImages.File($"{id}|{l.Id}|library|{l.PrimaryImageTag}|800",
                    () => shell.Engine.LibraryPicture(id, l, 800)) is { } path ? new MediaArt(path, 800) : null,
            }).ToList())));
            if (shell.TopRows == this && _shownResume.Length == 0) FocusFirst(shell._keyboard ? FocusState.Keyboard : FocusState.Programmatic);
            var places = libraries.Select((_, i) => Section($"latest{i}")).ToArray();
            var next = 0;
            // All sections have a stable place, even when their requests finish out of order.
            async Task Latest()
            {
                while (Active && next < libraries.Length)
                {
                    var i = next++;
                    var library = libraries[i];
                    MediaItem[] items;
                    try { items = await shell.Engine.LatestOf(id, library.Id, 16); }
                    catch (Exception e) when (e is EngineException or InvalidOperationException)
                    {
                        AppLog.Write($"operation=serverLatest outcome=failed errorCode={e.GetType().Name}");
                        continue;
                    }
                    if (items.Length == 0 || !Active) continue;
                    var cards = items.Select(item => shell.PosterCard(new ServerItem(id, item))).ToList();
                    Set(places[i], Cards($"latest{i}", new MediaRow($"最新 · {library.Name}", MediaCardShape.Poster, cards)));
                }
            }
            await Task.WhenAll(Enumerable.Range(0, Math.Min(libraries.Length, 4)).Select(_ => Latest()));
        }

        /// <summary>继续观看 on a server's own page: the episode on the picture, its name below.</summary>
        private MediaCard Going(ServerItem o)
        {
            var item = o.Item;
            var at = item.UserData?.PositionMs ?? 0;
            var left = item.RuntimeMs is { } length && at > 0 ? length - at : 0;
            var caption = string.Join(" · ", new[] { PlayerRules.EpisodeCode(item), left > 0 ? "剩 " + PlayerRules.Duration(left) : null }.OfType<string>());
            return shell.WatchedCard(o) with
            {
                Suffix = null, Subtitle = item.Kind == ItemKind.Episode ? item.Name : PlayerRules.PosterLine(item), Caption = caption.Length > 0 ? caption : null,
            };
        }
    }

    // ---- a library ----

    private sealed class WallPage(ShellWindow shell, string server, MediaLibrary library) : EngineListPage
    {
        public string Server => server;
        private static readonly string[] Sorts = ["最近添加", "名称", "上映时间", "评分"];
        private StackPanel? _head, _body;
        private Wall? _wall;
        private MediaItem[]? _items;
        private readonly List<MediaItem> _loaded = [];
        private readonly HashSet<string> _ids = [];
        // Raw starts can differ from visible indices after filtering on the server.
        private readonly List<(int First, int Start)> _pages = [];
        private string _key = "";
        private WallPlace _last = new();
        private int _first;
        private StackPanel? _retry;
        private int? _next = 0, _total;
        private bool _loading, _failed;
        private int _sort, _generation;

        public override void Start()
        {
            _head = Section("head");
            _body = Section("wall", 12);
            _retry = Section("retry");
            FirstLine = "wall";
            _key = shell.Engine.WallKey(server, library.Id);
            _last = shell.Engine.ReadWall(_key);
            _sort = _last.Sort;
            // Also fetch the preceding page so a small insertion/deletion won't lose the anchor.
            _next = _first = Math.Max(0, _last.Start - 100);
            Unloaded += (_, _) => Save();
            DrawHead();
            _ = Fill();
        }

        protected override void Scrolled()
        {
            if (_wall?.Anchor() is not { } at) return;
            var start = _pages.LastOrDefault(p => p.First <= at.Index).Start;
            _last = new(_sort, at.Key, start, at.Offset);
        }

        private void Save()
        {
            if (shell._exiting) return;
            try { shell.Engine.SaveWall(_key, _last); }
            catch (EngineException e) { AppLog.Write($"operation=saveLibraryPlace outcome=failed errorCode={e.GetType().Name}"); }
        }

        private void Restart(int start)
        {
            _generation++;
            _loading = false;
            if (_wall is not null) _wall.NearEnd = null;
            _wall = null;
            // Detach the old virtual wall before scrolling or clearing its
            // backing list. A header change can synchronously realize cells.
            RemoveRow("wall", _body!);
            _last = new(_sort);
            Save();
            Scroll.ChangeView(null, 0, null, true);
            _next = _first = start;
            _total = null;
            _loaded.Clear();
            _ids.Clear();
            _pages.Clear();
            DrawHead();
            _ = Fill();
        }

        private void DrawHead()
        {
            var chips = Sorts.Select((label, i) => (label, (Control)SortChip(label, i == _sort, () =>
            {
                if (i == _sort) return;
                _sort = i;
                if (_items is null) { Restart(0); return; }
                _last = new(_sort);
                Save();
                _ = ShowLocal(_items, ++_generation);
                DrawHead();
            }))).ToList();
            if (_first > 0)
            {
                if (_first > 100) chips.Add(("first", SortChip("回到开头", false, () => Restart(0))));
                chips.Add(("previous", SortChip("上一页", false, () => Restart(Math.Max(0, _first - 100)))));
            }
            var (view, _) = Header(library.Name, _total is int total ? $"{total} 部" : "", 20, 24, chips.Select(c => c.Item2).ToArray());
            ((StackPanel)view.Children[^1]).Spacing = 12;
            Set(_head!, Placed("head", view, chips, toTop: true));
        }

        private static Button SortChip(string label, bool chosen, Action run)
        {
            var button = Chip(label, chosen, run);
            var pill = (Border)button.Content;
            (pill.Height, pill.CornerRadius, pill.Padding) = (52, new CornerRadius(26), new Thickness(22, 0, 22, 0));
            ((TextBlock)pill.Child).FontSize = 20;
            return button;
        }

        private async Task Fill()
        {
            if (_loading || _next is not int start) return;
            _loading = true;
            var generation = _generation;
            if (_failed) RemoveRow("retry", _retry!);
            _failed = false;
            var initial = _wall is null;
            if (initial)
            {
                RemoveRow("wall", _body!);
                _body!.Children.Add(Waiting(MediaCardShape.Poster, 3));
            }
            uniffi.viora_engine.LibraryPage page;
            try
            {
                // A deep bookmark must not download the entire prefix of a large library.
                var anchor = _last;
                do
                {
                    // A partial restore owns the pages already read. Retry only
                    // the interrupted request, without spending the page budget again.
                    _next = start;
                    page = await shell.Engine.LibraryPageOf(server, library, (LibrarySort)_sort, start);
                    if (generation != _generation || !shell.Showing(this)) return;
                    if (!page.Paged) break;
                    _pages.Add((_loaded.Count, start));
                    _loaded.AddRange(page.Items.Where(i => _ids.Add(i.Id)));
                    if (!initial || anchor.Item is null || _ids.Contains(anchor.Item) ||
                        page.NextStart is not int next || next > anchor.Start + 100 || _pages.Count >= 3) break;
                    start = next;
                } while (true);
            }
            catch (Exception e) when (e is EngineException or InvalidOperationException)
            {
                if (generation != _generation || !shell.Showing(this)) return;
                _loading = false;
                _failed = true;
                if (initial && _first > 0 && e is EngineException.InvalidArgument) { Restart(0); return; }
                var id = initial ? "wall" : "retry";
                Set(initial ? _body! : _retry!, Failure(id, EngineTrialSession.Describe(e), () => _ = Fill()));
                return;
            }
            if (generation != _generation || !shell.Showing(this)) return;
            _next = page.NextStart;
            _loading = false;
            if (!initial)
            {
                _wall!.Extend(_loaded.Count);
                return;
            }
            _total = page.Paged ? page.Total : page.Items.Length;
            DrawHead();
            if (page.Paged ? _loaded.Count == 0 : page.Items.Length == 0)
            {
                if (_first > 0) { Restart(0); return; }
                _body!.Children.Clear();
                _body.Children.Add(Hint(PlayerIcons.VideoLibraryOutlined, "这个媒体库是空的", "服务器扫描到影片以后会显示在这里", 80));
                return;
            }
            _wall = NewWall(_body!, "wall", MediaCardShape.Poster);
            if (page.Paged)
            {
                _wall.Show(_loaded.Count, i => shell.PosterCard(new ServerItem(server, _loaded[i])), i => _loaded[i].Id);
                Restore(_loaded.FindIndex(i => i.Id == _last.Item), generation);
                _wall.NearEnd = () => { if (!_failed && shell.Showing(this)) _ = Fill(); };
                _wall.UpdateVisible();
            }
            else await ShowLocal(_items = page.Items, generation);
        }

        private async Task ShowLocal(MediaItem[] items, int generation)
        {
            var sort = (LibrarySort)_sort;
            var order = await Task.Run(() => EngineTrialSession.WallOrder(items, sort));
            if (generation != _generation || !shell.Showing(this)) return;
            _wall!.Show(order.Length, i => shell.PosterCard(new ServerItem(server, order[i])), i => order[i].Id);
            Restore(Array.FindIndex(order, i => i.Id == _last.Item), generation);
        }

        private void Restore(int index, int generation)
        {
            var offset = _last.Offset;
            shell.WhenLoaded(this, () =>
            {
                if (generation != _generation || _wall is null) return;
                _body!.UpdateLayout();
                _wall.Restore(index, offset);
                FocusFirst(shell._keyboard ? FocusState.Keyboard : FocusState.Programmatic);
                Scrolled();
            });
        }
    }

    // ---- 收藏 / 观看记录 ----

    private abstract class CollectionPage(ShellWindow shell, string title, MediaCardShape shape) : EngineListPage
    {
        protected ShellWindow Shell => shell;
        private StackPanel? _body;
        private TextBlock? _note;
        private Wall? _wall;
        private int _asked;
        private Func<int, ServerItem>? _shown;
        private IReadOnlyDictionary<string, string>? _names;
        private Func<int, (int Count, string Text)>? _details;
        protected virtual void Filters() { }

        public override void Start()
        {
            var calendar = SmallChip("追更日历", false, () => shell.Go(new CalendarPage(shell), deeper: true), PlayerIcons.History);
            (var head, _note) = Header(title, "同步中…", 20, 28, calendar);
            Set(Section("calendar"), Placed("calendar", head, [("open", calendar)]));
            FirstLine = "wall";
            Filters();
            _body = Section("wall");
            _body.Children.Add(Waiting(shape, 3));
            _ = Read();
        }

        public override void Return() => _ = Read();

        protected abstract Task Load(int turn);

        protected bool Current(int turn) => turn == _asked && !shell._exiting && shell.Showing(this);

        private async Task Read()
        {
            var turn = ++_asked;
            try { await Load(turn); }
            catch (Exception e) when (e is EngineException or FormException or InvalidOperationException)
            {
                if (!Current(turn)) return;
                _note!.Text = _wall is null ? "" : "刷新失败，暂时显示上次的结果";
                if (_wall is null) Set(_body!, Failure("wall", EngineTrialSession.Describe(e), () => _ = Read()));
            }
        }

        protected void Show(string note, int count, Func<int, ServerItem> item, FrameworkElement? nothing,
            IReadOnlyDictionary<string, string>? names = null, Func<int, (int Count, string Text)>? details = null)
        {
            _note!.Text = note;
            if (count == 0)
            {
                if (nothing is null) return;
                _shown = null;
                _names = null;
                _details = null;
                _wall = null;
                RemoveRow("wall", _body!);
                _body!.Children.Add(nothing);
                return;
            }
            bool Unchanged(int index)
            {
                var row = item(index);
                return _shown is not null && EngineTrialSession.SameItem(_shown(index), row)
                    && _details?.Invoke(index) == details?.Invoke(index)
                    && _names?.GetValueOrDefault(row.ServerId) == names?.GetValueOrDefault(row.ServerId);
            }
            MediaCard Build(int index)
            {
                var row = item(index);
                if (details is not null)
                {
                    var (copies, note) = details(index);
                    return shell.PosterCard(row) with { Resources = copies > 1 ? copies : null, Subtitle = note };
                }
                return names is null ? shell.PosterCard(row) : shell.WatchedCard(row, names.GetValueOrDefault(row.ServerId, ""));
            }
            var first = _wall is null;
            _wall ??= NewWall(_body!, "wall", shape);
            _wall.Show(count, Build, i => KeyOf(item(i)), Unchanged);
            _shown = item;
            _names = names;
            _details = details;
            if (first && shell.TopRows == this) FocusFirst(shell._keyboard ? FocusState.Keyboard : FocusState.Programmatic);
        }

        protected static string Missing(IReadOnlyList<string> missed) => missed.Count == 0 ? "" : $" · {string.Join("、", missed)} 没有响应";
    }

    private sealed class FavoritesPage(ShellWindow shell) : CollectionPage(shell, "收藏", MediaCardShape.Poster)
    {
        private string? _server;
        private bool _unwatched;
        private Dictionary<string, string> _servers = [];
        private ServerItem[] _rows = [];
        private IReadOnlyList<string>? _missing;
        private StackPanel? _options;
        private int _draw;

        protected override void Filters()
        {
            _servers = Shell.Engine.VisibleServers().ToDictionary(s => s.Id, EngineTrialSession.NameOf);
            _options ??= Section("filters");
            void Choose(string? id)
            {
                _server = id;
                Filters();
                Draw();
            }
            Button hosts = null!;
            hosts = SmallChip(_server is null ? "所有服务器" : _servers.GetValueOrDefault(_server, "此服务器"), _server is not null, () =>
                OpenMenu("筛选服务器", () => [PlayerMenuItem.Option("所有服务器", _server is null, () => Choose(null)),
                    .. _servers.Select(s => PlayerMenuItem.Option(s.Value, _server == s.Key, () => Choose(s.Key)))], hosts), PlayerIcons.UnfoldMore);
            var unwatched = SmallChip("仅未看完", _unwatched, () => { _unwatched = !_unwatched; Filters(); Draw(); });
            var line = Buttons("filters", [("server", hosts), ("unwatched", unwatched)]);
            line.View.Margin = new Thickness(0, 0, 0, 22);
            Set(_options, line);
        }

        private async void Draw()
        {
            var draw = ++_draw;
            var (rows, server, unwatched, missing, servers) = (_rows, _server, _unwatched, _missing, _servers);
            if (missing is null && rows.Length == 0) return;
            AggregatedTitle[] titles;
            try { titles = await Task.Run(() => EngineTrialSession.FilterFavorites(rows, server, unwatched)); }
            catch (EngineException e)
            {
                if (draw == _draw && Shell.Showing(this)) Shell.SayOnHome("收藏筛选失败：" + EngineTrialSession.Describe(e));
                return;
            }
            if (draw != _draw || Shell._exiting || !Shell.Showing(this)) return;
            (int Count, string Text) Detail(int index)
            {
                var title = titles[index];
                var first = title.Copies[0];
                var state = EngineTrialSession.ProgressDiffers(title) ? "进度不同"
                    : first.Item.UserData?.Played == true ? "已看" : first.Item.UserData?.PositionMs > 0 ? "观看中" : "未看";
                return (title.Copies.Length, $"{state} · {servers.GetValueOrDefault(first.ServerId, "")}");
            }
            var suffix = missing is null ? " · 同步中" : Missing(missing);
            Show($"{titles.Length} 部作品{suffix}", titles.Length, i => titles[i].Copies[0],
                titles.Length > 0 ? null : missing is { Count: > 0 }
                    ? Hint(PlayerIcons.CloudOff, "暂时无法获取完整收藏", "有服务器没有响应，请稍后刷新", 80)
                    : server is not null || unwatched ? Hint(PlayerIcons.FavoriteBorder, "没有符合筛选的收藏", "试试显示所有服务器或关闭未看完筛选", 80)
                    : Hint(PlayerIcons.FavoriteBorder, "还没有收藏", "在作品详情页点「收藏」，就会出现在这里", 80), details: Detail);
        }

        protected override async Task Load(int turn)
        {
            _draw++;
            _missing = null;
            var (rows, missed) = await Shell.Engine.FavoriteCopies(part =>
            {
                if (!Current(turn)) return;
                _rows = part;
                Draw();
            });
            if (!Current(turn)) return;
            _rows = rows;
            _missing = missed;
            Draw();
        }
    }

    private sealed class HistoryPage(ShellWindow shell) : CollectionPage(shell, "观看记录", MediaCardShape.Landscape)
    {
        protected override async Task Load(int turn)
        {
            var engine = Shell.Engine;
            var names = await Task.Run(() => engine.VisibleServers().ToDictionary(s => s.Id, s => s.Name.Length > 0 ? s.Name : s.Username));
            if (!Current(turn)) return;
            void Display(IReadOnlyList<ServerItem> a, IReadOnlyList<ServerItem> b, string suffix, FrameworkElement? nothing) =>
                Show($"继续观看 {a.Count} · 最近看过 {b.Count}{suffix}", a.Count + b.Count,
                    i => i < a.Count ? a[i] : b[i - a.Count], nothing, names);
            var (resume, played, missed) = await engine.HistoryEverywhere((a, b) =>
            {
                if (Current(turn)) Display(a, b, " · 同步中", null);
            });
            if (!Current(turn)) return;
            Display(resume, played, Missing(missed), resume.Count + played.Count > 0 ? null
                : missed.Count > 0 ? Hint(PlayerIcons.CloudOff, "暂时无法获取完整观看记录", "有服务器没有响应，请稍后刷新", 80)
                : Hint(PlayerIcons.History, "还没有观看记录", "看过的电影和剧集会出现在这里，下次从上次停下的地方接着看", 80));
        }
    }

    // ---- 搜索 ----

    private sealed class SearchPage(ShellWindow shell) : EngineListPage(bottom: 160)
    {
        private const string About = "片名、拼音首字母（如 sgdlr）或全拼都可以 · 同时搜索所有服务器，同一部作品合并显示";
        private static readonly string[] Kinds = ["全部", "电影", "剧集"];
        private readonly TextBox _box = new() { PlaceholderText = "搜索电影、剧集", IsSpellCheckEnabled = false };
        private readonly TextBlock _status = Words(About, 18, PlayerUi.TextTertiary, wrap: true);
        private Button? _retry, _supplement;
        private int? _retryTurn;
        private string _missed = "";
        private StackPanel? _head, _body;
        private Wall? _wall;
        private string _searched = "";
        private IReadOnlyList<AggregatedTitle> _found = [];
        private bool _busy;
        private int _kind, _turn;

        public override void Start()
        {
            var bar = Section("bar");
            var notice = Section("status", 16);
            _status.TextAlignment = TextAlignment.Center;
            _status.VerticalAlignment = VerticalAlignment.Center;
            _retry = SmallChip("重试失败的服务器", false, () =>
            {
                if (!_busy && _retryTurn is { } turn && _searched == _box.Text.Trim()) _ = Search(_searched, turn);
            }, PlayerIcons.Refresh);
            _supplement = SmallChip("在线补查未覆盖的服务器", false, () =>
            {
                if (!_busy && _retryTurn is { } turn && _searched == _box.Text.Trim()) _ = Search(_searched, turn);
            }, PlayerIcons.Search);
            var row = new Grid { ColumnSpacing = 14, HorizontalAlignment = HorizontalAlignment.Center, Children = { _status, _retry, _supplement } };
            row.ColumnDefinitions.Add(new ColumnDefinition());
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            SetColumn(_retry, 1);
            SetColumn(_supplement, 1);
            AddMargin(row);
            Set(notice, Placed("status", row, [("retry", _retry), ("supplement", _supplement)]));
            _head = Section("filters");
            _body = Section("results");
            Set(bar, Bar());
            Idle();
        }

        private Line Bar()
        {
            EngineForm.Bare(_box, 26);
            _box.VerticalAlignment = VerticalAlignment.Center;
            var glass = new Border { Width = 32, Height = 32 };
            var clear = Bare("清空");
            ToolTipService.SetToolTip(clear, "清空");
            var cross = new Border { Width = 40, Height = 40 };
            clear.Content = cross;
            Watch(clear, on => cross.Child = PlayerIcons.Create(PlayerIcons.Close, 26, PlayerUi.Brush(on ? 0xFFFFFFFF : PlayerUi.TextTertiary)));
            clear.Click += (_, _) => { _box.Text = ""; _box.Focus(FocusState.Programmatic); };
            var go = Bare("搜索");
            var goText = Words("搜索", 22, bold: true);
            var goFace = new Border { Height = 56, CornerRadius = new CornerRadius(28), Padding = new Thickness(32, 0, 32, 0), Child = goText };
            go.Content = goFace;
            Watch(go, on =>
            {
                var ready = _box.Text.Trim().Length > 0;
                goFace.Background = PlayerUi.Brush(ready ? on ? 0xFFFFFFFFu : 0xE6FFFFFFu : 0x14FFFFFFu);
                goText.Foreground = PlayerUi.Brush(ready ? PlayerUi.Ink : Muted);
            });
            go.Click += (_, _) => Run(_box.Text);
            var row = new Grid { ColumnSpacing = 8 };
            foreach (var w in new[] { GridLength.Auto, new GridLength(1, GridUnitType.Star), GridLength.Auto, GridLength.Auto }) row.ColumnDefinitions.Add(new ColumnDefinition { Width = w });
            _box.Margin = new Thickness(10, 0, 0, 0);
            FrameworkElement[] parts = [glass, _box, clear, go];
            for (var i = 0; i < parts.Length; i++)
            {
                SetColumn(parts[i], i);
                row.Children.Add(parts[i]);
            }
            var frame = new Border
            {
                Height = 76, MaxWidth = 1100, CornerRadius = new CornerRadius(38), BorderThickness = new Thickness(1.5), Padding = new Thickness(28, 0, 8.5, 0), Child = row,
                Margin = new Thickness(Leading, 0, Right, 0),
            };
            frame.Tapped += (_, e) => { if (ReferenceEquals(e.OriginalSource, frame) || ReferenceEquals(e.OriginalSource, row)) _box.Focus(FocusState.Pointer); };
            void Draw()
            {
                var on = _box.FocusState != FocusState.Unfocused;
                frame.Background = PlayerUi.Brush(on ? 0x1FFFFFFFu : 0x14FFFFFFu);
                frame.BorderBrush = PlayerUi.Brush(on ? 0x80FFFFFFu : 0x1FFFFFFFu);
                glass.Child = PlayerIcons.Create(PlayerIcons.Search, 32, PlayerUi.Brush(on ? 0xFFFFFFFF : PlayerUi.TextTertiary));
            }
            void Typed()
            {
                var text = _box.Text.Trim();
                if (text.Length == 0 && _searched.Length > 0)
                {
                    ++_turn; // Ignore any remaining results from the cleared search.
                    shell.Engine.ResetSearch();
                    (_searched, _busy, _kind, _found) = ("", false, 0, []);
                    _retryTurn = null;
                    Idle();
                }
                clear.Visibility = _box.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
                go.IsEnabled = text.Length > 0;
                goFace.Background = PlayerUi.Brush(text.Length > 0 ? 0xE6FFFFFFu : 0x14FFFFFFu);
                goText.Foreground = PlayerUi.Brush(text.Length > 0 ? PlayerUi.Ink : Muted);
                Status();
            }
            _box.GotFocus += (_, _) => Draw();
            _box.LostFocus += (_, _) => Draw();
            _box.TextChanged += (_, _) => Typed();
            _box.KeyDown += (_, e) =>
            {
                if (e.Key != Windows.System.VirtualKey.Enter) return;
                e.Handled = true;
                Run(_box.Text);
            };
            Draw();
            Typed();
            return Placed("bar", frame, [("box", _box), ("clear", clear), ("go", go)], toTop: true);
        }

        private void Status()
        {
            var text = _box.Text.Trim();
            var changed = text.Length > 0 && text != _searched;
            var ready = _retryTurn is not null && !changed && !_busy;
            var extra = shell.Engine.SearchSupplementTurn is not null;
            _retry!.Visibility = ready && !extra ? Visibility.Visible : Visibility.Collapsed;
            _supplement!.Visibility = ready && extra ? Visibility.Visible : Visibility.Collapsed;
            if (changed) _status.Text = "按回车开始搜索";
            else if (_busy) _status.Text = _retryTurn is null ? "正在搜索…" : "正在补查服务器…";
            else _status.Text = _searched.Length == 0 ? About : shell.Engine.SearchCoverage
                + (_missed.Length > 0 ? $" · 未响应：{_missed}" : "");
        }

        /// <summary>Nothing searched yet: what was searched before, or a hint.</summary>
        private void Idle()
        {
            RemoveRow("filters", _head!);
            RemoveRow("results", _body!);
            _wall = null;
            IReadOnlyList<string> recent;
            try { recent = shell.Engine.RecentSearches(); }
            catch (EngineException e)
            {
                Set(_body!, Failure("results", "无法读取最近搜索：" + EngineTrialSession.Describe(e), Idle));
                return;
            }
            if (recent.Count == 0)
            {
                _body!.Children.Add(Hint(PlayerIcons.ManageSearch, "想看什么？", "输入片名，在所有服务器里一起找；同一部作品在几台服务器上都有，会合并成一张卡片", 56));
                return;
            }
            var forget = Bare("清除当前范围的最近搜索");
            var word = Words("清除", 18);
            forget.Content = word;
            Watch(forget, on => word.Foreground = PlayerUi.Brush(on ? 0xFFFFFFFF : PlayerUi.TextTertiary));
            forget.Click += (_, _) =>
            {
                try { shell.Engine.ForgetSearches(); Idle(); }
                catch (EngineException e) { shell.SayOnHome("未能清除最近搜索：" + EngineTrialSession.Describe(e)); }
            };
            var chips = new List<(string, Control)>();
            var view = new StackPanel
            {
                Margin = new Thickness(Leading, 56, Right, 0), Spacing = 18,
                Children = { new StackPanel { Orientation = Orientation.Horizontal, Spacing = 16, HorizontalAlignment = HorizontalAlignment.Center, Children = { Words("最近搜索", 24, bold: true), forget } } },
            };
            // As many to a line as fit; the engine keeps ten.
            StackPanel? row = null;
            var used = 0.0;
            foreach (var q in recent)
            {
                var chip = SmallChip(q, false, () =>
                {
                    _box.Text = q;
                    _box.Select(q.Length, 0);
                    Run(q);
                }, PlayerIcons.History);
                var remove = Bare("删除搜索记录 " + q);
                remove.Content = PlayerIcons.Create(PlayerIcons.Close, 18, PlayerUi.Brush(PlayerUi.TextTertiary));
                remove.Width = remove.Height = 32;
                remove.Click += (_, _) =>
                {
                    try { shell.Engine.ForgetSearches(q); Idle(); }
                    catch (EngineException e) { shell.SayOnHome("删除搜索记录失败：" + EngineTrialSession.Describe(e)); }
                };
                chips.Add(("word/" + q, chip));
                chips.Add(("remove/" + q, remove));
                var width = 120 + Math.Min(360, q.Sum(c => c > 0x2E80 ? 18.0 : 10.5));
                if (row is null || used + width > 1400)
                {
                    row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12, HorizontalAlignment = HorizontalAlignment.Center };
                    view.Children.Add(row);
                    used = 0;
                }
                row.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Children = { chip, remove } });
                used += width + 12;
            }
            Set(_body!, Placed("results", view, chips.Prepend(("forget", forget))));
        }

        public void Run(string text)
        {
            text = text.Trim();
            if (text.Length == 0) return;
            if (_box.Text.Trim() != text) _box.Text = text;
            try { shell.Engine.RememberSearch(text); }
            catch (EngineException e) { shell.SayOnHome("未能保存最近搜索：" + EngineTrialSession.Describe(e)); }
            _ = Search(text);
        }

        private async Task Search(string text, int? retry = null)
        {
            var turn = ++_turn;
            _busy = true;
            if (retry is null)
            {
                (_searched, _kind, _found, _retryTurn) = (text, 0, [], null);
                _wall = null;
                Results();
            }
            else Status();
            try
            {
                var found = retry is { } id ? await shell.Engine.RetryFailedSearch(id) : await shell.Engine.SearchEverywhere(text, part =>
                {
                    if (turn != _turn || !shell.Showing(this) || ReferenceEquals(part, _found) || part.Count == 0 && _found.Count == 0) return;
                    _found = part;
                    Results();
                });
                if (turn != _turn || !shell.Showing(this)) return;
                _busy = false;
                _retryTurn = shell.Engine.SearchRetryTurn ?? shell.Engine.SearchSupplementTurn;
                _missed = string.Join("、", shell.Engine.SearchMissed);
                if (found.Count > 0 && ReferenceEquals(found, _found)) Status();
                else
                {
                    _found = found;
                    Results();
                }
            }
            catch (Exception e) when (e is EngineException or FormException or InvalidOperationException)
            {
                if (turn != _turn || !shell.Showing(this)) return;
                _busy = false;
                _retryTurn = null;
                _found = [];
                Status();
                RemoveRow("filters", _head!);
                _wall = null;
                Set(_body!, Failure("results", EngineTrialSession.Describe(e), () => Run(text)));
            }
        }

        private static bool Of(AggregatedTitle t, int kind) => kind == 0 || (t.Copies[0].Item.Kind is ItemKind.Series or ItemKind.Episode) == (kind == 2);

        private void Results()
        {
            Status();
            if (_found.Count == 0)
            {
                RemoveRow("filters", _head!);
                RemoveRow("results", _body!);
                _wall = null;
                _body!.Children.Add(_busy ? Hint(PlayerIcons.TravelExplore, $"正在各服务器上查找「{_searched}」…", "本地索引里没有，稍等服务器返回", 96)
                    : shell.Engine.SearchSupplementTurn is not null ? Hint(PlayerIcons.SearchOff, "本地索引没有匹配", "可以在线补查尚未覆盖的服务器", 96)
                    : _retryTurn is not null ? Hint(PlayerIcons.SearchOff, "暂时没有结果", "部分服务器未返回结果，请稍后重试", 96)
                    : Hint(PlayerIcons.SearchOff, $"没有找到「{_searched}」", "换个关键词试试，或者用拼音首字母（如 sgdlr）", 96));
                return;
            }
            var chips = Kinds.Select((label, i) => (label, (Control)SmallChip($"{label} {_found.Count(t => Of(t, i))}", i == _kind, () => { _kind = i; Results(); }))).ToList();
            var right = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, HorizontalAlignment = HorizontalAlignment.Right };
            foreach (var (_, chip) in chips) right.Children.Add(chip);
            var label = Words($"「{_searched}」", 28, bold: true);
            var count = Words($"{_found.Count} 部作品", 22, PlayerUi.TextTertiary);
            var left = new Grid { HorizontalAlignment = HorizontalAlignment.Left, ColumnSpacing = 12, Children = { label, count } };
            left.ColumnDefinitions.Add(new ColumnDefinition());
            left.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            SetColumn(count, 1);
            var view = new Grid { ColumnSpacing = 10, Children = { left, right } };
            view.ColumnDefinitions.Add(new ColumnDefinition());
            view.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            SetColumn(right, 1);
            AddMargin(view, 40, 24);
            Set(_head!, Placed("filters", view, chips));
            _wall ??= NewWall(_body!, "results", MediaCardShape.Poster);
            _wall.Show(_found.Where(t => Of(t, _kind)).Select(t =>
            {
                var item = t.Copies[0].Item;
                return shell.PosterCard(t.Copies[0]) with
                {
                    Subtitle = string.Join(" · ", new[] { item.Year?.ToString(), item.Kind == ItemKind.Series ? "剧集" : "电影" }.OfType<string>()), Resources = t.Copies.Length, Play = null,
                };
            }).ToList());
        }
    }
}
#endif
