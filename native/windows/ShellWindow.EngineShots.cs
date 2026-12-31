#if VIORA_ENGINE && DEBUG
using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using uniffi.viora_engine;
using Viora.WinUI.EngineTrial;
using Windows.Graphics.Imaging;
using Windows.System;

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

    private async Task VerifyWallLifetime(Action<string> note, string backdrop)
    {
        // A real hover is remembered as the entry cell. Keep the pointer in the
        // empty gutter, away from the wall, for this keyboard-only sequence.
        RateSmokeInput.RequireHostedProcess();
        MoveFixtureHomePointer(new Windows.Foundation.Point(84, 44));
        var pages = new System.Collections.Generic.List<WeakReference>();
        for (var round = 1; round <= 6; round++)
        {
            SelectPage(ShellPage.Library);
            await Task.Delay(200);
            var grid = new ShotWall();
            pages.Add(new WeakReference(grid));
            Go(grid, deeper: true);
            for (var wait = 0; wait < 30 && (!grid.IsLoaded || grid.Built < 2 || CardPicture.Decoded < 1); wait++)
                await Task.Delay(100);
            var decoded = CardPicture.Decoded;
            string FocusedCard() => FocusManager.GetFocusedElement(_root.XamlRoot) is Button b ? AutomationProperties.GetName(b) : "(none)";
            if (!grid.FocusFirst(FocusState.Keyboard) || FocusedCard() != "Test 0")
                throw new InvalidOperationException($"Grid entry failed in round {round}, focus={FocusedCard()}");
            if (!grid.Navigate(Windows.System.VirtualKey.Right) || FocusedCard() != "Test 1")
                throw new InvalidOperationException($"Grid Right failed in round {round}, focus={FocusedCard()}");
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
        // Hold Settings still while sampling; no forced collection during the burst.
        using var current = System.Diagnostics.Process.GetCurrentProcess();
        var before = current.HandleCount;
        var gen2 = GC.CollectionCount(2);
        for (int i = 0; i < 32; i++) AppLog.Sample("idle_probe");
        current.Refresh();
        note($"idle samples=32 handlesBefore={before} handlesAfter={current.HandleCount} gen2Delta={GC.CollectionCount(2) - gen2}");

        // Exercise real XAML transitions and late image replies independently of
        // the demo library. Hiding Home keeps its position but releases both layers.
        backdrop = Path.GetFullPath(backdrop);
        if (!File.Exists(backdrop)) throw new FileNotFoundException("Missing Home screenshot for artwork test");
        var home = new EngineHomeSurface([], "resume") { IsHitTestVisible = false };
        _root.Children.Add(home);
        try
        {
            var logo = new MediaArt(Path.Combine(AppContext.BaseDirectory, "Assets", "Images", "app_icon.png"), 220);
            for (var wait = 0; wait < 30 && !home.IsLoaded; wait++) await Task.Delay(100);
            if (!home.IsLoaded) throw new InvalidOperationException("Home fixture was not loaded");
            using (var sample = await new MediaArt(backdrop, 960).Decode())
                if (sample is not { PixelWidth: > 0 and <= 960, PixelHeight: > 0 and <= 1920 })
                    throw new InvalidOperationException("The Home screenshot exceeded its decode budget");
            using (var sample = await logo.Decode())
                if (sample is not { PixelWidth: > 0 and <= 220, PixelHeight: > 0 and <= 440 })
                    throw new InvalidOperationException("The Home logo exceeded its decode budget");
            int warmHandles = 0;
            long warmPrivate = 0;
            for (var i = 0; i < 6; i++)
            {
                home.Visibility = Visibility.Visible;
                // Reuse the full-size walkthrough screenshot as input. Vary
                // width to exercise the real decoder and overlapping fades.
                for (var j = 0; j < 12; j++)
                {
                    var image = new MediaArt(backdrop, 960 - j);
                    home.Features([new HomeFeature($"hero-{i}-{j}", "Hero", "test", "test", () => { })
                    {
                        Backdrop = () => Task.FromResult<MediaArt?>(image),
                        Logo = async () => await logo.Decode(),
                    }]);
                    await Task.Delay(320);
                }
                for (var n = 0; n < 60 && (MediaArt.BackdropBytes == 0 || MediaArt.HomeLogoBytes == 0); n++)
                    await Task.Delay(50);
                note($"hero attach={i + 1} loaded={home.IsLoaded} backdropBytes={MediaArt.BackdropBytes} homeLogoBytes={MediaArt.HomeLogoBytes} decodedTotal={MediaArt.DecodedBytesTotal} {home.Describe}");
                if (MediaArt.BackdropBytes <= 0 || MediaArt.HomeLogoBytes <= 0)
                    throw new InvalidOperationException("Home artwork was never attached");
                home.Visibility = Visibility.Collapsed;
                await Task.Delay(400);
                AppLog.Sample("hero_release");
                current.Refresh();
                note($"hero release={i + 1} backdropBytes={MediaArt.BackdropBytes} homeLogoBytes={MediaArt.HomeLogoBytes} decodedTotal={MediaArt.DecodedBytesTotal} private={current.PrivateMemorySize64} managed={GC.GetTotalMemory(false)} gen2={GC.CollectionCount(2)} handles={current.HandleCount}");
                if (MediaArt.BackdropBytes != 0 || MediaArt.HomeLogoBytes != 0)
                    throw new InvalidOperationException("Collapsed Home still holds artwork");
                // Slot counts also reached zero with the old decoder. Check the process
                // after warm-up, without forcing collections between rounds.
                if (i == 0) (warmHandles, warmPrivate) = (current.HandleCount, current.PrivateMemorySize64);
                if (i == 5)
                {
                    var handles = current.HandleCount - warmHandles;
                    var bytes = current.PrivateMemorySize64 - warmPrivate;
                    note($"hero growth handles={handles} private={bytes}");
                    if (handles > 128 || bytes > 48L * 1024 * 1024)
                        throw new InvalidOperationException($"Home churn retained {handles} handles and {bytes} private bytes");
                }
            }
        }
        finally { _root.Children.Remove(home); }
    }

    // Four hours of synthetic timeline addresses, real WinUI decoder and surfaces.
    private sealed class ShotPreviews(byte[] sheet) : IPreviews
    {
        public int Reads, Busy, Peak;
        public uint Last;
        public PreviewCell Cell(long positionMs) => new((uint)Math.Clamp(positionMs / 10000, 0, 1439), 0, 0, 0, 0);
        public async Task<byte[]> Sheet(uint id)
        {
            Reads++;
            Last = id;
            Peak = Math.Max(Peak, ++Busy);
            await Task.Delay(id % 2 == 0 ? 20 : 5);
            Busy--;
            return sheet;
        }
    }

    private async Task VerifyPreviewLifetime(Action<string> note)
    {
        var fixture = new ShotPreviews(await File.ReadAllBytesAsync(Path.Combine(AppContext.BaseDirectory, "Assets", "Images", "app_icon.png")));
        using var source = new Mpv.PlayerPreview(fixture);
        var thumb = new Mpv.PreviewThumb(240) { Source = source };
        var keys = new Mpv.PreviewThumb(240) { Source = source };
        _root.Children.Add(thumb);
        _root.Children.Add(keys);
        void Sample(string stage)
        {
            using var process = System.Diagnostics.Process.GetCurrentProcess();
            note($"seek previews: {stage} pixels={source.Pixels} reads={fixture.Reads} peakReads={fixture.Peak} handles={process.HandleCount} private={process.PrivateMemorySize64}");
        }
        async Task Wait(Func<bool> condition)
        {
            for (int i = 0; i < 100 && !condition(); i++) await Task.Delay(25);
            if (!condition()) throw new InvalidOperationException($"Preview state timed out, pixels={source.Pixels}, last={fixture.Last}");
        }
        try
        {
            Sample("before");
            thumb.Show(0);
            keys.Show(0);
            await Wait(() => keys.Visibility == Visibility.Visible && thumb.Visibility == Visibility.Visible);
            var single = source.Pixels;
            keys.Hide();
            if (single == 0 || source.Pixels != single || fixture.Reads != 1) throw new InvalidOperationException("Shared sheet released too early");
            for (int round = 0; round < 4; round++)
            {
                for (int i = 0; i < 1440; i++)
                {
                    thumb.Show((round % 2 == 0 ? i : 1439 - i) * 10);
                    if (i % 64 == 0) await Task.Delay(15);
                    if (source.Pixels > Mpv.PlayerPreview.MaxPixels) throw new InvalidOperationException("Seek surface budget exceeded");
                }
                await Wait(() => thumb.Visibility == Visibility.Visible && source.Idle);
                Sample($"round={round + 1}");
            }
            if (fixture.Peak > 2 || fixture.Reads >= 1000) throw new InvalidOperationException("Excessive requests during rapid drag");
            thumb.Show(300);
            await Wait(() => source.Idle && fixture.Last == 31 && source.Pixels == single * 2 && thumb.Visibility == Visibility.Visible);
            thumb.Show(280);
            await Wait(() => source.Idle && fixture.Last == 27 && source.Pixels == single * 2 && thumb.Visibility == Visibility.Visible);
            // Force contention with a current frame and cancel while the neighbour is still loading.
            source.Budget = single;
            thumb.Show(500);
            await Wait(() => source.Idle && fixture.Last == 51 && thumb.Visibility == Visibility.Visible);
            if (source.Pixels > single) throw new InvalidOperationException("Neighbour displaced current frame");
            thumb.Show(640);
            var start = Environment.TickCount64;
            source.Clear();
            await Wait(() => source.Idle && source.Pixels == 0);
            if (thumb.Visibility == Visibility.Visible) throw new InvalidOperationException("Stale seek image appeared after release");
            Sample($"releasedMs={Environment.TickCount64 - start}");

            // Hold A after it has reserved the entire budget. The pointer stops
            // on B before A finishes, so there will be no new Show to retry B.
            var decode = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            source.BeforeDecode = id => id == 72 ? decode.Task : Task.CompletedTask;
            int reads;
            try
            {
                thumb.Show(720);
                await Wait(() => source.Pixels == single);
                thumb.Show(730);
                await Wait(() => source.WaitingForPixels(73));
                reads = fixture.Reads;
                for (var i = 0; i < 100; i++) thumb.Show(730);
                await Task.Delay(100);
                if (fixture.Reads != reads || source.Pixels != single || thumb.Visibility == Visibility.Visible)
                    throw new InvalidOperationException("Blocked target exceeded the budget or retried before release");
            }
            finally { source.BeforeDecode = null; decode.TrySetResult(); }
            await Wait(() => source.Idle && fixture.Last == 73 && thumb.Visibility == Visibility.Visible);
            if (fixture.Reads != reads + 1 || source.Pixels != single)
                throw new InvalidOperationException("A stale decode must wake the latest target exactly once");

            // A visible keyboard thumb may also be waiting on the pointer's sheet.
            keys.Show(740);
            await Wait(() => source.WaitingForPixels(74));
            thumb.Hide();
            await Wait(() => source.Idle && keys.Visibility == Visibility.Visible && source.Pixels == single);
            keys.Hide();
            if (source.Pixels != 0) throw new InvalidOperationException("Deferred sheet retained after last owner hid");
            source.Budget = single - 1;
            reads = fixture.Reads;
            thumb.Show(750);
            await Wait(() => source.Idle);
            if (fixture.Reads != reads + 1 || source.Pixels != 0 || thumb.Visibility == Visibility.Visible)
                throw new InvalidOperationException("A permanently oversized sheet must stop after one read");
            Sample("contention released");
        }
        finally
        {
            keys.Source = thumb.Source = null;
            _root.Children.Remove(thumb);
            _root.Children.Remove(keys);
        }
    }

    private async Task CheckPlayerKeys(Mpv.MpvPlayerPage player, Func<Task> capture)
    {
        async Task Key(VirtualKey key)
        {
            SendOwnedHomeInput([FixtureKey(key, 0), FixtureKey(key, 2)], [FixtureKey(key, 2)]);
            await Task.Delay(200);
        }
        IRangeValueProvider Range(string name)
        {
            if (FocusManager.GetFocusedElement(_root.XamlRoot) is not FrameworkElement bar ||
                FrameworkElementAutomationPeer.CreatePeerForElement(bar) is not { } peer ||
                !peer.GetName().Contains(name, StringComparison.Ordinal) ||
                peer.GetPattern(PatternInterface.RangeValue) is not IRangeValueProvider range ||
                range.IsReadOnly || range.Maximum <= 0 || range.Value < 0 || range.Value > range.Maximum)
                throw new InvalidOperationException($"Missing accessible player range for {name}");
            return range;
        }
        player.Focus(FocusState.Programmatic);
        await Key(VirtualKey.F6);
        _ = Range("播放进度");
        await Key(VirtualKey.F6);
        var volume = Range("音量");
        var original = volume.Value;
        var target = original < 50 ? 55 : 45;
        volume.SetValue(target);
        if (volume.Value != target) throw new InvalidOperationException("Volume range ignored SetValue");
        volume.SetValue(original);
        await Key(VirtualKey.Escape);
        if (!ReferenceEquals(FocusManager.GetFocusedElement(_root.XamlRoot), player))
            throw new InvalidOperationException("Esc failed to return focus from volume");
        var slash = (VirtualKey)0xBF;
        SendOwnedHomeInput([FixtureKey(VirtualKey.Shift, 0), FixtureKey(slash, 0), FixtureKey(slash, 2), FixtureKey(VirtualKey.Shift, 2)],
            [FixtureKey(slash, 2), FixtureKey(VirtualKey.Shift, 2)]);
        for (int i = 0; i < 40 && FocusManager.GetFocusedElement(_root.XamlRoot) is not TextBox; i++) await Task.Delay(50);
        if (!player.Editing || FocusManager.GetFocusedElement(_root.XamlRoot) is not TextBox input)
            throw new InvalidOperationException("Shift+/ did not open shortcut settings");
        input.SelectAll();
        var paused = player.ShotPaused;
        await Key(VirtualKey.K);
        if (!input.Text.Equals("K", StringComparison.OrdinalIgnoreCase) || player.ShotPaused != paused)
            throw new InvalidOperationException("Typing in shortcut settings triggered playback");
        await capture();
        await Key(VirtualKey.Escape);
        for (int i = 0; i < 40 && player.Editing; i++) await Task.Delay(50);
        if (player.Editing) throw new InvalidOperationException("Cannot leave shortcut settings by keyboard");
    }

    private sealed partial class CalendarPage
    {
        // An empty demo account must still exercise the cards and confirmation UI.
        // The two sources are local fixtures and the dialog is always dismissed.
        internal void ShotEpisodes()
        {
            var today = DateOnly.FromDateTime(DateTime.Today);
            TrackedSeries Show(string id, string label) => new(id, label, "fixture", "show", "日历测试剧", null, [], true);
            var a = Show("fixture-A", "媒体库 A");
            var b = Show("fixture-B", "媒体库 B");
            var rows = Enumerable.Range(1, 4).Select(i =>
            {
                var item = new MediaItem($"episode-{i}", $"第 {i} 集", null, ItemKind.Episode, null, [], null,
                    null, null, null, null, null, null, null, null, null, null, a.Id, a.Name, null, 1, i, null);
                CalendarCopy first = new(a, item, today);
                CalendarCopy[] copies = i == 1 ? [first, new(b, item, today)] : [first];
                return new CalendarEpisode(a, 1, i, item.Name, today.AddDays(i - 4), copies, true, false);
            }).ToArray();
            _calendar = new(rows, 1, 0);
            _note.Text = "1 部剧集 · 模拟数据";
            Draw();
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
                    var add = Find<Button>(cards, b => AutomationProperties.GetName(b) == "添加服务器");
                    var probe = Find<Button>(cards, b => AutomationProperties.GetName(b) is "测速全部" or "测速中…");
                    if (add is null || probe is null || add.ActualWidth <= 0 || Math.Abs(add.ActualWidth - probe.ActualWidth) > 1 ||
                        Math.Abs(add.ActualHeight - probe.ActualHeight) > 1)
                        throw new InvalidOperationException("Library action buttons have different sizes");
                    Note($"library actions: {add.ActualWidth:F1} × {add.ActualHeight:F1}");
                    cards.ShotMenu();
                    await Shot("2b-library-menu", 2);
                    cards.Dismiss();
                    cards.ShotAsk();
                    await Shot("2c-library-remove", 2);
                    cards.Dismiss();
                    if (testInput)
                    {
                        var prior = AppWindow.Size;
                        AppWindow.Resize(new Windows.Graphics.SizeInt32(700, 410));
                        await Task.Delay(500);
                        cards.ShotAsk(string.Concat(Enumerable.Repeat("超长名称", 120)));
                        await Shot("2c-confirm-long", 1);
                        cards.Dismiss();
                        AppWindow.Resize(prior);
                        await Task.Delay(500);
                    }
                    ShowRemoved("测试一");
                    var oldNotice = _homeNotice!;
                    await Task.Delay(1350);
                    ShowRemoved("测试二");
                    var latestNotice = _homeNotice!;
                    if (_root.Children.Contains(oldNotice) || latestNotice.Tag is not "已删除「测试二」")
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
                    var libraryNav = _nav.First(n => n.Page == ShellPage.Library).Button;
                    var selectedEdge = libraryNav.TransformToVisual(viewport).TransformPoint(new Windows.Foundation.Point(libraryNav.ActualWidth, 0)).X;
                    Note($"rail: right edge {edge:F1} of {viewport.ActualWidth:F1} selected={selectedEdge:F1}");
                    if (Math.Abs(selectedEdge - edge) > 1) throw new InvalidOperationException("Rail focus changes background width");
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
                    if (testInput && _enginePage is WallPage wall &&
                        Find<TextBlock>(wall, t => t.Text == library.Name) is { } title)
                    {
                        var prior = AppWindow.Size;
                        AppWindow.Resize(new Windows.Graphics.SizeInt32(600, 530));
                        title.Text = string.Concat(Enumerable.Repeat("带有很长名称的媒体库", 6));
                        await Shot("4-library-narrow", 1);
                        title.Text = library.Name;
                        AppWindow.Resize(prior);
                        await Task.Delay(500);
                    }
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
                        await ShotDownloadDialogs(item);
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
                                if (testInput)
                                {
                                    await CheckPlayerKeys(mpv, () => Shot("5b-player-shortcuts", 1, includePopup: true));
                                    Note("player keyboard: accessible ranges, shortcut help and typing passed");
                                }
                                foreach (var view in new[] { "more", "picture", "subtitles", "audio", "danmaku", "sources", "info", "seek", "slider", "subtitle-position",
                                    "more>音轨", "more>字幕", "more>弹幕", "more>倍速", "more>倍速>1.5x", "more>画面比例", "more>定位与复看" })
                                {
                                    mpv.ShotOpen(view);
                                    await Shot($"5b-player-{view.Replace('>', '-')}", 2, mpv);
                                }
                                // The real picture under an open popup: the renderer frosts it (XAML shots show the video black).
                                mpv.ShotOpen("slider-done");
                                mpv.ShotOpen("subtitles");
                                await Task.Delay(800);
                                await mpv.ShotProbe(Path.Combine(dir, "5c-mpv-frame-frosted.bmp"));
                                mpv.ShotOpen("slider-done");
                                var probe = await mpv.ShotProbe(Path.Combine(dir, "5c-mpv-frame.bmp"));
                                Note($"mpv picture: {(probe is { } p ? $"top 0x{p.Top:X8} bottom 0x{p.Bottom:X8}" : "none")}");
                                var prior = AppWindow.Size;
                                if (testInput)
                                {
                                    AppWindow.Resize(new Windows.Graphics.SizeInt32(800, 420));
                                    await Task.Delay(500);
                                    mpv.ShotOpen("subtitles");
                                    await Shot("5b-player-narrow-subtitles", 1, mpv);
                                    mpv.ShotOpen("sources");
                                    await Shot("5b-player-narrow-sources", 1, mpv);
                                    mpv.ShotOpen("info");
                                    await Shot("5b-player-narrow-info", 1, mpv);
                                }
                                mpv.ShotOpen("small");
                                await Shot("5b-player-small", 2, mpv);
                                Note($"small window: {AppWindow.Size.Width}x{AppWindow.Size.Height}");
                                mpv.ShotOpen("small-done");
                                if (testInput) { AppWindow.Resize(prior); await Task.Delay(500); }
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
                await VerifyCalendar("6b-calendar-week");
                SelectPage(ShellPage.Favorites);
                await Shot("7-favorites", 6);
                await VerifyCalendar("7b-calendar-pending");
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
                    if (Find<Button>(search, b => AutomationProperties.GetName(b) == "清除当前范围的最近搜索") is null)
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
                        if (i == SettingsPage.Network)
                        {
                            // Unlike a XAML bitmap, the native popup capture can only see the
                            // part of a window on the desktop. Keep the whole client on screen.
                            var original = new Windows.Graphics.RectInt32(AppWindow.Position.X, AppWindow.Position.Y, AppWindow.Size.Width, AppWindow.Size.Height);
                            if (testInput && Microsoft.UI.Windowing.DisplayArea.GetFromWindowId(AppWindow.Id, Microsoft.UI.Windowing.DisplayAreaFallback.Nearest) is { } display)
                            {
                                var work = display.WorkArea;
                                AppWindow.MoveAndResize(new Windows.Graphics.RectInt32(work.X, work.Y, Math.Min(original.Width, work.Width), Math.Min(original.Height, work.Height)));
                                await Task.Delay(500);
                            }
                            var proxy = Find<Button>(settings, b => AutomationProperties.GetName(b)?.StartsWith("跟随 Windows 系统代理，", StringComparison.Ordinal) == true)
                                ?? throw new InvalidOperationException("Missing system proxy switch");
                            // BringIntoView may decide the switch is visible already. Position the
                            // services below it in the viewport as well, without moving keyboard focus.
                            for (var at = VisualTreeHelper.GetParent(proxy); at is not null; at = VisualTreeHelper.GetParent(at))
                                if (at is ScrollViewer panel)
                                {
                                    var top = panel.VerticalOffset + proxy.TransformToVisual(panel).TransformPoint(default).Y;
                                    panel.ChangeView(null, top - 64, null, true);
                                    break;
                                }
                            await Shot("9-settings-services", 1);
                            if (testInput)
                            {
                                var mark = Find<Border>(proxy, b => AutomationProperties.GetName(b) == "说明");
                                if (mark is null || ToolTipService.GetToolTip(mark) is not ToolTip { Content: TextBlock words } tip)
                                    throw new InvalidOperationException("Missing system proxy help");
                                RateSmokeInput.RequireHostedProcess();
                                MoveFixtureHomePointer(mark.TransformToVisual(_root).TransformPoint(new Windows.Foundation.Point(mark.ActualWidth / 2, mark.ActualHeight / 2)));
                                for (var wait = 0; wait < 60 && (!tip.IsOpen || tip.ActualWidth < 1); wait++) await Task.Delay(50);
                                Note($"settings help: open={tip.IsOpen} width={tip.ActualWidth:F1} height={tip.ActualHeight:F1} font={words.FontSize:F1}");
                                if (!tip.IsOpen || tip.ActualWidth is < 1 or > 305 || words.FontSize != 13 || words.IsTextTrimmed)
                                    throw new InvalidOperationException("Proxy help did not open or fit");
                                await Task.Delay(200); // let the native popup finish fading in
                                if (!tip.IsOpen) throw new InvalidOperationException("Proxy help dismissed too early");
                                await Shot("9-settings-help", 0, includePopup: true);
                                MoveFixtureHomePointer(new Windows.Foundation.Point(84, 44));
                                AppWindow.MoveAndResize(original);
                                await Task.Delay(500);
                            }
                        }
                    }
                    // Drive real progress controls without launching an installer. A progress
                    // tick must not unload the logo, replace the button, or steal focus.
                    if (testInput)
                    {
                        var logo = Find<Image>(settings, i => i.Source is BitmapImage b && b.UriSource?.ToString().EndsWith("tmdb_logo.png", StringComparison.OrdinalIgnoreCase) == true)
                            ?? throw new InvalidOperationException("Missing TMDB credit");
                        var source = logo.Source;
                        var check = Find<Button>(settings, b => AutomationProperties.GetName(b) == "检查更新")
                            ?? throw new InvalidOperationException("Missing update action");
                        var unloaded = 0;
                        void UnloadedLogo(object sender, RoutedEventArgs args) => unloaded++;
                        logo.Unloaded += UnloadedLogo;
                        var info = new UpdateInfo(new AppVersion(1, 0, 0, 0, null), "test", false, "", "", null, null, null, false);
                        try
                        {
                            var active = _installer = new InstallerDownload(info);
                            PaintDownload();
                            var bar = Find<ProgressBar>(settings, b => AutomationProperties.GetName(b) == "更新下载进度")
                                ?? throw new InvalidOperationException("Missing update progress bar");
                            if (!bar.IsIndeterminate) throw new InvalidOperationException("Unknown download length shown as zero");
                            for (var i = 1; i <= 86; i++) ReportDownload(active, i * 1048576L, 100 * 1048576L);
                            ReportDownload(active, 1, 100);
                            await Shot("9-settings-progress", 1);
                            if (bar.Value != 86 || bar.IsIndeterminate || !bar.IsLoaded || unloaded != 0 || !ReferenceEquals(source, logo.Source)
                                || !check.IsLoaded || AutomationProperties.GetName(check) != "查看进度")
                                throw new InvalidOperationException("Update progress regressed or rebuilt About");
                            _installer = null;
                            PaintDownload();
                            ReportDownload(active, 100, 100);
                            if (bar.Visibility != Visibility.Collapsed) throw new InvalidOperationException("Late update callback restored progress");
                        }
                        finally
                        {
                            logo.Unloaded -= UnloadedLogo;
                            _installer = null;
                            PaintDownload();
                        }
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
                    if (testInput)
                    {
                        AppWindow.Resize(new Windows.Graphics.SizeInt32(620, 520));
                        await Task.Delay(500);
                        foreach (var form in new[] { "receive", "webdav", "send" })
                        {
                            await settings.ShotOpenAsync(form);
                            await Shot($"9-settings-{form}-compact", 1);
                            if (!settings.HasDialog || _rail.Visibility != Visibility.Collapsed || _top.Visibility != Visibility.Collapsed)
                                throw new InvalidOperationException($"Shell overlaps compact {form} dialog");
                            settings.Dismiss();
                            if (_rail.Visibility != Visibility.Visible || _top.Visibility != Visibility.Visible)
                                throw new InvalidOperationException($"Shell missing after compact {form} dialog");
                        }
                    }
                    AppWindow.Resize(normal);
                    await Task.Delay(500);
                }
                if (testInput)
                {
                    await VerifyWallLifetime(Note, Path.Combine(dir, "1-home.png"));
                    await VerifyPreviewLifetime(Note);
                    await VerifyRowNavigation();
                    await VerifyHomeHover();
                }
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

            // The demo server has no external subtitles or danmaku, so the dialogs get local rows. Nothing is downloaded.
            async Task ShotDownloadDialogs(MediaItem item)
            {
                var (one, _) = EngineDetail.DownloadDialog(_root.XamlRoot, ["简体中文 · srt", "English · ass"], danmaku: true);
                await ShotDialog(one, "5a-download-version");
                var rows = Enumerable.Range(1, 48).Select(i => new EpisodeDownload(
                    item with { Id = $"episode-{i}", Name = $"第 {i} 集", Kind = ItemKind.Episode, SeasonNumber = 1, EpisodeNumber = i }, null, i < 3 ? DownloadState.Done : null)).ToArray();
                var (season, _) = EngineDetail.SeasonDialog(_root.XamlRoot, new(rows, 1L << 40), 1);
                await ShotDialog(season, "5a-download-season");
            }

            async Task ShotDialog(ContentDialog dialog, string name)
            {
                var answer = dialog.ShowAsync();
                await Shot(name, 1, includePopup: true);
                dialog.Hide();
                await answer;
            }

            async Task VerifyCalendar(string name)
            {
                var collection = _enginePage as CollectionPage ?? throw new InvalidOperationException("Collection not mounted");
                Invoke(Find<Button>(collection, b => AutomationProperties.GetName(b) == "追更日历")
                    ?? throw new InvalidOperationException("Missing calendar entry"));
                for (var i = 0; i < 50 && _enginePage is not CalendarPage; i++) await Task.Delay(50);
                var calendar = _enginePage as CalendarPage ?? throw new InvalidOperationException("Calendar not mounted");
                CheckCaption(true);
                Button? ActionButton(string label) => Find<Button>(calendar, b => AutomationProperties.GetName(b) == label && b.IsLoaded);
                for (var i = 0; i < 80 && ActionButton("本周入库") is null; i++) await Task.Delay(50);
                if (ActionButton("本周入库") is null || ActionButton("批量已看") is null ||
                    ActionButton("更新剧集")?.IsEnabled != true) throw new InvalidOperationException("Calendar did not load local records");
                if (collection is FavoritesPage)
                {
                    Invoke(ActionButton("全部待看") ?? throw new InvalidOperationException("Missing pending episodes filter"));
                    calendar.ShotEpisodes();
                    if (ActionButton("批量已看")?.IsEnabled != true) throw new InvalidOperationException("No pending calendar marks");
                }
                await Shot(name, 1);
                if (collection is FavoritesPage && ActionButton("批量已看") is { IsEnabled: true } mark)
                {
                    Invoke(mark);
                    for (var i = 0; i < 40 && !calendar.HasDialog; i++) await Task.Delay(50);
                    if (!calendar.HasDialog) throw new InvalidOperationException("Calendar batch has no confirmation");
                    await Shot("7c-calendar-confirm", 1, includePopup: true);
                    calendar.Dismiss();
                }
                NavigateBack(false);
                if (!ReferenceEquals(_enginePage, collection)) throw new InvalidOperationException("Calendar lost collection on Back");
                CheckCaption(false);
            }

            async Task VerifyRowNavigation()
            {
                var ids = Enumerable.Range(1, 12).Select(i => $"shelf{i}").ToArray();
                var page = new EngineHomeSurface(ids, "resume") { PendingAnchor = (ids[8], 0) };
                var first = 0;
                var restored = 0;
                foreach (var id in ids) page.Waiting(id, id, MediaCardShape.Poster);
                page.WhenNear(ids[0], () => first++);
                page.WhenNear(ids[8], () => restored++);
                _root.Children.Add(page);
                try
                {
                    for (int i = 0; i < 30 && restored == 0; i++) await Task.Delay(100);
                    if (first != 0 || restored != 1) throw new InvalidOperationException($"Home restore requests: first={first}, target={restored}");
                    var cards = new MediaRow("复测", MediaCardShape.Poster, [new MediaCard("a", "原卡片", () => { })]);
                    page.Row(ids[8], cards, () => { });
                    page.UpdateLayout();
                    var card = Find<Button>(page, b => AutomationProperties.GetName(b) == "原卡片");
                    if (card?.Focus(FocusState.Keyboard) != true || !page.Navigate(Windows.System.VirtualKey.Right) ||
                        FocusManager.GetFocusedElement(_root.XamlRoot) is not Button retry || AutomationProperties.GetName(retry) != "重试未更新的库")
                        throw new InvalidOperationException("Home retry is unreachable by arrow key");
                    page.Row(ids[8], cards);
                    if (!ReferenceEquals(FocusManager.GetFocusedElement(_root.XamlRoot), card))
                        throw new InvalidOperationException("Home retry lost its original card");
                }
                finally { _root.Children.Remove(page); }
                var detail = new EngineDetailSurface("long-season");
                var episodes = Enumerable.Range(1, 1000).Where(i => i != 900)
                    .Select(i => new MediaCard($"1/{i}", $"E{i}", () => { })).ToList();
                detail.Episodes(new MediaRow("第一季", MediaCardShape.Landscape, episodes), show: "1/1", latest: 1000);
                _root.Children.Add(detail);
                try
                {
                    for (int i = 0; i < 30 && !detail.IsLoaded; i++) await Task.Delay(100);
                    var box = Find<TextBox>(detail, t => t.PlaceholderText == "输入集号") ?? throw new InvalidOperationException("Missing jump field");
                    box.Text = "900";
                    Invoke(Find<Button>(detail, b => AutomationProperties.GetName(b) == "定位")!);
                    for (int i = 0; i < 20 && Find<TextBlock>(detail, b => b.Text == "本季没有这一集") is null; i++) await Task.Delay(50);
                    if (Find<TextBlock>(detail, b => b.Text == "本季没有这一集") is null) throw new InvalidOperationException("Missing episode silently skipped");
                    Invoke(Find<Button>(detail, b => AutomationProperties.GetName(b) == "最新可播")!);
                    for (int i = 0; i < 20 && Find<Button>(detail, b => AutomationProperties.GetName(b) == "E1000") is null; i++) await Task.Delay(50);
                    if (FocusManager.GetFocusedElement(_root.XamlRoot) is not Button last || AutomationProperties.GetName(last) != "E1000")
                        throw new InvalidOperationException("Long season jump did not focus the requested episode");
                }
                finally { _root.Children.Remove(detail); }
            }

            async Task VerifyHomeHover()
            {
                RateSmokeInput.RequireHostedProcess();
                // Local files with different decode sizes distinguish a real fallback from
                // keeping the previous recommendation's backdrop under the episode title.
                var recommendation = new MediaArt(Path.Combine(AppContext.BaseDirectory, "Assets", "Images", "app_icon.png"), 128);
                var still = new MediaArt(Path.GetFullPath(Path.Combine(dir, "1-home.png")), 800);
                var preview = new EngineHomeSurface(["resume"], "resume");
                MoveFixtureHomePointer(new Windows.Foundation.Point(84, 44));
                _root.Children.Add(preview);
                try
                {
                    preview.Features([new HomeFeature("default", "今日推荐", "推荐", "电影", () => { })
                    {
                        Backdrop = () => Task.FromResult<MediaArt?>(recommendation),
                    }]);
                    preview.Row("resume", new MediaRow("继续观看", MediaCardShape.Landscape,
                    [
                        new MediaCard("episode", "单集卡片", () => { })
                        {
                            Picture = () => Task.FromResult<MediaArt?>(still),
                            Feature = new HomeFeature("episode", "剧集预览", "继续观看", "单集", () => { })
                            {
                                Backdrop = () => Task.FromResult<MediaArt?>(null),
                            },
                        },
                    ]));
                    async Task WaitFor(string stage, Func<bool> ready, int timeout = 3000)
                    {
                        var elapsed = System.Diagnostics.Stopwatch.StartNew();
                        while (!ready())
                        {
                            if (elapsed.ElapsedMilliseconds > timeout)
                                throw new InvalidOperationException($"Home hover {stage}: {preview.Describe} backdrop={MediaArt.BackdropBytes} card={CardPicture.Bytes}");
                            await Task.Delay(50);
                        }
                    }
                    await WaitFor("load", () => preview.IsLoaded && MediaArt.BackdropBytes > 0 && CardPicture.Decoded > 0);
                    var original = MediaArt.BackdropBytes;
                    var card = Find<Button>(preview, b => AutomationProperties.GetName(b) == "单集卡片")
                        ?? throw new InvalidOperationException("Missing hover test card");
                    var hero = Find<Button>(preview, b => AutomationProperties.GetName(b) == "今日推荐")
                        ?? throw new InvalidOperationException("Missing default hero");
                    var transform = card.TransformToVisual(_root);
                    var center = transform.TransformPoint(new Windows.Foundation.Point(card.ActualWidth / 2, card.ActualHeight / 2));
                    var heading = transform.TransformPoint(new Windows.Foundation.Point(card.ActualWidth / 2, -48));
                    bool ShowingCard() => AutomationProperties.GetName(hero) == "剧集预览" && MediaArt.BackdropBytes > original;
                    MoveFixtureHomePointer(center);
                    await WaitFor("fallback", ShowingCard);
                    await Shot("10-home-hover", 1, preview);
                    MoveFixtureHomePointer(heading);
                    await Task.Delay(650);
                    MoveFixtureHomePointer(center);
                    await Task.Delay(3250);
                    if (!ShowingCard()) throw new InvalidOperationException("Old exit timer cleared the hovered episode");
                    MoveFixtureHomePointer(heading);
                    var away = System.Diagnostics.Stopwatch.StartNew();
                    await Task.Delay(2500);
                    if (!ShowingCard()) throw new InvalidOperationException("Hover preview cleared too early");
                    await WaitFor("restore", () => AutomationProperties.GetName(hero) == "今日推荐", 1200);
                    Note($"hover: returned to recommendation after {away.ElapsedMilliseconds} ms");
                    await WaitFor("restore artwork", () => MediaArt.BackdropBytes == original);
                    await Shot("10b-home-restored", 0, preview);
                    // The same card may still own pointer focus, so no new GotFocus fires.
                    MoveFixtureHomePointer(center);
                    await WaitFor("same-card re-entry", ShowingCard);
                    Note($"hover: fallback and re-entry passed, defaultBytes={original} previewBytes={MediaArt.BackdropBytes}");
                }
                finally { _root.Children.Remove(preview); }
            }

            async Task Shot(string name, int settleSeconds, UIElement? what = null, bool includePopup = false)
            {
                await Task.Delay(TimeSpan.FromSeconds(settleSeconds));
                if (testInput)
                {
                    // Record geometry only. No labels, addresses, PINs or values.
                    var root = what ?? _root;
                    using var trace = File.CreateText(Path.Combine(dir, name + ".tsv"));
                    trace.WriteLine("id\tparent\ttype\tx\ty\twidth\theight\ttrimmed\tscroll");
                    var count = 0;
                    void Inspect(DependencyObject node, int parent, int scroll)
                    {
                        if (node is UIElement element && (element.Visibility != Visibility.Visible || element.Opacity == 0)) return;
                        if (node is FrameworkElement f && f.IsLoaded && f.ActualWidth > 0 && f.ActualHeight > 0 &&
                            f is Button or TextBox or PasswordBox or TextBlock or Viewbox or Image or ScrollViewer or Mpv.PlayerMenu or Mpv.PreviewThumb)
                        {
                            var r = f.TransformToVisual(root).TransformBounds(new Windows.Foundation.Rect(0, 0, f.ActualWidth, f.ActualHeight));
                            trace.WriteLine(FormattableString.Invariant($"{++count}\t{parent}\t{f.GetType().Name}\t{r.X:F1}\t{r.Y:F1}\t{r.Width:F1}\t{r.Height:F1}\t{f is TextBlock { IsTextTrimmed: true }}\t{scroll}"));
                            parent = count;
                            if (f is ScrollViewer) scroll = count;
                        }
                        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++)
                            Inspect(VisualTreeHelper.GetChild(node, i), parent, scroll);
                    }
                    Inspect(root, 0, 0);
                }
                int width, height;
                byte[] pixels;
                if (includePopup) pixels = CaptureTestClient(out width, out height);
                else
                {
                    var capture = new RenderTargetBitmap();
                    await capture.RenderAsync(what ?? _root);
                    width = capture.PixelWidth;
                    height = capture.PixelHeight;
                    pixels = (await capture.GetPixelsAsync()).ToArray();
                }
                if (width < 1 || height < 1 || pixels.Length != checked(width * height * 4))
                    throw new InvalidOperationException($"Empty capture of {name} ({width}x{height})");
                using var stream = File.Create(Path.Combine(dir, name + ".png")).AsRandomAccessStream();
                var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream);
                encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied,
                    (uint)width, (uint)height, 96, 96, pixels);
                await encoder.FlushAsync();
                Note($"{name}: {width}x{height}");
            }
        }
    }

    // ToolTip is composited outside the main XAML tree. RenderTargetBitmap returns
    // zero pixels for it. Only on the hosted Debug runner, copy our foreground
    // client rectangle, as in windows-reference.ps1.
    private byte[] CaptureTestClient(out int width, out int height)
    {
        RateSmokeInput.RequireHostedProcess();
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        var origin = new HomeProbePoint();
        if (hwnd == IntPtr.Zero || HomeProbeForeground() != hwnd || !HomeProbeClientRect(hwnd, out var bounds) ||
            !HomeProbeClientToScreen(hwnd, ref origin) || bounds.Right < 1 || bounds.Bottom < 1)
            throw new InvalidOperationException("Missing foreground test client");
        width = bounds.Right;
        height = bounds.Bottom;
        var pixels = new byte[checked(width * height * 4)];
        var screen = HomeProbeGetDC(IntPtr.Zero);
        if (screen == IntPtr.Zero) throw new InvalidOperationException("Missing test display");
        IntPtr dc = IntPtr.Zero, bitmap = IntPtr.Zero, old = IntPtr.Zero;
        try
        {
            dc = CreateCompatibleDC(screen);
            // Top-down BITMAPINFOHEADER, 1 plane, 32 bits per pixel, BI_RGB.
            int[] header = [40, width, -height, 1 | (32 << 16), 0, 0, 0, 0, 0, 0];
            bitmap = CreateDIBSection(screen, header, 0, out var bits, IntPtr.Zero, 0);
            if (dc == IntPtr.Zero || bitmap == IntPtr.Zero || bits == IntPtr.Zero ||
                (old = SelectObject(dc, bitmap)) == IntPtr.Zero || HomeProbeForeground() != hwnd ||
                !BitBlt(dc, 0, 0, width, height, screen, origin.X, origin.Y, 0x40CC0020) || !GdiFlush() ||
                HomeProbeForeground() != hwnd)
                throw new InvalidOperationException("Failed to capture the test client with its popup");
            Marshal.Copy(bits, pixels, 0, pixels.Length);
            for (var i = 3; i < pixels.Length; i += 4) pixels[i] = 255;
            return pixels;
        }
        finally
        {
            if (old != IntPtr.Zero) SelectObject(dc, old);
            if (bitmap != IntPtr.Zero) DeleteObject(bitmap);
            if (dc != IntPtr.Zero) DeleteDC(dc);
            HomeProbeReleaseDC(IntPtr.Zero, screen);
        }
    }

    [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleDC(IntPtr source);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateDIBSection(IntPtr dc, [In] int[] info, uint usage, out IntPtr bits, IntPtr section, uint offset);
    [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr dc, IntPtr obj);
    [DllImport("gdi32.dll")] private static extern bool BitBlt(IntPtr dst, int x, int y, int width, int height, IntPtr source, int sx, int sy, uint op);
    [DllImport("gdi32.dll")] private static extern bool GdiFlush();
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr obj);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr dc);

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
