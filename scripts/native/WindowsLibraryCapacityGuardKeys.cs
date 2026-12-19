using System;

public static partial class WindowsReleaseDesktop
{
    public static void ExactOwnedLibraryHorizontal(IntPtr shell, int pid, bool left)
    {
        if (!OwnsLibraryKeyboard(shell, pid) || Title(shell) != "Viora · 原生预览")
            throw new InvalidOperationException("The assigned Library shell lost keyboard ownership.");
        SendKey(shell, pid, IntPtr.Zero, left ? (ushort)0x25 : (ushort)0x27);
    }
}
