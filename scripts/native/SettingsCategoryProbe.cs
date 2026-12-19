using System;
using System.Runtime.InteropServices;

public static partial class WindowsReleaseDesktop
{
    [DllImport("user32.dll", EntryPoint = "SetWindowPos", SetLastError = true)]
    private static extern bool ProbeSetWindowPos(IntPtr h, IntPtr after, int x, int y, int width, int height, uint flags);
    [DllImport("user32.dll", EntryPoint = "GetDpiForWindow")]
    private static extern uint ProbeGetDpiForWindow(IntPtr h);

    [DllImport("user32.dll", EntryPoint = "GetWindowRect")]
    private static extern bool ProbeGetWindowRect(IntPtr h, out Rect window);

    public static bool SettingsClientSizeMatches(IntPtr h, int pid, int width, int height)
    {
        Rect client;
        return Owns(h, pid) && ProbeGetDpiForWindow(h) == 96 && GetClientRect(h, out client) &&
            client.Right - client.Left == width && client.Bottom - client.Top == height;
    }

    public static void SizeOwnedSettingsClient(IntPtr h, int pid, int width, int height)
    {
        Rect client, window;
        if (!Owns(h, pid) || GetForegroundWindow() != h || !InputDesktopReady() ||
            ProbeGetDpiForWindow(h) != 96 || !GetClientRect(h, out client) || !ProbeGetWindowRect(h, out window) ||
            !ProbeSetWindowPos(h, IntPtr.Zero, 12, 12, width + window.Right - window.Left - client.Right + client.Left,
                height + window.Bottom - window.Top - client.Bottom + client.Top, 0x14))
            throw new InvalidOperationException("Could not size the exact owned foreground settings client at 96 DPI.");
    }

    public static void OwnedSettingsKey(IntPtr h, int pid, string key)
    {
        if (!OwnsLibraryKeyboard(h, pid) || Title(h) != "Viora · 原生预览")
            throw new InvalidOperationException("The owned shell does not hold native keyboard focus.");
        switch (key) {
            case "Tab": SendKey(h, pid, IntPtr.Zero, 0x09); break;
            case "BackTab": SendKey(h, pid, IntPtr.Zero, 0x09, 0x10); break;
            case "Left": SendKey(h, pid, IntPtr.Zero, 0x25); break;
            case "Up": SendKey(h, pid, IntPtr.Zero, 0x26); break;
            case "Right": SendKey(h, pid, IntPtr.Zero, 0x27); break;
            case "Down": SendKey(h, pid, IntPtr.Zero, 0x28); break;
            case "Escape": SendKey(h, pid, IntPtr.Zero, 0x1b); break;
            case "Enter": SendKey(h, pid, IntPtr.Zero, 0x0d); break;
            default: throw new ArgumentException("Not an allowed Settings key.");
        }
    }
}
