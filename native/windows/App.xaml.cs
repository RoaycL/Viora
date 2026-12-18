#if DEBUG
using System;
#endif
using Microsoft.UI.Xaml;

namespace Viora.WinUI;

public partial class App : Application
{
    private Window? _window;

    public App() => InitializeComponent();

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
#if DEBUG
        var arguments = System.Environment.GetCommandLineArgs();
        if (System.Environment.GetEnvironmentVariable("VIORA_DEBUG_DETAIL_LAYOUT") == "1")
        {
            RunLegacyDetailLayoutSmoke();
            return;
        }
        if (HttpsFixtureLaunch.Requested(arguments))
        {
            RunHttpsFixtureWindow(arguments);
            return;
        }
        if (System.Environment.GetEnvironmentVariable("VIORA_DEBUG_AUDIO_SMOKE") == "1")
        {
            RunAudioSmoke();
            return;
        }
        if (System.Environment.GetEnvironmentVariable("VIORA_DEBUG_RATE_SMOKE") == "1")
        {
            RunPlaybackRateSmoke();
            return;
        }
        if (System.Environment.GetEnvironmentVariable("VIORA_DEBUG_SUBTITLE_SMOKE") == "1")
        {
            RunSubtitleSmoke();
            return;
        }
        if (System.Environment.GetEnvironmentVariable("VIORA_DEBUG_DOWNLOADS_SMOKE") == "1")
        {
            RunDownloadsSmoke();
            return;
        }
        var search = System.Environment.GetEnvironmentVariable("VIORA_DEBUG_SEARCH_SMOKE");
        if (search is "1" or "play" || System.Environment.GetEnvironmentVariable("VIORA_DEBUG_CATALOG_SMOKE") == "1")
        {
            RunCatalogSmoke(search);
            return;
        }
#endif
        _window = new ShellWindow();
        _window.Activate();
    }

#if DEBUG

    private async void RunLegacyDetailLayoutSmoke()
    {
        Window? host = null;
        ShellWindow? homeHost = null;
        System.IO.DirectoryInfo? homeProfile = null;
        try
        {
            RateSmokeInput.RequireHostedProcess();
            var info = new Microsoft.UI.Xaml.Controls.StackPanel { Spacing = 10 };
            info.Children.Add(Text("合成片名 · 仅验证布局", 42));
            info.Children.Add(Text("测试影片  ·  2026  ·  2 小时 8 分", 15));
            info.Children.Add(Text("这段简介、色块和标题专为验证窗口排版生成，不来自真实片库。", 16));
            var action = new Microsoft.UI.Xaml.Controls.Button
            {
                Content = "重新搜索", CornerRadius = new CornerRadius(25),
                Height = 48, Padding = new Thickness(20, 0, 20, 0),
                Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(255, 248, 248, 248)),
                Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(255, 15, 15, 15)),
            };
            static Microsoft.UI.Xaml.Controls.TextBlock Text(string value, double size) =>
                new() { Text = value, FontSize = size, TextWrapping = TextWrapping.Wrap };
            var below = new Microsoft.UI.Xaml.Controls.Border
            {
                Height = 820,
                Child = new Microsoft.UI.Xaml.Controls.TextBlock { Text = "演职员 · 合成占位" },
            };
            var layout = new LegacyDetailSurface(null,
                new Microsoft.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(255, 35, 65, 95)),
                info, action, below);
            host = new Window { Title = "Viora · 合成详情布局", Content = layout };
            _window = host;
            host.Activate();
            host.AppWindow.Resize(new Windows.Graphics.SizeInt32(1020, 690));
            var scroll = (Microsoft.UI.Xaml.Controls.ScrollViewer)layout.Children[layout.Children.Count - 1];
            var shade = (Microsoft.UI.Xaml.Controls.Border)layout.Children[layout.Children.Count - 2];
            Windows.Foundation.Point Position(UIElement item) =>
                item.TransformToVisual(layout).TransformPoint(new Windows.Foundation.Point(0, 0));
            await WaitFor(() => layout.XamlRoot is { IsHostVisible: true } &&
                layout.ActualWidth is >= 900 and <= 1100 && info.ActualHeight > 0 &&
                action.ActualHeight > 0 && scroll.ScrollableHeight >= 220);
            var scale = ShellLayout.Scale(layout.ActualWidth);
            var start = Position(action);
            var row = Position(below);
            double gap = start.Y - Position(info).Y - info.ActualHeight;
            if (System.Math.Abs(start.X - 96 * scale) > 2 ||
                System.Math.Abs(gap - 36 * scale) > 2 ||
                System.Math.Abs(row.Y - start.Y - action.ActualHeight - 56 * scale) > 2 ||
                shade.Opacity != 0)
                throw new System.InvalidOperationException("Detail initial inset, action spacing or scroll shading differed.");
            await CaptureAsync(layout, "detail-first.png");
            if (!scroll.ChangeView(null, 200, null, disableAnimation: true))
                throw new System.InvalidOperationException("Detail could not scroll.");
            await WaitFor(() => System.Math.Abs(scroll.VerticalOffset - 200) < 2 && shade.Opacity > 0);
            if (System.Math.Abs(Position(below).Y - (row.Y - 200)) > 3 ||
                System.Math.Abs(shade.Opacity - .5 * System.Math.Min(1, 200 / (500 * scale))) > .02)
                throw new System.InvalidOperationException("Detail row or background did not follow scroll.");
            await CaptureAsync(layout, "detail-scrolled.png");
            System.Console.WriteLine("VIORA_WINUI_LEGACY_DETAIL: actual window insets, spacing and scroll shade passed.");
            // Owned artwork only; two vectors exercise both the poster and wallpaper image paths.
            var teal = await OwnedArtworkAsync("#27534E", "#61B6A4");
            var blue = await OwnedArtworkAsync("#253754", "#879FDE");
            var fallback = new Microsoft.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(255, 40, 50, 65));
            var welcome = new LegacyHomeSpotlight("合成首页 · 海报与背景", "离线生成的图片，仅用于布局测试。", blue, fallback, () => { });
            int invoked = -1;
            LegacyDetailSurface? selectedDetail = null;
            void OpenFixtureDetail(int index)
            {
                if (homeHost is not { } shell) throw new InvalidOperationException("No owned Home window.");
                if (invoked != -1) throw new InvalidOperationException("Duplicate activation of the hosted poster.");
                invoked = index;
                var back = new Microsoft.UI.Xaml.Controls.Button { Content = "返回首页" };
                back.Click += (_, _) => shell.CloseLegacyDetailForHostedSmoke();
                var detail = selectedDetail = new LegacyDetailSurface(index % 2 == 0 ? blue : teal, fallback,
                    Text($"合成影片 {index + 1} · 详情", 40), back,
                    Text("从首页海报进入的合成详情", 17));
                shell.OpenLegacyDetailForHostedSmoke(detail, back);
            }

            var posts = new LegacyHomePoster[8];
            for (int i = 0; i < posts.Length; i++)
            {
                int index = i;
                var tile = new LegacyPoster($"合成影片 {i + 1}", "2026 · 仅测试", i % 2 == 0 ? blue : teal,
                    fallback, 1, () => OpenFixtureDetail(index));
                posts[i] = new LegacyHomePoster(tile, new LegacyHomeSpotlight($"焦点预览 {i + 1}",
                    "仅显示本测试生成的背景图。", i % 2 == 0 ? blue : teal, fallback, () => OpenFixtureDetail(index)));
            }
            var home = new LegacyPopulatedHomeSurface(welcome, [new LegacyHomeRail("正在热映 · 合成", posts)]);
            homeProfile = System.IO.Directory.CreateTempSubdirectory("viora-visual-home-");
            homeHost = new ShellWindow(new SeekPreference(System.IO.Path.Combine(homeProfile.FullName, "seek")),
                new ProviderDraftStore(System.IO.Path.Combine(homeProfile.FullName, "drafts")));
            var homeRoot = homeHost.MountLegacyPopulatedHomeForHostedSmoke(home);
            homeHost.Activate();
            homeHost.AppWindow.Resize(new Windows.Graphics.SizeInt32(1020, 690));
            await WaitFor(() => home.XamlRoot is { IsHostVisible: true } &&
                Card("合成影片 1")?.ActualWidth > 0 && Card("合成影片 8")?.IsLoaded == true);
            var first = Card("合成影片 1")!;
            var last = Card("合成影片 8")!;
            var hs = ShellLayout.Scale(home.XamlRoot.Size.Width);
            if (System.Math.Abs(first.ActualWidth - 220 * hs) > 2 ||
                System.Math.Abs(first.ActualHeight - 330 * hs) > 2)
                throw new InvalidOperationException("The populated Home did not render a 2:3 legacy poster.");
            await CaptureAsync(homeRoot, "populated-home-first.png");
            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(homeHost);
            await WaitFor(() => RateSmokeInput.OwnsForeground(hwnd));
            if (!first.Focus(FocusState.Keyboard))
                throw new InvalidOperationException("The first poster was not keyboard-focusable.");
            await WaitFor(() => ReferenceEquals(Microsoft.UI.Xaml.Input.FocusManager.GetFocusedElement(home.XamlRoot), first));
            for (var i = 2; i <= posts.Length; i++)
            {
                var expectedCard = Card($"合成影片 {i}") ?? throw new InvalidOperationException("Missing owned poster.");
                RateSmokeInput.Press(hwnd, Windows.System.VirtualKey.Right);
                await WaitFor(() => ReferenceEquals(Microsoft.UI.Xaml.Input.FocusManager.GetFocusedElement(home.XamlRoot), expectedCard));
                if (invoked != -1)
                    throw new InvalidOperationException("A routed arrow triggered poster activation.");
            }
            await WaitFor(() => ReferenceEquals(Microsoft.UI.Xaml.Input.FocusManager.GetFocusedElement(home.XamlRoot), last) &&
                Find(home, node => node is Microsoft.UI.Xaml.Controls.TextBlock label && label.Text == "焦点预览 8") is not null &&
                last.TransformToVisual(home).TransformPoint(new Windows.Foundation.Point()).X < home.ActualWidth - 12);
            if (invoked != -1)
                throw new InvalidOperationException("Previewing a poster triggered activation.");
            await CaptureAsync(homeRoot, "populated-home-focused.png");
            var priorX = last.TransformToVisual(home).TransformPoint(new Windows.Foundation.Point()).X;
            RateSmokeInput.Press(hwnd, Windows.System.VirtualKey.Enter);
            await WaitFor(() => invoked == 7 && selectedDetail is { IsLoaded: true, ActualWidth: > 0 } &&
                home.Visibility == Visibility.Collapsed && Find(selectedDetail, node =>
                    node is Microsoft.UI.Xaml.Controls.TextBlock text && text.Text == "合成影片 8 · 详情") is not null);
            await CaptureAsync(homeRoot, "detail-from-populated-home.png");
            RateSmokeInput.Press(hwnd, Windows.System.VirtualKey.Escape);
            await WaitFor(() => home.Visibility == Visibility.Visible && selectedDetail is { IsLoaded: false } &&
                ReferenceEquals(Microsoft.UI.Xaml.Input.FocusManager.GetFocusedElement(home.XamlRoot), last));
            var returnedX = last.TransformToVisual(home).TransformPoint(new Windows.Foundation.Point()).X;
            if (System.Math.Abs(priorX - returnedX) > 3)
                throw new InvalidOperationException("Returning from detail shifted the original visible poster.");
            Console.WriteLine("VIORA_WINUI_HOME_DETAIL_FLOW: real Enter opened the exact title and Escape restored the same visible poster.");
            Console.WriteLine("VIORA_WINUI_POPULATED_HOME: poster geometry, keyboard focus, and wallpaper selection passed.");

            Microsoft.UI.Xaml.Controls.Button? Card(string label) =>
                Find(home, node => node is Microsoft.UI.Xaml.Controls.Button element &&
                    Microsoft.UI.Xaml.Automation.AutomationProperties.GetName(element) == label) as Microsoft.UI.Xaml.Controls.Button;

        }
        catch (System.Exception error)
        {
            System.Console.Error.WriteLine($"VIORA_WINUI_LEGACY_DETAIL failed: {error}");
            System.Environment.ExitCode = 1;
        }
        finally
        {
            try
            {
                homeHost?.Close();
                host?.Close();
            }
            finally
            {
                try { homeProfile?.Delete(recursive: true); }
                finally { Exit(); }
            }
        }

        static DependencyObject? Find(DependencyObject root, Func<DependencyObject, bool> match)
        {
            if (match(root)) return root;
            int count = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChildrenCount(root);
            for (int i = 0; i < count; i++)
            {
                var child = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChild(root, i);
                if (Find(child, match) is { } result) return result;
            }
            return null;
        }

        static async System.Threading.Tasks.Task<Microsoft.UI.Xaml.Media.Imaging.SvgImageSource> OwnedArtworkAsync(string dark, string light)
        {
            string svg = $"<svg xmlns='http://www.w3.org/2000/svg' width='800' height='500' viewBox='0 0 800 500'><rect width='800' height='500' fill='{dark}'/><circle cx='530' cy='174' r='130' fill='{light}'/><path d='M0 500 L425 225 L800 470 L800 500Z' fill='#0f1828'/></svg>";
            using var stream = new Windows.Storage.Streams.InMemoryRandomAccessStream();
            using (var writer = new Windows.Storage.Streams.DataWriter(stream))
            {
                writer.WriteString(svg);
                await writer.StoreAsync();
                writer.DetachStream();
            }
            stream.Seek(0);
            var art = new Microsoft.UI.Xaml.Media.Imaging.SvgImageSource();
            if (await art.SetSourceAsync(stream) != Microsoft.UI.Xaml.Media.Imaging.SvgImageSourceLoadStatus.Success)
                throw new InvalidOperationException("Owned SVG artwork did not decode.");
            return art;
        }

        static async System.Threading.Tasks.Task CaptureAsync(UIElement view, string fileName)
        {
            var target = new Microsoft.UI.Xaml.Media.Imaging.RenderTargetBitmap();
            await target.RenderAsync(view);
            if (target.PixelWidth is < 600 or > 1800 || target.PixelHeight is < 350 or > 1100)
                throw new System.InvalidOperationException("Unexpected detail capture dimensions.");
            var pixels = await target.GetPixelsAsync();
            using var reader = Windows.Storage.Streams.DataReader.FromBuffer(pixels);
            var data = new byte[pixels.Length];
            reader.ReadBytes(data);
            var path = System.Environment.GetEnvironmentVariable("RUNNER_TEMP")
                ?? throw new System.InvalidOperationException("No hosted capture directory.");
            var temp = await Windows.Storage.StorageFolder.GetFolderFromPathAsync(path);
            var folder = await temp.CreateFolderAsync("viora-detail-captures", Windows.Storage.CreationCollisionOption.OpenIfExists);
            var file = await folder.CreateFileAsync(fileName, Windows.Storage.CreationCollisionOption.FailIfExists);
            using var stream = await file.OpenAsync(Windows.Storage.FileAccessMode.ReadWrite);
            var encoder = await Windows.Graphics.Imaging.BitmapEncoder.CreateAsync(Windows.Graphics.Imaging.BitmapEncoder.PngEncoderId, stream);
            encoder.SetPixelData(Windows.Graphics.Imaging.BitmapPixelFormat.Bgra8, Windows.Graphics.Imaging.BitmapAlphaMode.Ignore,
                (uint)target.PixelWidth, (uint)target.PixelHeight, 96, 96, data);
            await encoder.FlushAsync();
        }

        static async System.Threading.Tasks.Task WaitFor(System.Func<bool> ready)
        {
            var budget = System.Diagnostics.Stopwatch.StartNew();
            while (!ready())
            {
                if (budget.Elapsed > System.TimeSpan.FromSeconds(12))
                    throw new System.TimeoutException("Hosted detail layout did not settle.");
                await System.Threading.Tasks.Task.Delay(30);
            }
        }
    }

    private async void RunHttpsFixtureWindow(string[] arguments)
    {
        Window? host = null;
        HttpsFixtureCatalog? fixture = null;
        System.IO.DirectoryInfo? scratch = null;
        System.Security.Cryptography.X509Certificates.X509Certificate2? root = null;
        bool closed = false, keepDetached = false;
        void CleanupProfile()
        {
            if (scratch is not { } owned) return;
            scratch = null;
            owned.Delete(recursive: true);
        }
        try
        {
            var launch = HttpsFixtureLaunch.Parse(arguments);
            if (launch.InShell)
            {
                RateSmokeInput.RequireHostedProcess();
                if (System.Environment.GetEnvironmentVariable("VIORA_DEBUG_CATALOG") == "1")
                    throw new System.InvalidOperationException("Do not combine scoped HTTPS with the legacy catalog fixture.");
            }
            root = launch.LoadRoot();
            if (launch.InShell)
            {
                // Only the owned hosted shell uses this disposable settings/drafts profile.
                scratch = System.IO.Directory.CreateTempSubdirectory("viora-https-shell-");
                var shell = new ShellWindow(new SeekPreference(System.IO.Path.Combine(scratch.FullName, "seek")),
                    new ProviderDraftStore(System.IO.Path.Combine(scratch.FullName, "drafts")));
                host = shell;
                shell.OfferSyntheticLibrary(launch);
            }
            else
            {
                host = new Window { Title = "Viora · HTTPS 合成片库" };
                fixture = new HttpsFixtureCatalog(host, launch, root);
                root = null; // The catalog owns this process-only root.
                host.Content = fixture.DetachedSurface();
            }
            host.Closed += (_, _) =>
            {
                closed = true;
                fixture?.Dispose();
                CleanupProfile();
            };
            _window = host;
            host.Activate();
            if (host is ShellWindow shellHost)
            {
                await shellHost.VerifySyntheticLibraryAsync();
                System.Console.WriteLine("viora_https_winui_shell_library=passed");
            }
            else
            {
                await fixture!.LoadDetachedAsync();
                if (!launch.Smoke) { keepDetached = true; return; }
                await fixture.VerifyAsync();
            }
            System.Console.WriteLine(launch.ResumeCase is null ?
                "viora_https_winui_window=passed" : "viora_https_winui_resume=passed");
        }
        catch (System.OperationCanceledException) when (closed) { }
        catch (System.Exception error)
        {
            string stage = error is System.TimeoutException ? error.Message : error.GetType().Name;
            System.Console.Error.WriteLine($"Synthetic HTTPS window failed: {stage}");
            System.Environment.ExitCode = 1;
        }
        finally
        {
            root?.Dispose();
            if (!keepDetached)
            {
                try { if (!closed) host?.Close(); }
                finally
                {
                    fixture?.Dispose();
                    CleanupProfile();
                    Exit();
                }
            }
        }
    }

    private async void RunCatalogSmoke(string? search)
    {
        ShellWindow? shell = null;
        System.IO.DirectoryInfo? data = null;
        try
        {
            data = System.IO.Directory.CreateTempSubdirectory("viora-winui-smoke-");
            shell = new ShellWindow(new SeekPreference(System.IO.Path.Combine(data.FullName, "seek")),
                                    new ProviderDraftStore(System.IO.Path.Combine(data.FullName, "drafts")));
            _window = shell;
            shell.Activate();
            if (search is "1" or "play")
            {
                await shell.VerifySearchWindowAsync(search == "play");
                System.Console.WriteLine(search == "play"
                    ? "VIORA_WINUI_SEARCH_PLAY_UI: sample returned to its focused result."
                    : "VIORA_WINUI_SEARCH_UI: snapshot interaction verified.");
                return;
            }
            await shell.VerifyCatalogWindowAsync();
            System.Console.WriteLine("VIORA_WINUI_SMOKE: catalog rows, player HWND, decoded frame, and return focus verified.");
        }
        catch (System.Exception error)
        {
            System.Console.Error.WriteLine($"VIORA_WINUI_SMOKE failed: {error}");
            System.Environment.ExitCode = 1;
        }
        finally
        {
            try { shell?.Close(); }
            finally
            {
                data?.Delete();
                Exit();
            }
        }
    }
#endif
}
