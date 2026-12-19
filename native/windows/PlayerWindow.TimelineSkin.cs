using System;
using System.Linq;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;

namespace Viora.WinUI;

public sealed partial class PlayerWindow
{
    private VisualStateGroup? _timelineInkStates;
    private long? _timelineMaximumWatch;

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
        PlayerTimeline.ValueChanged += OnTimelineInkValueChanged;
        PlayerTimeline.GotFocus += OnTimelineInkFocusChanged;
        PlayerTimeline.LostFocus += OnTimelineInkFocusChanged;
        _timelineMaximumWatch = PlayerTimeline.RegisterPropertyChangedCallback(RangeBase.MaximumProperty,
            (_, _) => RefreshTimelineInk());
        RefreshTimelineInk();
    }

    private void UnmountTimelineInk(object sender, RoutedEventArgs args)
    {
        if (_timelineInkStates is { } states) states.CurrentStateChanged -= OnTimelineInkStateChanged;
        _timelineInkStates = null;
        PlayerTimeline.ValueChanged -= OnTimelineInkValueChanged;
        PlayerTimeline.GotFocus -= OnTimelineInkFocusChanged;
        PlayerTimeline.LostFocus -= OnTimelineInkFocusChanged;
        if (_timelineMaximumWatch is { } token)
        {
            PlayerTimeline.UnregisterPropertyChangedCallback(RangeBase.MaximumProperty, token);
            _timelineMaximumWatch = null;
        }
    }

    private void OnTimelineInkSizeChanged(object sender, SizeChangedEventArgs args) => RefreshTimelineInk();
    private void OnTimelineInkValueChanged(object sender, RangeBaseValueChangedEventArgs args) => RefreshTimelineInk();
    private void OnTimelineInkFocusChanged(object sender, RoutedEventArgs args) => RefreshTimelineInk();
    private void OnTimelineInkStateChanged(object sender, VisualStateChangedEventArgs args) => RefreshTimelineInk();

    private void RefreshTimelineInk()
    {
        if (PlayerTimeline is null || TimelineInk is null || TimelineInk.ActualWidth <= 0 ||
            TimelineInk.ActualHeight <= 0) return;

        // WinUI owns every value change and gesture. Read its common visual state;
        // never hit-test, capture, feed coordinates back into it, or schedule seeks here.
        bool hot = PlayerTimeline.IsEnabled && (_timelineInkStates?.CurrentState?.Name is "PointerOver" or "Pressed");
        bool thumb = hot || (PlayerTimeline.IsEnabled && PlayerTimeline.FocusState == FocusState.Keyboard);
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
