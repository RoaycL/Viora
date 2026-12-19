#if DEBUG
using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Foundation;
using Windows.Storage.Streams;
using Windows.UI;
using Windows.UI.ViewManagement;

namespace Viora.WinUI;

public partial class App
{
    private async void VerifyOwnedHomeHeroTypography()
    {
        Window? host = null;
        try
        {
            RateSmokeInput.RequireHostedProcess();
            const string branch = "refs/heads/native/windows-home-hero-type-shelf-ci";
            string temp = Path.GetFullPath(Environment.GetEnvironmentVariable("RUNNER_TEMP")!);
            string proof = Path.GetFullPath(Environment.GetEnvironmentVariable("VIORA_DEBUG_HOME_HERO_TYPOGRAPHY")!);
            if (Environment.GetEnvironmentVariable("GITHUB_REF") != branch ||
                Path.GetDirectoryName(proof) != temp || Path.GetFileName(proof) != "viora-owned-hero-type-proof" ||
                !Directory.Exists(proof)) throw new InvalidOperationException("Unexpected Home Headline fixture destination.");

            byte[] art = Convert.FromBase64String("/9j/4AAQSkZJRgABAQAAAQABAAD/2wBDAAUDBAQEAwUEBAQFBQUGBwwIBwcHBw8LCwkMEQ8SEhEPERETFhwXExQaFRERGCEYGh0dHx8fExciJCIeJBweHx7/2wBDAQUFBQcGBw4ICA4eFBEUHh4eHh4eHh4eHh4eHh4eHh4eHh4eHh4eHh4eHh4eHh4eHh4eHh4eHh4eHh4eHh4eHh7/wAARCAASACADASIAAhEBAxEB/8QAHwAAAQUBAQEBAQEAAAAAAAAAAAECAwQFBgcICQoL/8QAtRAAAgEDAwIEAwUFBAQAAAF9AQIDAAQRBRIhMUEGE1FhByJxFDKBkaEII0KxwRVS0fAkM2JyggkKFhcYGRolJicoKSo0NTY3ODk6Q0RFRkdISUpTVFVWV1hZWmNkZWZnaGlqc3R1dnd4eXqDhIWGh4iJipKTlJWWl5iZmqKjpKWmp6ipqrKztLW2t7i5usLDxMXGx8jJytLT1NXW19jZ2uHi4+Tl5ufo6erx8vP09fb3+Pn6/8QAHwEAAwEBAQEBAQEBAQAAAAAAAAECAwQFBgcICQoL/8QAtREAAgECBAQDBAcFBAQAAQJ3AAECAxEEBSExBhJBUQdhcRMiMoEIFEKRobHBCSMzUvAVYnLRChYkNOEl8RcYGRomJygpKjU2Nzg5OkNERUZHSElKU1RVVldYWVpjZGVmZ2hpanN0dXZ3eHl6goOEhYaHiImKkpOUlZaXmJmaoqOkpaanqKmqsrO0tba3uLm6wsPExcbHyMnK0tPU1dbX2Nna4uPk5ebn6Onq8vP09fb3+Pn6/9oADAMBAAIRAxEAPwDzWiiiv1U/Oj0eiiivyo+UPOKKKK/VT6s9Hooor8qPlD//2Q==");
            if (Convert.ToHexStringLower(SHA256.HashData(art)) !=
                "79b5baec0c3ee6ffb3697280c50a14c7bca455fb983b5ad315b1228e3e7ec06f")
                throw new InvalidOperationException("Exact frozen owned backdrop differs.");
            var bitmap = new BitmapImage();
            using (var stream = new InMemoryRandomAccessStream())
            {
                using (var writer = new DataWriter(stream.GetOutputStreamAt(0)))
                {
                    writer.WriteBytes(art);
                    await writer.StoreAsync();
                    writer.DetachStream();
                }
                stream.Seek(0);
                await bitmap.SetSourceAsync(stream);
            }
            var wall = new SolidColorBrush(Color.FromArgb(255, 7, 8, 11));
            const BindingFlags PrivateInstance = BindingFlags.Instance | BindingFlags.NonPublic;
            var homeType = typeof(LegacyPopulatedHomeSurface);
            var rootObserver = homeType.GetField("_heroTypographyRoot", PrivateInstance)!;
            var fontObserver = homeType.GetField("_homeTextScaleChanged", PrivateInstance)!;
            var dpiApplied = homeType.GetField("_heroAppliedDpi", PrivateInstance)!;
            var cap = homeType.GetMethod("RoundHomeHeroTitleCap", BindingFlags.Static | BindingFlags.NonPublic)!;
            int mathCases = 0;
            foreach (double dpi in new[] { 1.0, 1.25, 1.5, 2.0 })
            foreach (double textScale in new[] { 1.0, 1.5, 2.0 })
            foreach (double nominal in new[] { 112 * .6, 160 * (1600.0 / 2240) })
            {
                double raw = nominal * textScale;
                var rounded = (double)cap.Invoke(null, new object[] { raw, dpi })!;
                if (rounded + .0000001 < raw || rounded > raw + 1 / dpi + .0000001 ||
                    Math.Abs(rounded * dpi - Math.Round(rounded * dpi)) > .0000001)
                    throw new InvalidOperationException("Nonphysical or prematurely clipped typography line cap.");
                mathCases++;
            }
            int observedMounts = 0;
            LegacyPopulatedHomeSurface? previous = null;
            var root = new Grid { Background = wall };
            host = new Window { Title = "Viora owned Home headline", Content = root };
            _window = host;
            host.Activate(); 
            static void Noop() { }
            foreach (var width in new[] { 960, 1600 })
            {
                int height = width == 960 ? 540 : 900;
                (double X, double Y, double Width, double Height)? baselineAction = null;
                foreach (var (tag, title, overview) in new (string, string, string?)[]
                {
                    ("short", "夜航", null),
                    ("exact8", "星海长夜追光再启", null),
                    ("long", "在风起的天际追逐星光时听见海潮的回响", null),
                    ("extreme", new string('峡', 96), "这是合成概要，用于验证已有真实摘要字段继续显示。"),
                })
                {
                    string prefix = Path.Combine(proof, $"{tag}-{width}x{height}");
                    await Wait(() => File.Exists(prefix + ".start"), "Desktop did not request its exact stage.");
                    var begin = new LegacyHomeSpotlight("夜航", null, null, wall, Noop, "最近入库");
                    int detailConfirmed = 0;
                    LegacyHomePoster Card(LegacyHomeSpotlight spotlight) => new(
                        new LegacyPoster(spotlight.Title, null, null, wall, null, Noop), spotlight);
                    var second = new LegacyHomeSpotlight("星图", null, null, wall, Noop, "最近入库");
                    var selected = new LegacyHomeSpotlight(title, overview, bitmap, wall, () => ++detailConfirmed, "最近入库");
                    var exact = Card(selected);
                    var home = new LegacyPopulatedHomeSurface(begin,
                        [new LegacyHomeRail("最近入库", [Card(begin), Card(second), exact])],
                        deferSpotlight: true);
                    root.Children.Clear();
                    root.Children.Add(home);
                    await Wait(() => home.IsLoaded && root.XamlRoot is { } xr &&
                        Math.Abs(xr.Size.Width - width) < 1 && Math.Abs(xr.Size.Height - height) <= 1 &&
                        Math.Abs(xr.RasterizationScale - 1) < .001, "No mounted exact WinUI client.");
                    if (previous is { } retired)
                        await Wait(() => !retired.IsLoaded && rootObserver.GetValue(retired) is null && fontObserver.GetValue(retired) is null,
                            "Detached Home retained a DPI or text settings subscription.");
                    previous = home;
                    if (!ReferenceEquals(rootObserver.GetValue(home), home.XamlRoot) ||
                        fontObserver.GetValue(home) is not TypedEventHandler<UISettings, object> originalObserver)
                        throw new InvalidOperationException("Mounted Home did not observe its own root and live text settings.");
                    var scroll = home.Children.OfType<ScrollViewer>().Single();
                    var hero = (Border)((StackPanel)scroll.Content).Children[0];
                    var copy = (StackPanel)hero.Child;
                    var heading = (StackPanel)copy.Children[0];
                    var box = (Border)heading.Children[1];
                    var label = (TextBlock)box.Child;
                    var action = (Button)copy.Children[2];
                    var target = home.FixturePointerTarget(exact)!;
                    if (!home.TryPresentSpotlight(selected, bitmap) || !target.Focus(FocusState.Keyboard))
                        throw new InvalidOperationException("The owned third card did not present exact selected artwork and focus.");
                    // Focus auto-reveal can enqueue a view change on the
                    // next composition frame. Observe it first, then set the
                    // identical zero anchor used by the frozen legacy proof.
                    await Wait(() => ReferenceEquals(FocusManager.GetFocusedElement(home.XamlRoot), target) &&
                        box.ActualWidth > 0 && label.ActualHeight > 0 && action.ActualHeight > 0,
                        "Selected Home or measured headline did not settle.");
                    bool stableZero = false;
                    for (int settle = 0; settle < 6 && !stableZero; settle++)
                    {
                        await Task.Delay(120);
                        scroll.ChangeView(null, 0, null, disableAnimation: true);
                        await Task.Delay(120);
                        stableZero = AtZero();
                    }
                    if (!stableZero) throw new InvalidOperationException(
                        $"Selected zero-offset state changed during layout: {tag}/{width}, scroll={scroll.VerticalOffset}, exactFocus={ReferenceEquals(FocusManager.GetFocusedElement(home.XamlRoot), target)}.");

                    double scale = ShellLayout.Scale(root.XamlRoot.Size.Width);
                    double size = width == 960 ? (title.Length > 8 ? 56 : 76) : (title.Length > 8 ? 72 : 100);
                    Rect Bounds(FrameworkElement el) => el.TransformToVisual(root).TransformBounds(
                        new Rect(0, 0, el.ActualWidth, el.ActualHeight));
                    Rect bounds = Bounds(box), text = Bounds(label), hit = Bounds(action);
                    if (label.Text != title || Math.Abs(label.FontSize - size * scale) > .025 ||
                        Math.Abs(label.LineHeight - size * scale) > .025 ||
                        label.CharacterSpacing != (int)Math.Round(2000 / size) || label.MaxLines != 2 ||
                        label.FontFamily.Source != "ms-appx:///Assets/Fonts/MiSans-700.ttf#MiSans" ||
                        label.TextTrimming != TextTrimming.CharacterEllipsis ||
                        (tag is "long" or "extreme") && label.ActualHeight < 2 * label.LineHeight - .1 ||
                        bounds.Width > 760 * scale + 1 || text.Bottom > bounds.Bottom + 1 || 
                        bounds.Bottom >= hit.Top || Math.Abs(hit.Height - 70 * scale) > 1 ||
                        Math.Abs(hit.Bottom - (hero.ActualHeight - 56 * scale)) > 1.2 ||
                        Math.Abs(hit.X - 176 * scale) > 1)
                        throw new InvalidOperationException($"Headline/CTA contract changed at {tag}/{width} (hero={hero.ActualHeight}: title={text}, box={bounds}, action={hit}, family={label.FontFamily.Source}, font={label.FontSize}, line={label.LineHeight}, max={label.MaxLines}, tracking={label.CharacterSpacing}, trim={label.TextTrimming}, expected={size * scale}).");
                    if (baselineAction is { } baseline &&
                        (Math.Abs(hit.X - baseline.X) > .1 || Math.Abs(hit.Y - baseline.Y) > .1 ||
                         Math.Abs(hit.Width - baseline.Width) > .1 || Math.Abs(hit.Height - baseline.Height) > .1))
                        throw new InvalidOperationException($"Detail hitbox moved across titles at {width}.");
                    baselineAction ??= (hit.X, hit.Y, hit.Width, hit.Height);
                    var ready = JsonSerializer.Serialize(new { pid = Environment.ProcessId, tag, title, width, height,
                        actualWidth = root.XamlRoot.Size.Width, actualHeight = root.XamlRoot.Size.Height,
                        offset = scroll.VerticalOffset, scale, font = label.FontSize, glyph = new[] { text.Left, text.Top, text.Right, text.Bottom },
                        box = new[] { bounds.Left, bounds.Top, bounds.Right, bounds.Bottom },
                        cta = new[] { hit.X, hit.Y, hit.Width, hit.Height }, selected = 2 });
                    File.WriteAllText(prefix + ".json", ready);
                    File.WriteAllText(prefix + ".ready", "ready");
                    await Wait(() => File.Exists(prefix + ".done"), "Desktop did not capture the exact selected stage.");
                    if (!AtZero() || !action.Focus(FocusState.Keyboard))
                        throw new InvalidOperationException("Capture changed exact card focus or lost native Details focus.");
                    await Wait(() => ReferenceEquals(FocusManager.GetFocusedElement(home.XamlRoot), action),
                        "Detail button did not take keyboard focus.");
                    File.WriteAllText(prefix + ".key-ready", "ready");
                    await Wait(() => detailConfirmed == 1, "Actual Enter did not invoke Details exactly once.");
                    Console.WriteLine("VIORA_HOME_HERO_TYPE " + ready);

                    if (tag == "extreme")
                    {
                        // Prove detach/re-attach on the same real root, then
                        // inject only the callback signal and a diagnostic
                        // cache value. This does not change Windows settings.
                        root.Children.Remove(home);
                        await Wait(() => !home.IsLoaded && rootObserver.GetValue(home) is null &&
                            fontObserver.GetValue(home) is null, "Detached Home retained its settings observers.");
                        root.Children.Add(home);
                        await Wait(() => home.IsLoaded && ReferenceEquals(rootObserver.GetValue(home), home.XamlRoot) &&
                            fontObserver.GetValue(home) is TypedEventHandler<UISettings, object>,
                            "Remounted Home did not rebind to its observed root.");
                        var currentObserver = (TypedEventHandler<UISettings, object>)fontObserver.GetValue(home)!;
                        if (ReferenceEquals(currentObserver, originalObserver)) throw new InvalidOperationException("Observers survived a mount.");
                        dpiApplied.SetValue(home, -1d);
                        var settings = new UISettings();
                        await Task.Run(() => originalObserver(settings, new object()));
                        await Task.Delay(100); // stale generation must not dispatch to the new mount
                        if ((double)dpiApplied.GetValue(home)! != -1d)
                            throw new InvalidOperationException("A stale mounted overlay settings callback escaped retirement.");
                        await Task.Run(() => currentObserver(settings, new object()));
                        await Wait(() => (double)dpiApplied.GetValue(home)! == home.XamlRoot.RasterizationScale,
                            "Live text-settings callback did not recompute current root metrics on the UI thread.");
                        observedMounts++;
                    }

                    bool AtZero() => Math.Abs(scroll.VerticalOffset) < .3 &&
                        ReferenceEquals(FocusManager.GetFocusedElement(home.XamlRoot), target) &&
                        home.Children.OfType<Border>().First().Background is ImageBrush brush &&
                        ReferenceEquals(brush.ImageSource, bitmap);
                }
            }
            if (mathCases != 24 || observedMounts != 2) throw new InvalidOperationException("Expected both mount generations.");
            Console.WriteLine($"VIORA_HOME_HERO_TYPE_METRICS=passed arithmetic={mathCases} remount={observedMounts}");
            Console.WriteLine("VIORA_HOME_HERO_TYPE_FOCUS=passed");
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            Environment.ExitCode = 1;
        }
        finally { host?.Close(); Exit(); }

        static async Task Wait(Func<bool> condition, string reason)
        {
            var started = System.Diagnostics.Stopwatch.StartNew();
            while (!condition())
            {
                if (started.Elapsed.TotalSeconds >= 22) throw new TimeoutException(reason);
                await Task.Delay(25);
            }
        }
    }
}
#endif