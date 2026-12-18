#if DEBUG
using System;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;

namespace Viora.WinUI;

internal sealed partial class ShellWindow
{
    private TaskCompletionSource? _catalogSmokeFrame;
    private TaskCompletionSource<long>? _catalogSmokeResume;
    private Task<ProviderPreview.StopObservation?>? _catalogStopReport;
    private bool _catalogSmokeReturning;

    internal async Task VerifyCatalogWindowAsync()
    {
        if (Environment.GetEnvironmentVariable("VIORA_DEBUG_CATALOG") != "1" ||
            string.IsNullOrEmpty(Environment.GetEnvironmentVariable("VIORA_DEBUG_PROVIDER")))
            throw new InvalidOperationException("Window smoke needs the synthetic catalog and provider.");

        var budget = Stopwatch.StartNew();
        async Task WaitFor(string stage, Func<bool> ready, Func<string>? diagnostics = null)
        {
            while (!ready())
            {
                if (budget.Elapsed > TimeSpan.FromSeconds(24))
                    throw new TimeoutException($"Window smoke timed out at {stage} ({budget.ElapsedMilliseconds}ms). {diagnostics?.Invoke()}");
                await Task.Delay(40);
            }
        }

        await WaitFor("WinUI shell HWND and layout", () => Hwnd(this) != IntPtr.Zero && AppWindow.IsVisible &&
            _root.XamlRoot is { IsHostVisible: true } && _root.ActualWidth > 0);
        Invoke(_nav.Single(page => page.Page == ShellPage.Library).Button);
        await WaitFor("catalog entry", () => _catalogCard is { IsLoaded: true });
        Invoke(_catalogCard!);

        Button? movie = null;
        await WaitFor("3 live catalog rows including second page", () =>
        {
            if (_view.Children.OfType<ScrollViewer>().SingleOrDefault()?.Content is not StackPanel rows)
                return false;
            if (rows.Children.Count != 3 ||
                rows.Children[0] is not Button { Content: "First · 播放样片（版本 2）" } first ||
                rows.Children[1] is not TextBlock { Text: "Second" } ||
                rows.Children[2] is not TextBlock { Text: "Third" })
                throw new InvalidOperationException("Wrong movies, order, or playable version in the WinUI catalog.");
            if (!first.IsLoaded) return false;
            movie = first;
            return true;
        });
        if (!movie!.Focus(FocusState.Programmatic))
            throw new InvalidOperationException("The catalog movie cannot take focus.");

        var sampleCase = Environment.GetEnvironmentVariable("VIORA_DEBUG_EXPECTED_RESUME");
        if (sampleCase is not ("saved" or "zero" or "unavailable" or "out-of-range"))
            throw new InvalidOperationException("Window smoke must specify the expected provider resume case.");

        async Task<(PlayerWindow Player, long Position)> OpenAndObserveAsync(Button row)
        {
            var frame = _catalogSmokeFrame = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var resume = _catalogSmokeResume = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
            Invoke(row);
            await WaitFor("distinct visible player HWND", () =>
                _playerWindow is { } player && Hwnd(player) != IntPtr.Zero && Hwnd(player) != Hwnd(this) &&
                player.AppWindow.IsVisible && player.Content.XamlRoot is { IsHostVisible: true });
            var player = _playerWindow!;
            string Snapshot() =>
                $"case={sampleCase}, frame={frame.Task.Status}, resume={resume.Task.Status}, {player.CatalogSmokeResumeStatus}";
            await WaitFor("native provider resume outcome", () => resume.Task.IsCompleted || frame.Task.IsFaulted, Snapshot);
            if (frame.Task.IsFaulted) await frame.Task; // Surface decoder failure rather than waiting on a seek.
            long position = await resume.Task;
            await WaitFor("decoded provider video frame", () => frame.Task.IsCompleted, Snapshot);
            await frame.Task;
            Console.WriteLine($"VIORA_WINUI_RESUME_OBSERVED: {Snapshot()}");
            return (player, position);
        }

        async Task ReturnToLibraryAsync()
        {
            Invoke(_view.Children.OfType<Button>().Single(button => button.Content as string == "返回资源库"));
            await WaitFor("focus restored to library card", () => !_catalogOpen && _catalogCard is { IsLoaded: true } card &&
                ReferenceEquals(card, FocusManager.GetFocusedElement(_root.XamlRoot)));
        }

        var (player, observed) = await OpenAndObserveAsync(movie!);
        if (!(sampleCase switch
        {
            "saved" => observed is >= 200 and <= 300 && !player.CatalogSmokeResumeWarning,
            "zero" => observed == 0 && !player.CatalogSmokeResumeWarning,
            "out-of-range" => observed == -1 && player.CatalogSmokeRangeWarning,
            _ => observed == -1 && player.CatalogSmokeResumeWarning,
        }))
            throw new InvalidOperationException($"Invalid provider resume outcome for {sampleCase}: {observed} ms.");
        Console.WriteLine($"VIORA_WINUI_RESUME: {sampleCase} ({observed} ms)");

        await WaitFor("provider sample started", () => player.CatalogSmokeIsPlaying);
        // Seek to a known frame in the tiny fixture. Windows may snap a zero seek to 166 ms,
        // so assert a real rewind from the saved position rather than the requested timestamp.
        long position = await player.CatalogSmokeSeekForCloseAsync(sampleCase == "saved" ? 167 : 175);
        if (sampleCase == "saved" && position >= observed)
            throw new InvalidOperationException("The fixture did not actually rewind.");
        if (sampleCase == "saved") player.VerifyWindowKeys();
        if (sampleCase == "zero") player.CatalogSmokeCloseFile();
        player.Close();
        await WaitFor("player closed and focus restored to movie", () =>
            _playerWindow is null && ReferenceEquals(movie, FocusManager.GetFocusedElement(_root.XamlRoot)));
        if (sampleCase is "unavailable" or "out-of-range")
        {
            if (player.CatalogStopReport is not null)
                throw new InvalidOperationException("Unusable progress attempted a stop write.");
            Console.WriteLine($"VIORA_WINUI_STOP: protected {sampleCase}");
        }
        else
        {
            var report = player.CatalogStopReport ?? throw new InvalidOperationException("Closing a valid sample did not report progress.");
            var result = await report.WaitAsync(TimeSpan.FromSeconds(8)) ??
                throw new InvalidOperationException("The sample stop outcome was unavailable.");
            bool emby = Environment.GetEnvironmentVariable("VIORA_DEBUG_PROVIDER")!.StartsWith("emby:", StringComparison.Ordinal);
            if (result.PositionMs != position || (emby
                ? result.Response != ProviderDiscovery.StopResult.Confirmed
                : result.Response != ProviderDiscovery.StopResult.Unknown || !result.MatchingReadback))
                throw new InvalidOperationException($"Provider stop did not verify {position} ms: {result}.");
            Console.WriteLine($"VIORA_WINUI_STOP: {result.Response}; matchingReadback={result.MatchingReadback}; {result.PositionMs} ms");
            await ReturnToLibraryAsync();
            bool fromHistory = emby && sampleCase == "saved";
            movie = null;
            if (fromHistory)
            {
                Invoke(_nav.Single(page => page.Page == ShellPage.History).Button);
                await WaitFor("saved movie in Continue Watching", () =>
                {
                    var body = _view.Children.OfType<ScrollViewer>().SingleOrDefault()?.Content as StackPanel;
                    if (body is null) return false;
                    var sections = body.Children.OfType<StackPanel>().ToArray();
                    var resume = sections.Single(panel => AutomationProperties.GetAutomationId(panel) == "ResumeRows");
                    var played = sections.Single(panel => AutomationProperties.GetAutomationId(panel) == "PlayedRows");
                    movie = resume.Children.OfType<Button>().SingleOrDefault();
                    if (movie is not { IsLoaded: true }) return false;
                    if (Array.IndexOf(sections, resume) >= Array.IndexOf(sections, played) ||
                        played.Children.Count != 2 || played.Children[0] is not TextBlock { Text: "Second (2025)" } ||
                        played.Children[1] is not TextBlock { Text: "剧集 · 第二集" })
                        throw new InvalidOperationException("History lost its read-only Recently Played section or order.");
                    return true;
                });
                if (movie!.Content as string != FormattableString.Invariant($"First · 已看 {position / 1000m:0.###} 秒") ||
                    !movie.Focus(FocusState.Programmatic))
                    throw new InvalidOperationException("The saved history row lost its title, position or focus.");
            }
            else
            {
                _catalogSmokeReturning = true;
                Invoke(_catalogCard!);
                await WaitFor("fresh same-account catalog", () =>
                {
                    movie = (_view.Children.OfType<ScrollViewer>().SingleOrDefault()?.Content as StackPanel)?
                        .Children.OfType<Button>().SingleOrDefault();
                    return movie is { IsLoaded: true };
                });
            }
            var (reopened, resumed) = await OpenAndObserveAsync(movie!);
            if (position == 0 ? resumed != 0 : Math.Abs(resumed - position) > 50)
                throw new InvalidOperationException($"Reopen did not use saved {position} ms: {resumed} ms.");
            Console.WriteLine($"VIORA_WINUI_REOPEN: {resumed} ms");
            // Let this short fixture finish; the verification does not submit a second stop.
            // The short test clip is held by the fixture only until this
            // observation. Finish the reopened source naturally as before.
            reopened.CatalogSmokeAllowNaturalEnd();
            await WaitFor("reopened sample finished", () => !reopened.CatalogSmokeHasSource);
            reopened.Close();
            await WaitFor("reopened window closed", () => _playerWindow is null);
            if (fromHistory)
            {
                await WaitFor("focus restored to History", () =>
                    _selected == ShellPage.History && ReferenceEquals(movie, FocusManager.GetFocusedElement(_root.XamlRoot)));
                Console.WriteLine($"VIORA_WINUI_HISTORY: {resumed} ms; focus returned to the selected movie.");
                Invoke(_nav.Single(page => page.Page == ShellPage.Favorites).Button);
                string FavoriteState(int index)
                {
                    var grid = _favorites;
                    var container = grid?.ContainerFromIndex(index) as GridViewItem;
                    return $"page={_selected}; result={_favoriteLoadResult}; grid-loaded={grid?.IsLoaded}; rows={grid?.Items.Count}; " +
                        $"grid-size={grid?.ActualWidth:0}x{grid?.ActualHeight:0}; item-loaded={container?.IsLoaded}; " +
                        $"item-size={container?.ActualWidth:0}x{container?.ActualHeight:0}; " +
                        $"visual={container?.Content?.GetType().Name ?? "none"}.";
                }
                await WaitFor("loaded read-only favorite grid with two rows", () => _selected == ShellPage.Favorites &&
                    _favorites is { IsLoaded: true, Items.Count: 2 }, () => FavoriteState(0));
                if (!_favorites!.IsItemClickEnabled || _favorites.SelectionMode != ListViewSelectionMode.None ||
                    _favorites.Items[0] is not ProviderDiscovery.FavoriteItem { Id: "fav1" } ||
                    _favorites.Items[1] is not ProviderDiscovery.FavoriteItem { Id: "fav3" } ||
                    _playerWindow is not null)
                    throw new InvalidOperationException("Favorites lost grouped order or started playback.");
                Console.WriteLine("VIORA_WINUI_FAVORITES: read-only movie and series grid after two pages.");

                var favorites = _favorites!;
                foreach (var (index, title, caption) in new[] { (0, "First", "电影 · 2025"), (1, "Series", "剧集") })
                {
                    var favorite = favorites.Items[index];
                    favorites.ScrollIntoView(favorite);
                    await WaitFor("visible, realized favorite card", () =>
                        favorites.ContainerFromIndex(index) is GridViewItem { IsLoaded: true, IsEnabled: true,
                            ActualWidth: > 0, ActualHeight: > 0, Content: StackPanel }, () => FavoriteState(index));
                    var action = (GridViewItem)favorites.ContainerFromIndex(index);
                    if (!ReferenceEquals(favorites.ItemFromContainer(action), favorite) || !action.Focus(FocusState.Keyboard))
                        throw new InvalidOperationException("Exact favorite card did not accept keyboard focus.");
                    await WaitFor("exact native favorite card keyboard focus", () =>
                        ReferenceEquals(action, FocusManager.GetFocusedElement(_root.XamlRoot)), () => FavoriteState(index));
                    // WinUI's stock ListViewBase item peer routes Invoke to ItemClick when enabled.
                    var peer = FrameworkElementAutomationPeer.CreatePeerForElement(action) ?? new GridViewItemAutomationPeer(action);
                    if (peer.GetPattern(PatternInterface.Invoke) is not IInvokeProvider activate)
                        throw new InvalidOperationException("The favorite grid item did not expose its native Invoke pattern.");
                    activate.Invoke();
                    await WaitFor("open exact selected favorite detail", () => _favoriteDetail is { IsLoaded: true } dialog &&
                        ReferenceEquals(dialog.Tag, favorite) && dialog.Title as string == title &&
                        dialog.Content is TextBlock text && text.Text.StartsWith(caption + "\n", StringComparison.Ordinal) &&
                        dialog.CloseButtonText == "返回" && _playerWindow is null, () => FavoriteState(index));
                    // Close the native dialog itself; this is not a synthetic focus assignment to the card.
                    _favoriteDetail!.Hide();
                    await WaitFor("back to exact favorite card", () => _favoriteDetail is null &&
                        _selected == ShellPage.Favorites && ReferenceEquals(_favorites, favorites) &&
                        ReferenceEquals(action, FocusManager.GetFocusedElement(_root.XamlRoot)) &&
                        _playerWindow is null, () => FavoriteState(index));
                }
                Console.WriteLine("VIORA_WINUI_FAVORITES_DETAIL: exact movie and series, native dismissal and original card focus verified.");
            }
        }
        if (_catalogOpen) await ReturnToLibraryAsync();
        _catalogSmokeFrame = null;
        _catalogSmokeResume = null;
    }

    private static IntPtr Hwnd(Window window) => WinRT.Interop.WindowNative.GetWindowHandle(window);

    private static void Invoke(Button button)
    {
        if (!button.IsLoaded || !button.IsEnabled)
            throw new InvalidOperationException($"Cannot invoke an unready WinUI action: {button.Content}.");
        var peer = FrameworkElementAutomationPeer.CreatePeerForElement(button) ?? new ButtonAutomationPeer(button);
        if (peer.GetPattern(PatternInterface.Invoke) is not IInvokeProvider invoke)
            throw new InvalidOperationException("WinUI button did not provide the invoke pattern.");
        invoke.Invoke();
    }
}
#endif
