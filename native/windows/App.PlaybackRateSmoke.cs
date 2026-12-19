#if DEBUG
using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Media.Core;
using Windows.Media.Playback;
using Windows.System;

namespace Viora.WinUI;

public partial class App
{
    private async void RunPlaybackRateSmoke()
    {
        PlayerWindow? window = null;
        try
        {
            RateSmokeInput.RequireHostedProcess();
            // Reuse a hash-pinned embedded synthetic H.264/AAC sample; no paths,
            // profile, bookmark, StorageFile picker or server are consulted.
            using var resource = typeof(App).Assembly.GetManifestResourceStream("Viora.Debug.AudioSwitch.b64")
                ?? throw new InvalidDataException("Missing synthetic local rate sample.");
            using var reader = new StreamReader(resource);
            var bytes = Convert.FromBase64String(reader.ReadToEnd());
            if (bytes.Length != 54_477 || Convert.ToHexStringLower(SHA256.HashData(bytes)) !=
                "93ff293a2eaf059a96b4a1a8b620440165ba764ef898469360244476e5186a42")
                throw new InvalidDataException("Wrong synthetic local rate sample.");
            window = new PlayerWindow(static () => 10_000) { Title = "Viora · 合成倍速验收" };
            _window = window;
            window.Activate();
            await window.VerifyPlaybackRateKeysAsync(bytes);
            Console.WriteLine("viora_winui_debug_local_rate_routed=passed");
        }
        catch (Exception error)
        {
            Console.Error.WriteLine($"Rate UI proof failed: {error}");
            Environment.ExitCode = 1;
        }
        finally
        {
            try { window?.Close(); }
            finally { Exit(); }
        }
    }
}

public sealed partial class PlayerWindow
{
    internal async Task VerifyPlaybackRateKeysAsync(byte[] bytes)
    {
        RateSmokeInput.RequireHostedProcess();
        var budget = Stopwatch.StartNew();
        var handle = WinRT.Interop.WindowNative.GetWindowHandle(this);
        async Task Wait(string stage, Func<bool> done)
        {
            while (!done())
            {
                if (_closed || budget.Elapsed > TimeSpan.FromSeconds(30))
                    throw new TimeoutException($"Native rate proof: {stage}.");
                await Task.Delay(30);
            }
        }

        MediaPlayer Open(Windows.Storage.Streams.IRandomAccessStream stream)
        {
            Start(() => MediaSource.CreateFromStream(stream, "video/mp4"), null, 0, localSubtitles: true);
            var opened = _player ?? throw new InvalidOperationException("Local sample did not create a native player.");
            opened.IsMuted = true;
            opened.IsLoopingEnabled = true;
            return opened;
        }
        static bool Rate(double value, double target) => Math.Abs(value - target) <= 0.001;
        bool SurfaceOwnsFocus() => AppWindow.IsVisible && Video is { ActualHeight: > 0, ActualWidth: > 0 } &&
            Video.XamlRoot is { IsHostVisible: true } root && ReferenceEquals(FocusManager.GetFocusedElement(root), Video) &&
            VisualTreeHelper.GetOpenPopupsForXamlRoot(root).Count == 0;

        // Attach the observer to the actual video route with handledEventsToo.
        // The Debug test never invokes the rate handler or assigns PlaybackRate.
        async Task Key(VirtualKey key, string stage, Func<bool> after)
        {
            if (!SurfaceOwnsFocus() || !RateSmokeInput.OwnsForeground(handle))
                throw new InvalidOperationException($"No owned focused picture for {stage}.");
            int routed = 0;
            bool handled = false;
            var observer = new KeyEventHandler((_, args) =>
            {
                if (args.Key != key || args.KeyStatus.WasKeyDown) return;
                routed++;
                handled = args.Handled;
            });
            Video.AddHandler(UIElement.PreviewKeyDownEvent, observer, true);
            try
            {
                RateSmokeInput.Press(handle, key);
                await Wait(stage, () => routed > 0 && after());
                if (routed != 1 || !handled)
                    throw new InvalidOperationException($"Expected exactly one handled PreviewKeyDown for {stage} (got {routed}).");
            }
            finally { Video.RemoveHandler(UIElement.PreviewKeyDownEvent, observer); }
        }

        using var firstStream = new MemoryStream(bytes, writable: false).AsRandomAccessStream();
        using var secondStream = new MemoryStream(bytes, writable: false).AsRandomAccessStream();
        try
        {
            await Wait("visible owned foreground window", () => AppWindow.IsVisible && RateSmokeInput.OwnsForeground(handle));
            var player = Open(firstStream);
            var session = player.PlaybackSession;
            await Wait("actual local video playing", () => _progress is { Started: true } &&
                session.PlaybackState == MediaPlaybackState.Playing && session.CanPause && session.Position.TotalMilliseconds > 150);
            var firstGeneration = _progress!;
            if (!Rate(session.PlaybackRate, 1) || !session.IsSupportedPlaybackRateRange(1.25, 1.25))
                throw new InvalidOperationException("The synthetic native session did not negotiate the required 1x/1.25x rates.");
            if (!Video.Focus(FocusState.Keyboard)) throw new InvalidOperationException("Could not focus the video surface.");
            await Wait("picture keyboard focus", SurfaceOwnsFocus);

            int changed = 0;
            void OnRateChanged(MediaPlaybackSession _, object __) => Interlocked.Increment(ref changed);
            session.PlaybackRateChanged += OnRateChanged;
            try
            {
                await Key(VirtualKey.K, "routed K pauses", () => session.PlaybackState == MediaPlaybackState.Paused);
                var pausedAt = session.Position;
                int before = Volatile.Read(ref changed);
                await Key((VirtualKey)0xDD, "routed ] sets 1.25x while paused", () =>
                    Volatile.Read(ref changed) > before && Rate(session.PlaybackRate, 1.25) && Status.Text == "倍速 1.25x");
                await Task.Delay(250);
                if (session.PlaybackState != MediaPlaybackState.Paused ||
                    Math.Abs((session.Position - pausedAt).TotalMilliseconds) > 80)
                    throw new InvalidOperationException("Changing playback rate did not preserve pause and position.");

                await Key(VirtualKey.K, "routed K deliberately resumes", () => session.PlaybackState == MediaPlaybackState.Playing);
                await Wait("playhead advances at the negotiated session setting", () =>
                    session.PlaybackState == MediaPlaybackState.Playing && Rate(session.PlaybackRate, 1.25) &&
                    Math.Abs((session.Position - pausedAt).TotalMilliseconds) > 120);
                before = Volatile.Read(ref changed);
                await Key((VirtualKey)0xDC, "routed backslash resets 1x", () =>
                    Volatile.Read(ref changed) > before && Rate(session.PlaybackRate, 1) && Status.Text == "倍速 1x");

                // Leave the first source nondefault: next open cannot pass by
                // merely inheriting the already reset value.
                before = Volatile.Read(ref changed);
                await Key((VirtualKey)0xDD, "routed ] sets first source nondefault again", () =>
                    Volatile.Read(ref changed) > before && Rate(session.PlaybackRate, 1.25));
            }
            finally { session.PlaybackRateChanged -= OnRateChanged; }

            var reopened = Open(secondStream); // Real Start disposes the old generation.
            var fresh = reopened.PlaybackSession;
            await Wait("fresh local source starts at 1x", () => !ReferenceEquals(reopened, player) &&
                firstGeneration.Closed && _progress is { Started: true } && !ReferenceEquals(_progress, firstGeneration) &&
                fresh.PlaybackState == MediaPlaybackState.Playing && Rate(fresh.PlaybackRate, 1));
        }
        finally { Stop(); }
    }
}

internal static class RateSmokeInput
{
    internal static void RequireHostedProcess()
    {
        if (!OperatingSystem.IsWindows() || IntPtr.Size != 8 || !Environment.UserInteractive ||
            Environment.GetEnvironmentVariable("GITHUB_ACTIONS") != "true" ||
            Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT") != "github-hosted" ||
            Environment.GetEnvironmentVariable("RUNNER_OS") != "Windows" ||
            Environment.GetEnvironmentVariable("GITHUB_REPOSITORY") != "RoaycL/Viora" ||
            Process.GetCurrentProcess().SessionId == 0)
            throw new InvalidOperationException("Rate input proof requires an interactive Windows GitHub-hosted Viora runner.");
    }

    internal static bool OwnsForeground(IntPtr window)
    {
        if (window == IntPtr.Zero || GetForegroundWindow() != window || !IsWindowVisible(window) ||
            GetWindowThreadProcessId(window, out uint pid) == 0 || pid != (uint)Environment.ProcessId)
            return false;
        IntPtr input = OpenInputDesktop(0, false, 1); // DESKTOP_READOBJECTS; never switch desktops.
        if (input == IntPtr.Zero) return false;
        try
        {
            var name = new System.Text.StringBuilder(64);
            return GetUserObjectInformation(input, 2, name, 128, out _) && name.ToString() == "Default";
        }
        finally { _ = CloseDesktop(input); }
    }

    internal static void Press(IntPtr window, VirtualKey key)
    {
        int vk = (int)key;
        uint expected = vk switch { 0x4B => 'K', 0xDD => ']', 0xDC => '\\',
            _ => throw new ArgumentOutOfRangeException(nameof(key)) };
        RequireHostedProcess();
        uint thread = GetWindowThreadProcessId(window, out uint pid);
        var layout = GetKeyboardLayout(thread);
        if (thread == 0 || pid != (uint)Environment.ProcessId || (layout.ToInt64() & 0xffff) != 0x0409 ||
            MapVirtualKeyEx((uint)vk, 2, layout) != expected || !OwnsForeground(window))
            throw new InvalidOperationException("No verified owned foreground window with the expected US key mapping.");
        foreach (int code in new[] { vk, 0x10, 0x11, 0x12, 0x5B, 0x5C })
            if (GetAsyncKeyState(code) < 0) throw new InvalidOperationException("Unexpected pre-existing down key.");
        var input = new[] { new Input { Type = 1, Key = (ushort)vk },
            new Input { Type = 1, Key = (ushort)vk, KeyFlags = 2 } };
        if (!OwnsForeground(window)) throw new InvalidOperationException("The target lost foreground before input.");
        int size = Marshal.SizeOf<Input>();
        uint sent = SendInput(2, input, size);
        if (sent == 1 && OwnsForeground(window))
            _ = SendInput(1, [input[1]], size); // release only; never retry the action key.
        if (sent != 2) throw new InvalidOperationException("The owned keyboard press was not fully delivered.");
    }

    internal static void BringSeekTestWindowForward(IntPtr window)
    {
        RequireHostedProcess();
        if (window == IntPtr.Zero || GetWindowThreadProcessId(window, out uint pid) == 0 ||
            pid != (uint)Environment.ProcessId || !IsWindowVisible(window))
            throw new InvalidOperationException("Only the visible owned test HWND can take focus.");
        _ = SetForegroundWindow(window);
    }

    internal static void PressSeekTestKey(IntPtr window, VirtualKey key, VirtualKey? modifier = null)
    {
        RequireHostedProcess();
        if (key is not (VirtualKey.Enter or VirtualKey.Left or VirtualKey.Right or VirtualKey.Up or VirtualKey.Down or VirtualKey.J or VirtualKey.L or VirtualKey.F4)
            || modifier is not (null or VirtualKey.Shift or VirtualKey.Control or VirtualKey.Menu) ||
            (modifier.HasValue && key is not (VirtualKey.Left or VirtualKey.Right) &&
                !(key == VirtualKey.F4 && modifier == VirtualKey.Menu)) || !OwnsForeground(window))
            throw new InvalidOperationException("Unexpected synthetic seek test key or foreground HWND.");
        int vk = (int)key;
        uint thread = GetWindowThreadProcessId(window, out _);
        IntPtr layout = GetKeyboardLayout(thread);
        if ((layout.ToInt64() & 0xffff) != 0x0409 || key is (VirtualKey.J or VirtualKey.L) &&
            MapVirtualKeyEx((uint)vk, 2, layout) != (uint)vk)
            throw new InvalidOperationException("Expected an owned US keyboard layout.");
        foreach (int inputKey in new[] { vk, 0x10, 0x11, 0x12, 0x5B, 0x5C })
            if (GetAsyncKeyState(inputKey) < 0) throw new InvalidOperationException("A test modifier was already pressed.");
        var list = new System.Collections.Generic.List<Input>(4);
        void Add(VirtualKey code, bool up = false)
        {
            uint flags = code is (VirtualKey.Left or VirtualKey.Right or VirtualKey.Up or VirtualKey.Down) ? 1u : 0u;
            list.Add(new Input { Type = 1, Key = (ushort)code, KeyFlags = flags | (up ? 2u : 0u) });
        }
        if (modifier is VirtualKey mod) Add(mod);
        Add(key);
        Add(key, up: true);
        if (modifier is VirtualKey release) Add(release, up: true);
        if (!OwnsForeground(window)) throw new InvalidOperationException("Owned test lost foreground.");
        int size = Marshal.SizeOf<Input>();
        uint sent = SendInput((uint)list.Count, list.ToArray(), size);
        if (sent != list.Count)
        {
            if (sent > 0 && OwnsForeground(window))
            {
                var remainingUps = list.GetRange((int)sent, list.Count - (int)sent).FindAll(x => (x.KeyFlags & 2) != 0);
                if (remainingUps.Count > 0) _ = SendInput((uint)remainingUps.Count, remainingUps.ToArray(), size);
            }
            throw new InvalidOperationException("Incomplete owned synthetic key press.");
        }
    }

    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr window);

    // 64-bit INPUT: 4-byte tag, pointer-aligned union (32 bytes). KEYBDINPUT
    // fields at offsets 0/2/4 within the union; time/extra-info remain zero.
    [StructLayout(LayoutKind.Explicit, Size = 40)]
    private struct Input
    {
        [FieldOffset(0)] internal uint Type;
        [FieldOffset(8)] internal ushort Key;
        [FieldOffset(12)] internal uint KeyFlags;
    }

    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr window);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out uint pid);
    [DllImport("user32.dll")] private static extern IntPtr GetKeyboardLayout(uint thread);
    [DllImport("user32.dll", EntryPoint = "MapVirtualKeyExW")] private static extern uint MapVirtualKeyEx(uint code, uint mode, IntPtr layout);
    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int virtualKey);
    [DllImport("user32.dll", SetLastError = true)] private static extern uint SendInput(uint count, Input[] input, int size);
    [DllImport("user32.dll")] private static extern IntPtr OpenInputDesktop(uint flags, bool inherit, uint access);
    [DllImport("user32.dll")] private static extern bool CloseDesktop(IntPtr desktop);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool GetUserObjectInformation(
        IntPtr obj, int index, System.Text.StringBuilder name, int length, out int needed);
}
#endif
