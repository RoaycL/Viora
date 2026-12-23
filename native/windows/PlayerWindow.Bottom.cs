using System;
using System.Collections.Generic;
using System.Globalization;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Windows.Media.Playback;

namespace Viora.WinUI;

public sealed partial class PlayerWindow
{
    private DispatcherQueueTimer? _bottomRefresh;
    private DispatcherQueueTimer? _timelineCommit;
    private MediaPlayer? _pendingTimelineOwner;
    private bool _pointerOnBottom;
    private bool _timelinePointerDown;
    private bool _writingOverlay;
    private bool _useSystemTransport;
    private bool _bottomMinimized;

    private bool HasLocalOverlay => _localRateOwner is not null && _player is not null;

    private void InitializeBottomChrome()
    {
        _bottomRefresh = DispatcherQueue.CreateTimer();
        _bottomRefresh.Interval = TimeSpan.FromMilliseconds(250);
        _bottomRefresh.Tick += (_, _) => RefreshBottomChrome();
        var window = AppWindow;
        _bottomMinimized = window.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized };
        window.Changed += OnBottomWindowChanged;
        Closed += (_, _) => Release("detachBottomWindow", () => window.Changed -= OnBottomWindowChanged);
        _timelineCommit = DispatcherQueue.CreateTimer();
        _timelineCommit.Interval = TimeSpan.FromMilliseconds(120);
        _timelineCommit.IsRepeating = false;
        _timelineCommit.Tick += (_, _) => CommitTimeline();
        PlayerBottom.PointerEntered += (_, _) => { _pointerOnBottom = true; ShowPlayerChrome(); };
        PlayerBottom.PointerExited += (_, _) => { _pointerOnBottom = false; ShowPlayerChrome(); };
        PlayerTimeline.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler((_, _) =>
        {
            _timelinePointerDown = true;
            _timelineCommit?.Stop();
            CancelPreview();
        }), true);
        PlayerTimeline.AddHandler(UIElement.PointerReleasedEvent,
            new PointerEventHandler((_, _) => FinishTimelineGesture()), true);
        PlayerTimeline.PointerCaptureLost += (_, _) => FinishTimelineGesture();
        PlayerTimeline.PointerCanceled += (_, _) => ClearTimeline();
    }

    private void OnBottomWindowChanged(AppWindow window, AppWindowChangedEventArgs args)
    {
        if (_closed) return;
        var minimized = window.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized };
        if (_bottomMinimized == minimized) return;
        _bottomMinimized = minimized;
        if (minimized) _bottomRefresh?.Stop();
        else
        {
            UpdateBottomChromeVisibility();
            RefreshBottomChrome();
        }
    }

    private void LayoutBottomChrome(PlayerChrome layout)
    {
        double scale = layout.SeekPreviewScale;
        PositionLabel.Width = DurationLabel.Width = layout.TimeColumn;
        PositionLabel.FontSize = DurationLabel.FontSize = layout.TimeText;
        PlayerBottom.Margin = new Thickness(layout.HorizontalInset, 0, layout.HorizontalInset, layout.NoticeBottom);
        PlayerControlRow.Margin = new Thickness(0, layout.BottomRowGap, 0, 0);
        OverlayPlay.Width = OverlayPlay.Height = layout.PlayWidth;
        OverlayPlaySymbol.FontSize = layout.PlayGlyph;
        OverlayMute.Width = OverlayMute.Height = layout.TopButton;
        OverlayMuteSymbol.FontSize = 34 * scale;
        OverlayVolume.Width = 120 * scale;
        OverlayRate.MinHeight = layout.TopButton;
        OverlayRate.FontSize = layout.TimeText;
        if (HasLocalOverlay) PlayerNotice.Margin = new Thickness(layout.HorizontalInset, 0, layout.HorizontalInset, 170 * scale);
    }

    private void ConfigureBottomChrome()
    {
        if (!HasLocalOverlay) return;
        SyncSystemTransport();
        LayoutBottomChrome(PlayerChrome.AtWidth(PlayerRoot.ActualWidth));
        RefreshBottomChrome();
    }

    private void SyncSystemTransport()
    {
        if (HasLocalOverlay) Video.AreTransportControlsEnabled = _useSystemTransport || Video.IsFullWindow;
        UpdateBottomChromeVisibility();
    }

    private void UpdateBottomChromeVisibility()
    {
        PlayerMore.Visibility = PlayerFullscreen.Visibility = PlayerAudio.Visibility = PlayerCaptions.Visibility =
            HasLocalOverlay ? Visibility.Visible : Visibility.Collapsed;
        var visible = !_closed && HasLocalOverlay && !Video.IsFullWindow && !_useSystemTransport &&
            PlayerHeader.Visibility == Visibility.Visible;
        PlayerBottom.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        if (visible && !_bottomMinimized && _bottomRefresh is { IsRunning: false }) _bottomRefresh.Start();
        else if (!visible) _bottomRefresh?.Stop();
    }

    private void ToggleSystemTransport()
    {
        if (!HasLocalOverlay) return;
        _useSystemTransport = !_useSystemTransport;
        ClearTimeline();
        SyncSystemTransport();
        RefreshBottomChrome();
    }

    private void RefreshBottomChrome()
    {
        if (_closed || _bottomMinimized || !HasLocalOverlay || PlayerBottom.Visibility != Visibility.Visible || _player is not { } player) return;
        try
        {
            var session = player.PlaybackSession;
            long duration = Math.Max(0, session.NaturalDuration.Ticks / TimeSpan.TicksPerMillisecond);
            bool isPlaying = session.PlaybackState == MediaPlaybackState.Playing;
            bool muted = player.IsMuted;
            _writingOverlay = true;
            DurationLabel.Text = KeyboardSeek.Clock(duration);
            PlayerTimeline.IsEnabled = _progress is { Started: true } && session.CanSeek && duration > 0;
            if (!_timelinePointerDown && _pendingTimelineOwner is null)
            {
                var position = Math.Clamp(session.Position.Ticks / TimeSpan.TicksPerMillisecond, 0, duration);
                PlayerTimeline.Maximum = Math.Max(1, duration);
                PlayerTimeline.Value = position;
                PositionLabel.Text = KeyboardSeek.Clock(position);
            }
            OverlayVolume.Value = muted ? 0 : player.Volume * 100;
            OverlayPlaySymbol.Glyph = isPlaying ? "\uE769" : "\uE768";
            OverlayMuteSymbol.Glyph = muted || player.Volume == 0 ? "\uE74F" : "\uE767";
            AutomationProperties.SetName(OverlayPlay, isPlaying ? "暂停" : "播放");
            AutomationProperties.SetName(OverlayMute, muted ? "取消静音" : "静音");
            var playbackRate = session.PlaybackRate;
            OverlayRate.Content = playbackRate == 1 ? "倍速" : playbackRate.ToString("0.##", CultureInfo.InvariantCulture) + "x";
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            _bottomRefresh?.Stop();
            ControlFailed("refreshOverlay", error);
        }
        finally { _writingOverlay = false; }
    }

    private void ToggleOverlayPlay(object sender, RoutedEventArgs args)
    {
        if (!HasLocalOverlay || _player is not { } player) return;
        try
        {
            if (player.PlaybackSession.PlaybackState == MediaPlaybackState.Playing) player.Pause();
            else player.Play();
            ShowPlayerChrome();
            RefreshBottomChrome();
        }
        catch (Exception error) when (error is not OutOfMemoryException) { ControlFailed("overlayPlay", error); }
    }

    private void ToggleOverlayMute(object sender, RoutedEventArgs args)
    {
        if (!HasLocalOverlay || _player is not { } player) return;
        try { player.IsMuted = !player.IsMuted; RefreshBottomChrome(); }
        catch (Exception error) when (error is not OutOfMemoryException) { ControlFailed("overlayMute", error); }
    }

    private void OnOverlayVolumeChanged(object sender, RangeBaseValueChangedEventArgs args)
    {
        if (_writingOverlay || !HasLocalOverlay || _player is not { } player) return;
        try
        {
            player.Volume = Math.Clamp(args.NewValue / 100, 0, 1);
            if (args.NewValue > 0) player.IsMuted = false;
        }
        catch (Exception error) when (error is not OutOfMemoryException) { ControlFailed("overlayVolume", error); }
    }

    private void OnTimelineChanged(object sender, RangeBaseValueChangedEventArgs args)
    {
        if (_writingOverlay || !HasLocalOverlay || !PlayerTimeline.IsEnabled || _player is not { } player) return;
        _pendingTimelineOwner = player;
        PositionLabel.Text = KeyboardSeek.Clock((long)args.NewValue);
        if (!_timelinePointerDown) ArmTimeline();
    }

    private void FinishTimelineGesture()
    {
        _timelinePointerDown = false;
        if (_pendingTimelineOwner is not null) ArmTimeline();
    }

    private void ArmTimeline()
    {
        _timelineCommit?.Stop();
        _timelineCommit?.Start();
    }

    private void ClearTimeline()
    {
        _timelineCommit?.Stop();
        _pendingTimelineOwner = null;
        _timelinePointerDown = false;
    }

    private void CommitTimeline()
    {
        var owner = _pendingTimelineOwner;
        ClearTimeline();
        if (_closed || owner is null || !ReferenceEquals(owner, _player) ||
            _progress is not { Started: true } state || PlayerBottom.Visibility != Visibility.Visible) return;
        try
        {
            var session = owner.PlaybackSession;
            long duration = session.NaturalDuration.Ticks / TimeSpan.TicksPerMillisecond;
            if (duration <= 0 || !session.CanSeek) { RefreshBottomChrome(); return; }
            CancelPreview();
            long target = SeekPosition.TargetMs((long)PlayerTimeline.Value, 0, duration);
            session.Position = TimeSpan.FromMilliseconds(target);
            _seeking = true;
            state.Seek(target);
            Save(state, target);
        }
        catch (Exception error) when (error is not OutOfMemoryException) { ControlFailed("overlaySeek", error); }
    }

    private void OpenOverlayRate(object sender, RoutedEventArgs args)
    {
        if (!HasLocalOverlay || _player is not { } owner) return;
        var menu = new MenuFlyout();
        FillOverlayRateMenu(owner, menu.Items);
        try { ShowChromeMenu(menu, OverlayRate); }
        catch (Exception error) when (error is not OutOfMemoryException) { ControlFailed("overlayRateMenu", error); }
    }

    private void FillOverlayRateMenu(MediaPlayer owner, IList<MenuFlyoutItemBase> rows, Func<bool>? current = null)
    {
        foreach (double rate in KeyboardPlaybackRate.Steps)
        {
            var row = new MenuFlyoutItem { Text = rate.ToString("0.##", CultureInfo.InvariantCulture) + "x" };
            row.Click += (_, _) =>
            {
                if (_closed || !ReferenceEquals(owner, _player) || (current is not null && !current())) return;
                try
                {
                    var session = owner.PlaybackSession;
                    if (!session.IsSupportedPlaybackRateRange(rate, rate))
                    {
                        Status.Text = "当前视频不支持所选倍速。";
                        return;
                    }
                    session.PlaybackRate = rate;
                    RefreshBottomChrome();
                }
                catch (Exception error) when (error is not OutOfMemoryException) { ControlFailed("overlayRate", error); }
            };
            rows.Add(row);
        }
    }

    private void ResetBottomChrome()
    {
        CloseMoreMenu();
        ClearTimeline();
        _bottomRefresh?.Stop();
        _pointerOnBottom = false;
        _useSystemTransport = false;
        if (_closed) return;
        Video.AreTransportControlsEnabled = true;
        UpdateBottomChromeVisibility();
        LayoutPlayerChrome(PlayerRoot.ActualWidth);
    }
}
