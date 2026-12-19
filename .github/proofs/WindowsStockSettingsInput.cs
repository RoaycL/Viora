using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;

public static class WindowsStockSettingsInput
{
    [StructLayout(LayoutKind.Sequential)]
    private struct Keyboard
    {
        public ushort Virtual, Scan;
        public uint Flags, Time;
        public UIntPtr Extra;
    }
    [StructLayout(LayoutKind.Explicit, Size=40)]
    private struct Input
    {
        [FieldOffset(0)] public uint Type;
        [FieldOffset(8)] public Keyboard Key;
    }
    [DllImport("user32", SetLastError=true)] private static extern uint SendInput(uint count, Input[] events, int size);
    [DllImport("user32")] private static extern short GetAsyncKeyState(int key);
    private static bool Shell(IntPtr hwnd, int pid)
    {
        return WindowsReleaseDesktop.Title(hwnd) == "Viora · 原生预览" &&
               WindowsReleaseDesktop.OwnsLibraryKeyboard(hwnd,pid);
    }
    private static bool Picker(IntPtr dlg, IntPtr owner, int pid)
    {
        string title = WindowsReleaseDesktop.Title(dlg);
        return WindowsReleaseDesktop.Title(owner) == "Viora · 原生预览" &&
               (title == "Open" || title == "Open a file" || title == "Select a file") &&
               WindowsReleaseDesktop.PickerTarget(dlg,pid,owner);
    }
    public static void Key(IntPtr hwnd, int pid, string key)
    {
        ushort v, modifier=0;
        switch (key)
        {
            case "Tab": v=0x09; break;
            case "Enter": v=0x0d; break;
            case "Esc": v=0x1b; break;
            case "Backspace": v=0x08; break;
            case "SelectAll": v=0x41; modifier=0x11; break;
            default: throw new ArgumentOutOfRangeException("key");
        }
        Send(() => Shell(hwnd,pid), v, 0, modifier);
    }
    public static void Committed(IntPtr hwnd, int pid, string text)
    {
        switch (text)
        {
            case "导航": case "SUBTITLE": case "快进 秒": case "在线字幕": case "TMDB": case "导入":
                break;
            default: throw new ArgumentOutOfRangeException("text");
        }
        foreach (char ch in text) Send(() => Shell(hwnd,pid), 0, ch, 0);
    }
    public static void CancelPicker(IntPtr dlg, IntPtr owner, int pid)
    {
        Send(() => Picker(dlg,owner,pid), 0x1b, 0, 0);
    }
    private static Input Event(ushort key, ushort scan, uint flags)
    {
        return new Input { Type=1, Key=new Keyboard { Virtual=key, Scan=scan, Flags=flags } };
    }
    private static void Send(Func<bool> owned, ushort v, ushort scan, ushort modifier)
    {
        if (IntPtr.Size != 8 || Marshal.SizeOf(typeof(Input)) != 40 || !owned())
            throw new InvalidOperationException("No input to an unverified owned foreground.");
        foreach (int k in new[] { 0x10,0x11,0x12,0x5b,0x5c })
            if (GetAsyncKeyState(k)<0) throw new InvalidOperationException("Existing held modifier.");
        if (v!=0 && GetAsyncKeyState(v)<0) throw new InvalidOperationException("Existing held test key.");
        uint m=scan == 0 ? 0u : 4u; // KEYEVENTF_UNICODE: committed text, not physical IME.
        var seq=modifier==0 ? new[] { Event(v,scan,m), Event(v,scan,m|2u) } :
            new[] { Event(modifier,0,0), Event(v,0,0), Event(v,0,2), Event(modifier,0,2) };
        uint sent=SendInput((uint)seq.Length,seq,40);
        if (sent==seq.Length) return;
        if (sent>0 && owned())
        {
            if (modifier!=0)
                SendInput(sent==2?2u:1u, sent==2?new[] {seq[2],seq[3]}:new[] {seq[3]},40);
            else SendInput(1,new[] {seq[1]},40);
        }
        throw new InvalidOperationException("Incomplete guarded native input.");
    }
}

public sealed class SettingsPreferenceRootObserver : IDisposable
{
    private readonly FileSystemWatcher watcher;
    private readonly string exactRoot;
    private int changed, fault;
    public SettingsPreferenceRootObserver(string parent)
    {
        exactRoot=Path.Combine(Path.GetFullPath(parent),"Viora.NativePreview");
        watcher=new FileSystemWatcher(parent) { IncludeSubdirectories=true,
            NotifyFilter=NotifyFilters.FileName|NotifyFilters.DirectoryName|NotifyFilters.LastWrite|NotifyFilters.Size };
        watcher.Created+=OnChange;
        watcher.Changed+=OnChange;
        watcher.Deleted+=OnChange;
        watcher.Renamed+=OnRename;
        watcher.Error+=OnError;
        watcher.EnableRaisingEvents=true;
    }
    private void OnError(object sender, ErrorEventArgs args) { Interlocked.Increment(ref fault); }
    private bool Related(string full)
    {
        if (!full.StartsWith(exactRoot+Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) return false;
        string name=Path.GetFileName(full);
        return name.StartsWith("seek-step-v1",StringComparison.OrdinalIgnoreCase) ||
            name.StartsWith("subtitle-v1",StringComparison.OrdinalIgnoreCase) ||
            name.StartsWith("compact-navigation-v1",StringComparison.OrdinalIgnoreCase);
    }
    private void OnChange(object sender, FileSystemEventArgs args)
    { if (Related(args.FullPath)) Interlocked.Increment(ref changed); }
    private void OnRename(object sender, RenamedEventArgs args)
    { if (Related(args.FullPath) || Related(args.OldFullPath)) Interlocked.Increment(ref changed); }
    public void AssertUnwritten()
    {
        if (Volatile.Read(ref changed)!=0 || Volatile.Read(ref fault)!=0)
            throw new InvalidOperationException("Unexpected preference write or unavailable native observation.");
        foreach (string name in new[] {"seek-step-v1","subtitle-v1","compact-navigation-v1"})
        {
            string full=Path.Combine(exactRoot,name);
            if (File.Exists(full) || Directory.Exists(full))
                throw new InvalidOperationException("Expected the three owned preview preference files to stay absent.");
        }
    }
    public void Dispose() { watcher.Dispose(); }
}