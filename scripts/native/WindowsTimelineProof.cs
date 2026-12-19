#if DEBUG
using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
using Windows.Media.Core;
using Windows.Media.Playback;
using Windows.Storage.Streams;

namespace Viora.WinUI;

public partial class App
{
    private async void RunLocalTimelineProof()
    {
        PlayerWindow? window = null;
        string? control = null;
        try
        {
            RateSmokeInput.RequireHostedProcess();
            string runner = Environment.GetEnvironmentVariable("RUNNER_TEMP") ?? "";
            string root = Path.Combine(runner, "viora-local-timeline-proof");
            string lane = Environment.GetEnvironmentVariable("VIORA_TIMELINE_LANE") ?? "";
            string viewport = Environment.GetEnvironmentVariable("VIORA_TIMELINE_VIEWPORT") ?? "";
            if (Environment.GetEnvironmentVariable("GITHUB_REF") != "refs/heads/native/windows-local-timeline-skin-v2-proof" ||
                Environment.GetEnvironmentVariable("GITHUB_EVENT_NAME") != "push" ||
                Environment.GetEnvironmentVariable("GITHUB_JOB") != "runtime" ||
                !Path.IsPathFullyQualified(runner) || lane is not ("stock" or "skin") ||
                viewport is not ("960" or "1600")) throw new InvalidOperationException("Not the owned hosted proof.");
            control = Path.Combine(root, lane + "-" + viewport);
            if (!Directory.Exists(control) || !File.Exists(Path.Combine(control, "owned-fixture")) ||
                (new DirectoryInfo(control).Attributes & FileAttributes.ReparsePoint) != 0)
                throw new InvalidOperationException("Missing the exact disposable profile.");
            var sample = new FileInfo(Path.Combine(root, "seek-cycle.mp4"));
            if (sample.Length is < 10_000 or > 400_000 || (sample.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("The owned sample is not a regular bounded clip.");
            var bytes = await File.ReadAllBytesAsync(sample.FullName);
            if (Convert.ToHexStringLower(SHA256.HashData(bytes)) != File.ReadAllText(Path.Combine(root, "clip.sha256")).Trim())
                throw new InvalidDataException("Pinned synthetic clip readback mismatch.");
            window = new PlayerWindow(static () => 10_000) { Title = "Viora owned timeline aperture" };
            _window = window;
            window.Activate();
            await window.VerifyLocalTimelineProof(bytes, control, int.Parse(viewport, CultureInfo.InvariantCulture));
            await Task.Delay(180); // Let the real Esc source-retirement callbacks settle before the ordinary close.
            Console.WriteLine("viora_owned_local_timeline=passed");
            Console.Out.Flush();
            LocalTimelineProofInput.AltF4(WinRT.Interop.WindowNative.GetWindowHandle(window));
        }
        catch (Exception e)
        {
            Console.Error.WriteLine(e);
            if (control is not null && Directory.Exists(control)) File.WriteAllText(Path.Combine(control, "failed"), e.ToString());
            Environment.ExitCode = 1;
            Exit();
        }
    }
}

public sealed partial class PlayerWindow
{
    internal async Task VerifyLocalTimelineProof(byte[] bytes, string control, int width)
    {
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        int height = width == 1600 ? 900 : 540;
        string log = Path.Combine(control, "trace.txt");
        void Trace(string s) => File.AppendAllText(log, DateTime.UtcNow.ToString("HH:mm:ss.fff") + " " + s + "\n");
        bool Owns() => RateSmokeInput.OwnsForeground(hwnd);
        async Task Wait(string stage, Func<bool> done, int ms = 6000)
        {
            var time = Stopwatch.StartNew();
            while (!done())
            {
                if (_closed || time.ElapsedMilliseconds >= ms)
                    throw new TimeoutException($"{stage}; value={PlayerTimeline.Value:F0}, pointerDown={_timelinePointerDown}, " +
                        $"owner={_pendingTimelineOwner is not null}, state={State()}, focus={PlayerTimeline.FocusState}.");
                await Task.Delay(15);
            }
        }
        void Signal(string stage, string value)
        {
            var f = Path.Combine(control, stage);
            File.WriteAllText(f + ".tmp", value);
            File.Move(f + ".tmp", f);
        }
        FrameworkElement? SliderTemplateRoot() => VisualTreeHelper.GetChildrenCount(PlayerTimeline) == 0
            ? null : VisualTreeHelper.GetChild(PlayerTimeline, 0) as FrameworkElement;
        string? State() => SliderTemplateRoot() is { } root
            ? VisualStateManager.GetVisualStateGroups(root).FirstOrDefault(x => x.Name == "CommonStates")?.CurrentState?.Name : null;
        Point BoundsAt(FrameworkElement element, double fraction, double y) =>
            element.TransformToVisual(PlayerRoot).TransformPoint(new Point(fraction * element.ActualWidth, y));
        Point Mid(double fraction) => BoundsAt(PlayerTimeline, fraction, PlayerTimeline.ActualHeight / 2);
        Point Away() => new(PlayerRoot.ActualWidth * .42, PlayerRoot.ActualHeight * .62);
        bool HasSliderFocus() => ReferenceEquals(FocusManager.GetFocusedElement(PlayerRoot.XamlRoot), PlayerTimeline);
        void Move(Point point, bool held = false) => LocalTimelineProofInput.Move(hwnd, point, held);
        void Key(ushort v) => LocalTimelineProofInput.Key(hwnd, v);
        MediaPlayer StartOwned()
        {
            Start(() => MediaSource.CreateFromStream(new MemoryStream(bytes, writable: false).AsRandomAccessStream(), "video/mp4"),
                null, 0, localSubtitles: true);
            var next = _player ?? throw new InvalidOperationException("No native local owner.");
            next.IsMuted = true;
            return next;
        }
        async Task<MediaPlayer> Open()
        {
            var next = StartOwned();
            await Wait("owned synthetic playback, valid range and stock template", () => ReferenceEquals(next, _player) &&
                _progress is { Started: true } && next.PlaybackSession.CanSeek &&
                next.PlaybackSession.NaturalDuration.TotalSeconds is > 179 and < 181 &&
                next.PlaybackSession.PlaybackState == MediaPlaybackState.Playing &&
                PlayerTimeline is { IsEnabled: true, ActualHeight: > 0, ActualWidth: > 0, Maximum: > 179_000 } &&
                State() is not null, 14_000);
            next.Pause();
            await Wait("owner paused", () => next.PlaybackSession.PlaybackState == MediaPlaybackState.Paused);
            return next;
        }
        async Task At(MediaPlayer owner, double portion)
        {
            long max = (long)PlayerTimeline.Maximum;
            owner.PlaybackSession.Position = TimeSpan.FromMilliseconds((long)(max * portion));
            await Wait("paused pose reached through native session tick", () => !_seeking && _pendingTimelineOwner is null &&
                Math.Abs(PlayerTimeline.Value - max * portion) < 180);
        }
        async Task Capture(string name, double estimate, bool? active = null)
        {
            var a = Mid(0);
#if VIORA_TIMELINE_SKIN_PROOF
            if (!ReferenceEquals(PlayerTimeline, PlayerRoot.FindName("PlayerTimeline")) || TimelineInk.IsHitTestVisible ||
                Math.Abs(TimelineInk.ActualWidth - PlayerTimeline.ActualWidth) > .05 ||
                Math.Abs(TimelineInk.ActualHeight - PlayerTimeline.ActualHeight) > .05)
                throw new InvalidOperationException("Ink changed the native input aperture.");
            if (active is { } hot)
            {
                double scale = PlayerChrome.AtWidth(width).SeekPreviewScale;
                if (Math.Abs(TimelineRailInk.Height - (hot ? 10 : 6) * scale) > .03 ||
                    TimelineThumbInk.Visibility != (hot ? Visibility.Visible : Visibility.Collapsed) ||
                    TimelineRailInk.Fill is not SolidColorBrush rail || rail.Color.A != 0x33 ||
                    TimelinePlayedInk.Fill is not SolidColorBrush played || played.Color.ToString() != "#FFFFFFFF")
                    throw new InvalidOperationException($"Unexpected mounted ink in {name}: expectedHot={hot}, " +
                        $"rail={TimelineRailInk.Height:F2}, thumb={TimelineThumbInk.Visibility}, " +
                        $"hover={_timelineMouseOver}, active={_timelineWindowActive}, native={State()}, focus={PlayerTimeline.FocusState}.");
            }
#endif
            Signal(name + ".state", JsonSerializer.Serialize(new {
                pid = Environment.ProcessId, left = a.X, y = a.Y, w = PlayerTimeline.ActualWidth,
                h = PlayerTimeline.ActualHeight, value = PlayerTimeline.Value, max = PlayerTimeline.Maximum,
                expected = estimate, state = State(), focus = PlayerTimeline.FocusState.ToString(), held = _timelinePointerDown
            }));
            await Wait("runner captured exact " + name, () => File.Exists(Path.Combine(control, name + ".done")), 9000);
        }
        async Task ClickAndSettle(MediaPlayer player, double x, double target, int tolerance)
        {
            Move(Mid(x));
            // The stock VSM may remain Normal while the mouse is still on this
            // Slider after a release. The actual pointer position and seek are what matter.
            await Task.Delay(85);
            LocalTimelineProofInput.Click(hwnd);
            await Wait($"native pointer seek near {target:F0}", () => ReferenceEquals(player, _player) &&
                _pendingTimelineOwner is null && !_timelinePointerDown &&
                Math.Abs(player.PlaybackSession.Position.TotalMilliseconds - target) < tolerance);
        }

        Signal("ready", Environment.ProcessId.ToString(CultureInfo.InvariantCulture));
        await Wait("exact owned, 96-DPI viewport and external ready", () => Owns() &&
            File.Exists(Path.Combine(control, "start")) && AppWindow.ClientSize.Width == width &&
            AppWindow.ClientSize.Height == height && PlayerRoot.XamlRoot?.RasterizationScale == 1);
        var player = await Open();
        var session = player.PlaybackSession;
        double duration = PlayerTimeline.Maximum;
        double previousSeek = double.NaN;
        int rawSeekCallbacks = 0;
        void SeenSeek(MediaPlaybackSession sender, object _) {
            Interlocked.Increment(ref rawSeekCallbacks);
            Volatile.Write(ref previousSeek, sender.Position.TotalMilliseconds);
        }
        int captureLost = 0, exited = 0;
        PointerEventHandler onCaptureLost = (_, _) => captureLost++;
        PointerEventHandler onExited = (_, _) => exited++;
        PlayerTimeline.AddHandler(UIElement.PointerCaptureLostEvent, onCaptureLost, true);
        PlayerTimeline.AddHandler(UIElement.PointerExitedEvent, onExited, true);
        session.SeekCompleted += SeenSeek;
        try
        {
            Move(Away());
            Video.Focus(FocusState.Programmatic);
            await At(player, .50);
            await Wait("idle stock state", () => State() == "Normal");
            await Capture("idle", .5, false);
            Move(Mid(.75));
            await Wait("native hover", () => State() == "PointerOver");
            if (_pendingTimelineOwner is not null || Math.Abs(session.Position.TotalMilliseconds - duration * .5) > 200)
                throw new InvalidOperationException("Hover unexpectedly changed the media position.");
            await Capture("hover", .5, true);
            Move(Mid(.5));
            await Task.Delay(80);
            LocalTimelineProofInput.Down(hwnd);
            try
            {
                await Wait("native thumb capture and pointer down", () => _timelinePointerDown && State() == "Pressed");
                Move(Mid(.72), true);
                await Wait("native scrub changed the value without media seeking",
                    () => PlayerTimeline.Value / duration is > .69 and < .76 && ReferenceEquals(_pendingTimelineOwner, player));
                await Capture("drag", .72, true);
                if (Math.Abs(session.Position.TotalMilliseconds - duration * .5) > 200 || _timelineCommit?.IsRunning == true)
                    throw new InvalidOperationException("A held pointer prematurely committed seek.");
            }
            finally { LocalTimelineProofInput.Up(hwnd); }
            await Wait("one real released seek", () => _pendingTimelineOwner is null && !_timelinePointerDown &&
                session.Position.TotalMilliseconds / duration is > .69 and < .76);
            await Wait("stock drag dropped capture", () => captureLost > 0);
            Trace($"released with live WinRT position {session.Position.TotalMilliseconds:F0}/{duration}, captureLost={captureLost}, 120ms existing commit");
            await Capture("released", PlayerTimeline.Value / duration, true);
            int priorExit = exited;
            Move(Away());
            await Wait("actual pointer exit routed to the native Slider", () => exited > priorExit);
            Video.Focus(FocusState.Programmatic);
            await Wait("leave is native idle again", () => State() == "Normal"
#if VIORA_TIMELINE_SKIN_PROOF
                && !_timelineMouseOver && TimelineThumbInk.Visibility == Visibility.Collapsed
#endif
            );
            await Capture("leave", .72, false);
            Move(Mid(.76));
#if VIORA_TIMELINE_SKIN_PROOF
            await Wait("real mouse hover before deactivation", () => _timelineMouseOver &&
                TimelineThumbInk.Visibility == Visibility.Visible);
#endif
            var witness = new Window { Title = "Viora owned activation witness", Content = new Grid() };
            witness.Activate();
            try
            {
                var handoff = WinRT.Interop.WindowNative.GetWindowHandle(witness);
                await Wait("another owned witness received real activation", () => RateSmokeInput.OwnsForeground(handoff) && !Owns());
#if VIORA_TIMELINE_SKIN_PROOF
                if (_timelineWindowActive || _timelineMouseOver || TimelineThumbInk.Visibility != Visibility.Collapsed)
                    throw new InvalidOperationException("A deactivated player retained its visual pointer cue.");
#endif
                Trace("deactivation handed actual foreground to the second disposable app HWND");
            }
            finally { witness.Close(); }
            Activate();
            await Wait("real activation returned to the first HWND", Owns);
            Move(Away());
            await ClickAndSettle(player, 2 / PlayerTimeline.ActualWidth, 0, 100);
            await ClickAndSettle(player, .50, duration * .50, 900);
            Move(Away());
            if (!Video.Focus(FocusState.Keyboard)) throw new InvalidOperationException("No owned keyboard start.");
            for (int i = 0; i < 18 && !HasSliderFocus(); i++)
            {
                Key(0x09);
                await Task.Delay(65);
            }
            if (!HasSliderFocus() || PlayerTimeline.FocusState != FocusState.Keyboard || !PlayerTimeline.UseSystemFocusVisuals)
                throw new InvalidOperationException("Tab did not reach the same native focusable Slider.");
            double before = PlayerTimeline.Value;
            Key(0x27);
            await Wait("native focused arrow performed one small change", () => _pendingTimelineOwner is null &&
                Math.Abs(session.Position.TotalMilliseconds - before - PlayerTimeline.SmallChange) < 220);
#if VIORA_TIMELINE_SKIN_PROOF
            if (TimelineThumbInk.Visibility != Visibility.Visible || _timelineMouseOver ||
                Math.Abs(TimelineRailInk.Height - 6 * PlayerChrome.AtWidth(width).SeekPreviewScale) > .03)
                throw new InvalidOperationException("Keyboard focus must have a thumb cue without manufacturing hover.");
#endif
            await Capture("keyboard", PlayerTimeline.Value / duration);
            await Capture("external-uia", .6);
            await Wait("external owned RangeValue drove live seek", () => _pendingTimelineOwner is null &&
                Math.Abs(session.Position.TotalMilliseconds - duration * .60) < 200);
            Move(Mid(1 - 2 / PlayerTimeline.ActualWidth));
            await Task.Delay(85);
            int beforeEnd = Volatile.Read(ref rawSeekCallbacks);
            LocalTimelineProofInput.Click(hwnd);
            await Wait("right edge actual source end or matching live WinRT limit", () =>
                (_player is null && Status.Text.StartsWith("播放完毕", StringComparison.Ordinal)) ||
                (_pendingTimelineOwner is null && !_timelinePointerDown &&
                    session.Position.TotalMilliseconds >= duration - 270 &&
                    Volatile.Read(ref rawSeekCallbacks) > beforeEnd));
            Trace($"right endpoint observed; stock completion={_player is null}, last known session confirmation={Volatile.Read(ref previousSeek):F0}");
        }
        finally
        {
            PlayerTimeline.RemoveHandler(UIElement.PointerCaptureLostEvent, onCaptureLost);
            PlayerTimeline.RemoveHandler(UIElement.PointerExitedEvent, onExited);
            if (ReferenceEquals(_player, player)) session.SeekCompleted -= SeenSeek;
        }

        if (_player is null) player = await Open();
        await At(player, .25);
        if (AutomationPeerForTimeline().GetPattern(PatternInterface.RangeValue) is not IRangeValueProvider range)
            throw new InvalidOperationException("The real Slider peer lost RangeValue.");
        range.SetValue(PlayerTimeline.Maximum * .84);
        if (!ReferenceEquals(_pendingTimelineOwner, player) || _timelineCommit?.IsRunning != true)
            throw new InvalidOperationException("No genuine queued seek to cancel on source swap.");
        var stale = player;
        player = await Open();
        await Wait("changed source ignores old pending value", () => !ReferenceEquals(stale, player) && _pendingTimelineOwner is null &&
            player.PlaybackSession.Position.TotalMilliseconds < 4000 && PlayerTimeline.Value < 4000);
        Trace("queued native RangeValue seek retired on actual source replacement");
        Move(Away());
        Video.Focus(FocusState.Keyboard);
        Key(0x46);
        await Wait("real F enters app-owned fullscreen", () => IsLocalFullscreen && PlayerBottom.Visibility == Visibility.Visible &&
            PlayerTimeline.IsEnabled && ReferenceEquals(_player, player));
        Key(0x1b);
        await Wait("real Escape exits fullscreen without closing source", () => !IsLocalFullscreen &&
            AppWindow.Presenter.Kind == AppWindowPresenterKind.Overlapped && ReferenceEquals(_player, player));
        await Wait("restored original owned window client size", () => AppWindow.ClientSize.Width == width &&
            AppWindow.ClientSize.Height == height);
        Video.Focus(FocusState.Keyboard);
        Key(0x1b);
        await Wait("real Escape retires active source and cancels pending timeline", () => _player is null &&
            _pendingTimelineOwner is null && PlayerBottom.Visibility == Visibility.Collapsed);
#if VIORA_TIMELINE_SKIN_PROOF
        if (_timelineMouseOver || TimelineThumbInk.Visibility != Visibility.Collapsed)
            throw new InvalidOperationException("A retired source left a visible or latched timeline cue.");
#endif
        Signal("result", JsonSerializer.Serialize(new { pid = Environment.ProcessId, width, height, multiplier = 1,
            livePointer = true, liveKeyboard = true, liveRangeValue = true, ownerCancel = true,
            fullscreen = true, deactivation = true }));
    }

    private AutomationPeer AutomationPeerForTimeline() => FrameworkElementAutomationPeer.FromElement(PlayerTimeline) ??
        FrameworkElementAutomationPeer.CreatePeerForElement(PlayerTimeline) ?? throw new InvalidOperationException("No Slider peer.");
}
#endif
