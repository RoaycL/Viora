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

    private TrayIcon? _tray;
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

    /// <summary>Once, when the window is first shown.</summary>
    internal void StartDesktop()
    {
        SystemProxy.Apply(Engine.Local(SystemProxy.Key));
        ApplyIcon();
        _system.ColorValuesChanged += (_, _) => DispatcherQueue.TryEnqueue(() => { if (!_exiting) ApplyIcon(); });
        Activated += (_, e) =>
        {
            if (e.WindowActivationState == WindowActivationState.Deactivated) _mpvPage?.Report();
        };
        AppWindow.Closing += (_, e) =>
        {
            // Without its icon a hidden window could not be found again.
            if (_quitting || _exiting || _tray is not { Shown: true }) return;
            e.Cancel = true;
            _mpvPage?.PauseHidden();
            AppWindow.Hide();
        };
        Closed += (_, _) => { _tray?.Dispose(); _tray = null; };
        if (Watched) return;
        ShowTray();
        if (Engine.Local(FullscreenOnLaunch)) AppWindow.SetPresenter(AppWindowPresenterKind.FullScreen);
        Engine.StartAutoSync();
        if (Engine.Local(AutoUpdate, true) && Engine.UpdateManifest.Length > 0) _ = LookForUpdate();
    }

    private void ShowTray()
    {
        if (Watched || !ToTray) { _tray?.Dispose(); _tray = null; return; }
        _tray ??= new TrayIcon(WinRT.Interop.WindowNative.GetWindowHandle(this), Restore, Quit);
        _tray.Show(IconFile(tray: true));
    }

    /// <summary>Back from the notification area, or to the front when the app is started again.</summary>
    internal void Restore()
    {
        if (_exiting) return;
        AppWindow.Show();
        if (AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized } p) p.Restore();
        Activate();
        SetForegroundWindow(WinRT.Interop.WindowNative.GetWindowHandle(this));
    }

    internal void Quit()
    {
        _quitting = true;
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
        if (File.Exists(IconFile(tray: false))) AppWindow.SetIcon(IconFile(tray: false));
        if (_tray is not null) ShowTray();
        ShowLogo(LightIcon);
        if (!Watched) ApplyShortcuts();
    }

    /// <summary>
    /// The shortcuts to this program get the same icon. A new version of the program is a reason to do it again:
    /// installing puts the program's own icon back. Shortcuts to anything else, such as another Viora, stay as they are.
    /// </summary>
    private void ApplyShortcuts()
    {
        const string Done = "shortcut_icon";
        if (Environment.ProcessPath is not { } exe) return;
        var light = LightIcon;
        var was = Engine.LocalText(Done);
        if (!light && string.IsNullOrEmpty(was)) return;
        try
        {
            var stamp = $"{exe}|{File.GetLastWriteTimeUtc(exe).Ticks}";
            if (light && was == stamp) return;
            Shortcuts.SetIcon(exe, light ? IconFile(tray: false) : exe);
            Engine.SetLocalText(Done, light ? stamp : "");
        }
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

/// <summary>Viora's icon in the notification area: a click brings the window back, a right click has 显示 / 退出.</summary>
internal sealed class TrayIcon : IDisposable
{
    private const uint Callback = 0x8000 + 41, Id = 1;
    private const int LeftUp = 0x0202, RightUp = 0x0205;

    private readonly IntPtr _window;
    private readonly Action _restore, _quit;
    private readonly SubclassProc _proc; // Windows keeps only the pointer.
    private readonly uint _taskbarCreated = RegisterWindowMessage("TaskbarCreated");
    private IntPtr _icon;

    public bool Shown { get; private set; }

    public TrayIcon(IntPtr window, Action restore, Action quit)
    {
        (_window, _restore, _quit) = (window, restore, quit);
        _proc = OnMessage;
        SetWindowSubclass(window, _proc, Id, 0);
    }

    public void Show(string file)
    {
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
        else if (chosen == 2) _quit();
    }

    public void Dispose()
    {
        if (Shown) Notify(2);
        Shown = false;
        RemoveWindowSubclass(_window, _proc, Id);
        if (_icon != IntPtr.Zero) DestroyIcon(_icon);
        _icon = IntPtr.Zero;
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
