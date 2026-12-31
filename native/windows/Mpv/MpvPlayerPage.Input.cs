#if VIORA_ENGINE
using System;
using System.Runtime.InteropServices;
using Microsoft.UI.Input;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Viora.WinUI.EngineTrial;
using Windows.Foundation;
using Windows.System;

namespace Viora.WinUI.Mpv;

/// <summary>Mouse, keys, full screen and the small window, as in the stable player on Windows.</summary>
internal sealed partial class MpvPlayerPage
{
    // ---- mouse: click pauses, double click fills the screen, right click opens the settings, the wheel is the volume ----

    private Point? _lastPointer;
    private bool _dialog;
    private readonly PauseClick _pauseClick = new();
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _pauseTimer;

    public void CancelGestures()
    {
        ReleaseBoost();
        _pauseClick.Cancel();
        _pauseTimer?.Stop();
    }

    private void WireInput()
    {
        LoadBoostKey();
        AddHandler(KeyUpEvent, new KeyEventHandler((_, e) =>
        {
            if (e.Key == _boostKey && _boost.Active) { ReleaseBoost(); e.Handled = true; }
        }), true);
        LostFocus += (_, _) => ReleaseBoost();
        // A first click waits a moment: a double click must not pause.
        var click = _pauseTimer = DispatcherQueue.CreateTimer();
        click.IsRepeating = false;
        click.Tick += (_, _) =>
        {
            if (_pauseClick.Take(Environment.TickCount64) && !_closed && !_mini && !_dialog && !_switching &&
                _panel is null && _still is null && !_menu.IsOpen) TogglePause();
        };
        _hit.Tapped += (_, _) =>
        {
            if (_panel is not null) { ClosePanel(); return; }
            var delay = GetDoubleClickTime();
            _pauseClick.Schedule(Environment.TickCount64, delay);
            click.Interval = TimeSpan.FromMilliseconds(delay);
            click.Start();
        };
        _hit.DoubleTapped += (_, _) => { CancelGestures(); ToggleFullscreen(); };
        _hit.RightTapped += (_, e) =>
        {
            var at = e.GetPosition(_design);
            OpenMoreMenu(new Rect(at.X, at.Y, 0, 0), keyboard: false);
        };
        _hit.PointerWheelChanged += (_, e) =>
        {
            var wheel = e.GetCurrentPoint(_hit).Properties;
            if (wheel.IsHorizontalMouseWheel || wheel.MouseWheelDelta == 0) return;
            e.Handled = true;
            SetVolume(_volume + Math.Sign(wheel.MouseWheelDelta) * 0.05);
        };
        AddHandler(PointerMovedEvent, new PointerEventHandler((_, e) =>
        {
            // Layout changes under a still pointer also raise this: only a real move wakes the controls.
            var at = e.GetCurrentPoint(this).Position;
            if (_lastPointer is { } last && Math.Abs(last.X - at.X) < 1 && Math.Abs(last.Y - at.Y) < 1) return;
            var first = _lastPointer is null;
            _lastPointer = at;
            if (!first) ShowOsd();
        }), true);
        AddHandler(PointerPressedEvent, new PointerEventHandler((_, _) => { CancelGestures(); SomebodyThere(); }), true);
        PointerExited += (_, _) => { _lastPointer = null; ShowPointer(true); };
    }

    [DllImport("user32.dll")] private static extern int ShowCursor(bool show);
    [DllImport("user32.dll")] private static extern bool ReleaseCapture();
    [DllImport("user32.dll", EntryPoint = "SendMessageW")] private static extern IntPtr SendMessage(IntPtr window, uint message, IntPtr w, IntPtr l);
    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(IntPtr window);
    [DllImport("user32.dll")] private static extern uint GetDoubleClickTime();

    private bool _pointerHidden;

    /// <summary>The pointer goes with the controls. Windows counts the calls, so each hide has exactly one show.</summary>
    private void ShowPointer(bool show)
    {
        if (show == !_pointerHidden || !show && (_lastPointer is null || _mini || _dialog)) return;
        _pointerHidden = !show;
        ShowCursor(show);
    }

    // ---- keys ----

    private DateTime _holdSince, _holdLast;

    private double Hold(bool repeat)
    {
        var now = DateTime.UtcNow;
        if (!repeat)
        {
            _holdSince = _holdLast = now;
            return Math.Max(1, _host.SeekSeconds());
        }
        var seconds = PlayerRules.HoldSeconds(now - _holdSince, now - _holdLast);
        _holdLast = now;
        return seconds;
    }

    private static bool Down(VirtualKey key) =>
        InputKeyboardSource.GetKeyStateForCurrentThread(key).HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);

    public bool Editing => _dialog || XamlRoot is { } root &&
        FocusManager.GetFocusedElement(root) is TextBox or PasswordBox or RichEditBox;

    /// <summary>Every key of the window comes here while the player is open.</summary>
    public void OnKey(KeyRoutedEventArgs e)
    {
        if (_closed || Editing || e.KeyStatus.IsMenuKeyDown) return;
        e.Handled = Press(e.Key, e.KeyStatus.WasKeyDown);
    }

    private bool Press(VirtualKey key, bool repeat)
    {
        if (_still is not null)
        {
            if (!repeat && key is VirtualKey.Enter or VirtualKey.Space) AnswerStill(true);
            else if (!repeat && key is VirtualKey.Escape or VirtualKey.Back or VirtualKey.GoBack) AnswerStill(false);
            return true;
        }
        SomebodyThere();
        if (_menu.Key(key)) return true;
        if (_adjuster is { } adjuster && adjuster.Key(key)) return true;
        if (key is VirtualKey.Escape or VirtualKey.Back or VirtualKey.GoBack or VirtualKey.XButton1)
        {
            if (!repeat) Back();
            return true;
        }
        if (_panel is { } panel && panel.Key(key, repeat)) return true;
        bool shift = Down(VirtualKey.Shift), control = Down(VirtualKey.Control);
        if (key is VirtualKey.Left or VirtualKey.Right && (control || shift))
        {
            var way = key == VirtualKey.Left ? -1 : 1;
            if (control) ShiftSubtitle(way * 0.1);
            else SeekBy(way * 60);
            return true;
        }
        if (ReviewKey(key, repeat, shift, control)) return true;
        if (control) return false;
        switch (key)
        {
            case VirtualKey.Left or VirtualKey.J: SeekBy(-Hold(repeat)); return true;
            case VirtualKey.Right or VirtualKey.L: SeekBy(Hold(repeat)); return true;
            case VirtualKey.Up: SetVolume(_volume + 0.05, held: repeat); return true;
            case VirtualKey.Down: SetVolume(_volume - 0.05); return true;
        }
        var digit = key is >= VirtualKey.Number0 and <= VirtualKey.Number9 ? key - VirtualKey.Number0
            : key is >= VirtualKey.NumberPad0 and <= VirtualKey.NumberPad9 ? key - VirtualKey.NumberPad0 : -1;
        Action? act = key switch
        {
            VirtualKey.Enter when _countdown is not null => () => { StopCountdown(); PlayNeighbour(1); },
            VirtualKey.Enter when _retryEpisode is not null && (_skipHost.Visibility == Visibility.Visible || _error.Visibility == Visibility.Visible) => Retry,
            VirtualKey.Enter when _skip is { } skip && SkipShown => () => DoSkip(skip),
            VirtualKey.S when _skip is { } skip => () => DoSkip(skip),
            VirtualKey.Enter or VirtualKey.Space or VirtualKey.K or (VirtualKey)179 => TogglePause,
            VirtualKey.N or (VirtualKey)176 or (VirtualKey)177 => () => PlayNeighbour(key == (VirtualKey)177 || key == VirtualKey.N && shift ? -1 : 1),
            (VirtualKey)178 => Close,
            (VirtualKey)219 => () => SetRate(PlayerRules.StepRate(_rate, -1)),
            (VirtualKey)221 => () => SetRate(PlayerRules.StepRate(_rate, 1)),
            (VirtualKey)220 => () => SetRate(1),
            VirtualKey.M => ToggleMute,
            VirtualKey.I => ToggleInfo,
            VirtualKey.D => ToggleDanmaku,
            VirtualKey.F or VirtualKey.F11 => ToggleFullscreen,
            VirtualKey.P => ToggleMini,
            VirtualKey.A => CycleAudio,
            VirtualKey.C => CycleSubtitle,
            VirtualKey.Application => () => OpenMoreMenu(Center, keyboard: true),
            _ when digit >= 0 && _durationS > 0 => () => SeekBy(_durationS * digit / 10 - (_seek.Preview ?? _positionS)),
            _ => null,
        };
        if (act is null) return false;
        if (!repeat) act();
        return true;
    }

    /// <summary>One step back: menu, slider, countdown, panel, info, small window, full screen, controls, then out.</summary>
    public void Back()
    {
        if (_menu.IsOpen) _menu.Pop();
        else if (_adjuster is { } adjuster) adjuster.Finish();
        else if (_countdown is not null) { StopCountdown(); Toast("已取消自动播放下一集"); }
        else if (_panel is not null) { ClosePanel(); HideOsd(); }
        else if (_info.Visibility == Visibility.Visible) ToggleInfo();
        else if (BarFocused) Focus(FocusState.Programmatic);
        else if (_mini) ToggleMini();
        else if (Fullscreen) ToggleFullscreen();
        else if (_osdShown && _loaded && !_paused) HideOsd();
        else Close();
    }

    // ---- full screen and the small window ----

    private bool Fullscreen => _host.Window.Presenter.Kind == AppWindowPresenterKind.FullScreen;
    private bool _enteredFullscreen;

    private void ToggleFullscreen()
    {
        if (_mini) { ToggleMini(); return; }
        SetFullscreen(!Fullscreen);
        _enteredFullscreen = Fullscreen;
        ShowOsd();
    }

    /// <summary>开始播放时全屏: the window goes back when the player closes.</summary>
    public void FillScreen()
    {
        if (Fullscreen || _mini) return;
        SetFullscreen(true);
        _enteredFullscreen = true;
    }

    private void SetFullscreen(bool on)
    {
        CancelGestures();
        _host.Window.SetPresenter(on ? AppWindowPresenterKind.FullScreen : AppWindowPresenterKind.Overlapped);
        _fullButton.Set(on ? PlayerIcons.FullscreenExit : PlayerIcons.Fullscreen, on ? "退出全屏" : "全屏");
    }

    private bool _mini;
    private (PlayerBounds Bounds, uint Dpi, bool Maximized, bool Fullscreen) _before;
    private readonly Grid _miniOverlay = new() { Visibility = Visibility.Collapsed, Background = PlayerUi.Brush(0) };
    private readonly Grid _miniShade = new() { Background = PlayerUi.Brush(0x73000000), Opacity = 0, OpacityTransition = new ScalarTransition() };
    private readonly TextBlock _miniTitle = PlayerUi.Text(64, bold: true);
    private readonly Border _miniProgress = new()
    {
        Height = 22, Background = PlayerUi.Brush(0xFFFFFFFF), HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Bottom,
    };
    private Button _miniPlay = null!;
    private bool _miniHover;

    /// <summary>
    /// 512 × 288, on top, in the lower right corner: only the picture, and under the pointer the
    /// title, 还原, 关闭, play and the progress. The sizes are for a canvas shrunk to a quarter.
    /// </summary>
    private Grid BuildMini()
    {
        _miniTitle.HorizontalAlignment = HorizontalAlignment.Left;
        _miniTitle.VerticalAlignment = VerticalAlignment.Top;
        _miniTitle.Margin = new Thickness(56, 40, 420, 0);
        _miniShade.Children.Add(_miniTitle);
        _miniShade.Children.Add(new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 16, Margin = new Thickness(0, 24, 32, 0),
            HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top,
            Children = { MiniButton(PlayerIcons.OpenInFull, "还原", 170, ToggleMini), MiniButton(PlayerIcons.Close, "关闭", 170, Close) },
        });
        _miniPlay = MiniButton(PlayerIcons.Pause, "暂停", 260, TogglePause);
        _miniPlay.HorizontalAlignment = HorizontalAlignment.Center;
        _miniPlay.VerticalAlignment = VerticalAlignment.Center;
        _miniShade.Children.Add(_miniPlay);
        _miniShade.Children.Add(_miniProgress);
        _miniOverlay.Children.Add(_miniShade);
        _miniOverlay.PointerEntered += (_, _) => { _miniHover = true; ShowMiniPlaying(); };
        _miniOverlay.PointerExited += (_, _) => { _miniHover = false; ShowMiniPlaying(); };
        _miniOverlay.DoubleTapped += (_, e) => { e.Handled = true; ToggleMini(); };
        // Anywhere but a button drags the window.
        _miniOverlay.PointerPressed += (_, e) =>
        {
            if (!e.GetCurrentPoint(_miniOverlay).Properties.IsLeftButtonPressed) return;
            _miniPress = e.GetCurrentPoint(this).Position;
        };
        _miniOverlay.PointerReleased += (_, _) => _miniPress = null;
        _miniOverlay.PointerMoved += (_, e) =>
        {
            if (_miniPress is not { } from) return;
            var at = e.GetCurrentPoint(this).Position;
            if (Math.Abs(at.X - from.X) + Math.Abs(at.Y - from.Y) < 4) return;
            _miniPress = null;
            const uint nonClientLeftDown = 0x00A1;
            const int caption = 2;
            ReleaseCapture();
            SendMessage(_host.Handle, nonClientLeftDown, caption, IntPtr.Zero);
        };
        return _miniOverlay;
    }

    private Point? _miniPress;

    private static Button MiniButton(string icon, string name, double size, Action click)
    {
        var button = new Button
        {
            Width = size, Height = size, CornerRadius = new CornerRadius(size / 2), Padding = new Thickness(0), BorderThickness = new Thickness(0),
            IsTabStop = false, AllowFocusOnInteraction = false, Content = PlayerIcons.Create(icon, size * 0.62, PlayerUi.Brush(0xFFFFFFFF)),
        };
        PlayerUi.Background(button, 0x26000000, 0x40FFFFFF);
        AutomationProperties.SetName(button, name);
        ToolTipService.SetToolTip(button, name);
        button.Click += (_, _) => click();
        return button;
    }

    private void ShowMiniPlaying()
    {
        if (!_mini) return;
        _miniShade.Opacity = _miniHover || _paused ? 1 : 0;
        var name = _paused ? "播放" : "暂停";
        _miniPlay.Content = PlayerIcons.Create(_paused ? PlayerIcons.PlayArrow : PlayerIcons.Pause, 260 * 0.62, PlayerUi.Brush(0xFFFFFFFF));
        AutomationProperties.SetName(_miniPlay, name);
        ToolTipService.SetToolTip(_miniPlay, name);
    }

    private void ShowMiniProgress()
    {
        if (_mini) _miniProgress.Width = _durationS > 0 ? Math.Clamp(_positionS / _durationS, 0, 1) * _design.Width : 0;
    }

    private void ToggleMini()
    {
        CancelGestures();
        if (_mini) { LeaveMini(); return; }
        if (_error.Visibility == Visibility.Visible || _still is not null) return;
        _menu.CloseAll();
        ClosePanel();
        _adjuster?.Finish();
        var window = _host.Window;
        var wasFull = Fullscreen;
        if (wasFull) SetFullscreen(false);
        if (window.Presenter is not OverlappedPresenter presenter) return;
        var maximized = presenter.State == OverlappedPresenterState.Maximized;
        if (maximized) presenter.Restore();
        _before = (new(window.Position.X, window.Position.Y, window.Size.Width, window.Size.Height), Math.Max(96u, GetDpiForWindow(_host.Handle)), maximized, wasFull);
        _info.Visibility = Visibility.Collapsed;
        _mini = true;
        presenter.SetBorderAndTitleBar(true, false);
        presenter.IsAlwaysOnTop = true;
        FitWindow(mini: true);
        ShowMini(true);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DesktopRect { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo { public uint Size; public DesktopRect Screen, Work; public uint Flags; }
    [DllImport("user32.dll")] private static extern IntPtr MonitorFromRect(ref DesktopRect rect, uint flags);
    [DllImport("user32.dll", EntryPoint = "GetMonitorInfoW")] private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);
    [DllImport("shcore.dll")] private static extern int GetDpiForMonitor(IntPtr monitor, int type, out uint x, out uint y);

    private void FitWindow(bool mini)
    {
        var bounds = _before.Bounds;
        var rect = new DesktopRect { Left = bounds.X, Top = bounds.Y, Right = bounds.X + bounds.Width, Bottom = bounds.Y + bounds.Height };
        // The original monitor may be gone, or have a different taskbar or DPI.
        var monitor = MonitorFromRect(ref rect, 2 /* MONITOR_DEFAULTTONEAREST */);
        var info = new MonitorInfo { Size = (uint)Marshal.SizeOf<MonitorInfo>() };
        if (!GetMonitorInfo(monitor, ref info)) return;
        var work = info.Work;
        if (GetDpiForMonitor(monitor, 0, out var dpi, out _) != 0) dpi = GetDpiForWindow(_host.Handle);
        var r = bounds.Fit(new(work.Left, work.Top, work.Right - work.Left, work.Bottom - work.Top), dpi, mini ? 0 : _before.Dpi);
        _host.Window.MoveAndResize(new(r.X, r.Y, r.Width, r.Height));
    }

    private void LeaveMini()
    {
        if (!_mini) return;
        _mini = false;
        if (_host.Window.Presenter is OverlappedPresenter presenter)
        {
            presenter.IsAlwaysOnTop = false;
            presenter.SetBorderAndTitleBar(true, true);
            FitWindow(mini: false);
            if (_before.Maximized) presenter.Maximize();
        }
        if (_before.Fullscreen) SetFullscreen(true);
        ShowMini(false);
    }

    private void ShowMini(bool on)
    {
        _miniPress = null;
        if (!on) _miniHover = false;
        _miniOverlay.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        _osd.Visibility = on ? Visibility.Collapsed : Visibility.Visible;
        _hit.IsHitTestVisible = !on;
        ShowDanmaku(_danmakuWanted);
        Rescale();
        ShowMiniPlaying();
        ShowMiniProgress();
        ShowOsd();
        AfterOsd();
    }

    /// <summary>The window as it was before the player: out of the small window, and of the full screen the player asked for.</summary>
    private void LeaveWindow()
    {
        LeaveMini();
        if (_enteredFullscreen && Fullscreen) SetFullscreen(false);
        _host.Frame(true, false);
    }
}
#endif
