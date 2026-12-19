#if DEBUG
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;

namespace Viora.WinUI;

public partial class App
{
    private static string? SettingsHelpProofProfile()
    {
        var root = Environment.GetEnvironmentVariable("TEMP");
        return root is not null &&
            root.Contains(@"viora-settings-help-control\", StringComparison.OrdinalIgnoreCase) &&
            root.EndsWith(@"\Temp", StringComparison.OrdinalIgnoreCase) &&
            File.Exists(Path.Combine(root, "fixture-only")) ? root : null;
    }

    private async void RunSettingsHelpProof(string profile)
    {
        ShellWindow? window = null;
        try
        {
            RateSmokeInput.RequireHostedProcess();
            if (Environment.GetEnvironmentVariable("GITHUB_REF") != "refs/heads/native/windows-settings-seek-cycle-infotip-ci" ||
                Environment.GetEnvironmentVariable("GITHUB_JOB") != "settings-help")
                throw new InvalidOperationException("Unexpected Settings evidence scope.");
            new SubtitlePreference(profile).Write(SubtitleChoice.English);
            window = new ShellWindow(new SeekPreference(Path.Combine(profile, "seek-step-v1")),
                new ProviderDraftStore(Path.Combine(profile, "drafts")))
                { Title = "Viora owned subtitle help aperture" };
            _window = window;
            window.Activate();
            await window.VerifySettingsHelpProofAsync(profile);
        }
        catch (Exception error)
        {
            Console.Error.WriteLine("Owned subtitle help: " + error);
            File.WriteAllText(Path.Combine(profile, "failed"), error.GetType().Name + ": " + error.Message);
            Environment.ExitCode = 1;
            window?.Close();
            Exit();
        }
    }
}

internal sealed partial class ShellWindow
{
    internal async Task VerifySettingsHelpProofAsync(string profile)
    {
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        async Task Wait(string stage, Func<bool> allow, int milliseconds = 4500)
        {
            var age = Stopwatch.StartNew();
            while (!allow())
            {
                if (age.ElapsedMilliseconds >= milliseconds)
                    throw new TimeoutException(stage + "; focus=" +
                        FocusManager.GetFocusedElement(_root.XamlRoot)?.GetType().Name);
                await Task.Delay(30);
            }
        }
        void Signal(string name, string text)
        {
            string file = Path.Combine(profile, name);
            File.WriteAllText(file + ".tmp", text);
            File.Move(file + ".tmp", file);
        }
        await Wait("foreground shell", () => _root.XamlRoot is { IsHostVisible: true } &&
            RateSmokeInput.OwnsForeground(hwnd));
        SelectPage(ShellPage.Settings);
        await Wait("loaded playback preferences", () => _settings?.Panel.IsLoaded == true &&
            _subtitles.Count == 5 && _subtitles.All(x => x.Button.IsLoaded) &&
#if VIORA_HELP_PROOF_CANDIDATE
            _seekCycle?.Button.IsLoaded == true);
#else
            _steps.Count == 4);
#endif
        var settings = _settings!;
        var english = _subtitles[3].Button;
        bool IsFocused(FrameworkElement item) => ReferenceEquals(FocusManager.GetFocusedElement(_root.XamlRoot), item);
        bool Bools() => _selected == ShellPage.Settings && ReferenceEquals(settings, _settings) &&
            settings.ActiveCategory == 0 && !_writingPreference && _subtitleChoice == SubtitleChoice.English &&
            _subtitlePreference.Read() == (SubtitleChoice.English, true) &&
            _subtitles.Where(x => AutomationProperties.GetItemStatus(x.Button) == "已选择").Single().Value == 3 &&
            _seekPreference.Read() == (10, true) && _seekStepMs == 10_000 &&
#if VIORA_HELP_PROOF_CANDIDATE
            _seekCycle is { } cycle && AutomationProperties.GetItemStatus(cycle.Button) == "当前 10 秒";
#else
            _steps.Where(x => AutomationProperties.GetItemStatus(x.Button) == "已选择").Single().Value == 10;
#endif

        var preference = Path.Combine(profile, "subtitle-v1");
        byte[] before = File.ReadAllBytes(preference);
        long writeTime = File.GetLastWriteTimeUtc(preference).Ticks;
        int preferenceEvents = 0;
        using var watcher = new FileSystemWatcher(profile)
        {
            NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size,
            Filter = "*-v1*",
        };
        watcher.Changed += (_, _) => Interlocked.Increment(ref preferenceEvents);
        watcher.Created += (_, _) => Interlocked.Increment(ref preferenceEvents);
        watcher.Deleted += (_, _) => Interlocked.Increment(ref preferenceEvents);
        watcher.Renamed += (_, _) => Interlocked.Increment(ref preferenceEvents);
        watcher.EnableRaisingEvents = true;

        Dictionary<string, double[]> Geometry()
        {
            double[] Bounds(FrameworkElement item)
            {
                var p = item.TransformToVisual(_root).TransformPoint(new Point());
                return [ p.X, p.Y, item.ActualWidth, item.ActualHeight ];
            }
            var map = new Dictionary<string, double[]>(StringComparer.Ordinal)
            {
                ["panel"] = Bounds(settings.Panel),
                ["category"] = Bounds(settings.Categories[0].Button),
                ["search"] = Bounds(settings.Search),
                ["subtitle-label"] = Bounds(settings.Rows[0].Label),
                ["subtitle-help"] = Bounds(settings.SubtitleHelp!.Button),
                ["import"] = Bounds(_seekImportButton!),
                ["notice"] = Bounds(_preferenceNotice!),
            };
            foreach (var (value, button) in _subtitles) map.Add("subtitle-" + value, Bounds(button));
#if VIORA_HELP_PROOF_CANDIDATE
            map.Add("seek-cycle", Bounds(_seekCycle!.Button));
            const int expectedCount = 13;
#else
            map.Add("seek-label", Bounds(settings.Rows[1].Label));
            foreach (var (value, button) in _steps) map.Add("seek-" + value, Bounds(button));
            const int expectedCount = 17;
#endif
            if (map.Values.Any(x => x[2] <= 0 || x[3] <= 0) || map.Count != expectedCount)
                throw new InvalidOperationException($"Expected all existing controls mounted; found {map.Count}/{expectedCount} " +
                    string.Join(", ", map.Select(e => $"{e.Key}:{e.Value[2]:F1}x{e.Value[3]:F1}")));
            return map;
        }

        void ConfirmUnchanged(Dictionary<string,double[]> geometry)
        {
            if (!Bools() || File.GetLastWriteTimeUtc(preference).Ticks != writeTime ||
                !File.ReadAllBytes(preference).SequenceEqual(before) ||
                Volatile.Read(ref preferenceEvents) != 0 || File.Exists(Path.Combine(profile, "seek-step-v1")))
                throw new InvalidOperationException("Settings help wrote, selected, or replaced a preference.");
            var now = Geometry();
            if (geometry.Any(e => !now.TryGetValue(e.Key, out double[]? values) ||
                e.Value.Zip(values).Any(x => Math.Abs(x.First - x.Second) > .25)))
                throw new InvalidOperationException("Help interaction moved an existing Settings control.");
        }

        Signal("ready", Environment.ProcessId.ToString(CultureInfo.InvariantCulture));
        foreach (var (width, height) in new[] { (960, 540), (1600, 900) })
        {
            string size = $"{width}x{height}";
            await Wait("exact requested client dimensions " + size, () =>
                File.Exists(Path.Combine(profile, "request-" + size)) &&
                AppWindow.ClientSize.Width == width && AppWindow.ClientSize.Height == height &&
                _root.XamlRoot.RasterizationScale == 1 &&
                RateSmokeInput.OwnsForeground(hwnd), 15000);
            await Task.Delay(220);
            if (!english.Focus(FocusState.Keyboard)) throw new InvalidOperationException("Cannot focus existing choice.");
            await Wait("existing choice keyboard focus", () => IsFocused(english));
            var geometry = Geometry();
#if VIORA_HELP_PROOF_CANDIDATE
            const string expectedCopy = "从下次打开本地视频起生效。“跟随片源”保留片源默认字幕。指定语言时自动匹配，同等匹配优先内嵌；找不到匹配则沿用片源默认。“不显示”关闭起播字幕，但播放时仍可手动选择。";
            var help = settings.SubtitleHelp ?? throw new InvalidOperationException("The actual help button is missing.");
            if (!help.Button.IsLoaded || !help.Button.IsTabStop || !help.Button.IsEnabled ||
                AutomationProperties.GetName(help.Button) != "默认字幕说明" ||
                AutomationProperties.GetHelpText(help.Button) != expectedCopy ||
                help.HoverBody.Text != expectedCopy || help.DetailsBody.Text != expectedCopy)
                throw new InvalidOperationException("Actual accessible help or truthful text mismatch.");
            static double[] WrappedBody(TextBlock body)
            {
                if (body.TextWrapping != TextWrapping.Wrap || body.TextTrimming != TextTrimming.None ||
                    body.ActualWidth <= 0 || body.ActualWidth > body.MaxWidth + 1 ||
                    body.ActualHeight <= body.FontSize * 1.5)
                    throw new InvalidOperationException("The exact longer help did not wrap into a visible bounded block.");
                return [body.ActualWidth, body.ActualHeight, body.MaxWidth];
            }
            int enterCount = 0, exitCount = 0, mouseMoveCount = 0;
            Point observed = default;
            PointerEventHandler onEnter = (_, _) => enterCount++;
            PointerEventHandler onExit = (_, _) => exitCount++;
            PointerEventHandler onMove = (_, evt) =>
            {
                mouseMoveCount++;
                observed = evt.GetCurrentPoint(_root).Position;
            };
            help.Button.AddHandler(UIElement.PointerEnteredEvent, onEnter, true);
            help.Button.AddHandler(UIElement.PointerExitedEvent, onExit, true);
            _root.AddHandler(UIElement.PointerMovedEvent, onMove, true);
            string HoverState()
            {
                var to = help.Button.TransformToVisual(_root).TransformPoint(new Point());
                var top = help.Button.TransformToVisual(null).TransformPoint(new Point());
                var names = string.Join(",", VisualTreeHelper.FindElementsInHostCoordinates(
                    new Point(top.X + help.Button.ActualWidth / 2, top.Y + help.Button.ActualHeight / 2), _root)
                    .Take(12).Select(x => x.GetType().Name));
                return $"enters={enterCount}; exits={exitCount}; moves={mouseMoveCount}; observed={observed}; target={to}; " +
                    $"button={help.Button.ActualWidth}x{help.Button.ActualHeight}; thumb={help.Hover.IsOpen}; flyout={help.Details.IsOpen}; hit={names}";
            }
            void MoveTo(UIElement item, double x, double y) =>
                SettingsHelpProbeInput.Move(hwnd, item.TransformToVisual(_root).TransformPoint(new Point(x, y)));
            void ToHelp() => MoveTo(help.Button, help.Button.ActualWidth * .5, help.Button.ActualHeight * .5);
            void Away() => MoveTo(settings.Panel, settings.Panel.ActualWidth * .9, settings.Panel.ActualHeight * .7);
            SettingsHelpProbeInput.Key(hwnd, 0x26); // Up from the selected option to its help.
            await Wait("real Up focuses accessible help", () => IsFocused(help.Button));
            SettingsHelpProbeInput.Key(hwnd, 0x0d);
            await Wait("real Enter opens explanation", () => help.Details.IsOpen && !help.Hover.IsOpen);
            await Wait("visible keyboard explanation", () => help.DetailsBody.ActualWidth > 0 && help.DetailsBody.ActualHeight > 0);
            var flyoutGeometry = WrappedBody(help.DetailsBody);
            ConfirmUnchanged(geometry);
            SettingsHelpProbeInput.Key(hwnd, 0x1b);
            await Wait("real Escape closes explanation and keeps Settings focus", () => !help.Details.IsOpen && IsFocused(help.Button));
            SettingsHelpProbeInput.Key(hwnd, 0x28);
            await Wait("real Down returns to the same choice", () => IsFocused(english));
            ConfirmUnchanged(geometry);

            File.AppendAllText(Path.Combine(profile,"progress"), "routed Up/Enter/Escape/Down passed " + size + Environment.NewLine);
            Away();
            await Task.Delay(100);
            ToHelp();
            try { await Wait("real pointer hover opens tooltip", () => help.Hover.IsOpen && !help.Details.IsOpen); }
            catch (TimeoutException error) { throw new InvalidOperationException(error.Message + "; " + HoverState(), error); }
            await Wait("visible hover explanation", () => help.HoverBody.ActualWidth > 0 && help.HoverBody.ActualHeight > 0);
            var hoverGeometry = WrappedBody(help.HoverBody);
            if (!IsFocused(english))
                throw new InvalidOperationException("Hover never painted the hint or stole keyboard focus.");
            ConfirmUnchanged(geometry);
            Away();
            await Wait("pointer exit closes tooltip", () => !help.Hover.IsOpen);
            ConfirmUnchanged(geometry);

            ToHelp();
            await Wait("hover again before actual click", () => help.Hover.IsOpen);
            SettingsHelpProbeInput.Click(hwnd);
            await Wait("actual pointer activation opens one explanation", () => help.Details.IsOpen && !help.Hover.IsOpen);
            ConfirmUnchanged(geometry);
            Away();
            SettingsHelpProbeInput.Key(hwnd, 0x1b);
            await Wait("Escape closes pointer explanation", () => !help.Details.IsOpen);
            await Task.Delay(180);
            ConfirmUnchanged(geometry);
            _root.RemoveHandler(UIElement.PointerMovedEvent, onMove);
            help.Button.RemoveHandler(UIElement.PointerEnteredEvent, onEnter);
            help.Button.RemoveHandler(UIElement.PointerExitedEvent, onExit);
#endif
            Signal("state-" + size, JsonSerializer.Serialize(new
            {
                pid = Environment.ProcessId, width, height, dpi = 96, controls = geometry,
                focusAndWritesSafe = true,
#if VIORA_HELP_PROOF_CANDIDATE
                realPointerAndKeyboard = true, exactCopy = true,
                hoverGeometry, flyoutGeometry
#else
                realPointerAndKeyboard = false
#endif
            }));
        }
        await Wait("runner completed comparison", () => File.Exists(Path.Combine(profile, "done")), 12000);
        Signal("confirmed", Environment.ProcessId.ToString(CultureInfo.InvariantCulture));
    }
}

internal static class SettingsHelpProbeInput
{
    [StructLayout(LayoutKind.Sequential)] private struct XY { internal int X, Y; }
    [StructLayout(LayoutKind.Explicit, Size = 40)]
    private struct Input
    {
        [FieldOffset(0)] internal uint Type;
        [FieldOffset(8)] internal ushort Key;
        [FieldOffset(8)] internal int X;
        [FieldOffset(12)] internal int Y;
        [FieldOffset(12)] internal uint KeyFlags;
        [FieldOffset(20)] internal uint MouseFlags;
    }
    [DllImport("user32.dll", SetLastError = true)] private static extern bool ClientToScreen(IntPtr window, ref XY position);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] private static extern IntPtr WindowFromPoint(XY location);
    [DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr window, uint kind);
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out XY position);
    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int id);
    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int key);
    [DllImport("user32.dll", SetLastError = true)] private static extern uint SendInput(uint count, Input[] events, int size);

    private static void Before(IntPtr hwnd, bool mouse)
    {
        RateSmokeInput.RequireHostedProcess();
        if (!RateSmokeInput.OwnsForeground(hwnd) ||
            (mouse && (!GetCursorPos(out var p) || GetAncestor(WindowFromPoint(p), 2) != hwnd)) ||
            new[] { 1, 0x10, 0x11, 0x12, 0x5B, 0x5C }.Any(key => GetAsyncKeyState(key) < 0))
            throw new InvalidOperationException("The exact owned synthetic foreground is not safe for test input.");
    }

    internal static void Move(IntPtr hwnd, Point client)
    {
        Before(hwnd, false);
        var p = new XY { X = (int)Math.Round(client.X), Y = (int)Math.Round(client.Y) };
        if (!ClientToScreen(hwnd, ref p) || GetAncestor(WindowFromPoint(p), 2) != hwnd)
            throw new InvalidOperationException("The approved pointer target is not within the owned window.");
        var left = GetSystemMetrics(76);
        var top = GetSystemMetrics(77);
        var width = GetSystemMetrics(78);
        var height = GetSystemMetrics(79);
        if (width <= 1 || height <= 1 || p.X < left || p.Y < top ||
            p.X >= left + width || p.Y >= top + height) throw new InvalidOperationException("Unexpected hosted monitor.");
        var input = new Input
        {
            X = (int)Math.Round((p.X - left + 0.5) * 65536 / width),
            Y = (int)Math.Round((p.Y - top + 0.5) * 65536 / height),
            MouseFlags = 0x0001 | 0x4000 | 0x8000 | 0x2000, // MOVE, VIRTUALDESK, ABSOLUTE, NOCOALESCE.
        };
        if (SendInput(1, [input], Marshal.SizeOf<Input>()) != 1)
            throw new InvalidOperationException("The owned synthetic pointer move was not delivered.");
    }

    internal static void Click(IntPtr hwnd)
    {
        Before(hwnd, true);
        Pair(hwnd, new Input { MouseFlags = 0x02 }, new Input { MouseFlags = 0x04 }, true);
    }

    internal static void Key(IntPtr hwnd, ushort key)
    {
        if (key is not (0x26 or 0x28 or 0x0d or 0x1b) || GetAsyncKeyState(key) < 0)
            throw new InvalidOperationException("Unexpected test key.");
        Before(hwnd, false);
        uint extended = key is 0x26 or 0x28 ? 1u : 0u;
        Pair(hwnd, new Input { Type = 1, Key = key, KeyFlags = extended },
            new Input { Type = 1, Key = key, KeyFlags = extended | 2 }, false);
    }

    private static void Pair(IntPtr hwnd, Input down, Input up, bool mouse)
    {
        Before(hwnd, mouse);
        int size = Marshal.SizeOf<Input>();
        uint sent = SendInput(2, [down, up], size);
        if (sent == 1 && RateSmokeInput.OwnsForeground(hwnd)) _ = SendInput(1, [up], size);
        if (sent != 2) throw new InvalidOperationException("Synthetic input was not fully delivered.");
    }
}
#endif
