#if DEBUG
using System;
using System.Linq;
using System.Runtime.InteropServices;
using Windows.Foundation;

namespace Viora.WinUI;

// Dedicated local sample on the hosted disposable desktop, never an unowned point.
internal static class SettingsSearchProofInput
{
    [StructLayout(LayoutKind.Sequential)]
    private struct XY { internal int X, Y; }
    [StructLayout(LayoutKind.Explicit, Size = 40)]
    private struct Input
    {
        [FieldOffset(0)] internal uint Type;
        [FieldOffset(8)] internal ushort Key;
        [FieldOffset(10)] internal ushort Scan;
        [FieldOffset(8)] internal int X;
        [FieldOffset(12)] internal int Y;
        [FieldOffset(12)] internal uint KeyFlags;
        [FieldOffset(20)] internal uint MouseFlags;
    }
    [DllImport("user32.dll", SetLastError = true)] private static extern bool ClientToScreen(IntPtr hwnd, ref XY position);
    [DllImport("user32.dll")] private static extern IntPtr WindowFromPoint(XY location);
    [DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr window, uint kind);
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out XY position);
    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int id);
    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int key);
    [DllImport("user32.dll", SetLastError = true)] private static extern uint SendInput(uint count, Input[] events, int size);

    private static bool OwnedPoint(IntPtr hwnd, XY point) => GetAncestor(WindowFromPoint(point), 2) == hwnd;

    private static void Before(IntPtr hwnd, bool checkPointer = false, bool held = false)
    {
        RateSmokeInput.RequireHostedProcess();
        if (!RateSmokeInput.OwnsForeground(hwnd) ||
            (checkPointer && (!GetCursorPos(out var p) || !OwnedPoint(hwnd, p))) ||
            (GetAsyncKeyState(1) < 0) != held ||
            new[] { 0x10, 0x11, 0x12, 0x5B, 0x5C }.Any(key => GetAsyncKeyState(key) < 0))
            throw new InvalidOperationException("Unexpected ownership or prior input on the scoped runner.");
    }

    internal static void Move(IntPtr hwnd, Point client, bool held)
    {
        Before(hwnd, held, held);
        var p = new XY { X = (int)Math.Round(client.X), Y = (int)Math.Round(client.Y) };
        if (!ClientToScreen(hwnd, ref p) || !OwnedPoint(hwnd, p))
            throw new InvalidOperationException("The intended synthetic point escaped the exact owned app.");
        int left = GetSystemMetrics(76), top = GetSystemMetrics(77),
            width = GetSystemMetrics(78), height = GetSystemMetrics(79);
        if (width <= 1 || height <= 1 || p.X < left || p.Y < top ||
            p.X >= left + width || p.Y >= top + height)
            throw new InvalidOperationException("Unexpected hosted monitor.");
        Send(new Input {
            X = (int)Math.Round((p.X - left + .5) * 65536 / width),
            Y = (int)Math.Round((p.Y - top + .5) * 65536 / height),
            MouseFlags = 0x0001 | 0x4000 | 0x8000 | 0x2000
        });
    }

    internal static void Down(IntPtr hwnd) { Before(hwnd, true); Send(new Input { MouseFlags = 2 }); }
    internal static void Up(IntPtr hwnd) { Before(hwnd, true, true); Send(new Input { MouseFlags = 4 }); }
    internal static void Click(IntPtr hwnd)
    {
        Before(hwnd, true);
        Pair(hwnd, new Input { MouseFlags = 2 }, new Input { MouseFlags = 4 });
    }
    internal static void Key(IntPtr hwnd, ushort key)
    {
        Before(hwnd);
        if (key is not (0x08 or 0x09 or 0x0d or 0x1b) || GetAsyncKeyState(key) < 0)
            throw new InvalidOperationException("Unexpected synthetic test key.");
        uint ext = key == 0x27 ? 1u : 0u;
        Pair(hwnd, new Input { Type = 1, Key = key, KeyFlags = ext },
            new Input { Type = 1, Key = key, KeyFlags = ext | 2 });
    }

    internal static void CommittedText(IntPtr hwnd, string text)
    {
        Before(hwnd);
        if (text.Length == 0 || text.Length > 35 || text.Any(char.IsControl))
            throw new InvalidOperationException("Unexpected committed synthetic text.");
        foreach (char ch in text)
            Pair(hwnd,
                new Input { Type = 1, Scan = ch, KeyFlags = 4 },
                new Input { Type = 1, Scan = ch, KeyFlags = 6 });
    }

    internal static void SelectAll(IntPtr hwnd)
    {
        Before(hwnd);
        if (GetAsyncKeyState(0x41) < 0) throw new InvalidOperationException("Existing key press.");
        var i = new[] {
            new Input { Type = 1, Key = 0x11 }, new Input { Type = 1, Key = 0x41 },
            new Input { Type = 1, Key = 0x41, KeyFlags = 2 }, new Input { Type = 1, Key = 0x11, KeyFlags = 2 },
        };
        Chord(hwnd,i);
    }

    internal static void RepeatEnter(IntPtr hwnd)
    {
        Before(hwnd);
        if (GetAsyncKeyState(0x0d) < 0) throw new InvalidOperationException("Existing Enter.");
        var input = new[] {
            new Input { Type = 1, Key = 0x0d }, new Input { Type = 1, Key = 0x0d },
            new Input { Type = 1, Key = 0x0d }, new Input { Type = 1, Key = 0x0d, KeyFlags = 2 },
        };
        int size = Marshal.SizeOf<Input>();
        uint sent = SendInput(4,input,size);
        if (sent != 4)
        {
            if (sent != 0 && RateSmokeInput.OwnsForeground(hwnd)) _ = SendInput(1,[input[3]],size);
            throw new InvalidOperationException("Could not complete the real repeat input.");
        }
    }

    private static void Chord(IntPtr hwnd, Input[] seq)
    {
        int size = Marshal.SizeOf<Input>();
        uint sent = SendInput(4,seq,size);
        if (sent != 4)
        {
            if (sent > 0 && RateSmokeInput.OwnsForeground(hwnd))
                _ = SendInput(sent == 2 ? 2u : 1u, sent == 2 ? [seq[2],seq[3]] : [seq[3]],size);
            throw new InvalidOperationException("Partial owned synthetic chord.");
        }
    }

    internal static void AltF4(IntPtr hwnd)
    {
        Before(hwnd);
        if (GetAsyncKeyState(0x73) < 0) throw new InvalidOperationException("Unexpected existing F4 press.");
        var seq = new[] {
            new Input { Type = 1, Key = 0x12 }, new Input { Type = 1, Key = 0x73 },
            new Input { Type = 1, Key = 0x73, KeyFlags = 2 }, new Input { Type = 1, Key = 0x12, KeyFlags = 2 },
        };
        int size = Marshal.SizeOf<Input>();
        uint sent = SendInput(4, seq, size);
        if (sent != 4)
        {
            if (sent > 0 && RateSmokeInput.OwnsForeground(hwnd))
                _ = SendInput(sent == 2 ? 2u : 1u, sent == 2 ? [seq[2], seq[3]] : [seq[3]], size);
            throw new InvalidOperationException("The owned Alt+F4 input was only partially delivered.");
        }
    }

    private static void Pair(IntPtr hwnd, Input down, Input up)
    {
        int size = Marshal.SizeOf<Input>();
        uint sent = SendInput(2, [down, up], size);
        if (sent == 1 && RateSmokeInput.OwnsForeground(hwnd)) _ = SendInput(1, [up], size);
        if (sent != 2) throw new InvalidOperationException("The guarded synthetic input was not fully delivered.");
    }
    private static void Send(Input evt)
    {
        if (SendInput(1, [evt], Marshal.SizeOf<Input>()) != 1)
            throw new InvalidOperationException("The guarded synthetic input was not delivered.");
    }
}
#endif
