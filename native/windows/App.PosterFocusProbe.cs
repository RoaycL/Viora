#if DEBUG
using System;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
using Windows.Graphics;
using Windows.UI;

namespace Viora.WinUI;

public partial class App
{
    private async void VerifyOwnedPosterFocus()
    {
        Window? host = null;
        IntPtr hwnd = IntPtr.Zero;
        bool subclass = false;
        try
        {
            if (Environment.GetEnvironmentVariable("GITHUB_ACTIONS") != "true" ||
                Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT") != "github-hosted" ||
                Environment.GetEnvironmentVariable("GITHUB_REPOSITORY") != "RoaycL/Viora" ||
                Environment.GetEnvironmentVariable("GITHUB_REF") != "refs/heads/native/windows-home-poster-focus-ci")
                throw new InvalidOperationException("POSTER_FOCUS_PROBE_NOT_HOSTED");

            var fallback = new SolidColorBrush(Color.FromArgb(255, 33, 87, 156));
            static void Noop() { }
            int preview = 0;
            var rail = new LegacyMediaPosterRail("最近入库", [
                new LegacyPoster("第一张", "第一行", null, fallback, null, Noop, () => preview++),
                new LegacyPoster("第二张", "第二行", null, fallback, null, Noop),
            ]) { Margin = new Thickness(92, 64, 48, 24), VerticalAlignment = VerticalAlignment.Top };
            var sentinel = new Button { Content = "Own focus", Margin = new Thickness(10), VerticalAlignment = VerticalAlignment.Top,
                HorizontalAlignment = HorizontalAlignment.Left };
            var surface = new Grid { Background = new SolidColorBrush(Color.FromArgb(255, 176, 176, 176)) };
            surface.Children.Add(rail);
            surface.Children.Add(sentinel);
            host = new Window { Title = "Viora synthetic poster focus layout", Content = surface };
            _window = host;
            hwnd = WinRT.Interop.WindowNative.GetWindowHandle(host);
            subclass = PosterFocusAllowFixtureBounds(hwnd, PosterFocusFixtureBounds, 1, 0);
            if (!subclass) throw new InvalidOperationException("POSTER_FOCUS_PROBE_NATIVE_SIZING");
            host.Activate();

            var elements = (StackPanel)((ScrollViewer)((StackPanel)rail.Children[0]).Children[1]).Content;
            foreach (var (width, height) in new[] { (1600, 900), (960, 540), (1600, 900) })
            {
                await Await(() => rail.IsLoaded && rail.XamlRoot is not null, "POSTER_FOCUS_PROBE_NO_XAML_ROOT");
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
                    if (!PosterFocusResizeOwnedWindow(hwnd, IntPtr.Zero, 0, 0,
                        requestedWidth + clientDecorationW, requestedHeight + clientDecorationH,
                        0x0016 /* NOSENDCHANGING absent; NOMOVE | NOZORDER | NOACTIVATE */))
                        throw new InvalidOperationException("POSTER_FOCUS_PROBE_NATIVE_RESIZE");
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
                        $"POSTER_FOCUS_PROBE_WINDOW_SIZE target={width}x{height} xaml={actual.Width}x{actual.Height} dpi={dpi} client={client.Width}x{client.Height}"));
                }
                var first = (StackPanel)elements.Children[0];
                var next = (StackPanel)elements.Children[1];
                var frame = (Grid)first.Children[0];
                var poster = (Button)frame.Children[1];
                var caption = (TextBlock)first.Children[1];
                double scale = Math.Max(.6, width / 2240d);
                double expected = 220 * scale, pitch = 244 * scale;
                var position = first.TransformToVisual(surface).TransformPoint(new Point());
                double nextX = next.TransformToVisual(surface).TransformPoint(new Point()).X;
                if (!Near(poster.ActualWidth, expected) || !Near(first.ActualWidth, expected) ||
                    !Near(nextX - position.X, pitch) || !Near(position.X, 92))
                    throw new InvalidOperationException(FormattableString.Invariant(
                        $"POSTER_FOCUS_PROBE_FOOTPRINT w={width} left={position.X:F2} actual={first.ActualWidth:F2} pitch={nextX - position.X:F2}"));
                var captionBefore = caption.TransformToVisual(surface).TransformPoint(new Point());
                double midY = position.Y + 165 * scale;
                double shadowX = position.X - 11 * scale;
                if (!sentinel.Focus(FocusState.Programmatic))
                    throw new InvalidOperationException("POSTER_FOCUS_PROBE_SENTINEL");
                MoveWithin(24, 38);
                await Await(() => Math.Abs(((ScaleTransform)frame.RenderTransform).ScaleX - 1) < .002, "POSTER_FOCUS_PROBE_REST_SCALE");

                uint background = 0;
                await Await(() => TryPixel(shadowX, midY, out background) && Neutral(background),
                    "POSTER_FOCUS_PROBE_REST_PIXEL");
                 LegacyMediaPosterRail.OwnedFixtureMotion = false;
                if (!poster.Focus(FocusState.Keyboard))
                    throw new InvalidOperationException("POSTER_FOCUS_PROBE_REDUCED_FOCUS");
                await Await(() => TryFindRestRing() && TryPixel(shadowX, midY, out uint reduced) &&
                    Neutral(reduced) && Math.Abs(ColorChannel(background) - ColorChannel(reduced)) <= 2,
                    "POSTER_FOCUS_PROBE_REDUCED_PAINT");
                if (Math.Abs(((ScaleTransform)frame.RenderTransform).ScaleX - 1) > .002 ||
                    !TryPixel(position.X - 2 / dpi, midY, out uint reducedOutside) ||
                    !Neutral(reducedOutside) || Math.Abs(ColorChannel(background) - ColorChannel(reducedOutside)) > 3)
                    throw new InvalidOperationException("POSTER_FOCUS_PROBE_REDUCED_SCALE");

                if (!sentinel.Focus(FocusState.Programmatic))
                    throw new InvalidOperationException("POSTER_FOCUS_PROBE_REDUCED_RESET");
                LegacyMediaPosterRail.OwnedFixtureMotion = true;
                if (!poster.Focus(FocusState.Keyboard))
                    throw new InvalidOperationException("POSTER_FOCUS_PROBE_KEYBOARD");
                await Await(() => Math.Abs(((ScaleTransform)frame.RenderTransform).ScaleX - 1.04) < .002, "POSTER_FOCUS_PROBE_KEYBOARD_SCALE");
                double sampledRingX = 0;
                uint paintedShadow = 0;
                try { await Await(() => TryFindRing(out sampledRingX), "POSTER_FOCUS_PROBE_KEYBOARD_WHITE_RING"); }
                catch (TimeoutException)
                {
                    var transformed = frame.TransformToVisual(surface).TransformPoint(new Point());
                    var observed = Enumerable.Range(-8, 14).Select(step =>
                        TryPixel(position.X + step / dpi, midY, out uint color) ? color.ToString("X6") : "none");
                    throw new TimeoutException(FormattableString.Invariant(
                        $"POSTER_FOCUS_PROBE_KEYBOARD_WHITE_RING {width}x{height} left={position.X:F2} transformed={transformed.X:F2},{transformed.Y:F2} dpi={dpi:F2} scale={((ScaleTransform)frame.RenderTransform).ScaleX:F3} ring={((Border)((Grid)poster.Content).Children.Last()).BorderThickness.Left:F2} colors={string.Join(',', observed)}"));
                }
                await Await(() => TryPixel(shadowX, midY, out paintedShadow) && Neutral(paintedShadow) &&
                    ColorChannel(background) - ColorChannel(paintedShadow) >= 3, "POSTER_FOCUS_PROBE_KEYBOARD_SHADOW");
                if (!ReferenceEquals(FocusManager.GetFocusedElement(rail.XamlRoot), poster) ||
                    !Near(caption.TransformToVisual(surface).TransformPoint(new Point()).X, captionBefore.X) ||
                    !Near(caption.TransformToVisual(surface).TransformPoint(new Point()).Y, captionBefore.Y) ||
                    !Near(next.TransformToVisual(surface).TransformPoint(new Point()).X, nextX))
                    throw new InvalidOperationException("POSTER_FOCUS_PROBE_MOVED_LAYOUT");

                if (!sentinel.Focus(FocusState.Programmatic))
                    throw new InvalidOperationException("POSTER_FOCUS_PROBE_RESET_FOCUS");
                var previewBeforeHover = preview;
                MoveWithin(position.X + 80 * scale, midY);
                await Await(() => Math.Abs(((ScaleTransform)frame.RenderTransform).ScaleX - 1.04) < .002,
                    "POSTER_FOCUS_PROBE_HOVER_SCALE");
                await Await(() => TryFindRing(out _), "POSTER_FOCUS_PROBE_HOVER_WHITE_RING");
                if (!ReferenceEquals(FocusManager.GetFocusedElement(rail.XamlRoot), sentinel) || preview != previewBeforeHover)
                    throw new InvalidOperationException("POSTER_FOCUS_PROBE_HOVER_CHANGED_FOCUS_OR_PREVIEW");
                MoveWithin(24, 38);
                await Await(() => Math.Abs(((ScaleTransform)frame.RenderTransform).ScaleX - 1) < .002 && !TryFindRing(out _),
                    "POSTER_FOCUS_PROBE_HOVER_RECOVERY");

                Console.WriteLine(FormattableString.Invariant(
                    $"VIORA_POSTER_FOCUS {width}x{height} pitch={pitch:F3} ringOverflow={position.X - sampledRingX:F2} shadowDelta={ColorChannel(background) - ColorChannel(paintedShadow)} reduced=verified keyboard=verified hover=visual-only"));

                bool TryFindRestRing()
                {
                    for (int step = 0; step < 4; step++)
                    {
                        if (TryPixel(position.X + step / dpi, midY, out uint color) && LooksLikeWhiteRing(color)) return true;
                    }
                    return false;
                }

                bool TryFindRing(out double x)
                {
                    for (int step = 0; step <= 6; step++)
                    {
                        x = position.X - 4.4 * scale + step / dpi;
                        if (x > position.X - 1.2 / dpi) break; // don't round back onto the unscaled ring
                        if (TryPixel(x, midY, out uint color) && LooksLikeWhiteRing(color)) return true;
                    }
                    x = 0;
                    return false;
                }

                void MoveWithin(double x, double y)
                {
                    if (!OwnedPoint(x, y, out var point) || !PosterFocusSetCursorPos(point.X, point.Y))
                        throw new InvalidOperationException("POSTER_FOCUS_PROBE_MOUSE_NOT_OWNED");
                }

                bool TryPixel(double x, double y, out uint color)
                {
                    color = 0;
                    if (!OwnedPoint(x, y, out var point)) return false;
                    var dc = PosterFocusGetDC(IntPtr.Zero);
                    if (dc == IntPtr.Zero) return false;
                    try
                    {
                        color = PosterFocusGetPixel(dc, point.X, point.Y);
                        return color != uint.MaxValue;
                    }
                    finally { PosterFocusReleaseDC(IntPtr.Zero, dc); }
                }

                bool OwnedPoint(double x, double y, out PosterFocusPoint point)
                {
                    point = new PosterFocusPoint { X = (int)Math.Round(x * dpi), Y = (int)Math.Round(y * dpi) };
                    return PosterFocusForeground() == hwnd && PosterFocusClientToScreen(hwnd, ref point) &&
                        PosterFocusRoot(PosterFocusWindowAt(point), 2) == hwnd;
                }

                // A 1.2 DIP outline can occupy two antialiased physical pixels
                // without either becoming pure white. Test both opacity and
                // color direction relative to the known synthetic poster blue.
                static bool LooksLikeWhiteRing(uint color)
                {
                    double r = (ColorChannel(color) - 33) / 222d;
                    double g = (ColorChannel(color >> 8) - 87) / 168d;
                    double b = (ColorChannel(color >> 16) - 156) / 99d;
                    double min = Math.Min(r, Math.Min(g, b)), max = Math.Max(r, Math.Max(g, b));
                    return min >= .34 && max - min <= .18;
                }
                static int ColorChannel(uint channel) => (int)(channel & 255);
                static bool Neutral(uint color) =>
                    Math.Abs(ColorChannel(color) - ColorChannel(color >> 8)) <= 4 &&
                    Math.Abs(ColorChannel(color) - ColorChannel(color >> 16)) <= 4;
            }
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error.Message);
            Environment.ExitCode = 1;
        }
        finally
        {
            LegacyMediaPosterRail.OwnedFixtureMotion = null;
            if (subclass) PosterFocusRemoveFixtureBounds(hwnd, PosterFocusFixtureBounds, 1);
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
    private delegate IntPtr PosterFocusNativeSubclass(IntPtr hwnd, uint message, UIntPtr wparam, IntPtr lparam,
        nuint id, nuint state);

    private static readonly PosterFocusNativeSubclass PosterFocusFixtureBounds = KeepPosterFocusWindowLargeEnough;

    [StructLayout(LayoutKind.Sequential)]
    private struct PosterFocusPoint { internal int X, Y; }
    [StructLayout(LayoutKind.Sequential)]
    private struct PosterFocusMinMax
    {
        internal PosterFocusPoint Reserved, MaxSize, MaxPosition, MinTrackSize, MaxTrackSize;
    }

    private static IntPtr KeepPosterFocusWindowLargeEnough(IntPtr hwnd, uint message, UIntPtr wparam, IntPtr lparam,
        nuint id, nuint state)
    {
        var result = PosterFocusDefaultProc(hwnd, message, wparam, lparam);
        if (message == 0x0024 && lparam != IntPtr.Zero) // WM_GETMINMAXINFO
        {
            var limits = Marshal.PtrToStructure<PosterFocusMinMax>(lparam);
            limits.MaxTrackSize.X = Math.Max(limits.MaxTrackSize.X, 4096);
            limits.MaxTrackSize.Y = Math.Max(limits.MaxTrackSize.Y, 4096);
            Marshal.StructureToPtr(limits, lparam, false);
        }
        return result;
    }

    [DllImport("comctl32.dll", EntryPoint = "SetWindowSubclass", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PosterFocusAllowFixtureBounds(IntPtr hwnd, PosterFocusNativeSubclass callback, nuint id, nuint state);
    [DllImport("comctl32.dll", EntryPoint = "RemoveWindowSubclass", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PosterFocusRemoveFixtureBounds(IntPtr hwnd, PosterFocusNativeSubclass callback, nuint id);
    [DllImport("comctl32.dll", EntryPoint = "DefSubclassProc", ExactSpelling = true)]
    private static extern IntPtr PosterFocusDefaultProc(IntPtr hwnd, uint message, UIntPtr wparam, IntPtr lparam);
    [DllImport("user32.dll", EntryPoint = "SetWindowPos", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PosterFocusResizeOwnedWindow(IntPtr hwnd, IntPtr after, int x, int y, int cx, int cy, uint flags);

    [DllImport("user32.dll", EntryPoint = "GetForegroundWindow", ExactSpelling = true)]
    private static extern IntPtr PosterFocusForeground();
    [DllImport("user32.dll", EntryPoint = "ClientToScreen", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PosterFocusClientToScreen(IntPtr hwnd, ref PosterFocusPoint point);
    [DllImport("user32.dll", EntryPoint = "WindowFromPoint", ExactSpelling = true)]
    private static extern IntPtr PosterFocusWindowAt(PosterFocusPoint point);
    [DllImport("user32.dll", EntryPoint = "GetAncestor", ExactSpelling = true)]
    private static extern IntPtr PosterFocusRoot(IntPtr hwnd, uint flags);
    [DllImport("user32.dll", EntryPoint = "GetDC", ExactSpelling = true)]
    private static extern IntPtr PosterFocusGetDC(IntPtr hwnd);
    [DllImport("user32.dll", EntryPoint = "ReleaseDC", ExactSpelling = true)]
    private static extern int PosterFocusReleaseDC(IntPtr hwnd, IntPtr dc);
    [DllImport("gdi32.dll", EntryPoint = "GetPixel", ExactSpelling = true)]
    private static extern uint PosterFocusGetPixel(IntPtr dc, int x, int y);
    [DllImport("user32.dll", EntryPoint = "SetCursorPos", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PosterFocusSetCursorPos(int x, int y);
}
#endif
