#if DEBUG
using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Media.Core;
using Windows.Media.Playback;
using Windows.Storage.Streams;
using Windows.System;
using Mode = Windows.Media.Playback.TimedMetadataTrackPresentationMode;

namespace Viora.WinUI;

public partial class App
{
    private async void RunCaptionKeySmoke()
    {
        PlayerWindow? window = null;
        try
        {
            RateSmokeInput.RequireHostedProcess();
            using var resource = typeof(App).Assembly.GetManifestResourceStream("Viora.Debug.AudioSwitch.b64")
                ?? throw new InvalidDataException("Missing synthetic player fixture.");
            using var reader = new StreamReader(resource);
            var bytes = Convert.FromBase64String(reader.ReadToEnd());
            if (bytes.Length != 54_477 || Convert.ToHexStringLower(SHA256.HashData(bytes)) !=
                "93ff293a2eaf059a96b4a1a8b620440165ba764ef898469360244476e5186a42")
                throw new InvalidDataException("Wrong synthetic player fixture.");
            window = new PlayerWindow(static () => 10_000, getSubtitleChoice: static () => SubtitleChoice.Off)
                { Title = "Viora · 合成字幕快捷键验收" };
            _window = window;
            window.Activate();
            await window.VerifyCaptionShortcutAsync(bytes);
            Console.WriteLine("viora_winui_debug_local_captions_routed=passed");
        }
        catch (Exception error)
        {
            Console.Error.WriteLine($"Caption input proof failed: {error}");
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
    internal async Task VerifyCaptionShortcutAsync(byte[] bytes)
    {
        RateSmokeInput.RequireHostedProcess();
        var handle = WinRT.Interop.WindowNative.GetWindowHandle(this);
        async Task Wait(string stage, Func<bool> done)
        {
            var timeout = Stopwatch.StartNew();
            while (!done())
            {
                if (_closed || timeout.Elapsed > TimeSpan.FromSeconds(6))
                    throw new TimeoutException($"Caption input failed at {stage}: status={Status.Text}, " +
                        $"focus={FocusManager.GetFocusedElement(Video.XamlRoot)?.GetType().Name}, menus={_openChromeMenus}");
                await Task.Delay(25);
            }
        }

        bool PictureFocus() => RateSmokeInput.OwnsForeground(handle) &&
            Video.XamlRoot is { IsHostVisible: true } root && ReferenceEquals(FocusManager.GetFocusedElement(root), Video);
        async Task FocusPicture()
        {
            if (!Video.Focus(FocusState.Keyboard)) throw new InvalidOperationException("Caption clip could not take focus.");
            await Wait("video keyboard focus", PictureFocus);
        }

        MediaPlayer Open(IRandomAccessStream stream, bool local, bool captions)
        {
            Start(() =>
            {
                var source = MediaSource.CreateFromStream(stream, "video/mp4");
                if (!captions) return source;
                var a = new TimedMetadataTrack("vi-zh", "zh-Hant", TimedMetadataKind.Caption) { Label = "中文" };
                var b = new TimedMetadataTrack("vi-en", "en", TimedMetadataKind.Subtitle) { Label = "English" };
                foreach (var track in new[] { a, b })
                {
                    var cue = new TimedTextCue { StartTime = TimeSpan.FromMilliseconds(75), Duration = TimeSpan.FromSeconds(8) };
                    cue.Lines.Add(new TimedTextLine { Text = track.Label });
                    track.AddCue(cue);
                }
                // A genuine non-caption between the selectable tracks must not be cycled or changed.
                source.ExternalTimedMetadataTracks.Add(a);
                source.ExternalTimedMetadataTracks.Add(new TimedMetadataTrack("vi-data", "und", TimedMetadataKind.Data));
                source.ExternalTimedMetadataTracks.Add(b);
                return source;
            }, null, 0, localSubtitles: local);
            var player = _player ?? throw new InvalidOperationException("Synthetic native player did not open.");
            player.IsMuted = true;
            player.IsLoopingEnabled = true;
            return player;
        }

        async Task Ready(MediaPlayer player) => await Wait("owned moving native video", () =>
            ReferenceEquals(player, _player) && _progress is { Started: true } &&
            player.PlaybackSession.PlaybackState == MediaPlaybackState.Playing &&
            player.PlaybackSession.CanPause && player.PlaybackSession.Position.TotalMilliseconds > 140);

        Func<string>? currentModes = null;
        async Task Route(string stage, Func<bool> assert, bool handled, VirtualKey? modifier = null, bool repeat = false)
        {
            int initial = 0, repeated = 0;
            bool initialHandled = false, repeatHandled = false;
            var observer = new KeyEventHandler((_, e) =>
            {
                if (e.Key != VirtualKey.C) return;
                if (e.KeyStatus.WasKeyDown) { repeated++; repeatHandled = e.Handled; }
                else { initial++; initialHandled = e.Handled; }
            });
            PlayerRoot.AddHandler(UIElement.PreviewKeyDownEvent, observer, true);
            try
            {
                RateSmokeInput.SendCaptionKey(handle, modifier: modifier, repeat: repeat);
                try { await Wait(stage, () => initial > 0 && (!repeat || repeated > 0) && assert()); }
                catch (TimeoutException problem)
                {
                    throw new InvalidOperationException($"{stage}: initial={initial}/{initialHandled}; repeat={repeated}/{repeatHandled}; " +
                        $"mode={currentModes?.Invoke() ?? "n/a"}; statusUtf8={Convert.ToHexString(System.Text.Encoding.UTF8.GetBytes(Status.Text))}.", problem);
                }
                if (initial != 1 || repeated != (repeat ? 1 : 0) || initialHandled != handled || (repeat && !repeatHandled))
                    throw new InvalidOperationException($"{stage}: route initial={initial}/{initialHandled}; repeat={repeated}/{repeatHandled}.");
            }
            finally { PlayerRoot.RemoveHandler(UIElement.PreviewKeyDownEvent, observer); }
        }

        using var one = new MemoryStream(bytes, writable: false).AsRandomAccessStream();
        using var two = new MemoryStream(bytes, writable: false).AsRandomAccessStream();
        using var three = new MemoryStream(bytes, writable: false).AsRandomAccessStream();
        using var four = new MemoryStream(bytes, writable: false).AsRandomAccessStream();
        try
        {
            await Wait("shown foreground window", () => AppWindow.IsVisible && RateSmokeInput.OwnsForeground(handle));
            var player = Open(one, local: true, captions: true);
            await Ready(player);
            var state = _progress!;
            var item = (MediaPlaybackItem)player.Source;
            var tracks = item.TimedMetadataTracks;
            await Wait("the first source exposes all actual WinRT tracks", () => tracks.Count == 3);
            var choices = Enumerable.Range(0, tracks.Count)
                .Where(i => tracks[i].TimedMetadataKind is TimedMetadataKind.Caption or TimedMetadataKind.Subtitle)
                .Select(i => (uint)i).ToArray();
            if (choices.Length != 2 || !choices.Select(i => tracks[(int)i].Id).ToHashSet().SetEquals(["vi-zh", "vi-en"]))
                throw new InvalidOperationException("Expected two actual native caption kinds.");
            var data = (uint)Enumerable.Range(0, tracks.Count).Single(i => tracks[i].Id == "vi-data");
            var dataMode = tracks.GetPresentationMode(data);
            bool Modes(int selected) => tracks.GetPresentationMode(data) == dataMode &&
                choices.Select((i, row) => tracks.GetPresentationMode(i) == (row == selected ? Mode.PlatformPresented : Mode.ApplicationPresented)).All(x => x);
            currentModes = () => string.Join(",", choices.Select(i => $"{tracks[(int)i].Id}={tracks.GetPresentationMode(i)}"));
            await Wait("native Off default", () => Modes(-1));
            // Model a queued first TracksChanged default for the opposite track.
            // Modified/non-picture input must not retire it; a confirmed C must.
            var pendingDefault = new SubtitleDefaults(item, tracks[(int)choices[0]].Id == "vi-en"
                ? SubtitleChoice.ZhHant : SubtitleChoice.English);
            _subtitleDefaults = pendingDefault;
            await FocusPicture();
            await Route("Shift+C passes", () => Modes(-1), handled: false, modifier: VirtualKey.Shift);
            await Route("Ctrl+C passes", () => Modes(-1), handled: false, modifier: VirtualKey.Control);
            await Route("Alt+C passes", () => Modes(-1), handled: false, modifier: VirtualKey.Menu);

            ShowPlayerChrome();
            if (!PlayerTimeline.Focus(FocusState.Keyboard)) throw new InvalidOperationException("Timeline did not take focus.");
            await Wait("actual timeline focus", () => ReferenceEquals(FocusManager.GetFocusedElement(Video.XamlRoot), PlayerTimeline));
            await Route("C on timeline does not change captions", () => Modes(-1), handled: false);
            await FocusPicture();
            if (!ReferenceEquals(_subtitleDefaults, pendingDefault))
                throw new InvalidOperationException("Non-action input retired the subtitle default.");
            await Route("bare C moves Off→first", () => Modes(0), handled: true);
            _subtitleDefaults?.Apply();
            if (_subtitleDefaults is not null || !Modes(0))
                throw new InvalidOperationException("A queued default is still able to replace a confirmed C.");
            if (!HandleCaptionKey(true, false) || !Modes(0))
                throw new InvalidOperationException("The exact routed-handler repeat branch changed native mode.");
            await Route("second physical C advances first→second", () => Modes(1), handled: true);
            if (!HandleCaptionKey(true, false) || !Modes(1))
                throw new InvalidOperationException("The repeat branch changed the second live mode.");
            await Route("C advances second→Off", () => Modes(-1), handled: true);
            var order = string.Join(",", choices.Select(i => tracks[(int)i].Id));
            Console.WriteLine($"VIORA_WINUI_TRACK: routed Off,{order},Off; non-caption held at {dataMode}");

            // Open the same rendered native menu used by the header button. The
            // empty state from C must leave this row checked and both choices enabled.
            ShowPlayerChrome();
            OpenCaptionMenu(PlayerCaptions, new RoutedEventArgs());
            ToggleMenuFlyoutItem[] menuRows = [];
            await Wait("live caption popup", () =>
            {
                menuRows = VisualTreeHelper.GetOpenPopupsForXamlRoot(Video.XamlRoot)
                    .Where(p => p.IsOpen && p.Child is not null).SelectMany(p => Descendants(p.Child))
                    .OfType<ToggleMenuFlyoutItem>().ToArray();
                return _openChromeMenus == 1 && menuRows.Length == 3;
            });
            if (menuRows[0].Text != "关闭字幕" || !menuRows[0].IsChecked ||
                menuRows.Skip(1).Any(row => !row.IsEnabled || row.IsChecked))
                throw new InvalidOperationException("C left the rendered caption menu inconsistent.");
            if (HandleCaptionKey(false, false) || !Modes(-1))
                throw new InvalidOperationException("A native player menu did not block the C command.");
            if (!menuRows[2].Focus(FocusState.Keyboard)) throw new InvalidOperationException("Cannot focus the menu caption.");
            await Wait("actual caption menu row focus", () =>
                ReferenceEquals(FocusManager.GetFocusedElement(Video.XamlRoot), menuRows[2]));
            RateSmokeInput.SendCaptionKey(handle);
            await Task.Delay(125);
            if (_openChromeMenus != 1 || !Modes(-1))
                throw new InvalidOperationException("Routed C leaked under the open caption menu.");
            RateSmokeInput.SendCaptionKey(handle, VirtualKey.Enter);
            await Wait("manual menu selection uses native second caption", () => _openChromeMenus == 0 && Modes(1));
            await FocusPicture();
            await Route("C starts from manual caption and returns Off", () => Modes(-1), handled: true);

            // An unrelated modal is not necessarily counted as player chrome.
            var modal = new ContentDialog { Title = "合成对话框", CloseButtonText = "关闭", XamlRoot = Video.XamlRoot };
            var dismissed = modal.ShowAsync();
            try
            {
                await Wait("actual modal is open", () => VisualTreeHelper.GetOpenPopupsForXamlRoot(Video.XamlRoot)
                    .Any(p => p.IsOpen && p.Child is not ToolTip));
                RateSmokeInput.SendCaptionKey(handle);
                await Task.Delay(125);
                if (HandleCaptionKey(false, false) || !Modes(-1))
                    throw new InvalidOperationException("Modal leaked the C command.");
            }
            finally { modal.Hide(); await dismissed; }
            await FocusPicture();

            // A successful command before replacing the source can't affect the incoming generation.
            await Route("leave first generation with a caption selected", () => Modes(0), handled: true);
            var stale = CaptionChoices(item, out int staleCount);
            var fresh = Open(two, local: true, captions: true);
            await Ready(fresh);
            var freshItem = (MediaPlaybackItem)fresh.Source;
            var freshTracks = freshItem.TimedMetadataTracks;
            bool FreshOff() => freshTracks.Count == 3 && CaptionChoices(freshItem, out _).Count == 2 &&
                CaptionChoices(freshItem, out _).TrueForAll(x => freshTracks.GetPresentationMode(x.Index) == Mode.ApplicationPresented);
            await Wait("new same-byte source owns independent native Off", () => state.Closed &&
                !ReferenceEquals(freshItem, item) && !ReferenceEquals(_progress, state) && FreshOff());
            if (ChangeCaptionTrack(item, staleCount, stale, stale[0].Index) || !FreshOff())
                throw new InvalidOperationException("A late callback changed the fresh owner's subtitle mode.");

            var noTracks = Open(three, local: true, captions: false);
            await Ready(noTracks);
            await FocusPicture();
            var trackless = (MediaPlaybackItem)noTracks.Source;
            var title = Status.Text;
            await Route("accepted local file with no captions does not handle C", () =>
                ReferenceEquals(_localRateOwner, trackless) && trackless.TimedMetadataTracks.Count == 0 && Status.Text == title,
                handled: false);

            var nonOwner = Open(four, local: false, captions: false);
            await Ready(nonOwner);
            // Test-only tab stop to send a physical key to an unsupported activation.
            Video.IsTabStop = true;
            await FocusPicture();
            title = Status.Text;
            await Route("non-local activation has no select owner and does not handle C", () =>
                _localRateOwner is null && nonOwner.Source is MediaSource && Status.Text == title, handled: false);
            Console.WriteLine("VIORA_WINUI_TRACK: Shift/Ctrl/Alt, repeat-handler no-op, slider, menu, modal, replaced owner, empty and non-local input verified");
        }
        finally { Stop(); }
    }

    private static System.Collections.Generic.IEnumerable<DependencyObject> Descendants(DependencyObject root)
    {
        yield return root;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
            foreach (var node in Descendants(VisualTreeHelper.GetChild(root, i)))
                yield return node;
    }
}
#endif
