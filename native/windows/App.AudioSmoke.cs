#if DEBUG
using System;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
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
        async Task WaitFor(string stage, Func<bool> ready)
        {
            while (!ready())
            {
                if (budget.Elapsed > TimeSpan.FromSeconds(10))
                    throw new TimeoutException($"Audio {choice}: {stage}. {Status.Text}");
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

            // Use the actual WinUI transport, not a substitute player command. A focused
            // transport button must keep its input even when the surface is a tab stop.
            Video.TransportControls.Show();
            await WaitFor("transport ready", () => PlayButton(Video.TransportControls) != null);
            var button = PlayButton(Video.TransportControls)!;
            if (!button.Focus(FocusState.Keyboard) || HandleAudioKey(false, false) ||
                FrameworkElementAutomationPeer.CreatePeerForElement(button)?.GetPattern(PatternInterface.Invoke)
                    is not IInvokeProvider invoke)
                throw new InvalidOperationException("Transport button lost its own focus or activation.");
            invoke.Invoke();
            await WaitFor("transport pause", () => session.PlaybackState == MediaPlaybackState.Paused);
            invoke.Invoke();
            await WaitFor("transport play", () => session.PlaybackState == MediaPlaybackState.Playing);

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
        if (parent is AppBarButton { Name: "PlayPauseButton" or "PlayPauseButtonOnLeft",
            IsLoaded: true, IsEnabled: true, Visibility: Visibility.Visible, ActualWidth: > 0 } button)
            return button;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
            if (PlayButton(VisualTreeHelper.GetChild(parent, i)) is { } found) return found;
        return null;
    }
}
#endif
