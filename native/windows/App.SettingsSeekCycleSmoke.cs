#if DEBUG
using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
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
            if (Environment.GetEnvironmentVariable("GITHUB_REF") != "refs/heads/native/windows-settings-seek-close-control-ci")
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
            await shell.CheckOrdinaryPlayerClose(bytes);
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
        await WaitSeekCycle(() => _settings is not null && _seekStepMs == 5000, "actual Settings with preseeded 5 seconds");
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
