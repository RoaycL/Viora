#if DEBUG
using System;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Input;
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

            // Use the same overlay that a local Windows viewer actually sees.
            // The native system transport is now an opt-in menu, not the default.
            await InvokeOverlayAsync(pause: true);
            await InvokeOverlayAsync(pause: false);

            async Task InvokeOverlayAsync(bool pause)
            {
                string action = pause ? "pause" : "play";
                string name = pause ? "暂停" : "播放";
                var before = pause ? MediaPlaybackState.Playing : MediaPlaybackState.Paused;
                var after = pause ? MediaPlaybackState.Paused : MediaPlaybackState.Playing;
                int clicks = 0;
                string Snapshot() =>
                    $"state={session.PlaybackState}, positionMs={(long)session.Position.TotalMilliseconds}, " +
                    $"canPause={session.CanPause}, overlay={PlayerBottom.Visibility}, clicks={clicks}";
                ShowPlayerChrome();
                await WaitFor($"overlay ready to {action}", () =>
                    session.PlaybackState == before &&
                    (!pause || (session.CanPause && session.Position.TotalMilliseconds >= 150)) &&
                    PlayerBottom.Visibility == Visibility.Visible && OverlayPlay.IsLoaded && OverlayPlay.IsEnabled &&
                    OverlayPlay.ActualWidth > 0 && OverlayPlay.ActualHeight > 0 &&
                    Microsoft.UI.Xaml.Automation.AutomationProperties.GetName(OverlayPlay) == name, Snapshot);

                if (!OverlayPlay.Focus(FocusState.Keyboard) ||
                    !ReferenceEquals(FocusManager.GetFocusedElement(Video.XamlRoot), OverlayPlay) ||
                    HandleAudioKey(false, false) ||
                    FrameworkElementAutomationPeer.CreatePeerForElement(OverlayPlay) is not { } peer ||
                    peer.IsOffscreen() || peer.GetPattern(PatternInterface.Invoke) is not IInvokeProvider invoke)
                    throw new InvalidOperationException($"Overlay {action} lost focus or activation. {Snapshot()}");

                void Clicked(object sender, RoutedEventArgs args) => clicks++;
                OverlayPlay.Click += Clicked;
                try
                {
                    // Exactly one UIA activation, never drive MediaPlayer directly.
                    invoke.Invoke();
                    await WaitFor($"overlay {action}", () => clicks == 1 &&
                        ReferenceEquals(_player, player) && session.PlaybackState == after, Snapshot);
                }
                finally { OverlayPlay.Click -= Clicked; }
            }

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
                int beforeRepeat = tracks.SelectedIndex;
                bool repeatAccepted = HandleAudioKey(true, false);
                int afterRepeat = tracks.SelectedIndex;
                if (beforeRepeat != 1 - initial || afterRepeat != 1 - initial ||
                    Language(afterRepeat) != alternate || !repeatAccepted)
                {
                    string focus = FocusManager.GetFocusedElement(Video.XamlRoot) is FrameworkElement focused
                        ? (ReferenceEquals(focused, Video) ? "video" : ReferenceEquals(focused, OverlayPlay) ? "overlay-play" : "other")
                        : "none";
                    var popups = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetOpenPopupsForXamlRoot(Video.XamlRoot);
                    var popupTypes = new System.Collections.Generic.List<string>();
                    foreach (var popup in popups)
                        popupTypes.Add($"{(popup.IsOpen ? "open" : "closed")}:{popup.Child?.GetType().Name ?? "none"}");
                    string popupSummary = string.Join(",", popupTypes);
                    throw new InvalidOperationException($"Audio switch did not persist through playback or repeat: " +
                        $"before={beforeRepeat}, after={afterRepeat}, expected={1 - initial}, repeat={repeatAccepted}, " +
                        $"focus={focus}, player={ReferenceEquals(_player, player)}, started={_progress?.Started}, popups={popups.Count} [{popupSummary}].");
                }
                Console.WriteLine($"VIORA_WINUI_TRACK: {choice} {initial}:{language} -> {tracks.SelectedIndex}:{alternate}.");
                return (initial, language);
            }
            finally { tracks.SelectedIndexChanged -= OnChanged; }
        }
        finally { Stop(); }
    }
}
#endif
