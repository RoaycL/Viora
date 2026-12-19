#if DEBUG
using System;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
using Windows.System;
using Client = Viora.WinUI.ProviderDiscovery.HttpsProvider;

namespace Viora.WinUI;

internal sealed class FixtureDetailPlay(
    Button play, TextBlock status, Func<bool> attached, Action expire)
{
    internal Button Play { get; } = play;
    internal string StatusText => status.Text;
    internal bool Attached() => attached();
    internal void Expire() => expire();

    internal void ShowStatus(string? message)
    {
        status.Text = message ?? string.Empty;
        status.Visibility = message is null ? Visibility.Collapsed : Visibility.Visible;
    }
}

internal sealed partial class HttpsFixtureCatalog
{
    private FixtureDetailPlay? _playingDetail;

    private async Task PlayHomeDetailAsync(Client.Account account, Client.CatalogEntry entry, FixtureDetailPlay detail)
    {
        if (_closed || !_launch.HomeSmoke || _player is not null || _playingDetail is not null ||
            !detail.Play.IsEnabled || !detail.Attached() ||
            !_client.CanOfferCatalogVersion(account, entry)) return;

        // This is the explicit confirmation. Visibility never mints a version
        // and only the existing PlayAsync path is allowed to perform metadata/Range.
        ClearVersion(account);
        _playingDetail = detail;
        try
        {
            var version = _version = _client.OfferCatalogVersion(account, entry);
            await PlayAsync(account, version, detail.Play, detail.Play, detail: detail);
        }
        catch (Client.Failure)
        {
            if (detail.Attached() && !_client.OwnsCatalogEntry(account, entry)) detail.Expire();
        }
        finally
        {
            if (ReferenceEquals(_playingDetail, detail) && _player is null)
            {
                _playingDetail = null;
                ClearVersion(account);
                if (detail.Attached())
                {
                    if (!_client.OwnsCatalogEntry(account, entry)) detail.Expire();
                    else if (!detail.Play.IsEnabled)
                    {
                        detail.Play.IsEnabled = true;
                        detail.ShowStatus("没有打开测试播放器，请重试。");
                    }
                }
            }
        }
    }

    private void ReturnFromHomeDetailPlay(Client.Account account, Client.CatalogVersion version,
        FixtureDetailPlay detail, CancellationToken token)
    {
        if (!ReferenceEquals(_playingDetail, detail)) return;
        _playingDetail = null;
        ClearVersion(account);
        if (!IsActive(token) || !detail.Attached()) return;
        if (!_client.OwnsCatalogEntry(account, version.Item))
        {
            detail.Expire();
            return;
        }

        detail.ShowStatus(null);
        detail.Play.IsEnabled = true;
        _host.Activate();
        _host.DispatcherQueue.TryEnqueue(() =>
        {
            if (_player is null && IsActive(token) && detail.Attached() &&
                _client.OwnsCatalogEntry(account, version.Item))
                detail.Play.Focus(FocusState.Keyboard);
        });
    }

    private void RetireHomeDetailPlay(Client.Account account, FixtureDetailPlay detail)
    {
        if (!ReferenceEquals(_playingDetail, detail)) return;
        _playingDetail = null;
        if (_closed) return;
        Begin();
        ClearVersion(account);
        _player?.Close();
    }
}

internal sealed partial class ShellWindow
{
    private sealed record FixtureDetailOwner(HttpsFixtureCatalog.HomeSelection Selection,
        LegacyDetailSurface Detail, FixtureDetailPlay Context)
    {
        internal Button Play => Context.Play;
    }

    private FixtureDetailOwner? _fixtureDetailPlay;

    private LegacyDetailSurface MakeFixtureDetailWithPlay(HttpsFixtureCatalog.HomeSelection selection,
        Client.CatalogEntry entry, ImageSource? wallpaper, Brush fallback, Button close, TextBlock below)
    {
        var status = new TextBlock { TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed };
        AutomationProperties.SetLiveSetting(status, AutomationLiveSetting.Polite);
        FixtureDetailPlay? context = null;
        var action = MakeWelcomeAction("播放", Symbol.Play, enabled: true);
        action.Button.Click += async (_, _) =>
        {
            if (context is not null) await selection.PlayDetailAsync(entry, context);
        };
        AutomationProperties.SetAutomationId(action.Button, "SyntheticHomeDetailPlay");
        action.Button.IsEnabledChanged += (_, _) => PaintWelcomeAction(action);
        var row = new StackPanel { Orientation = Orientation.Horizontal };
        row.Children.Add(action.Button);
        row.Children.Add(close);
        var actions = new StackPanel();
        actions.Children.Add(row);
        actions.Children.Add(status);
        var surface = new LegacyDetailSurface(wallpaper, fallback, entry.Label, actions, below);
        void Layout()
        {
            double s = ShellLayout.Scale(surface.XamlRoot?.Size.Width ?? surface.ActualWidth);
            action.Button.Height = 76 * s; // v0.17.8 desktop PillButton large
            action.Button.CornerRadius = new CornerRadius(38 * s);
            action.Button.BorderThickness = new Thickness(s);
            action.Button.Padding = new Thickness(28 * s, 0, 40 * s, 0);
            action.Content.Spacing = 12 * s;
            action.Glyph.Width = action.Glyph.Height = 32 * s;
            action.Label.FontSize = 26 * s;
            action.Label.FontFamily = ChromeBold;
            action.Label.FontWeight = new() { Weight = 700 };
            row.Spacing = 20 * s;
            actions.Spacing = 8 * s;
            PaintWelcomeAction(action);
        }
        surface.Loaded += (_, _) => Layout();
        surface.SizeChanged += (_, _) => Layout();

        bool Attached() => !_exiting && _selected == ShellPage.Home && context is not null &&
            ReferenceEquals(_verifiedFixtureHome, selection) && ReferenceEquals(_fixtureDetailPlay?.Context, context) &&
            ReferenceEquals(_populatedDetail, surface) && _root.Children.Contains(surface) &&
            surface is { IsLoaded: true, Visibility: Visibility.Visible } && action.Button.IsLoaded;
        context = new FixtureDetailPlay(action.Button, status, Attached,
            () => { if (Attached()) SelectPage(ShellPage.Library); });
        _fixtureDetailPlay = new FixtureDetailOwner(selection, surface, context);
        return surface;
    }

    private void PressFixtureDetailKey(VirtualKey key) =>
        SendOwnedHomeKeyboard([FixtureKey(key, 0), FixtureKey(key, 2)], [FixtureKey(key, 2)]);

    private async Task VerifyHeldFixtureDetailRetirementAsync(FixtureDetailOwner owner,
        Func<string, Func<bool>, Task> wait)
    {
        await wait("initial owned Detail Play focus for held metadata", () =>
            owner.Context.Attached() && owner.Play.FocusState == FocusState.Keyboard);
        PressFixtureDetailKey(VirtualKey.Enter);
        await wait("held metadata in flight without player or source", () =>
            owner.Selection.PlaybackProbe is (null, null, 1) && !owner.Selection.HasMediaSource && !owner.Play.IsEnabled);
        // The loopback harness independently requires a wire RequestAborted
        // on this exact response; the first attempt may not reach even one Range.
        await Task.Delay(650);
        if (owner.Selection.PlaybackProbe is not (null, null, 1) || owner.Selection.HasMediaSource || owner.Play.IsEnabled)
            throw new InvalidOperationException("Held metadata reached the player before Back.");
    }

    private async Task VerifyFixtureActivationFailureAsync(FixtureDetailOwner owner,
        Func<string, Func<bool>, Task> wait)
    {
        await wait("fresh Detail Play focus after the retired attempt", () =>
            owner.Context.Attached() && owner.Play.FocusState == FocusState.Keyboard);
        PressFixtureDetailKey(VirtualKey.Enter);
        await wait("failed activation retired its player and source and left a retryable action", () =>
            owner.Selection.PlaybackProbe is (null, { IsFaulted: true }, 2) && !owner.Selection.HasMediaSource &&
            owner.Context.Attached() && owner.Play.IsEnabled && owner.Context.StatusText == "无法打开测试播放器。");
        try
        {
            await owner.Selection.PlaybackProbe.Frame!;
            throw new InvalidOperationException("The failed activation unexpectedly produced a frame.");
        }
        catch (InvalidOperationException ex) when (ex.Message == "The fixture Detail player did not open.") { }
        if (!owner.Play.Focus(FocusState.Keyboard))
            throw new InvalidOperationException("The failed activation left the Play button unreachable.");
    }

    private async Task VerifyFixtureDetailPlayAsync(FixtureDetailOwner owner,
        Func<string, Func<bool>, Task> wait, bool mouse, int previousRequests)
    {
        if (_syntheticLaunch is not { HomePlaySmoke: true }) throw new InvalidOperationException("Non-hosted Detail play test.");
        RateSmokeInput.RequireHostedProcess();
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        var play = owner.Play;
        var original = owner.Detail;
        var selection = owner.Selection;
        bool FocusedPlay() => owner.Context.Attached() && play is { IsLoaded: true, IsEnabled: true,
            FocusState: FocusState.Keyboard } && ReferenceEquals(_populatedDetail, original) &&
            ReferenceEquals(FocusManager.GetFocusedElement(original.XamlRoot), play);
        await wait("initial Detail Play keyboard focus", FocusedPlay);
        if (AutomationProperties.GetName(play) != "播放" || AutomationProperties.GetAutomationId(play) != "SyntheticHomeDetailPlay" ||
            Math.Abs(play.ActualHeight - 76 * ShellLayout.Scale(original.XamlRoot.Size.Width)) > 1)
            throw new InvalidOperationException("The supported Detail is missing the legacy large Play pill.");

        int keyEvents = 0, clickEvents = 0;
        KeyEventHandler onKey = (_, x) => { if (x.Key == VirtualKey.Enter) ++keyEvents; };
        RoutedEventHandler onClick = (_, _) => ++clickEvents;
        play.AddHandler(UIElement.KeyDownEvent, onKey, handledEventsToo: true);
        play.Click += onClick;
        try
        {
            await ConfirmAndDecode();
        }
        finally
        {
            play.RemoveHandler(UIElement.KeyDownEvent, onKey);
            play.Click -= onClick;
        }

        async Task ConfirmAndDecode()
        {
            var before = selection.PlaybackProbe;
            if (before.Window is not null || before.Requests != previousRequests || !FocusedPlay())
                throw new InvalidOperationException("Playback started without an exact confirmation.");
            if (!mouse)
            {
                PressFixtureDetailKey(VirtualKey.Enter);
            }
            else
            {
                var center = play.TransformToVisual(_root).TransformPoint(new Point(play.ActualWidth / 2, play.ActualHeight / 2));
                MoveFixtureHomePointer(center); // enforces foreground/client and actual point ownership
                if (!RateSmokeInput.OwnsForeground(hwnd))
                    throw new InvalidOperationException("The real Detail click was not directed to this test window.");
                static FixtureHomeInput Button(uint flags) => new() { Value = new FixtureHomeInputValue
                    { Mouse = new FixtureHomeMouse { Flags = flags } } };
                int size = Marshal.SizeOf<FixtureHomeInput>();
                var sent = FixtureHomeSendInput(2, [Button(0x0002), Button(0x0004)], size);
                if (sent != 2)
                {
                    if (sent == 1 && RateSmokeInput.OwnsForeground(hwnd))
                        _ = FixtureHomeSendInput(1, [Button(0x0004)], size);
                    throw new InvalidOperationException("The hosted desktop rejected the owned Detail click.");
                }
            }

            try
            {
                await wait("explicit Detail confirmation launches a distinct owned player", () =>
                {
                    var state = selection.PlaybackProbe;
                    return state.Window is { } player && state.Frame is not null && !ReferenceEquals(state.Frame, before.Frame) &&
                        state.Requests == previousRequests + 1 && !play.IsEnabled && player.AppWindow.IsVisible &&
                        WinRT.Interop.WindowNative.GetWindowHandle(player) is var handle &&
                        handle != IntPtr.Zero && handle != hwnd;
                });
            }
            catch (TimeoutException)
            {
                var current = selection.PlaybackProbe;
                throw new TimeoutException($"Detail confirmation failed (mouse={mouse}, keys={keyEvents}, clicks={clickEvents}, " +
                    $"requests={current.Requests}, window={current.Window is not null}, frame={current.Frame?.Status}, " +
                    $"attached={owner.Context.Attached()}, current={selection.CurrentBatch}, " +
                    $"enabled={play.IsEnabled}, status={owner.Context.StatusText}).");
            }
            var running = selection.PlaybackProbe;
            await running.Frame!.WaitAsync(TimeSpan.FromSeconds(15));
            running.Window!.CatalogSmokeCloseFile();
            await wait("player close returns to the same Detail Play via keyboard focus", () =>
                selection.PlaybackProbe.Window is null && FocusedPlay());
            if (running.Window.CatalogStopReport is not null)
                throw new InvalidOperationException("A Detail playback wrote progress without an owned resume.");
            if (previousRequests == 0)
                Console.WriteLine(mouse ? "viora_https_winui_home_detail_play_mouse=passed"
                    : "viora_https_winui_home_detail_play_keyboard=passed");
        }
    }

    private void RetireFixtureDetailPlay(LegacyDetailSurface detail)
    {
        if (_fixtureDetailPlay is not { } owner || !ReferenceEquals(owner.Detail, detail)) return;
        _fixtureDetailPlay = null;
        owner.Selection.RetireDetailPlay(owner.Context);
    }
}
#endif
