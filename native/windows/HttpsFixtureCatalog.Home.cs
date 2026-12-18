#if DEBUG
using System;
using System.Collections.Generic;
using System.Linq;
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

    // The transition explicitly transfers ownership from the Library to Home.
    // Other navigation or window shutdown retires the fixture, including Back.
    internal void OpenVerifiedFixtureHome(HttpsFixtureCatalog.HomeSelection selection)
    {
        if (_exiting || _selected != ShellPage.Library || _syntheticLaunch is not { HomeSmoke: true } ||
            !ReferenceEquals(_syntheticCatalog, selection.Owner) || _verifiedFixtureHome is not null ||
            !selection.CurrentBatch) return;

        var fallback = Brush(0xFF172336);
        var cards = new LegacyHomePoster[selection.Entries.Count];
        for (int i = 0; i < cards.Length; i++)
        {
            int index = i;
            var entry = selection.Entries[index];
            void Open() => OpenVerifiedFixtureDetail(selection, entry, index, fallback);
            // Blank metadata/image fields are intentional: the selected feed
            // supplied no decoded art, synopsis, playback state or source count.
            cards[i] = new LegacyHomePoster(new LegacyPoster(entry.Label, null, null, fallback, null, Open),
                new LegacyHomeSpotlight(entry.Label, null, null, fallback, Open));
        }

        var home = new LegacyPopulatedHomeSurface(cards[0].Spotlight,
            [new LegacyHomeRail("最近添加", cards)]);
        _syntheticCatalog = null;
        try
        {
            Show(ShellPage.Home);
            _verifiedFixtureHome = selection;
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
        retired?.Owner.Dispose();
    }

    private void OpenVerifiedFixtureDetail(HttpsFixtureCatalog.HomeSelection selection,
        Client.CatalogEntry entry, int index, Brush fallback)
    {
        if (!OwnsVerifiedFixtureHome(selection) || !selection.Current(entry) ||
            _populatedHome is not { } home || _populatedDetail is not null ||
            _root.XamlRoot is not { } root ||
            FocusManager.GetFocusedElement(root) is not Control control || !IsDescendant(control, home)) return;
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
        Invoke(buttons[2]);
        await WaitFor("exact fixture Home detail", () => _populatedDetail is { IsLoaded: true } detail &&
            AutomationProperties.GetAutomationId(detail) == "SyntheticHomeDetail-2");
        if (!ClosePopulatedDetail() || !ReferenceEquals(FocusManager.GetFocusedElement(home.XamlRoot), buttons[2]))
            throw new InvalidOperationException("Leaving fixture detail did not restore the exact Home tile.");

        SelectPage(ShellPage.Library);
        if (selection.CurrentBatch || _verifiedFixtureHome is not null || _populatedHome is not null ||
            _syntheticCatalog is not null)
            throw new InvalidOperationException("Navigation did not retire ownership of the Home catalog.");
        Console.WriteLine("viora_https_winui_home_handoff=passed");
    }
}
#endif
