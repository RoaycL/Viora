// Inbox .NET Framework helper for the GitHub-hosted Windows UI smoke only.
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

public static class WindowsReleaseDesktop
{
    [StructLayout(LayoutKind.Sequential)]
    private struct Startup
    {
        public int Size;
        public IntPtr Reserved, Desktop, Title;
        public int X, Y, Width, Height, XChars, YChars, Fill, Flags;
        public short Show, Bytes;
        public IntPtr Data, Input, Output, Error;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct Child { public IntPtr Process, Thread; public int Pid, Tid; }
    [StructLayout(LayoutKind.Sequential)]
    private struct Point { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)]
    private struct Rect { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)]
    private struct GuiThread
    {
        public int Size, Flags;
        public IntPtr Active, Focus, Capture, MenuOwner, MoveSize, Caret;
        public Rect CaretRect;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct KeyData { public ushort Key, Scan; public uint Flags, Time; public UIntPtr Extra; }
    [StructLayout(LayoutKind.Sequential)]
    private struct MouseData { public int X, Y; public uint Data, Flags, Time; public UIntPtr Extra; }
    [StructLayout(LayoutKind.Explicit)]
    private struct InputData
    {
        [FieldOffset(0)] public KeyData Key;
        [FieldOffset(0)] public MouseData Mouse; // Sets the native union size/alignment.
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct Input { public uint Type; public InputData Data; }
    private delegate bool Enumerate(IntPtr hwnd, IntPtr unused);
    [DllImport("kernel32", SetLastError = true)]
    private static extern uint ResumeThread(IntPtr t);
    [DllImport("kernel32")]
    private static extern bool CloseHandle(IntPtr h);
    [DllImport("kernel32")]
    private static extern bool TerminateProcess(IntPtr h, int code);
    [DllImport("kernel32", SetLastError = true)]
    private static extern IntPtr CreateJobObject(IntPtr attrs, IntPtr name);
    [DllImport("kernel32", SetLastError = true)]
    private static extern bool SetInformationJobObject(IntPtr job, int kind, IntPtr data, int len);
    [DllImport("kernel32", SetLastError = true)]
    private static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);
    [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateProcess(string app, StringBuilder cmd, IntPtr pa, IntPtr ta, bool inherit,
        int flags, IntPtr env, string cwd, ref Startup si, out Child child);
    [DllImport("user32")] private static extern bool EnumWindows(Enumerate read, IntPtr arg);
    [DllImport("user32")] private static extern bool EnumChildWindows(IntPtr parent, Enumerate read, IntPtr arg);
    [DllImport("user32")] private static extern bool GetGUIThreadInfo(int thread, ref GuiThread info);
    [DllImport("user32")] private static extern int GetDlgCtrlID(IntPtr hwnd);
    [DllImport("user32")] private static extern bool IsChild(IntPtr parent, IntPtr child);
    [DllImport("user32", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr hwnd, StringBuilder name, int capacity);
    [DllImport("user32")] private static extern bool IsWindowVisible(IntPtr hwnd);
    [DllImport("user32")] private static extern IntPtr GetWindow(IntPtr hwnd, int command);
    [DllImport("user32")] private static extern IntPtr GetAncestor(IntPtr hwnd, int flags);
    [DllImport("user32")] private static extern int GetWindowThreadProcessId(IntPtr hwnd, out int pid);
    [DllImport("user32", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr hwnd, StringBuilder text, int capacity);
    [DllImport("user32")] public static extern IntPtr GetForegroundWindow();
    [DllImport("user32")] public static extern bool SetForegroundWindow(IntPtr hwnd);
    [DllImport("user32")] public static extern bool ShowWindow(IntPtr hwnd, int command);
    [DllImport("user32")] private static extern bool GetClientRect(IntPtr hwnd, out Rect bounds);
    [DllImport("user32")] private static extern bool ClientToScreen(IntPtr hwnd, ref Point point);
    [DllImport("user32")] private static extern IntPtr WindowFromPoint(Point point);
    [DllImport("user32")] private static extern bool SetCursorPos(int x, int y);
    [DllImport("user32")] private static extern IntPtr GetDC(IntPtr hwnd);
    [DllImport("user32")] private static extern int ReleaseDC(IntPtr hwnd, IntPtr dc);
    [DllImport("user32", SetLastError = true)]
    private static extern uint SendInput(uint count, [In] Input[] inputs, int size);
    [DllImport("user32")] private static extern short GetAsyncKeyState(int key);
    [DllImport("gdi32")] private static extern uint GetPixel(IntPtr dc, int x, int y);
    [DllImport("user32")] private static extern IntPtr OpenInputDesktop(int flags, bool inherit, int access);
    [DllImport("user32")] private static extern bool CloseDesktop(IntPtr desktop);
    [DllImport("user32", CharSet = CharSet.Unicode)]
    private static extern bool GetUserObjectInformation(IntPtr handle, int index, StringBuilder value, int len, out int needed);
    [DllImport("user32")] private static extern bool PostMessage(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam);

    public static bool InputDesktopReady()
    {
        IntPtr desktop = OpenInputDesktop(0, false, 0x0001); // DESKTOP_READOBJECTS; never switch.
        if (desktop == IntPtr.Zero) return false;
        try
        {
            var name = new StringBuilder(64);
            int length;
            return GetUserObjectInformation(desktop, 2, name, 128, out length) && name.ToString() == "Default";
        }
        finally { CloseDesktop(desktop); }
    }

    public sealed class Launch : IDisposable
    {
        private IntPtr job;
        private System.Threading.Timer watchdog;
        public Process Process { get; private set; }

        public Launch(string app, string stage, string profile)
        {
            if (IntPtr.Size != 8) throw new InvalidOperationException("The Windows Release smoke requires x64.");
            var env = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            // Narrow process-only environment; no GitHub token, settings, or test flags.
            foreach (string key in new[] { "SystemRoot", "SystemDrive", "windir", "PATH", "PATHEXT",
                     "COMSPEC", "USERNAME", "USERPROFILE", "HOMEDRIVE", "HOMEPATH", "ALLUSERSPROFILE", "ProgramData",
                     "ProgramFiles", "ProgramFiles(x86)", "CommonProgramFiles", "CommonProgramFiles(x86)" })
            {
                string val = Environment.GetEnvironmentVariable(key);
                if (val != null) env[key] = val;
            }
            env["APPDATA"] = Directory.CreateDirectory(Path.Combine(profile, "Roaming")).FullName;
            env["LOCALAPPDATA"] = Directory.CreateDirectory(Path.Combine(profile, "Local")).FullName;
            env["TEMP"] = env["TMP"] = Directory.CreateDirectory(Path.Combine(profile, "Temp")).FullName;
            var block = new StringBuilder();
            foreach (var pair in env) block.Append(pair.Key).Append('=').Append(pair.Value).Append('\0');
            block.Append('\0');
            IntPtr vars = IntPtr.Zero, limits = IntPtr.Zero;
            Child child = new Child();
            try
            {
                // Own the process tree before the app executes. The only job handle
                // closes on watchdog/CI termination, killing any app descendants.
                job = CreateJobObject(IntPtr.Zero, IntPtr.Zero);
                if (job == IntPtr.Zero) throw new Win32Exception();
                limits = Marshal.AllocHGlobal(144); // x64 JOBOBJECT_EXTENDED_LIMIT_INFORMATION
                Marshal.Copy(new byte[144], 0, limits, 144);
                Marshal.WriteInt32(limits, 16, 0x2000); // JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
                if (!SetInformationJobObject(job, 9, limits, 144)) throw new Win32Exception();
                vars = Marshal.StringToHGlobalUni(block.ToString());
                var start = new Startup { Size = Marshal.SizeOf(typeof(Startup)) };
                if (!CreateProcess(app, new StringBuilder("\"" + app + "\""), IntPtr.Zero, IntPtr.Zero,
                    false, 0x404, vars, stage, ref start, out child)) // suspended + Unicode env
                    throw new Win32Exception();
                if (!AssignProcessToJobObject(job, child.Process)) throw new Win32Exception();
                Process = System.Diagnostics.Process.GetProcessById(child.Pid);
                if (ResumeThread(child.Thread) == uint.MaxValue) throw new Win32Exception();
                // Bound the owned app even when an out-of-process UIA call is hung.
                watchdog = new System.Threading.Timer(_ => CloseJob(), null, 120000, System.Threading.Timeout.Infinite);
            }
            catch
            {
                if (child.Process != IntPtr.Zero) TerminateProcess(child.Process, 1);
                Dispose();
                throw;
            }
            finally
            {
                if (child.Process != IntPtr.Zero) CloseHandle(child.Process);
                if (child.Thread != IntPtr.Zero) CloseHandle(child.Thread);
                if (vars != IntPtr.Zero) Marshal.FreeHGlobal(vars);
                if (limits != IntPtr.Zero) Marshal.FreeHGlobal(limits);
            }
        }

        private void CloseJob()
        {
            IntPtr handle = System.Threading.Interlocked.Exchange(ref job, IntPtr.Zero);
            if (handle != IntPtr.Zero) CloseHandle(handle);
        }

        public void Dispose()
        {
            if (watchdog != null) { watchdog.Dispose(); watchdog = null; }
            CloseJob();
            if (Process != null) { Process.WaitForExit(3000); Process.Dispose(); Process = null; }
        }
    }

    public static IntPtr[] Windows()
    {
        var result = new List<IntPtr>();
        EnumWindows((h, _) => { if (IsWindowVisible(h)) result.Add(h); return true; }, IntPtr.Zero);
        return result.ToArray();
    }

    public static string Title(IntPtr hwnd)
    {
        var title = new StringBuilder(256);
        GetWindowText(hwnd, title, title.Capacity);
        return title.ToString();
    }

    public static bool Owns(IntPtr hwnd, int pid)
    {
        int id;
        return hwnd != IntPtr.Zero && GetWindowThreadProcessId(hwnd, out id) != 0 && id == pid;
    }

    public static bool OwnedDialog(IntPtr hwnd, IntPtr owner)
    {
        for (int i = 0; i < 8 && hwnd != IntPtr.Zero; i++)
        {
            hwnd = GetWindow(hwnd, 4); // GW_OWNER, not a guessed title on another process.
            if (hwnd == owner) return true;
        }
        return false;
    }

    public static bool Close(IntPtr hwnd, int pid)
    {
        return Owns(hwnd, pid) && PostMessage(hwnd, 0x10, IntPtr.Zero, IntPtr.Zero); // WM_CLOSE
    }

    public static bool InputTarget(IntPtr hwnd, int pid, IntPtr dialogOwner)
    {
        return dialogOwner == IntPtr.Zero ? Owns(hwnd, pid) :
            Owns(dialogOwner, pid) && OwnedDialog(hwnd, dialogOwner);
    }

    public static bool PickerTarget(IntPtr picker, int pid, IntPtr owner)
    {
        return owner != IntPtr.Zero && InputTarget(picker, pid, owner) && Owns(picker, pid) &&
            GetForegroundWindow() == picker && InputDesktopReady();
    }

    private static string PickerClass(IntPtr handle)
    {
        var text = new StringBuilder(64);
        if (GetClassName(handle, text, text.Capacity) == 0) return "unknown";
        switch (text.ToString())
        {
            case "#32770": return "dialog";
            case "Edit": return "edit";
            case "ComboBox": return "combo";
            case "ComboBoxEx32": return "combo-ex";
            case "DirectUIHWND": case "DUIViewWndClassName": return "direct-ui";
            case "SHELLDLL_DefView": case "SysListView32": return "shell-view";
            case "Button": return "button";
            case "Static": return "label";
            default: return "other";
        }
    }

    private static string PickerControlKind(IntPtr handle)
    {
        string id;
        // These are diagnostic tags only. Modern IFileDialog does not
        // promise the legacy OPENFILENAME control IDs or HWND hierarchy.
        switch (GetDlgCtrlID(handle))
        {
            case 1: id = "ok-id"; break;
            case 2: id = "cancel-id"; break;
            case 1001: id = "1001"; break;
            case 1148: id = "legacy-name-combo-id"; break;
            case 1152: id = "legacy-edit-id"; break;
            default: id = "other-id"; break;
        }
        return PickerClass(handle) + "/" + id;
    }

    public static string PickerNativeFingerprint(IntPtr picker, int pid, IntPtr owner)
    {
        if (!PickerTarget(picker, pid, owner))
            return Owns(picker, pid) ? "scope=unavailable" : "same-pid=false";
        int ownerPid;
        int thread = GetWindowThreadProcessId(picker, out ownerPid);
        var gui = new GuiThread { Size = Marshal.SizeOf(typeof(GuiThread)) };
        bool focusInside = thread != 0 && ownerPid == pid && GetGUIThreadInfo(thread, ref gui) &&
            gui.Focus != IntPtr.Zero && Owns(gui.Focus, pid) && (picker == gui.Focus || IsChild(picker, gui.Focus));
        var counts = new SortedDictionary<string, int>(StringComparer.Ordinal);
        int visited = 0;
        EnumChildWindows(picker, (child, _) =>
        {
            if (++visited > 64) return false;
            if (IsWindowVisible(child) && Owns(child, pid) && IsChild(picker, child))
            {
                string kind = PickerControlKind(child);
                int previous;
                counts.TryGetValue(kind, out previous);
                counts[kind] = previous + 1;
            }
            return true;
        }, IntPtr.Zero);
        if (!PickerTarget(picker, pid, owner)) return "scope=lost";
        var parts = new List<string>();
        foreach (var pair in counts)
        {
            if (parts.Count == 16) break;
            parts.Add(pair.Key + ":" + pair.Value);
        }
        return "scope=owned; modal=" + PickerClass(picker) + "; focus=" +
            (focusInside ? PickerControlKind(gui.Focus) : "not-in-modal") +
            "; sample-capped=" + (visited > 64) + "; controls=[" + string.Join(",", parts) + "]";
    }

    public static void ActivateFocusedButton(IntPtr hwnd, int pid, IntPtr dialogOwner)
    {
        SendKey(hwnd, pid, dialogOwner, 0x20); // One Space press to the focused button.
    }

    public static void Key(IntPtr hwnd, int pid, byte key)
    {
        if (key != 0x4b && key != 0x38) throw new ArgumentOutOfRangeException("key");
        SendKey(hwnd, pid, IntPtr.Zero, key);
    }

    public static void SubmitPickerFileName(IntPtr picker, int pid, IntPtr owner)
    {
        if (!PickerTarget(picker, pid, owner)) throw new InvalidOperationException("Expected an exact owned picker.");
        SendKey(picker, pid, owner, 0x0d); // Default Open from the proven focused File name edit.
    }

    public static void ClickLibraryRow(IntPtr shell, int pid, int x, int y)
    {
        var point = new Point { X = x, Y = y };
        if (!Owns(shell, pid) || GetForegroundWindow() != shell || !InputDesktopReady() ||
            GetAncestor(WindowFromPoint(point), 2) != shell || GetAsyncKeyState(1) < 0)
            throw new InvalidOperationException("The exact Library row is not in the foreground shell.");
        foreach (int key in new[] { 0x10, 0x11, 0x12, 0x5b, 0x5c })
            if (GetAsyncKeyState(key) < 0) throw new InvalidOperationException("Unexpected held key on the isolated desktop.");
        if (!SetCursorPos(x, y) || GetForegroundWindow() != shell || GetAncestor(WindowFromPoint(point), 2) != shell)
            throw new InvalidOperationException("The foreground shell lost the exact Library row's pointer location.");
        var inputs = new[]
        {
            new Input { Data = new InputData { Mouse = new MouseData { Flags = 2 } } },
            new Input { Data = new InputData { Mouse = new MouseData { Flags = 4 } } }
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

    public static void FocusPickerFileName(IntPtr picker, int pid, IntPtr owner)
    {
        if (!PickerTarget(picker, pid, owner)) throw new InvalidOperationException("Expected an exact owned picker.");
        SendKey(picker, pid, owner, 0x4e, 0xa4); // Left Alt+N: English File name mnemonic only.
    }

    private static Input KeyboardInput(ushort key, bool up)
    {
        return new Input { Type = 1, Data = new InputData { Key = new KeyData { Key = key, Flags = up ? 2u : 0u } } };
    }

    private static void SendKey(IntPtr hwnd, int pid, IntPtr dialogOwner, ushort key, ushort modifier = 0)
    {
        if (!InputTarget(hwnd, pid, dialogOwner) || GetForegroundWindow() != hwnd || !InputDesktopReady())
            throw new InvalidOperationException("The assigned window does not own the interactive foreground.");
        foreach (int candidate in new int[] { 0x10, 0x11, 0x12, 0x5b, 0x5c, key })
            if (GetAsyncKeyState(candidate) < 0)
                throw new InvalidOperationException("Unexpected held key on the isolated desktop.");
        var inputs = modifier == 0 ? new[] { KeyboardInput(key, false), KeyboardInput(key, true) } :
            new[] { KeyboardInput(modifier, false), KeyboardInput(key, false), KeyboardInput(key, true), KeyboardInput(modifier, true) };
        int bytes = Marshal.SizeOf(typeof(Input));
        if (IntPtr.Size != 8 || bytes != 40)
            throw new InvalidOperationException("Unexpected keyboard ABI.");
        uint inserted = SendInput((uint)inputs.Length, inputs, bytes);
        if (inserted != inputs.Length)
        {
            int error = Marshal.GetLastWin32Error();
            if (inserted > 0 && InputTarget(hwnd, pid, dialogOwner) && GetForegroundWindow() == hwnd && InputDesktopReady())
            {
                // Release just keys from the incomplete chord; never send a second key-down.
                var release = modifier == 0 ? new[] { KeyboardInput(key, true) } :
                    inserted == 2 ? new[] { KeyboardInput(key, true), KeyboardInput(modifier, true) } :
                        new[] { KeyboardInput(modifier, true) };
                SendInput((uint)release.Length, release, bytes);
            }
            throw new Win32Exception(error, "Keyboard delivery did not complete; no retry.");
        }
    }

    // The seek-import smoke first verifies that the visible Cancel button owns
    // keyboard focus. Do not generalize this to arbitrary keys/windows.
    public static void SeekImportEnter(IntPtr shell, int pid)
    {
        SendKey(shell, pid, IntPtr.Zero, 0x0d);
    }

    // Nine scalar pixels, no screenshots. Each position must belong to hwnd.
    public static bool Color(IntPtr hwnd, int pid, char wanted)
    {
        Rect rect;
        if (!Owns(hwnd, pid) || GetForegroundWindow() != hwnd || !GetClientRect(hwnd, out rect) ||
            rect.Right - rect.Left < 320 || rect.Bottom - rect.Top < 240) return false;
        IntPtr dc = GetDC(IntPtr.Zero);
        if (dc == IntPtr.Zero) return false;
        try
        {
            int hits = 0;
            foreach (int x in new[] { 38, 50, 62 })
            foreach (int y in new[] { 38, 50, 62 })
            {
                var point = new Point { X = (rect.Right - rect.Left) * x / 100, Y = (rect.Bottom - rect.Top) * y / 100 };
                if (!ClientToScreen(hwnd, ref point) || GetAncestor(WindowFromPoint(point), 2) != hwnd) return false;
                uint c = GetPixel(dc, point.X, point.Y);
                if (c == uint.MaxValue) return false;
                uint red = c & 255, green = (c >> 8) & 255, blue = (c >> 16) & 255;
                if ((wanted == 'B' && red < 45 && green < 50 && blue > 175) ||
                    (wanted == 'G' && red < 45 && green > 160 && blue < 70) ||
                    (wanted == 'R' && red > 175 && green < 80 && blue < 60)) hits++;
            }
            return hits >= 8;
        }
        finally { ReleaseDC(IntPtr.Zero, dc); }
    }
}
