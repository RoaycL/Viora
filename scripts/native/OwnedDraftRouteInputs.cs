using System;
using System.Runtime.InteropServices;

public static class OwnedDraftRouteInputs
{
    [StructLayout(LayoutKind.Explicit, Size=40)]
    private struct Input
    {
        [FieldOffset(0)] internal uint Type;
        [FieldOffset(8)] internal ushort VK;
        [FieldOffset(10)] internal ushort Scan;
        [FieldOffset(12)] internal uint Flags;
        [FieldOffset(20)] internal uint MouseFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct GuiInfo
    {
        internal int Size;
        internal uint Flags;
        internal IntPtr Active, Focus, Capture, MenuOwner, MoveSize, Caret;
        internal int Left, Top, Right, Bottom;
    }

    [DllImport("user32.dll", SetLastError=true)] private static extern uint SendInput(uint n, Input[] inputs, int size);
    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int key);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint id);
    [DllImport("user32.dll")] private static extern bool GetGUIThreadInfo(uint thread, ref GuiInfo info);

    public static bool SystemMenu(IntPtr hwnd, int pid)
    {
        uint owner;
        uint thread=GetWindowThreadProcessId(hwnd,out owner);
        var info=new GuiInfo { Size=Marshal.SizeOf(typeof(GuiInfo)) };
        return thread!=0 && owner==pid && GetGUIThreadInfo(thread,ref info) &&
            (info.Flags & 8)!=0 && info.MenuOwner==hwnd;
    }

    private static void RequireScene(IntPtr hwnd, int pid, bool allowMenu=false)
    {
        if (IntPtr.Size != 8 || Environment.GetEnvironmentVariable("GITHUB_ACTIONS") != "true" ||
            Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT") != "github-hosted" ||
            Environment.GetEnvironmentVariable("RUNNER_OS") != "Windows" ||
            Environment.GetEnvironmentVariable("GITHUB_REPOSITORY") != "RoaycL/Viora" ||
            Environment.GetEnvironmentVariable("GITHUB_REF") != "refs/heads/native/review-winui-home-draft-alt-menu-ab-8a9" ||
            Environment.GetEnvironmentVariable("GITHUB_EVENT_NAME") != "push" ||
            Environment.GetEnvironmentVariable("GITHUB_JOB") != "draft-route" ||
            (!WindowsReleaseDesktop.OwnsLibraryKeyboard(hwnd, pid) &&
             !(allowMenu && WindowsReleaseDesktop.GetForegroundWindow()==hwnd && SystemMenu(hwnd,pid))))
            throw new InvalidOperationException("Only the exact runner and owned foreground shell may receive input.");
    }

    private static void Require(IntPtr hwnd, int pid, bool checkIdle=true)
    {
        RequireScene(hwnd,pid);
        foreach (int key in new[] { 1, 0x10, 0x11, 0x12, 0x5b, 0x5c, 9, 13, 27 })
            if (GetAsyncKeyState(key) < 0 && !(key == 13 && !checkIdle))
                throw new InvalidOperationException("Unrelated desktop input held.");
    }

    private static Input Key(ushort key, bool up)
    {
        return new Input { Type=1, VK=key, Flags=(up ? 2u : 0u) };
    }

    private static void Send(IntPtr hwnd, int pid, Input[] items, Input[] reset)
    {
        Require(hwnd, pid);
        int size=Marshal.SizeOf(typeof(Input));
        if (size!=40) throw new InvalidOperationException("Unexpected Win64 input layout.");
        uint count=SendInput((uint)items.Length, items, size);
        if (count==(uint)items.Length) return;
        if (count!=0 && WindowsReleaseDesktop.OwnsLibraryKeyboard(hwnd,pid))
            SendInput((uint)reset.Length, reset, size);
        throw new InvalidOperationException("Owned input delivery was incomplete.");
    }

    public static void EnterDown(IntPtr hwnd, int pid, bool repeat)
    {
        Require(hwnd, pid, !repeat);
        if ((GetAsyncKeyState(13) < 0) != repeat)
            throw new InvalidOperationException("Unexpected owned Enter state.");
        if (SendInput(1, new[] { Key(13,false) },40) != 1)
            throw new InvalidOperationException("Owned Enter down was not delivered.");
    }

    public static void EnterRelease(IntPtr hwnd, int pid)
    {
        Require(hwnd,pid,false);
        if (GetAsyncKeyState(13) >= 0 || SendInput(1, new[] { Key(13,true) },40) != 1)
            throw new InvalidOperationException("Owned Enter release was not delivered.");
    }

    public static void Chord(IntPtr hwnd, int pid, ushort key, bool down)
    {
        if (key!=13 && key!=16 && key!=17 && key!=18 && key!=27 && key!=32)
            throw new InvalidOperationException("Unexpected test chord key.");
        RequireScene(hwnd,pid,allowMenu:true);
        if ((GetAsyncKeyState(key)<0)==down)
            throw new InvalidOperationException("Test tried to duplicate a chord edge or release an idle key.");
        if(SendInput(1,new[] { Key(key,!down) },40)!=1)
            throw new InvalidOperationException("Owned chord edge was not delivered.");
    }

    public static void LeftEdge(IntPtr hwnd, int pid, int x, int y, bool down)
    {
        RequireScene(hwnd,pid);
        if (!WindowsReleaseDesktop.OwnsLibraryPoint(hwnd,pid,x,y) || (GetAsyncKeyState(1)<0)==down)
            throw new InvalidOperationException("Pointer edge is not an owned test point/edge.");
        if(SendInput(1,new[] { new Input { MouseFlags=down?2u:4u } },40)!=1)
            throw new InvalidOperationException("Owned pointer edge was not delivered.");
    }

    public static void EscapeMenu(IntPtr hwnd, int pid)
    {
        RequireScene(hwnd,pid,allowMenu:true);
        if (!SystemMenu(hwnd,pid) || WindowsReleaseDesktop.GetForegroundWindow()!=hwnd ||
            GetAsyncKeyState(27)<0 || GetAsyncKeyState(18)<0 || GetAsyncKeyState(32)<0)
            throw new InvalidOperationException("One Escape is only allowed after the verified owned menu chord is fully released.");
        if (SendInput(2,new[] { Key(27,false), Key(27,true) },40)!=2)
            throw new InvalidOperationException("Owned menu Escape was not fully delivered.");
    }

    public static void Escape(IntPtr hwnd, int pid)
    {
        Send(hwnd,pid,new[] { Key(27,false), Key(27,true) },new[] { Key(27,true) });
    }

    public static void ReverseTab(IntPtr hwnd, int pid)
    {
        Send(hwnd,pid,new[] { Key(16,false), Key(9,false), Key(9,true), Key(16,true) },
            new[] { Key(9,true), Key(16,true) });
    }

    public static void TypeSyntheticLabel(IntPtr hwnd, int pid)
    {
        foreach (char ch in "VIORADEMO")
        {
            ushort vk=(ushort)ch;
            Send(hwnd,pid,new[] { Key(vk,false), Key(vk,true) },new[] { Key(vk,true) });
            System.Threading.Thread.Sleep(22);
        }
    }
}
