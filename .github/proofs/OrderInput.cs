using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
public static partial class WindowsReleaseDesktop {
    public static void MoveProofKey(IntPtr shell, int pid, int kind) {
        if (!OwnsLibraryKeyboard(shell,pid) || (Title(shell)!="Viora" && Title(shell)!="Viora · 原生预览"))
            throw new InvalidOperationException("Not the owned foreground Viora shell.");
        if (kind==1) SendKey(shell,pid,IntPtr.Zero,0x79,0x10);
        else if (kind==2) SendKey(shell,pid,IntPtr.Zero,0x1b);
        else throw new ArgumentOutOfRangeException();
    }
    public static void MoveProofRight(IntPtr shell, int pid, int x, int y)
    {
        var point = new Point { X = x, Y = y };
        Point cursor;
        if (!OwnsLibraryPoint(shell, pid, x, y) || !GetCursorPos(out cursor) || cursor.X != x || cursor.Y != y ||
            GetAsyncKeyState(2) < 0)
            throw new InvalidOperationException("The verified Library point is no longer under the cursor in the foreground shell.");
        foreach (int key in new[] { 0x10, 0x11, 0x12, 0x5b, 0x5c })
            if (GetAsyncKeyState(key) < 0) throw new InvalidOperationException("Unexpected held key on the isolated desktop.");
        var inputs = new[]
        {
            new Input { Data = new InputData { Mouse = new MouseData { Flags = 8 } } },
            new Input { Data = new InputData { Mouse = new MouseData { Flags = 16 } } }
        };
        int bytes = Marshal.SizeOf(typeof(Input));
        if (IntPtr.Size != 8 || bytes != 40) throw new InvalidOperationException("Unexpected pointer ABI.");
        uint sent = SendInput(2, inputs, bytes);
        if (sent != 2)
        {
            int error = Marshal.GetLastWin32Error();
            if (sent == 1 && GetForegroundWindow() == shell && GetAncestor(WindowFromPoint(point), 2) == shell)
                SendInput(1, new[] { inputs[1] }, bytes); // Release only; never issue a second click.
            throw new Win32Exception(error, "Exact Library row click did not complete; no retry.");
        }
    }

}
