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

    private Grid? _titleDrag;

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
