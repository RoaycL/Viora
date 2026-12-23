// Inbox .NET Framework helper for the GitHub-hosted Windows UI smoke only.
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

public static partial class WindowsReleaseDesktop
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
    private static extern uint WaitForSingleObject(SafeWaitHandle process, uint milliseconds);
    [DllImport("kernel32", SetLastError = true)]
    private static extern bool GetExitCodeProcess(SafeWaitHandle process, out uint code);
    [DllImport("kernel32")]
    private static extern uint GetProcessId(SafeWaitHandle process);
    [DllImport("kernel32")]
    private static extern uint GetProcessIdOfThread(SafeWaitHandle thread);
    [DllImport("kernel32")]
    private static extern uint GetThreadId(SafeWaitHandle thread);
    [DllImport("kernel32", SetLastError = true)]
    private static extern SafeWaitHandle OpenThread(uint access, bool inherit, uint threadId);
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
    [DllImport("user32")] private static extern bool EnumThreadWindows(uint thread, Enumerate read, IntPtr arg);
    [DllImport("user32")] private static extern bool EnumChildWindows(IntPtr parent, Enumerate read, IntPtr arg);
    [DllImport("user32")] private static extern bool GetGUIThreadInfo(int thread, ref GuiThread info);
    [DllImport("user32")] private static extern int GetDlgCtrlID(IntPtr hwnd);
    [DllImport("user32")] private static extern bool IsChild(IntPtr parent, IntPtr child);
    [DllImport("user32")] private static extern IntPtr GetParent(IntPtr window);
    [DllImport("user32")] private static extern bool IsWindowEnabled(IntPtr window);
    [DllImport("user32", EntryPoint = "GetWindowLongPtrW")]
    private static extern IntPtr GetWindowLongPtr(IntPtr window, int index);
    [DllImport("user32", EntryPoint = "SendMessageTimeoutW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr SetOwnedEditValue(IntPtr window, uint message, UIntPtr limit, string value,
        uint flags, uint timeoutMs, out UIntPtr result);
    [DllImport("user32", EntryPoint = "SendMessageTimeoutW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr ReadOwnedEditValue(IntPtr window, uint message, UIntPtr limit, StringBuilder buffer,
        uint flags, uint timeoutMs, out UIntPtr result);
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
    [DllImport("user32")] private static extern int GetSystemMetrics(int index);
    [DllImport("user32")] private static extern bool GetCursorPos(out Point point);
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

    public sealed partial class Launch : IDisposable
    {
        private IntPtr job;
        private readonly SafeWaitHandle nativeProcess;
        private SafeWaitHandle closeGuiThread;
        private string closeGuiDiagnostic;
        private System.Threading.Timer watchdog;
        public Process Process { get; private set; }

        public Launch(string app, string stage, string profile) : this(app, stage, profile, false) { }

        public Launch(string app, string stage, string profile, bool traceLibraryStages)
        {
            if (IntPtr.Size != 8) throw new InvalidOperationException("The Windows Release smoke requires x64.");
            var env = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            // Narrow process-only environment; no GitHub token or inherited test flags.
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
            if (traceLibraryStages)
                env["VIORA_CI_LOCAL_PLAYER_TRACE"] = "1";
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
                // Keep the original full-access handle even after the owned process exits;
                // neither a new PID lookup nor the managed Process adapter proves the exit code.
                nativeProcess = new SafeWaitHandle(child.Process, true);
                child.Process = IntPtr.Zero;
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

        public int? NativeExitCode(int milliseconds)
        {
            if (milliseconds < 0 || milliseconds > 6000) throw new ArgumentOutOfRangeException("milliseconds");
            var handle = nativeProcess;
            if (handle == null || handle.IsClosed || handle.IsInvalid)
                throw new InvalidOperationException("Missing owned process exit handle.");
            uint result = WaitForSingleObject(handle, (uint)milliseconds);
            if (result == 258) return null; // WAIT_TIMEOUT: do not fabricate a code.
            if (result == uint.MaxValue) throw new Win32Exception(Marshal.GetLastWin32Error(), "Owned process wait failed.");
            if (result != 0) throw new InvalidOperationException("Unexpected owned process wait result: " + result);

            uint code;
            if (!GetExitCodeProcess(handle, out code))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "Reading owned process exit status failed.");
            if (code == 259) throw new InvalidOperationException("Signaled process reported STILL_ACTIVE.");
            return unchecked((int)code); // Preserve the exact NTSTATUS bits when formatting.
        }

        public void CaptureCloseGuiThread(IntPtr hwnd)
        {
            if (closeGuiDiagnostic != null) return; // One observation per owned launch.
            closeGuiDiagnostic = "unavailable:window-not-owned";
            if (nativeProcess == null || nativeProcess.IsClosed || nativeProcess.IsInvalid || hwnd == IntPtr.Zero)
                return;

            uint processId = GetProcessId(nativeProcess);
            int windowOwner;
            int threadId = GetWindowThreadProcessId(hwnd, out windowOwner);
            if (processId == 0 || threadId == 0 || unchecked((uint)windowOwner) != processId) return;

            closeGuiDiagnostic = "unavailable:thread-open-failed";
            const uint SynchronizeAndQueryLimited = 0x00100800;
            var thread = OpenThread(SynchronizeAndQueryLimited, false, unchecked((uint)threadId));
            if (thread == null) return;
            try
            {
                if (thread.IsInvalid) return;
                closeGuiDiagnostic = "unavailable:thread-ownership-changed";
                int recheckedOwner;
                int recheckedThread = GetWindowThreadProcessId(hwnd, out recheckedOwner);
                if (!MatchesCloseGuiThread(processId, threadId, GetProcessIdOfThread(thread), recheckedThread, recheckedOwner))
                    return;
                closeGuiThread = thread;
                closeGuiDiagnostic = "unavailable:thread-handle-closed";
                thread = null; // Retain the original GUI thread handle beyond HWND destruction.
            }
            finally { if (thread != null) thread.Dispose(); }
        }

        public string ObserveCloseGuiThread()
        {
            var thread = closeGuiThread;
            if (thread == null || thread.IsClosed || thread.IsInvalid)
                return closeGuiDiagnostic ?? "unavailable:not-captured";
            return ClassifyCloseGuiWait(WaitForSingleObject(thread, 0));
        }

        // Failure evidence only. Never inspect desktop-wide windows or fetch text.
        public string ObserveCloseGuiWindows()
        {
            var thread = closeGuiThread;
            if (thread == null || thread.IsClosed || thread.IsInvalid ||
                nativeProcess == null || nativeProcess.IsClosed || nativeProcess.IsInvalid)
                return "unavailable:no-owned-thread";
            uint pid = GetProcessId(nativeProcess);
            uint tid = GetThreadId(thread);
            if (!CloseThreadIsLive(thread, pid, tid)) return "unavailable:thread-no-longer-owned";

            var summary = new CloseWindowSummary();
            var age = Stopwatch.StartNew();
            int visited = 0;
            bool capped = false, changed = false, fault = false;
            var name = new StringBuilder(64);
            bool ended = EnumThreadWindows(tid, (hwnd, _) =>
            {
                try
                {
                    if (visited >= CloseWindowSummary.Limit || age.ElapsedMilliseconds >= 50)
                    {
                        capped = true;
                        return false;
                    }
                    visited++;
                    if (!OwnsCloseWindow(hwnd, pid, tid))
                    {
                        changed = true;
                        return true;
                    }
                    name.Length = 0;
                    var kind = ClassifyCloseWindow(GetClassName(hwnd, name, name.Capacity) > 0 ? name.ToString() : null);
                    bool shown = IsWindowVisible(hwnd);
                    if (OwnsCloseWindow(hwnd, pid, tid)) summary.Add(shown, kind);
                    else changed = true;
                    return true;
                }
                catch (Exception)
                {
                    fault = true;
                    return false; // Do not unwind managed exceptions into User32.
                }
            }, IntPtr.Zero);

            if (!CloseThreadIsLive(thread, pid, tid)) return "unavailable:thread-no-longer-owned";
            if (fault) return "unavailable:window-sample-error";
            if (capped || age.ElapsedMilliseconds >= 50) return summary.Describe("capped");
            if (changed) return summary.Describe("changing");
            if (visited == 0) return summary.Describe("none-reported");
            return ended ? summary.Describe("sampled") : "unavailable:enumeration-stopped";
        }

        private bool CloseThreadIsLive(SafeWaitHandle thread, uint pid, uint tid)
        {
            return pid != 0 && tid != 0 && GetProcessIdOfThread(thread) == pid &&
                GetThreadId(thread) == tid && WaitForSingleObject(thread, 0) == 258 &&
                WaitForSingleObject(nativeProcess, 0) == 258;
        }

        private static bool OwnsCloseWindow(IntPtr hwnd, uint pid, uint tid)
        {
            int owner;
            int thread = GetWindowThreadProcessId(hwnd, out owner);
            return hwnd != IntPtr.Zero && thread != 0 && unchecked((uint)thread) == tid && unchecked((uint)owner) == pid;
        }

        public void Dispose()
        {
            if (watchdog != null) { watchdog.Dispose(); watchdog = null; }
            CloseJob();
            try
            {
                if (Process != null) Process.WaitForExit(3000);
            }
            finally
            {
                if (Process != null) { Process.Dispose(); Process = null; }
                if (closeGuiThread != null) closeGuiThread.Dispose();
                if (nativeProcess != null) nativeProcess.Dispose();
            }
        }
    }

    internal static bool MatchesCloseGuiThread(uint processId, int expectedThread, uint actualThreadOwner,
        int actualWindowThread, int actualWindowOwner)
    {
        return processId != 0 && expectedThread != 0 && expectedThread == actualWindowThread &&
            actualThreadOwner == processId && unchecked((uint)actualWindowOwner) == processId;
    }

    internal static string ClassifyCloseGuiWait(uint result)
    {
        switch (result)
        {
            case 0: return "exited";
            case 258: return "still-running";
            case uint.MaxValue: return "unavailable:thread-wait-failed";
            default: return "unavailable:unexpected-thread-wait";
        }
    }

    internal enum CloseWindowKind { Shell, Dialog, Ole, Other, Unknown }

    internal static CloseWindowKind ClassifyCloseWindow(string name)
    {
        switch (name)
        {
            case "WinUIDesktopWin32WindowClass": return CloseWindowKind.Shell;
            case "#32770": return CloseWindowKind.Dialog;
            case "OleMainThreadWndClass": case "OleDdeWndClass": return CloseWindowKind.Ole;
            case null: case "": return CloseWindowKind.Unknown;
            default: return CloseWindowKind.Other;
        }
    }

    internal sealed class CloseWindowSummary
    {
        internal const int Limit = 8;
        private int shown, hidden, shell, dialog, ole, other, unknown;

        internal void Add(bool visible, CloseWindowKind kind)
        {
            if (shown + hidden >= Limit) return;
            if (visible) shown++; else hidden++;
            switch (kind)
            {
                case CloseWindowKind.Shell: shell++; break;
                case CloseWindowKind.Dialog: dialog++; break;
                case CloseWindowKind.Ole: ole++; break;
                case CloseWindowKind.Other: other++; break;
                default: unknown++; break;
            }
        }

        internal string Describe(string state)
        {
            return string.Format(System.Globalization.CultureInfo.InvariantCulture,
                "{0}:shown={1},hidden={2},shell={3},dialog={4},ole={5},other={6},unknown={7}",
                state, shown, hidden, shell, dialog, ole, other, unknown);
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

    // Exact guarded test-host contract, not the supported control IDs of an arbitrary picker.
    internal static bool AllowsLegacyNameEdit(bool scoped, bool capped, int outer, int combo, int edits,
        bool directChain, bool sameThread, bool focused, bool visibleEnabled, uint editStyle)
    {
        const uint childStyle = 0x40000000;
        const uint ambiguousStyles = 0x800 | 0x20 | 0x4; // readonly, password, multiline
        return scoped && !capped && outer == 1 && combo == 1 && edits == 1 && directChain &&
            sameThread && focused && visibleEnabled && (editStyle & childStyle) != 0 && (editStyle & ambiguousStyles) == 0;
    }

    private static int ThreadFor(IntPtr window, int pid)
    {
        int actual;
        int thread = GetWindowThreadProcessId(window, out actual);
        return actual == pid ? thread : 0;
    }

    private static IntPtr LegacyNameEdit(IntPtr picker, int pid, IntPtr owner)
    {
        if (!PickerTarget(picker, pid, owner) || PickerClass(picker) != "dialog") return IntPtr.Zero;
        IntPtr outer = IntPtr.Zero, combo = IntPtr.Zero, edit = IntPtr.Zero;
        int outers = 0, combos = 0, edits = 0, walked = 0;
        EnumChildWindows(picker, (child, _) =>
        {
            if (++walked > 64) return false;
            if (!Owns(child, pid) || !IsChild(picker, child) || GetDlgCtrlID(child) != 0x47c) return true;
            switch (PickerClass(child))
            {
                case "combo-ex": outer = child; outers++; break;
                case "combo": combo = child; combos++; break;
                case "edit": edit = child; edits++; break;
            }
            return true;
        }, IntPtr.Zero);
        if (outers != 1 || combos != 1 || edits != 1 || walked > 64) return IntPtr.Zero;
        int thread = ThreadFor(picker, pid);
        var gui = new GuiThread { Size = Marshal.SizeOf(typeof(GuiThread)) };
        uint style = unchecked((uint)GetWindowLongPtr(edit, -16).ToInt64()); // GWL_STYLE
        bool admitted = AllowsLegacyNameEdit(PickerTarget(picker, pid, owner), walked > 64, outers, combos, edits,
            GetParent(combo) == outer && GetParent(edit) == combo,
            thread != 0 && ThreadFor(outer, pid) == thread && ThreadFor(combo, pid) == thread && ThreadFor(edit, pid) == thread,
            thread != 0 && GetGUIThreadInfo(thread, ref gui) && gui.Focus == edit,
            IsWindowVisible(outer) && IsWindowVisible(combo) && IsWindowVisible(edit) &&
                IsWindowEnabled(outer) && IsWindowEnabled(combo) && IsWindowEnabled(edit), style);
        return admitted ? edit : IntPtr.Zero;
    }

    internal static bool KnownPickerFixture(string leaf, long size, string hash)
    {
        return (leaf == "Viora offline synthetic chapters.mp4" && size == 16029 &&
                hash == "BCEE013714D5084FC8BCF41A654E66E982D1C25259C563D651D8C7E8CE1C6C87") ||
               (leaf == "Synthetic seek step 15.json" && size == 209 &&
                hash == "88E2EB124D5CB85D767549DEEAF3B54857A261FD6CA0A7D63A3E077C2E9A18E7");
    }

    internal static bool PickerScratchLeaf(string name)
    {
        const string prefix = "viora-release-ui-";
        Guid nonce;
        return name != null && name.Length == prefix.Length + 32 && name.StartsWith(prefix, StringComparison.Ordinal) &&
            Guid.TryParseExact(name.Substring(prefix.Length), "N", out nonce) && nonce != Guid.Empty;
    }

    private static bool LocalDrivePath(string path)
    {
        return path != null && path.Length >= 3 &&
            ((path[0] >= 'A' && path[0] <= 'Z') || (path[0] >= 'a' && path[0] <= 'z')) &&
            path[1] == ':' && path[2] == '\\' && path.IndexOf(':', 2) < 0;
    }

    private static FileStream LockKnownPickerFixture(string path)
    {
        string temp = Environment.GetEnvironmentVariable("RUNNER_TEMP");
        if (Environment.GetEnvironmentVariable("GITHUB_ACTIONS") != "true" ||
            Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT") != "github-hosted" ||
            Environment.GetEnvironmentVariable("RUNNER_OS") != "Windows" ||
            Environment.GetEnvironmentVariable("GITHUB_REPOSITORY") != "RoaycL/Viora" ||
            !LocalDrivePath(path) || !LocalDrivePath(temp) || path.Length > 259)
            throw new InvalidOperationException("Native picker fixture is not in the assigned hosted runner scratch.");
        FileStream stream = null;
        try
        {
            var file = new FileInfo(path);
            var parent = file.Directory;
            string root = Path.GetFullPath(temp).TrimEnd('\\');
            if (!string.Equals(path, file.FullName, StringComparison.Ordinal) ||
                parent == null || parent.Parent == null || !PickerScratchLeaf(parent.Name) ||
                !string.Equals(parent.Parent.FullName.TrimEnd('\\'), root, StringComparison.OrdinalIgnoreCase) ||
                new DriveInfo(Path.GetPathRoot(file.FullName)).DriveType != DriveType.Fixed ||
                (file.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0)
                throw new InvalidOperationException("Native picker file is outside the fixed synthetic layout.");
            for (var dir = parent; dir != null; dir = dir.Parent)
                if ((dir.Attributes & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidOperationException("Native picker scratch has a linked path component.");
            stream = new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.Read);
            long length = stream.Length;
            if (length != 209 && length != 16029) throw new InvalidOperationException("Native picker fixture size did not match.");
            using (var sha = System.Security.Cryptography.SHA256.Create())
                if (!KnownPickerFixture(file.Name, length, BitConverter.ToString(sha.ComputeHash(stream)).Replace("-", "")))
                    throw new InvalidOperationException("Native picker fixture identity did not match.");
            var verified = stream;
            stream = null;
            return verified;
        }
        catch (Exception e)
        {
            // Windows PowerShell 5.1 uses the C# 5 CodeDOM compiler.
            if (e is IOException || e is UnauthorizedAccessException || e is ArgumentException ||
                e is NotSupportedException || e is System.Security.SecurityException)
                throw new InvalidOperationException("Could not verify the fixed synthetic picker fixture.");
            throw;
        }
        finally { if (stream != null) stream.Dispose(); }
    }

    public static FileStream LockHomePlaybackFixture(string path)
    {
        if (!string.Equals(Path.GetFileName(path), "Viora offline synthetic chapters.mp4", StringComparison.Ordinal))
            throw new InvalidOperationException("Home playback requires the exact synthetic movie.");
        return LockKnownPickerFixture(path);
    }

    public static void SubmitKnownLegacyPickerFixture(IntPtr picker, int pid, IntPtr owner, int accessibleEdit, string path)
    {
        // Don't expose a general-purpose message API. These are the two bounded,
        // system-marshalled edit messages to the exact currently focused child only.
        using (LockKnownPickerFixture(path))
        {
            IntPtr edit = LegacyNameEdit(picker, pid, owner);
            if (edit == IntPtr.Zero || (accessibleEdit != 0 && new IntPtr(accessibleEdit) != edit))
                throw new InvalidOperationException("Unique owned legacy File name edit not verified; no value written.");
            const uint timeoutFlags = 0x23; // BLOCK | ABORTIFHUNG | ERRORONEXIT
            UIntPtr result;
            if (SetOwnedEditValue(edit, 0x000c, UIntPtr.Zero, path, timeoutFlags, 450, out result) == IntPtr.Zero ||
                result == UIntPtr.Zero)
                throw new InvalidOperationException("Owned legacy File name update was not confirmed; no Enter sent.");
            if (LegacyNameEdit(picker, pid, owner) != edit)
                throw new InvalidOperationException("Owned legacy File name focus changed; no Enter sent.");
            var readback = new StringBuilder(260);
            if (ReadOwnedEditValue(edit, 0x000d, new UIntPtr(260u), readback, timeoutFlags, 450, out result) == IntPtr.Zero ||
                result.ToUInt64() != (ulong)path.Length || !string.Equals(readback.ToString(), path, StringComparison.Ordinal) ||
                LegacyNameEdit(picker, pid, owner) != edit)
                throw new InvalidOperationException("Owned legacy File name readback did not match; no Enter sent.");
            SubmitPickerFileName(picker, pid, owner);
        }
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

    public static void OpenHomeShortcut(IntPtr shell, int pid)
    {
        if (!OwnsLibraryKeyboard(shell, pid) || Title(shell) != "Viora · 原生预览")
            throw new InvalidOperationException("The verified Home shell lost native keyboard focus; no shortcut sent.");
        SendKey(shell, pid, IntPtr.Zero, 0x4f, 0x11); // Ordinary Ctrl+O only.
    }

    public static void CancelHomePicker(IntPtr picker, int pid, IntPtr player)
    {
        if (!PickerTarget(picker, pid, player) || PickerClass(picker) != "dialog" ||
            Title(player) != "Viora · 本地播放预览")
            throw new InvalidOperationException("Expected the exact system picker owned by the Home player; no Escape sent.");
        SendKey(picker, pid, player, 0x1b); // One Escape without writing a path.
    }

    public static void SubmitPickerFileName(IntPtr picker, int pid, IntPtr owner)
    {
        if (!PickerTarget(picker, pid, owner)) throw new InvalidOperationException("Expected an exact owned picker.");
        SendKey(picker, pid, owner, 0x0d); // Default Open from the proven focused File name edit.
    }

    public static bool OwnsLibraryKeyboard(IntPtr shell, int pid)
    {
        int thread = ThreadFor(shell, pid);
        if (thread == 0 || GetForegroundWindow() != shell || !InputDesktopReady()) return false;
        var gui = new GuiThread { Size = Marshal.SizeOf(typeof(GuiThread)) };
        return GetGUIThreadInfo(thread, ref gui) && Owns(gui.Focus, pid) &&
            (gui.Focus == shell || IsChild(shell, gui.Focus));
    }

    public static void ActivateFocusedLibraryItem(IntPtr shell, int pid)
    {
        if (!OwnsLibraryKeyboard(shell, pid))
            throw new InvalidOperationException("The verified Library shell lost native keyboard focus; no Enter sent.");
        SendKey(shell, pid, IntPtr.Zero, 0x0d);
    }

    private static bool LibraryClip(double[] row, double[] list, double[] shell, out Rect clip)
    {
        clip = new Rect();
        foreach (double[] bounds in new[] { row, list, shell })
        {
            if (bounds == null || bounds.Length != 4 || bounds[0] >= bounds[2] || bounds[1] >= bounds[3]) return false;
            foreach (double value in bounds)
                if (double.IsNaN(value) || double.IsInfinity(value) || Math.Abs(value) > 100000) return false;
        }
        clip.Left = (int)Math.Ceiling(Math.Max(row[0], Math.Max(list[0], shell[0])));
        clip.Top = (int)Math.Ceiling(Math.Max(row[1], Math.Max(list[1], shell[1])));
        clip.Right = (int)Math.Ceiling(Math.Min(row[2], Math.Min(list[2], shell[2]))) - 1;
        clip.Bottom = (int)Math.Ceiling(Math.Min(row[3], Math.Min(list[3], shell[3]))) - 1;
        return clip.Left < clip.Right && clip.Top < clip.Bottom;
    }

    public static int[] LibraryRowCandidates(double[] row, double[] list, double[] shell)
    {
        Rect clip;
        if (!LibraryClip(row, list, shell, out clip)) return new int[0];
        var result = new List<int>();
        var seen = new HashSet<long>();
        // Center first. All candidates lie inside the clipped physical rectangle.
        foreach (int yPct in new[] { 50, 25, 75 })
        foreach (int xPct in new[] { 50, 25, 75 })
        {
            int x = clip.Left + (clip.Right - clip.Left) * xPct / 100;
            int y = clip.Top + (clip.Bottom - clip.Top) * yPct / 100;
            if (seen.Add(((long)x << 32) | (uint)y)) { result.Add(x); result.Add(y); }
        }
        return result.ToArray();
    }

    public static bool IsWithinLibraryClip(int x, int y, double[] row, double[] list, double[] shell)
    {
        Rect clip;
        return LibraryClip(row, list, shell, out clip) &&
            x >= clip.Left && x <= clip.Right && y >= clip.Top && y <= clip.Bottom;
    }

    public static bool OwnsLibraryPoint(IntPtr shell, int pid, int x, int y)
    {
        var point = new Point { X = x, Y = y };
        return Owns(shell, pid) && GetForegroundWindow() == shell && InputDesktopReady() &&
            GetAncestor(WindowFromPoint(point), 2) == shell;
    }

    public static void PointAtLibraryRow(IntPtr shell, int pid, int x, int y)
    {
        if (!OwnsLibraryPoint(shell, pid, x, y) || GetAsyncKeyState(1) < 0 || !SetCursorPos(x, y))
            throw new InvalidOperationException("Cannot point at the verified owned Library row.");
    }

    // A single genuine mouse move over the own foreground player reveals its
    // ordinary playback chrome. No click, focus forcing, or desktop switch.
    public static void NudgeOverOwnedPlayer(IntPtr window, int pid)
    {
        Rect rect;
        Point cursor;
        if (!Owns(window, pid) || GetForegroundWindow() != window || !InputDesktopReady() ||
            !GetClientRect(window, out rect) || !GetCursorPos(out cursor) ||
            rect.Right - rect.Left < 320 || rect.Bottom - rect.Top < 240)
            throw new InvalidOperationException("Cannot reveal chrome in an unverified foreground player.");

        foreach (int x in new[] { 43, 57 })
        {
            var point = new Point { X = (rect.Right - rect.Left) * x / 100, Y = (rect.Bottom - rect.Top) * 44 / 100 };
            if (!ClientToScreen(window, ref point) || !OwnsLibraryPoint(window, pid, point.X, point.Y))
                continue;
            if (point.X == cursor.X && point.Y == cursor.Y) continue;
            if (GetAsyncKeyState(1) < 0)
                throw new InvalidOperationException("A mouse button was held on the isolated desktop.");
            int left = GetSystemMetrics(76), top = GetSystemMetrics(77);
            int width = GetSystemMetrics(78), height = GetSystemMetrics(79);
            if (width <= 0 || height <= 0 || point.X < left || point.X >= (long)left + width ||
                point.Y < top || point.Y >= (long)top + height)
                throw new InvalidOperationException("Verified client point is outside the virtual screen.");
            var mouse = new MouseData
            {
                X = (int)((((long)point.X - left) * 65536 + width / 2L) / width),
                Y = (int)((((long)point.Y - top) * 65536 + height / 2L) / height),
                Flags = 0x8000 | 0x4000 | 0x2000 | 1, // ABSOLUTE | VIRTUALDESK | MOVE_NOCOALESCE | MOVE
            };
            int bytes = Marshal.SizeOf(typeof(Input));
            if (IntPtr.Size != 8 || bytes != 40 || !OwnsLibraryPoint(window, pid, point.X, point.Y) ||
                SendInput(1, new[] { new Input { Data = new InputData { Mouse = mouse } } }, bytes) != 1)
                throw new InvalidOperationException("Could not send a real mouse move over the verified player surface.");
            return;
        }
        throw new InvalidOperationException("No verified mouse movement target in the owned player.");
    }

    public static void ClickLibraryRow(IntPtr shell, int pid, int x, int y)
    {
        var point = new Point { X = x, Y = y };
        Point cursor;
        if (!OwnsLibraryPoint(shell, pid, x, y) || !GetCursorPos(out cursor) || cursor.X != x || cursor.Y != y ||
            GetAsyncKeyState(1) < 0)
            throw new InvalidOperationException("The verified Library point is no longer under the cursor in the foreground shell.");
        foreach (int key in new[] { 0x10, 0x11, 0x12, 0x5b, 0x5c })
            if (GetAsyncKeyState(key) < 0) throw new InvalidOperationException("Unexpected held key on the isolated desktop.");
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

    public static void DragAcrossOwnedHome(IntPtr shell, int pid, int nx, int ny, int ax, int ay, Action inspect)
    {
        if (!OwnsLibraryPoint(shell,pid,nx,ny) || !OwnsLibraryPoint(shell,pid,ax,ay) ||
            !HomeProofCursorEquals(nx,ny) || GetAsyncKeyState(1)<0 ||
            Title(shell)!="Viora · 原生预览") throw new InvalidOperationException("Drag must begin on the owned idle test shell.");
        int bytes=Marshal.SizeOf(typeof(Input));
        if(IntPtr.Size!=8 || bytes!=40) throw new InvalidOperationException("Unexpected input ABI.");
        foreach (int k in new[]{2,4,5,6,0x10,0x11,0x12,0x5b,0x5c})
            if(GetAsyncKeyState(k)<0) throw new InvalidOperationException("Other buttons held.");
        if(SendInput(1,new[]{new Input{Data=new InputData{Mouse=new MouseData{Flags=2}}}},bytes)!=1)
            throw new InvalidOperationException("Owned test press failed.");
        try {
            System.Threading.Thread.Sleep(90);
            if(GetAsyncKeyState(1)>=0 || !OwnsLibraryPoint(shell,pid,ax,ay) || !SetCursorPos(ax,ay))
                throw new InvalidOperationException("Cannot move held button on owned window.");
            System.Threading.Thread.Sleep(250);
            if(GetAsyncKeyState(1)>=0 || !HomeProofCursorEquals(ax,ay) || !OwnsLibraryPoint(shell,pid,ax,ay))
                throw new InvalidOperationException("Expected held mouse on target.");
            inspect();
        } finally {
            if(!OwnsLibraryPoint(shell,pid,nx,ny) || !SetCursorPos(nx,ny))
                throw new InvalidOperationException("Neutral point no longer owned.");
            if(SendInput(1,new[]{new Input{Data=new InputData{Mouse=new MouseData{Flags=4}}}},bytes)!=1)
                throw new InvalidOperationException("Failed to release test drag.");
        }
    }

    public static void HoverBehindOwnedPlayer(IntPtr shell, IntPtr player, int pid, int x, int y)
    {
        var point=new Point {X=x,Y=y};
        if(!Owns(shell,pid)||!Owns(player,pid)||shell==player||
          GetForegroundWindow()!=player || !InputDesktopReady() || GetAncestor(WindowFromPoint(point),2)!=shell ||
          Title(player)!="Viora · 本地播放预览"|| Title(shell)!="Viora · 原生预览"||HomeProofCursorEquals(x,y))
            throw new InvalidOperationException("Expected an exposed point on this Home and its foreground player.");
        foreach(int key in new[]{1,2,4,5,6,0x10,0x11,0x12,0x5b,0x5c})if(GetAsyncKeyState(key)<0)
            throw new InvalidOperationException("Unexpected held input.");
        int left=GetSystemMetrics(76),top=GetSystemMetrics(77),width=GetSystemMetrics(78),height=GetSystemMetrics(79);
        if(width<=0||height<=0||x<left||x>=left+width||y<top||y>=top+height)throw new InvalidOperationException("Outside desktop");
        var m=new MouseData {X=(int)(((long)(x-left)*65536+32768)/width),Y=(int)(((long)(y-top)*65536+32768)/height),Flags=0x8000|0x4000|0x2000|1};
        int bytes=Marshal.SizeOf(typeof(Input));
        if(IntPtr.Size!=8||bytes!=40||SendInput(1,new[]{new Input{Data=new InputData{Mouse=m}}},bytes)!=1)throw new InvalidOperationException("No input inserted");
    }
    public static void HomeProofArrow(IntPtr window, int pid, byte key)
    {
        if (key != 0x25 && key != 0x27 && key != 0x28) throw new ArgumentOutOfRangeException("key");
        if (key == 0x28 && (!OwnsLibraryKeyboard(window,pid) || Title(window)!="Viora · 原生预览"))
            throw new InvalidOperationException("Expected owned Home for downward shelf navigation.");
        SendKey(window, pid, IntPtr.Zero, key);
    }

    public static bool HomeProofCursorEquals(int x, int y)
    {
        Point point;
        return GetCursorPos(out point) && point.X == x && point.Y == y;
    }

    public static void HomeProofMove(IntPtr window, int pid, int x, int y)
    {
        if (!OwnsLibraryPoint(window, pid, x, y) || HomeProofCursorEquals(x, y))
            throw new InvalidOperationException("The exact movement needs a distinct, owned foreground point.");
        foreach (int key in new[] { 1, 2, 4, 0x10, 0x11, 0x12, 0x5b, 0x5c })
            if (GetAsyncKeyState(key) < 0)
                throw new InvalidOperationException("Unexpected held input on hosted desktop.");
        int left = GetSystemMetrics(76), top = GetSystemMetrics(77);
        int width = GetSystemMetrics(78), height = GetSystemMetrics(79);
        if (width <= 0 || height <= 0 || x < left || x >= (long)left + width ||
            y < top || y >= (long)top + height)
            throw new InvalidOperationException("Verified point lies outside virtual screen.");
        var mouse = new MouseData
        {
            X = (int)((((long)x - left) * 65536 + 32768) / width),
            Y = (int)((((long)y - top) * 65536 + 32768) / height),
            Flags = 0x8000 | 0x4000 | 0x2000 | 1, // absolute | virtual desktop | no coalescing | MOVE; no button.
        };
        int bytes = Marshal.SizeOf(typeof(Input));
        if (IntPtr.Size != 8 || bytes != 40 || !OwnsLibraryPoint(window, pid, x, y) ||
            SendInput(1, new[] { new Input { Data = new InputData { Mouse = mouse } } }, bytes) != 1)
            throw new InvalidOperationException("Owned mouse move did not insert exactly one input.");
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

    internal enum ColorRead { Full, Unowned, NotForeground, ClientRect, TooSmall, NoDc, PointMap, ForeignPoint, PixelRead, Count }
    internal enum ColorBin { Blue, Green, Red, Black, Mixed, Count }

    // One accumulator for the first strict Library B wait. No native handles,
    // coordinates or pixel values leave a sample. No logging on success.
    public sealed class ColorFailureProbe
    {
        private const int PollLimit = 128;
        private const int TimeLimitMs = 12000;
        private readonly Stopwatch age = Stopwatch.StartNew();
        private readonly int[] reads = new int[(int)ColorRead.Count];
        private readonly int[] frames = new int[(int)ColorBin.Count];
        private int polls;
        private long first = -1, last = -1, firstFull = -1, firstGreen = -1, firstRed = -1;
        private bool capped;

        internal void Record(ColorRead read, ColorBin frame)
        {
            RecordAt(age.ElapsedMilliseconds, read, frame);
        }

        internal void RecordAt(long elapsedMs, ColorRead read, ColorBin frame)
        {
            if (polls >= PollLimit || elapsedMs > TimeLimitMs) { capped = true; return; }
            last = Math.Max(last, Math.Max(0, elapsedMs));
            if (polls++ == 0) first = last;
            reads[(int)read]++;
            if (read != ColorRead.Full) return;
            if (firstFull < 0) firstFull = last;
            if (frame == ColorBin.Green && firstGreen < 0) firstGreen = last;
            if (frame == ColorBin.Red && firstRed < 0) firstRed = last;
            frames[(int)frame]++;
        }

        private static string Counts(int[] bins)
        {
            return string.Join(",", Array.ConvertAll(bins, n => n.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        }

        public string Summary()
        {
            return string.Format(System.Globalization.CultureInfo.InvariantCulture,
                "polls={0} firstMs={1} lastMs={2} firstFullMs={3} firstGreenMs={4} firstRedMs={5} capped={6} " +
                "reads[full,unowned,foreground,client,small,dc,map,point,pixel]={7} frames[b,g,r,black,mixed]={8}",
                polls, first, last, firstFull, firstGreen, firstRed, capped ? 1 : 0, Counts(reads), Counts(frames));
        }
    }

    internal static bool MatchesFixturePixel(char wanted, uint red, uint green, uint blue)
    {
        return (wanted == 'B' && red < 45 && green < 50 && blue > 175) ||
               (wanted == 'G' && red < 45 && green > 160 && blue < 70) ||
               (wanted == 'R' && red > 175 && green < 80 && blue < 60);
    }

    internal struct FrameColorVotes
    {
        private int blue, green, red, black;

        public void Add(uint r, uint g, uint b)
        {
            if (MatchesFixturePixel('B', r, g, b)) blue++;
            else if (MatchesFixturePixel('G', r, g, b)) green++;
            else if (MatchesFixturePixel('R', r, g, b)) red++;
            else if (r < 24 && g < 24 && b < 24) black++;
        }

        public ColorBin Classify()
        {
            if (blue >= 8) return ColorBin.Blue;
            if (green >= 8) return ColorBin.Green;
            if (red >= 8) return ColorBin.Red;
            if (black >= 8) return ColorBin.Black;
            return ColorBin.Mixed;
        }
    }

    private static bool ColorUnreadable(ColorFailureProbe probe, ColorRead reason)
    {
        if (probe != null) probe.Record(reason, ColorBin.Mixed);
        return false;
    }

    // Nine scalar pixels, no screenshots. Each position must belong to hwnd.
    public static bool Color(IntPtr hwnd, int pid, char wanted) { return Color(hwnd, pid, wanted, null); }

    public static bool Color(IntPtr hwnd, int pid, char wanted, ColorFailureProbe probe)
    {
        Rect rect;
        if (!Owns(hwnd, pid)) return ColorUnreadable(probe, ColorRead.Unowned);
        if (GetForegroundWindow() != hwnd) return ColorUnreadable(probe, ColorRead.NotForeground);
        if (!GetClientRect(hwnd, out rect)) return ColorUnreadable(probe, ColorRead.ClientRect);
        if (rect.Right - rect.Left < 320 || rect.Bottom - rect.Top < 240) return ColorUnreadable(probe, ColorRead.TooSmall);
        IntPtr dc = GetDC(IntPtr.Zero);
        if (dc == IntPtr.Zero) return ColorUnreadable(probe, ColorRead.NoDc);
        try
        {
            int hits = 0;
            var votes = new FrameColorVotes();
            foreach (int x in new[] { 38, 50, 62 })
            foreach (int y in new[] { 38, 50, 62 })
            {
                var point = new Point { X = (rect.Right - rect.Left) * x / 100, Y = (rect.Bottom - rect.Top) * y / 100 };
                if (!ClientToScreen(hwnd, ref point)) return ColorUnreadable(probe, ColorRead.PointMap);
                if (GetAncestor(WindowFromPoint(point), 2) != hwnd) return ColorUnreadable(probe, ColorRead.ForeignPoint);
                uint c = GetPixel(dc, point.X, point.Y);
                if (c == uint.MaxValue) return ColorUnreadable(probe, ColorRead.PixelRead);
                uint red = c & 255, green = (c >> 8) & 255, blue = (c >> 16) & 255;
                if (MatchesFixturePixel(wanted, red, green, blue)) hits++;
                if (probe != null) votes.Add(red, green, blue);
            }
            if (probe != null) probe.Record(ColorRead.Full, votes.Classify());
            return hits >= 8;
        }
        finally { ReleaseDC(IntPtr.Zero, dc); }
    }
}
