using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Graphics;
using Windows.UI;

namespace Viora.WinUI;

internal sealed partial class ShellWindow
{
    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hwnd);

    private void InstallStableTitleBar()
    {
        if (!AppWindowTitleBar.IsCustomizationSupported()) return;
        var drag = new Grid
        {
            Height = 34,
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
            _root.Children.Add(drag);
            SetTitleBar(drag);
        }
        catch (COMException error)
        {
            _root.Children.Remove(drag);
            ExtendsContentIntoTitleBar = false;
            Debug.WriteLine($"Windows title bar fallback (0x{error.HResult:X8}).");
        }
    }

    // v0.17.8 tracks the restored Shell's whole outer rectangle in physical pixels
    // (window_manager's WM_GETMINMAXINFO), not its XAML viewport or separate Player.
    private void TrackShellMinimum()
    {
        XamlRoot? watched = null;
        void Apply()
        {
            if (_exiting || AppWindow.Presenter is not OverlappedPresenter presenter) return;
            var area = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Nearest);
            if (area is null) return;
            var work = area.WorkArea;
            var dpi = GetDpiForWindow(WinRT.Interop.WindowNative.GetWindowHandle(this));
            if (dpi == 0 || work.Width <= 0 || work.Height <= 0) return;
            // If the monitor is smaller than the old minimum, leave the same
            // proportionally fitted first placement reachable (including both edges).
            double scale = Math.Min(dpi / 96d, Math.Min(work.Width / 960d, work.Height / 540d));
            int width = Math.Max(1, (int)(960 * scale));
            int height = Math.Max(1, (int)(540 * scale));
            if (presenter.PreferredMinimumWidth != width) presenter.PreferredMinimumWidth = width;
            if (presenter.PreferredMinimumHeight != height) presenter.PreferredMinimumHeight = height;
        }
        void RootChanged(XamlRoot sender, XamlRootChangedEventArgs args) => Apply();
        void WindowChanged(AppWindow sender, AppWindowChangedEventArgs args)
        {
            if (args.DidPositionChange || args.DidPresenterChange) Apply();
        }
        _root.Loaded += (_, _) =>
        {
            if (watched is not null || _root.XamlRoot is not { } root) return;
            watched = root;
            root.Changed += RootChanged;
            AppWindow.Changed += WindowChanged;
            Apply();
        };
        _root.Unloaded += (_, _) =>
        {
            if (watched is null) return;
            watched.Changed -= RootChanged;
            watched = null;
            AppWindow.Changed -= WindowChanged;
        };
    }

    private void SetStableFirstWindowPlacement()
    {
        TrackShellMinimum();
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
