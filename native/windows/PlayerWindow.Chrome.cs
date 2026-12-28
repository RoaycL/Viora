using System;
using System.Globalization;
using System.IO;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.Media.Playback;

namespace Viora.WinUI;

public sealed partial class PlayerWindow
{
    private DispatcherQueueTimer? _chromeTimer;
    private bool _pointerOnHeader;
    private bool _chromeReady;
    private int _openChromeMenus;
    private int _clockMinute = -1;

    private void InitializePlayerChrome()
    {
        _chromeReady = true;
        LayoutPlayerChrome(PlayerRoot.ActualWidth);
        _chromeTimer = DispatcherQueue.CreateTimer();
        _chromeTimer.Interval = TimeSpan.FromSeconds(PlayerChrome.AutoHideSeconds);
        _chromeTimer.IsRepeating = false;
        _chromeTimer.Tick += (_, _) => HideChromeWhenPlaying();
        // A handled transport/pointer event may still keep the desktop OSD visible.
        var revealOnPointer = new PointerEventHandler((_, _) => ShowPlayerChrome());
        PlayerRoot.PointerEntered += revealOnPointer;
        Video.AddHandler(UIElement.PointerMovedEvent, revealOnPointer, true);
        PlayerHeader.PointerEntered += (_, _) => { _pointerOnHeader = true; ShowPlayerChrome(); };
        PlayerHeader.PointerExited += (_, _) => { _pointerOnHeader = false; ShowPlayerChrome(); };
        Status.RegisterPropertyChangedCallback(TextBlock.TextProperty, (_, _) => SyncChromeNotice());
        InitializeBottomChrome();
        ShowPlayerChrome();
    }

    private void LayoutPlayerChrome(double width)
    {
        var layout = PlayerChrome.AtWidth(width);
        PlayerHeader.Margin = new Thickness(layout.HorizontalInset, layout.TopInset, layout.HorizontalInset, 0);
        PlayerNotice.Margin = new Thickness(layout.HorizontalInset, 0, layout.HorizontalInset, layout.NoticeBottom);
        PlayerTitle.Margin = new Thickness(layout.TitleLeadingGap, 0, layout.TitleTrailingGap, 0);
        PlayerTitle.FontSize = layout.TitleSize;
        LayoutHeaderIcon(CloseButton, layout);
        LayoutHeaderIcon(PlayerFullscreen, layout);
        LayoutHeaderIcon(PlayerAudio, layout);
        LayoutHeaderIcon(PlayerCaptions, layout);
        LayoutHeaderIcon(PlayerMore, layout);
        OpenButton.MinHeight = layout.TopButton;
        OpenButton.FontSize = PlayerClock.FontSize = Status.FontSize = ResumeNotice.FontSize = layout.StatusSize;
        PlayerClock.Margin = new Thickness(layout.ClockLeadingGap, 0, 0, 0);
        PreviewScale.ScaleX = PreviewScale.ScaleY = layout.SeekPreviewScale;
        LayoutBottomChrome(layout);
    }

    private static void LayoutHeaderIcon(Button button, PlayerChrome layout)
    {
        button.Width = button.Height = layout.TopButton;
        button.Margin = new Thickness(layout.TopButtonSideInset, 0, layout.TopButtonSideInset, 0);
        button.Padding = new Thickness(0);
    }

    private void SetPlayerChromeTitle(LocalHistory.Video? video)
    {
        string? name = video is null ? null : Path.GetFileNameWithoutExtension(video.Title);
        PlayerTitle.Text = string.IsNullOrWhiteSpace(name) ? PlayerChrome.IdleTitle : name;
        SyncChromeNotice();
        ShowPlayerChrome();
    }

    private void SyncChromeNotice() =>
        Status.Opacity = PlayerChrome.HasVisibleNotice(Status.Text, _player is not null) ? 1 : 0;

    private void ShowPlayerChrome()
    {
        if (_closed) return;
        PlayerHeader.Visibility = ChromeShade.Visibility = Visibility.Visible;
        UpdateBottomChromeVisibility();
        RefreshPlayerClock();
        _chromeTimer?.Stop();
        if (_player != null) _chromeTimer?.Start();
    }

    private void RefreshPlayerClock()
    {
        var now = DateTime.Now;
        int minute = now.Hour * 60 + now.Minute;
        if (minute == _clockMinute) return;
        PlayerClock.Text = now.ToString("HH:mm", CultureInfo.InvariantCulture);
        _clockMinute = minute;
    }

    private void HideChromeWhenPlaying()
    {
        if (_closed || _player is not { } player) return;
        // Reuse the existing visibility check while controls stay up, even on pause.
        RefreshPlayerClock();
        if (_pointerOnHeader || _pointerOnBottom || _openChromeMenus != 0 || player.PlaybackSession.PlaybackState != MediaPlaybackState.Playing)
        {
            _chromeTimer?.Start();
            return;
        }
        // Avoid collapsing a focused keyboard control. Move Back/seek input to the actual video.
        if (PlayerHeader.XamlRoot is { } root && FocusManager.GetFocusedElement(root) is DependencyObject focus)
        {
            for (DependencyObject? node = focus; node is not null; node = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetParent(node))
                if (ReferenceEquals(node, PlayerHeader) || ReferenceEquals(node, PlayerBottom)) { _chromeTimer?.Start(); return; }
        }
        PlayerHeader.Visibility = ChromeShade.Visibility = Visibility.Collapsed;
        UpdateBottomChromeVisibility();
    }

    private void ShowChromeMenu(MenuFlyout menu, Control owner)
    {
        if (_closed || _asking || !owner.IsLoaded || owner.XamlRoot is not { IsHostVisible: true } root ||
            !ReferenceEquals(root, PlayerRoot.XamlRoot))
        {
            ForgetMoreMenu(menu);
            return;
        }
        bool counted = true;
        _openChromeMenus++;
        void ReleaseMenu()
        {
            if (!counted) return;
            counted = false;
            _openChromeMenus--;
            if (PlayerRoot.IsLoaded) ShowPlayerChrome();
        }
        menu.Closed += (_, _) => ReleaseMenu();
        try
        {
            ShowPlayerChrome();
            menu.ShowAt(owner);
        }
        catch (Exception e) when (e.HResult == unchecked((int)0x80070490))
        {
            // The anchor can disappear as Windows switches video presentation.
            ForgetMoreMenu(menu);
            ReleaseMenu();
#if VIORA_ENGINE
            EngineTrial.AppLog.Fault("Player.MenuFlyout", e);
#else
            Log("menuFlyout", "failed", $"0x{e.HResult:X8}");
#endif
        }
        catch
        {
            ReleaseMenu();
            throw;
        }
    }

    private void ResetPlayerChrome()
    {
        _chromeTimer?.Stop();
        _pointerOnHeader = false;
        ResetBottomChrome();
        if (!_closed) SetPlayerChromeTitle(null);
    }
}
