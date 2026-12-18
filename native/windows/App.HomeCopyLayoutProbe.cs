#if DEBUG
using System;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
using Windows.Graphics;
using Windows.UI;

namespace Viora.WinUI;

public partial class App
{
    private async void VerifyHomeCopyLayout()
    {
        Window? host = null;
        IntPtr hwnd = IntPtr.Zero;
        bool subclass = false;
        try
        {
            if (Environment.GetEnvironmentVariable("GITHUB_ACTIONS") != "true" ||
                Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT") != "github-hosted" ||
                Environment.GetEnvironmentVariable("GITHUB_REPOSITORY") != "RoaycL/Viora" ||
                Environment.GetEnvironmentVariable("GITHUB_REF") != "refs/heads/native/windows-home-legacy-library-copy-size-ci")
                throw new InvalidOperationException("HOME_COPY_PROBE_NOT_HOSTED");

            var fallback = new SolidColorBrush(Color.FromArgb(255, 33, 87, 156));
            static void Noop() { }
            var first = new LegacyHomeSpotlight("同名海报", null, null, fallback, Noop, SourceBadge: "最近入库");
            var noBadge = new LegacyHomeSpotlight("同名海报", null, null, fallback, Noop);
            var surface = new LegacyPopulatedHomeSurface(first, [
                new LegacyHomeRail("最近入库", [
                    new LegacyHomePoster(new LegacyPoster("同名海报", null, null, fallback, null, Noop), first),
                    new LegacyHomePoster(new LegacyPoster("同名海报", null, null, fallback, null, Noop), noBadge),
                ]),
            ], deferSpotlight: true);
            host = new Window { Title = "Viora synthetic Home source badge layout", Content = surface };
            _window = host;
            hwnd = WinRT.Interop.WindowNative.GetWindowHandle(host);
            subclass = HomeCopyAllowFixtureBounds(hwnd, HomeCopyFixtureBounds, 1, 0);
            if (!subclass) throw new InvalidOperationException("HOME_COPY_PROBE_NATIVE_SIZING");
            host.Activate();

            foreach (var (width, height) in new[] { (1600, 900), (960, 540), (1600, 900) })
            {
                await Await(() => surface.IsLoaded && surface.XamlRoot is not null, "HOME_COPY_PROBE_NO_XAML_ROOT");
                double dpi = surface.XamlRoot!.RasterizationScale;
                int requestedWidth = (int)Math.Round(width * dpi), requestedHeight = (int)Math.Round(height * dpi);
                bool sized = false;
                for (int attempt = 0; attempt < 5; attempt++)
                {
                    var outerPx = host.AppWindow.Size;
                    var clientPx = host.AppWindow.ClientSize;
                    int clientDecorationW = outerPx.Width - clientPx.Width;
                    int clientDecorationH = outerPx.Height - clientPx.Height;
                    // Only the owned HWND is resized. Our private test subclass
                    // allows layout wider than the hosted runner's 1024px display.
                    if (!HomeCopyResizeOwnedWindow(hwnd, IntPtr.Zero, 0, 0,
                        requestedWidth + clientDecorationW, requestedHeight + clientDecorationH,
                        0x0016 /* NOSENDCHANGING absent; NOMOVE | NOZORDER | NOACTIVATE */))
                        throw new InvalidOperationException("HOME_COPY_PROBE_NATIVE_RESIZE");
                    await Task.Delay(250);
                    Size measured = surface.XamlRoot!.Size;
                    if (Math.Abs(measured.Width - width) < 1 && Math.Abs(measured.Height - height) < 1)
                    {
                        sized = true;
                        break;
                    }
                    requestedWidth += (int)Math.Round((width - measured.Width) * dpi);
                    requestedHeight += (int)Math.Round((height - measured.Height) * dpi);
                }
                if (!sized)
                {
                    var actual = surface.XamlRoot!.Size;
                    var client = host.AppWindow.ClientSize;
                    throw new TimeoutException(FormattableString.Invariant(
                        $"HOME_COPY_PROBE_WINDOW_SIZE target={width}x{height} xaml={actual.Width}x{actual.Height} dpi={dpi} client={client.Width}x{client.Height}"));
                }
                await Task.Delay(160); // settle exact real-viewport resize
                double scale = Math.Max(.6, width / 2240d);
                var all = Descendants(surface).ToArray();
                var badge = all.OfType<TextBlock>().Single(t =>
                    AutomationProperties.GetAutomationId(t) == "HomeSpotlightSourceBadge");
                var chip = (Border)VisualTreeHelper.GetParent(badge);
                var heading = all.OfType<TextBlock>().Single(t =>
                    AutomationProperties.GetHeadingLevel(t) == AutomationHeadingLevel.Level2);
                var title = all.OfType<TextBlock>().Single(t => t.Text == "同名海报" && Near(t.FontSize, 72 * scale));
                var details = all.OfType<Button>().Single(t => t.Content as string == "详情");
                var chipPos = chip.TransformToVisual(surface).TransformPoint(new Point());
                var titlePos = title.TransformToVisual(surface).TransformPoint(new Point());
                var detailsPos = details.TransformToVisual(surface).TransformPoint(new Point());
                var headingPos = heading.TransformToVisual(surface).TransformPoint(new Point());
                var fill = ((SolidColorBrush)chip.Background).Color;
                double gap = titlePos.Y - chipPos.Y - chip.ActualHeight;
                double expectedGap = (Math.Clamp(height * .68, 600 * scale, 1100 * scale) < 740 * scale ? 16 : 22) * scale;
                if (heading.Text != "最近入库" || badge.Text != "最近入库" || chip.Visibility != Visibility.Visible ||
                    chip.ActualWidth <= 0 || chip.ActualHeight <= 0 || heading.ActualWidth <= 0 || headingPos.Y >= height ||
                    !Near(chipPos.X, titlePos.X) || !Near(chipPos.X, 176 * scale) ||
                    !Near(gap, expectedGap) || !Near(badge.FontSize, 20 * scale) || badge.CharacterSpacing != 50 ||
                    !Near(chip.Padding.Left, 12 * scale) || !Near(chip.Padding.Top, 4 * scale) ||
                    !Near(chip.CornerRadius.TopLeft, 6 * scale) || fill != Color.FromArgb(0x24, 0xFF, 0xFF, 0xFF))
                    throw new InvalidOperationException(FormattableString.Invariant(
                        $"HOME_COPY_LAYOUT_BADGE {width}x{height} chip={chipPos}/{chip.ActualHeight:F2} title={titlePos} row={headingPos} gap={gap:F2} goal={expectedGap:F2}"));

                if (!surface.TryPresentSpotlight(noBadge, null)) throw new InvalidOperationException("HOME_COPY_LAYOUT_NO_BADGE_SWITCH");
                await Task.Delay(160);
                var unbadgedTitle = title.TransformToVisual(surface).TransformPoint(new Point());
                var unbadgedDetails = details.TransformToVisual(surface).TransformPoint(new Point());
                if (chip.Visibility != Visibility.Collapsed || badge.Text.Length != 0 ||
                    !Near(unbadgedTitle.Y, titlePos.Y) || !Near(unbadgedDetails.Y, detailsPos.Y))
                    throw new InvalidOperationException("HOME_COPY_LAYOUT_ABSENT_BADGE_CHANGED_TITLE_OR_ACTION");
                if (!surface.TryPresentSpotlight(first, null)) throw new InvalidOperationException("HOME_COPY_LAYOUT_BADGE_RESTORE");
                Console.WriteLine(FormattableString.Invariant(
                    $"VIORA_HOME_COPY_LAYOUT {width}x{height} gap={gap:F3} font={badge.FontSize:F3} unbadged=preserved"));
            }
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error.Message);
            Environment.ExitCode = 1;
        }
        finally
        {
            if (subclass) HomeCopyRemoveFixtureBounds(hwnd, HomeCopyFixtureBounds, 1);
            host?.Close();
            Exit();
        }

        static System.Collections.Generic.IEnumerable<DependencyObject> Descendants(DependencyObject node)
        {
            yield return node;
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++)
                foreach (var child in Descendants(VisualTreeHelper.GetChild(node, i))) yield return child;
        }

        static bool Near(double a, double b) => double.IsFinite(a) && Math.Abs(a - b) <= 1;
        static async Task Await(Func<bool> predicate, string problem)
        {
            for (int i = 0; i < 125; i++)
            {
                if (predicate()) return;
                await Task.Delay(40);
            }
            throw new TimeoutException(problem);
        }
    }

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate IntPtr HomeCopyNativeSubclass(IntPtr hwnd, uint message, UIntPtr wparam, IntPtr lparam,
        nuint id, nuint state);

    private static readonly HomeCopyNativeSubclass HomeCopyFixtureBounds = KeepHomeCopyWindowLargeEnough;

    [StructLayout(LayoutKind.Sequential)]
    private struct HomeCopyPoint { internal int X, Y; }
    [StructLayout(LayoutKind.Sequential)]
    private struct HomeCopyMinMax
    {
        internal HomeCopyPoint Reserved, MaxSize, MaxPosition, MinTrackSize, MaxTrackSize;
    }

    private static IntPtr KeepHomeCopyWindowLargeEnough(IntPtr hwnd, uint message, UIntPtr wparam, IntPtr lparam,
        nuint id, nuint state)
    {
        var result = HomeCopyDefaultProc(hwnd, message, wparam, lparam);
        if (message == 0x0024 && lparam != IntPtr.Zero) // WM_GETMINMAXINFO
        {
            var limits = Marshal.PtrToStructure<HomeCopyMinMax>(lparam);
            limits.MaxTrackSize.X = Math.Max(limits.MaxTrackSize.X, 4096);
            limits.MaxTrackSize.Y = Math.Max(limits.MaxTrackSize.Y, 4096);
            Marshal.StructureToPtr(limits, lparam, false);
        }
        return result;
    }

    [DllImport("comctl32.dll", EntryPoint = "SetWindowSubclass", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool HomeCopyAllowFixtureBounds(IntPtr hwnd, HomeCopyNativeSubclass callback, nuint id, nuint state);
    [DllImport("comctl32.dll", EntryPoint = "RemoveWindowSubclass", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool HomeCopyRemoveFixtureBounds(IntPtr hwnd, HomeCopyNativeSubclass callback, nuint id);
    [DllImport("comctl32.dll", EntryPoint = "DefSubclassProc", ExactSpelling = true)]
    private static extern IntPtr HomeCopyDefaultProc(IntPtr hwnd, uint message, UIntPtr wparam, IntPtr lparam);
    [DllImport("user32.dll", EntryPoint = "SetWindowPos", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool HomeCopyResizeOwnedWindow(IntPtr hwnd, IntPtr after, int x, int y, int cx, int cy, uint flags);
}
#endif
