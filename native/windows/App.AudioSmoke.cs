#if DEBUG
using System;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Media.Core;
using Windows.Media.Playback;

namespace Viora.WinUI;

public partial class App
{
    private async void RunAudioSmoke()
    {
        PlayerWindow? window = null;
        try
        {
            using var resource = typeof(App).Assembly.GetManifestResourceStream("Viora.Debug.AudioSwitch.b64")
                ?? throw new InvalidDataException("Missing synthetic dual-audio video.");
            using var reader = new StreamReader(resource);
            var bytes = Convert.FromBase64String(reader.ReadToEnd());
            if (bytes.Length != 54_477 || Convert.ToHexStringLower(SHA256.HashData(bytes)) !=
                "93ff293a2eaf059a96b4a1a8b620440165ba764ef898469360244476e5186a42")
                throw new InvalidDataException("Wrong dual-audio fixture.");

            var choice = SubtitleChoice.Auto;
            window = new PlayerWindow(() => 10_000, getSubtitleChoice: () => choice);
            _window = window;
            window.Activate();
            var initial = await window.VerifyAudioAsync(bytes, choice);
            // A different caption default must neither change nor inherit an audio choice.
            choice = SubtitleChoice.Off;
            if (await window.VerifyAudioAsync(bytes, choice) != initial)
                throw new InvalidOperationException("Another source inherited manual audio.");
            choice = SubtitleChoice.Auto;
            if (await window.VerifyAudioAsync(bytes, choice) != initial)
                throw new InvalidOperationException("Auto reopen lost the platform default.");
            Console.WriteLine("VIORA_WINUI_AUDIO: native audio track changed and fresh source restored default.");
        }
        catch (Exception e)
        {
            Console.Error.WriteLine($"VIORA_WINUI_AUDIO failed: {e}");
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
    internal async Task<(int, string)> VerifyAudioAsync(byte[] bytes, SubtitleChoice choice)
    {
        var budget = Stopwatch.StartNew();
        async Task WaitFor(string stage, Func<bool> ready, Func<string>? diagnostics = null)
        {
            while (!ready())
            {
                if (budget.Elapsed > TimeSpan.FromSeconds(10))
                    throw new TimeoutException($"Audio {choice}: {stage}. {diagnostics?.Invoke() ?? Status.Text}");
                await Task.Delay(30);
            }
        }

        await WaitFor("player window", () => AppWindow.IsVisible && Content.XamlRoot is { IsHostVisible: true });
        using var stream = new MemoryStream(bytes, writable: false).AsRandomAccessStream();
        try
        {
            Start(() => MediaSource.CreateFromStream(stream, "video/mp4"), null, 0, localSubtitles: true);
            var player = _player!;
            player.IsMuted = true;
            player.IsLoopingEnabled = true;
            var session = player.PlaybackSession;
            var tracks = ((MediaPlaybackItem)player.Source).AudioTracks;
            await WaitFor("playing both-track fixture", () => _progress is { Started: true } &&
                session.PlaybackState == MediaPlaybackState.Playing && tracks.Count == 2 && tracks.SelectedIndex >= 0);
            if ((_subtitleDefaults == null) != (choice == SubtitleChoice.Auto))
                throw new InvalidOperationException("Wrong caption policy for audio smoke.");
            string Language(int index) => tracks[index].Language.Split('-', '_')[0].ToLowerInvariant() switch
            {
                "en" or "eng" => "en",
                "ja" or "jpn" => "ja",
                _ => throw new InvalidDataException($"Unexpected fixture audio language: {tracks[index].Language}."),
            };
            int initial = tracks.SelectedIndex;
            string language = Language(initial), alternate = Language(1 - initial);
            if (language == alternate) throw new InvalidDataException("Indistinguishable fixture tracks.");

            // Keep this Debug-only window's real transport visible while invoking it. In
            // normal mode the other play button lives under a collapsed template border.
            var transport = Video.TransportControls;
            bool autoHide = transport.ShowAndHideAutomatically;
            transport.ShowAndHideAutomatically = false;
            try
            {
                transport.Show();
                var commands = player.CommandManager;
                await InvokeTransportAsync(pause: true);
                await InvokeTransportAsync(pause: false);

                async Task InvokeTransportAsync(bool pause)
                {
                    string action = pause ? "pause" : "play";
                    var behavior = pause ? commands.PauseBehavior : commands.PlayBehavior;
                    var before = pause ? MediaPlaybackState.Playing : MediaPlaybackState.Paused;
                    var after = pause ? MediaPlaybackState.Paused : MediaPlaybackState.Playing;
                    AppBarButton? button = null;
                    int clicks = 0, receipts = 0;
                    string Snapshot() =>
                        $"state={session.PlaybackState}, positionMs={(long)session.Position.TotalMilliseconds}, " +
                        $"canPause={session.CanPause}, commands={commands.IsEnabled}/{behavior.IsEnabled}, " +
                        $"button={button?.Name ?? "none"}, clicks={clicks}, commandsReceived={Volatile.Read(ref receipts)}";
                    await WaitFor($"transport ready to {action}", () =>
                        session.PlaybackState == before && commands.IsEnabled && behavior.IsEnabled &&
                        (!pause || (session.CanPause && session.Position.TotalMilliseconds >= 150)) &&
                        (button = PlayButton(transport)) is not null, Snapshot);

                    var active = button!;
                    if (!active.Focus(FocusState.Keyboard) ||
                        !ReferenceEquals(FocusManager.GetFocusedElement(Video.XamlRoot), active) ||
                        HandleAudioKey(false, false) ||
                        FrameworkElementAutomationPeer.CreatePeerForElement(active)?.GetPattern(PatternInterface.Invoke)
                            is not IInvokeProvider invoke)
                        throw new InvalidOperationException($"Transport {action} lost focus or activation. {Snapshot()}");

                    void Clicked(object sender, RoutedEventArgs args) => clicks++;
                    void Paused(MediaPlaybackCommandManager sender, MediaPlaybackCommandManagerPauseReceivedEventArgs args) =>
                        Interlocked.Increment(ref receipts);
                    void Played(MediaPlaybackCommandManager sender, MediaPlaybackCommandManagerPlayReceivedEventArgs args) =>
                        Interlocked.Increment(ref receipts);
                    active.Click += Clicked;
                    if (pause) commands.PauseReceived += Paused;
                    else commands.PlayReceived += Played;
                    try
                    {
                        // One real UIA invocation. Never retry or drive MediaPlayer directly.
                        invoke.Invoke();
                        await WaitFor($"transport {action}", () => session.PlaybackState == after, Snapshot);
                    }
                    finally
                    {
                        active.Click -= Clicked;
                        if (pause) commands.PauseReceived -= Paused;
                        else commands.PlayReceived -= Played;
                    }
                }
            }
            finally { transport.ShowAndHideAutomatically = autoHide; }

            // Drive the same handler as PreviewKeyDown; this is not physical key injection.
            if (!Video.Focus(FocusState.Keyboard) || !ReferenceEquals(FocusManager.GetFocusedElement(Video.XamlRoot), Video) ||
                HandleAudioKey(false, true) || !HandleAudioKey(true, false) || tracks.SelectedIndex != initial)
                throw new InvalidOperationException("Surface focus, modified key or repeat handling failed.");
            var changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            void OnChanged(ISingleSelectMediaTrackList sender, object args) => changed.TrySetResult();
            tracks.SelectedIndexChanged += OnChanged;
            try
            {
                if (!HandleAudioKey(false, false))
                    throw new InvalidOperationException("Focused local video ignored audio shortcut.");
                await WaitFor("native audio change", () => changed.Task.IsCompleted && tracks.SelectedIndex == 1 - initial);
                var position = session.Position;
                await WaitFor("playback after change", () => session.PlaybackState == MediaPlaybackState.Playing &&
                    session.Position > position + TimeSpan.FromMilliseconds(100));
                if (Language(tracks.SelectedIndex) != alternate || !HandleAudioKey(true, false) ||
                    tracks.SelectedIndex != 1 - initial)
                    throw new InvalidOperationException("Audio switch did not persist through playback or repeat.");
                Console.WriteLine($"VIORA_WINUI_TRACK: {choice} {initial}:{language} -> {tracks.SelectedIndex}:{alternate}.");
                return (initial, language);
            }
            finally { tracks.SelectedIndexChanged -= OnChanged; }
        }
        finally { Stop(); }
    }

    private static AppBarButton? PlayButton(DependencyObject parent)
    {
        if (parent is UIElement element &&
            (element.Visibility != Visibility.Visible || element.Opacity <= 0 || !element.IsHitTestVisible))
            return null;
        if (parent is AppBarButton { Name: "PlayPauseButton" or "PlayPauseButtonOnLeft",
            IsLoaded: true, IsEnabled: true, ActualWidth: > 0, ActualHeight: > 0 } button &&
            FrameworkElementAutomationPeer.CreatePeerForElement(button) is { } peer && !peer.IsOffscreen())
            return button;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
            if (PlayButton(VisualTreeHelper.GetChild(parent, i)) is { } found) return found;
        return null;
    }
}
#endif
