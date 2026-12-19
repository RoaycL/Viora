#if DEBUG
using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Windows.Media.Core;
using Windows.Media.Playback;
using Mode = Windows.Media.Playback.TimedMetadataTrackPresentationMode;

namespace Viora.WinUI;

public partial class App
{
    private async void RunSubtitleSmoke()
    {
        ShellWindow? shell = null;
        DirectoryInfo? data = null;
        try
        {
            data = Directory.CreateTempSubdirectory("viora-winui-subtitle-smoke-");
            shell = new ShellWindow(new SeekPreference(Path.Combine(data.FullName, "seek")),
                                    new ProviderDraftStore(Path.Combine(data.FullName, "drafts")));
            _window = shell;
            shell.Activate();
            await shell.VerifySubtitleSettingsAsync();
            Console.WriteLine("VIORA_WINUI_SUBTITLES: preference restored, native selection and cue verified, manual track preserved.");
        }
        catch (Exception e)
        {
            Console.Error.WriteLine($"VIORA_WINUI_SUBTITLES failed: {e}");
            Environment.ExitCode = 1;
        }
        finally
        {
            try { shell?.Close(); }
            finally
            {
                data?.Delete(recursive: true);
                Exit();
            }
        }
    }
}

internal sealed partial class ShellWindow
{
    internal async Task VerifySubtitleSettingsAsync()
    {
        var budget = Stopwatch.StartNew();
        async Task WaitFor(string stage, Func<bool> ready)
        {
            while (!ready())
            {
                if (budget.Elapsed > TimeSpan.FromSeconds(24))
                    throw new TimeoutException($"Subtitle smoke timed out at {stage}.");
                await Task.Delay(30);
            }
        }

        await WaitFor("native shell", () => Hwnd(this) != IntPtr.Zero && AppWindow.IsVisible &&
            _root.XamlRoot is { IsHostVisible: true } && _root.ActualWidth > 0);
        var settings = _nav.Single(page => page.Page == ShellPage.Settings).Button;
        foreach (var choice in new[] { SubtitleChoice.English, SubtitleChoice.Off })
        {
            Invoke(settings);
            await WaitFor("both preference rows", () => _seekCycle?.Button.IsLoaded == true && _subtitles.Count == 5 &&
                _subtitles[(int)choice].Button.IsLoaded);
            var chip = _subtitles[(int)choice].Button;
            if (!chip.Focus(FocusState.Programmatic)) throw new InvalidOperationException("Subtitle chip cannot take focus.");
            Invoke(chip);
            await WaitFor("saved subtitle", () => !_writingPreference && _subtitleChoice == choice);
            Invoke(_nav.Single(page => page.Page == ShellPage.Home).Button);
            await WaitFor("leave settings", () => _selected == ShellPage.Home);
            Invoke(settings);
            await WaitFor("restored subtitle", () => _selected == ShellPage.Settings &&
                _subtitles.Count == 5 && _subtitles[(int)choice].Button.IsLoaded);
            if (_subtitlePreference.Read() != (choice, true) || _pageFocus != _subtitles[(int)choice].Button ||
                _subtitleChoice != choice || _seekStepMs != 10_000)
                throw new InvalidDataException("Subtitle reopen did not preserve both settings.");
            var window = CreatePlayerWindow();
            window.Activate();
            await WaitFor("native player", () => Hwnd(window) != IntPtr.Zero && Hwnd(window) != Hwnd(this) &&
                window.AppWindow.IsVisible && window.Content.XamlRoot is { IsHostVisible: true });
            await window.VerifySubtitleCueAsync(choice);
            window.Close();
            await WaitFor("return to settings", () => _playerWindow == null && _selected == ShellPage.Settings);
            Invoke(_nav.Single(page => page.Page == ShellPage.Home).Button);
            await WaitFor("return home", () => _selected == ShellPage.Home);
        }
    }
}

public sealed partial class PlayerWindow
{
    internal async Task VerifySubtitleCueAsync(SubtitleChoice expected)
    {
        using var embedded = typeof(CatalogPreview).Assembly.GetManifestResourceStream("Viora.Debug.Loopback.mp4")
            ?? throw new InvalidDataException("Missing synthetic media.");
        var bytes = new byte[CatalogPreview.FixtureClipLength];
        embedded.ReadExactly(bytes);
        if (embedded.ReadByte() != -1 || !CatalogPreview.IsFixtureClip(bytes))
            throw new InvalidDataException("Unexpected fixture clip.");
        using var stream = new MemoryStream(bytes, writable: false).AsRandomAccessStream();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            Start(() =>
            {
                var source = MediaSource.CreateFromStream(stream, "video/mp4");
                source.ExternalTimedMetadataTracks.Add(new TimedMetadataTrack("data", "und", TimedMetadataKind.Data));
                foreach (string language in new[] { "zh-Hant", "en" })
                {
                    var track = new TimedMetadataTrack(language, language, TimedMetadataKind.Caption);
                    var cue = new TimedTextCue { StartTime = TimeSpan.FromMilliseconds(75), Duration = TimeSpan.FromMilliseconds(250) };
                    cue.Lines.Add(new TimedTextLine { Text = language });
                    track.AddCue(cue);
                    if (language == "en") track.CueEntered += (_, args) =>
                    {
                        if (args.Cue is TimedTextCue text && text.Lines.Count == 1 && text.Lines[0].Text == "en")
                            entered.TrySetResult();
                        else entered.TrySetException(new InvalidDataException("Wrong caption cue."));
                    };
                    source.ExternalTimedMetadataTracks.Add(track);
                }
                return source;
            }, bookmark: null, startMs: 0, localSubtitles: true);
            var player = _player!;
            player.IsMuted = true;
            player.IsLoopingEnabled = true;
            player.MediaFailed += (_, args) => entered.TrySetException(
                new InvalidDataException($"Caption media failed: {args.Error}."));
            // ApplicationPresented also receives cues; the actual OS mode, not
            // the callback, distinguishes Off from a platform-selected track.
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(8));
            player.Pause();
            var item = (MediaPlaybackItem)player.Source;
            var tracks = item.TimedMetadataTracks;
            uint Index(string id) => (uint)Enumerable.Range(0, tracks.Count).Single(i => tracks[i].Id == id);
            uint en = Index("en"), zh = Index("zh-Hant");
            if (tracks.GetPresentationMode(en) != (expected == SubtitleChoice.English
                    ? Mode.PlatformPresented : Mode.ApplicationPresented) ||
                tracks.GetPresentationMode(zh) != Mode.ApplicationPresented)
                throw new InvalidOperationException("Wrong native subtitle presentation mode.");
            // Exercise manual changes on the live native track list.
            tracks.SetPresentationMode(en, Mode.ApplicationPresented);
            tracks.SetPresentationMode(zh, Mode.PlatformPresented);
            // Deliberately replay a late TracksChanged through the same policy:
            // it must be a no-op, not an opportunity to reassert the saved default.
            (_subtitleDefaults ?? throw new InvalidOperationException("Missing active subtitle policy.")).Apply();
            await Task.Yield();
            if (tracks.GetPresentationMode(zh) != Mode.PlatformPresented ||
                tracks.GetPresentationMode(en) != Mode.ApplicationPresented)
                throw new InvalidOperationException("Default selection replaced a manual change.");
        }
        finally { Stop(); }
    }
}
#endif
