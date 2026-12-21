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
            (root.EndsWith(@"viora-detail-type-62-control\winui-short-profile\Temp", StringComparison.OrdinalIgnoreCase) ||
                root.EndsWith(@"viora-detail-type-62-control\winui-long-profile\Temp", StringComparison.OrdinalIgnoreCase) ||
                root.EndsWith(@"viora-detail-type-62-control\winui900-short-profile\Temp", StringComparison.OrdinalIgnoreCase) ||
                root.EndsWith(@"viora-detail-type-62-control\winui900-long-profile\Temp", StringComparison.OrdinalIgnoreCase)) &&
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
            var fixture = profile.EndsWith(@"-long-profile\Temp", StringComparison.OrdinalIgnoreCase) ? "long" : "short";
            var text = fixture == "long" ? "夜航北方海岸档案特别篇终章归来的星光" : "夜航";
            string renderer = profile.IndexOf(@"\winui900-", StringComparison.OrdinalIgnoreCase) >= 0 ? "winui900" : "winui";
            var action = new Button { Content = "返回首页" };
            var below = new TextBlock { Text = "电影 · 只读片库" };
            int presses = 0;
            action.Click += (_, _) => ++presses;
            var surface = new LegacyDetailSurface(art, fallback, text, action, below);
            // Controlled neutral slot only; this proof never installs a Back capsule
            // or modifies the shipping Play/action route.
            surface.SizeChanged += (_, size) => action.Height = 68 * ShellLayout.Scale(size.NewSize.Width);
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

            TextBlock? FindTitle(DependencyObject node)
            {
                if (node is TextBlock title && title.Text == text) return title;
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
                var baseline = title.BaselineOffset;
                var origin = title.TransformToVisual(surface).TransformPoint(new Windows.Foundation.Point(0, 0));
                var sample = new
                {
                    pid = Environment.ProcessId, viewport, renderer, fixture, text,
                    requestedFamily = title.FontFamily.Source, requestedWeight = (int)title.FontWeight.Weight,
                    effectiveFontSize = title.FontSize, lineHeight = title.LineHeight,
                    lineStack = title.LineStackingStrategy.ToString(), lineBounds = title.TextLineBounds.ToString(),
                    firstBaseline = double.IsFinite(baseline) && baseline > 0 ? (double?)(origin.Y + baseline) : null,
                    baselineStatus = double.IsFinite(baseline) && baseline > 0 ? "WinUI TextBlock offset" : "WinUI exposes no finite positive offset",
                    title = Box(title), action = Box(action), bottom = Box(below),
                    extent = scroll.ExtentHeight, scrollable = scroll.ScrollableHeight,
                    offset = scroll.VerticalOffset, focused = ReferenceEquals(FocusManager.GetFocusedElement(surface.XamlRoot), action),
                };
                string tmp = result + ".tmp";
                File.WriteAllText(tmp, System.Text.Json.JsonSerializer.Serialize(sample));
                File.Move(tmp, result);
                return true;
            }
            if (renderer == "winui900")
            {
                var t = FindTitle(surface) ?? throw new InvalidOperationException("No mounted variant title.");
                var weight = t.FontWeight;
                weight.Weight = 900;
                t.FontWeight = weight;
                surface.UpdateLayout();
            }
            AssertState();
            Signal($"{renderer}-detail-ready");
            watch.Restart();
            string done = Path.Combine(profile, $"{renderer}-detail-done");
            while (!File.Exists(done) && watch.Elapsed < TimeSpan.FromSeconds(25))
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
