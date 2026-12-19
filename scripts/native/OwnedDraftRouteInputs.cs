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
    }

    [DllImport("user32.dll", SetLastError=true)] private static extern uint SendInput(uint n, Input[] inputs, int size);
    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int key);

    private static void Require(IntPtr hwnd, int pid, bool checkIdle=true)
    {
        if (IntPtr.Size != 8 || Environment.GetEnvironmentVariable("GITHUB_ACTIONS") != "true" ||
            Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT") != "github-hosted" ||
            Environment.GetEnvironmentVariable("RUNNER_OS") != "Windows" ||
            Environment.GetEnvironmentVariable("GITHUB_REPOSITORY") != "RoaycL/Viora" ||
            Environment.GetEnvironmentVariable("GITHUB_REF") != "refs/heads/native/review-winui-home-draft-modified-stale-8a9" ||
            Environment.GetEnvironmentVariable("GITHUB_EVENT_NAME") != "push" ||
            Environment.GetEnvironmentVariable("GITHUB_JOB") != "draft-route" ||
            !WindowsReleaseDesktop.OwnsLibraryKeyboard(hwnd, pid))
            throw new InvalidOperationException("Only the exact runner and owned foreground shell may receive input.");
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
