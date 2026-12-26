#if DEBUG
using System;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
using Windows.System;

namespace Viora.WinUI;

internal sealed partial class ShellWindow
{
    private Action BindFixtureHomePointer(FixtureBackdrop backdrop, LegacyPopulatedHomeSurface surface)
    {
        var targets = backdrop.Cards.Select(card => surface.FixturePointerTarget(card) ??
            throw new InvalidOperationException("Expected one owned pointer region per fixture row.")).ToArray();
        // Observe only routed input reaching the owned shell. Routing at the
        // shell also catches moves between a card and blank/overlay areas.
        PointerEventHandler motion = (_, args) =>
        {
            if (args.Pointer.PointerDeviceType != PointerDeviceType.Mouse || !CanPaintFixtureBackdrop(backdrop)) return;
            var point = args.GetCurrentPoint(_root);
            if (point.Properties.IsLeftButtonPressed || point.Properties.IsMiddleButtonPressed ||
                point.Properties.IsRightButtonPressed) return;
            if (backdrop.LastPointerPosition is { } previousPoint &&
                previousPoint.X == point.Position.X && previousPoint.Y == point.Position.Y) return;
            backdrop.LastPointerPosition = point.Position;
            surface.CancelFixtureKeyboardReveal();
            var hit = args.OriginalSource as DependencyObject;
            int index = Array.FindIndex(targets, target => hit is not null && IsDescendant(hit, target));
            var target = index >= 0 ? targets[index] : null;
            if (ReferenceEquals(backdrop.PointerRegion, target)) return;
            ++backdrop.InputRevision;
            if (backdrop.PointerRegion is { } previous) backdrop.Timing.HoverExited(previous);
            backdrop.PointerRegion = target;
            backdrop.PointerChangedAt = Stopwatch.GetTimestamp();

            if (target is not null)
            {
                // Real movement, not layout-driven Enter. This never asks
                // WinUI for keyboard focus or triggers the card's button.
                backdrop.Timing.SetActive(true);
                backdrop.KeyboardOutsideCards = false;
                backdrop.PointerMode = true;
                backdrop.Timing.SetPointerMode(true);
                backdrop.Timing.HoverEntered(target);
                backdrop.Timing.Focus(backdrop.Selection.Entries[index]);
            }
            AdvanceFixtureBackdrop(backdrop);
        };
        PointerEventHandler exit = (_, args) =>
        {
            if (args.Pointer.PointerDeviceType != PointerDeviceType.Mouse || !CanPaintFixtureBackdrop(backdrop)) return;
            surface.CancelFixtureKeyboardReveal();
            if (backdrop.PointerRegion is not { } target) return;
            backdrop.PointerRegion = null;
            backdrop.PointerChangedAt = Stopwatch.GetTimestamp();
            backdrop.Timing.HoverExited(target);
            AdvanceFixtureBackdrop(backdrop);
        };
        PointerEventHandler manual = (_, _) =>
        {
            if (CanPaintFixtureBackdrop(backdrop)) surface.CancelFixtureKeyboardReveal();
        };
        _root.AddHandler(UIElement.PointerMovedEvent, motion, handledEventsToo: true);
        _root.AddHandler(UIElement.PointerPressedEvent, manual, handledEventsToo: true);
        _root.AddHandler(UIElement.PointerWheelChangedEvent, manual, handledEventsToo: true);
        _root.PointerExited += exit;

        void ResolveAfterNativeNavigation()
        {
            if (!CanPaintFixtureBackdrop(backdrop)) return;
            long revision = ++backdrop.InputRevision;
            backdrop.Timer.Stop(); // no new hover dispatch while focus is being negotiated
            if (!DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.High, () =>
            {
                if (revision != backdrop.InputRevision || !CanPaintFixtureBackdrop(backdrop)) return;
                int index = Array.IndexOf(targets, FocusManager.GetFocusedElement(surface.XamlRoot) as Button);
                TransferFixtureKeyboardOwnership(backdrop, index);
            }))
                TransferFixtureKeyboardOwnership(backdrop, -1); // quiesce on shutdown
        }

        // Shell's explicit arrow navigation may move focus in its own handler.
        // Native Tab can be consumed before that route; its synchronous focus
        // negotiation instead exposes the actual input device. A Programmatic
        // request is not a keyboard intent, even if its eventual visual state
        // inherits Keyboard from the last user action.
        KeyEventHandler keyboard = (_, args) =>
        {
            surface.ObserveFixtureRevealKey(args);
            if (args.Key is VirtualKey.Left or VirtualKey.Right or VirtualKey.Up or VirtualKey.Down or
                VirtualKey.Home or VirtualKey.End) ResolveAfterNativeNavigation();
        };
        EventHandler<GettingFocusEventArgs> nativeFocus = (_, args) =>
        {
            if (!CanPaintFixtureBackdrop(backdrop) || args.NewFocusedElement is not DependencyObject next ||
                !IsDescendant(next, _root)) return;
            surface.ObserveFixtureRevealFocus(next);
            bool tabMove = (args.Direction is FocusNavigationDirection.Next or FocusNavigationDirection.Previous) &&
                FixtureHomeTabIsDown();
            if (!tabMove && (args.InputDevice != FocusInputDeviceKind.Keyboard || args.FocusState == FocusState.Programmatic))
                return;
            // If an actual Tab is leaving the deck, cancel immediately during
            // focus negotiation so no timer/completion can beat its arrival.
            // A redirected native transaction is reconciled after it settles.
            if (tabMove && Array.IndexOf(targets, next as Button) < 0)
                TransferFixtureKeyboardOwnership(backdrop, -1);
            ResolveAfterNativeNavigation();
        };
        _root.AddHandler(UIElement.PreviewKeyDownEvent, keyboard, handledEventsToo: true);
        FocusManager.GettingFocus += nativeFocus;
        return () =>
        {
            FocusManager.GettingFocus -= nativeFocus;
            _root.RemoveHandler(UIElement.PreviewKeyDownEvent, keyboard);
            _root.RemoveHandler(UIElement.PointerMovedEvent, motion);
            _root.RemoveHandler(UIElement.PointerPressedEvent, manual);
            _root.RemoveHandler(UIElement.PointerWheelChangedEvent, manual);
            _root.PointerExited -= exit;
        };
    }

    private static bool FixtureHomeTabIsDown() =>
        (InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Tab) &
            Windows.UI.Core.CoreVirtualKeyStates.Down) != 0;

    private void TransferFixtureKeyboardOwnership(FixtureBackdrop backdrop, int index)
    {
        backdrop.PointerRegion = null;
        backdrop.PointerMode = false;
        backdrop.KeyboardOutsideCards = index < 0;
        if (backdrop.KeyboardOutsideCards)
        {
            backdrop.Timer.Stop();
            backdrop.Queued = null;
        }
        backdrop.Timing.KeyboardTakeover(index < 0 ? null : backdrop.Selection.Entries[index]);
        AdvanceFixtureBackdrop(backdrop);
    }

    private async Task VerifyFixtureHomePointerAsync(FixtureBackdrop preview,
        LegacyPopulatedHomeSurface home, Button[] buttons, Func<bool, bool> pixel, Func<string, Func<bool>, Task> wait)
    {
        var selection = preview.Selection;
        var first = selection.Entries[0];
        var sameTitle = selection.Entries[2];
        var blank = new Point(_root.ActualWidth * .77, _root.ActualHeight * .18);
        MoveFixtureHomePointer(blank);
        await wait("quiescent pointer outside the poster rail", () => preview.PointerRegion is null);
        if (!ReferenceEquals(FocusManager.GetFocusedElement(home.XamlRoot), buttons[0]) ||
            !ReferenceEquals(preview.Applied?.Target, first) || !pixel(false))
            throw new TimeoutException("The owned pointer probe did not start on the artless default row.");

        var card = buttons[2];
        // The previous keyboard check brought row 0 into view. Keep its focus
        // but expose the target before simulating real input on the scroll viewport.
        card.StartBringIntoView(new BringIntoViewOptions
        {
            AnimationDesired = false, HorizontalAlignmentRatio = .5, VerticalAlignmentRatio = .5,
        });
        Point point = default, secondMotion = default;
        bool HitsCard(Point probe) => VisualTreeHelper.FindElementsInHostCoordinates(probe, _root)
            .Take(1).Any(hit => IsDescendant(hit, card));
        await wait("hittable same-title card in the clipped Home viewport", () =>
        {
            var transform = card.TransformToVisual(_root);
            foreach (double y in new[] { .25, .4, .55, .7 })
            {
                point = transform.TransformPoint(new Point(card.ActualWidth * .4, card.ActualHeight * y));
                secondMotion = transform.TransformPoint(new Point(card.ActualWidth * .45, card.ActualHeight * y));
                if (HitsCard(point) && HitsCard(secondMotion)) return true;
            }
            return false;
        });
        int routed = 0, cardRouted = 0;
        PointerEventHandler trace = (_, args) =>
        {
            if (args.Pointer.PointerDeviceType != PointerDeviceType.Mouse) return;
            routed++;
            if (args.OriginalSource is DependencyObject source && IsDescendant(source, card)) cardRouted++;
        };
        _root.AddHandler(UIElement.PointerMovedEvent, trace, handledEventsToo: true);
        try
        {
            MoveFixtureHomePointer(point);
            await Task.Delay(35); // subsequent OS motion within the same card, not just entry
            MoveFixtureHomePointer(secondMotion);
            await wait("real pointer move inside the same-title Home card", () => ReferenceEquals(preview.PointerRegion, card));
        }
        catch (TimeoutException)
        {
            throw new TimeoutException($"The owned card did not receive mouse motion (shell={routed}, card={cardRouted}).");
        }
        finally { _root.RemoveHandler(UIElement.PointerMovedEvent, trace); }
        var enteredAt = preview.PointerChangedAt;
        if (!ReferenceEquals(preview.Applied?.Target, first) ||
            !ReferenceEquals(FocusManager.GetFocusedElement(home.XamlRoot), buttons[0]))
            throw new TimeoutException("Hover committed early or took keyboard focus.");
        await wait("hovered row pixels from the second admitted catalog page", () =>
            ReferenceEquals(preview.Applied?.Target, sameTitle) && preview.Applied?.Artwork is not null && pixel(true));
        if (Stopwatch.GetElapsedTime(enteredAt) < TimeSpan.FromMilliseconds(220) ||
            !ReferenceEquals(FocusManager.GetFocusedElement(home.XamlRoot), buttons[0]) || _populatedDetail is not null ||
            _playerWindow is not null)
            throw new TimeoutException("Hover bypassed settling, navigation or action ownership.");

        // A restore routed through programmatic focus cannot overwrite a
        // pointer preview. This is the art-bearing decoy, deliberately with
        // no matching HTTP route in the owned harness.
        if (!buttons[1].Focus(FocusState.Programmatic) ||
            !ReferenceEquals(FocusManager.GetFocusedElement(home.XamlRoot), buttons[1]))
            throw new TimeoutException("The programmatic focus safety probe did not take focus.");

        MoveFixtureHomePointer(blank);
        await wait("real mouse departure from the owned poster region", () => preview.PointerRegion is null);
        var exitedAt = preview.PointerChangedAt;
        if (!ReferenceEquals(preview.Applied?.Target, sameTitle) || !pixel(true))
            throw new TimeoutException("Pointer exit cleared the current presentation before recovery.");
        await wait("default Home wallpaper after pointer exit and settle", () =>
            ReferenceEquals(preview.Applied?.Target, first) && preview.Applied?.Artwork is null && pixel(false));
        if (Stopwatch.GetElapsedTime(exitedAt) < TimeSpan.FromMilliseconds(520) ||
            !ReferenceEquals(FocusManager.GetFocusedElement(home.XamlRoot), buttons[1]) || !selection.CurrentBatch)
            throw new TimeoutException("Pointer recovery bypassed its legacy delay or moved focus.");

        Console.WriteLine("viora_https_winui_home_pointer=passed");

        async Task HoverForKeyboardTakeover()
        {
            MoveFixtureHomePointer(blank);
            await wait("pointer clear before keyboard takeover probe", () => preview.PointerRegion is null);
            Point a = default, b = default;
            card.StartBringIntoView(new BringIntoViewOptions
            {
                AnimationDesired = false, HorizontalAlignmentRatio = .5, VerticalAlignmentRatio = .5,
            });
            await wait("hittable card for keyboard takeover", () =>
            {
                var t = card.TransformToVisual(_root);
                foreach (double y in new[] { .25, .4, .55, .7 })
                {
                    a = t.TransformPoint(new Point(card.ActualWidth * .4, card.ActualHeight * y));
                    b = t.TransformPoint(new Point(card.ActualWidth * .45, card.ActualHeight * y));
                    if (HitsCard(a) && HitsCard(b)) return true;
                }
                return false;
            });
            MoveFixtureHomePointer(a);
            await Task.Delay(30);
            MoveFixtureHomePointer(b);
            // Observing the region alone could still be the first OS move.
            // Wait for the second, distinct coordinate to reach the shell
            // before injecting the next input modality.
            await wait("last pointer coordinate routed before keyboard takeover", () =>
                !preview.KeyboardOutsideCards && ReferenceEquals(preview.PointerRegion, card) &&
                preview.LastPointerPosition is { } seen &&
                Math.Abs(seen.X - b.X) < 2 && Math.Abs(seen.Y - b.Y) < 2);
        }

        async Task KeyboardOnRail()
        {
            var rail = SelectedRailButton();
            if (!rail.Focus(FocusState.Programmatic) || !ReferenceEquals(FocusManager.GetFocusedElement(home.XamlRoot), rail) ||
                !preview.PointerMode)
                throw new TimeoutException($"Outside-card probe did not park focus on the owned rail before a real key " +
                    $"(railFocus={rail.FocusState}, actualRail={OnRail()}, directionMode={preview.PointerMode}, " +
                    $"away={preview.KeyboardOutsideCards}).");
            int events = 0;
            KeyEventHandler trace = (_, args) => { if (args.Key == VirtualKey.Down) events++; };
            _root.AddHandler(UIElement.KeyDownEvent, trace, handledEventsToo: true);
            try
            {
                SendFixtureHomeNavKey(VirtualKey.Down);
                await wait("real keyboard takeover on the rail", () => preview.KeyboardOutsideCards && !preview.PointerMode &&
                    preview.PointerRegion is null && preview.Queued is null && preview.Timing.TimeUntilNextEvent is null &&
                    OnRail() && !ReferenceEquals(FocusManager.GetFocusedElement(home.XamlRoot), rail));
            }
            catch (TimeoutException)
            {
                throw new TimeoutException($"The real rail Down key did not reach a retired preview (downEvents={events}, " +
                    $"moved={OnRail() && !ReferenceEquals(FocusManager.GetFocusedElement(home.XamlRoot), rail)}, " +
                    $"away={preview.KeyboardOutsideCards}, pointer={preview.PointerMode}, " +
                    $"work={preview.Working}, due={preview.Timing.TimeUntilNextEvent.HasValue}).");
            }
            finally { _root.RemoveHandler(UIElement.KeyDownEvent, trace); }
        }

        // Before dispatch, force a real native Tab traversal from the first
        // poster. The KeyDown focus is still that card; WinUI then chooses
        // the button in the preceding focus region. Only the later arrival
        // can make the correct ownership decision.
        if (!buttons[0].Focus(FocusState.Keyboard))
            throw new TimeoutException("The Tab test could not focus its first Home poster.");
        await wait("keyboard focus on the first poster before Tab", () => !preview.KeyboardOutsideCards &&
            ReferenceEquals(FocusManager.GetFocusedElement(home.XamlRoot), buttons[0]) &&
            buttons[0].FocusState == FocusState.Keyboard);
        await HoverForKeyboardTakeover();
        if (preview.Working || !ReferenceEquals(FocusManager.GetFocusedElement(home.XamlRoot), buttons[0]))
            throw new TimeoutException("The queued pointer Tab probe was not on its original keyboard poster.");
        var tabTrace = new System.Collections.Generic.List<string>();
        long revisionBeforeTab = preview.InputRevision;
        EventHandler<GettingFocusEventArgs> traceTab = (_, args) =>
        {
            if (tabTrace.Count < 8 && args.NewFocusedElement is DependencyObject next && IsDescendant(next, _root))
                tabTrace.Add($"{args.Direction}/{args.InputDevice}/{args.FocusState}/down={FixtureHomeTabIsDown()}");
        };
        FocusManager.GettingFocus += traceTab;
        try
        {
            SendFixtureHomeBackwardTab();
            await wait("real backward Tab from poster to non-card", () =>
            {
                var focus = FocusManager.GetFocusedElement(home.XamlRoot);
                return focus is Control { FocusState: FocusState.Keyboard } && (focus is not Button button || !buttons.Contains(button)) &&
                    preview.KeyboardOutsideCards && !preview.PointerMode && preview.PointerRegion is null &&
                    preview.Queued is null && preview.Timing.TimeUntilNextEvent is null;
            });
        }
        catch (TimeoutException)
        {
            var focus = FocusManager.GetFocusedElement(home.XamlRoot);
            throw new TimeoutException($"The native backward Tab did not retire its poster's pointer generation " +
                $"(card={focus is Button button && buttons.Contains(button)}, focusType={focus?.GetType().Name}, away={preview.KeyboardOutsideCards}, " +
                $"pointer={preview.PointerMode}, work={preview.Working}, due={preview.Timing.TimeUntilNextEvent.HasValue}, " +
                $"revision={revisionBeforeTab}->{preview.InputRevision}, transactions=[{string.Join(',', tabTrace)}]).");
        }
        finally { FocusManager.GettingFocus -= traceTab; }
        if (!buttons[1].Focus(FocusState.Programmatic))
            throw new TimeoutException("Programmatic focus restore did not reach its decoy.");
        await Task.Delay(260);
        if (!preview.KeyboardOutsideCards || preview.Working || !ReferenceEquals(preview.Applied?.Target, first) || !pixel(false))
            throw new TimeoutException($"A suspended pointer candidate was revived by a programmatic restore " +
                $"(away={preview.KeyboardOutsideCards}, work={preview.Working}, " +
                $"default={ReferenceEquals(preview.Applied?.Target, first)}, idlePixels={pixel(false)}).");

        // Start fresh pointer work, wait for its exact loopback request to be
        // held and let the shell cancel it. The harness requires wire abort.
        await HoverForKeyboardTakeover();
        await wait("owned pointer request in flight", () => preview.Working);
        await Task.Delay(260); // allow the loopback TLS server to hold the body
        if (!preview.Working) throw new TimeoutException("The in-flight cancellation probe did not hold its request.");
        await KeyboardOnRail();
        await wait("canceled pointer request drained before leaving Home", () => !preview.Working);
        if (!ReferenceEquals(preview.Applied?.Target, first) || preview.Applied?.Artwork is not null || !pixel(false))
            throw new TimeoutException("An in-flight pointer backdrop replaced the idle snapshot after keyboard takeover.");

        SendFixtureHomeNavKey(VirtualKey.Right);
        try
        {
            await wait("real keyboard navigation back into the first Home card", () =>
                !preview.KeyboardOutsideCards && buttons[0].FocusState == FocusState.Keyboard &&
                ReferenceEquals(FocusManager.GetFocusedElement(home.XamlRoot), buttons[0]) && selection.CurrentBatch);
        }
        catch (TimeoutException)
        {
            throw new TimeoutException($"A legitimate keyboard card did not reactivate the Home preview " +
                $"(away={preview.KeyboardOutsideCards}, onRail={OnRail()}, card0={buttons[0].FocusState}, " +
                $"focusedCard0={ReferenceEquals(FocusManager.GetFocusedElement(home.XamlRoot), buttons[0])}).");
        }
        Console.WriteLine("viora_https_winui_home_pointer_ownership=passed");
    }

    private async Task VerifyAdmittedFixtureVerticalRevealAsync(LegacyPopulatedHomeSurface home, Button poster,
        Func<string, Func<bool>, Task> wait)
    {
        var scroll = home.Children.OfType<ScrollViewer>().Single();
        var sections = (StackPanel)scroll.Content;
        var section = (FrameworkElement)sections.Children[1];
        var origin = section.TransformToVisual(sections).TransformPoint(new Point()).Y;
        double expected = Math.Clamp(origin + sections.Margin.Top - .32 *
            (scroll.ViewportHeight - section.ActualHeight), 0, scroll.ScrollableHeight);
        bool Focused(Button button) => ReferenceEquals(FocusManager.GetFocusedElement(home.XamlRoot), button)
            && button.FocusState == FocusState.Keyboard;
        void Key(VirtualKey key) => SendOwnedHomeKeyboard([FixtureKey(key, 0), FixtureKey(key, 2)], [FixtureKey(key, 2)]);

        if (!Focused(poster)) throw new InvalidOperationException("Admitted vertical navigation lost its starting card.");
        Key(VirtualKey.Up);
        await wait("Up reveals the actual Home hero at zero", () => Focused(home.FixtureHeroTarget) && scroll.VerticalOffset < .75);
        Key(VirtualKey.Down);
        await wait("Down reveals the measured admitted row and resumes the exact card", () =>
            Focused(poster) && Math.Abs(scroll.VerticalOffset - expected) < .75);

        await Task.Delay(65); // sample Back only after the actual row reveal settles
        double beforeDetail = scroll.VerticalOffset;
        ((Microsoft.UI.Xaml.Automation.Provider.IInvokeProvider)new Microsoft.UI.Xaml.Automation.Peers.ButtonAutomationPeer(poster)
            .GetPattern(Microsoft.UI.Xaml.Automation.Peers.PatternInterface.Invoke)).Invoke();
        await wait("admitted keyboard-revealed card opened its exact Detail", () =>
            _populatedDetail is { IsLoaded: true } detail &&
            Microsoft.UI.Xaml.Automation.AutomationProperties.GetAutomationId(detail) == "SyntheticHomeDetail-0");
        Key(VirtualKey.Escape);
        await wait("Detail Back preserves both exact card focus and settled Home scroll", () =>
            _populatedDetail is null && Focused(poster) && Math.Abs(scroll.VerticalOffset - beforeDetail) < .75);
        Console.WriteLine("viora_https_winui_home_vertical_reveal=passed");
    }

    private void MoveFixtureHomePointer(Point dip)
    {
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        double scale = _root.XamlRoot!.RasterizationScale;
        var point = new HomeProbePoint { X = (int)Math.Round(dip.X * scale), Y = (int)Math.Round(dip.Y * scale) };
        if (hwnd == IntPtr.Zero || HomeProbeForeground() != hwnd || !HomeProbeClientRect(hwnd, out var bounds) ||
            point.X < 0 || point.Y < 0 || point.X >= bounds.Right || point.Y >= bounds.Bottom ||
            !HomeProbeClientToScreen(hwnd, ref point) || HomeProbeRoot(HomeProbeWindowAt(point), 2) != hwnd)
            throw new TimeoutException("The pointer probe target was outside the owned Windows test window.");

        int left = FixtureHomeScreenMetric(76), top = FixtureHomeScreenMetric(77); // virtual desktop origin
        int width = FixtureHomeScreenMetric(78), height = FixtureHomeScreenMetric(79);
        if (width <= 0 || height <= 0 || point.X < left || point.X >= left + width || point.Y < top || point.Y >= top + height)
            throw new TimeoutException("The owned test point was outside the hosted desktops.");
        var input = new FixtureHomeInput { Value = new FixtureHomeInputValue { Mouse = new FixtureHomeMouse
        {
            X = (int)(((point.X - left) * 65536L + width / 2) / width),
            Y = (int)(((point.Y - top) * 65536L + height / 2) / height),
            Flags = 0xC001, // absolute mouse move on the virtual desktop; never a click
        } } };
        if (FixtureHomeSendInput(1, [input], Marshal.SizeOf<FixtureHomeInput>()) != 1)
            throw new TimeoutException("The hosted desktop rejected the owned mouse move.");
    }

    private void SendFixtureHomeNavKey(VirtualKey key)
    {
        if (key is not (VirtualKey.Down or VirtualKey.Right)) throw new ArgumentOutOfRangeException(nameof(key));
        SendOwnedHomeKeyboard([FixtureKey(key, 0), FixtureKey(key, 2)], [FixtureKey(key, 2)]);
    }

    private void SendFixtureHomeBackwardTab()
    {
        SendOwnedHomeKeyboard(
            [FixtureKey(VirtualKey.Shift, 0), FixtureKey(VirtualKey.Tab, 0),
             FixtureKey(VirtualKey.Tab, 2), FixtureKey(VirtualKey.Shift, 2)],
            [FixtureKey(VirtualKey.Tab, 2), FixtureKey(VirtualKey.Shift, 2)]);
    }

    private static FixtureHomeInput FixtureKey(VirtualKey key, uint flags) =>
        new() { Type = 1, Value = new FixtureHomeInputValue
            { Keyboard = new FixtureHomeKeyboard { Key = (ushort)key, Flags = flags } } };

    private void SendOwnedHomeKeyboard(FixtureHomeInput[] press, FixtureHomeInput[] release)
    {
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        RateSmokeInput.RequireHostedProcess();
        if (!RateSmokeInput.OwnsForeground(hwnd))
            throw new TimeoutException("The hosted navigation key target was not our owned window.");
        int size = Marshal.SizeOf<FixtureHomeInput>();
        uint sent = FixtureHomeSendInput((uint)press.Length, press, size);
        if (sent != press.Length)
        {
            if (sent > 0 && RateSmokeInput.OwnsForeground(hwnd))
                _ = FixtureHomeSendInput((uint)release.Length, release, size);
            throw new TimeoutException("The hosted owned-window navigation key was rejected.");
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FixtureHomeInput
    {
        internal uint Type;
        internal FixtureHomeInputValue Value;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct FixtureHomeInputValue
    {
        [FieldOffset(0)] internal FixtureHomeMouse Mouse;
        [FieldOffset(0)] internal FixtureHomeKeyboard Keyboard;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FixtureHomeKeyboard
    {
        internal ushort Key, Scan;
        internal uint Flags, Time;
        internal UIntPtr Extra;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FixtureHomeMouse
    {
        internal int X, Y;
        internal uint Data, Flags, Time;
        internal UIntPtr Extra;
    }

    [DllImport("user32.dll", EntryPoint = "GetSystemMetrics", ExactSpelling = true)]
    private static extern int FixtureHomeScreenMetric(int metric);

    [DllImport("user32.dll", EntryPoint = "SendInput", ExactSpelling = true)]
    private static extern uint FixtureHomeSendInput(uint count, [In] FixtureHomeInput[] inputs, int size);
}
#endif
