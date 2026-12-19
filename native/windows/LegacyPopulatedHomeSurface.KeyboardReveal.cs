#if DEBUG
using System;
using System.Diagnostics;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.Foundation;
using VirtualKey = Windows.System.VirtualKey;

namespace Viora.WinUI;

// Only the mounted, admitted fixture Home opts into an explicit vertical
// planner. Neither ordinary shell pages nor the inner rail own outer scroll.
internal sealed partial class LegacyPopulatedHomeSurface
{
    private static readonly TimeSpan FixtureRevealDuration = TimeSpan.FromMilliseconds(250);
    private Func<bool>? _ownsFixtureReveal;
    private Func<bool>? _fixtureMotionEnabled;
    private DispatcherQueueTimer? _fixtureRevealTimer;
    private FixtureRevealRun? _fixtureReveal;
    private Button? _fixtureArrowTarget;
    private long _fixtureRevealRevision, _fixtureArrowRevision;
    private sealed record FixtureRevealRun(long Revision, Button Target, FrameworkElement Section,
        double Origin = 0, double Destination = 0, long? Started = null);

    internal void EnableFixtureKeyboardReveal(Func<bool> owns, Func<bool>? motionForProbe = null)
    {
        if (_ownsFixtureReveal is not null) throw new InvalidOperationException("Home reveal was already bound.");
        _ownsFixtureReveal = owns;
        var motion = new Windows.UI.ViewManagement.UISettings();
        _fixtureMotionEnabled = motionForProbe ?? (() => motion.AnimationsEnabled);
        _scroll.BringIntoViewOnFocusChange = false;
        foreach (var child in _rows.Children)
            if (child is LegacyMediaPosterRail rail)
                rail.BindFixtureKeyboardReveal(ConsumeFixtureArrow);

        _fixtureRevealTimer = DispatcherQueue.CreateTimer();
        _fixtureRevealTimer.Interval = TimeSpan.FromMilliseconds(16);
        _fixtureRevealTimer.Tick += (_, _) => AdvanceFixtureReveal();
        Unloaded += (_, _) => CancelFixtureKeyboardReveal();
        SizeChanged += (_, _) => CancelFixtureKeyboardReveal(); // bounds sampled for the old viewport are retired
    }

    internal Button FixtureHeroTarget => _details;

    private bool OwnedFixtureReveal => IsLoaded && Visibility == Visibility.Visible &&
        XamlRoot is not null && _ownsFixtureReveal?.Invoke() == true;

    internal void CancelFixtureKeyboardReveal()
    {
        ++_fixtureRevealRevision;
        ++_fixtureArrowRevision;
        _fixtureReveal = null;
        _fixtureArrowTarget = null;
        _fixtureRevealTimer?.Stop();
    }

    internal void ObserveFixtureRevealFocus(DependencyObject next)
    {
        // Exact expected native focus is not a second navigation command.
        // Programmatic restore, tab and navigation elsewhere retire a plan.
        if ((_fixtureArrowTarget is { } planned && !ReferenceEquals(planned, next)) ||
            (_fixtureReveal is { } active && !ReferenceEquals(active.Target, next)))
            CancelFixtureKeyboardReveal();
    }

    internal void ObserveFixtureRevealKey(KeyRoutedEventArgs args)
    {
        static bool Down(VirtualKey key) => (InputKeyboardSource.GetKeyStateForCurrentThread(key) &
            Windows.UI.Core.CoreVirtualKeyStates.Down) != 0;

        if (!OwnedFixtureReveal || args.Handled || args.KeyStatus.IsMenuKeyDown ||
            Down(VirtualKey.Control) || Down(VirtualKey.Shift) ||
            FocusManager.GetFocusedElement(XamlRoot) is not Button focused)
        {
            CancelFixtureKeyboardReveal();
            return;
        }

        int index = FixtureSection(focused);
        if (index < 0)
        {
            CancelFixtureKeyboardReveal();
            return;
        }
        if (args.Key is VirtualKey.Left or VirtualKey.Right)
        {
            // Same-row input changes only the target control. If a genuine
            // vertical reveal is pending, keep its row, destination and
            // current timeline. The rail only reveals the horizontal axis.
            if (_rows.Children[index] is LegacyMediaPosterRail horizontal &&
                horizontal.FixtureAdjacentButton(focused, args.Key == VirtualKey.Left ? -1 : 1) is { } next)
            {
                if (_fixtureReveal is { } run)
                {
                    if (ReferenceEquals(run.Section, horizontal) && ReferenceEquals(run.Target, focused))
                        _fixtureReveal = run with { Target = next };
                    else
                        CancelFixtureKeyboardReveal();
                }
                ArmFixtureArrow(next);
            }
            else if (args.Key == VirtualKey.Left)
                CancelFixtureKeyboardReveal(); // allow the leading edge to leave the row
            else if (_rows.Children[index] is LegacyMediaPosterRail)
                args.Handled = true; // trailing edge is a no-op, also while Y settles
            return;
        }

        if (args.Key is not (VirtualKey.Up or VirtualKey.Down))
        {
            CancelFixtureKeyboardReveal();
            return;
        }
        int nextIndex = index + (args.Key == VirtualKey.Up ? -1 : 1);
        if ((uint)nextIndex >= (uint)_rows.Children.Count) return;

        CancelFixtureKeyboardReveal();
        FrameworkElement section = (FrameworkElement)_rows.Children[nextIndex];
        Button target = section is LegacyMediaPosterRail nextRail ? nextRail.FixtureRememberedTarget : _details;
        long revision = _fixtureRevealRevision;
        _fixtureReveal = new FixtureRevealRun(revision, target, section);
        ArmFixtureArrow(target);
        if (!target.Focus(FocusState.Keyboard))
        {
            CancelFixtureKeyboardReveal();
            return;
        }
        args.Handled = true;
        if (!DispatcherQueue.TryEnqueue(() => StartFixtureReveal(revision)))
            CancelFixtureKeyboardReveal();
    }

    private int FixtureSection(Button target)
    {
        if (ReferenceEquals(target, _details)) return 0;
        for (int i = 1; i < _rows.Children.Count; ++i)
            if (_rows.Children[i] is LegacyMediaPosterRail rail && rail.OwnsFixtureButton(target)) return i;
        return -1;
    }

    private void ArmFixtureArrow(Button target)
    {
        _fixtureArrowTarget = target;
        long revision = ++_fixtureArrowRevision;
        // Consume on the exact GotFocus. A rejected native focus transaction
        // cannot leave a suppression token armed for a later unrelated input.
        if (!DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
        {
            if (revision == _fixtureArrowRevision) _fixtureArrowTarget = null;
        })) _fixtureArrowTarget = null;
    }

    private bool ConsumeFixtureArrow(Button target)
    {
        if (!OwnedFixtureReveal || target.FocusState != FocusState.Keyboard ||
            !ReferenceEquals(target, _fixtureArrowTarget)) return false;
        _fixtureArrowTarget = null;
        return true;
    }

    private void StartFixtureReveal(long revision)
    {
        if (_fixtureReveal is not { } run || revision != run.Revision) return;
        if (!OwnedFixtureReveal || !ReferenceEquals(FocusManager.GetFocusedElement(XamlRoot), run.Target) ||
            !run.Section.IsLoaded || _scroll.ViewportHeight <= 0)
        {
            CancelFixtureKeyboardReveal();
            return;
        }
        var bounds = run.Section.TransformToVisual(_rows).TransformBounds(
            new Rect(0, 0, run.Section.ActualWidth, run.Section.ActualHeight));
        double offset = ReferenceEquals(run.Section, _hero) ? 0 : bounds.Y + _rows.Margin.Top
            - .32 * (_scroll.ViewportHeight - bounds.Height);
        if (!double.IsFinite(offset))
        {
            CancelFixtureKeyboardReveal();
            return;
        }
        offset = Math.Clamp(offset, 0, _scroll.ScrollableHeight);
        double origin = _scroll.VerticalOffset;
        if (Math.Abs(offset - origin) < .01)
        {
            _fixtureReveal = null;
            return;
        }
        if (_fixtureMotionEnabled?.Invoke() != true)
        {
            _fixtureReveal = null;
            _scroll.ChangeView(null, offset, null, disableAnimation: true);
            return;
        }
        _fixtureReveal = run with { Origin = origin, Destination = offset, Started = Stopwatch.GetTimestamp() };
        _fixtureRevealTimer!.Start();
    }

    private void AdvanceFixtureReveal()
    {
        if (_fixtureReveal is not { } run || run.Revision != _fixtureRevealRevision || !OwnedFixtureReveal ||
            !ReferenceEquals(FocusManager.GetFocusedElement(XamlRoot), run.Target))
        {
            CancelFixtureKeyboardReveal();
            return;
        }
        if (run.Started is not { } started) return; // a queued tick cannot retire the next row before it starts
        double progress = Math.Clamp(Stopwatch.GetElapsedTime(started).TotalMilliseconds /
            FixtureRevealDuration.TotalMilliseconds, 0, 1);
        double eased = 1 - Math.Pow(1 - progress, 3);
        double offset = Math.Clamp(run.Origin + (run.Destination - run.Origin) * eased, 0, _scroll.ScrollableHeight);
        _scroll.ChangeView(null, offset, null, disableAnimation: true);
        if (progress >= 1)
        {
            _fixtureReveal = null;
            _fixtureRevealTimer!.Stop();
        }
    }
}
#endif
