#if DEBUG
using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;

namespace Viora.WinUI;

public partial class App
{
    private static string? DetailShapeProofProfile()
    {
        var root = Environment.GetEnvironmentVariable("TEMP");
        return root is not null &&
            (root.EndsWith(@"viora-detail-shape-control\winui-profile\Temp", StringComparison.OrdinalIgnoreCase) ||
                root.EndsWith(@"viora-detail-shape-control\winui-base-profile\Temp", StringComparison.OrdinalIgnoreCase)) &&
            File.Exists(Path.Combine(root, "fixture-only")) &&
            Environment.UserInteractive && Process.GetCurrentProcess().SessionId > 0 ? root : null;
    }

    private async void RunDetailShapeProof(string profile)
    {
        Window? host = null;
        try
        {
            var art = await HomeArtworkDecoder.DecodeAsync(
                Convert.FromBase64String("__OWNED_DETAIL_JPEG_BASE64__"),
                ProviderDiscovery.HttpsProvider.HomeArtworkRole.Backdrop, default)
                ?? throw new InvalidOperationException("Owned JPEG did not decode.");
            var fallback = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 23, 35, 54));
            host = new Window { Title = "Viora owned detail shape" };
            bool plain = profile.EndsWith(@"winui-base-profile\Temp", StringComparison.OrdinalIgnoreCase);
            string renderer = plain ? "winui-base" : "winui";
            var action = plain ? new Button { Content = "返回首页" } : LegacyDetailSurface.MakeBackAction(host.AppWindow.Id);
            var below = new TextBlock { Text = "电影 · 只读片库" };
            int presses = 0;
            action.Click += (_, _) => ++presses;
            var surface = new LegacyDetailSurface(art, fallback, "夜航", action, below);
            host.Content = surface;
            _window = host;
            host.AppWindow.Resize(new Windows.Graphics.SizeInt32 { Width = 1600, Height = 900 });
            host.Activate();

            var watch = Stopwatch.StartNew();
            while (!action.IsLoaded || !action.Focus(FocusState.Programmatic))
            {
                if (watch.Elapsed > TimeSpan.FromSeconds(5))
                    throw new TimeoutException("The hosted detail action did not take focus.");
                await Task.Delay(45);
            }

            void AssertState()
            {
                if (surface.XamlRoot is not { IsHostVisible: true } root ||
                    !ReferenceEquals(FocusManager.GetFocusedElement(root), action) ||
                    presses != 0 || !action.IsEnabled)
                    throw new InvalidOperationException("The owned detail viewport changed state.");
            }
            void Signal(string name)
            {
                var temporary = Path.Combine(profile, name + ".tmp");
                File.WriteAllText(temporary, Environment.ProcessId.ToString(CultureInfo.InvariantCulture));
                File.Move(temporary, Path.Combine(profile, name));
            }

            static TextBlock? FindTitle(DependencyObject node)
            {
                if (node is TextBlock { Text: "夜航" } title) return title;
                for (int i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++)
                    if (FindTitle(VisualTreeHelper.GetChild(node, i)) is { } match) return match;
                return null;
            }
            bool Measure(string viewport, int w, int h)
            {
                string request = Path.Combine(profile, $"{renderer}-measure-{viewport}");
                string result = request + ".json";
                if (!File.Exists(request) || File.Exists(result) ||
                    Math.Abs(surface.ActualWidth - w) > 1 || Math.Abs(surface.ActualHeight - h) > 1) return false;
                AssertState();
                var title = FindTitle(surface) ?? throw new InvalidOperationException("Owned title missing.");
                var scroll = surface.Children.OfType<ScrollViewer>().Single();
                object Box(FrameworkElement element)
                {
                    var location = element.TransformToVisual(surface).TransformPoint(new Windows.Foundation.Point(0, 0));
                    return new { x = location.X, y = location.Y, width = element.ActualWidth, height = element.ActualHeight };
                }
                var sample = new
                {
                    pid = Environment.ProcessId, viewport, renderer,
                    title = Box(title), action = Box(action), bottom = Box(below),
                    extent = scroll.ExtentHeight, scrollable = scroll.ScrollableHeight,
                    offset = scroll.VerticalOffset, focused = ReferenceEquals(FocusManager.GetFocusedElement(surface.XamlRoot), action),
                };
                string tmp = result + ".tmp";
                File.WriteAllText(tmp, System.Text.Json.JsonSerializer.Serialize(sample));
                File.Move(tmp, result);
                return true;
            }
            AssertState();
            Signal($"{renderer}-detail-ready");
            watch.Restart();
            string done = Path.Combine(profile, $"{renderer}-detail-done");
            while (!File.Exists(done) && watch.Elapsed < TimeSpan.FromSeconds(15))
            {
                _ = Measure("960x540", 960, 540);
                _ = Measure("1600x900", 1600, 900);
                await Task.Delay(45);
            }
            if (!File.Exists(done)) throw new TimeoutException("Owned capture handshake was not completed.");
            AssertState();
            Signal($"{renderer}-detail-confirmed");
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Owned detail shape: {ex.GetType().Name}: {ex.Message}");
            Environment.ExitCode = 1;
            host?.Close();
            Exit();
        }
    }
}
#endif
