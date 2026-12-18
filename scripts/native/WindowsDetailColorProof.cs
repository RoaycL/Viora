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
    private static string? DetailColorProofProfile()
    {
        var root = Environment.GetEnvironmentVariable("TEMP");
        return root is not null &&
            root.EndsWith(@"viora-detail-color-control\winui-profile\Temp", StringComparison.OrdinalIgnoreCase) &&
            File.Exists(Path.Combine(root, "fixture-only")) &&
            Environment.UserInteractive && Process.GetCurrentProcess().SessionId > 0 ? root : null;
    }

    private async void RunDetailColorProof(string profile)
    {
        Window? host = null;
        try
        {
            var art = await HomeArtworkDecoder.DecodeAsync(
                Convert.FromBase64String("__OWNED_DETAIL_JPEG_BASE64__"),
                ProviderDiscovery.HttpsProvider.HomeArtworkRole.Backdrop, default)
                ?? throw new InvalidOperationException("Owned JPEG did not decode.");
            var fallback = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 23, 35, 54));
            var action = new Button { Content = "返回首页" };
            // Transparent tail makes the real ScrollViewer travel far enough
            // to reach the unchanged 500-design-unit scrim saturation point.
            var below = new StackPanel();
            below.Children.Add(new TextBlock { Text = "电影 · 只读片库" });
            below.Children.Add(new Border { Height = 1500 });
            int presses = 0;
            action.Click += (_, _) => ++presses;
            var surface = new LegacyDetailSurface(art, fallback, "夜航", action, below);
            host = new Window { Content = surface, Title = "Viora owned detail color" };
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

            AssertState();
            Signal("color-ready");
            var scroll = surface.Children.OfType<ScrollViewer>().Single();
            async Task WaitFor(string file, Func<bool>? state = null)
            {
                watch.Restart();
                while (!(state?.Invoke() ?? File.Exists(Path.Combine(profile, file))))
                {
                    if (watch.Elapsed > TimeSpan.FromSeconds(12)) throw new TimeoutException("Owned color stage: " + file);
                    await Task.Delay(30);
                }
            }
            foreach (int width in new[] { 960, 1600 })
            {
                await WaitFor($"scroll-{width}");
                double offset = 500 * ShellLayout.Scale(surface.ActualWidth);
                if (Math.Abs(surface.ActualWidth - width) > 1 || !scroll.ChangeView(null, offset, null, true))
                    throw new InvalidOperationException("Owned detail size or scroll range unavailable.");
                await WaitFor("maximum scroll scrim", () => Math.Abs(scroll.VerticalOffset - offset) < 1);
                Signal($"scrolled-{width}");
                await WaitFor($"reset-{width}");
                if (!scroll.ChangeView(null, 0, null, true)) throw new InvalidOperationException("Owned detail reset rejected.");
                await WaitFor("reset scroll scrim", () => scroll.VerticalOffset < 1);
                Signal($"reset-done-{width}");
            }
            await WaitFor("color-done");
            AssertState();
            Signal("color-confirmed");
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Owned detail color: {ex.GetType().Name}: {ex.Message}");
            Environment.ExitCode = 1;
            host?.Close();
            Exit();
        }
    }
}
#endif
