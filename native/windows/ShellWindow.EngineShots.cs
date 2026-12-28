#if VIORA_ENGINE && DEBUG
using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using uniffi.viora_engine;
using Viora.WinUI.EngineTrial;
using Windows.Graphics.Imaging;

namespace Viora.WinUI;

// CI only (Debug builds): VIORA_SHOTS_DIR=<dir> walks the server pages and saves a PNG of
// each, to set beside the stable app's. VIORA_SHOTS_JELLYFIN=<address> signs in to a public
// demo server (user "demo", no password) when nothing is saved. Then the window closes.
internal sealed partial class ShellWindow
{
    // Exercise the real grid, file decoder, navigation and release callbacks
    // without depending on the demo server having a large collection.
    private sealed class ShotWall : EngineListPage
    {
        private readonly MediaArt _art = new(Path.Combine(AppContext.BaseDirectory, "Assets", "Images", "app_icon.png"), 220);
        internal int Built, Furthest;
        public override void Start()
        {
            var wall = NewWall(Section("stress"), "stress", MediaCardShape.Poster);
            wall.Show(105733, i =>
            {
                Built++;
                Furthest = Math.Max(Furthest, i);
                return new MediaCard(i.ToString(), $"Test {i}", () => { }) { Picture = () => Task.FromResult<MediaArt?>(_art) };
            }, i => i.ToString());
        }
        internal void Jump() => Scroll.ChangeView(null, Scroll.ScrollableHeight * .75, null, true);
    }

    private async Task VerifyWallLifetime(Action<string> note)
    {
        var pages = new System.Collections.Generic.List<WeakReference>();
        for (var round = 1; round <= 6; round++)
        {
            SelectPage(ShellPage.Library);
            await Task.Delay(200);
            var grid = new ShotWall();
            pages.Add(new WeakReference(grid));
            Go(grid, deeper: true);
            for (var wait = 0; wait < 30 && CardPicture.Decoded < 1; wait++) await Task.Delay(100);
            var decoded = CardPicture.Decoded;
            if (!grid.FocusFirst(FocusState.Keyboard) || !grid.Navigate(Windows.System.VirtualKey.Right) ||
                FocusManager.GetFocusedElement(_root.XamlRoot) is not Button next || AutomationProperties.GetName(next) != "Test 1")
                throw new InvalidOperationException("Grid keyboard navigation failed");
            grid.Jump();
            await Task.Delay(450);
            if (decoded < 1 || grid.Furthest < 50000 || grid.Built >= 200)
                throw new InvalidOperationException($"Failed to virtualize 105733 titles: built {grid.Built}, last {grid.Furthest}, decoded {decoded}");
            SelectPage(ShellPage.Settings);
            await Task.Delay(350);
            AppLog.Sample("wall_released");
            using var process = System.Diagnostics.Process.GetCurrentProcess();
            note($"wall: round={round} built={grid.Built} last={grid.Furthest} decoded={decoded} activeAfter={CardPicture.Active} bytesAfter={CardPicture.Bytes} managed={GC.GetTotalMemory(false)} private={process.PrivateMemorySize64} handles={process.HandleCount} threads={process.Threads.Count}");
            if (CardPicture.Active != 0 || CardPicture.Decoded != 0 || CardPicture.Bytes != 0)
                throw new InvalidOperationException("Unloaded wall still holds artwork");
            grid = null!;
            if (round % 3 != 0) continue;
            // Diagnostics only. Let the dispatch queue drain while COM finalizers run.
            await Task.Run(() => { GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect(); });
            await Task.Delay(700);
            process.Refresh();
            var retained = pages.Count(p => p.IsAlive);
            note($"collected: round={round} livePages={retained} managed={GC.GetTotalMemory(false)} private={process.PrivateMemorySize64} handles={process.HandleCount} threads={process.Threads.Count}");
            if (retained > 1) throw new InvalidOperationException("Unloaded library pages are still rooted");
        }
    }

    private void StartEngineShots()
    {
        if (Environment.GetEnvironmentVariable("VIORA_SHOTS_DIR") is not { Length: > 0 } dir) return;
        AppWindow.Resize(new Windows.Graphics.SizeInt32(1920, 1080));
        _ = Run();

        async Task Run()
        {
            var log = Path.Combine(dir, "shots.log");
            var testInput = Environment.GetEnvironmentVariable("VIORA_SHOTS_WHEEL") == "true";
            Directory.CreateDirectory(dir);
            void Note(string line) => File.AppendAllText(log, $"{DateTime.Now:HH:mm:ss} {line}{Environment.NewLine}");
            async Task Slash()
            {
                RateSmokeInput.RequireHostedProcess();
                var key = (Windows.System.VirtualKey)0xBF;
                SendOwnedHomeInput([FixtureKey(key, 0), FixtureKey(key, 2)], [FixtureKey(key, 2)]);
                await Task.Delay(250);
            }
            void CheckFocus(string expected)
            {
                var current = FocusManager.GetFocusedElement(_root.XamlRoot) as DependencyObject;
                var name = current is null ? "(none)" : AutomationProperties.GetName(current);
                Note($"focus: {name} (expected {expected})");
                if (name != expected) throw new InvalidOperationException($"Expected focus on {expected}, found {name}");
            }
            static T? Find<T>(DependencyObject root, Func<T, bool> match) where T : FrameworkElement
            {
                if (root is T element && match(element)) return element;
                for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
                    if (Find(VisualTreeHelper.GetChild(root, i), match) is { } child) return child;
                return null;
            }
            void CheckCaption(bool back)
            {
                if ((_captionBack?.Visibility == Visibility.Visible) != back ||
                    (_titleDrag is { } strip && strip.Margin.Left != (back ? CaptionButtonWidth : 0)))
                    throw new InvalidOperationException($"Incorrect Back/drag area on {_enginePage?.GetType().Name}, layers {_layers.Count}, player {_mpvPage is not null}");
            }
            Viora.WinUI.Mpv.MpvTrace.Sink = Note;
            try
            {
                if (Engine.LastServer() is null)
                {
                    Show(ShellPage.Home);
                    await Shot("0-first-run", 8);
                }
                if (Engine.LastServer() is null && Environment.GetEnvironmentVariable("VIORA_SHOTS_JELLYFIN") is { Length: > 0 } demo)
                {
                    await Engine.SignIn(ServerKind.Jellyfin, demo, "demo", "");
                    Note("signed in to the demo server");
                }
                Show(ShellPage.Home);
                await Shot("1-home", 15);
                Note($"home: {_engineHome?.Describe ?? "none"}");
                if (_engineHome is { } home)
                {
                    for (var i = 0; i < 2; i++) home.Navigate(Windows.System.VirtualKey.Down);
                    await Shot("1b-home-row", 4);
                    for (var i = 0; i < 9; i++) home.Navigate(Windows.System.VirtualKey.Down);
                    await Shot("1c-home-end", 4);
                    if (testInput)
                    {
                        var page = Find<ScrollViewer>(home, s => s.ScrollableHeight > 0);
                        var row = Find<ScrollViewer>(home, s => s.ScrollableWidth > 500 && s.HorizontalScrollMode == ScrollMode.Enabled);
                        if (page is null || row is null) throw new InvalidOperationException("Missing scrollable home row");
                        await VerifyRowInput(home, page, row, Note);
                    }
                    home.BackToTop(FocusState.Programmatic);
                }
                Note($"tmdb built in: {uniffi.viora_engine.VioraEngineMethods.TmdbBuiltinAvailable()}");
                SelectPage(ShellPage.Library);
                await Shot("2-library", 3);
                CheckCaption(false);
                var record = Engine.Servers().First();
                var libraries = await Engine.OpenServer(record.Id) ?? [];
                if (_enginePage is LibraryPage cards)
                {
                    cards.ShotMenu();
                    await Shot("2b-library-menu", 2);
                    cards.Dismiss();
                    cards.ShotAsk();
                    await Shot("2c-library-remove", 2);
                    cards.Dismiss();
                    ShowRemoved("测试一");
                    var oldNotice = _homeNotice!;
                    await Task.Delay(1350);
                    ShowRemoved("测试二");
                    var latestNotice = _homeNotice!;
                    if (_root.Children.Contains(oldNotice) || latestNotice.Child is not TextBlock { Text: "已删除「测试二」" })
                        throw new InvalidOperationException("Stale deletion notice");
                    await Task.Delay(2000);
                    if (_homeNotice != latestNotice || !_root.Children.Contains(latestNotice))
                        throw new InvalidOperationException("First deadline cleared the replacement notice");
                    await Task.Delay(1450);
                    if (_homeNotice != null || _homeNoticeTimer != null || _root.Children.Contains(latestNotice))
                        throw new InvalidOperationException("Deletion notice did not expire");
                    Note("notice: replaced and expired after three seconds");
                    var favorite = _nav.First(n => n.Page == ShellPage.Favorites).Button;
                    _hover = true;
                    favorite.Focus(FocusState.Keyboard);
                    Layout();
                    await Shot("2h-rail-focus", 1);
                    var viewport = Find<ScrollViewer>(_rail, _ => true) ?? throw new InvalidOperationException("Missing rail viewport");
                    var edge = favorite.TransformToVisual(viewport).TransformPoint(new Windows.Foundation.Point(favorite.ActualWidth, 0)).X;
                    Note($"rail: right edge {edge:F1} of {viewport.ActualWidth:F1}");
                    if (favorite.FocusState == FocusState.Unfocused || edge >= viewport.ActualWidth)
                        throw new InvalidOperationException("Focused rail item clipped at the right edge");
                    _hover = false;
                    cards.FocusFirst(FocusState.Programmatic);
                    PinServer(record.Id, "demo");
                    OpenPinned(record.Id);
                    await Shot("2f-rail-server", 6);
                    CheckCaption(true);
                    EditPins(true);
                    _hover = true;
                    Layout();
                    await Shot("2g-rail-editing", 1);
                    EditPins(false);
                    _hover = false;
                    Layout();
                    SelectPage(ShellPage.Library);
                }
                EditServer(null);
                await Shot("2d-server-add", 3);
                CheckCaption(true);
                CheckFocus("服务器地址");
                if (testInput)
                {
                    await Slash();
                    CheckFocus("服务器地址");
                }
                if (TopRows is ServerFormPage formPage)
                {
                    async Task Press(string name)
                    {
                        Invoke(Find<Button>(formPage, b => AutomationProperties.GetName(b) == name)
                            ?? throw new InvalidOperationException($"Missing server form action {name}"));
                        await Task.Delay(250);
                    }
                    TextBox? Backup(TextBox? skip = null) =>
                        Find<TextBox>(formPage, b => b != skip && AutomationProperties.GetName(b) == "备用线路地址");
                    await Press("添加备用线路");
                    await Press("添加备用线路");
                    var last = Backup(Backup()) ?? throw new InvalidOperationException("Missing second route");
                    last.Text = "backup.invalid:8096";
                    await Press("删除这条线路");
                    if (Backup() != last || Backup(last) != null || last.Text != "backup.invalid:8096")
                        throw new InvalidOperationException("Removing a middle route changed the other route");
                    Note("server: middle route removed, next address preserved");
                }
                NavigateBack(false);
                CheckCaption(false);
                EditServer(record.Id);
                await Shot("2e-server-edit", 3);
                CheckCaption(true);
                CheckFocus("用户名");
                NavigateBack(false);
                CheckCaption(false);
                Go(new ServerPage(this, record.Id), deeper: true);
                await Shot("3-server", 10);
                CheckCaption(true);
                if (testInput && TopRows is ServerPage server)
                {
                    var page = Find<ScrollViewer>(server, s => s.ScrollableHeight > 0);
                    var row = Find<ScrollViewer>(server, s => s.HorizontalScrollMode == ScrollMode.Enabled &&
                        s.Content is StackPanel { Children.Count: >= 2 });
                    if (page is null || row is null) throw new InvalidOperationException("Missing server rows");
                    // The demo sometimes has just two libraries. Constrain only this
                    // viewport so the same mouse gestures always have room to travel.
                    row.HorizontalAlignment = HorizontalAlignment.Left;
                    row.MaxWidth = 360;
                    row.UpdateLayout();
                    await VerifyRowInput(server, page, row, message => Note($"server-{message}"));
                    row.ClearValue(FrameworkElement.MaxWidthProperty);
                    row.ClearValue(FrameworkElement.HorizontalAlignmentProperty);
                }
                var library = libraries.FirstOrDefault(l => l.Name.Length > 0);
                if (library is not null)
                {
                    Go(new WallPage(this, record.Id, library), deeper: true);
                    await Shot("4-library-grid", 8);
                    CheckCaption(true);
                    var items = await Engine.Items(library.Id);
                    if (items.FirstOrDefault() is { } item)
                    {
                        OpenOn(new uniffi.viora_engine.ServerItem(record.Id, item));
                        await Shot("5-detail", 8);
                        CheckCaption(true);
                        Note($"detail: {TopDetail?.Describe ?? "none"}");
                        if (TopDetail?.View is { } overview)
                        {
                            overview.Overview("简介", string.Concat(Enumerable.Repeat("完整简介\n", 40)));
                            await Task.Delay(300);
                            CheckFocus("完整简介");
                            overview.Navigate(Windows.System.VirtualKey.Left);
                            CheckFocus("关闭");
                            overview.Navigate(Windows.System.VirtualKey.Down);
                            CheckFocus("完整简介");
                            NavigateBack(false);
                            if (TopDetail?.View != overview || overview.HasOverlay)
                                throw new InvalidOperationException("Back did not dismiss only the overview");
                        }
                        for (var i = 0; i < 2; i++) TopDetail?.View.Navigate(Windows.System.VirtualKey.Down);
                        await Shot("5a-detail-rows", 4);
                        if (TopDetail?.View is { } detail && Find<Button>(detail, b => AutomationProperties.GetName(b) == "展开媒体信息") is { } more)
                        {
                            Invoke(more);
                            await Shot("5a-detail-info", 2);
                            if (Find<Button>(detail, b => AutomationProperties.GetName(b) == "收起媒体信息") is not { } less)
                                throw new InvalidOperationException("Could not expand media information");
                            Invoke(less);
                            await Task.Delay(500);
                        }
                        for (var i = 0; i < 8; i++) TopDetail?.View.Navigate(Windows.System.VirtualKey.Down);
                        await Shot("5a-detail-end", 4);
                        NavigateBack(false);
                        if (TopDetail is not null || _enginePage is not WallPage)
                            throw new InvalidOperationException("Back from details did not return to the library grid");
                        CheckCaption(true);
                        try
                        {
                            await PlayOnEngine(new uniffi.viora_engine.ServerItem(record.Id, item));
                            if (_mpvPage is { } mpv)
                            {
                                CheckCaption(false);
                                await Task.Delay(TimeSpan.FromSeconds(25));
                                mpv.ShotShowChrome();
                                await Shot("5b-player", 1, mpv);
                                Note($"player state: {mpv.ShotState}");
                                foreach (var view in new[] { "more", "subtitles", "sources", "info", "seek", "slider", "subtitle-position" })
                                {
                                    mpv.ShotOpen(view);
                                    await Shot($"5b-player-{view}", 2, mpv);
                                }
                                mpv.ShotOpen("slider-done");
                                var probe = await mpv.ShotProbe(Path.Combine(dir, "5c-mpv-frame.bmp"));
                                Note($"mpv picture: {(probe is { } p ? $"top 0x{p.Top:X8} bottom 0x{p.Bottom:X8}" : "none")}");
                                mpv.ShotOpen("small");
                                await Shot("5b-player-small", 2, mpv);
                                Note($"small window: {AppWindow.Size.Width}x{AppWindow.Size.Height}");
                                mpv.ShotOpen("small-done");
                                Note($"online subtitles: {await mpv.ShotOnlineSubtitles()}");
                                if (testInput) Note($"handover: {await mpv.ShotSwitch()}");
                                Note($"transcode fallback started: {mpv.ShotTranscode()}");
                                await Task.Delay(TimeSpan.FromSeconds(20));
                                Note($"after transcode: transcoded {mpv.ShotTranscoded}; {mpv.ShotState}");
                                var again = await mpv.ShotProbe(Path.Combine(dir, "5d-mpv-transcoded.bmp"));
                                Note($"transcoded picture: {(again is { } t ? $"top 0x{t.Top:X8} bottom 0x{t.Bottom:X8}" : "none")}");
                                if (testInput) Note($"switch retry: {await mpv.ShotRetryAfterSwitch()}");
                                mpv.Close();
                                CheckCaption(true);
                                Note($"player closed: {_mpvPage is null}; window {AppWindow.Size.Width}x{AppWindow.Size.Height}");
                            }
                            else if (_playerWindow is { } player)
                            {
                                player.AppWindow.Resize(new Windows.Graphics.SizeInt32(1920, 1080));
                                await Shot("5b-player", 4, player.ShotRoot);
                                await Task.Delay(TimeSpan.FromSeconds(8));
                                Note($"player state: {player.ShotState}");
                                player.Close();
                            }
                        }
                        catch (Exception e) when (!testInput) { Note($"player: {e.GetType().Name}: {EngineTrialSession.Describe(e)}"); }
                    }
                }
                SelectPage(ShellPage.History);
                await Shot("6-history", 6);
                CheckCaption(false);
                SelectPage(ShellPage.Favorites);
                await Shot("7-favorites", 6);
                if (testInput) await Slash();
                else SelectPage(ShellPage.Search);
                await Shot("8-search-start", 3);
                if (_enginePage is not SearchPage) throw new InvalidOperationException("Search shortcut did not open search");
                (_enginePage as SearchPage)?.Run("the");
                await Shot("8-search", 8);
                if (_enginePage is SearchPage search && Find<TextBox>(search, t => t.PlaceholderText == "搜索电影、剧集") is { } box)
                {
                    search.Run("a");
                    box.Text = "";
                    await Shot("8a-search-cleared", 3);
                    if (Find<Button>(search, b => AutomationProperties.GetName(b) == "清除最近搜索") is null)
                        throw new InvalidOperationException("Clearing search did not restore recent searches");
                }
                SelectPage(ShellPage.Downloads);
                await Shot("8b-downloads", 3);
                SelectPage(ShellPage.Settings);
                await Shot("9-settings", 3);
                if (_enginePage is SettingsPage settings)
                {
                    settings.FocusFirst(FocusState.Keyboard);
                    for (var i = 1; i <= SettingsPage.About; i++)
                    {
                        settings.Navigate(Windows.System.VirtualKey.Right);
                        await Shot($"9-settings-{i}", 2);
                    }
                    CheckFocus("关于与更新");
                    settings.Navigate(Windows.System.VirtualKey.Down);
                    CheckFocus("检查更新");
                    settings.Navigate(Windows.System.VirtualKey.Up);
                    CheckFocus("关于与更新");
                    var normal = AppWindow.Size;
                    AppWindow.Resize(new Windows.Graphics.SizeInt32(800, 700));
                    await Task.Delay(500);
                    settings.Navigate(Windows.System.VirtualKey.Left);
                    CheckFocus("家长控制");
                    settings.Navigate(Windows.System.VirtualKey.Right);
                    await Shot("9-settings-narrow", 1);
                    var tabs = Find<ScrollViewer>(settings, v => AutomationProperties.GetName(v) == "设置分类")
                        ?? throw new InvalidOperationException("Missing settings tabs");
                    var selectedTab = (Button)FocusManager.GetFocusedElement(_root.XamlRoot);
                    var tabRight = selectedTab.TransformToVisual(tabs).TransformPoint(new Windows.Foundation.Point(selectedTab.ActualWidth, 0)).X;
                    Note($"tabs: selected right edge {tabRight:F1} of {tabs.ActualWidth:F1}");
                    if (tabRight > tabs.ActualWidth + 2 || tabRight < selectedTab.ActualWidth - 2)
                        throw new InvalidOperationException("Selected settings tab is clipped");
                    AppWindow.Resize(normal);
                    await Task.Delay(500);
                    settings.Navigate(Windows.System.VirtualKey.Up);
                    CheckFocus("搜索设置");
                    var filter = Find<TextBox>(settings, t => t.PlaceholderText == "搜索设置")
                        ?? throw new InvalidOperationException("Missing settings search box");
                    filter.Focus(FocusState.Keyboard);
                    filter.Text = "gItHuB　更新";
                    await Task.Delay(300);
                    if (Find<Button>(settings, b => AutomationProperties.GetName(b) == "自定义更新地址，接口与网络") is null)
                        throw new InvalidOperationException("Missing settings search result");
                    await Shot("9-settings-search", 1);
                    NavigateBack(false);
                    await Task.Delay(250);
                    CheckFocus("关于与更新");
                    void CheckPicker(string name, string longest)
                    {
                        var trigger = Find<Button>(settings, b => AutomationProperties.GetName(b)?.StartsWith(name + "：", StringComparison.Ordinal) == true);
                        var menu = Find<Mpv.PlayerMenu>(settings, m => m.IsOpen);
                        if (trigger is null || menu is null || menu.Children[0] is not Grid layer || layer.Children[0] is not Border panel ||
                            Find<TextBlock>(panel, t => t.Text == longest) is not { } label)
                            throw new InvalidOperationException($"Missing {name} picker or option {longest}");
                        var measure = Mpv.PlayerUi.Text(label.FontSize, bold: true);
                        measure.Text = longest;
                        measure.Measure(new Windows.Foundation.Size(double.PositiveInfinity, double.PositiveInfinity));
                        var spare = panel.ActualWidth - measure.DesiredSize.Width;
                        var anchor = trigger.TransformToVisual(menu).TransformPoint(new Windows.Foundation.Point(trigger.ActualWidth, 0)).X;
                        var right = panel.TransformToVisual(menu).TransformPoint(new Windows.Foundation.Point(panel.ActualWidth, 0)).X;
                        Note($"picker: {name} width={panel.ActualWidth:F1} spare={spare:F1} right={right:F1} anchor={anchor:F1}");
                        if (spare is < 60 or > 88 || label.IsTextTrimmed || Math.Abs(right - anchor) > 2 ||
                            right > menu.ActualWidth || right < panel.ActualWidth)
                            throw new InvalidOperationException($"{name} picker clipped, oversized or misaligned");
                    }
                    foreach (var form in new[] { "send", "receive", "webdav", "menu", "order" })
                    {
                        await settings.ShotOpenAsync(form);
                        await Shot($"9-settings-{form}", 4);
                        if (form == "menu") CheckPicker("播放缓冲上限", "256 MB");
                        if (form == "order") CheckPicker("资源排序", "指定服务器优先");
                        settings.Dismiss();
                    }
                    AppWindow.Resize(new Windows.Graphics.SizeInt32(800, 700));
                    await Task.Delay(500);
                    await settings.ShotOpenAsync("order");
                    await Shot("9-settings-order-narrow", 1);
                    CheckPicker("资源排序", "指定服务器优先");
                    settings.Dismiss();
                    AppWindow.Resize(normal);
                    await Task.Delay(500);
                }
                if (testInput) await VerifyWallLifetime(Note);
                Note("done");
            }
            catch (Exception e)
            {
                Note($"failed: {e.GetType().Name} 0x{e.HResult:X8}: {EngineTrialSession.Describe(e)}");
                Note(new System.Diagnostics.StackTrace(e, false).ToString());
                await Shot("failed", 1);
            }
            finally
            {
                Close();
            }

            async Task Shot(string name, int settleSeconds, UIElement? what = null)
            {
                await Task.Delay(TimeSpan.FromSeconds(settleSeconds));
                var capture = new RenderTargetBitmap();
                await capture.RenderAsync(what ?? _root);
                var pixels = (await capture.GetPixelsAsync()).ToArray();
                using var stream = File.Create(Path.Combine(dir, name + ".png")).AsRandomAccessStream();
                var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream);
                encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied,
                    (uint)capture.PixelWidth, (uint)capture.PixelHeight, 96, 96, pixels);
                await encoder.FlushAsync();
                Note($"{name}: {capture.PixelWidth}x{capture.PixelHeight}");
            }
        }
    }

    // Exercise physical mouse input over a card, including release on the same card.
    private async Task VerifyRowInput(EngineRowsPage owner, ScrollViewer page, ScrollViewer row, Action<string> note)
    {
        RateSmokeInput.RequireHostedProcess();
        SetForegroundWindow(WinRT.Interop.WindowNative.GetWindowHandle(this));
        var top = row.TransformToVisual(page).TransformPoint(default).Y + page.VerticalOffset;
        page.ChangeView(null, Math.Max(0, top - 220), null, true);
        row.ChangeView(0, null, null, true);
        await Task.Delay(500);

        void Move(double x) => MoveFixtureHomePointer(row.TransformToVisual(_root).TransformPoint(new Windows.Foundation.Point(x, 112)));
        static FixtureHomeInput ButtonInput(uint flags) =>
            new() { Value = new FixtureHomeInputValue { Mouse = new FixtureHomeMouse { Flags = flags } } };
        var before = page.VerticalOffset;
        Move(202);
        await Task.Delay(160);
        var release = ButtonInput(4);
        SendOwnedHomeInput([ButtonInput(2)], [release]);
        try
        {
            await Task.Delay(100);
            Move(168);
            await Task.Delay(100);
            Move(68);
            await Task.Delay(150);
        }
        finally { SendOwnedHomeInput([release], []); }
        await Task.Delay(400);
        note($"drag row=0->{row.HorizontalOffset:F1} page={before:F1}->{page.VerticalOffset:F1}");
        if (row.HorizontalOffset < 100 || Math.Abs(page.VerticalOffset - before) > .5 || TopRows != owner || _mpvPage != null)
            throw new InvalidOperationException("Mouse drag scrolled the page, opened a card or did not move the row");
        row.ChangeView(0, null, null, true);
        await Task.Delay(300);

        async Task Wheel(int delta, bool shift = false, bool horizontal = false, bool expectRow = false)
        {
            var x = row.HorizontalOffset;
            var y = page.VerticalOffset;
            Move(148);
            await Task.Delay(120);
            var wheel = new FixtureHomeInput { Value = new FixtureHomeInputValue { Mouse = new FixtureHomeMouse
            {
                Data = unchecked((uint)delta), Flags = horizontal ? 0x1000u : 0x800u,
            } } };
            var up = FixtureKey(Windows.System.VirtualKey.Shift, 2);
            if (shift) SendOwnedHomeInput([FixtureKey(Windows.System.VirtualKey.Shift, 0)], [up]);
            try
            {
                SendOwnedHomeInput([wheel], []);
                await Task.Delay(650);
            }
            finally { if (shift) SendOwnedHomeInput([up], []); }
            var dx = row.HorizontalOffset - x;
            var dy = page.VerticalOffset - y;
            note($"wheel delta={delta} shift={shift} horizontal={horizontal} row={x:F1}->{row.HorizontalOffset:F1} page={y:F1}->{page.VerticalOffset:F1}");
            if (expectRow ? dx <= 0 || Math.Abs(dy) > .5 : dy * delta >= 0 || Math.Abs(dx) > .5)
                throw new InvalidOperationException($"Wrong wheel axis, expected {(expectRow ? "row" : "page")}");
        }

        await Wheel(-120);
        await Wheel(120);
        await Wheel(-120, shift: true, expectRow: true);
        await Wheel(120, horizontal: true, expectRow: true);
        row.ChangeView(row.ScrollableWidth, null, null, true);
        await Task.Delay(300);
        await Wheel(-120, shift: true);
    }
}
#endif
