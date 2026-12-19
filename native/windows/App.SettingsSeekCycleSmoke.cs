#if DEBUG
using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Input;
using Windows.Media.Core;
using Windows.Media.Playback;
using Windows.System;

namespace Viora.WinUI;
public partial class App
{
    private async void RunSeekCycleSmoke()
    {
        ShellWindow? shell = null;
        DirectoryInfo? profile = null;
        try
        {
            RateSmokeInput.RequireHostedProcess();
            if (Environment.GetEnvironmentVariable("GITHUB_REF") != "refs/heads/native/windows-settings-seek-close-owned-focus-ci")
                throw new InvalidOperationException("Only the exact hosted close comparison branch may execute.");
            string work = Path.Combine(Environment.GetEnvironmentVariable("RUNNER_TEMP")!, "viora-seek-cycle-proof");
            var bytes = File.ReadAllBytes(Path.Combine(work, "seek-cycle.mp4"));
            if (Convert.ToHexStringLower(SHA256.HashData(bytes)) != File.ReadAllText(Path.Combine(work, "clip.sha256")).Trim())
                throw new InvalidDataException("The measured source was not the owned synthetic clip.");
            profile = Directory.CreateTempSubdirectory("viora-owned-close-proof-");
            var pref = new SeekPreference(Path.Combine(profile.FullName, "seek-step-v1"));
            pref.Write(5);
            shell = new ShellWindow(pref, new ProviderDraftStore(Path.Combine(profile.FullName, "drafts")));
            _window = shell;
            shell.Activate();
            await CheckOwnedSeekShell(shell, 1600, 900, bytes);
            if (pref.Read() != (5, true)) throw new InvalidOperationException("Window close altered the Settings value.");
            TraceSeekCycle("Alt+F4 retired the active player, restored shell focus and preserved the existing seek step");
            Console.WriteLine("viora_winui_ordinary_active_player_alt_f4=passed");
        }
        catch (Exception error)
        {
            TraceSeekCycle(error.ToString());
            Console.Error.WriteLine(error);
            Environment.ExitCode = 1;
        }
        finally
        {
            try { shell?.Close(); }
            finally { profile?.Delete(true); Exit(); }
        }
    }

    internal static void TraceSeekCycle(string line) =>
        File.AppendAllText(Path.Combine(Environment.GetEnvironmentVariable("RUNNER_TEMP")!, "viora-seek-cycle-proof", "cycle.trace.txt"),
            $"{DateTime.UtcNow:HH:mm:ss.fff} {line}{Environment.NewLine}");

    private static async Task CheckOwnedSeekShell(ShellWindow shell, int width, int height, byte[] bytes)
    {
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(shell);
        if (!SeekCycleProbeAllowFixtureBounds(hwnd, SeekCycleProbeFixtureBounds, 1, 0))
            throw new InvalidOperationException("Cannot prepare wide owned Settings HWND.");
        try
        {
            await ShellWindow.WaitSeekCycle(() => shell.Content is FrameworkElement { IsLoaded: true } && RateSmokeInput.OwnsForeground(hwnd), "visible Settings shell");
            double dpi = shell.Content.XamlRoot.RasterizationScale;
            if (dpi != 1) throw new InvalidOperationException("Expected the exact 96 DPI desktop.");
            int w = width, h = height;
            for (int attempt = 0; attempt < 5; attempt++)
            {
                var outer = shell.AppWindow.Size;
                var client = shell.AppWindow.ClientSize;
                if (!SeekCycleProbeResizeOwnedWindow(hwnd, IntPtr.Zero, 0, 0,
                    w + outer.Width - client.Width, h + outer.Height - client.Height, 0x0016))
                    throw new InvalidOperationException("Unable to size the owned Settings HWND.");
                await Task.Delay(160);
                var current = shell.Content.XamlRoot.Size;
                if (Math.Abs(current.Width - width) < .1 && Math.Abs(current.Height - height) < .1)
                {
                    TraceSeekCycle($"exact viewport {width}x{height} reopen={bytes is null}");
                    TraceSeekCycle($"owned shell viewport confirmed {width}x{height}");
                    await shell.CheckOrdinaryPlayerClose(bytes);
                    return;
                }
                w += (int)Math.Round(width - current.Width);
                h += (int)Math.Round(height - current.Height);
            }
            throw new InvalidOperationException($"Settings viewport never became exact {width}x{height} ({shell.Content.XamlRoot.Size}).");
        }
        finally { SeekCycleProbeRemoveFixtureBounds(hwnd, SeekCycleProbeFixtureBounds, 1); }
    }

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate IntPtr SeekCycleProbeNativeSubclass(IntPtr hwnd, uint message, UIntPtr wparam, IntPtr lparam,
        nuint id, nuint state);

    private static readonly SeekCycleProbeNativeSubclass SeekCycleProbeFixtureBounds = KeepSeekCycleProbeWindowLargeEnough;

    [StructLayout(LayoutKind.Sequential)]
    private struct SeekCycleProbePoint { internal int X, Y; }
    [StructLayout(LayoutKind.Sequential)]
    private struct SeekCycleProbeMinMax
    {
        internal SeekCycleProbePoint Reserved, MaxSize, MaxPosition, MinTrackSize, MaxTrackSize;
    }

    private static IntPtr KeepSeekCycleProbeWindowLargeEnough(IntPtr hwnd, uint message, UIntPtr wparam, IntPtr lparam,
        nuint id, nuint state)
    {
        var result = SeekCycleProbeDefaultProc(hwnd, message, wparam, lparam);
        if (message == 0x0024 && lparam != IntPtr.Zero) // WM_GETMINMAXINFO
        {
            var limits = Marshal.PtrToStructure<SeekCycleProbeMinMax>(lparam);
            limits.MaxTrackSize.X = Math.Max(limits.MaxTrackSize.X, 4096);
            limits.MaxTrackSize.Y = Math.Max(limits.MaxTrackSize.Y, 4096);
            Marshal.StructureToPtr(limits, lparam, false);
        }
        return result;
    }

    [DllImport("comctl32.dll", EntryPoint = "SetWindowSubclass", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SeekCycleProbeAllowFixtureBounds(IntPtr hwnd, SeekCycleProbeNativeSubclass callback, nuint id, nuint state);
    [DllImport("comctl32.dll", EntryPoint = "RemoveWindowSubclass", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SeekCycleProbeRemoveFixtureBounds(IntPtr hwnd, SeekCycleProbeNativeSubclass callback, nuint id);
    [DllImport("comctl32.dll", EntryPoint = "DefSubclassProc", ExactSpelling = true)]
    private static extern IntPtr SeekCycleProbeDefaultProc(IntPtr hwnd, uint message, UIntPtr wparam, IntPtr lparam);
    [DllImport("user32.dll", EntryPoint = "SetWindowPos", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SeekCycleProbeResizeOwnedWindow(IntPtr hwnd, IntPtr after, int x, int y, int cx, int cy, uint flags);

}

internal sealed partial class ShellWindow
{
    internal static async Task WaitSeekCycle(Func<bool> predicate, string stage)
    {
        var clock = Stopwatch.StartNew();
        while (!predicate())
        {
            if (clock.Elapsed > TimeSpan.FromSeconds(8)) throw new TimeoutException(stage);
            await Task.Delay(25);
        }
    }

    internal async Task CheckOrdinaryPlayerClose(byte[] bytes)
    {
        IntPtr self = WinRT.Interop.WindowNative.GetWindowHandle(this);
        await WaitSeekCycle(() => _root.IsLoaded && RateSmokeInput.OwnsForeground(self), "owned visible Settings shell");
        Invoke(_nav.Single(x => x.Page == ShellPage.Settings).Button);
        await WaitSeekCycle(() => _settings?.Panel.IsLoaded == true && _seekStepMs == 5000 &&
            _subtitles.Count == 5 && _subtitles[(int)_subtitleChoice].Button.IsLoaded,
            "actual Settings with preseeded 5 seconds");
        var subtitle = _subtitles[(int)_subtitleChoice].Button;
        if (!subtitle.Focus(FocusState.Keyboard)) throw new InvalidOperationException("Could not focus actual Settings subtitle.");
        await WaitSeekCycle(() => ReferenceEquals(FocusManager.GetFocusedElement(_root.XamlRoot), subtitle),
            "actual active settings control is focused");
        App.TraceSeekCycle("exact Settings focus established before native player activation");
        var player = CreatePlayerWindow();
        // Same ordinary local-source controller, input, current-source generation
        // count and seek in the two lanes; no private Window.Close in either.
        for (int i = 0; i < 7; i++)
        {
            await player.OpenSeekCycleProofAsync(bytes);
            await player.AssertSeekDeltaAsync(5, VirtualKey.Right);
        }
        IntPtr window = WinRT.Interop.WindowNative.GetWindowHandle(player);
        var observedClosed = new TaskCompletionSource();
        player.Closed += (_, _) => observedClosed.TrySetResult();
        App.TraceSeekCycle("sending real Alt+F4 with the active same-source sample still loaded");
        RateSmokeInput.PressSeekTestKey(window, VirtualKey.F4, VirtualKey.Menu);
        await WaitSeekCycle(() => observedClosed.Task.IsCompletedSuccessfully && _playerWindow is null &&
            RateSmokeInput.OwnsForeground(self), "ordinary window close did not restore the Settings shell");
        await Task.Delay(200);
    }
}

public sealed partial class PlayerWindow
{
    internal async Task OpenSeekCycleProofAsync(byte[] bytes)
    {
        Activate();
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        RateSmokeInput.BringSeekTestWindowForward(hwnd);
        await ShellWindow.WaitSeekCycle(() =>
        {
            if (Content is not FrameworkElement { IsLoaded: true }) return false;
            if (RateSmokeInput.OwnsForeground(hwnd)) return true;
            Activate();
            RateSmokeInput.BringSeekTestWindowForward(hwnd);
            return false;
        }, "owned player window");
        App.TraceSeekCycle("starting real synthetic source");
        Start(() => MediaSource.CreateFromStream(new MemoryStream(bytes, writable: false).AsRandomAccessStream(), "video/mp4"),
            bookmark: null, startMs: 0, localSubtitles: true);
        App.TraceSeekCycle("native source started");
        var player = _player ?? throw new InvalidOperationException("Native sample player not created.");
        player.IsMuted = true;
        var session = player.PlaybackSession;
        await ShellWindow.WaitSeekCycle(() => _progress is { Started: true } && session.CanSeek && session.CanPause &&
            session.NaturalDuration.TotalSeconds is > 179 and < 181 &&
            session.Position.TotalMilliseconds > 150, "real native sample decoding and seekability");
        player.Pause();
        await ShellWindow.WaitSeekCycle(() => session.PlaybackState == MediaPlaybackState.Paused, "real sample paused");
        App.TraceSeekCycle("real native session playing, seekable, duration confirmed, deliberately paused for exact readback");
    }

    internal async Task AssertSeekDeltaAsync(int seconds, VirtualKey key, VirtualKey? modifier = null)
    {
        Activate();
        IntPtr hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        RateSmokeInput.BringSeekTestWindowForward(hwnd);
        if (!Video.Focus(FocusState.Keyboard)) throw new InvalidOperationException("Could not focus the video.");
        await ShellWindow.WaitSeekCycle(() => RateSmokeInput.OwnsForeground(hwnd) &&
            ReferenceEquals(FocusManager.GetFocusedElement(Video.XamlRoot), Video), "real video keyboard focus");
        var session = _player!.PlaybackSession;
        await ShellWindow.WaitSeekCycle(() => !_seeking, "previous native seek settled");
        session.Position = TimeSpan.FromSeconds(50);
        await ShellWindow.WaitSeekCycle(() => Math.Abs(session.Position.TotalMilliseconds - 50_000) < 160,
            "owned 50-second anchor");
        double before = session.Position.TotalMilliseconds;
        App.TraceSeekCycle($"{key}/{modifier} send, from={before:F0}, expected delta={seconds}");
        RateSmokeInput.PressSeekTestKey(hwnd, key, modifier);
        if (seconds != 0)
        {
            await ShellWindow.WaitSeekCycle(() => SeekPreview.Visibility == Visibility.Visible,
                $"{key} presented native seek preview");
            await ShellWindow.WaitSeekCycle(() => SeekPreview.Visibility == Visibility.Collapsed &&
                Math.Abs(session.Position.TotalMilliseconds - before - seconds * 1000) < 310,
                $"{key} applied {seconds} s to the live media session from {before:F0}");
        }
        else
        {
            await Task.Delay(950);
            if (Math.Abs(session.Position.TotalMilliseconds - before) > 220 || SeekPreview.Visibility == Visibility.Visible)
                throw new InvalidOperationException("Ctrl+Right leaked into real media seeking.");
        }
        if (session.PlaybackState != MediaPlaybackState.Paused)
            throw new InvalidOperationException("Testing a configured seek changed pause state.");
        App.TraceSeekCycle($"{key}/{modifier} live WinRT delta={(session.Position.TotalMilliseconds - before):F0}, configured expectation={seconds}");
    }
}
#endif
