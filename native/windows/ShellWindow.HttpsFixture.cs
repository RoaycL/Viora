#if DEBUG
using System;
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
    private HttpsFixtureLaunch? _syntheticLaunch;
    private HttpsFixtureCatalog? _syntheticCatalog;
    private Button? _syntheticCard;
    private string _lastSyntheticFocusAttempt = "None";
    private Action? _cancelSyntheticFocus;

    // The Debug process launcher supplies only an already parsed, fixed loopback capability.
    // There is no provider draft, account, URL, environment setting or persistent enable flag.
    internal void OfferSyntheticLibrary(HttpsFixtureLaunch launch)
    {
        if (_syntheticLaunch is not null || !launch.InShell || _exiting)
            throw new InvalidOperationException("Expected one synthetic shell launch capability.");
        _syntheticLaunch = launch;
    }

    private void AddSyntheticLibraryCard()
    {
        if (_syntheticLaunch is not { } launch) return;
        if (_syntheticCard is { } existing)
        {
            _view.Children.Add(existing);
            return;
        }
        var entry = _syntheticCard = new Button { Content = "模拟 HTTPS 片库", FontFamily = BodyFont };
        AutomationProperties.SetAutomationId(entry, "SyntheticHttpsLibrary");
        entry.Click += (_, _) =>
        {
            if (_selected != ShellPage.Library || _exiting || !ReferenceEquals(_syntheticCard, entry) ||
                _catalogOpen || _playerWindow is not null || !entry.IsLoaded || !ReferenceEquals(entry.Parent, _view)) return;
            var root = launch.LoadRoot();
            try
            {
                _syntheticCatalog = new HttpsFixtureCatalog(this, launch, root, CloseSyntheticLibrary);
            }
            catch
            {
                root.Dispose();
                throw;
            }
            _view.Children.Clear();
            _lastContent = null;
            _pageFocus = _syntheticCatalog.VerifyService;
            var pane = _syntheticCatalog.Surface;
            pane.MaxHeight = Math.Max(160, _root.ActualHeight - _view.Margin.Top - 80);
            _view.Children.Add(pane);
            FocusSyntheticControl(_syntheticCatalog.VerifyService);
        };
        _view.Children.Add(entry);
    }

    private void RetireSyntheticLibrary()
    {
        CancelSyntheticFocus();
        var retired = _syntheticCatalog;
        _syntheticCatalog = null;
        retired?.Dispose();
    }

    private void CloseSyntheticLibrary()
    {
        if (_exiting || _selected != ShellPage.Library || _syntheticCatalog is null) return;
        Show(ShellPage.Library);
        if (_syntheticCard is { } opener) FocusSyntheticControl(opener);
    }

    private void CancelSyntheticFocus()
    {
        var cancel = _cancelSyntheticFocus;
        _cancelSyntheticFocus = null;
        cancel?.Invoke();
    }

    private void FocusSyntheticControl(Button control)
    {
        CancelSyntheticFocus();
        if (control.IsLoaded && IsDescendant(control, _view) && control.Focus(FocusState.Programmatic))
        {
            _lastSyntheticFocusAttempt = "ImmediateAccepted";
            return;
        }
        var owner = _syntheticCatalog;
        if (_root.XamlRoot is not { } root)
        {
            _lastSyntheticFocusAttempt = "NoXamlRoot";
            return;
        }
        bool OwnsFocusRequest() => !_exiting && _selected == ShellPage.Library &&
            ReferenceEquals(owner, _syntheticCatalog) && ReferenceEquals(root, _root.XamlRoot);

        // Clearing and re-adding the exact Library card can load it after the next dispatcher turn.
        // Restore on that card's real Loaded event rather than trying again on a timer.
        if (!control.IsLoaded || !IsDescendant(control, _view))
        {
            RoutedEventHandler? loaded = null;
            loaded = (_, _) =>
            {
                CancelSyntheticFocus();
                if (!OwnsFocusRequest()) _lastSyntheticFocusAttempt = "StaleOwnerOnLoaded";
                else if (!control.IsLoaded || !IsDescendant(control, _view))
                    _lastSyntheticFocusAttempt = "NotAttachedOnLoaded";
                else
                    _lastSyntheticFocusAttempt = control.Focus(FocusState.Programmatic) ? "LoadedAccepted" : "LoadedRejected";
            };
            _cancelSyntheticFocus = () => control.Loaded -= loaded;
            control.Loaded += loaded;
            _lastSyntheticFocusAttempt = "WaitingForLoaded";
            return;
        }

        var previous = FocusManager.GetFocusedElement(root);
        _lastSyntheticFocusAttempt = "Queued";
        if (!DispatcherQueue.TryEnqueue(() =>
        {
            bool currentOwner = OwnsFocusRequest();
            bool attached = currentOwner && control.IsLoaded && IsDescendant(control, _view);
            if (!currentOwner) _lastSyntheticFocusAttempt = "StaleOwner";
            else if (!attached) _lastSyntheticFocusAttempt = "NotAttached";
            else if (!ReferenceEquals(previous, FocusManager.GetFocusedElement(root)))
                _lastSyntheticFocusAttempt = "FocusChanged";
            else
                _lastSyntheticFocusAttempt = control.Focus(FocusState.Programmatic) ? "QueuedAccepted" : "QueuedRejected";
        }))
            _lastSyntheticFocusAttempt = "QueueRejected";
    }

    private static async Task VerifyOwnedArtworkDecoderAsync()
    {
        static async Task<byte[]> OwnedJpeg(uint width, uint height)
        {
            using var stream = new Windows.Storage.Streams.InMemoryRandomAccessStream();
            var encoder = await Windows.Graphics.Imaging.BitmapEncoder.CreateAsync(
                Windows.Graphics.Imaging.BitmapEncoder.JpegEncoderId, stream);
            var pixels = new byte[checked((int)(width * height * 4))];
            for (int i = 0; i < pixels.Length; i += 4)
            {
                pixels[i] = 220;
                pixels[i + 1] = 130;
                pixels[i + 3] = 255;
            }
            encoder.SetPixelData(Windows.Graphics.Imaging.BitmapPixelFormat.Bgra8,
                Windows.Graphics.Imaging.BitmapAlphaMode.Ignore, width, height, 96, 96, pixels);
            await encoder.FlushAsync();
            using var reader = new Windows.Storage.Streams.DataReader(stream.GetInputStreamAt(0));
            var bytes = new byte[checked((int)stream.Size)];
            if (await reader.LoadAsync((uint)bytes.Length) != (uint)bytes.Length)
                throw new InvalidOperationException("Owned JPEG was truncated in its in-memory encoder.");
            reader.ReadBytes(bytes);
            return bytes;
        }

        const ProviderDiscovery.HttpsProvider.HomeArtworkRole poster = ProviderDiscovery.HttpsProvider.HomeArtworkRole.Poster;
        const ProviderDiscovery.HttpsProvider.HomeArtworkRole backdrop = ProviderDiscovery.HttpsProvider.HomeArtworkRole.Backdrop;
        var owned = await OwnedJpeg(16, 24);
        var wide = await OwnedJpeg(661, 8);
        if (await HomeArtworkDecoder.DecodeAsync(owned, poster, default) is null ||
            await HomeArtworkDecoder.DecodeAsync(wide, backdrop, default) is null ||
            await HomeArtworkDecoder.DecodeAsync(wide, poster, default) is not null ||
            await HomeArtworkDecoder.DecodeAsync(await OwnedJpeg(8, 991), poster, default) is not null ||
            await HomeArtworkDecoder.DecodeAsync([0xFF, 0xD8, 1, 0xFF, 0xD9], poster, default) is not null)
            throw new InvalidOperationException("The native artwork decoder did not enforce its JPEG and pixel bounds.");

        using var cancelled = new System.Threading.CancellationTokenSource();
        cancelled.Cancel();
        try { await HomeArtworkDecoder.DecodeAsync(owned, poster, cancelled.Token); }
        catch (OperationCanceledException) when (cancelled.IsCancellationRequested) { return; }
        throw new InvalidOperationException("The native artwork decoder ignored cancellation.");
    }

    internal async Task VerifySyntheticLibraryAsync()
    {
        static void Click(Button button) =>
            ((IInvokeProvider)new ButtonAutomationPeer(button).GetPattern(PatternInterface.Invoke)).Invoke();
        await VerifyOwnedArtworkDecoderAsync();
        var elapsed = System.Diagnostics.Stopwatch.StartNew();
        async Task WaitFor(string stage, Func<bool> predicate)
        {
            while (!predicate())
            {
                if (_exiting || elapsed.Elapsed >= TimeSpan.FromSeconds(5)) throw new TimeoutException(stage);
                await Task.Delay(40);
            }
        }

        var library = _nav.Find(row => row.Page == ShellPage.Library).Button;
        await WaitFor("normal shell Library rail", () => AppWindow.IsVisible && library.IsLoaded &&
            _selected == ShellPage.Home && _syntheticCatalog is null);
        Click(library);
        await WaitFor("normal shell synthetic library entry", () => _selected == ShellPage.Library &&
            _syntheticCatalog is null && _syntheticCard is { IsLoaded: true });
        var opener = _syntheticCard!;
        Click(opener);
        await WaitFor("synthetic catalog mounted on the ordinary shell", () => _syntheticCatalog is { } mounted &&
            ReferenceEquals(mounted.Surface.XamlRoot, _root.XamlRoot) && mounted.Surface.IsLoaded);
        var catalog = _syntheticCatalog!;
        await catalog.VerifyAsync();
        if (!ReferenceEquals(catalog, _syntheticCatalog) || !catalog.ExitLibrary.IsLoaded)
            throw new InvalidOperationException("Playback returned to the wrong library owner.");
        elapsed.Restart();
        Click(catalog.ExitLibrary);
        try
        {
            await WaitFor("return focus to the synthetic library opener", () => _syntheticCatalog is null &&
                _selected == ShellPage.Library && opener.IsLoaded && ReferenceEquals(opener.Parent, _view) &&
                ReferenceEquals(FocusManager.GetFocusedElement(_root.XamlRoot), opener));
        }
        catch (TimeoutException failure)
        {
            var root = _root.XamlRoot;
            var focus = root is null ? null : FocusManager.GetFocusedElement(root);
            var role = ReferenceEquals(focus, opener) ? "Opener" :
                ReferenceEquals(focus, library) ? "LibraryRail" :
                ReferenceEquals(focus, _localLibraryAdd) && focus is not null ? "LocalAdd" :
                focus is DependencyObject element && IsDescendant(element, _view) ? "OtherContent" :
                focus is null ? "None" : "Other";
            throw new TimeoutException(failure.Message +
                $" [catalogClosed={_syntheticCatalog is null} library={_selected == ShellPage.Library}" +
                $" exactCard={ReferenceEquals(_syntheticCard, opener)} loaded={opener.IsLoaded}" +
                $" parentIsLibrary={ReferenceEquals(opener.Parent, _view)} shellShown={AppWindow.IsVisible}" +
                $" focus={role} attempt={_lastSyntheticFocusAttempt}]", failure);
        }
    }
}
#endif
