#if DEBUG
using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
namespace Viora.WinUI;

public partial class App
{
    private static string? SettingsPairProfile()
    {
        var root = Environment.GetEnvironmentVariable("TEMP");
        return root is not null &&
            root.EndsWith(@"viora-settings-pair-control\winui-profile\Temp", StringComparison.OrdinalIgnoreCase) &&
            File.Exists(Path.Combine(root, "fixture-only")) &&
            Environment.UserInteractive && Process.GetCurrentProcess().SessionId > 0 ? root : null;
    }

    private async void RunSettingsPair(string profile)
    {
        ShellWindow? window = null;
        try
        {
            window = new ShellWindow(new SeekPreference(Path.Combine(profile, "seek")),
                new ProviderDraftStore(Path.Combine(profile, "drafts")))
                { Title = "Viora owned Settings parity" };
            _window = window;
            window.Activate();
            await window.VerifySettingsPairAsync(profile);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("Owned Settings proof: " + ex.Message);
            Environment.ExitCode = 1;
            window?.Close();
            Exit();
        }
    }
}

internal sealed partial class ShellWindow
{
    internal async Task VerifySettingsPairAsync(string profile)
    {
        var watch = Stopwatch.StartNew();
        async Task Wait(Func<bool> result)
        {
            while (!result())
            {
                if (watch.Elapsed > TimeSpan.FromSeconds(80))
                    throw new TimeoutException("Matched Settings proof did not settle.");
                await Task.Delay(45);
            }
        }
        void Signal(string name, string text)
        {
            var p = Path.Combine(profile, name);
            File.WriteAllText(p + ".tmp", text);
            File.Move(p + ".tmp", p);
        }
        string pid = Environment.ProcessId.ToString(CultureInfo.InvariantCulture);
        await Wait(() => _root.XamlRoot is { IsHostVisible: true });
        SelectPage(ShellPage.Settings);
        await Wait(() => _settings?.Panel.IsLoaded == true && _subtitles.Count == 5 &&
            _subtitles.All(pair => pair.Button.IsLoaded));
        // Use the real Playback category focus, not a selected white subtitle.
        // The old/new comparison is of neutral Auto choice state, not shell focus.
        var settings = _settings!;
        settings.Categories[0].Button.Focus(FocusState.Programmatic);
        bool State() => _selected == ShellPage.Settings && ReferenceEquals(settings, _settings) &&
            settings.ActiveCategory == 0 && settings.SectionTitle.Text == "播放" &&
            _root.XamlRoot is { IsHostVisible: true, RasterizationScale: 1 } &&
            _subtitleChoice == SubtitleChoice.Auto &&
            _subtitles.Select(x => AutomationProperties.GetName(x.Button)).SequenceEqual(
                new[] { "跟随片源", "简体中文", "繁体中文", "英文", "不显示" }) &&
            _subtitles.All(x => x.Button.IsEnabled && x.Button.FocusState == FocusState.Unfocused &&
                AutomationProperties.GetItemStatus(x.Button) == (x.Value == 0 ? "已选择" : ""));
        object Bounds(FrameworkElement item)
        {
            var p = item.TransformToVisual(_root).TransformPoint(new Point());
            return new { x = p.X, y = p.Y, width = item.ActualWidth, height = item.ActualHeight };
        }
        await Wait(State);
        Signal("winui-settings-ready", pid);
        foreach (var (width, height) in new[] { (960, 540), (1600, 900) })
        {
            string size = $"{width}x{height}";
            await Wait(() => File.Exists(Path.Combine(profile, "winui-settings-request-" + size)) &&
                State() && AppWindow.ClientSize.Width == width && AppWindow.ClientSize.Height == height &&
                Math.Abs(_root.ActualWidth - width) < 1);
            await Task.Delay(120);
            if (!State() || AppWindow.ClientSize.Width != width || AppWindow.ClientSize.Height != height)
                throw new InvalidOperationException("Settings neutral state was lost after layout.");
            var help = settings.SubtitleHelp ?? throw new InvalidOperationException("Exact subtitle hover target absent.");
            if (help.Hover.IsOpen || help.Details.IsOpen)
                throw new InvalidOperationException("Expected closed help before real pointer hover.");
            var row = settings.Rows[0];
            if (row.Label.Text != "默认字幕" || row.Options.ActualHeight <= 0 || row.Options.ActualWidth <= 0)
                throw new InvalidOperationException("Actual subtitle options were not laid out.");
            var top = row.Label.TransformToVisual(_root).TransformPoint(new Point());
            var p = row.Options.TransformToVisual(_root).TransformPoint(new Point());
            var panelTop = settings.Panel.TransformToVisual(_root).TransformPoint(new Point());
            double bottom = p.Y + row.Options.ActualHeight;
            if (top.Y < panelTop.Y || bottom > panelTop.Y + settings.Panel.ActualHeight)
                throw new InvalidOperationException("Actual subtitle row was clipped in the current viewport.");
            Signal("winui-settings-state-" + size, JsonSerializer.Serialize(new
            {
                pid = Environment.ProcessId, route = "/settings", category = "playback", choice = "auto",
                neutralChoice = true, panel = Bounds(settings.Panel), anchor = Bounds(help.Button),
                subtitle = new { x = top.X, y = top.Y, width = row.Options.ActualWidth, height = bottom - top.Y },
                width, height, dpi = 96
            }));
            bool InViewport() => State() && AppWindow.ClientSize.Width == width &&
                AppWindow.ClientSize.Height == height;
            bool Open() => InViewport() && help.Hover.IsOpen && !help.Details.IsOpen &&
                help.HoverBody.ActualWidth > 0 && help.HoverBody.ActualHeight > 0;
            await Wait(() => File.Exists(Path.Combine(profile, "winui-settings-closed-request-" + size)) &&
                InViewport() && !help.Hover.IsOpen && !help.Details.IsOpen);
            Signal("winui-settings-closed-" + size, JsonSerializer.Serialize(new
            {
                pid = Environment.ProcessId, width, height, dpi = 96, visibleKnownText = false,
            }));

            int enters = 0, exits = 0, moves = 0;
            Point last = default;
            PointerEventHandler onEnter = (_, _) => enters++;
            PointerEventHandler onExit = (_, _) => exits++;
            PointerEventHandler onMoved = (_, args) =>
            {
                moves++;
                last = args.GetCurrentPoint(_root).Position;
            };
            help.Button.AddHandler(UIElement.PointerEnteredEvent, onEnter, true);
            help.Button.AddHandler(UIElement.PointerExitedEvent, onExit, true);
            _root.AddHandler(UIElement.PointerMovedEvent, onMoved, true);
            string diagnostic = Path.Combine(profile, "winui-settings-hover-progress-" + size);
            try
            {
                await Wait(() => File.Exists(Path.Combine(profile, "winui-settings-hover-request-" + size)));
                var deadline = Stopwatch.StartNew();
                while (!Open() && deadline.Elapsed.TotalMilliseconds < 4800)
                {
                    var origin = help.Button.TransformToVisual(null).TransformPoint(new Point());
                    var hits = VisualTreeHelper.FindElementsInHostCoordinates(new Point(
                        origin.X + help.Button.ActualWidth * .5, origin.Y + help.Button.ActualHeight * .5), _root)
                        .Take(8).Select(x => x.GetType().Name);
                    File.WriteAllText(diagnostic, JsonSerializer.Serialize(new { enters, exits, moves,
                        pointer = new { x = last.X, y = last.Y }, knownHit = string.Join("|", hits),
                        state = State(), hover = help.Hover.IsOpen, flyout = help.Details.IsOpen,
                        bodyWidth = help.HoverBody.ActualWidth, bodyHeight = help.HoverBody.ActualHeight }));
                    await Task.Delay(140);
                }
                if (!Open() || enters < 1 || moves < 1)
                    throw new InvalidOperationException("The native actual pointer-enter/open marker was not witnessed.");
            }
            finally
            {
                help.Button.RemoveHandler(UIElement.PointerEnteredEvent, onEnter);
                help.Button.RemoveHandler(UIElement.PointerExitedEvent, onExit);
                _root.RemoveHandler(UIElement.PointerMovedEvent, onMoved);
            }

            Signal("winui-settings-hover-" + size, JsonSerializer.Serialize(new
            {
                pid = Environment.ProcessId, width, height, dpi = 96, anchor = Bounds(help.Button),
                body = new { width = help.HoverBody.ActualWidth, height = help.HoverBody.ActualHeight },
                shell = new { width = help.Hover.ActualWidth, height = help.Hover.ActualHeight },
                visibleKnownText = help.HoverBody.Text == SubtitleHelpText,
                nativeAlternateOpen = help.Details.IsOpen, enters, exits, moves,
                style = new
                {
                    legacy = help.UseHoverSkin && help.AppliedHoverSkin,
                    outerCap = help.Hover.MaxWidth, horizontalPadding = help.Hover.Padding.Left,
                    verticalPadding = help.Hover.Padding.Top, radius = help.Hover.CornerRadius.TopLeft,
                }
            }));
            await Wait(() => File.Exists(Path.Combine(profile, "winui-settings-still-open-request-" + size)) && Open());
            Signal("winui-settings-still-open-" + size, JsonSerializer.Serialize(new
            {
                pid = Environment.ProcessId, width, height, dpi = 96,
                visibleKnownText = help.HoverBody.Text == SubtitleHelpText,
                nativeAlternateOpen = help.Details.IsOpen
            }));
            await Wait(() => !help.Hover.IsOpen && !help.Details.IsOpen && State());
        }
        await Wait(() => File.Exists(Path.Combine(profile, "winui-settings-done")) && State());
        var contrast = settings.SubtitleHelp!;
        if (!contrast.UseHoverSkin || !contrast.AppliedHoverSkin)
            throw new InvalidOperationException("Expected styled normal-theme owned fixture.");
        contrast.UseHoverSkin = false; // Exercise the exact fallback; never change Windows contrast settings.
        LayoutSubtitleHover(contrast);
        bool Unset(DependencyObject item, DependencyProperty property) =>
            Equals(item.ReadLocalValue(property), DependencyProperty.UnsetValue);
        if (!Unset(contrast.Hover, Microsoft.UI.Xaml.Controls.Control.BackgroundProperty) ||
            !Unset(contrast.Hover, Microsoft.UI.Xaml.Controls.Control.CornerRadiusProperty) ||
            !Unset(contrast.Hover, Microsoft.UI.Xaml.Controls.Control.BorderThicknessProperty) ||
            !Unset(contrast.Hover, Microsoft.UI.Xaml.Controls.Control.PaddingProperty) ||
            !Unset(contrast.Hover, FrameworkElement.MaxWidthProperty) ||
            !Unset(contrast.HoverBody, Microsoft.UI.Xaml.Controls.TextBlock.LineHeightProperty) ||
            !Unset(contrast.HoverBody, Microsoft.UI.Xaml.Controls.TextBlock.ForegroundProperty) ||
            contrast.Details.IsOpen || contrast.Hover.IsOpen ||
            new[] { "subtitle-v1", "compact-navigation-v1", "seek" }.Any(name => File.Exists(Path.Combine(profile, name))))
            throw new InvalidOperationException("Fallback did not return to stock or the owned preferences changed.");
        contrast.UseHoverSkin = true;
        LayoutSubtitleHover(contrast);
        Signal("winui-settings-contrast", "cleared-scoped-native-hover-no-global-theme-change");
        Signal("winui-settings-confirmed", pid);
    }
}
#endif
