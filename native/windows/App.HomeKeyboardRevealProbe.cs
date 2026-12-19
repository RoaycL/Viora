#if DEBUG
using System;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
using Windows.System;
using Windows.UI;

namespace Viora.WinUI;

public partial class App
{
    private async void VerifyOwnedHomeReveal()
    {
        Window? host = null;
        var hwnd = IntPtr.Zero;
        bool subclass = false, motion = true;
        EventHandler<GettingFocusEventArgs>? nativeFocus = null;
        var shell = new Grid();
        LegacyPopulatedHomeSurface? active = null;
        try
        {
            if (Environment.GetEnvironmentVariable("GITHUB_ACTIONS") != "true" ||
                Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT") != "github-hosted" ||
                Environment.GetEnvironmentVariable("GITHUB_REPOSITORY") != "RoaycL/Viora" ||
                Environment.GetEnvironmentVariable("GITHUB_REF") is not
                    ("refs/heads/native/windows-home-keyboard-retarget-red-ci" or
                     "refs/heads/native/windows-home-keyboard-retarget-ci"))
                throw new InvalidOperationException("HOME_REVEAL_NOT_HOSTED");
            shell.Background = new SolidColorBrush(Color.FromArgb(255, 7, 8, 11));
            shell.AddHandler(UIElement.PreviewKeyDownEvent,
                new KeyEventHandler((_, args) => active?.ObserveFixtureRevealKey(args)), true);
            shell.AddHandler(UIElement.PointerMovedEvent,
                new PointerEventHandler((_, _) => active?.CancelFixtureKeyboardReveal()), true);
            shell.AddHandler(UIElement.PointerWheelChangedEvent,
                new PointerEventHandler((_, _) => active?.CancelFixtureKeyboardReveal()), true);
            nativeFocus = (_, args) =>
            {
                if (args.NewFocusedElement is DependencyObject next) active?.ObserveFixtureRevealFocus(next);
            };
            FocusManager.GettingFocus += nativeFocus;

            var fallback = new SolidColorBrush(Color.FromArgb(255, 28, 63, 101));
            static void Noop() { }
            LegacyHomePoster Item() => new(new LegacyPoster("夜航", null, null, fallback, null, Noop),
                new LegacyHomeSpotlight("夜航", null, null, fallback, Noop));
            // Ample admitted-control models only in this independent harness,
            // not a padding or content change to the normal three-item Home.
            var models = Enumerable.Range(0, 4).Select(i => new[] { Item(), Item(), Item() }).ToArray();
            LegacyPopulatedHomeSurface Build()
            {
                var next = new LegacyPopulatedHomeSurface(models[0][0].Spotlight, models.Select((items, i) =>
                    new LegacyHomeRail($"合成片库 {i}", items)).ToArray(), deferSpotlight: true);
                next.EnableFixtureKeyboardReveal(() => ReferenceEquals(active, next) &&
                    shell.Children.Contains(next), () => motion);
                return next;
            }
            active = Build();
            shell.Children.Add(active);
            host = new Window { Title = "Viora owned keyboard reveal", Content = shell };
            _window = host;
            hwnd = WinRT.Interop.WindowNative.GetWindowHandle(host);
            subclass = HomeRevealAllowFixtureBounds(hwnd, HomeRevealFixtureBounds, 1, 0);
            if (!subclass) throw new InvalidOperationException("HOME_REVEAL_FIXTURE_SIZING");
            host.Activate();

            foreach (var (width, height) in new[] { (1600, 900), (960, 540) })
            {
                var view = active!;
                await Resize(view, width, height);
                var scroll = view.Children.OfType<ScrollViewer>().Single();
                var stack = (StackPanel)scroll.Content;
                var first = view.FixturePointerTarget(models[0][0])!;
                var second = view.FixturePointerTarget(models[0][1])!;
                var third = view.FixturePointerTarget(models[0][2])!;
                var nextRow = view.FixturePointerTarget(models[1][0])!;
                var hero = view.FixtureHeroTarget;
                bool IsFocused(Button target) => ReferenceEquals(FocusManager.GetFocusedElement(view.XamlRoot), target)
                    && target.FocusState == FocusState.Keyboard;
                double Objective(int i)
                {
                    var item = (FrameworkElement)stack.Children[i];
                    // Independent actual element origin/height; no old design
                    // pixel or hardcoded absolute target in the assertion.
                    double y = item.TransformToVisual(stack).TransformPoint(new Point(0, 0)).Y + stack.Margin.Top;
                    return Math.Clamp(y - .32 * (scroll.ViewportHeight - item.ActualHeight), 0, scroll.ScrollableHeight);
                }

                if (!hero.Focus(FocusState.Keyboard)) throw new InvalidOperationException("No initial keyboard hero focus.");
                scroll.ChangeView(null, 0, null, true);
                await Await(() => IsFocused(hero) && scroll.VerticalOffset < .6 && first.IsLoaded && scroll.ViewportHeight > 0,
                    "Initial exact hero/zero.");
                double expected = Objective(1), row2 = Objective(2);
                if (expected < 100 || row2 < expected + 50 || !(scroll.ScrollableHeight > row2))
                    throw new InvalidOperationException("Actual viewport geometry cannot distinguish the reveal rule.");
                motion = true;
                long started = Stopwatch.GetTimestamp();
                Key(VirtualKey.Down);
                await Await(() => IsFocused(first) && scroll.VerticalOffset > 2 && scroll.VerticalOffset < expected - 3,
                    "Actual Down did not show an intermediate animated row offset.");
                await Await(() => IsFocused(first) && Near(scroll.VerticalOffset, expected), "Actual Down settle mismatch.");
                double animatedMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                if (animatedMs < 150) throw new InvalidOperationException("Motion-enabled route did not animate.");
                await Task.Delay(60);
                double measured = scroll.VerticalOffset;

                Key(VirtualKey.Right);
                await Await(() => IsFocused(second), "Right did not change exact same-name focus within the row.");
                await Task.Delay(110);
                if (!Near(scroll.VerticalOffset, measured)) throw new InvalidOperationException("Right changed outer vertical scroll.");
                Key(VirtualKey.Left);
                await Await(() => IsFocused(first), "Left did not restore the exact first same-name control.");
                await Task.Delay(110);
                if (!Near(scroll.VerticalOffset, measured)) throw new InvalidOperationException("Left changed outer vertical scroll.");
                Key(VirtualKey.Right);
                await Await(() => IsFocused(second), "Could not establish the remembered same-title card.");

                motion = false;
                started = Stopwatch.GetTimestamp();
                Key(VirtualKey.Up);
                await Await(() => IsFocused(hero) && scroll.VerticalOffset < .6, "Reduced motion Up did not reach row zero.");
                double reducedMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                if (reducedMs >= 190) throw new InvalidOperationException("Reduced-motion route did not jump.");
                Key(VirtualKey.Down);
                await Await(() => IsFocused(second) && Near(scroll.VerticalOffset, expected),
                    "Down did not resume exact remembered same-title identity.");
                Key(VirtualKey.Down);
                await Await(() => IsFocused(nextRow) && Near(scroll.VerticalOffset, row2),
                    "Second real row used something other than the actual viewport.");

                Key(VirtualKey.Up);
                await Await(() => IsFocused(second) && Near(scroll.VerticalOffset, expected), "Up did not restore the remembered row card.");
                Key(VirtualKey.Up);
                await Await(() => IsFocused(hero) && scroll.VerticalOffset < .6, "Could not reset to Hero.");
                motion = true;
                Key(VirtualKey.Down);
                await Await(() => IsFocused(second) && scroll.VerticalOffset > 5 && scroll.VerticalOffset < expected * .7,
                    "Retarget setup never revealed an intermediate offset.");
                Key(VirtualKey.Left);
                await Await(() => IsFocused(first), "Genuine Left did not change focus during reveal.");
                await Await(() => IsFocused(first) && Near(scroll.VerticalOffset, expected),
                    $"REVEAL_RETARGET_LEFT_DID_NOT_REACH_ROW {width}x{height}; actual={scroll.VerticalOffset:F2} expected={expected:F2}");
                await Task.Delay(50);
                if (!Near(scroll.VerticalOffset, expected)) throw new InvalidOperationException("Left endpoint was unstable.");

                Key(VirtualKey.Up);
                await Await(() => IsFocused(hero) && scroll.VerticalOffset < .6,
                    "Could not reset to Hero for the Right retarget.");
                Key(VirtualKey.Down);
                await Await(() => IsFocused(first) && scroll.VerticalOffset > 5 && scroll.VerticalOffset < expected * .7,
                    "Right retarget setup never revealed an intermediate offset.");
                Key(VirtualKey.Right);
                await Await(() => IsFocused(second), "First Right did not select the second same-name card.");
                Key(VirtualKey.Right);
                await Await(() => IsFocused(third), "Second Right did not select the third same-name card.");
                Key(VirtualKey.Right); // at the trailing edge, neither focus nor Y retargets elsewhere
                await Await(() => IsFocused(third) && Near(scroll.VerticalOffset, expected), "Right lost exact focus or the row endpoint.");
                await Task.Delay(100);
                if (!IsFocused(third) || !Near(scroll.VerticalOffset, expected))
                    throw new InvalidOperationException("Trailing Right did not preserve exact focus and settled offset.");

                Key(VirtualKey.Up);
                await Await(() => IsFocused(hero) && scroll.VerticalOffset < .6, "Could not reset to Hero for vertical takeover.");
                Key(VirtualKey.Down);
                await Await(() => IsFocused(third) && scroll.VerticalOffset > 5 && scroll.VerticalOffset < expected * .7,
                    "New-row takeover setup never revealed an intermediate offset.");
                Key(VirtualKey.Down);
                await Await(() => IsFocused(nextRow) && Near(scroll.VerticalOffset, row2),
                    "New row did not cancel the older vertical endpoint and settle its own.");
                await Task.Delay(100);
                if (!IsFocused(nextRow) || !Near(scroll.VerticalOffset, row2))
                    throw new InvalidOperationException("Canceled row wrote its old endpoint.");

                // A real wheel still scrolls freely without stealing focus.
                var center = new Point(scroll.ViewportWidth * .56, scroll.ViewportHeight * .71);
                double beforeWheel = scroll.VerticalOffset;
                Wheel(center, view.XamlRoot.RasterizationScale);
                await Await(() => scroll.VerticalOffset > beforeWheel + 4 && IsFocused(nextRow),
                    "Manual wheel was swallowed or stole focus.");
                Console.WriteLine(FormattableString.Invariant(
                    $"VIORA_HOME_REVEAL {width}x{height} viewport={scroll.ViewportHeight:F3} extent={scroll.ExtentHeight:F3} max={scroll.ScrollableHeight:F3} row1 expected={expected:F3} observed={measured:F3} row2={row2:F3} animatedMs={animatedMs:F1} reducedMs={reducedMs:F1} exactFocus=yes retarget=yes newRow=yes wheel=yes"));

                // Retire a real mounted Home during a nonzero reveal, without
                // directly clearing its plan from the test.
                await Task.Delay(400); // let the ordinary native wheel inertia finish
                Key(VirtualKey.Up);
                await Await(() => IsFocused(third) && scroll.VerticalOffset > expected + 4 &&
                    scroll.VerticalOffset < beforeWheel + 10, "Retirement never observed the old owner still in motion.");
                shell.Children.Remove(view);
                active = Build();
                shell.Children.Add(active);
                var fresh = active!;
                await Await(() => !view.IsLoaded && fresh.IsLoaded &&
                    fresh.Children.OfType<ScrollViewer>().Single().VerticalOffset < .6, "Retired scroll leaked to next mounted Home.");
            }
            Console.WriteLine("VIORA_HOME_REVEAL_RETIRE=passed");
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            Environment.ExitCode = 1;
        }
        finally
        {
            if (nativeFocus is not null) FocusManager.GettingFocus -= nativeFocus;
            if (subclass) HomeRevealRemoveFixtureBounds(hwnd, HomeRevealFixtureBounds, 1);
            host?.Close();
            Exit();
        }

        async Task Resize(LegacyPopulatedHomeSurface view, int width, int height)
        {
            await Await(() => view.IsLoaded && view.XamlRoot is not null, "Owned viewport has no XamlRoot.");
            double dpi = view.XamlRoot!.RasterizationScale;
            int wantW = (int)Math.Round(width * dpi), wantH = (int)Math.Round(height * dpi);
            for (int i = 0; i < 6; ++i)
            {
                var outer = host!.AppWindow.Size;
                var inner = host.AppWindow.ClientSize;
                if (!HomeRevealResizeOwnedWindow(hwnd, IntPtr.Zero, 8, 8, wantW + outer.Width - inner.Width,
                    wantH + outer.Height - inner.Height, 0x0014))
                    throw new InvalidOperationException("Cannot resize owned keyboard fixture.");
                await Task.Delay(180);
                var size = view.XamlRoot.Size;
                if (Math.Abs(size.Width - width) < 1 && Math.Abs(size.Height - height) < 1) return;
                wantW += (int)Math.Round((width - size.Width) * dpi);
                wantH += (int)Math.Round((height - size.Height) * dpi);
            }
            throw new InvalidOperationException($"Wrong owned client for {width}x{height}.");
        }

        void Key(VirtualKey key)
        {
            if (HomeRevealForeground() != hwnd) throw new InvalidOperationException("Wrong foreground HWND for keys.");
            HomeRevealInput Make(uint flags) => new() { Type = 1, Data = new HomeRevealData {
                Key = new HomeRevealKey { Code = (ushort)key, Flags = flags }
            } };
            int size = Marshal.SizeOf<HomeRevealInput>();
            uint sent = HomeRevealSend(2, [Make(0), Make(2)], size);
            if (sent != 2)
            {
                if (sent == 1 && HomeRevealForeground() == hwnd) _ = HomeRevealSend(1, [Make(2)], size);
                throw new InvalidOperationException("Hosted synthetic keyboard input was rejected.");
            }
        }

        void Wheel(Point dip, double dpi)
        {
            if (HomeRevealForeground() != hwnd) throw new InvalidOperationException("Wrong foreground HWND for wheel.");
            var at = new HomeRevealPoint { X = (int)Math.Round(dip.X * dpi), Y = (int)Math.Round(dip.Y * dpi) };
            if (!HomeRevealClientToScreen(hwnd, ref at) || HomeRevealAncestor(HomeRevealWindowAt(at), 2) != hwnd ||
                !HomeRevealSetCursor(at.X, at.Y)) throw new InvalidOperationException("Wheel target is not on the owned screen.");
            var input = new HomeRevealInput { Data = new HomeRevealData {
                Mouse = new HomeRevealMouse { Delta = unchecked((uint)-120), Flags = 0x800 }
            } };
            if (HomeRevealSend(1, [input], Marshal.SizeOf<HomeRevealInput>()) != 1)
                throw new InvalidOperationException("Hosted synthetic wheel was rejected.");
        }

        static bool Near(double a, double b) => double.IsFinite(a) && Math.Abs(a - b) < .9;
        static async Task Await(Func<bool> ready, string reason)
        {
            var timer = Stopwatch.StartNew();
            while (!ready())
            {
                if (timer.Elapsed > TimeSpan.FromSeconds(4)) throw new TimeoutException(reason);
                await Task.Delay(12);
            }
        }
    }

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate IntPtr HomeRevealNativeSubclass(IntPtr hwnd, uint message, UIntPtr wparam, IntPtr lparam,
        nuint id, nuint state);

    private static readonly HomeRevealNativeSubclass HomeRevealFixtureBounds = KeepHomeRevealWindowLargeEnough;

    [StructLayout(LayoutKind.Sequential)]
    private struct HomeRevealPoint { internal int X, Y; }
    [StructLayout(LayoutKind.Sequential)]
    private struct HomeRevealMinMax
    {
        internal HomeRevealPoint Reserved, MaxSize, MaxPosition, MinTrackSize, MaxTrackSize;
    }

    private static IntPtr KeepHomeRevealWindowLargeEnough(IntPtr hwnd, uint message, UIntPtr wparam, IntPtr lparam,
        nuint id, nuint state)
    {
        var result = HomeRevealDefaultProc(hwnd, message, wparam, lparam);
        if (message == 0x0024 && lparam != IntPtr.Zero) // WM_GETMINMAXINFO
        {
            var limits = Marshal.PtrToStructure<HomeRevealMinMax>(lparam);
            limits.MaxTrackSize.X = Math.Max(limits.MaxTrackSize.X, 4096);
            limits.MaxTrackSize.Y = Math.Max(limits.MaxTrackSize.Y, 4096);
            Marshal.StructureToPtr(limits, lparam, false);
        }
        return result;
    }

    [DllImport("comctl32.dll", EntryPoint = "SetWindowSubclass", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool HomeRevealAllowFixtureBounds(IntPtr hwnd, HomeRevealNativeSubclass callback, nuint id, nuint state);
    [DllImport("comctl32.dll", EntryPoint = "RemoveWindowSubclass", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool HomeRevealRemoveFixtureBounds(IntPtr hwnd, HomeRevealNativeSubclass callback, nuint id);
    [DllImport("comctl32.dll", EntryPoint = "DefSubclassProc", ExactSpelling = true)]
    private static extern IntPtr HomeRevealDefaultProc(IntPtr hwnd, uint message, UIntPtr wparam, IntPtr lparam);
    [DllImport("user32.dll", EntryPoint = "SetWindowPos", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool HomeRevealResizeOwnedWindow(IntPtr hwnd, IntPtr after, int x, int y, int cx, int cy, uint flags);
    [StructLayout(LayoutKind.Sequential)]
    private struct HomeRevealInput { internal uint Type; internal HomeRevealData Data; }

    [StructLayout(LayoutKind.Explicit)]
    private struct HomeRevealData
    {
        [FieldOffset(0)] internal HomeRevealKey Key;
        [FieldOffset(0)] internal HomeRevealMouse Mouse;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct HomeRevealKey
    {
        internal ushort Code, Scan;
        internal uint Flags, Time;
        internal UIntPtr Extra;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct HomeRevealMouse
    {
        internal int X, Y;
        internal uint Delta, Flags, Time;
        internal UIntPtr Extra;
    }

    [DllImport("user32.dll", EntryPoint = "SendInput", ExactSpelling = true)]
    private static extern uint HomeRevealSend(uint count, [In] HomeRevealInput[] input, int size);
    [DllImport("user32.dll", EntryPoint = "GetForegroundWindow", ExactSpelling = true)]
    private static extern IntPtr HomeRevealForeground();
    [DllImport("user32.dll", EntryPoint = "ClientToScreen", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool HomeRevealClientToScreen(IntPtr hwnd, ref HomeRevealPoint p);
    [DllImport("user32.dll", EntryPoint = "WindowFromPoint", ExactSpelling = true)]
    private static extern IntPtr HomeRevealWindowAt(HomeRevealPoint p);
    [DllImport("user32.dll", EntryPoint = "GetAncestor", ExactSpelling = true)]
    private static extern IntPtr HomeRevealAncestor(IntPtr hwnd, uint flags);
    [DllImport("user32.dll", EntryPoint = "SetCursorPos", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool HomeRevealSetCursor(int x, int y);
}
#endif
