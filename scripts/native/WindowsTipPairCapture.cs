using System;
using System.ComponentModel;
using System.Drawing;
using System.Runtime.InteropServices;

// Only loaded by CaptureWindowsTipPairCapture.ps1 on its scoped disposable Windows runner.
public static class WindowsTipPairCapture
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

    public static Rectangle ClientOnScreen(IntPtr window, int pid, int width, int height, bool allowTip)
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
            if (other.Right > a.X && other.Left < b.X && other.Bottom > a.Y && other.Top < b.Y &&
                !(allowTip && WindowsReleaseDesktop.Owns(above, pid) && other.Left >= a.X &&
                  other.Top >= a.Y && other.Right <= b.X && other.Bottom <= b.Y))
                throw new InvalidOperationException("Another visible window intersects the app client.");
        }
        // Check an interior grid in addition to the Z-order guard; copy includes the full client.
        foreach (int x in new[] { a.X + 2, a.X + width / 4, a.X + width / 2, a.X + width * 3 / 4, b.X - 3 })
        foreach (int y in new[] { a.Y + 2, a.Y + height / 4, a.Y + height / 2, a.Y + height * 3 / 4, b.Y - 3 })
            if (!WindowsReleaseDesktop.OwnsLibraryPoint(window, pid, x, y) &&
                !(allowTip && WindowsReleaseDesktop.Owns(WindowFromPoint(new Point { X = x, Y = y }), pid)))
                throw new InvalidOperationException("An interior point is not in the owned client.");
        return new Rectangle(a.X, a.Y, width, height);
    }

    [DllImport("user32")] private static extern IntPtr WindowFromPoint(Point point);

    public static Bitmap Capture(IntPtr window, int pid, int width, int height, bool allowTip)
    {
        CheckViewport(width, height);
        if (DwmFlush() != 0) throw new InvalidOperationException("The hosted compositor did not flush.");
        Rectangle before = ClientOnScreen(window, pid, width, height, allowTip);
        var bitmap = new Bitmap(width, height, System.Drawing.Imaging.PixelFormat.Format24bppRgb);
        try
        {
            using (var dc = Graphics.FromImage(bitmap))
                dc.CopyFromScreen(before.Location, System.Drawing.Point.Empty, before.Size, CopyPixelOperation.SourceCopy);
            if (before != ClientOnScreen(window, pid, width, height, allowTip))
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

    [StructLayout(LayoutKind.Explicit, Size=40)]
    private struct ProofMouse
    {
        [FieldOffset(8)] public int X;
        [FieldOffset(12)] public int Y;
        [FieldOffset(20)] public uint Flags;
    }
    [DllImport("user32")] private static extern int GetSystemMetrics(int index);
    [DllImport("user32")] private static extern short GetAsyncKeyState(int key);
    [DllImport("user32")] private static extern uint SendInput(uint count, ProofMouse[] data, int size);

    public static void MoveOwnedHover(IntPtr hwnd, int pid, int x, int y)
    {
        if (!WindowsReleaseDesktop.OwnsLibraryPoint(hwnd, pid, x, y) ||
            !WindowsReleaseDesktop.OwnsLibraryKeyboard(hwnd,pid))
            throw new InvalidOperationException("No mouse to an unverified visible foreground target.");
        foreach (int vk in new[] { 1, 0x10, 0x11, 0x12, 0x5b, 0x5c })
            if (GetAsyncKeyState(vk) < 0) throw new InvalidOperationException("Existing held input on the hosted desktop.");
        int left = GetSystemMetrics(76), top = GetSystemMetrics(77);
        int width = GetSystemMetrics(78), height = GetSystemMetrics(79);
        if (width <= 1 || height <= 1 || x < left || y < top || x >= left + width || y >= top + height)
            throw new InvalidOperationException("Unexpected monitor geometry.");
        var point = new ProofMouse {
            X = (int)Math.Round((x - left + .5) * 65536 / width),
            Y = (int)Math.Round((y - top + .5) * 65536 / height),
            Flags = 0x0001 | 0x4000 | 0x8000 | 0x2000
        };
        if (IntPtr.Size != 8 || Marshal.SizeOf(typeof(ProofMouse)) != 40 ||
            SendInput(1u, new[] { point }, 40) != 1u)
            throw new InvalidOperationException("Actual standard Windows mouse move was not delivered.");
    }

    public sealed class PopupPixels
    {
        public int X { get; set; }
        public int Y { get; set; }
        public int Width { get; set; }
        public int Height { get; set; }
        public int Changed { get; set; }
        public int BackgroundR { get; set; }
        public int BackgroundG { get; set; }
        public int BackgroundB { get; set; }
        public int FlatCount { get; set; }
        public int LeftFromAnchor { get; set; }
        public int TopFromAnchor { get; set; }
    }

    public static PopupPixels Diff(Bitmap closed, Bitmap opened, int anchorX, int anchorY)
    {
        if (closed.Size != opened.Size || anchorX < 30 || anchorY < 20 ||
            anchorX > closed.Width - 30 || anchorY > closed.Height - 30)
            throw new ArgumentException("Unexpected exact capture geometry.");
        var l = opened.Width; var t = opened.Height; var r = -1; var b = -1; var count = 0;
        var colors = new System.Collections.Generic.Dictionary<int, int>();
        for (int y = Math.Max(2, anchorY - 220); y <= Math.Min(opened.Height - 3, anchorY + 32); y++)
        for (int x = Math.Max(2, anchorX - 420); x <= Math.Min(opened.Width - 3, anchorX + 420); x++)
        {
            var old = closed.GetPixel(x, y); var next = opened.GetPixel(x, y);
            if (Math.Max(Math.Abs(old.R - next.R), Math.Max(Math.Abs(old.G - next.G), Math.Abs(old.B - next.B))) < 7)
                continue;
            count++; l = Math.Min(l, x); t = Math.Min(t, y); r = Math.Max(r, x); b = Math.Max(b, y);
            if (next.R > 110 || next.G > 110 || next.B > 110 ||
                opened.GetPixel(x - 1, y).ToArgb() != next.ToArgb() ||
                opened.GetPixel(x + 1, y).ToArgb() != next.ToArgb() ||
                opened.GetPixel(x, y - 1).ToArgb() != next.ToArgb() ||
                opened.GetPixel(x, y + 1).ToArgb() != next.ToArgb())
                continue;
            int n; colors.TryGetValue(next.ToArgb(), out n); colors[next.ToArgb()] = n + 1;
        }
        if (count < 500 || r - l < 35 || b - t < 15 || colors.Count == 0)
            throw new InvalidOperationException("A painted hover overlay is not independently corroborated: changed=" +
                count + "; w=" + (r - l + 1) + "; h=" + (b - t + 1) + "; flatColors=" + colors.Count + ".");
        int dominant = 0, frequency = 0;
        foreach (var item in colors)
            if (item.Value > frequency) { dominant = item.Key; frequency = item.Value; }
        var bg = Color.FromArgb(dominant);
        return new PopupPixels { X = l, Y = t, Width = r - l + 1, Height = b - t + 1, Changed = count,
            BackgroundR = bg.R, BackgroundG = bg.G, BackgroundB = bg.B, FlatCount = frequency,
            LeftFromAnchor = l - anchorX, TopFromAnchor = t - anchorY };
    }

}
