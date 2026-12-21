using System;
using System.Runtime.InteropServices;

public static partial class WindowsReleaseDesktop
{
    public static void OwnedSettingsFastTabRight(IntPtr h, int pid)
    {
        if (!OwnsLibraryKeyboard(h, pid) || Title(h) != "Viora · 原生预览")
            throw new InvalidOperationException("The owned Settings shell does not hold native keyboard focus.");
        foreach (int key in new int[] { 0x10, 0x11, 0x12, 0x5b, 0x5c, 0x09, 0x27 })
            if (GetAsyncKeyState(key) < 0) throw new InvalidOperationException("Unexpected held key.");
        Input[] keys = { KeyboardInput(0x09, false), KeyboardInput(0x09, true),
            KeyboardInput(0x27, false), KeyboardInput(0x27, true) };
        int bytes = Marshal.SizeOf(typeof(Input));
        if (IntPtr.Size != 8 || bytes != 40) throw new InvalidOperationException("Unexpected keyboard ABI.");
        uint sent = SendInput(4, keys, bytes);
        if (sent == 4) return;
        if ((sent == 1 || sent == 3) && OwnsLibraryKeyboard(h, pid)) {
            var release = new[] { KeyboardInput(sent == 1 ? (ushort)0x09 : (ushort)0x27, true) };
            SendInput(1, release, bytes);
        }
        throw new InvalidOperationException("Tab/Right did not fully reach the owned shell; no retry.");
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
