using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

public static class WindowsTimelinePixels
{
    [StructLayout(LayoutKind.Sequential)]
    private struct Rect { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)]
    private struct Pt { public int X, Y; }
    [DllImport("user32")] private static extern IntPtr GetWindow(IntPtr hwnd, uint relation);
    [DllImport("user32")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool IsWindowVisible(IntPtr hwnd);
    [DllImport("user32")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool IsIconic(IntPtr hwnd);
    [DllImport("user32")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool ClientToScreen(IntPtr hwnd, ref Pt point);
    [DllImport("user32")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetWindowRect(IntPtr hwnd, out Rect rect);
    [DllImport("dwmapi")] private static extern int DwmGetWindowAttribute(IntPtr hwnd, int attribute, out int value, int length);
    [DllImport("dwmapi")] private static extern int DwmFlush();
    [DllImport("kernel32", SetLastError = true)] private static extern IntPtr OpenProcess(uint rights, bool inherit, int pid);
    [DllImport("kernel32", SetLastError = true)] private static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds);
    [DllImport("kernel32", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetExitCodeProcess(IntPtr handle, out uint code);
    [DllImport("kernel32")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool CloseHandle(IntPtr handle);

    public static IntPtr PinFixtureExit(int pid)
    {
        if (!Environment.UserInteractive || Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT") != "github-hosted" ||
            Environment.GetEnvironmentVariable("GITHUB_REPOSITORY") != "RoaycL/Viora" || pid <= 0)
            throw new InvalidOperationException("Not the disposable process witness.");
        IntPtr handle = OpenProcess(0x00101000, false, pid);  // SYNCHRONIZE | QUERY_LIMITED_INFORMATION, no write rights
        if (handle == IntPtr.Zero) throw new InvalidOperationException("Could not pin the exact fixture process exit status.");
        return handle;
    }

    public static uint WaitFixtureExit(IntPtr handle)
    {
        uint code;
        if (handle == IntPtr.Zero || WaitForSingleObject(handle, 7000) != 0 ||
            !GetExitCodeProcess(handle, out code) || code == 259)
            throw new InvalidOperationException("The exact observed process did not provide a final exit code.");
        return code;
    }

    public static void ReleaseFixtureExit(IntPtr handle)
    {
        if (handle != IntPtr.Zero) CloseHandle(handle);
    }

    private static Rectangle Prove(IntPtr hwnd, int pid, int width, int height, Rectangle clientRoi)
    {
        if (!WindowsExactEmptyHome.HasClientSize(hwnd, pid, width, height) ||
            clientRoi.X < 0 || clientRoi.Y < 0 || clientRoi.Right > width || clientRoi.Bottom > height ||
            clientRoi.Height != 36 || clientRoi.Width < 700 || clientRoi.Width > 1530)
            throw new InvalidOperationException("Unexpected exact owned timeline aperture.");
        var first = new Pt { X = clientRoi.Left, Y = clientRoi.Top };
        var last = new Pt { X = clientRoi.Right, Y = clientRoi.Bottom };
        if (!ClientToScreen(hwnd, ref first) || !ClientToScreen(hwnd, ref last) ||
            last.X - first.X != clientRoi.Width || last.Y - first.Y != clientRoi.Height)
            throw new InvalidOperationException("The synthetic timeline did not map one-to-one to physical pixels.");
        var region = Rectangle.FromLTRB(first.X, first.Y, last.X, last.Y);
        if (!System.Windows.Forms.Screen.PrimaryScreen.WorkingArea.Contains(region))
            throw new InvalidOperationException("Timeline aperture escaped the dedicated primary work area.");

        int count = 0, ownedAbove = 0;
        for (IntPtr above = GetWindow(hwnd, 3); above != IntPtr.Zero; above = GetWindow(above, 3))
        {
            if (++count > 512) throw new InvalidOperationException("Unbounded top-level window geometry.");
            if (!IsWindowVisible(above) || IsIconic(above)) continue;
            int cloaked;
            if (DwmGetWindowAttribute(above, 14, out cloaked, 4) == 0 && cloaked != 0) continue;
            Rect area;
            if (!GetWindowRect(above, out area)) throw new InvalidOperationException("Could not verify another region.");
            if (area.Left >= region.Right || area.Right <= region.Left || area.Top >= region.Bottom || area.Bottom <= region.Top)
                continue;
            // A composition HWND of this same disposable app may share its own
            // timeline. Any external owner intersecting the ROI prevents reading.
            if (!WindowsReleaseDesktop.Owns(above, pid)) throw new InvalidOperationException("Another process intersects the timeline ROI.");
            ownedAbove++;
        }
        for (int iy = 0; iy <= 8; iy++)
        for (int ix = 0; ix <= 32; ix++)
        {
            int x = region.Left + ix * (region.Width - 1) / 32;
            int y = region.Top + iy * (region.Height - 1) / 8;
            if (!WindowsReleaseDesktop.OwnsLibraryPoint(hwnd, pid, x, y))
                throw new InvalidOperationException("A point in the timeline ROI was not owned by the exact player.");
        }
        if (ownedAbove != 0) Console.WriteLine("VIORA_TIMELINE_OWNED_COMPOSITION_WINDOWS=" + ownedAbove);
        return region;
    }

    public static Bitmap Capture(IntPtr hwnd, int pid, int width, int height, int x, int y, int roiWidth)
    {
        if (!Environment.UserInteractive || Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT") != "github-hosted" ||
            Environment.GetEnvironmentVariable("GITHUB_REPOSITORY") != "RoaycL/Viora")
            throw new InvalidOperationException("Only the dedicated hosted fixture can sample the ROI.");
        if (DwmFlush() != 0) throw new InvalidOperationException("Could not flush the hosted compositor.");
        var clipped = new Rectangle(x, y, roiWidth, 36);
        Rectangle front = Prove(hwnd, pid, width, height, clipped);
        var bmp = new Bitmap(front.Width, front.Height, PixelFormat.Format24bppRgb);
        try
        {
            using (Graphics g = Graphics.FromImage(bmp))
                g.CopyFromScreen(front.Location, Point.Empty, front.Size, CopyPixelOperation.SourceCopy);
            if (front != Prove(hwnd, pid, width, height, clipped))
                throw new InvalidOperationException("Only retain evidence with stable verified geometry.");
            return bmp;
        }
        catch { bmp.Dispose(); throw; }
    }
}
