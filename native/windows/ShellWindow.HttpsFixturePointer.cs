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
using Windows.Foundation;
using Windows.System;

namespace Viora.WinUI;

internal sealed partial class ShellWindow
{
    private Action BindFixtureHomePointer(FixtureBackdrop backdrop, LegacyPopulatedHomeSurface surface)
    {
        var targets = backdrop.Cards.Select(card => surface.FixturePointerTarget(card) ??
            throw new InvalidOperationException("Expected one owned pointer region per fixture row.")).ToArray();
        var moves = new PointerEventHandler[targets.Length];
        var exits = new PointerEventHandler[targets.Length];

        for (int i = 0; i < targets.Length; i++)
        {
            int index = i;
            var target = targets[index];
            moves[index] = (_, args) =>
            {
                if (args.Pointer.PointerDeviceType != PointerDeviceType.Mouse ||
                    !CanPaintFixtureBackdrop(backdrop) || ReferenceEquals(backdrop.PointerRegion, target)) return;
                var point = args.GetCurrentPoint(target);
                if (point.Properties.IsLeftButtonPressed || point.Properties.IsMiddleButtonPressed ||
                    point.Properties.IsRightButtonPressed) return;

                // Do not react to an enter caused only by layout/scroll. A
                // real mouse move may preview an exact row without requesting
                // keyboard focus or invoking its button.
                backdrop.Timing.SetActive(true);
                if (backdrop.PointerRegion is { } previous) backdrop.Timing.HoverExited(previous);
                backdrop.PointerMode = true;
                backdrop.PointerRegion = target;
                backdrop.PointerChangedAt = Stopwatch.GetTimestamp();
                backdrop.Timing.SetPointerMode(true);
                backdrop.Timing.HoverEntered(target);
                backdrop.Timing.Focus(backdrop.Selection.Entries[index]);
                AdvanceFixtureBackdrop(backdrop);
            };
            exits[index] = (_, args) =>
            {
                if (args.Pointer.PointerDeviceType != PointerDeviceType.Mouse ||
                    !CanPaintFixtureBackdrop(backdrop) || !ReferenceEquals(backdrop.PointerRegion, target)) return;
                backdrop.PointerRegion = null;
                backdrop.PointerChangedAt = Stopwatch.GetTimestamp();
                backdrop.Timing.HoverExited(target);
                AdvanceFixtureBackdrop(backdrop);
            };
            target.AddHandler(UIElement.PointerMovedEvent, moves[index], handledEventsToo: true);
            target.PointerExited += exits[index];
        }

        // Handle movement at the edge of a row too, when a real key is
        // consumed without a GotFocus event. No input is marked handled here.
        KeyEventHandler keyboard = (_, args) =>
        {
            if (!backdrop.PointerMode || !CanPaintFixtureBackdrop(backdrop) ||
                args.Key is not (VirtualKey.Left or VirtualKey.Right or VirtualKey.Up or VirtualKey.Down or
                    VirtualKey.Home or VirtualKey.End or VirtualKey.Tab)) return;
            StopFixturePointerMode(backdrop);
            int index = Array.IndexOf(targets, FocusManager.GetFocusedElement(surface.XamlRoot) as Button);
            if (index >= 0) SelectFixtureBackdrop(backdrop, index);
            else AdvanceFixtureBackdrop(backdrop);
        };
        surface.AddHandler(UIElement.KeyDownEvent, keyboard, handledEventsToo: true);
        return () =>
        {
            surface.RemoveHandler(UIElement.KeyDownEvent, keyboard);
            for (int i = 0; i < targets.Length; i++)
            {
                targets[i].RemoveHandler(UIElement.PointerMovedEvent, moves[i]);
                targets[i].PointerExited -= exits[i];
            }
        };
    }

    private static void StopFixturePointerMode(FixtureBackdrop backdrop)
    {
        if (backdrop.PointerRegion is { } region) backdrop.Timing.HoverExited(region);
        backdrop.PointerRegion = null;
        backdrop.PointerMode = false;
        backdrop.Timing.SetPointerMode(false);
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
            throw new InvalidOperationException("The owned pointer probe did not start on the artless default row.");

        var card = buttons[2];
        var point = card.TransformToVisual(_root).TransformPoint(new Point(card.ActualWidth / 2, card.ActualHeight / 3));
        MoveFixtureHomePointer(point);
        await wait("real pointer move inside the same-title Home card", () => ReferenceEquals(preview.PointerRegion, card));
        var enteredAt = preview.PointerChangedAt;
        if (!ReferenceEquals(preview.Applied?.Target, first) ||
            !ReferenceEquals(FocusManager.GetFocusedElement(home.XamlRoot), buttons[0]))
            throw new InvalidOperationException("Hover committed early or took keyboard focus.");
        await wait("hovered row pixels from the second admitted catalog page", () =>
            ReferenceEquals(preview.Applied?.Target, sameTitle) && preview.Applied?.Artwork is not null && pixel(true));
        if (Stopwatch.GetElapsedTime(enteredAt) < TimeSpan.FromMilliseconds(220) ||
            !ReferenceEquals(FocusManager.GetFocusedElement(home.XamlRoot), buttons[0]) || _populatedDetail is not null ||
            _playerWindow is not null)
            throw new InvalidOperationException("Hover bypassed settling, navigation or action ownership.");

        // A restore routed through programmatic focus cannot overwrite a
        // pointer preview. This is the art-bearing decoy, deliberately with
        // no matching HTTP route in the owned harness.
        if (!buttons[1].Focus(FocusState.Programmatic) ||
            !ReferenceEquals(FocusManager.GetFocusedElement(home.XamlRoot), buttons[1]))
            throw new InvalidOperationException("The programmatic focus safety probe did not take focus.");

        MoveFixtureHomePointer(blank);
        await wait("real mouse departure from the owned poster region", () => preview.PointerRegion is null);
        var exitedAt = preview.PointerChangedAt;
        if (!ReferenceEquals(preview.Applied?.Target, sameTitle) || !pixel(true))
            throw new InvalidOperationException("Pointer exit cleared the current presentation before recovery.");
        await wait("default Home wallpaper after pointer exit and settle", () =>
            ReferenceEquals(preview.Applied?.Target, first) && preview.Applied?.Artwork is null && pixel(false));
        if (Stopwatch.GetElapsedTime(exitedAt) < TimeSpan.FromMilliseconds(520) ||
            !ReferenceEquals(FocusManager.GetFocusedElement(home.XamlRoot), buttons[1]) || !selection.CurrentBatch)
            throw new InvalidOperationException("Pointer recovery bypassed its legacy delay or moved focus.");

        Console.WriteLine("viora_https_winui_home_pointer=passed");
    }

    private void MoveFixtureHomePointer(Point dip)
    {
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        double scale = _root.XamlRoot!.RasterizationScale;
        var point = new HomeProbePoint { X = (int)Math.Round(dip.X * scale), Y = (int)Math.Round(dip.Y * scale) };
        if (hwnd == IntPtr.Zero || HomeProbeForeground() != hwnd || !HomeProbeClientRect(hwnd, out var bounds) ||
            point.X < 0 || point.Y < 0 || point.X >= bounds.Right || point.Y >= bounds.Bottom ||
            !HomeProbeClientToScreen(hwnd, ref point) || HomeProbeRoot(HomeProbeWindowAt(point), 2) != hwnd ||
            !FixtureHomeSetCursorPos(point.X, point.Y))
            throw new InvalidOperationException("The pointer probe target was outside the owned Windows test window.");
    }

    [DllImport("user32.dll", EntryPoint = "SetCursorPos", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool FixtureHomeSetCursorPos(int x, int y);
}
#endif
