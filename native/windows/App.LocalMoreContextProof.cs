#if DEBUG
using System;
using System.Diagnostics;
using System.Collections.Generic;
using System.Linq;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
using Windows.Media.Core;
using Windows.Media.Playback;
using Windows.Storage.Streams;
using CaptionMode = Windows.Media.Playback.TimedMetadataTrackPresentationMode;

namespace Viora.WinUI;

public partial class App
{
    private async void RunLocalMoreContextProof()
    {
        PlayerWindow? window = null;
        string? control = null;
        try
        {
            RateSmokeInput.RequireHostedProcess();
            string runner = Environment.GetEnvironmentVariable("RUNNER_TEMP") ?? "";
            int width = Environment.GetEnvironmentVariable("VIORA_MORE_CONTEXT_WIDTH") switch { "960" => 960, "1600" => 1600, _ => 0 };
            if (!Path.IsPathFullyQualified(runner) || width == 0 ||
                Environment.GetEnvironmentVariable("GITHUB_REF") != "refs/heads/native/windows-local-more-context-proof" ||
                Environment.GetEnvironmentVariable("GITHUB_EVENT_NAME") != "push" ||
                Environment.GetEnvironmentVariable("GITHUB_JOB") != "runtime")
                throw new InvalidOperationException("Only the exact disposable baseline fixture.");
            control = Path.Combine(runner, "viora-local-more-context", width.ToString(CultureInfo.InvariantCulture));
            if (!File.Exists(Path.Combine(control, "owned-fixture")) ||
                (new DirectoryInfo(control).Attributes & FileAttributes.ReparsePoint) != 0)
                throw new InvalidOperationException("No exact requested fixture directory.");
            using var sample = typeof(App).Assembly.GetManifestResourceStream("Viora.Debug.AudioSwitch.b64") ??
                throw new InvalidDataException("Missing bundled synthetic source.");
            using var reader = new StreamReader(sample);
            byte[] bytes = Convert.FromBase64String(reader.ReadToEnd());
            if (bytes.Length != 54_477 || Convert.ToHexStringLower(SHA256.HashData(bytes)) !=
                "93ff293a2eaf059a96b4a1a8b620440165ba764ef898469360244476e5186a42")
                throw new InvalidDataException("Unexpected bundled synthetic source.");
            window = new PlayerWindow(static () => 10_000) { Title = "Viora owned More context" };
            _window = window;
            window.Activate();
            await window.VerifyLocalMoreContext(bytes, control, width);
            Console.WriteLine($"VIORA_OWNED_MORE_CONTEXT {width}x{(width == 1600 ? 900 : 540)} pid={Environment.ProcessId} menus=owned input=actual");
            Console.Out.Flush();
            await Task.Delay(180);
            LocalMoreContextInput.AltF4(WinRT.Interop.WindowNative.GetWindowHandle(window));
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
    internal async Task VerifyLocalMoreContext(byte[] bytes, string control, int width)
    {
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        int height = width == 1600 ? 900 : 540;
        bool Owns() => RateSmokeInput.OwnsForeground(hwnd);
        DependencyObject? FocusTarget() => FocusManager.GetFocusedElement(PlayerRoot.XamlRoot);
        string FocusLabel() => FocusTarget() switch {
            MenuFlyoutSubItem sub => sub.Text, MenuFlyoutItem i => i.Text,
            FrameworkElement e => e.GetType().Name + ":" + e.Name, _ => "none"
        };
        string LocalMode() => $"sys={_useSystemTransport}/{Video.AreTransportControlsEnabled}; " +
            $"menus={_openChromeMenus}; more={_ownedMoreMenu is not null}; focus={FocusLabel()}; " +
            $"player={_player is not null}; paused={_player?.PlaybackSession.PlaybackState}; pending={_pendingTimelineOwner is not null}";
        async Task Wait(string stage, Func<bool> ready, int ms = 5500)
        {
            var since = Stopwatch.StartNew();
            while (!ready())
            {
                if (_closed || since.ElapsedMilliseconds > ms)
                    throw new TimeoutException(stage + ": " + LocalMode());
                await Task.Delay(15);
            }
        }
        void Write(string line) => File.AppendAllText(Path.Combine(control,"state.txt"), line + " | " + LocalMode() + "\n");
        void Need(bool yes, string stage)
        {
            if (!yes) throw new InvalidOperationException(stage + ": " + LocalMode());
        }
        void Key(ushort key) => LocalMoreContextInput.Key(hwnd,key);
        bool PopupOpen() => VisualTreeHelper.GetOpenPopupsForXamlRoot(PlayerRoot.XamlRoot)
            .Any(p => p.IsOpen && p.Child is not ToolTip);
        bool Dismissed() => _openChromeMenus == 0 && _ownedMoreMenu is null && !PopupOpen();
        Point Center(FrameworkElement e) => e.TransformToVisual(PlayerRoot).TransformPoint(new Point(e.ActualWidth / 2, e.ActualHeight / 2));
        async Task ClickAt(Point p)
        {
            LocalMoreContextInput.Move(hwnd,p,false);
            await Task.Delay(65);
            LocalMoreContextInput.Click(hwnd);
        }
        async Task FocusByTab(FrameworkElement target)
        {
            Need(Video.Focus(FocusState.Keyboard),"Start actual Tab traversal from the owned Video");
            for (int i = 0; i < 55 && !ReferenceEquals(target, FocusTarget()); i++)
            {
                Key(0x09);
                await Task.Delay(35);
            }
            Need(ReferenceEquals(target, FocusTarget()) && target.FocusState == FocusState.Keyboard,"Actual Tab did not reach the target");
        }
        async Task<MenuFlyout> More(bool keyboard)
        {
            Need(Owns() && Dismissed() && PlayerMore.IsEnabled && PlayerMore.Visibility == Visibility.Visible,
                "No available actual More anchor");
            if (keyboard) { await FocusByTab(PlayerMore); Key(0x0d); }
            else { await ClickAt(Center(PlayerMore)); }
            await Wait("real More popup owns input", () => _ownedMoreMenu is not null && _openChromeMenus == 1 && PopupOpen());
            Need(PlayerHeader.Visibility == Visibility.Visible, "The OSD hid below its open menu");
            return _ownedMoreMenu!;
        }
        async Task ReachMenu(FrameworkElement target)
        {
            for (int i = 0; i < 18 && !ReferenceEquals(FocusTarget(),target); i++)
            {
                Key(0x28);
                await Task.Delay(52);
            }
            Need(ReferenceEquals(FocusTarget(),target), "Physical Down did not reach " + target.GetType().Name);
        }
        async Task Select(MenuFlyout menu, int groupIndex, int targetIndex)
        {
            var group = (MenuFlyoutSubItem)menu.Items[groupIndex];
            await ReachMenu(group);
            Key(0x27);
            await Wait("native nested menu takes focus", () => group.Items.Any(x => ReferenceEquals(x,FocusTarget())));
            await ReachMenu(group.Items[targetIndex]);
            Key(0x0d);
            await Wait("native menu dismissed after real Enter selection", Dismissed);
        }
        async Task EscClose()
        {
            for (int limit = 0; limit < 2 && !Dismissed(); limit++)
            {
                Key(0x1b);
                await Task.Delay(135);
            }
            await Wait("native Esc dismisses owned menu, not the player", Dismissed);
        }
        async Task Fallback(bool enable, bool keyboard)
        {
            var menu = await More(keyboard);
            Need(_useSystemTransport != enable && Video.AreTransportControlsEnabled != enable,
                "Opening More changed transport mode");
            var action = (MenuFlyoutItem)menu.Items[^1];
            Need(action.Text == (enable ? "切换到 Windows 系统播放控件" : "返回 Viora 播放控件"),
                "Mode-specific return command is not plainly named");
            await ReachMenu(action);
            Key(0x0d);
            await Wait("explicit fallback applied", () => Dismissed() && _useSystemTransport == enable &&
                Video.AreTransportControlsEnabled == enable &&
                PlayerBottom.Visibility == (enable ? Visibility.Collapsed : Visibility.Visible) &&
                PlayerMore.Visibility == Visibility.Visible);
            Write("actual named fallback " + (enable ? "Windows ON" : "Viora return") + " via " + (keyboard?"Tab/Enter":"pointer More"));
        }
        MediaPlayer StartOwned(bool captions)
        {
            Start(() =>
            {
                var source = MediaSource.CreateFromStream(new MemoryStream(bytes,writable:false).AsRandomAccessStream(),"video/mp4");
                if (captions)
                {
                    source.ExternalTimedMetadataTracks.Add(new TimedMetadataTrack("fixture-data","und",TimedMetadataKind.Data));
                    foreach (var label in new[] { "zh-Hans", "en" })
                    {
                        var t = new TimedMetadataTrack(label,label,TimedMetadataKind.Caption);
                        var cue = new TimedTextCue { StartTime = TimeSpan.FromMilliseconds(200),
                            Duration = TimeSpan.FromSeconds(6) };
                        cue.Lines.Add(new TimedTextLine { Text = label });
                        t.AddCue(cue);
                        source.ExternalTimedMetadataTracks.Add(t);
                    }
                }
                return source;
            }, null,0,localSubtitles:true);
            var next = _player ?? throw new InvalidOperationException("No local source was admitted.");
            next.IsMuted = true;
            next.IsLoopingEnabled = true;
            return next;
        }
        async Task<(MediaPlayer Player, MediaPlaybackItem Item)> Open(bool captions)
        {
            var next = StartOwned(captions);
            await Wait("actual native local source running and tracks enumerated", () => _localRateOwner is { } item &&
                IsCurrentTrackOwner(item) && ReferenceEquals(next,_player) &&
                next.PlaybackSession.PlaybackState == MediaPlaybackState.Playing &&
                item.AudioTracks.Count == 2 && (!captions || CaptionChoices(item,out _).Count == 2) &&
                PlayerTimeline.IsEnabled, 14000);
            next.Pause();
            await Wait("fixture is paused", () => next.PlaybackSession.PlaybackState == MediaPlaybackState.Paused);
            return (next,_localRateOwner!);
        }
        CaptionMode Mode(MediaPlaybackItem owner, string label)
        {
            var choice = CaptionChoices(owner,out _).Single(x => x.Track.Language == label);
            return owner.TimedMetadataTracks.GetPresentationMode(choice.Index);
        }
        static bool IsRate(MediaPlayer owner,double rate) => Math.Abs(owner.PlaybackSession.PlaybackRate-rate) <= .001;
        async Task Direct(FrameworkElement button, string row, Func<bool> applied)
        {
            await ClickAt(Center(button));
            await Wait("direct existing control has its own native flyout", () => _ownedMoreMenu is null && _openChromeMenus == 1 && PopupOpen());
            for (int i = 0; i < 20 && FocusLabel() != row; i++) { Key(0x28); await Task.Delay(48); }
            Need(FocusLabel() == row,"Could not reach the existing direct menu item " + row);
            Key(0x0d);
            await Wait("direct menu action retains actual readback", () => Dismissed() && applied());
        }

        File.WriteAllText(Path.Combine(control,"ready"), Environment.ProcessId.ToString(CultureInfo.InvariantCulture));
        await Wait("exact owned 96-DPI viewport", () => File.Exists(Path.Combine(control,"start")) && Owns() &&
            AppWindow.ClientSize.Width == width && AppWindow.ClientSize.Height == height &&
            PlayerRoot.XamlRoot.RasterizationScale == 1,15000);
        var (player,item) = await Open(captions:true);
        var menu = await More(keyboard:false);
        int audioIndex = item.AudioTracks.SelectedIndex;
        int alt = audioIndex == 1 ? 0 : 1;
        string audio0 = TrackText(item.AudioTracks[0].Label,item.AudioTracks[0].Language,1);
        var audioRows = ((MenuFlyoutSubItem)menu.Items[0]).Items;
        var captionRows = ((MenuFlyoutSubItem)menu.Items[1]).Items;
        var speedRows = ((MenuFlyoutSubItem)menu.Items[2]).Items;
        Need(menu.Items.Count == 5 && audioRows.Count == 2 && captionRows.Count == 3 &&
            ((MenuFlyoutSubItem)menu.Items[0]).Text == "音轨" && ((MenuFlyoutSubItem)menu.Items[1]).Text == "字幕" &&
            ((MenuFlyoutSubItem)menu.Items[2]).Text == "倍速" &&
            speedRows.Select(x => ((MenuFlyoutItem)x).Text).SequenceEqual(new[] {"0.5x","0.75x","1x","1.25x","1.5x","2x","3x"}) &&
            ((ToggleMenuFlyoutItem)audioRows[audioIndex]).IsChecked, "More did not contain only real existing choices");
        await Select(menu,0,alt);
        Need(item.AudioTracks.SelectedIndex == alt && ReferenceEquals(_player,player), "More audio did not update actual native selection");
        Write("actual More audio row selected " + item.AudioTracks[alt].Language);

        menu = await More(keyboard:true);
        var capGroup = (MenuFlyoutSubItem)menu.Items[1];
        int en = capGroup.Items.ToList().FindIndex(x => ((MenuFlyoutItem)x).Text == "en");
        Need(en > 0, "No admitted native English caption choice");
        await Select(menu,1,en);
        Need(Mode(item,"en") == CaptionMode.PlatformPresented && Mode(item,"zh-Hans") == CaptionMode.ApplicationPresented,
            "More caption did not apply actual renderer presentation modes");
        Write("actual captions: en PlatformPresented, zh-Hans ApplicationPresented");

        menu = await More(keyboard:true);
        await Select(menu,2,3);
        await Wait("More rate changed actual WinRT session", () => IsRate(player,1.25));
        Write("actual More rate 1.25x");

        menu = await More(keyboard:true);
        var audioGroup = (MenuFlyoutSubItem)menu.Items[0];
        await ReachMenu(audioGroup);
        Key(0x27);
        await Wait("opened native nested audio", () => audioGroup.Items.Any(x => ReferenceEquals(x,FocusTarget())));
        var before = player.PlaybackSession.Position.TotalMilliseconds;
        int heldAudio = item.AudioTracks.SelectedIndex;
        Key(0x41); // A must not cycle track while menu owns focus.
        Key(0x43); // C must not cycle captions under the nested menu.
        await Task.Delay(100);
        Need(item.AudioTracks.SelectedIndex == heldAudio && Mode(item,"en") == CaptionMode.PlatformPresented,
            "Nested A/C leaked into actual track selection");
        Key(0x20); // Space must stay inside the native menu.
        await Task.Delay(180);
        Need(ReferenceEquals(_player,player) && player.PlaybackSession.PlaybackState == MediaPlaybackState.Paused &&
            Math.Abs(player.PlaybackSession.Position.TotalMilliseconds - before) < 180,
            "Nested menu input leaked to playback");
        // A native menu may use Space to choose the locally focused row. Reevaluate
        // actual tracks from the menu rather than requiring that native Space be swallowed.
        Need(Mode(item,"en") == CaptionMode.PlatformPresented && IsRate(player,1.25),
            "Nested A/C leaked to native caption or rate state");
        if (!Dismissed()) await EscClose();
        Need(ReferenceEquals(_player,player), "Esc closed playback instead of a transient menu");

        menu = await More(keyboard:true);
        await EscClose();
        Need(ReferenceEquals(FocusTarget(),PlayerMore), "Esc did not restore the original real keyboard anchor");
        menu = await More(keyboard:false);
        await ClickAt(new Point(PlayerRoot.ActualWidth * .42,PlayerRoot.ActualHeight * .47));
        await Wait("actual outside pointer dismissal", Dismissed);
        Need(ReferenceEquals(_player,player) && player.PlaybackSession.PlaybackState == MediaPlaybackState.Paused,
            "Outside dismiss changed the local source or pause");

        // Ask the real Slider provider to queue a normal native seek, then open More
        // by genuine pointer input; the ordinary 120ms coalesced commit must survive.
        LocalMoreContextInput.Move(hwnd,Center(PlayerMore),false);
        await Task.Delay(50);
        var sliderPeer = FrameworkElementAutomationPeer.FromElement(PlayerTimeline) ??
            FrameworkElementAutomationPeer.CreatePeerForElement(PlayerTimeline);
        var range = sliderPeer?.GetPattern(PatternInterface.RangeValue) as IRangeValueProvider ??
            throw new InvalidOperationException("Missing real native timeline RangeValue");
        range.SetValue(4200);
        Need(ReferenceEquals(_pendingTimelineOwner,player) && _timelineCommit?.IsRunning == true,"No real pending seek before More");
        LocalMoreContextInput.Click(hwnd);
        await Wait("real More opens during pending seek", () => _ownedMoreMenu is not null && _openChromeMenus == 1);
        await Wait("pending seek survives opening More against actual session",
            () => _pendingTimelineOwner is null && Math.Abs(player.PlaybackSession.Position.TotalMilliseconds-4200) < 170);
        range.SetValue(5700);
        Need(ReferenceEquals(_pendingTimelineOwner,player),"No real pending seek before Esc dismissal");
        await EscClose();
        await Wait("pending seek survives dismissing More against actual session",
            () => _pendingTimelineOwner is null && Math.Abs(player.PlaybackSession.Position.TotalMilliseconds-5700) < 170);
        Write("pending real native 4200/5700ms survives actual open and Esc");

        await Fallback(enable:true,keyboard:false);
        await Fallback(enable:false,keyboard:true);
        await Fallback(enable:true,keyboard:true);
        await Fallback(enable:false,keyboard:false);

        await Direct(PlayerAudio,audio0,() => item.AudioTracks.SelectedIndex == 0);
        await Direct(PlayerCaptions,"关闭字幕",() => Mode(item,"en") == CaptionMode.ApplicationPresented);
        await Direct(OverlayRate,"1x",() => IsRate(player,1));
        LocalMoreContextInput.Move(hwnd,new Point(PlayerRoot.ActualWidth*.4,PlayerRoot.ActualHeight*.5),false);
        Need(Video.Focus(FocusState.Keyboard),"Could not give real keyboard focus back to the video");
        await Wait("no active popup before existing hotkeys", () => VisualTreeHelper.GetOpenPopupsForXamlRoot(PlayerRoot.XamlRoot).Count == 0);
        Key(0x41);
        await Wait("existing A still selects actual alternate audio", () => item.AudioTracks.SelectedIndex == 1);
        Key(0x43);
        await Wait("existing C still selects actual zh caption", () => Mode(item,"zh-Hans") == CaptionMode.PlatformPresented);
        Key(0xdd);
        await Wait("existing ] still changes actual speed", () => IsRate(player,1.25));
        Write("the three direct buttons plus A/C/] still use actual native readback");

        await Fallback(enable:true,keyboard:false);
        menu = await More(keyboard:true);
        var stale = player;
        var fresh = await Open(captions:false);
        await Wait("source replacement closes only owned More, resets fallback and loses previous source",
            () => Dismissed() && !ReferenceEquals(stale,_player) && !_useSystemTransport &&
            !Video.AreTransportControlsEnabled && PlayerBottom.Visibility == Visibility.Visible && IsRate(fresh.Player,1));
        Need(CaptionChoices(fresh.Item, out _).Count == 0, "Expected the fresh source to have no admitted captions.");
        menu = await More(keyboard:true);
        Need(menu.Items[1] is MenuFlyoutItem { IsEnabled:false } noCaptions &&
            noCaptions.Text == "字幕 · 当前没有字幕轨道",
            "A no-caption source advertised a fake selectable action");
        await EscClose();
        Write("stale More lease closed on real source swap, fallback reset and empty subtitles honest");
        Key(0x1b);
        await Wait("real Esc after menu dismiss retires source normally",
            () => _player is null && PlayerMore.Visibility == Visibility.Collapsed && Dismissed());
        File.WriteAllText(Path.Combine(control,"result"),Environment.ProcessId.ToString(CultureInfo.InvariantCulture));
    }
}
#endif
