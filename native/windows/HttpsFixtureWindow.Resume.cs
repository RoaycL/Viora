#if DEBUG
using System;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Client = Viora.WinUI.ProviderDiscovery.HttpsProvider;

namespace Viora.WinUI;

internal sealed partial class HttpsFixtureCatalog
{
    private Button? _continueChoice, _startChoice, _resumeItem;
    private HttpsFixtureResume? _resumeRun;
    private string? _resumeRejection;
    private int _progressRequests;

    private void ShowResumeChoices(Client.Account account, Client.CatalogVersion version, Button selected)
    {
        if (_closed || _player is not null || !ReferenceEquals(_version, version)) return;
        _resumeItem = selected;
        _versions.Children.Clear();
        var keep = _continueChoice = new Button { Content = "继续观看" };
        var start = _startChoice = new Button { Content = "从头播放" };
        var back = new Button { Content = "返回所选影片" };
        AutomationProperties.SetAutomationId(_continueChoice, "HttpsContinue");
        AutomationProperties.SetAutomationId(_startChoice, "HttpsStart");
        _continueChoice.Click += async (_, _) => await PlayAsync(account, version, selected, keep, true);
        _startChoice.Click += async (_, _) => await PlayAsync(account, version, selected, start, false);
        back.Click += (_, _) => ReturnToResumeItem();
        _versions.Children.Add(_continueChoice);
        _versions.Children.Add(_startChoice);
        _versions.Children.Add(back);
        _status.Text = "明确选择继续观看或从头播放。";
        FocusLater(_continueChoice);
    }

    private void ReturnToResumeItem()
    {
        if (_closed || _player is not null || _resumeItem is not { } selected || _account is not { } account) return;
        Begin(); // Cancel an outstanding progress GET or bootstrap before it can launch.
        RejectResume(account, selected, "back", "已返回所选影片。");
    }

    private void RejectResume(Client.Account account, Button item, string reason, string message)
    {
        _resumeRejection = reason;
        ClearVersion(account);
        _status.Text = message;
        FocusLater(item);
    }

    private async Task VerifyResumeChoiceAsync(string which, Button selected)
    {
        static void Click(Button button) =>
            ((IInvokeProvider)new ButtonAutomationPeer(button).GetPattern(PatternInterface.Invoke)).Invoke();
        var until = System.Diagnostics.Stopwatch.StartNew();
        async Task WaitFor(string stage, Func<bool> ready)
        {
            while (!ready())
            {
                if (until.Elapsed > TimeSpan.FromSeconds(25)) throw new TimeoutException(stage);
                await Task.Delay(40);
            }
        }
        static IntPtr Hwnd(Window window) => WinRT.Interop.WindowNative.GetWindowHandle(window);

        await WaitFor("explicit Continue/From Start choices", () => _continueChoice is { IsLoaded: true } &&
            _startChoice is { IsLoaded: true });
        if (_metadataRequests != 0 || _progressRequests != 0 || _player is not null)
            throw new InvalidOperationException("Choosing the fixture version issued an unintended read or opened a player.");

        bool fromStart = which == "resume-start";
        Click(fromStart ? _startChoice! : _continueChoice!);
        if (which is "resume-unavailable" or "resume-denied")
        {
            await WaitFor("rejected observation and exact item focus", () =>
                _player is null && ReferenceEquals(FocusManager.GetFocusedElement(_main.XamlRoot), selected) &&
                _resumeRejection == (which == "resume-denied" ? "Unauthorized" : "unavailable"));
            if (_metadataRequests != 1 || _progressRequests != 1 || _resumeRun is not null)
                throw new InvalidOperationException("A rejected progress observation launched playback.");
            return;
        }

        await WaitFor("distinct paused fixture player", () => _player is { } p && Hwnd(p) != IntPtr.Zero &&
            Hwnd(p) != Hwnd(_host) && p.AppWindow.IsVisible && _resumeRun is not null);
        var player = _player!;
        var evidence = await _resumeRun!.Observed.Task.WaitAsync(TimeSpan.FromSeconds(15));
        if (which == "resume-continue")
        {
            if (evidence.SeekRequests != 1 || Math.Abs(evidence.ActualMs - 6250) > HttpsFixtureResume.TargetToleranceMs ||
                evidence.PlayingFrameMs is null)
                throw new InvalidOperationException("Positive fixture resume lacked a matching seek callback and subsequent playing frame.");
        }
        else if (which == "resume-out-of-range")
        {
            if (evidence.SeekRequests != 0 || evidence.ActualMs != -1 || evidence.PlayingFrameMs is not null ||
                evidence.DurationMs is < 7900 or > 8100 || player.CatalogSmokeIsPlaying)
                throw new InvalidOperationException("Invalid fixture resume was treated as a successful start.");
        }
        else if (evidence.SeekRequests != 0 || evidence.ActualMs != 0 || evidence.PlayingFrameMs is null)
            throw new InvalidOperationException("Starting from the beginning was not confirmed without seeking.");

        player.CatalogSmokeCloseFile();
        await WaitFor("exact item focus after resume Back", () => _player is null &&
            ReferenceEquals(FocusManager.GetFocusedElement(_main.XamlRoot), selected));
        if (player.CatalogStopReport is not null || _metadataRequests != 1 ||
            _progressRequests != (fromStart ? 0 : 1))
            throw new InvalidOperationException("Unexpected fixture resume request or stop write.");
    }
}
#endif
