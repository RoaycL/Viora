using System;
using System.ComponentModel;
using System.Drawing;
using System.Runtime.InteropServices;

// Only loaded by CaptureWindowsExactPlayerHeader.ps1 on its scoped disposable Windows runner.
public static class WindowsExactPlayerHeader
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

    public static Rectangle ClientOnScreen(IntPtr window, int pid, int width, int height)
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

    public static int WhiteInk(Bitmap bitmap, int x, int y, int width, int height)
    {
        if (bitmap == null || x < 0 || y < 0 || width < 2 || height < 2 ||
            x + width > bitmap.Width || y + height > bitmap.Height)
            throw new ArgumentOutOfRangeException("button", "Button bounds are outside the exact screenshot.");
        int count = 0;
        for (int top = y; top < y + height; top++)
        for (int left = x; left < x + width; left++)
        {
            var pixel = bitmap.GetPixel(left, top);
            if (pixel.R >= 220 && pixel.G >= 220 && pixel.B >= 220) count++;
        }
        return count;
    }

    public sealed class GlyphInk
    {
        public readonly int W, H, Pixels, LongestCenterRun, MidSegments, MinSegment;
        internal GlyphInk(int w, int h, int pixels, int longest, int segments, int minSegment)
        { W=w; H=h; Pixels=pixels; LongestCenterRun=longest; MidSegments=segments; MinSegment=minSegment; }
    }

    public static GlyphInk MeasureCenteredGlyph(Bitmap bitmap, Rectangle hitBounds, int nominalSide)
    {
        if (bitmap == null || nominalSide < 18 || nominalSide > 44 ||
            hitBounds.Left < 0 || hitBounds.Top < 0 || hitBounds.Right > bitmap.Width || hitBounds.Bottom > bitmap.Height ||
            hitBounds.Width < nominalSide+7 || hitBounds.Height < nominalSide+7)
            throw new ArgumentException("No valid inset glyph region inside the owned hit bounds.");
        int x = hitBounds.X + (hitBounds.Width - nominalSide)/2;
        int y = hitBounds.Y + (hitBounds.Height - nominalSide)/2;
        bool[,] mask = new bool[nominalSide, nominalSide];
        int left=nominalSide, right=-1, top=nominalSide, bottom=-1, pixels=0;
        for(int j=0; j<nominalSide; j++)
        for(int i=0; i<nominalSide; i++)
        {
            Color p=bitmap.GetPixel(x+i,y+j);
            if(p.R<220 || p.G<220 || p.B<220) continue;
            mask[i,j]=true; pixels++;
            left=Math.Min(left,i); right=Math.Max(right,i); top=Math.Min(top,j); bottom=Math.Max(bottom,j);
        }
        if (pixels == 0) throw new InvalidOperationException("No white glyph pixels found.");
        int mid=(top+bottom)/2, run=0, longest=0, segments=0, minSegment=nominalSide;
        for(int i=left; i<=right+1; i++)
        {
            if(i<=right && mask[i,mid]) { run++; continue; }
            if(run==0) continue;
            segments++; longest=Math.Max(longest,run); minSegment=Math.Min(minSegment,run); run=0;
        }
        return new GlyphInk(right-left+1,bottom-top+1,pixels,longest,segments,minSegment);
    }

    public static Bitmap Capture(IntPtr window, int pid, int width, int height)
    {
        CheckViewport(width, height);
        if (DwmFlush() != 0) throw new InvalidOperationException("The hosted compositor did not flush.");
        Rectangle before = ClientOnScreen(window, pid, width, height);
        var bitmap = new Bitmap(width, height, System.Drawing.Imaging.PixelFormat.Format24bppRgb);
        try
        {
            using (var dc = Graphics.FromImage(bitmap))
                dc.CopyFromScreen(before.Location, System.Drawing.Point.Empty, before.Size, CopyPixelOperation.SourceCopy);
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
