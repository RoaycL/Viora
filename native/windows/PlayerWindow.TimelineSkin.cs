using System;
using System.Linq;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;

namespace Viora.WinUI;

public sealed partial class PlayerWindow
{
    private VisualStateGroup? _timelineInkStates;
    private long? _timelineMaximumWatch;
    private long? _timelineVisibilityWatch;
    private PointerEventHandler? _timelineInkMoved;
    private bool _timelineMouseOver;
    private bool _timelineWindowActive;

    private bool CanInteractWithTimelineInk => _timelineWindowActive &&
        PlayerBottom?.Visibility == Visibility.Visible && PlayerTimeline?.IsEnabled == true;

    private void MountTimelineInk(object sender, RoutedEventArgs args)
    {
        UnmountTimelineInk(sender, args);
        PlayerTimeline.ApplyTemplate();
        if (VisualTreeHelper.GetChildrenCount(PlayerTimeline) > 0 &&
            VisualTreeHelper.GetChild(PlayerTimeline, 0) is FrameworkElement root)
        {
            _timelineInkStates = VisualStateManager.GetVisualStateGroups(root)
                .FirstOrDefault(group => group.Name == "CommonStates");
            if (_timelineInkStates is { } states) states.CurrentStateChanged += OnTimelineInkStateChanged;
        }
        // Observe, never consume: stock Slider still receives and owns the entire gesture.
        _timelineInkMoved = OnTimelineInkMouseMoved;
        PlayerTimeline.AddHandler(UIElement.PointerMovedEvent, _timelineInkMoved, true);
        PlayerTimeline.PointerEntered += OnTimelineInkMousePosition;
        PlayerTimeline.PointerExited += OnTimelineInkMouseExit;
        PlayerTimeline.PointerCaptureLost += OnTimelineInkMousePosition;
        PlayerTimeline.ValueChanged += OnTimelineInkValueChanged;
        PlayerTimeline.GotFocus += OnTimelineInkFocusChanged;
        PlayerTimeline.LostFocus += OnTimelineInkFocusChanged;
        _timelineMaximumWatch = PlayerTimeline.RegisterPropertyChangedCallback(RangeBase.MaximumProperty,
            (_, _) => RefreshTimelineInk());
        _timelineVisibilityWatch = PlayerBottom.RegisterPropertyChangedCallback(UIElement.VisibilityProperty,
            (_, _) =>
            {
                if (PlayerBottom.Visibility != Visibility.Visible) _timelineMouseOver = false;
                RefreshTimelineInk();
            });
        RefreshTimelineInk();
    }

    private void UnmountTimelineInk(object sender, RoutedEventArgs args)
    {
        if (_timelineInkStates is { } states) states.CurrentStateChanged -= OnTimelineInkStateChanged;
        _timelineInkStates = null;
        if (_timelineInkMoved is { } moved) PlayerTimeline.RemoveHandler(UIElement.PointerMovedEvent, moved);
        _timelineInkMoved = null;
        _timelineMouseOver = false;
        PlayerTimeline.PointerEntered -= OnTimelineInkMousePosition;
        PlayerTimeline.PointerExited -= OnTimelineInkMouseExit;
        PlayerTimeline.PointerCaptureLost -= OnTimelineInkMousePosition;
        PlayerTimeline.ValueChanged -= OnTimelineInkValueChanged;
        PlayerTimeline.GotFocus -= OnTimelineInkFocusChanged;
        PlayerTimeline.LostFocus -= OnTimelineInkFocusChanged;
        if (_timelineMaximumWatch is { } token)
        {
            PlayerTimeline.UnregisterPropertyChangedCallback(RangeBase.MaximumProperty, token);
            _timelineMaximumWatch = null;
        }
        if (_timelineVisibilityWatch is { } visibilityToken)
        {
            PlayerBottom.UnregisterPropertyChangedCallback(UIElement.VisibilityProperty, visibilityToken);
            _timelineVisibilityWatch = null;
        }
    }

    private void OnTimelineWindowActivated(object sender, WindowActivatedEventArgs args)
    {
        _timelineWindowActive = args.WindowActivationState != WindowActivationState.Deactivated;
        if (!_timelineWindowActive) _timelineMouseOver = false;
        RefreshTimelineInk();
    }

    private void OnTimelineInkMouseMoved(object sender, PointerRoutedEventArgs args)
    {
        if (!_timelineMouseOver) OnTimelineInkMousePosition(sender, args);
    }

    private void OnTimelineInkMousePosition(object sender, PointerRoutedEventArgs args)
    {
        // A touch contact/keyboard focus has no mouse location to retain.
        if (args.Pointer.PointerDeviceType != PointerDeviceType.Mouse) return;
        var p = args.GetCurrentPoint(PlayerTimeline).Position;
        SetTimelineInkMouseOver(CanInteractWithTimelineInk &&
            p.X >= 0 && p.X < PlayerTimeline.ActualWidth && p.Y >= 0 && p.Y < PlayerTimeline.ActualHeight);
    }

    private void OnTimelineInkMouseExit(object sender, PointerRoutedEventArgs args)
    {
        if (args.Pointer.PointerDeviceType == PointerDeviceType.Mouse) SetTimelineInkMouseOver(false);
    }

    private void SetTimelineInkMouseOver(bool over)
    {
        if (_timelineMouseOver == over) return;
        _timelineMouseOver = over;
        RefreshTimelineInk();
    }

    private void OnTimelineInkSizeChanged(object sender, SizeChangedEventArgs args) => RefreshTimelineInk();
    private void OnTimelineInkValueChanged(object sender, RangeBaseValueChangedEventArgs args) => RefreshTimelineInk();
    private void OnTimelineInkFocusChanged(object sender, RoutedEventArgs args) => RefreshTimelineInk();
    private void OnTimelineInkStateChanged(object sender, VisualStateChangedEventArgs args) => RefreshTimelineInk();

    private void RefreshTimelineInk()
    {
        if (PlayerTimeline is null || TimelineInk is null || TimelineInk.ActualWidth <= 0 ||
            TimelineInk.ActualHeight <= 0) return;

        // Stock CommonStates may drop back to Normal on release without leaving
        // the timeline. A real mouse position retains its visual hover independently.
        bool canShow = CanInteractWithTimelineInk;
        bool hot = canShow && (_timelineMouseOver || _timelineInkStates?.CurrentState?.Name == "Pressed");
        bool thumb = hot || (canShow && PlayerTimeline.FocusState == FocusState.Keyboard);
        double scale = PlayerChrome.AtWidth(PlayerRoot.ActualWidth).SeekPreviewScale;
        double h = (hot ? 10 : 6) * scale;
        double y = TimelineInk.ActualHeight / 2;
        double width = TimelineInk.ActualWidth;
        double range = PlayerTimeline.Maximum - PlayerTimeline.Minimum;
        double played = range <= 0 ? 0 : width * Math.Clamp((PlayerTimeline.Value - PlayerTimeline.Minimum) / range, 0, 1);

        TimelineRailInk.Width = width;
        TimelinePlayedInk.Width = played;
        TimelineRailInk.Height = TimelinePlayedInk.Height = h;
        TimelineRailInk.RadiusX = TimelineRailInk.RadiusY = h / 2;
        TimelinePlayedInk.RadiusX = TimelinePlayedInk.RadiusY = h / 2;
        Canvas.SetTop(TimelineRailInk, y - h / 2);
        Canvas.SetTop(TimelinePlayedInk, y - h / 2);
        TimelineThumbInk.Visibility = thumb ? Visibility.Visible : Visibility.Collapsed;
        if (thumb)
        {
            double size = 22 * scale;
            TimelineThumbInk.Width = TimelineThumbInk.Height = size;
            Canvas.SetLeft(TimelineThumbInk, played - size / 2);
            Canvas.SetTop(TimelineThumbInk, y - size / 2);
        }
    }
}
