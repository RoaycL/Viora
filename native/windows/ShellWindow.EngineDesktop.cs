#if VIORA_ENGINE
using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Viora.WinUI.EngineTrial;
using Windows.UI.ViewManagement;

namespace Viora.WinUI;

/// <summary>
/// The app as a Windows program, as in the stable app (lib/app/desktop_tray.dart, desktop_prefs.dart): closing goes to
/// the notification area, one window however often it is started, full screen, the icon, and what runs after the start.
/// </summary>
internal sealed partial class ShellWindow
{
    private const string CloseToTray = "close_to_tray", FullscreenOnLaunch = "fullscreen_on_launch", FullscreenOnPlay = "fullscreen_on_play", IconKey = "icon", AutoUpdate = "auto_update";

    /// <summary>Screenshot runs close the window themselves and leave no icon behind.</summary>
    private static readonly bool Watched = Environment.GetEnvironmentVariable("VIORA_SHOTS_DIR") is { Length: > 0 };

    private DesktopMessages? _desktop;
    private bool _quitting;
    private readonly UISettings _system = new();

    /// <summary>关闭窗口时最小化到托盘.</summary>
    private bool ToTray
    {
        get => Engine.Local(CloseToTray, true);
        set
        {
            Engine.SetLocal(CloseToTray, value);
            ShowTray();
        }
    }

    private void UpdateHomeRotation()
    {
        if (_exiting || _engineHome is not { } home) return;
        home.SetCovered(_mpvPage is not null || !AppWindow.IsVisible ||
            AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized });
    }

    /// <summary>Once, when the window is first shown.</summary>
    internal void StartDesktop()
    {
        // Restart Manager also needs an answer when the tray preference is off.
        if (!Watched) _desktop = new DesktopMessages(WinRT.Interop.WindowNative.GetWindowHandle(this), Restore, Quit);
        SystemProxy.Apply(Engine.Local(SystemProxy.Key));
        ApplyIcon();
        var queue = DispatcherQueue;
        UpdateHomeRotation();
        void ColorsChanged(UISettings sender, object args) => queue.TryEnqueue(() => { if (!_exiting) ApplyIcon(); });
        _system.ColorValuesChanged += ColorsChanged;
        Activated += (_, e) =>
        {
            if (e.WindowActivationState == WindowActivationState.Deactivated)
            {
                _engineHome?.StopTrailer();
                _mpvPage?.CancelGestures();
                _mpvPage?.Report();
            }
        };
        AppWindow.Closing += (_, e) =>
        {
            // Without its icon a hidden window could not be found again.
            if (_quitting || _exiting || _desktop is not { Shown: true }) return;
            e.Cancel = true;
            _mpvPage?.PauseHidden();
            AppWindow.Hide();
            ClearCaptionHover();
        };
        Closed += (_, _) =>
        {
            _system.ColorValuesChanged -= ColorsChanged;
            _desktop?.Dispose();
            _desktop = null;
        };
        ClearCaptionHover();
        if (Watched) return;
        if (Engine.Local(FullscreenOnLaunch)) AppWindow.SetPresenter(AppWindowPresenterKind.FullScreen);
        Engine.StartAutoSync();
        _ = Engine.ProbeAllAtStart();
        if (Engine.Local(AutoUpdate, true) && Engine.HasUpdateSource) _ = LookForUpdate();
    }

    private void ShowTray()
    {
        if (_desktop is null) return;
        if (ToTray) _desktop.Show(IconFile(tray: true));
        else _desktop.Hide();
    }

    /// <summary>Back from the notification area, or to the front when the app is started again.</summary>
    internal void Restore()
    {
        if (_quitting || _exiting) return;
        AppWindow.Show();
        if (AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized } p) p.Restore();
        Activate();
        SetForegroundWindow(WinRT.Interop.WindowNative.GetWindowHandle(this));
        ClearCaptionHover();
    }

    /// <summary>
    /// The close button keeps its red hover look when the window is hidden under the pointer (close to tray) or shown
    /// while Windows still thinks the pointer is on it: no mouse-leave ever arrives. Tell the window and its input
    /// children that the pointer has left, once the show has been processed.
    /// </summary>
    private void ClearCaptionHover()
    {
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            if (_exiting) return;
            PostLeave(hwnd, IntPtr.Zero);
            EnumChildWindows(hwnd, PostLeave, IntPtr.Zero);
        });
    }

    private static bool PostLeave(IntPtr window, IntPtr _)
    {
        PostMessage(window, NcMouseLeave, IntPtr.Zero, IntPtr.Zero);
        PostMessage(window, MouseLeave, IntPtr.Zero, IntPtr.Zero);
        return true;
    }

    private const uint NcMouseLeave = 0x02A2, MouseLeave = 0x02A3;
    private delegate bool ChildProc(IntPtr window, IntPtr data);
    [DllImport("user32.dll")] private static extern bool PostMessage(IntPtr window, uint message, IntPtr w, IntPtr l);
    [DllImport("user32.dll")] private static extern bool EnumChildWindows(IntPtr parent, ChildProc proc, IntPtr data);

    internal void Quit(string source = "updater")
    {
        if (_quitting || _exiting) return;
        _quitting = true;
        AppLog.Write($"operation=window stage=shutdown source={source}");
        // Closed stops the recorder and commits the last position locally before
        // disposing the engine. Never block shutdown waiting for a network flush.
        Close();
    }

    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr window);

    private bool LightIcon => Engine.LocalText(IconKey) switch
    {
        "light" => true,
        // The system's own light mode has a light background.
        "system" => _system.GetColorValue(UIColorType.Background) is var c && c.R + c.G + c.B > 382,
        _ => false,
    };

    private string IconFile(bool tray) => Path.Combine(AppContext.BaseDirectory, "Assets", "Images", LightIcon ? "app_icon_light.ico" : tray ? "tray_icon.ico" : "app_icon.ico");

    private void ApplyIcon()
    {
        var icon = IconFile(tray: false);
        var available = File.Exists(icon);
        if (available) AppWindow.SetIcon(icon);
        ShowTray();
        ShowLogo(LightIcon);
        if (Watched || Environment.ProcessPath is not { } exe) return;
        // A same-version reinstall can recreate shortcuts without changing the EXE timestamp.
        // Check the actual link, including in default mode after upgrading an older build.
        try { Shortcuts.SetIcon(exe, available ? icon : exe); }
        catch (Exception e) when (e is COMException or IOException or UnauthorizedAccessException) { AppLog.Write($"shortcut icon: {e.GetType().Name}"); }
    }

    private async Task LookForUpdate()
    {
        try
        {
            if (await Engine.CheckUpdate() is { } info && !_exiting) SayOnHome($"发现新版本 {info.Label}，在「设置 → 关于与更新」里安装");
        }
        catch (Exception e) when (e is not OutOfMemoryException) { AppLog.Write($"update check: {e.GetType().Name}"); }
    }
}

/// <summary>Window-lifetime session messages and the optional notification area icon.</summary>
internal sealed class DesktopMessages : IDisposable
{
    private const uint QueryEndSession = 0x0011, EndSession = 0x0016;
    private const long EndSessionCloseApp = 0x00000001;
    private const uint Callback = 0x8000 + 41, Id = 1;
    private const int LeftUp = 0x0202, RightUp = 0x0205;

    private readonly IntPtr _window;
    private readonly Action _restore;
    private readonly Action<string> _quit;
    private readonly SubclassProc _proc; // Windows keeps only the pointer.
    private readonly bool _attached;
    private readonly uint _taskbarCreated = RegisterWindowMessage("TaskbarCreated");
    private IntPtr _icon;

    public bool Shown { get; private set; }

    public DesktopMessages(IntPtr window, Action restore, Action<string> quit)
    {
        (_window, _restore, _quit) = (window, restore, quit);
        _proc = OnMessage;
        _attached = SetWindowSubclass(window, _proc, Id, 0);
        if (!_attached) AppLog.Write("operation=window stage=subclass outcome=failed");
    }

    public void Show(string file)
    {
        if (!_attached) return;
        var icon = LoadImage(IntPtr.Zero, file, 1, GetSystemMetrics(49), GetSystemMetrics(50), 0x10);
        if (icon == IntPtr.Zero) return;
        var old = _icon;
        _icon = icon;
        Shown = Notify(Shown ? 1u : 0u);
        if (old != IntPtr.Zero) DestroyIcon(old);
    }

    private bool Notify(uint what)
    {
        var data = new NotifyIconData
        {
            Size = (uint)Marshal.SizeOf<NotifyIconData>(), Window = _window, Id = Id, Flags = 1 | 2 | 4, CallbackMessage = Callback, Icon = _icon,
            Tip = "Viora", Info = "", InfoTitle = "",
        };
        return Shell_NotifyIcon(what, ref data);
    }

    private IntPtr OnMessage(IntPtr window, uint message, IntPtr w, IntPtr l, nuint id, nuint data)
    {
        // Only the second message commits shutdown. A cancelled query must leave
        // the player, window and normal close-to-tray behaviour untouched.
        if (message == QueryEndSession) return new IntPtr(1);
        if (message == EndSession)
        {
            if (w != IntPtr.Zero)
            {
                try { _quit((l.ToInt64() & EndSessionCloseApp) != 0 ? "restart_manager" : "system"); }
                catch (Exception e) { AppLog.Fault("EndSession", e); }
            }
            return IntPtr.Zero;
        }
        if (message == Callback)
        {
            var what = (int)(l.ToInt64() & 0xFFFF);
            if (what == LeftUp) _restore();
            else if (what == RightUp) Menu();
            return IntPtr.Zero;
        }
        // Explorer started again: its icons are gone.
        if (message == _taskbarCreated && Shown) Shown = Notify(0);
        return DefSubclassProc(window, message, w, l);
    }

    private void Menu()
    {
        var menu = CreatePopupMenu();
        AppendMenu(menu, 0, 1, "显示 Viora");
        AppendMenu(menu, 0x800, 0, null);
        AppendMenu(menu, 0, 2, "退出");
        GetCursorPos(out var at);
        // The menu closes on a click elsewhere only when its window is in front.
        SetForegroundWindow(_window);
        var chosen = TrackPopupMenu(menu, 0x100 | 0x2, at.X, at.Y, 0, _window, IntPtr.Zero);
        DestroyMenu(menu);
        if (chosen == 1) _restore();
        else if (chosen == 2) _quit("tray");
    }

    public void Hide()
    {
        if (Shown) Notify(2);
        Shown = false;
        if (_icon != IntPtr.Zero) DestroyIcon(_icon);
        _icon = IntPtr.Zero;
    }

    public void Dispose()
    {
        Hide();
        if (_attached) RemoveWindowSubclass(_window, _proc, Id);
    }

    private delegate IntPtr SubclassProc(IntPtr window, uint message, IntPtr w, IntPtr l, nuint id, nuint data);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NotifyIconData
    {
        public uint Size;
        public IntPtr Window;
        public uint Id, Flags, CallbackMessage;
        public IntPtr Icon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Tip;
        public uint State, StateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string Info;
        public uint Version;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string InfoTitle;
        public uint InfoFlags;
        public Guid Item;
        public IntPtr BalloonIcon;
    }

    [StructLayout(LayoutKind.Sequential)] private struct Spot { public int X, Y; }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, EntryPoint = "Shell_NotifyIconW")] private static extern bool Shell_NotifyIcon(uint message, ref NotifyIconData data);
    [DllImport("comctl32.dll")] private static extern bool SetWindowSubclass(IntPtr window, SubclassProc proc, nuint id, nuint data);
    [DllImport("comctl32.dll")] private static extern bool RemoveWindowSubclass(IntPtr window, SubclassProc proc, nuint id);
    [DllImport("comctl32.dll")] private static extern IntPtr DefSubclassProc(IntPtr window, uint message, IntPtr w, IntPtr l);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "RegisterWindowMessageW")] private static extern uint RegisterWindowMessage(string name);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "LoadImageW")] private static extern IntPtr LoadImage(IntPtr instance, string name, uint type, int width, int height, uint flags);
    [DllImport("user32.dll")] private static extern bool DestroyIcon(IntPtr icon);
    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int index);
    [DllImport("user32.dll")] private static extern IntPtr CreatePopupMenu();
    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "AppendMenuW")] private static extern bool AppendMenu(IntPtr menu, uint flags, nuint id, string? text);
    [DllImport("user32.dll")] private static extern bool DestroyMenu(IntPtr menu);
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out Spot at);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr window);
    [DllImport("user32.dll")] private static extern int TrackPopupMenu(IntPtr menu, uint flags, int x, int y, int reserved, IntPtr window, IntPtr area);
}
#endif
