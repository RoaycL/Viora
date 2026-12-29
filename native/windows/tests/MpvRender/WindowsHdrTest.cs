using System.ComponentModel;
using System.Runtime.InteropServices;
using Viora.WinUI.Mpv;
using Color = Viora.WinUI.Mpv.WindowsHdr.Color;
using Target = Viora.WinUI.Mpv.WindowsHdr.Target;

// No tests write display settings, even on a developer workstation with an HDR display.
internal static class WindowsHdrTest
{
    private static readonly Color Sdr = new(0x11, 0), Hdr = new(0x33, 2);

    private sealed class Display : WindowsHdr.IDisplay
    {
        internal readonly Dictionary<uint, Color> Screens = new() { [1] = Sdr, [2] = Sdr };
        internal readonly List<int> Writes = [];
        internal Action? OnEnable;
        internal bool DelayEnable;
        internal int TransientFailures;
        internal readonly TaskCompletionSource Restored = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Target? Find(nint hwnd) => hwnd == 0 ? null : new(1, 0, (uint)hwnd, $"display{hwnd}");
        public Color Read(Target target)
        {
            if (TransientFailures > 0) { TransientFailures--; throw new Win32Exception(1167); }
            return Screens[target.Id];
        }
        public void Set(Target target, bool modern, bool enabled)
        {
            if (modern != Screens[target.Id].Mode.HasValue) throw new InvalidOperationException("Incorrect DisplayConfig operation");
            Writes.Add(enabled ? (int)target.Id : -(int)target.Id);
            if (enabled) OnEnable?.Invoke();
            if (enabled && DelayEnable) return;
            Screens[target.Id] = modern ? (enabled ? Hdr : Sdr) : new Color(enabled ? 3u : 1u, null);
            if (!enabled) Restored.TrySetResult();
        }
    }

    [DllImport("user32.dll")] private static extern nint GetDesktopWindow();

    public static async Task Run()
    {
        static void Check(bool ok, string operation)
        {
            if (!ok) throw new InvalidOperationException($"Windows HDR: {operation}");
        }

        Check(Math.Abs(WindowsHdr.Hertz(60000, 1001) - 59.94006) < 0.00001 &&
              WindowsHdr.Hertz(1, 0) == 0 && WindowsHdr.Hertz(0, 0) == 0 &&
              WindowsHdr.Hertz(uint.MaxValue, 1) == 0, "invalid or fractional refresh rate");
        if (OperatingSystem.IsWindows())
            Console.WriteLine($"DisplayConfig desktop refresh rate: {WindowsHdr.RefreshRate(GetDesktopWindow()):F3} Hz");

        var display = new Display();
        using var first = new WindowsHdr(display);
        using var second = new WindowsHdr(display);
        foreach (var mode in new Color[] { new(0xC3, 1), new(0x19, 0), new(0x31, 0), new(7, null), new(9, null) })
        {
            display.Screens[1] = mode;
            Check(!await first.UpdateAsync(1, true), "WCG, policy restriction or user-enabled-but-inactive mistaken for HDR");
        }
        display.Screens[1] = Hdr;
        Check(await first.UpdateAsync(1, true), "unrecognized active HDR");
        await first.UpdateAsync(1, false);
        Check(display.Writes.Count == 0, "changed pre-existing display state");

        display.Screens[1] = Sdr;
        display.Screens[2] = new Color(1, null);
        var both = await Task.WhenAll(first.UpdateAsync(1, true), second.UpdateAsync(1, true));
        Check(both.All(on => on) && display.Writes.SequenceEqual([1]), "two players raced to enable the same display");
        Check(await first.UpdateAsync(2, true) && display.Writes.SequenceEqual([1, 2]), "premature restore while moving a window");
        await second.UpdateAsync(1, false);
        Check(!await first.UpdateAsync(0, true) && display.Writes.SequenceEqual([1, 2, -1, -2]), "incorrect restoration after moving or disconnecting");

        Check(await first.UpdateAsync(1, true), "unable to resume HDR");
        display.Screens[1] = Sdr; // manual change in Settings
        Check(!await first.UpdateAsync(1, true) && !await first.UpdateAsync(1, true) &&
              display.Writes.Count == 5, "overrode manual display change");
        await first.UpdateAsync(1, false);

        display.OnEnable = () => throw new Win32Exception(5);
        Check(!await first.UpdateAsync(1, true) && !await first.UpdateAsync(1, true) &&
              display.Writes.Count == 6, "failed activation caused retries");
        await first.UpdateAsync(1, false);

        var blocking = new Display { DelayEnable = true };
        using var page = new WindowsHdr(blocking);
        using var allow = new ManualResetEventSlim();
        var inside = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        blocking.OnEnable = () => { blocking.TransientFailures = 1; inside.SetResult(); allow.Wait(TimeSpan.FromSeconds(3)); };
        var opening = page.UpdateAsync(1, true);
        await inside.Task.WaitAsync(TimeSpan.FromSeconds(3));
        page.Dispose();
        allow.Set();
        Check(!await opening, "late activation survived shutdown");
        await blocking.Restored.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Check(blocking.Writes.SequenceEqual([1, -1]), "missing rollback after shutdown");
        Console.WriteLine("PASS HDR display ownership, monitor changes, WCG/SDR, manual override, denial and shutdown in flight");
    }
}
