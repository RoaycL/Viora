using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Graphics;
using Windows.UI;

namespace Viora.WinUI;

internal sealed partial class ShellWindow
{
    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hwnd);

    private Grid? _titleDrag;

    private const double CaptionHeight = 34;

    private void InstallStableTitleBar()
    {
        if (!AppWindowTitleBar.IsCustomizationSupported()) return;
        var drag = new Grid
        {
            Height = CaptionHeight,
            VerticalAlignment = VerticalAlignment.Top,
            Background = new SolidColorBrush(Colors.Transparent),
        };
        try
        {
            ExtendsContentIntoTitleBar = true;
            var titleBar = AppWindow.TitleBar;
            titleBar.PreferredHeightOption = TitleBarHeightOption.Standard;
            titleBar.ButtonBackgroundColor = Colors.Transparent;
            titleBar.ButtonInactiveBackgroundColor = Colors.Transparent;
            titleBar.ButtonForegroundColor = Color.FromArgb(0xB3, 255, 255, 255);
            titleBar.ButtonInactiveForegroundColor = Color.FromArgb(0x88, 255, 255, 255);
            titleBar.ButtonHoverForegroundColor = Colors.White;
            titleBar.ButtonHoverBackgroundColor = Color.FromArgb(0x24, 255, 255, 255);
            Canvas.SetZIndex(drag, 100); // over the player page too
            _root.Children.Add(drag);
            SetTitleBar(drag);
            _titleDrag = drag;
        }
        catch (COMException error)
        {
            _root.Children.Remove(drag);
            ExtendsContentIntoTitleBar = false;
            Debug.WriteLine($"Windows title bar fallback (0x{error.HResult:X8}).");
        }
    }

#if VIORA_ENGINE
    private const double CaptionButtonWidth = 46;
    private Button? _captionBack;
    private Grid? _fullCaption;
    private bool _canRevealCaption;

    private static Button CaptionButton(string label, string glyph, Action click)
    {
        var button = new Button
        {
            Width = CaptionButtonWidth, Height = CaptionHeight, Padding = new Thickness(0),
            BorderThickness = new Thickness(0), CornerRadius = new CornerRadius(0),
            Background = Neutral, Foreground = White, IsTabStop = false, AllowFocusOnInteraction = false,
            Content = new FontIcon { Glyph = glyph, FontSize = 16 },
        };
        AutomationProperties.SetName(button, label);
        ToolTipService.SetToolTip(button, label);
        button.Click += (_, _) => click();
        return button;
    }

    private void InstallCaptionActions()
    {
        // Keep the button outside SetTitleBar's non-client hit rectangle. The
        // remaining strip still supports native dragging and double-click.
        _captionBack = CaptionButton("返回", "\uE72B", () =>
        {
            _keyboard = false;
            NavigateBack(false);
        });
        _captionBack.HorizontalAlignment = HorizontalAlignment.Left;
        _captionBack.VerticalAlignment = VerticalAlignment.Top;
        Canvas.SetZIndex(_captionBack, 102);
        _root.Children.Add(_captionBack);

        // The fullscreen presenter has no system caption buttons. Reveal the
        // shell controls at the top edge without leaving a hit target over the page.
        var strip = new Grid { Background = Neutral };
        strip.DoubleTapped += (_, _) => ToggleShellFullscreen();
        var controls = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        controls.Children.Add(CaptionButton("最小化", "\uE921", () =>
        {
            AppWindow.SetPresenter(AppWindowPresenterKind.Overlapped);
            (AppWindow.Presenter as OverlappedPresenter)?.Minimize();
        }));
        controls.Children.Add(CaptionButton("退出全屏", "\uE73F", ToggleShellFullscreen));
        controls.Children.Add(CaptionButton("关闭", "\uE8BB", Close));
        _fullCaption = new Grid
        {
            Height = CaptionHeight, VerticalAlignment = VerticalAlignment.Top, Visibility = Visibility.Collapsed,
            Children = { strip, controls },
        };
        Canvas.SetZIndex(_fullCaption, 101);
        _root.Children.Add(_fullCaption);
        AppWindow.Changed += (_, e) =>
        {
            if (_exiting) return;
            if (e.DidPresenterChange) UpdateCaption();
            UpdateHomeRotation();
        };
        _root.AddHandler(UIElement.PointerMovedEvent, new PointerEventHandler((_, e) =>
        {
            if (!_canRevealCaption) return;
            var shown = _fullCaption.Visibility == Visibility.Visible;
            var reveal = e.GetCurrentPoint(_root).Position.Y < (shown ? CaptionHeight : 4);
            if (shown != reveal) UpdateCaption(reveal);
        }), true);
        UpdateCaption();
    }

    private void ToggleShellFullscreen() => AppWindow.SetPresenter(AppWindow.Presenter.Kind == AppWindowPresenterKind.FullScreen
        ? AppWindowPresenterKind.Overlapped : AppWindowPresenterKind.FullScreen);

    private void UpdateCaption(bool reveal = false)
    {
        if (_captionBack is null || _fullCaption is null) return;
        var full = AppWindow.Presenter.Kind == AppWindowPresenterKind.FullScreen;
        _canRevealCaption = _mpvPage is null && full;
        var back = _mpvPage is null && InEngineChild && (!full || reveal);
        _captionBack.Visibility = back ? Visibility.Visible : Visibility.Collapsed;
        _fullCaption.Visibility = _canRevealCaption && reveal ? Visibility.Visible : Visibility.Collapsed;
        if (_titleDrag is not { } drag) return;
        drag.Margin = new Thickness(back && !full ? CaptionButtonWidth : 0, 0, 0, 0);
        if (_mpvPage is null) drag.Visibility = full ? Visibility.Collapsed : Visibility.Visible;
    }
#endif

    private void SetStableFirstWindowPlacement()
    {
        try
        {
            var screen = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Nearest);
            if (screen is null) return;
            var work = screen.WorkArea;
            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
            var target = ShellLayout.FirstWindow(work.X, work.Y, work.Width, work.Height, GetDpiForWindow(hwnd));
            if (target.Width <= 0 || target.Height <= 0) return;
            AppWindow.MoveAndResize(new RectInt32(target.X, target.Y, target.Width, target.Height), screen);
        }
        catch (COMException error)
        {
            // Display topology may change while launching. Retain the system placement.
            Debug.WriteLine($"Initial Windows placement unavailable (0x{error.HResult:X8}).");
        }
    }
}
