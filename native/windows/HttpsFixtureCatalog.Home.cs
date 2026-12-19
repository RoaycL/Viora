#if DEBUG
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using VirtualKey = Windows.System.VirtualKey;
using Client = Viora.WinUI.ProviderDiscovery.HttpsProvider;
using Preview = Viora.WinUI.HomePreviewTiming<Viora.WinUI.ProviderDiscovery.HttpsProvider.CatalogEntry, Microsoft.UI.Xaml.Media.ImageSource>;

namespace Viora.WinUI;

internal sealed partial class HttpsFixtureCatalog
{
    private const int HomeRowLimit = 8;
    private Button? _showFixtureHome;

    // This handoff owns the exact catalog objects returned by an admitted list
    // transaction. Labels, titles or IDs alone cannot reopen an expired row.
    internal sealed class HomeSelection(HttpsFixtureCatalog owner, Client.Account account, Client.CatalogEntry[] entries)
    {
        internal HttpsFixtureCatalog Owner { get; } = owner;
        internal IReadOnlyList<Client.CatalogEntry> Entries { get; } = Array.AsReadOnly(entries);
        internal bool Current(Client.CatalogEntry entry) =>
            !Owner._closed && ReferenceEquals(Owner._account, account) && Owner._client.OwnsCatalogEntry(account, entry);
        internal bool CurrentBatch => Entries.Count != 0 && Entries.All(Current);

        internal bool CanPlayDetail(Client.CatalogEntry entry) =>
            Current(entry) && Owner._client.CanOfferCatalogVersion(account, entry);

        internal Task PlayDetailAsync(Client.CatalogEntry entry, FixtureDetailPlay context) =>
            Current(entry) ? Owner.PlayHomeDetailAsync(account, entry, context) : Task.CompletedTask;

        internal void RetireDetailPlay(FixtureDetailPlay context) => Owner.RetireHomeDetailPlay(account, context);

        internal (PlayerWindow? Window, Task? Frame, int Requests) PlaybackProbe =>
            (Owner._player, Owner._frame?.Task, Owner._metadataRequests);

        internal bool HasMediaSource => Owner._source is not null;

        internal Task<byte[]?> ReadBackdropAsync(Client.CatalogEntry entry, CancellationToken cancel)
        {
            if (!Current(entry)) throw new Client.Failure(Client.Reason.Stale);
            return Owner._client.ReadHomeArtworkAsync(account, entry, Client.HomeArtworkRole.Backdrop, cancel);
        }
    }

    private void OfferFixtureHome(Client.Account account, IReadOnlyList<Client.CatalogEntry> admitted)
    {
        if (!_launch.HomeSmoke || _host is not ShellWindow shell || admitted.Count == 0) return;
        var selection = new HomeSelection(this, account, admitted.Take(HomeRowLimit).ToArray());
        if (!selection.CurrentBatch) return;
        var control = _showFixtureHome = new Button { Content = "在首页预览此片库" };
        AutomationProperties.SetAutomationId(control, "SyntheticCatalogHome");
        control.Click += (_, _) =>
        {
            if (_player is not null || !ReferenceEquals(control, _showFixtureHome) ||
                !control.IsLoaded || !_rows.Children.Contains(control) || !selection.CurrentBatch) return;
            Begin(); // retire view-level work, not the verified account/list.
            ClearVersion(account);
            shell.OpenVerifiedFixtureHome(selection);
        };
        _rows.Children.Add(control);
    }

    private Task VerifyFixtureHomeAsync()
    {
        if (_host is not ShellWindow shell || _showFixtureHome is not { } control)
            throw new InvalidOperationException("The admitted catalog did not offer its explicit Home entry.");
        return shell.VerifyFixtureHomeHandoffAsync(this, control);
    }
}

internal sealed partial class ShellWindow
{
    private const string FixtureRecentLibraryHeading = "最近入库";
    private HttpsFixtureCatalog.HomeSelection? _verifiedFixtureHome;
    private FixtureBackdrop? _fixtureBackdrop;

    // All state is dispatcher-owned. Retire stale work before using its
    // result, and coalesce any replacement waiting behind a draining decode.
    private sealed class FixtureBackdrop(HttpsFixtureCatalog.HomeSelection selection, LegacyHomePoster[] cards,
        DispatcherQueueTimer timer)
    {
        internal HttpsFixtureCatalog.HomeSelection Selection { get; } = selection;
        internal LegacyHomePoster[] Cards { get; } = cards;
        internal Preview Timing { get; } = new(TimeProvider.System, selection.Entries[0], null, entry => entry.HasBackdrop);
        internal DispatcherQueueTimer Timer { get; } = timer;
        internal LegacyPopulatedHomeSurface? Surface;
        internal Action? DisconnectTimer;
        internal Action? DisconnectPointer;
        internal Button? PointerRegion;
        internal bool PointerMode;
        internal bool KeyboardOutsideCards;
        internal long InputRevision;
        internal Windows.Foundation.Point? LastPointerPosition;
        internal long PointerChangedAt;
        internal Preview.Presentation? Applied;
        internal Preview.ArtworkRequest? Queued;
        internal bool Working;

        internal int IndexOf(Client.CatalogEntry entry)
        {
            for (int i = 0; i < Selection.Entries.Count; i++)
                if (ReferenceEquals(Selection.Entries[i], entry)) return i;
            return -1;
        }
    }

    // The transition explicitly transfers ownership from the Library to Home.
    // Other navigation or window shutdown retires the fixture, including Back.
    internal void OpenVerifiedFixtureHome(HttpsFixtureCatalog.HomeSelection selection)
    {
        if (_exiting || _selected != ShellPage.Library || _syntheticLaunch is not { HomeSmoke: true } ||
            !ReferenceEquals(_syntheticCatalog, selection.Owner) || _verifiedFixtureHome is not null ||
            !selection.CurrentBatch) return;

        var fallback = Brush(0xFF172336);
        var cards = new LegacyHomePoster[selection.Entries.Count];
        var timer = DispatcherQueue.CreateTimer();
        timer.IsRepeating = false;
        var backdrop = new FixtureBackdrop(selection, cards, timer);
        for (int i = 0; i < cards.Length; i++)
        {
            int index = i;
            var entry = selection.Entries[index];
            void Open() => OpenVerifiedFixtureDetail(selection, entry, index, fallback);
            // The feed supplied no synopsis, playback state or source count.
            // The selected hero can add a verified backdrop after mount.
            cards[i] = new LegacyHomePoster(new LegacyPoster(entry.Label, null, null, fallback, null, Open,
                Preview: () => SelectFixtureBackdrop(backdrop, index)),
                new LegacyHomeSpotlight(entry.Label, null, null, fallback, Open, SourceBadge: FixtureRecentLibraryHeading));
        }

        var home = new LegacyPopulatedHomeSurface(cards[0].Spotlight,
            [new LegacyHomeRail(FixtureRecentLibraryHeading, cards)], deferSpotlight: true);
        _syntheticCatalog = null;
        try
        {
            Show(ShellPage.Home);
            _verifiedFixtureHome = selection;
            _fixtureBackdrop = backdrop;
            backdrop.Surface = home;
            backdrop.Applied = backdrop.Timing.Visible; // the mounted surface already shows the initial fallback
            timer.Tick += Tick;
            backdrop.DisconnectTimer = () => timer.Tick -= Tick;
            void Tick(DispatcherQueueTimer sender, object args) => AdvanceFixtureBackdrop(backdrop);
            home.EnableFixtureKeyboardReveal(() => CanPaintFixtureBackdrop(backdrop));
            MountPopulatedHome(home);
            backdrop.DisconnectPointer = BindFixtureHomePointer(backdrop, home);
            var before = FocusManager.GetFocusedElement(_root.XamlRoot);
            void RestoreFocus()
            {
                if (OwnsVerifiedFixtureHome(selection) && home.IsLoaded &&
                    _root.XamlRoot is { } root && ReferenceEquals(before, FocusManager.GetFocusedElement(root)))
                    home.FocusFirstPoster(FocusState.Programmatic);
            }
            if (!home.IsLoaded)
            {
                home.Loaded += Loaded;
                void Loaded(object sender, RoutedEventArgs args)
                {
                    home.Loaded -= Loaded;
                    RestoreFocus();
                }
            }
            else RestoreFocus();
        }
        catch
        {
            _verifiedFixtureHome = null;
            _fixtureBackdrop = null;
            DeactivateFixtureBackdrop(backdrop);
            backdrop.DisconnectTimer?.Invoke();
            backdrop.DisconnectPointer?.Invoke();
            selection.Owner.Dispose();
            throw;
        }
    }

    private bool OwnsVerifiedFixtureHome(HttpsFixtureCatalog.HomeSelection selection) =>
        !_exiting && _selected == ShellPage.Home && ReferenceEquals(_verifiedFixtureHome, selection) &&
        _populatedHome is not null && selection.CurrentBatch;

    private void RetireVerifiedFixtureHome()
    {
        var retired = _verifiedFixtureHome;
        _verifiedFixtureHome = null;
        var backdrop = _fixtureBackdrop;
        _fixtureBackdrop = null;
        if (backdrop is not null)
        {
            DeactivateFixtureBackdrop(backdrop);
            backdrop.DisconnectTimer?.Invoke();
            backdrop.DisconnectPointer?.Invoke();
        }
        retired?.Owner.Dispose();
    }

    private bool CanPaintFixtureBackdrop(FixtureBackdrop backdrop) =>
        ReferenceEquals(_fixtureBackdrop, backdrop) && OwnsVerifiedFixtureHome(backdrop.Selection) &&
        ReferenceEquals(_populatedHome, backdrop.Surface) &&
        backdrop.Surface is { IsLoaded: true, Visibility: Visibility.Visible } && _populatedDetail is null;

    private static void DeactivateFixtureBackdrop(FixtureBackdrop backdrop)
    {
        backdrop.Surface?.CancelFixtureKeyboardReveal();
        backdrop.Timer.Stop();
        backdrop.Queued = null;
        ++backdrop.InputRevision;
        backdrop.LastPointerPosition = null;
        backdrop.PointerRegion = null;
        backdrop.PointerMode = false;
        backdrop.KeyboardOutsideCards = false;
        backdrop.Timing.SetPointerMode(false);
        backdrop.Timing.SetActive(false);
    }

    private void SelectFixtureBackdrop(FixtureBackdrop backdrop, int index)
    {
        if (!CanPaintFixtureBackdrop(backdrop)) return;
        // WinUI can project the previous input modality onto a programmatic
        // Focus call. Only routed keyboard input (or an actual mouse move)
        // transfers a pointer-owned or paused preview, never a bare GotFocus.
        if (backdrop.PointerMode || backdrop.KeyboardOutsideCards) return;
        backdrop.Timing.SetActive(true); // a restored tile focus may follow Detail
        backdrop.Timing.Focus(backdrop.Selection.Entries[index]);
        AdvanceFixtureBackdrop(backdrop);
    }

    private void AdvanceFixtureBackdrop(FixtureBackdrop backdrop)
    {
        if (!CanPaintFixtureBackdrop(backdrop)) return;
        if (backdrop.Timing.Pump() is { } request)
            backdrop.Queued = request;
        if (backdrop.Queued is { Token.IsCancellationRequested: true }) backdrop.Queued = null;
        PublishFixtureBackdrop(backdrop);
        if (!backdrop.Working && backdrop.Queued is not null)
            _ = ReadFixtureBackdropAsync(backdrop);
    }

    private void PublishFixtureBackdrop(FixtureBackdrop backdrop)
    {
        if (!CanPaintFixtureBackdrop(backdrop)) return;
        var visible = backdrop.Timing.Visible;
        if (!ReferenceEquals(backdrop.Applied, visible))
        {
            int index = backdrop.IndexOf(visible.Target);
            if (index >= 0 && backdrop.Surface!.TryPresentSpotlight(backdrop.Cards[index].Spotlight, visible.Artwork))
                backdrop.Applied = visible;
        }

        backdrop.Timer.Stop();
        if (backdrop.Timing.TimeUntilNextEvent is { } due)
        {
            backdrop.Timer.Interval = due > TimeSpan.Zero ? due : TimeSpan.FromMilliseconds(1);
            backdrop.Timer.Start();
        }
    }

    private async Task ReadFixtureBackdropAsync(FixtureBackdrop backdrop)
    {
        backdrop.Working = true;
        try
        {
            while (CanPaintFixtureBackdrop(backdrop) && backdrop.Queued is { } request)
            {
                backdrop.Queued = null;
                var token = request.Token;
                if (token.IsCancellationRequested) continue;
                bool Current() => !token.IsCancellationRequested && CanPaintFixtureBackdrop(backdrop) &&
                    backdrop.Selection.Current(request.Target);

                ImageSource? artwork = null;
                try
                {
                    var bytes = await backdrop.Selection.ReadBackdropAsync(request.Target, token);
                    if (bytes is not null && Current())
                        artwork = await HomeArtworkDecoder.DecodeAsync(bytes, Client.HomeArtworkRole.Backdrop, token);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { }
                catch (Client.Failure)
                {
                    if (!_exiting && ReferenceEquals(_fixtureBackdrop, backdrop) && !backdrop.Selection.CurrentBatch)
                        SelectPage(ShellPage.Library); // never leave the expired synthetic catalog visible
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    Console.Error.WriteLine($"Synthetic Home backdrop failed: {ex.GetType().Name} (0x{ex.HResult:X8}).");
                }

                // Complete validates this exact ticket. Old scope, old focus
                // and canceled decoding must not replace a current presentation.
                if (Current() && backdrop.Timing.Complete(request, artwork))
                    PublishFixtureBackdrop(backdrop);
            }
        }
        finally { backdrop.Working = false; }
    }

    private void OpenVerifiedFixtureDetail(HttpsFixtureCatalog.HomeSelection selection,
        Client.CatalogEntry entry, int index, Brush fallback)
    {
        if (!OwnsVerifiedFixtureHome(selection) || !selection.Current(entry) ||
            (uint)index >= (uint)selection.Entries.Count || !ReferenceEquals(selection.Entries[index], entry) ||
            _populatedHome is not { } home || _populatedDetail is not null ||
            _root.XamlRoot is not { } root ||
            FocusManager.GetFocusedElement(root) is not Control control || !IsDescendant(control, home)) return;

        ImageSource? wallpaper = null;
        if (_fixtureBackdrop is { } backdrop)
        {
            // Transfer an already painted, owned image, not a candidate,
            // timed-out fallback, or a different item with the same title.
            if (ReferenceEquals(backdrop.Selection, selection) && ReferenceEquals(home.XamlRoot, root) &&
                _root.Children.Contains(home) && CanPaintFixtureBackdrop(backdrop) &&
                backdrop.Applied is { ArtworkPending: false, Artwork: { } painted } applied &&
                ReferenceEquals(applied, backdrop.Timing.Visible) && ReferenceEquals(applied.Target, entry))
                wallpaper = painted;
            DeactivateFixtureBackdrop(backdrop);
        }
        if (!selection.Current(entry)) return;
        bool canPlay = selection.CanPlayDetail(entry);
        // The measured capsule is the action on Back-only Detail. Leave the
        // existing Play row and its Back sibling in their original layout.
        var close = canPlay ? new Button { Content = "返回首页" } : LegacyDetailSurface.MakeBackAction(AppWindow.Id);
        close.Click += (_, _) => ClosePopulatedDetail();
        var below = new TextBlock { Text = entry.Kind == "Series" ? "剧集 · 只读片库" : "电影 · 只读片库" };
        var detail = canPlay
            ? MakeFixtureDetailWithPlay(selection, entry, wallpaper, fallback, close, below)
            : new LegacyDetailSurface(wallpaper, fallback, entry.Label, close, below);
        AutomationProperties.SetAutomationId(detail, $"SyntheticHomeDetail-{index}");
        OpenPopulatedDetail(detail, _fixtureDetailPlay is { } owner && ReferenceEquals(owner.Detail, detail) ? owner.Play : close);
    }

    internal async Task VerifyFixtureHomeHandoffAsync(HttpsFixtureCatalog owner, Button control)
    {
        static void Invoke(Button button) =>
            ((IInvokeProvider)new ButtonAutomationPeer(button).GetPattern(PatternInterface.Invoke)).Invoke();

        static IEnumerable<Button> OwnedCards(DependencyObject node)
        {
            if (node is Button button && AutomationProperties.GetName(button) is "夜航" or "星图")
                yield return button;
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++)
                foreach (var child in OwnedCards(VisualTreeHelper.GetChild(node, i))) yield return child;
        }

        static IEnumerable<TextBlock> MountedText(DependencyObject node)
        {
            if (node is TextBlock { IsLoaded: true, Visibility: Visibility.Visible, ActualWidth: > 0, ActualHeight: > 0 } text)
                yield return text;
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++)
                foreach (var child in MountedText(VisualTreeHelper.GetChild(node, i))) yield return child;
        }

        static bool HasLegacyLibraryCopy(LegacyPopulatedHomeSurface surface)
        {
            var text = MountedText(surface).ToArray();
            return text.Count(t => t.Text == "最近入库" && AutomationProperties.GetHeadingLevel(t) == AutomationHeadingLevel.Level2) == 1 &&
                text.Count(t => t.Text == "最近入库" && AutomationProperties.GetAutomationId(t) == "HomeSpotlightSourceBadge") == 1 &&
                !text.Any(t => t.Text == "最近添加");
        }

        async Task WaitFor(string stage, Func<bool> ready)
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            while (!ready())
            {
                if (_exiting || clock.Elapsed > TimeSpan.FromSeconds(4)) throw new TimeoutException(stage);
                await Task.Delay(30);
            }
        }

        if (!ReferenceEquals(_syntheticCatalog, owner) || _selected != ShellPage.Library || _verifiedFixtureHome is not null)
            throw new InvalidOperationException("Admitted rows changed Home before explicit opt-in.");
        await WaitFor("verified catalog Home entry", () => control.IsLoaded);
        Invoke(control);
        await WaitFor("fixture catalog mounted on actual Home", () =>
            _populatedHome is { IsLoaded: true } && _selected == ShellPage.Home &&
            ReferenceEquals(_verifiedFixtureHome?.Owner, owner));
        var home = _populatedHome!;
        var selection = _verifiedFixtureHome!;
        Button[] buttons = [];
        await WaitFor("fixture titles in both catalog pages on Home", () =>
        {
            buttons = OwnedCards(home).ToArray();
            return buttons.Length == 3 && buttons.All(x => x.IsLoaded);
        });
        if (_syntheticCatalog is not null || !selection.CurrentBatch ||
            !selection.Entries.Select(x => x.Label).SequenceEqual(["夜航", "星图", "夜航"]) ||
            !buttons.Select(AutomationProperties.GetName).SequenceEqual(selection.Entries.Select(x => x.Label)) ||
            ReferenceEquals(selection.Entries[0], selection.Entries[2]))
            throw new InvalidOperationException("Home did not preserve the exact admitted row order and identity.");

        await WaitFor("legacy copy on the mounted catalog Home row and initial hero", () => HasLegacyLibraryCopy(home));
        if (_fixtureBackdrop is not { } preview || !selection.Entries[1].HasBackdrop ||
            !selection.Entries[2].HasBackdrop || !buttons[1].Focus(FocusState.Keyboard) ||
            !buttons[2].Focus(FocusState.Keyboard))
            throw new InvalidOperationException("Rapid successive Home tile focus was not accepted.");
        // Both rows advertise images; the strict fixture admits only row 2's
        // exact GET. A transient row 1 must not fetch or change title/action.
        if (!ReferenceEquals(preview.Timing.Visible.Target, selection.Entries[0]) ||
            preview.Timing.Visible.Artwork is not null || preview.Queued is not null)
            throw new InvalidOperationException("Home committed a transient focus before it settled.");

        // The owned JPEG is blue/teal; at the protected upper-right screen
        // point the actual Home wallpaper is teal after WinUI composition.
        bool Pixel(bool artwork)
        {
            if (!TryReadOwnedHomePixel(out uint pixel)) return false;
            int r = (int)(pixel & 255), g = (int)((pixel >> 8) & 255), b = (int)((pixel >> 16) & 255);
            return artwork ? g > 110 && b > 65 && g > b + 22 && r < 70
                : r is >= 8 and <= 45 && g > r + 5 && b > g + 7 && b < 85;
        }
        await WaitFor("selected catalog backdrop in the visible Home hero", () =>
            ReferenceEquals(preview.Applied?.Target, selection.Entries[2]) &&
            preview.Applied?.Artwork is not null && Pixel(artwork: true));
        if (!ReferenceEquals(FocusManager.GetFocusedElement(home.XamlRoot), buttons[2]))
            throw new InvalidOperationException("Backdrop publication stole focus from the selected card.");
        if (!HasLegacyLibraryCopy(home))
            throw new InvalidOperationException("Selecting the second same-title item lost the focused hero's legacy source badge.");

        if (preview.Applied is not { ArtworkPending: false, Artwork: { } committedImage } committed ||
            !ReferenceEquals(committed, preview.Timing.Visible))
            throw new InvalidOperationException("The selected Home image was not a committed presentation.");

        OpenVerifiedFixtureDetail(selection, selection.Entries[0], 2, Brush(0xFF172336));
        if (_populatedDetail is not null)
            throw new InvalidOperationException("A same-name item with another row's index opened Detail.");

        bool Detail(int index, ImageSource? expected)
        {
            if (_populatedDetail is not { IsLoaded: true, Visibility: Visibility.Visible } detail ||
                home.Visibility != Visibility.Collapsed || detail.XamlRoot != home.XamlRoot ||
                AutomationProperties.GetAutomationId(detail) != $"SyntheticHomeDetail-{index}") return false;
            var image = detail.Children.OfType<Image>().SingleOrDefault();
            bool hasPlay = _fixtureDetailPlay is { Play.IsLoaded: true, Play.IsEnabled: true } play &&
                ReferenceEquals(play.Detail, detail);
            return hasPlay == (index == 2) && (expected is null ? image is null
                : image is { IsLoaded: true, ActualWidth: > 0, ActualHeight: > 0 } && ReferenceEquals(image.Source, expected)) &&
                Pixel(artwork: expected is not null);
        }

        void BackTo(int index)
        {
            if (!ClosePopulatedDetail() || !ReferenceEquals(FocusManager.GetFocusedElement(home.XamlRoot), buttons[index]))
                throw new InvalidOperationException("Leaving fixture detail did not restore the exact Home tile.");
        }

        Invoke(buttons[2]);
        await WaitFor("matching Detail renders the committed Home image", () => Detail(2, committedImage));
        if (selection.PlaybackProbe is not (null, null, 0))
            throw new InvalidOperationException("Opening Detail must not prefetch a metadata request or a player.");
        if (_syntheticLaunch is { HomePlaySmoke: true } playLaunch)
        {
            var opened = _fixtureDetailPlay ?? throw new InvalidOperationException("The exact test version has no Play action.");
            int previousRequests = 0;
            if (playLaunch.HomePlayLifecycleSmoke)
            {
                await VerifyHeldFixtureDetailRetirementAsync(opened, WaitFor);
                await BackFromPlayProbe();
                await selection.PlayDetailAsync(selection.Entries[2], opened.Context);
                if (selection.PlaybackProbe.Requests != 1 || selection.PlaybackProbe.Window is not null ||
                    selection.HasMediaSource || selection.PlaybackProbe.Frame is not null)
                    throw new InvalidOperationException("Retired metadata published a player, source or frame.");
                Invoke(buttons[2]);
                await WaitFor("reopened exact Detail after retired metadata", () => Detail(2, committedImage));
                var fresh = _fixtureDetailPlay ?? throw new InvalidOperationException("Retry has no fresh Detail owner.");
                if (ReferenceEquals(opened.Context, fresh.Context))
                    throw new InvalidOperationException("Retry reused the retired Detail context.");
                opened = fresh;
                await VerifyFixtureActivationFailureAsync(opened, WaitFor);
                previousRequests = 2;
            }
            await VerifyFixtureDetailPlayAsync(opened, WaitFor, playLaunch.HomePlayByMouse, previousRequests);
            int expected = previousRequests + 1;
            await WaitFor("the successful confirmation returned to the original painted Detail",
                () => selection.PlaybackProbe.Requests == expected && Detail(2, committedImage));
            await BackFromPlayProbe();
            await selection.PlayDetailAsync(selection.Entries[2], opened.Context);
            if (selection.PlaybackProbe.Requests != expected || selection.PlaybackProbe.Window is not null || selection.HasMediaSource)
                throw new InvalidOperationException("A retired Detail action reached playback.");
            if (playLaunch.HomePlayLifecycleSmoke)
                Console.WriteLine("viora_https_winui_home_detail_play_lifecycle=passed");
            Console.WriteLine("viora_https_winui_home_detail_play=passed");

            async Task BackFromPlayProbe()
            {
                PressFixtureDetailKey(VirtualKey.Escape);
                await WaitFor("actual Detail Back restores the same-name exact Home card", () =>
                    _populatedDetail is null && _fixtureDetailPlay is null &&
                    ReferenceEquals(FocusManager.GetFocusedElement(home.XamlRoot), buttons[2]));
            }
        }
        else BackTo(2);
        await WaitFor("returning leaves the owned Home ImageSource intact", () =>
            ReferenceEquals(preview.Applied, committed) && Pixel(artwork: true));

        // Row 0 has the same display title as row 2 but no artwork. Open it
        // before idle Home commits its own fallback so title matching cannot pass.
        // Row 1's artwork is for the separately held-401 transport test.
        if (selection.Entries[0].HasBackdrop || !selection.Entries[2].HasBackdrop ||
            !buttons[0].Focus(FocusState.Keyboard) || !ReferenceEquals(preview.Applied, committed))
            throw new InvalidOperationException("The artless same-name Home tile did not take focus before debounce.");
        Invoke(buttons[0]);
        await WaitFor("same-name Detail renders fallback while the other Home image is committed", () =>
            ReferenceEquals(preview.Applied, committed) && Detail(0, null));
        BackTo(0);
        await WaitFor("artless catalog tile cleared the previous backdrop", () =>
            ReferenceEquals(preview.Applied?.Target, selection.Entries[0]) &&
            preview.Applied?.Artwork is null && Pixel(artwork: false));
        Invoke(buttons[0]);
        await WaitFor("matching artless Detail has no borrowed image", () => Detail(0, null));
        BackTo(0);

        // The ordinary Home case still runs the complete no-media pointer
        // exchange. Play modes use an independent strict one-player exchange.
        if (_syntheticLaunch is { HomePlaySmoke: false })
        {
            await VerifyFixtureHomePointerAsync(preview, home, buttons, Pixel, WaitFor);
            await VerifyAdmittedFixtureVerticalRevealAsync(home, buttons[0], WaitFor);
        }

        SelectPage(ShellPage.Library);
        OpenVerifiedFixtureDetail(selection, selection.Entries[2], 2, Brush(0xFF172336));
        if (selection.CurrentBatch || _verifiedFixtureHome is not null || _fixtureBackdrop is not null || _populatedHome is not null ||
            _populatedDetail is not null || _fixtureDetailPlay is not null || _syntheticCatalog is not null)
            throw new InvalidOperationException("Navigation did not retire ownership of the Home catalog and Detail.");
        Console.WriteLine("viora_https_winui_home_detail_wallpaper=passed");
        Console.WriteLine("viora_https_winui_home_handoff=passed");
        Console.WriteLine("viora_https_winui_home_backdrop=passed");
        Console.WriteLine("viora_https_winui_home_timing=passed");
        Console.WriteLine("viora_https_winui_home_legacy_copy=passed");
    }
}
#endif
