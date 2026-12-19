using System;

public static partial class WindowsReleaseDesktop
{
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
