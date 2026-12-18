using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.UI.Windowing;
using Windows.Graphics;

namespace Viora.WinUI;

internal sealed partial class ShellWindow
{
    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hwnd);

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
