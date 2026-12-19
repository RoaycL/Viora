#if DEBUG
using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Media.Core;
using Windows.Media.Playback;
using Windows.System;

namespace Viora.WinUI;

public partial class App
{
    private async void RunSeekCycleSmoke()
    {
        ShellWindow? shell = null;
        try
        {
            RateSmokeInput.RequireHostedProcess();
            if (Environment.GetEnvironmentVariable("GITHUB_REF") != "refs/heads/native/windows-settings-seek-cycle-restack-ci")
                throw new InvalidOperationException("Seek cycle test requires its owned hosted Windows branch.");
            string work = Path.Combine(Path.GetFullPath(Environment.GetEnvironmentVariable("RUNNER_TEMP")!), "viora-seek-cycle-proof");
            int width = Environment.GetEnvironmentVariable("VIORA_SEEK_CYCLE_WIDTH") switch
                { "1600" => 1600, "960" => 960, _ => throw new InvalidOperationException("Unknown owned viewport.") };
            int height = width == 1600 ? 900 : 540;
            string phase = Environment.GetEnvironmentVariable("VIORA_SEEK_CYCLE_PHASE") ?? "";
            if (phase is not ("cycle" or "reopen")) throw new InvalidOperationException("Unknown owned test phase.");
            var profile = new DirectoryInfo(Path.Combine(work, $"profile-{width}"));
            if (!profile.Exists || (profile.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new InvalidOperationException("No regular owned profile for the fixture.");
            string path = Path.Combine(profile.FullName, "seek-step-v1");
            byte[]? bytes = null;
            if (phase == "cycle")
            {
                if (File.Exists(path)) throw new InvalidOperationException("The cycle phase did not use an empty profile.");
                var sample = new FileInfo(Path.Combine(work, "seek-cycle.mp4"));
                if (sample.Length is < 10_000 or > 400_000 || (sample.Attributes & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidDataException("Invalid owned test clip.");
                bytes = await File.ReadAllBytesAsync(sample.FullName);
                string digest = File.ReadAllText(Path.Combine(work, "clip.sha256")).Trim();
                if (digest != Convert.ToHexStringLower(SHA256.HashData(bytes)))
                    throw new InvalidDataException("Unexpected generated video.");
            }
            var preference = new SeekPreference(path);
            shell = new ShellWindow(preference, new ProviderDraftStore(Path.Combine(profile.FullName, "drafts")));
            _window = shell;
            shell.Activate();
            TraceSeekCycle($"size begin {width}x{height}, phase={phase}, pid={Environment.ProcessId}");
            await CheckOwnedSeekShell(shell, width, height, bytes);
            if (preference.Read() != (5, true) || !File.Exists(path))
                throw new InvalidOperationException("The real selected state is not the persisted native five seconds.");
            Console.WriteLine($"VIORA_REAL_SEEK_CYCLE {width}x{height} {phase}=passed pid={Environment.ProcessId}");
            Console.Out.Flush();
            TraceSeekCycle($"phase complete {width}x{height} {phase}, before owned idle shell close");
        }
        catch (Exception error)
        {
            TraceSeekCycle($"managed failure {error}");
            Console.Error.WriteLine(error);
            Environment.ExitCode = 1;
        }
        finally
        {
            try { shell?.Close(); }
            finally { Exit(); }
        }
    }

    internal static void TraceSeekCycle(string line) =>
        File.AppendAllText(Path.Combine(Environment.GetEnvironmentVariable("RUNNER_TEMP")!, "viora-seek-cycle-proof", "cycle.trace.txt"),
            $"{DateTime.UtcNow:HH:mm:ss.fff} {line}{Environment.NewLine}");

    private static async Task CheckOwnedSeekShell(ShellWindow shell, int width, int height, byte[]? bytes)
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
                    await shell.CheckSeekCycleAsync(hwnd, bytes);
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
        var timer = Stopwatch.StartNew();
        while (!predicate())
        {
            if (timer.Elapsed > TimeSpan.FromSeconds(8)) throw new TimeoutException($"Seek cycle: {stage}.");
            await Task.Delay(25);
        }
    }

    internal async Task CheckSeekCycleAsync(IntPtr hwnd, byte[]? bytes)
    {
        Invoke(_nav.Single(x => x.Page == ShellPage.Settings).Button);
        await WaitSeekCycle(() => _seekCycle?.Button.IsLoaded == true, "real cycle button loaded");
        var row = _seekCycle!;
        var button = row.Button;
        await WaitSeekCycle(() => button.ActualWidth > 0 && button.ActualHeight > 0 && row.Help.ActualHeight > 0,
            "visible current value and next-action help");
        int Next(int value) => value switch { 5 => 10, 10 => 15, 15 => 30, 30 => 5, _ => -1 };
        bool Shows(int value)
        {
            string name = $"快进 / 快退步长：{value} 秒";
            return ReferenceEquals(_seekCycle, row) && button.IsEnabled && row.Title.Text == name &&
                AutomationProperties.GetName(button) == name &&
                AutomationProperties.GetAutomationId(button) == "VioraSettingsSeekStep" &&
                AutomationProperties.GetItemStatus(button) == $"当前 {value} 秒" &&
                row.Help.Text.Contains($"切换至 {Next(value)} 秒；下次打开视频时生效。", StringComparison.Ordinal) &&
                AutomationProperties.GetHelpText(button) == row.Help.Text &&
                _seekStepMs == value * 1000L && _seekPreference.Read() == (value, true);
        }

        async Task Foreground()
        {
            Activate();
            RateSmokeInput.BringSeekTestWindowForward(hwnd);
            await WaitSeekCycle(() => RateSmokeInput.OwnsForeground(hwnd), "owned Settings focus");
        }

        await Foreground();
        var settings = _settings ?? throw new InvalidOperationException("No mounted Settings page.");
        if (settings.Section.Children.OfType<Button>().Count(x =>
            AutomationProperties.GetAutomationId(x) == "VioraSettingsSeekStep") != 1 ||
            settings.Rows.Count != 1 || _subtitles.Count != 5)
            throw new InvalidOperationException("Settings did not expose exactly one seek action and the same subtitle row.");
        if (bytes is null)
        {
            if (!Shows(5)) throw new InvalidOperationException("Closed and reopened shell did not read the saved 5-second step.");
            return;
        }
        if (!Shows(10)) throw new InvalidOperationException("Unexpected initial native preference.");
        App.TraceSeekCycle("real row, next hint and initial persisted/default 10 verified");

        var currentSubtitle = _subtitles[(int)_subtitleChoice].Button;
        if (!currentSubtitle.Focus(FocusState.Keyboard)) throw new InvalidOperationException("Could not focus existing subtitle.");
        RateSmokeInput.PressSeekTestKey(hwnd, VirtualKey.Down);
        await WaitSeekCycle(() => ReferenceEquals(FocusManager.GetFocusedElement(_root.XamlRoot), button), "Down reaches the one seek button");
        RateSmokeInput.PressSeekTestKey(hwnd, VirtualKey.Up);
        await WaitSeekCycle(() => ReferenceEquals(FocusManager.GetFocusedElement(_root.XamlRoot), currentSubtitle), "Up returns to the same subtitle");

        App.TraceSeekCycle("subtitle Down and seek Up exact focus");
        var player = CreatePlayerWindow();
        try
        {
            await player.OpenSeekCycleProofAsync(bytes);
            await player.AssertSeekDeltaAsync(10, VirtualKey.Right);
            async Task Cycle(int value)
            {
                await Foreground();
                if (!button.Focus(FocusState.Keyboard)) throw new InvalidOperationException("Cycle lost keyboard focus.");
                await WaitSeekCycle(() => ReferenceEquals(FocusManager.GetFocusedElement(_root.XamlRoot), button), "exact cycle focus");
                RateSmokeInput.PressSeekTestKey(hwnd, VirtualKey.Enter);
                await WaitSeekCycle(() => Shows(value) && !_writingPreference, $"wrote and reread {value} seconds");
                if (!ReferenceEquals(FocusManager.GetFocusedElement(_root.XamlRoot), button))
                    throw new InvalidOperationException("Saving stepped away from the one focused control.");
                App.TraceSeekCycle($"cycle action persisted {value}, exact focus");
            }
            await Cycle(15);
            await Cycle(30);
            await player.AssertSeekDeltaAsync(10, VirtualKey.Right); // Same open media stays at 10.
            await player.OpenSeekCycleProofAsync(bytes);
            await player.AssertSeekDeltaAsync(30, VirtualKey.L); // New source sees 30.
            await player.AssertSeekDeltaAsync(60, VirtualKey.Right, VirtualKey.Shift);
            await player.AssertSeekDeltaAsync(0, VirtualKey.Right, VirtualKey.Control);
            foreach (int value in new[] { 5, 10, 15, 30, 5 })
            {
                await Cycle(value);
                await player.OpenSeekCycleProofAsync(bytes);
                await player.AssertSeekDeltaAsync(value == 15 ? -value : value, value == 15 ? VirtualKey.J : VirtualKey.Right);
            }
            if (_subtitleChoice != SubtitleChoice.Auto)
                throw new InvalidOperationException("Seeking changed unrelated subtitle settings.");
            await player.CloseSeekProofWithEscapeAsync();
        }
        finally
        {
            App.TraceSeekCycle("closing test player HWND");
            player.Close();
            App.TraceSeekCycle("test player HWND closed");
        }
    }
}

public sealed partial class PlayerWindow
{
    internal async Task OpenSeekCycleProofAsync(byte[] bytes)
    {
        Activate();
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        RateSmokeInput.BringSeekTestWindowForward(hwnd);
        await ShellWindow.WaitSeekCycle(() => Content is FrameworkElement { IsLoaded: true } && RateSmokeInput.OwnsForeground(hwnd), "owned player window");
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

    internal async Task CloseSeekProofWithEscapeAsync()
    {
        IntPtr hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        if (!RateSmokeInput.OwnsForeground(hwnd)) throw new InvalidOperationException("Not the owned player on video close.");
        App.TraceSeekCycle("sending real Escape to close the current video");
        RateSmokeInput.PressSeekTestKey(hwnd, VirtualKey.Escape);
        await ShellWindow.WaitSeekCycle(() => _player is null && _localRateOwner is null &&
            Status.Text.StartsWith("已关闭。", StringComparison.Ordinal) && OpenButton.IsEnabled,
            "real Escape closes the video but leaves the player window ready");
        await Task.Delay(160);
        App.TraceSeekCycle("current video retired before closing idle player");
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
