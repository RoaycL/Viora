#if DEBUG
using System;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;

namespace Viora.WinUI;

internal sealed partial class ShellWindow
{
    private TaskCompletionSource? _catalogSmokeFrame;
    private TaskCompletionSource<long>? _catalogSmokeResume;

    internal async Task VerifyCatalogWindowAsync()
    {
        if (Environment.GetEnvironmentVariable("VIORA_DEBUG_CATALOG") != "1" ||
            string.IsNullOrEmpty(Environment.GetEnvironmentVariable("VIORA_DEBUG_PROVIDER")))
            throw new InvalidOperationException("Window smoke needs the synthetic catalog and provider.");

        var budget = Stopwatch.StartNew();
        async Task WaitFor(string stage, Func<bool> ready)
        {
            while (!ready())
            {
                if (budget.Elapsed > TimeSpan.FromSeconds(24))
                    throw new TimeoutException($"Window smoke timed out at {stage}.");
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
        if (sampleCase is not ("saved" or "zero" or "unavailable"))
            throw new InvalidOperationException("Window smoke must specify the expected provider resume case.");
        _catalogSmokeFrame = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _catalogSmokeResume = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
        Invoke(movie);
        await WaitFor("distinct visible player HWND", () =>
            _playerWindow is { } player && Hwnd(player) != IntPtr.Zero && Hwnd(player) != Hwnd(this) &&
            player.AppWindow.IsVisible && player.Content.XamlRoot is { IsHostVisible: true });
        await WaitFor("decoded provider video frame", () => _catalogSmokeFrame.Task.IsCompleted);
        await _catalogSmokeFrame.Task;
        await WaitFor("native provider resume outcome", () => _catalogSmokeResume.Task.IsCompleted);
        long observed = await _catalogSmokeResume.Task;
        if (!(sampleCase switch
        {
            "saved" => observed is >= 200 and <= 300 && !_playerWindow!.CatalogSmokeResumeWarning,
            "zero" => observed == 0 && !_playerWindow!.CatalogSmokeResumeWarning,
            _ => observed == -1 && _playerWindow!.CatalogSmokeResumeWarning,
        }))
            throw new InvalidOperationException($"Invalid provider resume outcome for {sampleCase}: {observed} ms.");
        Console.WriteLine($"VIORA_WINUI_RESUME: {sampleCase} ({observed} ms)");

        _playerWindow!.Close();
        await WaitFor("player closed and focus restored to movie", () =>
            _playerWindow is null && ReferenceEquals(movie, FocusManager.GetFocusedElement(_root.XamlRoot)));
        Invoke(_view.Children.OfType<Button>().Single(button => button.Content as string == "返回资源库"));
        await WaitFor("focus restored to library card", () => !_catalogOpen && _catalogCard is { IsLoaded: true } card &&
            ReferenceEquals(card, FocusManager.GetFocusedElement(_root.XamlRoot)));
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
