using System;
using Microsoft.UI.Dispatching;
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
    private OverlayRateMenu? _overlayRateMenu;

    private sealed class OverlayRateMenu(MediaPlayer owner, MenuFlyout flyout,
        (double Rate, string Label, MenuFlyoutItem Row)[] choices)
    {
        internal MediaPlayer Owner { get; } = owner;
        internal MenuFlyout Flyout { get; } = flyout;
        internal void Refresh(double applied)
        {
            foreach (var (rate, label, row) in choices)
            {
                var text = PlayerChrome.RateChoiceText(label, rate, applied);
                if (row.Text != text)
                {
                    row.Text = text;
                    AutomationProperties.SetItemStatus(row, rate == applied ? "当前倍速" : string.Empty);
                }
            }
        }
    }

    private bool HasLocalOverlay => _localRateOwner is not null && _player is not null;

    private void InitializeBottomChrome()
    {
        _bottomRefresh = DispatcherQueue.CreateTimer();
        _bottomRefresh.Interval = TimeSpan.FromMilliseconds(250);
        _bottomRefresh.Tick += (_, _) => RefreshBottomChrome();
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

    private void LayoutBottomChrome(PlayerChrome layout)
    {
        double scale = layout.SeekPreviewScale;
        PositionLabel.Width = DurationLabel.Width = layout.TimeColumn;
        PositionLabel.FontSize = DurationLabel.FontSize = layout.TimeText;
        PlayerBottom.Margin = new Thickness(layout.HorizontalInset, 0, layout.HorizontalInset, layout.NoticeBottom);
        PlayerControlRow.Margin = new Thickness(0, layout.BottomRowGap, 0, 0);
        OverlayPlay.Width = OverlayPlay.Height = layout.PlayWidth;
        OverlayPlayIcon.Width = OverlayPlayIcon.Height = layout.PlayGlyph;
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
        if (visible && _bottomRefresh is { IsRunning: false }) _bottomRefresh.Start();
        else if (!visible) _bottomRefresh?.Stop();
    }

    private void ToggleSystemTransport(object sender, RoutedEventArgs args)
    {
        if (!HasLocalOverlay) return;
        _useSystemTransport = !_useSystemTransport;
        ClearTimeline();
        SyncSystemTransport();
        RefreshBottomChrome();
    }

    private void RefreshBottomChrome()
    {
        if (_closed || !HasLocalOverlay || PlayerBottom.Visibility != Visibility.Visible || _player is not { } player) return;
        try
        {
            var session = player.PlaybackSession;
            long duration = Math.Max(0, session.NaturalDuration.Ticks / TimeSpan.TicksPerMillisecond);
            bool isPlaying = session.PlaybackState == MediaPlaybackState.Playing;
            bool muted = player.IsMuted;
            double volume = player.Volume;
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
            OverlayVolume.Value = muted ? 0 : volume * 100;
            OverlayPlayFill.Visibility = isPlaying ? Visibility.Collapsed : Visibility.Visible;
            OverlayPauseFill.Visibility = isPlaying ? Visibility.Visible : Visibility.Collapsed;
            OverlayMuteSymbol.Glyph = PlayerChrome.VolumeGlyph(volume, muted);
            AutomationProperties.SetName(OverlayPlay, isPlaying ? "暂停" : "播放");
            AutomationProperties.SetName(OverlayMute, muted ? "取消静音" : "静音");
            var playbackRate = session.PlaybackRate;
            OverlayRate.Content = playbackRate == 1 ? "倍速" : PlayerChrome.RateChoiceLabel(playbackRate);
            if (_overlayRateMenu is { } menu && ReferenceEquals(menu.Owner, player))
                menu.Refresh(playbackRate);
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
        if (_closed || !HasLocalOverlay || _player is not { } owner || _overlayRateMenu is not null) return;
        var menu = new MenuFlyout();
        var choices = new (double Rate, string Label, MenuFlyoutItem Row)[KeyboardPlaybackRate.Steps.Length];
        int index = 0;
        foreach (double rate in KeyboardPlaybackRate.Steps)
        {
            string label = PlayerChrome.RateChoiceLabel(rate);
            var row = new MenuFlyoutItem { Text = label };
            AutomationProperties.SetName(row, label);
            row.Click += (_, _) =>
            {
                if (_closed || !ReferenceEquals(owner, _player)) return;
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
            choices[index++] = (rate, label, row);
            menu.Items.Add(row);
        }
        var presentation = new OverlayRateMenu(owner, menu, choices);
        void ClearMenu()
        {
            if (ReferenceEquals(_overlayRateMenu, presentation)) _overlayRateMenu = null;
        }
        menu.Closed += (_, _) => ClearMenu();
        try
        {
            presentation.Refresh(owner.PlaybackSession.PlaybackRate);
            _overlayRateMenu = presentation;
            ShowChromeMenu(menu, OverlayRate);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            ClearMenu();
            ControlFailed("overlayRateMenu", error);
        }
    }

    private void ResetBottomChrome()
    {
        ClearTimeline();
        _bottomRefresh?.Stop();
        _pointerOnBottom = false;
        _useSystemTransport = false;
        var retiredMenu = _overlayRateMenu;
        _overlayRateMenu = null;
        if (_closed) return;
        if (retiredMenu is not null) Release("hideRetiredRateMenu", retiredMenu.Flyout.Hide);
        Video.AreTransportControlsEnabled = true;
        UpdateBottomChromeVisibility();
        LayoutPlayerChrome(PlayerRoot.ActualWidth);
    }
}
