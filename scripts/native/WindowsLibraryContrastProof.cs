#if DEBUG
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;

namespace Viora.WinUI;

// Scratch-only stand-in for the window-owned native ThemeSettings API. Never
// mutates/reads the operating system contrast setting.
internal sealed class OwnedSyntheticThemeSettings(WindowId windowId, bool high)
{
    private TypedEventHandler<OwnedSyntheticThemeSettings, object>? _changed;
    private bool _high = high;
    internal WindowId Window { get; } = windowId;
    internal int Reads { get; private set; }
    internal int Subscribers => _changed?.GetInvocationList().Length ?? 0;
    internal static List<OwnedSyntheticThemeSettings> Created { get; } = [];
    internal static bool NextHighContrast { get; set; }
    internal bool RejectReads { get; set; }
    internal bool HighContrast
    {
        get
        {
            ++Reads;
            if (RejectReads) throw new InvalidOperationException("Owned synthetic contrast value unavailable.");
            return _high;
        }
    }

    internal event TypedEventHandler<OwnedSyntheticThemeSettings, object> Changed
    {
        add => _changed += value;
        remove => _changed -= value;
    }
    internal static OwnedSyntheticThemeSettings CreateForWindowId(WindowId windowId)
    {
        var owner = new OwnedSyntheticThemeSettings(windowId, NextHighContrast);
        Created.Add(owner);
        return owner;
    }
    internal void Notify(bool enabled)
    {
        _high = enabled;
        _changed?.Invoke(this, new object());
    }
    internal Action LateNotification()
    {
        var retired = _changed ?? throw new InvalidOperationException("No active contrast handler.");
        return () => retired(this, new object());
    }
}

public partial class App
{
    private static string? LibraryContrastProofProfile()
    {
        var path = Environment.GetEnvironmentVariable("TEMP");
        return Environment.UserInteractive && Process.GetCurrentProcess().SessionId > 0 &&
            path is not null && path.EndsWith(@"viora-library-contrast-control\owned-profile\Temp", StringComparison.OrdinalIgnoreCase) &&
            File.Exists(Path.Combine(path, "fixture-only")) ? path : null;
    }

    private async void RunLibraryContrastProof(string profile)
    {
        ShellWindow? shell = null;
        try
        {
            shell = new ShellWindow(new SeekPreference(Path.Combine(profile, "seek-step-v1")),
                new ProviderDraftStore(Path.Combine(profile, "drafts-v1.bin")))
                { Title = "Viora owned contrast simulation window" };
            _window = shell;
            shell.Activate();
            await shell.VerifySyntheticLibraryContrastAsync(profile);
            File.WriteAllText(Path.Combine(profile, "passed"), Environment.ProcessId.ToString(CultureInfo.InvariantCulture));
        }
        catch (Exception error)
        {
            File.WriteAllText(Path.Combine(profile, "failure"), error.GetType().Name + ": " + error.Message);
            Environment.ExitCode = 1;
            shell?.Close();
            Exit();
        }
    }
}

internal sealed partial class ShellWindow
{
    internal async Task VerifySyntheticLibraryContrastAsync(string profile)
    {
        static async Task Wait(string stage, Func<bool> allow)
        {
            var t = Stopwatch.StartNew();
            while (!allow())
            {
                if (t.ElapsedMilliseconds > 7000) throw new TimeoutException(stage);
                await Task.Delay(35);
            }
        }
        async Task DrainPostedThemeChange()
        {
            var posted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            if (!DispatcherQueue.TryEnqueue(() => posted.SetResult())) throw new InvalidOperationException("Hosted queue closed.");
            await posted.Task;
        }

        Grid[] Decoration() => _root.Children.OfType<Grid>().Where(x => !x.IsHitTestVisible &&
            x.Children.Count == 2 && x.Children.All(c => c is Border { Background: RadialGradientBrush })).ToArray();

        static double[] Bounds(FrameworkElement item, FrameworkElement parent)
        {
            var p = item.TransformToVisual(parent).TransformPoint(new Point());
            return [p.X, p.Y, item.ActualWidth, item.ActualHeight];
        }
        double[] Foreground(LibraryChrome controls, Button picker) => new FrameworkElement[]
        { controls.Header, controls.Title, controls.Add, controls.Empty, controls.EmptyTitle, picker }
            .SelectMany(x => Bounds(x, _root)).ToArray();
        void Unchanged(LibraryChrome controls, Button picker, double[] prior)
        {
            if (!ReferenceEquals(_libraryChrome, controls) || !ReferenceEquals(_localLibraryAdd, picker) ||
                controls.Empty.Visibility != Visibility.Visible || !controls.Add.IsEnabled ||
                !picker.IsEnabled || controls.Add.FocusState != FocusState.Keyboard ||
                AutomationProperties.GetName(controls.Add) != "添加服务器" ||
                picker.Content as string != "添加本地视频" ||
                Foreground(controls,picker).Zip(prior).Any(p => Math.Abs(p.First - p.Second) > .1))
                throw new InvalidOperationException("Decorative contrast handling changed live controls, layout, or focus.");
        }

        await Wait("initial owned shell mounted", () => _root.IsLoaded && _root.XamlRoot is { IsHostVisible: true });
        SelectPage(ShellPage.Library);
        await Wait("empty Library and its first theme owner loaded", () =>
            _libraryChrome is { Empty.Visibility: Visibility.Visible, Add.IsEnabled: true } &&
            _localLibraryAdd is { IsLoaded: true } && OwnedSyntheticThemeSettings.Created.Count == 1 && Decoration().Length == 1);
        var first = OwnedSyntheticThemeSettings.Created.Single();
        if (first.Window.Value != AppWindow.Id.Value || first.Subscribers != 1)
            throw new InvalidOperationException("Expected exactly one current window-bound contrast subscription.");
        var controls = _libraryChrome!;
        var picker = _localLibraryAdd!;
        controls.Add.Focus(FocusState.Keyboard);
        await Wait("exact currently active Add control", () => controls.Add.FocusState == FocusState.Keyboard);
        var before = Foreground(controls, picker);
        first.Notify(true);
        await Wait("current contrast on removes only ambient", () => Decoration().Length == 0);
        Unchanged(controls,picker,before);
        first.Notify(false);
        await Wait("current contrast off restores one ambient", () => Decoration().Length == 1);
        Unchanged(controls,picker,before);

        var late = first.LateNotification();
        // Queue a notification without giving the UI dispatcher a turn before leaving.
        first.Notify(true);
        SelectPage(ShellPage.Settings);
        await Wait("old page unmounted and notification retired", () =>
            _selected == ShellPage.Settings && !controls.Header.IsLoaded && first.Subscribers == 0 && Decoration().Length == 0);
        OwnedSyntheticThemeSettings.NextHighContrast = true;
        SelectPage(ShellPage.Library);
        await Wait("new owner acknowledges initial contrast enabled", () => OwnedSyntheticThemeSettings.Created.Count == 2 &&
            _libraryChrome is { Add.IsEnabled: true, Empty.Visibility: Visibility.Visible } &&
            OwnedSyntheticThemeSettings.Created[1].Reads >= 1);
        var second = OwnedSyntheticThemeSettings.Created[1];
        if (ReferenceEquals(second,first) || second.Window.Value != AppWindow.Id.Value ||
            second.Subscribers != 1 || Decoration().Length != 0)
            throw new InvalidOperationException("A new Library painted in synthetic initial contrast, or lost its window owner.");
        second.Notify(false);
        await Wait("current new page restored normal ambient", () => Decoration().Length == 1);
        var sameLayer = Decoration().Single();
        var readsCurrent = second.Reads;
        var readsRetired = first.Reads;
        late();
        await DrainPostedThemeChange();
        if (Decoration().Length != 1 || !ReferenceEquals(sameLayer, Decoration().Single()) ||
            second.Reads != readsCurrent || first.Reads != readsRetired || first.Subscribers != 0)
            throw new InvalidOperationException("Retired callback mutated or reread active/retired decorations.");
        // A current window whose theme cannot be read falls back, and losing
        // that theme does not make an older already-posted callback current.
        var secondHeader = _libraryChrome!.Header;
        var lateSecond = second.LateNotification();
        second.RejectReads = true;
        second.Notify(false);
        await Wait("failed current theme read removes only ambient", () =>
            Decoration().Length == 0 && second.Subscribers == 0);
        var finalReadCount = second.Reads;
        lateSecond();
        await DrainPostedThemeChange();
        if (Decoration().Length != 0 || second.Reads != finalReadCount || second.Subscribers != 0)
            throw new InvalidOperationException("Retired unavailable theme was resurrected.");
        SelectPage(ShellPage.Settings);
        await Wait("second Library unmounted", () => _selected == ShellPage.Settings && !secondHeader.IsLoaded);
        OwnedSyntheticThemeSettings.NextHighContrast = false;
        SelectPage(ShellPage.Library);
        await Wait("fresh normal-contrast owner repaints once", () =>
            OwnedSyntheticThemeSettings.Created.Count == 3 &&
            _libraryChrome is { Add.IsEnabled: true, Empty.Visibility: Visibility.Visible } && Decoration().Length == 1);
        var third = OwnedSyntheticThemeSettings.Created[2];
        if (third.Reads < 1 || third.Subscribers != 1 || third.Window.Value != AppWindow.Id.Value)
            throw new InvalidOperationException("Expected a fresh owned subscription after read recovery.");
        UnchangedProducts();
        File.WriteAllText(Path.Combine(profile, "result"),
            "VIORA_LIBRARY_HC_SIMULATED: window owner attached once; only ambient on→off→on; initial contrast suppressed; " +
            "stale queued/replayed retired owner ignored; controls/focus unchanged; failed theme read removes ambient, fresh owner restores once; no Windows settings mutated");
        void UnchangedProducts()
        {
            foreach (var name in new[] { "seek-step-v1", "subtitle-v1", "drafts-v1.bin" })
                if (File.Exists(Path.Combine(profile, name)))
                    throw new InvalidOperationException("Decorative contrast change touched a synthetic preference/draft.");
        }
    }
}
#endif
