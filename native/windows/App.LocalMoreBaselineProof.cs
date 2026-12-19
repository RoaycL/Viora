#if DEBUG
using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Input;
using Windows.Foundation;
using Windows.Media.Core;
using Windows.Media.Playback;
using Windows.Storage.Streams;

namespace Viora.WinUI;

public partial class App
{
    private async void RunLocalMoreBaselineProof()
    {
        PlayerWindow? window = null;
        string? control = null;
        try
        {
            RateSmokeInput.RequireHostedProcess();
            string runner = Environment.GetEnvironmentVariable("RUNNER_TEMP") ?? "";
            int width = Environment.GetEnvironmentVariable("VIORA_MORE_BASELINE_WIDTH") switch { "960" => 960, "1600" => 1600, _ => 0 };
            if (!Path.IsPathFullyQualified(runner) || width == 0 ||
                Environment.GetEnvironmentVariable("GITHUB_REF") != "refs/heads/native/windows-local-more-baseline-proof" ||
                Environment.GetEnvironmentVariable("GITHUB_EVENT_NAME") != "push" ||
                Environment.GetEnvironmentVariable("GITHUB_JOB") != "baseline")
                throw new InvalidOperationException("Only the exact disposable baseline fixture.");
            control = Path.Combine(runner, "viora-local-more-baseline", width.ToString(CultureInfo.InvariantCulture));
            if (!File.Exists(Path.Combine(control, "owned-fixture")) ||
                (new DirectoryInfo(control).Attributes & FileAttributes.ReparsePoint) != 0)
                throw new InvalidOperationException("No exact requested fixture directory.");
            using var sample = typeof(App).Assembly.GetManifestResourceStream("Viora.Debug.AudioSwitch.b64") ??
                throw new InvalidDataException("Missing bundled synthetic source.");
            using var reader = new StreamReader(sample);
            byte[] bytes = Convert.FromBase64String(reader.ReadToEnd());
            if (bytes.Length != 54_477 || Convert.ToHexStringLower(SHA256.HashData(bytes)) !=
                "93ff293a2eaf059a96b4a1a8b620440165ba764ef898469360244476e5186a42")
                throw new InvalidDataException("Unexpected bundled synthetic source.");
            window = new PlayerWindow(static () => 10_000) { Title = "Viora owned More baseline" };
            _window = window;
            window.Activate();
            await window.VerifyLocalMoreBaseline(bytes, control, width);
            Console.WriteLine($"VIORA_OWNED_MORE_BASELINE {width}x{(width == 1600 ? 900 : 540)} pid={Environment.ProcessId} pointer=on/off keyboard=on/off");
            Console.Out.Flush();
            await Task.Delay(180);
            LocalMoreBaselineInput.AltF4(WinRT.Interop.WindowNative.GetWindowHandle(window));
        }
        catch (Exception e)
        {
            Console.Error.WriteLine(e);
            if (control is not null && Directory.Exists(control)) File.WriteAllText(Path.Combine(control, "failed"), e.ToString());
            Environment.ExitCode = 1;
            Exit();
        }
    }
}

public sealed partial class PlayerWindow
{
    internal async Task VerifyLocalMoreBaseline(byte[] bytes, string control, int width)
    {
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        int height = width == 1600 ? 900 : 540;
        async Task Wait(string stage, Func<bool> ready, int ms = 6000)
        {
            var since = Stopwatch.StartNew();
            while (!ready())
            {
                if (_closed || since.ElapsedMilliseconds > ms)
                    throw new TimeoutException($"{stage}: system={_useSystemTransport}/{Video.AreTransportControlsEnabled}; " +
                        $"more={PlayerMore.Visibility}/{PlayerMore.ActualWidth:F1}; bottom={PlayerBottom.Visibility}; " +
                        $"focus={FocusManager.GetFocusedElement(PlayerRoot.XamlRoot)?.GetType().Name}.");
                await Task.Delay(24);
            }
        }
        void Write(string x) => File.AppendAllText(Path.Combine(control,"state.txt"), x + "\n");
        Point Center() => PlayerMore.TransformToVisual(PlayerRoot).TransformPoint(
            new Point(PlayerMore.ActualWidth / 2, PlayerMore.ActualHeight / 2));
        bool Owns() => RateSmokeInput.OwnsForeground(hwnd);
        bool MoreReady() => Owns() && PlayerMore.IsLoaded && PlayerMore.IsEnabled && PlayerMore.IsTabStop &&
            PlayerMore.Visibility == Visibility.Visible && PlayerHeader.Visibility == Visibility.Visible &&
            PlayerMore.ActualWidth > 10 && PlayerMore.ActualHeight > 10;
        void Key(ushort k) => LocalMoreBaselineInput.Key(hwnd,k);
        async Task<bool> TraverseToMore()
        {
            if (!Video.Focus(FocusState.Keyboard))
                throw new InvalidOperationException("Could not put real keyboard focus on the owned Video to begin traversal.");
            for (int i = 0; i < 50; i++)
            {
                if (ReferenceEquals(FocusManager.GetFocusedElement(PlayerRoot.XamlRoot), PlayerMore))
                    return PlayerMore.FocusState == FocusState.Keyboard;
                Key(0x09);
                await Task.Delay(43);
            }
            return false;
        }
        async Task Mode(bool expected, string entry)
        {
            await Wait(entry, () => MoreReady() && _useSystemTransport == expected &&
                Video.AreTransportControlsEnabled == expected &&
                PlayerBottom.Visibility == (expected ? Visibility.Collapsed : Visibility.Visible) &&
                _player?.PlaybackSession.PlaybackState == MediaPlaybackState.Paused);
            Write($"{entry}: system={Video.AreTransportControlsEnabled}, VioraBottom={PlayerBottom.Visibility}, " +
                $"More={PlayerMore.Visibility}, realAnchor={Center()}, nativeStockFullscreen={Video.IsFullWindow}.");
        }
        void PointAtAndClick()
        {
            if (!MoreReady()) throw new InvalidOperationException("The current real More command is not reachable.");
            LocalMoreBaselineInput.Move(hwnd, Center(), false);
        }
        async Task Click()
        {
            PointAtAndClick();
            await Task.Delay(80);
            LocalMoreBaselineInput.Click(hwnd);
        }

        File.WriteAllText(Path.Combine(control,"ready"), Environment.ProcessId.ToString(CultureInfo.InvariantCulture));
        await Wait("actual owned 96-DPI viewport", () => File.Exists(Path.Combine(control, "start")) && Owns() &&
            AppWindow.ClientSize.Width == width && AppWindow.ClientSize.Height == height &&
            PlayerRoot.XamlRoot.RasterizationScale == 1, 15_000);
        Start(() => MediaSource.CreateFromStream(new MemoryStream(bytes, writable:false).AsRandomAccessStream(),"video/mp4"),
            null, 0, localSubtitles:true);
        var owner = _player ?? throw new InvalidOperationException("No live local owner.");
        owner.IsMuted = true;
        owner.IsLoopingEnabled = true;
        await Wait("real native local playback", () => _progress is { Started:true } &&
            owner.PlaybackSession.PlaybackState == MediaPlaybackState.Playing, 12_000);
        owner.Pause();
        await Mode(false, "initial local Viora controls");
        await Click();
        await Mode(true, "real pointer enables stock Windows controls");
        if (!await TraverseToMore()) throw new InvalidOperationException("More not reachable using actual Tab in system mode.");
        Key(0x0d);
        await Mode(false, "actual Tab/Enter returns from stock mode to Viora");
        if (!await TraverseToMore()) throw new InvalidOperationException("More not reachable using actual Tab in Viora mode.");
        Key(0x0d);
        await Mode(true, "actual Tab/Enter enables stock Windows controls");
        await Click();
        await Mode(false, "real pointer returns from stock mode to Viora");
        if (!ReferenceEquals(_player, owner)) throw new InvalidOperationException("Presentation fallback replaced the source.");
        Key(0x1b);
        await Wait("real Escape retires source", () => _player is null && PlayerMore.Visibility == Visibility.Collapsed);
        File.WriteAllText(Path.Combine(control,"result"), Environment.ProcessId.ToString(CultureInfo.InvariantCulture));
    }
}
#endif
