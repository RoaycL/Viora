#if DEBUG
using System;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
using Windows.Graphics;
using Windows.UI;

namespace Viora.WinUI;

public partial class App
{
    private async void VerifyCaptionLayout()
    {
        Window? host = null;
        IntPtr hwnd = IntPtr.Zero;
        bool subclass = false;
        try
        {
            if (Environment.GetEnvironmentVariable("GITHUB_ACTIONS") != "true" ||
                Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT") != "github-hosted" ||
                Environment.GetEnvironmentVariable("GITHUB_REPOSITORY") != "RoaycL/Viora" ||
                Environment.GetEnvironmentVariable("GITHUB_REF") != "refs/heads/native/windows-home-caption-width-ci")
                throw new InvalidOperationException("CAPTION_PROBE_NOT_HOSTED");

            var fallback = new SolidColorBrush(Color.FromArgb(255, 33, 87, 156));
            static void Noop() { }
            string longZh = string.Concat(Enumerable.Repeat("这是一段很长的中文片库标题用于检查海报间距", 5));
            string longEn = string.Concat(Enumerable.Repeat("An exceptionally long English title for this synthetic media library fixture ", 5));
            var rail = new LegacyMediaPosterRail("最近入库", [
                new LegacyPoster(longZh, "短", null, fallback, null, Noop),
                new LegacyPoster("Short", longEn, null, fallback, null, Noop),
                new LegacyPoster(longEn, longZh, null, fallback, null, Noop),
                new LegacyPoster("短片", "OK", null, fallback, null, Noop),
            ]);
            var surface = new Grid();
            surface.Children.Add(rail);
            host = new Window { Title = "Viora synthetic caption layout", Content = surface };
            _window = host;
            hwnd = WinRT.Interop.WindowNative.GetWindowHandle(host);
            subclass = CaptionAllowFixtureBounds(hwnd, CaptionFixtureBounds, 1, 0);
            if (!subclass) throw new InvalidOperationException("CAPTION_PROBE_NATIVE_SIZING");
            host.Activate();

            var elements = (StackPanel)((ScrollViewer)((StackPanel)rail.Children[0]).Children[1]).Content;
            foreach (var (width, height) in new[] { (1600, 900), (960, 540), (1600, 900) })
            {
                await Await(() => rail.IsLoaded && rail.XamlRoot is not null, "CAPTION_PROBE_NO_XAML_ROOT");
                double dpi = rail.XamlRoot!.RasterizationScale;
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
                    if (!CaptionResizeOwnedWindow(hwnd, IntPtr.Zero, 0, 0,
                        requestedWidth + clientDecorationW, requestedHeight + clientDecorationH,
                        0x0016 /* NOSENDCHANGING absent; NOMOVE | NOZORDER | NOACTIVATE */))
                        throw new InvalidOperationException("CAPTION_PROBE_NATIVE_RESIZE");
                    await Task.Delay(250);
                    Size measured = rail.XamlRoot!.Size;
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
                    var actual = rail.XamlRoot!.Size;
                    var client = host.AppWindow.ClientSize;
                    throw new TimeoutException(FormattableString.Invariant(
                        $"CAPTION_PROBE_WINDOW_SIZE target={width}x{height} xaml={actual.Width}x{actual.Height} dpi={dpi} client={client.Width}x{client.Height}"));
                }
                // Decode-free visual fixture: let width, layout and trimmed events settle.
                await Task.Delay(160);

                double scale = Math.Max(.6, width / 2240d);
                double expected = 220 * scale, pitch = 244 * scale;
                double? previous = null;
                for (int i = 0; i < 4; i++)
                {
                    var slot = (StackPanel)elements.Children[i];
                    var button = (Button)slot.Children[0];
                    var title = (TextBlock)slot.Children[1];
                    var subtitle = (TextBlock)slot.Children[2];
                    double x = slot.TransformToVisual(elements).TransformPoint(new Point()).X;
                    if (!Near(slot.ActualWidth, expected) || !Near(button.ActualWidth, expected) ||
                        title.ActualWidth > expected + 1 || subtitle.ActualWidth > expected + 1 ||
                        previous is double prev && !Near(x - prev, pitch))
                        throw new InvalidOperationException(FormattableString.Invariant(
                            $"CAPTION_LAYOUT_REGRESSION {width}x{height} index={i} slot={slot.ActualWidth:F2} title={title.ActualWidth:F2} subtitle={subtitle.ActualWidth:F2} x={x:F2} expected={expected:F2}"));
                    if (title.IsTextTrimmed != (i is 0 or 2) || subtitle.IsTextTrimmed != (i is 1 or 2))
                        throw new InvalidOperationException($"CAPTION_LAYOUT_REGRESSION {width}x{height} index={i} " +
                            $"titleTrimmed={title.IsTextTrimmed} subtitleTrimmed={subtitle.IsTextTrimmed}");
                    previous = x;
                }
                Console.WriteLine(FormattableString.Invariant(
                    $"VIORA_CAPTION_LAYOUT {width}x{height} card={expected:F3} pitch={pitch:F3} trims=correct"));
            }
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error.Message);
            Environment.ExitCode = 1;
        }
        finally
        {
            if (subclass) CaptionRemoveFixtureBounds(hwnd, CaptionFixtureBounds, 1);
            host?.Close();
            Exit();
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
    private delegate IntPtr CaptionNativeSubclass(IntPtr hwnd, uint message, UIntPtr wparam, IntPtr lparam,
        nuint id, nuint state);

    private static readonly CaptionNativeSubclass CaptionFixtureBounds = KeepCaptionWindowLargeEnough;

    [StructLayout(LayoutKind.Sequential)]
    private struct CaptionPoint { internal int X, Y; }
    [StructLayout(LayoutKind.Sequential)]
    private struct CaptionMinMax
    {
        internal CaptionPoint Reserved, MaxSize, MaxPosition, MinTrackSize, MaxTrackSize;
    }

    private static IntPtr KeepCaptionWindowLargeEnough(IntPtr hwnd, uint message, UIntPtr wparam, IntPtr lparam,
        nuint id, nuint state)
    {
        var result = CaptionDefaultProc(hwnd, message, wparam, lparam);
        if (message == 0x0024 && lparam != IntPtr.Zero) // WM_GETMINMAXINFO
        {
            var limits = Marshal.PtrToStructure<CaptionMinMax>(lparam);
            limits.MaxTrackSize.X = Math.Max(limits.MaxTrackSize.X, 4096);
            limits.MaxTrackSize.Y = Math.Max(limits.MaxTrackSize.Y, 4096);
            Marshal.StructureToPtr(limits, lparam, false);
        }
        return result;
    }

    [DllImport("comctl32.dll", EntryPoint = "SetWindowSubclass", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CaptionAllowFixtureBounds(IntPtr hwnd, CaptionNativeSubclass callback, nuint id, nuint state);
    [DllImport("comctl32.dll", EntryPoint = "RemoveWindowSubclass", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CaptionRemoveFixtureBounds(IntPtr hwnd, CaptionNativeSubclass callback, nuint id);
    [DllImport("comctl32.dll", EntryPoint = "DefSubclassProc", ExactSpelling = true)]
    private static extern IntPtr CaptionDefaultProc(IntPtr hwnd, uint message, UIntPtr wparam, IntPtr lparam);
    [DllImport("user32.dll", EntryPoint = "SetWindowPos", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CaptionResizeOwnedWindow(IntPtr hwnd, IntPtr after, int x, int y, int cx, int cy, uint flags);
}
#endif
