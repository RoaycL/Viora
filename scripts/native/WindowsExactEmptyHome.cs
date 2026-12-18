using System;
using System.ComponentModel;
using System.Drawing;
using System.Runtime.InteropServices;

// Only loaded by CaptureWindowsExactEmptyHome.ps1 on its scoped disposable Windows runner.
public static class WindowsExactEmptyHome
{
    [StructLayout(LayoutKind.Sequential)]
    private struct Rect { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)]
    private struct Point { public int X, Y; }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct Mode
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string Device;
        public ushort Spec, Driver, Size, Extra;
        public uint Fields;
        public int PositionX, PositionY;
        public uint Orientation, FixedOutput;
        public short Color, Duplex, YResolution, TTOption, Collate;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string Form;
        public ushort LogPixels;
        public uint BitsPerPel, Width, Height, Flags, Hertz, IcmMethod, IcmIntent, MediaType, DitherType,
            Reserved1, Reserved2, PanningWidth, PanningHeight;
    }

    [DllImport("user32", EntryPoint = "EnumDisplaySettingsW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern bool EnumMode(string name, int number, ref Mode mode);
    [DllImport("user32", EntryPoint = "ChangeDisplaySettingsW", ExactSpelling = true)]
    private static extern int ChangeMode(ref Mode mode, uint flags);
    [DllImport("user32", SetLastError = true)]
    private static extern IntPtr SetThreadDpiAwarenessContext(IntPtr context);
    [DllImport("user32")] private static extern uint GetDpiForWindow(IntPtr window);
    [DllImport("user32")] private static extern bool GetClientRect(IntPtr window, out Rect rect);
    [DllImport("user32")] private static extern bool GetWindowRect(IntPtr window, out Rect rect);
    [DllImport("user32")] private static extern bool ClientToScreen(IntPtr window, ref Point point);
    [DllImport("user32")] private static extern bool IsWindowVisible(IntPtr window);
    [DllImport("user32")] private static extern bool IsIconic(IntPtr window);
    [DllImport("user32")] private static extern bool IsZoomed(IntPtr window);
    [DllImport("user32")] private static extern IntPtr GetWindow(IntPtr window, uint command);
    [DllImport("user32", SetLastError = true)]
    private static extern bool SetWindowPos(IntPtr window, IntPtr after, int x, int y, int width, int height, uint flags);
    [DllImport("user32", EntryPoint = "SystemParametersInfoW", ExactSpelling = true)]
    private static extern bool SystemParametersInfo(uint action, uint parameter, out Rect value, uint flags);
    [DllImport("user32")] private static extern bool SetCursorPos(int x, int y);
    [DllImport("dwmapi")] private static extern int DwmFlush();
    [DllImport("dwmapi")]
    private static extern int DwmGetWindowAttribute(IntPtr window, int attribute, out int value, int size);


    [DllImport("dwmapi", EntryPoint = "DwmGetWindowAttribute")]
    private static extern int DwmReadFrame(IntPtr window, int attribute, out Rect value, int size);
    [DllImport("user32")] private static extern IntPtr WindowFromPoint(Point point);
    [DllImport("user32")] private static extern IntPtr GetAncestor(IntPtr window, uint flags);
    [DllImport("user32")] private static extern IntPtr GetDC(IntPtr window);
    [DllImport("user32")] private static extern int ReleaseDC(IntPtr window, IntPtr dc);
    [DllImport("gdi32", SetLastError = true)]
    private static extern bool BitBlt(IntPtr destination, int x, int y, int width, int height,
        IntPtr source, int sourceX, int sourceY, uint raster);
    [DllImport("user32", EntryPoint = "SendMessageTimeoutW")]
    private static extern IntPtr SendMessageTimeout(IntPtr window, uint message, UIntPtr wParam, IntPtr lParam,
        uint flags, uint timeout, out IntPtr result);

    public static void PlaceMatteBehind(IntPtr window, int pid, IntPtr matte, int mattePid, int width, int height)
    {
        Rectangle client = ClientOnScreen(window, pid, width, height);
        if (matte == window || mattePid == pid || mattePid != System.Diagnostics.Process.GetCurrentProcess().Id ||
            !WindowsReleaseDesktop.Owns(matte, mattePid) || !IsWindowVisible(matte))
            throw new InvalidOperationException("The probe owns neither the requested visible matte nor both separate HWNDs.");
        const int gutter = 20;
        if (!SetWindowPos(matte, window, client.X - gutter, client.Y - gutter,
            client.Width + 2 * gutter, client.Height + 2 * gutter, 0x0010))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Matte could not be positioned below the foreground HWND.");
        CheckWindow(window, pid);
        CheckMatteLayerOrder(window, matte, client);
    }

    public static int MatteRgb(IntPtr window, int pid, IntPtr matte, int width, int height)
    {
        Rectangle client = ClientOnScreen(window, pid, width, height);
        var p = new Point { X = client.X - 16, Y = client.Y + 8 };
        CheckMatteLayerOrder(window, matte, client);
        if (GetAncestor(WindowFromPoint(p), 2) != matte)
            throw new InvalidOperationException("Matte sample point is not owned by the controlled matte.");
        using (var pixel = new Bitmap(1, 1)) {
            using (var dc = Graphics.FromImage(pixel))
                dc.CopyFromScreen(new System.Drawing.Point(p.X, p.Y), System.Drawing.Point.Empty, new Size(1,1),
                    CopyPixelOperation.SourceCopy);
            return pixel.GetPixel(0, 0).ToArgb() & 0xFFFFFF;
        }
    }

    private static void CheckMatteLayerOrder(IntPtr window, IntPtr matte, Rectangle client)
    {
        // Overlapped windows may have invisible or app-owned helper surfaces
        // between them in the desktop Z order. Reject an unrelated visible
        // overlap of the exact scanline, not an irrelevant intervening HWND.
        int count = 0;
        for (IntPtr below = GetWindow(window, 2); below != IntPtr.Zero; below = GetWindow(below, 2))
        {
            if (++count > 512) throw new InvalidOperationException("Unbounded matte Z order.");
            if (below == matte) return;
            if (!IsWindowVisible(below) || IsIconic(below) || GetAncestor(below, 3) == window) continue;
            int cloaked;
            if (DwmGetWindowAttribute(below, 14, out cloaked, 4) == 0 && cloaked != 0) continue;
            Rect bounds;
            if (DwmReadFrame(below, 9, out bounds, Marshal.SizeOf(typeof(Rect))) != 0 && !GetWindowRect(below, out bounds))
                throw new InvalidOperationException("Intervening matte window geometry was not available.");
            if (bounds.Right > client.Left && bounds.Left < client.Right &&
                bounds.Top <= client.Top && bounds.Bottom > client.Top)
                throw new InvalidOperationException("An unrelated visible window overlaps the sampled seam above the matte.");
        }
        throw new InvalidOperationException("The controlled matte was not below the foreground test window.");
    }

    private static string OwnedHit(IntPtr window, int pid, Rectangle client, int x, int y)
    {
        CheckWindow(window, pid);
        int sx = client.X + x, sy = client.Y + y;
        var p = new Point { X = sx, Y = sy };
        bool owns = GetAncestor(WindowFromPoint(p), 2) == window;
        IntPtr packed = new IntPtr(unchecked((int)((uint)(ushort)sx | ((uint)(ushort)sy << 16))));
        IntPtr hit;
        IntPtr sent = SendMessageTimeout(window, 0x0084, UIntPtr.Zero, packed, 0x0002, 100, out hit); // WM_NCHITTEST
        return (owns ? "owned:" : "not-owned:") + (sent == IntPtr.Zero ? "no-result" : hit.ToInt64().ToString());
    }

    public static string SeamEvidence(IntPtr window, int pid, int width, int height,
        Bitmap plainA, Bitmap plainB, Bitmap layeredA, Bitmap layeredB, int rgbA, int rgbB)
    {
        Rectangle client = ClientOnScreen(window, pid, width, height);
        Rect outer, frame;
        if (!GetWindowRect(window, out outer)) throw new InvalidOperationException("Could not read owned outer rect.");
        int frameHr = DwmReadFrame(window, 9, out frame, Marshal.SizeOf(typeof(Rect)));
        int thickness, border;
        int tHr = DwmGetWindowAttribute(window, 37, out thickness, 4);
        int bHr = DwmGetWindowAttribute(window, 34, out border, 4);
        int follow = 0, topChanges = 0, belowChanges = 0, layeredBits = 0;
        for (int x = 1; x < width - 1; x++)
        {
            int a = plainA.GetPixel(x, 0).ToArgb() & 0xFFFFFF, b = plainB.GetPixel(x, 0).ToArgb() & 0xFFFFFF;
            if (a == rgbA && b == rgbB) follow++;
            if (a != b) topChanges++;
            for (int y = 1; y <= 2; y++)
                if (plainA.GetPixel(x, y) != plainB.GetPixel(x, y)) belowChanges++;
            if (plainA.GetPixel(x, 0) != layeredA.GetPixel(x, 0)) layeredBits++;
            if (plainB.GetPixel(x, 0) != layeredB.GetPixel(x, 0)) layeredBits++;
        }
        return string.Format("{0}x{1} top-follow={2}/{3} top-change={4} y1-2-change={5} CAPTUREBLT-top-diff={6} " +
            "origin={7},{8} outerTopOffset={9} extendedTopOffset={10}/hr={11:X8} visibleFrame={12}/hr={13:X8} " +
            "border=0x{14:X8}/hr={15:X8} hitTop={16} hitNext={17} hitDrag={18} hitMin={19} hitMax={20} hitClose={21}",
            width, height, follow, width - 2, topChanges, belowChanges, layeredBits,
            client.X, client.Y, client.Y - outer.Top, client.Y - frame.Top, frameHr, thickness, tHr, border, bHr,
            OwnedHit(window, pid, client, width / 2, 0), OwnedHit(window, pid, client, width / 2, 1),
            OwnedHit(window, pid, client, width / 2, 17), OwnedHit(window, pid, client, width - 114, 17),
            OwnedHit(window, pid, client, width - 69, 17), OwnedHit(window, pid, client, width - 23, 17));
    }

    private static Mode NewMode()
    {
        if (Marshal.SizeOf(typeof(Mode)) != 220) throw new InvalidOperationException("Unexpected DEVMODEW layout.");
        return new Mode { Size = 220, Device = "", Form = "" };
    }

    private static Mode CurrentMode()
    {
        var mode = NewMode();
        if (!EnumMode(null, -1, ref mode)) throw new InvalidOperationException("No current primary display mode.");
        return mode;
    }

    private static Rect ReadWorkArea()
    {
        Rect area;
        if (!SystemParametersInfo(0x0030, 0, out area, 0)) // SPI_GETWORKAREA, primary only.
            throw new InvalidOperationException("No primary desktop work area.");
        return area;
    }

    public sealed class CaptureDesktop : IDisposable
    {
        private readonly IntPtr previousDpi;
        private readonly Mode original;
        private bool changed;
        private bool disposed;
        public int Width { get { Rect a = ReadWorkArea(); return a.Right - a.Left; } }
        public int Height { get { Rect a = ReadWorkArea(); return a.Bottom - a.Top; } }

        public CaptureDesktop()
        {
            previousDpi = SetThreadDpiAwarenessContext(new IntPtr(-4)); // PMv2, physical-only.
            if (previousDpi == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error());
            try
            {
                if (!WindowsReleaseDesktop.InputDesktopReady())
                    throw new InvalidOperationException("There is no active default input desktop.");
                original = CurrentMode();
                if (Width >= 1664 && Height >= 964) return;
                // Enumerate advertised modes. CDS_TEST first, then an ephemeral display mode.
                // Never set CDS_UPDATEREGISTRY, run on a user machine, or install a driver.
                var modes = new System.Collections.Generic.List<Mode>();
                for (int i = 0; i < 256; i++)
                {
                    var mode = NewMode();
                    if (!EnumMode(null, i, ref mode)) break;
                    if (mode.Width >= 1720 && mode.Height >= 1020 && mode.Width <= 2560 &&
                        mode.Height <= 1440 && mode.BitsPerPel == original.BitsPerPel &&
                        mode.Orientation == original.Orientation) modes.Add(mode);
                }
                modes.Sort((a, b) => (a.Width * a.Height).CompareTo(b.Width * b.Height));
                foreach (Mode candidate in modes)
                {
                    var option = candidate;
                    if (ChangeMode(ref option, 2) != 0 || ChangeMode(ref option, 0) != 0) continue;
                    changed = true;
                    var active = CurrentMode();
                    if (active.Width == candidate.Width && active.Height == candidate.Height &&
                        Width >= 1664 && Height >= 964) return;
                }
                throw new InvalidOperationException("No tested hosted desktop mode fits a full 1600x900 client; work area " +
                    Width + "x" + Height + ", supported larger modes " + modes.Count + ".");
            }
            catch { Dispose(); throw; }
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            try
            {
                if (changed)
                {
                    Mode restore = original;
                    if (ChangeMode(ref restore, 0) != 0)
                        throw new InvalidOperationException("Could not restore hosted display mode.");
                    var active = CurrentMode();
                    if (active.Width != original.Width || active.Height != original.Height)
                        throw new InvalidOperationException("Hosted display mode was not restored.");
                }
            }
            finally
            {
                if (SetThreadDpiAwarenessContext(previousDpi) == IntPtr.Zero)
                    throw new InvalidOperationException("Could not restore the capture thread's DPI context.");
            }
        }
    }

    private static void CheckWindow(IntPtr window, int pid)
    {
        if (!WindowsReleaseDesktop.Owns(window, pid) || !IsWindowVisible(window) || IsIconic(window) ||
            IsZoomed(window) || GetDpiForWindow(window) != 96 || !WindowsReleaseDesktop.InputDesktopReady() ||
            WindowsReleaseDesktop.GetForegroundWindow() != window)
            throw new InvalidOperationException("Expected the foreground owned, visible, unmaximized 96-DPI window.");
    }

    private static void CheckViewport(int width, int height)
    {
        if (!((width == 1600 && height == 900) || (width == 960 && height == 540)))
            throw new ArgumentException("Unsupported comparison dimensions.");
    }

    public static void Resize(IntPtr window, int pid, int width, int height)
    {
        CheckViewport(width, height);
        CheckWindow(window, pid);
        Rect outer, client;
        if (!GetWindowRect(window, out outer) || !GetClientRect(window, out client))
            throw new InvalidOperationException("Unable to read pre-resize window dimensions.");
        int w = width + (outer.Right - outer.Left) - (client.Right - client.Left);
        int h = height + (outer.Bottom - outer.Top) - (client.Bottom - client.Top);
        Rect work = ReadWorkArea();
        if (w <= 0 || h <= 0 || w + 48 > work.Right - work.Left || h + 48 > work.Bottom - work.Top)
            throw new InvalidOperationException("The exact client plus non-client borders will not fit the work area.");
        int x = work.Left + (work.Right - work.Left - w) / 2;
        int y = work.Top + (work.Bottom - work.Top - h) / 2;
        if (!SetCursorPos(work.Left + 2, work.Top + 2))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not park the pointer outside the app.");
        if (!SetWindowPos(window, IntPtr.Zero, x, y, w, h, 0x0014)) // SWP_NOACTIVATE | SWP_NOZORDER
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Hosted resizing failed.");
    }

    public static bool HasClientSize(IntPtr window, int pid, int width, int height)
    {
        CheckViewport(width, height);
        CheckWindow(window, pid);
        Rect client;
        return GetClientRect(window, out client) &&
            client.Right - client.Left == width && client.Bottom - client.Top == height;
    }

    private static Rectangle ClientOnScreen(IntPtr window, int pid, int width, int height)
    {
        if (!HasClientSize(window, pid, width, height))
            throw new InvalidOperationException("Actual HWND client size does not equal the requested size.");
        var a = new Point();
        var b = new Point { X = width, Y = height };
        if (!ClientToScreen(window, ref a) || !ClientToScreen(window, ref b) ||
            b.X - a.X != width || b.Y - a.Y != height)
            throw new InvalidOperationException("Client coordinates did not map one-to-one to physical pixels.");
        Rect work = ReadWorkArea();
        if (a.X < work.Left || a.Y < work.Top || b.X > work.Right || b.Y > work.Bottom)
            throw new InvalidOperationException("Client is not fully in the primary work area.");
        // Reject any visible overlapping higher Z-order HWND; geometry only for other windows.
        int count = 0;
        for (IntPtr above = GetWindow(window, 3); above != IntPtr.Zero; above = GetWindow(above, 3))
        {
            if (++count > 512) throw new InvalidOperationException("Unbounded desktop Z order.");
            if (!IsWindowVisible(above) || IsIconic(above)) continue;
            int cloaked;
            if (DwmGetWindowAttribute(above, 14, out cloaked, 4) == 0 && cloaked != 0) continue;
            Rect other;
            if (!GetWindowRect(above, out other))
                throw new InvalidOperationException("Cannot verify other window geometry.");
            if (other.Right > a.X && other.Left < b.X && other.Bottom > a.Y && other.Top < b.Y)
                throw new InvalidOperationException("Another visible window intersects the app client.");
        }
        // Check an interior grid in addition to the Z-order guard; copy includes the full client.
        foreach (int x in new[] { a.X + 2, a.X + width / 4, a.X + width / 2, a.X + width * 3 / 4, b.X - 3 })
        foreach (int y in new[] { a.Y + 2, a.Y + height / 4, a.Y + height / 2, a.Y + height * 3 / 4, b.Y - 3 })
            if (!WindowsReleaseDesktop.OwnsLibraryPoint(window, pid, x, y))
                throw new InvalidOperationException("An interior point is not in the owned client.");
        return new Rectangle(a.X, a.Y, width, height);
    }

    public static Bitmap Capture(IntPtr window, int pid, int width, int height, bool includeLayered = false)
    {
        CheckViewport(width, height);
        if (DwmFlush() != 0) throw new InvalidOperationException("The hosted compositor did not flush.");
        Rectangle before = ClientOnScreen(window, pid, width, height);
        var bitmap = new Bitmap(width, height, System.Drawing.Imaging.PixelFormat.Format24bppRgb);
        try
        {
            using (var dc = Graphics.FromImage(bitmap))
            {
                if (!includeLayered)
                    dc.CopyFromScreen(before.Location, System.Drawing.Point.Empty, before.Size, CopyPixelOperation.SourceCopy);
                else
                {
                    // GDI+ validates the enum before calling BitBlt and rejects
                    // combined raster flags. Use the Win32 call for this probe.
                    IntPtr desktopDc = GetDC(IntPtr.Zero);
                    if (desktopDc == IntPtr.Zero) throw new InvalidOperationException("Desktop device context unavailable.");
                    try
                    {
                        IntPtr bitmapDc = dc.GetHdc();
                        try
                        {
                            if (!BitBlt(bitmapDc, 0, 0, width, height, desktopDc, before.X, before.Y, 0x40CC0020))
                                throw new Win32Exception(Marshal.GetLastWin32Error(), "Layered desktop capture failed.");
                        }
                        finally { dc.ReleaseHdc(bitmapDc); }
                    }
                    finally { ReleaseDC(IntPtr.Zero, desktopDc); }
                }
            }
            if (before != ClientOnScreen(window, pid, width, height))
                throw new InvalidOperationException("Client origin changed during capture.");
            var palette = new System.Collections.Generic.HashSet<int>();
            for (int row = 1; row <= 24; row++)
            for (int col = 1; col <= 40; col++)
                palette.Add(bitmap.GetPixel(width * col / 41, height * row / 25).ToArgb());
            if (palette.Count < 12) throw new InvalidOperationException("No rich rendered UI observed.");
            return bitmap;
        }
        catch { bitmap.Dispose(); throw; }
    }
}
