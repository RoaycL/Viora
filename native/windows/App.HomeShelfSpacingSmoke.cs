#if DEBUG
using System;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
using Windows.UI;

namespace Viora.WinUI;

public partial class App
{
    private async void RunHomeShelfSpacingSmoke()
    {
        Window? host = null;
        IntPtr hwnd = IntPtr.Zero;
        bool subclass = false;
        try
        {
            RateSmokeInput.RequireHostedProcess();
            if (Environment.GetEnvironmentVariable("GITHUB_REF") != "refs/heads/native/windows-home-first-shelf-positive-restack-ci")
                throw new InvalidOperationException("The shelf proof is restricted to its disposable hosted branch.");
            var edge = Environment.GetEnvironmentVariable("VIORA_DEBUG_HOME_SHELF_LAYOUT") switch
            {
                "1" => 0d,
                "old" => 36d,
                _ => throw new InvalidOperationException("Expected the candidate or control lane."),
            };
            var stage = new Grid();
            host = new Window { Title = "Viora · synthetic first shelf spacing", Content = stage };
            _window = host;
            hwnd = WinRT.Interop.WindowNative.GetWindowHandle(host);
            subclass = ShelfProbeAllowFixtureBounds(hwnd, ShelfProbeFixtureBounds, 1, 0);
            if (!subclass) throw new InvalidOperationException("Cannot allow exact bounds for the owned HWND.");
            host.Activate();
            await WaitShelf(() => stage.IsLoaded && RateSmokeInput.OwnsForeground(hwnd), "hosted exact window");

            int pass = 0;
            foreach (var (width, height) in new[] { (1600, 900), (960, 540), (1600, 900) })
            {
                pass++;
                var xr = stage.XamlRoot ?? throw new InvalidOperationException("Missing actual XAML root.");
                if (xr.RasterizationScale != 1)
                    throw new InvalidOperationException("This parity measurement requires exact 96 DPI, not virtual raster scaling.");
                bool sized = false;
                for (int attempt = 0; attempt < 5; attempt++)
                {
                    var outer = host.AppWindow.Size;
                    var client = host.AppWindow.ClientSize;
                    if (!ShelfProbeResizeOwnedWindow(hwnd, IntPtr.Zero, 0, 0,
                        width + outer.Width - client.Width, height + outer.Height - client.Height,
                        0x0016 /* NOMOVE | NOZORDER | NOACTIVATE */))
                        throw new InvalidOperationException("Could not resize the private hosted HWND.");
                    await Task.Delay(180);
                    if (Math.Abs(xr.Size.Width - width) < .1 && Math.Abs(xr.Size.Height - height) < .1 &&
                        host.AppWindow.ClientSize is var measured && measured.Width == width && measured.Height == height)
                    {
                        sized = true;
                        break;
                    }
                }
                if (!sized) throw new InvalidOperationException($"No exact hosted {width}x{height} XAML and client bounds ({xr.Size}).");
                double scale = width == 1600 ? 1600d / 2240 : .6;
                foreach (int shape in new[] { 0, 1, 2, 3 })
                {
                    stage.Children.Clear();
                    var blue = new SolidColorBrush(Color.FromArgb(255, 30, 62, 96));
                    var green = new SolidColorBrush(Color.FromArgb(255, 30, 96, 62));
                    int opens = 0;
                    var original = new LegacyHomeSpotlight("夜航", null, null, blue, () => { opens++; }, SourceBadge: "最近入库");
                    var distinct = new LegacyHomeSpotlight("夜航", null, null, green, () => { opens += 10; }, SourceBadge: "片库");
                    LegacyHomePoster Tile(string title, LegacyHomeSpotlight spotlight) =>
                        new(new LegacyPoster(title, null, null, spotlight.Fallback, null, spotlight.OpenDetails), spotlight);
                    var emptyFirst = new LegacyHomeRail("hidden initial", []);
                    var firstTiles = Enumerable.Range(0, shape == 3 ? 8 : 2)
                        .Select(i => Tile(i == 0 ? "夜航" : $"synthetic card {i + 1}", i == 0 ? original : distinct)).ToArray();
                    var a = new LegacyHomeRail("最近入库", firstTiles);
                    var emptyBetween = new LegacyHomeRail("hidden between", []);
                    var b = new LegacyHomeRail("再看一部", [Tile("星图", distinct)]);
                    var sections = shape switch
                    {
                        0 => new[] { emptyFirst, emptyBetween },
                        1 => new[] { emptyFirst, a, emptyBetween },
                        _ => new[] { emptyFirst, a, emptyBetween, b },
                    };
                    var surface = new LegacyPopulatedHomeSurface(original, sections, deferSpotlight: true);
                    stage.Children.Add(surface);
                    var scroll = surface.Children.OfType<ScrollViewer>().Single();
                    var rows = (StackPanel)scroll.Content;
                    var hero = (Border)rows.Children[0];
                    var copy = (StackPanel)hero.Child;
                    var cta = copy.Children.OfType<Button>().Single();
                    var rails = rows.Children.OfType<LegacyMediaPosterRail>().ToArray();
                    if (rails.Length != Math.Min(2, shape)) throw new InvalidOperationException("Empty sections mounted a spacer or a shelf.");
                    await WaitShelf(() => surface.IsLoaded && cta.IsLoaded && cta.ActualHeight > 0 &&
                        (shape == 0 || RailHeader(rails[^1]).ActualHeight > 0), "mounted actual shelf layout");
                    await Task.Delay(75);
                    if (Math.Abs(scroll.VerticalOffset) > .01) throw new InvalidOperationException("Comparison must start at equal zero scroll.");
                    var heroY = At(hero, surface).Y;
                    double heroEnd = heroY + hero.ActualHeight;
                    var ctaAt = At(cta, surface);
                    AssertShelf(ctaAt.X, 176 * scale, "CTA X");
                    AssertShelf(ctaAt.Y + cta.ActualHeight, heroEnd - 56 * scale, "CTA bottom");
                    if (shape == 0)
                    {
                        Write(new { pass, width, height, shape, owner = 0, heroY, heroH = hero.ActualHeight,
                            rowH = rows.ActualHeight, ctaX = ctaAt.X, ctaY = ctaAt.Y, ctaH = cta.ActualHeight });
                        continue;
                    }

                    var row1 = rails[0];
                    var row2 = shape >= 2 ? rails[1] : null;
                    var first = RailSlots(row1);
                    if (first.Children.Count != (shape == 3 ? 8 : 2))
                        throw new InvalidOperationException("The first shelf did not mount the exact fixture capacity.");
                    var button1 = first.Children.OfType<StackPanel>().First().Children.OfType<Grid>().Single().Children.OfType<Button>().Single();
                    var button2 = first.Children.OfType<StackPanel>().Skip(1).First().Children.OfType<Grid>().Single().Children.OfType<Button>().Single();
                    for (int owner = 0; owner < 2; owner++)
                    {
                        if (owner == 1)
                        {
                            if (!surface.TryPresentSpotlight(distinct, null) || surface.TryPresentSpotlight(distinct with { }, null))
                                throw new InvalidOperationException("The synthetic same-title owners were not distinguished.");
                            // Changing an owned spotlight does not request focus, data, or scroll.
                            await Task.Delay(75);
                        }
                        var r1 = At(row1, surface);
                        var h1 = At(RailHeader(row1), surface);
                        var p1 = At(button1, surface);
                        var p2 = At(button2, surface);
                        double? secondY = row2 is null ? null : At(row2, surface).Y;
                        double? secondHeaderY = row2 is null ? null : At(RailHeader(row2), surface).Y;
                        double? secondGap = secondY - (r1.Y + row1.ActualHeight);
                        AssertShelf(r1.Y - heroEnd, edge * scale, "Hero to first actual shelf");
                        AssertShelf(h1.X, 176 * scale, "shelf title X");
                        AssertShelf(p1.X, 176 * scale, "first poster X");
                        AssertShelf(p2.X - p1.X, 244 * scale, "poster pitch, including gap");
                        AssertShelf(button1.ActualWidth, 220 * scale, "poster width");
                        if (secondGap is double inter) AssertShelf(inter, 36 * scale, "gap between the two real shelves");
                        if (Math.Abs(scroll.VerticalOffset) > .01 || opens != 0)
                            throw new InvalidOperationException("An owner or layout transition invoked an action or moved scroll.");
                        Write(new { pass, width, height, shape, owner, heroY, heroH = hero.ActualHeight,
                            ctaX = ctaAt.X, ctaY = ctaAt.Y, ctaH = cta.ActualHeight, firstY = r1.Y, firstH = row1.ActualHeight,
                            firstHeaderX = h1.X, firstHeaderY = h1.Y, firstPosterX = p1.X, firstPosterY = p1.Y,
                            pitch = p2.X - p1.X, posterW = button1.ActualWidth, posterCount = first.Children.Count, secondY, secondHeaderY, secondGap });
                    }
                    if (!surface.FocusFirstPoster(FocusState.Keyboard))
                        throw new InvalidOperationException("The real first shelf did not accept keyboard focus.");
                    await WaitShelf(() => ReferenceEquals(FocusManager.GetFocusedElement(xr), button1), "first actual poster focus");
                    if (opens != 0) throw new InvalidOperationException("Taking focus incorrectly activated a title.");
                }
            }
            Console.WriteLine("viora_hosted_first_shelf_layout=passed");
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            Environment.ExitCode = 1;
        }
        finally
        {
            if (subclass) ShelfProbeRemoveFixtureBounds(hwnd, ShelfProbeFixtureBounds, 1);
            host?.Close();
            Exit();
        }

        static TextBlock RailHeader(LegacyMediaPosterRail rail) =>
            ((StackPanel)rail.Children[0]).Children.OfType<TextBlock>().Single();
        static StackPanel RailSlots(LegacyMediaPosterRail rail) =>
            (StackPanel)((StackPanel)rail.Children[0]).Children.OfType<ScrollViewer>().Single().Content;
        static Point At(FrameworkElement item, UIElement reference) =>
            item.TransformToVisual(reference).TransformPoint(new Point());
        static void AssertShelf(double actual, double expected, string name)
        {
            if (!double.IsFinite(actual) || Math.Abs(actual - expected) > .9)
                throw new InvalidOperationException(FormattableString.Invariant($"{name}: {actual:F3} vs {expected:F3} DIP."));
        }
        static void Write(object measured) => Console.WriteLine("VIORA_SHELF_LAYOUT " + JsonSerializer.Serialize(measured));
    }

    private static async Task WaitShelf(Func<bool> predicate, string stage)
    {
        for (int i = 0; i < 125; i++)
        {
            if (predicate()) return;
            await Task.Delay(40);
        }
        throw new TimeoutException($"Exact shelf proof timed out at {stage}.");
    }

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate IntPtr ShelfProbeNativeSubclass(IntPtr hwnd, uint message, UIntPtr wparam, IntPtr lparam,
        nuint id, nuint state);

    private static readonly ShelfProbeNativeSubclass ShelfProbeFixtureBounds = KeepShelfProbeWindowLargeEnough;

    [StructLayout(LayoutKind.Sequential)]
    private struct ShelfProbePoint { internal int X, Y; }
    [StructLayout(LayoutKind.Sequential)]
    private struct ShelfProbeMinMax
    {
        internal ShelfProbePoint Reserved, MaxSize, MaxPosition, MinTrackSize, MaxTrackSize;
    }

    private static IntPtr KeepShelfProbeWindowLargeEnough(IntPtr hwnd, uint message, UIntPtr wparam, IntPtr lparam,
        nuint id, nuint state)
    {
        var result = ShelfProbeDefaultProc(hwnd, message, wparam, lparam);
        if (message == 0x0024 && lparam != IntPtr.Zero) // WM_GETMINMAXINFO
        {
            var limits = Marshal.PtrToStructure<ShelfProbeMinMax>(lparam);
            limits.MaxTrackSize.X = Math.Max(limits.MaxTrackSize.X, 4096);
            limits.MaxTrackSize.Y = Math.Max(limits.MaxTrackSize.Y, 4096);
            Marshal.StructureToPtr(limits, lparam, false);
        }
        return result;
    }

    [DllImport("comctl32.dll", EntryPoint = "SetWindowSubclass", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShelfProbeAllowFixtureBounds(IntPtr hwnd, ShelfProbeNativeSubclass callback, nuint id, nuint state);
    [DllImport("comctl32.dll", EntryPoint = "RemoveWindowSubclass", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShelfProbeRemoveFixtureBounds(IntPtr hwnd, ShelfProbeNativeSubclass callback, nuint id);
    [DllImport("comctl32.dll", EntryPoint = "DefSubclassProc", ExactSpelling = true)]
    private static extern IntPtr ShelfProbeDefaultProc(IntPtr hwnd, uint message, UIntPtr wparam, IntPtr lparam);
    [DllImport("user32.dll", EntryPoint = "SetWindowPos", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShelfProbeResizeOwnedWindow(IntPtr hwnd, IntPtr after, int x, int y, int cx, int cy, uint flags);
}
#endif
