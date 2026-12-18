#if DEBUG
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Client = Viora.WinUI.ProviderDiscovery.HttpsProvider;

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

        internal Task<byte[]?> ReadBackdropAsync(int index, CancellationToken cancel)
        {
            var entry = Entries[index];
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
    private HttpsFixtureCatalog.HomeSelection? _verifiedFixtureHome;
    private FixtureBackdrop? _fixtureBackdrop;

    // Only the selected tile is eligible to load. Keep no prefetch queue or
    // per-item image cache: at most one published decoded canvas per Home.
    private sealed class FixtureBackdrop(HttpsFixtureCatalog.HomeSelection selection, LegacyHomePoster[] cards)
    {
        internal HttpsFixtureCatalog.HomeSelection Selection { get; } = selection;
        internal LegacyHomePoster[] Cards { get; } = cards;
        internal LegacyPopulatedHomeSurface? Surface;
        internal CancellationTokenSource? Request;
        internal int Wanted = -1, Painted = -1;
        internal long Revision;
        internal bool Pumping;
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
        var backdrop = new FixtureBackdrop(selection, cards);
        for (int i = 0; i < cards.Length; i++)
        {
            int index = i;
            var entry = selection.Entries[index];
            void Open() => OpenVerifiedFixtureDetail(selection, entry, index, fallback);
            // The feed supplied no synopsis, playback state or source count.
            // The selected hero can add a verified backdrop after mount.
            cards[i] = new LegacyHomePoster(new LegacyPoster(entry.Label, null, null, fallback, null, Open,
                Preview: () => SelectFixtureBackdrop(backdrop, index)),
                new LegacyHomeSpotlight(entry.Label, null, null, fallback, Open));
        }

        var home = new LegacyPopulatedHomeSurface(cards[0].Spotlight,
            [new LegacyHomeRail("最近添加", cards)]);
        _syntheticCatalog = null;
        try
        {
            Show(ShellPage.Home);
            _verifiedFixtureHome = selection;
            _fixtureBackdrop = backdrop;
            backdrop.Surface = home;
            MountPopulatedHome(home);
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
            backdrop.Request?.Cancel();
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
        backdrop?.Request?.Cancel();
        retired?.Owner.Dispose();
    }

    private bool CanPaintFixtureBackdrop(FixtureBackdrop backdrop) =>
        ReferenceEquals(_fixtureBackdrop, backdrop) && OwnsVerifiedFixtureHome(backdrop.Selection) &&
        ReferenceEquals(_populatedHome, backdrop.Surface) &&
        backdrop.Surface is { IsLoaded: true, Visibility: Visibility.Visible } && _populatedDetail is null;

    private void SelectFixtureBackdrop(FixtureBackdrop backdrop, int index)
    {
        if (!CanPaintFixtureBackdrop(backdrop) || backdrop.Wanted == index) return;
        if (backdrop.Painted >= 0)
        {
            backdrop.Surface!.TrySetBackdrop(backdrop.Cards[backdrop.Painted].Spotlight, null);
            backdrop.Painted = -1;
        }
        backdrop.Wanted = index;
        ++backdrop.Revision;
        backdrop.Request?.Cancel();
        if (!backdrop.Pumping && backdrop.Selection.Entries[index].HasBackdrop)
            _ = PumpFixtureBackdropAsync(backdrop);
    }

    private async Task PumpFixtureBackdropAsync(FixtureBackdrop backdrop)
    {
        // Dispatcher-owned state. Wait for a superseded read to finish its
        // cancellation before dispatching the latest selected image.
        backdrop.Pumping = true;
        try
        {
            while (CanPaintFixtureBackdrop(backdrop) && backdrop.Wanted >= 0)
            {
                int index = backdrop.Wanted;
                long revision = backdrop.Revision;
                var entry = backdrop.Selection.Entries[index];
                if (!entry.HasBackdrop) return;
                using var request = new CancellationTokenSource();
                backdrop.Request = request;

                bool StillSelected() => !request.IsCancellationRequested && CanPaintFixtureBackdrop(backdrop) &&
                    backdrop.Revision == revision && backdrop.Wanted == index && backdrop.Selection.Current(entry);

                try
                {
                    var bytes = await backdrop.Selection.ReadBackdropAsync(index, request.Token);
                    if (bytes is not null && StillSelected())
                    {
                        var image = await HomeArtworkDecoder.DecodeAsync(bytes, Client.HomeArtworkRole.Backdrop, request.Token);
                        if (image is not null && StillSelected() &&
                            backdrop.Surface!.TrySetBackdrop(backdrop.Cards[index].Spotlight, image))
                            backdrop.Painted = index;
                    }
                }
                catch (OperationCanceledException) when (request.IsCancellationRequested) { }
                catch (Client.Failure)
                {
                    if (!_exiting && ReferenceEquals(_fixtureBackdrop, backdrop) && !backdrop.Selection.CurrentBatch)
                        SelectPage(ShellPage.Library); // expired scope must leave no stale catalog on screen
                }
                finally { backdrop.Request = null; }
                if (revision == backdrop.Revision) return;
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Unexpected platform/decoder errors stay observable without logging data or credentials.
            Console.Error.WriteLine($"Synthetic Home backdrop failed: {ex.GetType().Name} (0x{ex.HResult:X8}).");
        }
        finally { backdrop.Pumping = false; }
    }

    private void OpenVerifiedFixtureDetail(HttpsFixtureCatalog.HomeSelection selection,
        Client.CatalogEntry entry, int index, Brush fallback)
    {
        if (!OwnsVerifiedFixtureHome(selection) || !selection.Current(entry) ||
            _populatedHome is not { } home || _populatedDetail is not null ||
            _root.XamlRoot is not { } root ||
            FocusManager.GetFocusedElement(root) is not Control control || !IsDescendant(control, home)) return;
        if (_fixtureBackdrop is { Request: { } request } backdrop)
        {
            // A hidden Home must not receive an in-flight bitmap. Keep the
            // one already-published image so return does not fetch it again.
            backdrop.Wanted = -1;
            ++backdrop.Revision;
            request.Cancel();
        }
        var title = new TextBlock { Text = entry.Label, FontSize = 44, TextWrapping = TextWrapping.Wrap };
        var close = new Button { Content = "返回首页" };
        close.Click += (_, _) => ClosePopulatedDetail();
        var detail = new LegacyDetailSurface(null, fallback, title, close,
            new TextBlock { Text = entry.Kind == "Series" ? "剧集 · 只读片库" : "电影 · 只读片库" });
        AutomationProperties.SetAutomationId(detail, $"SyntheticHomeDetail-{index}");
        OpenPopulatedDetail(detail, close);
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

        if (!buttons[2].Focus(FocusState.Keyboard))
            throw new InvalidOperationException("The second same-name Home tile did not take focus.");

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
            _fixtureBackdrop is { Painted: 2 } && Pixel(artwork: true));
        if (!ReferenceEquals(FocusManager.GetFocusedElement(home.XamlRoot), buttons[2]))
            throw new InvalidOperationException("Backdrop publication stole focus from the selected card.");

        Invoke(buttons[2]);
        await WaitFor("exact fixture Home detail", () => _populatedDetail is { IsLoaded: true } detail &&
            AutomationProperties.GetAutomationId(detail) == "SyntheticHomeDetail-2");
        if (!ClosePopulatedDetail() || !ReferenceEquals(FocusManager.GetFocusedElement(home.XamlRoot), buttons[2]))
            throw new InvalidOperationException("Leaving fixture detail did not restore the exact Home tile.");

        // Index 1 advertises art for the separate held-401 transport test.
        // Check the declared capabilities, not the intended label of a fixture row.
        if (selection.Entries[0].HasBackdrop || !selection.Entries[2].HasBackdrop ||
            !buttons[0].Focus(FocusState.Keyboard))
            throw new InvalidOperationException("The genuinely artless Home tile did not take focus.");
        await WaitFor("artless catalog tile cleared the previous backdrop", () =>
            _fixtureBackdrop is { Painted: -1 } && Pixel(artwork: false));

        SelectPage(ShellPage.Library);
        if (selection.CurrentBatch || _verifiedFixtureHome is not null || _fixtureBackdrop is not null || _populatedHome is not null ||
            _syntheticCatalog is not null)
            throw new InvalidOperationException("Navigation did not retire ownership of the Home catalog.");
        Console.WriteLine("viora_https_winui_home_handoff=passed");
        Console.WriteLine("viora_https_winui_home_backdrop=passed");
    }
}
#endif
