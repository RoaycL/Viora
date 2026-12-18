#if DEBUG
using System;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
using Windows.UI;
using Client = Viora.WinUI.ProviderDiscovery.HttpsProvider;

namespace Viora.WinUI;

public partial class App
{
    private async void VerifyOwnedHomeScrim()
    {
        Window? host = null;
        IntPtr hwnd = IntPtr.Zero;
        bool subclass = false;
        try
        {
            if (Environment.GetEnvironmentVariable("GITHUB_ACTIONS") != "true" ||
                Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT") != "github-hosted" ||
                Environment.GetEnvironmentVariable("GITHUB_REPOSITORY") != "RoaycL/Viora" ||
                Environment.GetEnvironmentVariable("GITHUB_REF") != "refs/heads/native/windows-home-scroll-scrim-ci")
                throw new InvalidOperationException("HOME_SCRIM_PROBE_NOT_HOSTED");
            var art = await HomeArtworkDecoder.DecodeAsync(Convert.FromBase64String("/9j/4AAQSkZJRgABAQAAAQABAAD/2wBDAAUDBAQEAwUEBAQFBQUGBwwIBwcHBw8LCwkMEQ8SEhEPERETFhwXExQaFRERGCEYGh0dHx8fExciJCIeJBweHx7/2wBDAQUFBQcGBw4ICA4eFBEUHh4eHh4eHh4eHh4eHh4eHh4eHh4eHh4eHh4eHh4eHh4eHh4eHh4eHh4eHh4eHh4eHh7/wAARCAASACADASIAAhEBAxEB/8QAHwAAAQUBAQEBAQEAAAAAAAAAAAECAwQFBgcICQoL/8QAtRAAAgEDAwIEAwUFBAQAAAF9AQIDAAQRBRIhMUEGE1FhByJxFDKBkaEII0KxwRVS0fAkM2JyggkKFhcYGRolJicoKSo0NTY3ODk6Q0RFRkdISUpTVFVWV1hZWmNkZWZnaGlqc3R1dnd4eXqDhIWGh4iJipKTlJWWl5iZmqKjpKWmp6ipqrKztLW2t7i5usLDxMXGx8jJytLT1NXW19jZ2uHi4+Tl5ufo6erx8vP09fb3+Pn6/8QAHwEAAwEBAQEBAQEBAQAAAAAAAAECAwQFBgcICQoL/8QAtREAAgECBAQDBAcFBAQAAQJ3AAECAxEEBSExBhJBUQdhcRMiMoEIFEKRobHBCSMzUvAVYnLRChYkNOEl8RcYGRomJygpKjU2Nzg5OkNERUZHSElKU1RVVldYWVpjZGVmZ2hpanN0dXZ3eHl6goOEhYaHiImKkpOUlZaXmJmaoqOkpaanqKmqsrO0tba3uLm6wsPExcbHyMnK0tPU1dbX2Nna4uPk5ebn6Onq8vP09fb3+Pn6/9oADAMBAAIRAxEAPwDzWiiiv1U/Oj0eiiivyo+UPOKKKK/VT6s9Hooor8qPlD//2Q=="),
                Client.HomeArtworkRole.Backdrop, CancellationToken.None) ??
                throw new InvalidOperationException("The owned backdrop did not decode.");
            var fallback = new SolidColorBrush(Color.FromArgb(255, 37, 86, 158));
            LegacyPopulatedHomeSurface Build()
            {
                static void Noop() { }
                var top = new LegacyHomeSpotlight("夜航", null, art, fallback, Noop, SourceBadge: "最近入库");
                // Extra rows only in this probe: a capped scroll is not
                // possible from the current three-card production fixture.
                var rails = Enumerable.Range(1, 4).Select(i =>
                {
                    var item = new LegacyHomeSpotlight("星图", null, null, fallback, Noop);
                    return new LegacyHomeRail($"合成验证 {i}", [
                        new LegacyHomePoster(new LegacyPoster("星图", null, null, fallback, null, Noop), item),
                    ]);
                }).ToArray();
                return new LegacyPopulatedHomeSurface(top, rails, deferSpotlight: true);
            }
            var surface = Build();
            host = new Window { Title = "Viora synthetic Home scrim", Content = surface };
            _window = host;
            hwnd = WinRT.Interop.WindowNative.GetWindowHandle(host);
            subclass = HomeScrimAllowFixtureBounds(hwnd, HomeScrimFixtureBounds, 1, 0);
            if (!subclass) throw new InvalidOperationException("HOME_SCRIM_FIXTURE_SIZING");
            host.Activate();
            var (scroll, scrim) = Layers(surface);
            uint[]? firstBaseline = null;

            foreach (var (width, height) in new[] { (1600, 900), (960, 540) })
            {
                await Resize(surface, width, height);
                double scale = Math.Max(.6, width / 2240d);
                if (firstBaseline is not null)
                {
                    // The former cap is returned to half but kept nonzero
                    // through the resize. Expect the new actual offset/scale.
                    if (scroll.VerticalOffset <= 0) throw new InvalidOperationException("Resize reset the scroll offset.");
                    await Await(() => Near(scrim.Opacity, Expected(scroll.VerticalOffset, scale), .0005),
                        "The scroll scrim did not recalculate on resize.");
                }
                if (scroll.ScrollableHeight < 570 * scale)
                    throw new InvalidOperationException(FormattableString.Invariant($"Insufficient owned viewport range {scroll.ScrollableHeight:F2}."));
                await Seek(scroll, 0);
                await Await(() => scrim.Opacity == 0, "Zero offset did not produce zero opacity.");
                await Task.Delay(140);
                var baseline = Pixels();
                if (baseline.Length != 4) throw new InvalidOperationException("Owned foreground pixels were not visible.");
                // A removed layer is the exact pre-change composition of the
                // same mounted real source; do not draw an expected PNG.
                int position = surface.Children.IndexOf(scrim);
                surface.Children.RemoveAt(position);
                await Task.Delay(180);
                if (!Pixels().SequenceEqual(baseline)) throw new InvalidOperationException("Zero scrim changed visible bytes.");
                surface.Children.Insert(position, scrim);
                await Task.Delay(130);
                if (!Pixels().SequenceEqual(baseline)) throw new InvalidOperationException("Reattached zero scrim changed visible bytes.");
                firstBaseline ??= baseline;

                await Seek(scroll, 250 * scale);
                var half = await CheckComposition(baseline, scroll, scrim, scale, .225);
                await Seek(scroll, 550 * scale);
                if (scroll.VerticalOffset <= 500 * scale) throw new InvalidOperationException("The cap was not physically reachable.");
                var cap = await CheckComposition(baseline, scroll, scrim, scale, .45);
                await Seek(scroll, 0);
                await Await(() => scrim.Opacity == 0 && Pixels().SequenceEqual(baseline), "Returning to zero did not restore exact pixels.");

                // Real hosted wheel over the mounted inner action. No product
                // code calls ChangeView or injects input.
                var action = FindDetailAction(surface) ?? throw new InvalidOperationException("No owned wheel target.");
                var center = action.TransformToVisual(surface).TransformPoint(new Point(action.ActualWidth / 2, action.ActualHeight / 2));
                Wheel(center, surface.XamlRoot.RasterizationScale);
                await Await(() => scroll.VerticalOffset > 0 && scrim.Opacity > 0, "Real wheel did not change outer Home offset.");
                await Task.Delay(300);
                var wheel = await CheckComposition(baseline, scroll, scrim, scale, Expected(scroll.VerticalOffset, scale));
                Console.WriteLine(FormattableString.Invariant(
                    $"VIORA_HOME_SCRIM {width}x{height} zero=exact half={half.Fraction:F3} cap={cap.Fraction:F3} wheel={wheel.Fraction:F3} maxDip={scroll.ScrollableHeight:F3} samples={baseline.Length}"));
                await Seek(scroll, 250 * scale);
            }
            var retiredLayer = scrim;
            var retiredSurface = surface;
            // A hidden page is paint-silent. A fresh owner must not inherit its
            // previous actual offset or opacity.
            retiredSurface.Visibility = Visibility.Collapsed;
            await Await(() => retiredLayer.Opacity == 0, "Hidden Home kept a nonzero shade.");
            retiredSurface.Visibility = Visibility.Visible;
            await Await(() => retiredLayer.Opacity > 0, "Same mounted Home did not restore its actual offset.");
            surface = Build();
            host.Content = surface;
            await Await(() => !retiredSurface.IsLoaded && retiredLayer.Opacity == 0 &&
                surface.IsLoaded && Layers(surface) is var fresh && fresh.Scroll.VerticalOffset == 0 &&
                fresh.Scrim.Opacity == 0, "Retiring Home carried its offset or opacity into the next owner.");
            Console.WriteLine("VIORA_HOME_SCRIM_RETIRE zero=exact");
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            Environment.ExitCode = 1;
        }
        finally
        {
            if (subclass) HomeScrimRemoveFixtureBounds(hwnd, HomeScrimFixtureBounds, 1);
            host?.Close();
            Exit();
        }

        async Task Resize(LegacyPopulatedHomeSurface surface, int width, int height)
        {
            await Await(() => surface.IsLoaded && surface.XamlRoot is not null, "Fixture XamlRoot was not loaded.");
            double dpi = surface.XamlRoot!.RasterizationScale;
            int requestedWidth = (int)Math.Round(width * dpi), requestedHeight = (int)Math.Round(height * dpi);
            for (int attempt = 0; attempt < 6; ++attempt)
            {
                var outer = host!.AppWindow.Size;
                var client = host.AppWindow.ClientSize;
                if (!HomeScrimResizeOwnedWindow(hwnd, IntPtr.Zero, 8, 8,
                    requestedWidth + outer.Width - client.Width, requestedHeight + outer.Height - client.Height, 0x0014))
                    throw new InvalidOperationException("Owned fixture resizing failed.");
                await Task.Delay(190);
                var actual = surface.XamlRoot!.Size;
                if (Near(actual.Width, width, 1) && Near(actual.Height, height, 1)) return;
                requestedWidth += (int)Math.Round((width - actual.Width) * dpi);
                requestedHeight += (int)Math.Round((height - actual.Height) * dpi);
            }
            throw new InvalidOperationException($"Did not measure exact fixture viewport {width}x{height}; got {surface.XamlRoot.Size}.");
        }

        async Task Seek(ScrollViewer scroll, double offset)
        {
            if (!Near(scroll.VerticalOffset, offset, .4)) scroll.ChangeView(null, offset, null, true);
            await Await(() => Near(scroll.VerticalOffset, offset, .6), $"Outer scroll did not reach {offset:F2} DIP.");
            await Task.Delay(100);
        }

        async Task<(double Fraction, uint[] Color)> CheckComposition(uint[] baseline, ScrollViewer scroll, Border scrim,
            double scale, double expected)
        {
            double actual = Expected(scroll.VerticalOffset, scale);
            if (!Near(actual, expected, .002) || !Near(scrim.Opacity, actual, .0005))
                throw new InvalidOperationException(FormattableString.Invariant(
                    $"Wrong measured opacity offset={scroll.VerticalOffset:F3} got={scrim.Opacity:F5} expected={actual:F5}."));
            uint[] sample = [];
            await Await(() =>
            {
                sample = Pixels();
                return sample.Length == baseline.Length && baseline.Zip(sample).All(pair =>
                    Channel(pair.First, pair.Second, 0, 7, actual) &&
                    Channel(pair.First, pair.Second, 8, 8, actual) &&
                    Channel(pair.First, pair.Second, 16, 11, actual));
            }, $"Composed RGB differed at real offset {scroll.VerticalOffset:F2}.");
            if (sample.SequenceEqual(baseline)) throw new InvalidOperationException("Nonzero scroll did not change visible pixels.");
            return (actual, sample);
        }

        uint[] Pixels()
        {
            if (HomeScrimForeground() != hwnd || !HomeScrimClientRect(hwnd, out var rect)) return [];
            var dc = HomeScrimGetDC(IntPtr.Zero);
            if (dc == IntPtr.Zero) return [];
            try
            {
                var colors = new System.Collections.Generic.List<uint>();
                foreach (int x in new[] { Math.Min(rect.Right * 68 / 100, 680), Math.Min(rect.Right * 79 / 100, 746) })
                foreach (int y in new[] { rect.Bottom * 12 / 100, rect.Bottom * 16 / 100 })
                {
                    var point = new HomeScrimPoint { X = x, Y = y };
                    if (!HomeScrimClientToScreen(hwnd, ref point) || HomeScrimRoot(HomeScrimWindowAt(point), 2) != hwnd) return [];
                    uint pixel = HomeScrimGetPixel(dc, point.X, point.Y);
                    if (pixel == uint.MaxValue) return [];
                    colors.Add(pixel);
                }
                return colors.ToArray();
            }
            finally { HomeScrimReleaseDC(IntPtr.Zero, dc); }
        }

        void Wheel(Point dip, double dpi)
        {
            if (HomeScrimForeground() != hwnd || !HomeScrimClientRect(hwnd, out var rect))
                throw new InvalidOperationException("No foreground owned wheel host.");
            var point = new HomeScrimPoint { X = (int)Math.Round(dip.X * dpi), Y = (int)Math.Round(dip.Y * dpi) };
            if (point.X < 0 || point.X >= rect.Right || point.Y < 0 || point.Y >= rect.Bottom ||
                !HomeScrimClientToScreen(hwnd, ref point) || HomeScrimRoot(HomeScrimWindowAt(point), 2) != hwnd ||
                !HomeScrimSetCursor(point.X, point.Y))
                throw new InvalidOperationException("Wheel target was outside the owned visible desktop.");
            var input = new HomeScrimInput { Mouse = new HomeScrimMouse { Data = unchecked((uint)-120), Flags = 0x0800 } };
            if (HomeScrimSendInput(1, [input], Marshal.SizeOf<HomeScrimInput>()) != 1)
                throw new InvalidOperationException("Hosted desktop rejected the owned wheel.");
        }

        static (ScrollViewer Scroll, Border Scrim) Layers(LegacyPopulatedHomeSurface candidate)
        {
            var scroll = candidate.Children.OfType<ScrollViewer>().Single();
            var scrim = (Border)candidate.Children[candidate.Children.IndexOf(scroll) - 1];
            var paint = (SolidColorBrush)scrim.Background;
            if (scrim.IsHitTestVisible || paint.Color != Color.FromArgb(255, 7, 8, 11))
                throw new InvalidOperationException("The scrim is not a noninteractive #07080B layer below content.");
            return (scroll, scrim);
        }

        static Button? FindDetailAction(DependencyObject at)
        {
            if (at is Button { Content: "详情" } button) return button;
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(at); ++i)
                if (FindDetailAction(VisualTreeHelper.GetChild(at, i)) is { } found) return found;
            return null;
        }

        static double Expected(double offset, double scale) => .45 * Math.Clamp(offset / (500 * scale), 0, 1);
        static bool Near(double a, double b, double tolerance) => double.IsFinite(a) && Math.Abs(a - b) <= tolerance;
        static bool Channel(uint before, uint after, int shift, int ink, double alpha) =>
            Near((after >> shift) & 255, ((before >> shift) & 255) * (1 - alpha) + ink * alpha, 2);
        static async Task Await(Func<bool> test, string error)
        {
            for (int i = 0; i < 100; ++i)
            {
                if (test()) return;
                await Task.Delay(35);
            }
            throw new TimeoutException(error);
        }
    }

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate IntPtr HomeScrimNativeSubclass(IntPtr hwnd, uint message, UIntPtr wparam, IntPtr lparam,
        nuint id, nuint state);

    private static readonly HomeScrimNativeSubclass HomeScrimFixtureBounds = KeepHomeScrimWindowLargeEnough;

    [StructLayout(LayoutKind.Sequential)]
    private struct HomeScrimPoint { internal int X, Y; }
    [StructLayout(LayoutKind.Sequential)]
    private struct HomeScrimMinMax
    {
        internal HomeScrimPoint Reserved, MaxSize, MaxPosition, MinTrackSize, MaxTrackSize;
    }

    private static IntPtr KeepHomeScrimWindowLargeEnough(IntPtr hwnd, uint message, UIntPtr wparam, IntPtr lparam,
        nuint id, nuint state)
    {
        var result = HomeScrimDefaultProc(hwnd, message, wparam, lparam);
        if (message == 0x0024 && lparam != IntPtr.Zero) // WM_GETMINMAXINFO
        {
            var limits = Marshal.PtrToStructure<HomeScrimMinMax>(lparam);
            limits.MaxTrackSize.X = Math.Max(limits.MaxTrackSize.X, 4096);
            limits.MaxTrackSize.Y = Math.Max(limits.MaxTrackSize.Y, 4096);
            Marshal.StructureToPtr(limits, lparam, false);
        }
        return result;
    }

    [DllImport("comctl32.dll", EntryPoint = "SetWindowSubclass", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool HomeScrimAllowFixtureBounds(IntPtr hwnd, HomeScrimNativeSubclass callback, nuint id, nuint state);
    [DllImport("comctl32.dll", EntryPoint = "RemoveWindowSubclass", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool HomeScrimRemoveFixtureBounds(IntPtr hwnd, HomeScrimNativeSubclass callback, nuint id);
    [DllImport("comctl32.dll", EntryPoint = "DefSubclassProc", ExactSpelling = true)]
    private static extern IntPtr HomeScrimDefaultProc(IntPtr hwnd, uint message, UIntPtr wparam, IntPtr lparam);
    [DllImport("user32.dll", EntryPoint = "SetWindowPos", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool HomeScrimResizeOwnedWindow(IntPtr hwnd, IntPtr after, int x, int y, int cx, int cy, uint flags);
    [StructLayout(LayoutKind.Sequential)]
    private struct HomeScrimRect { internal int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct HomeScrimMouse
    {
        internal int X, Y;
        internal uint Data, Flags, Time;
        internal UIntPtr Extra;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct HomeScrimInput { internal uint Type; internal HomeScrimMouse Mouse; }

    [DllImport("user32.dll", EntryPoint = "GetForegroundWindow", ExactSpelling = true)]
    private static extern IntPtr HomeScrimForeground();
    [DllImport("user32.dll", EntryPoint = "GetClientRect", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool HomeScrimClientRect(IntPtr hwnd, out HomeScrimRect rect);
    [DllImport("user32.dll", EntryPoint = "ClientToScreen", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool HomeScrimClientToScreen(IntPtr hwnd, ref HomeScrimPoint point);
    [DllImport("user32.dll", EntryPoint = "WindowFromPoint", ExactSpelling = true)]
    private static extern IntPtr HomeScrimWindowAt(HomeScrimPoint point);
    [DllImport("user32.dll", EntryPoint = "GetAncestor", ExactSpelling = true)]
    private static extern IntPtr HomeScrimRoot(IntPtr hwnd, uint kind);
    [DllImport("user32.dll", EntryPoint = "GetDC", ExactSpelling = true)]
    private static extern IntPtr HomeScrimGetDC(IntPtr hwnd);
    [DllImport("user32.dll", EntryPoint = "ReleaseDC", ExactSpelling = true)]
    private static extern int HomeScrimReleaseDC(IntPtr hwnd, IntPtr dc);
    [DllImport("gdi32.dll", EntryPoint = "GetPixel", ExactSpelling = true)]
    private static extern uint HomeScrimGetPixel(IntPtr dc, int x, int y);
    [DllImport("user32.dll", EntryPoint = "SetCursorPos", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool HomeScrimSetCursor(int x, int y);
    [DllImport("user32.dll", EntryPoint = "SendInput", ExactSpelling = true)]
    private static extern uint HomeScrimSendInput(uint count, [In] HomeScrimInput[] input, int size);
}
#endif
