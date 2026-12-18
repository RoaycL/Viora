#if DEBUG
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;

namespace Viora.WinUI;

public partial class App
{
    private async void RunDetailTitleGeometryProbe()
    {
        Window? host = null;
        try
        {
            if (Environment.GetEnvironmentVariable("GITHUB_ACTIONS") != "true" ||
                Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT") != "github-hosted" ||
                Environment.GetEnvironmentVariable("GITHUB_REPOSITORY") != "RoaycL/Viora" ||
                Environment.GetEnvironmentVariable("GITHUB_REF") != "refs/heads/native/windows-detail-title-verify" ||
                Environment.GetEnvironmentVariable("GITHUB_JOB") != "owned-detail-title" ||
                Process.GetCurrentProcess().SessionId <= 0 || !Environment.UserInteractive)
                throw new InvalidOperationException("Expected only the owned Windows detail geometry job.");

            var stage = new Grid { HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top };
            var frame = new ScrollViewer
            {
                Content = stage, HorizontalScrollMode = ScrollMode.Enabled,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden,
                VerticalScrollMode = ScrollMode.Enabled, VerticalScrollBarVisibility = ScrollBarVisibility.Hidden,
            };
            host = new Window { Content = frame, Title = "Viora - owned detail title geometry" };
            _window = host;
            host.AppWindow.Resize(new Windows.Graphics.SizeInt32 { Width = 1080, Height = 720 });
            host.Activate();

            // Exact content dimensions are requested in DIPs, independently of
            // the hosted shell's monitor bounds and physical-pixel DPI.
            foreach (var (width, height, scale) in new[] { (1600, 900, 5d / 7), (960, 540, .6) })
            {
                stage.Width = width;
                stage.Height = height;
                foreach (bool isLong in new[] { false, true })
                {
                    string label = isLong ? string.Concat(Enumerable.Repeat("星图夜航月下沉静", 7)) : "夜航";
                    bool invoked = false;
                    var action = new Button { Content = "返回" };
                    action.Click += (_, _) => invoked = true;
                    var rows = new Border { Height = 900 };
                    var paint = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 25, 43, 60));
                    var detail = new LegacyDetailSurface(null, paint, label, action, rows);
                    stage.Children.Clear();
                    stage.Children.Add(detail);
                    var clock = Stopwatch.StartNew();
                    TextBlock? title = null;
                    double font = (isLong ? 72 : 100) * scale;
                    while (!detail.IsLoaded || !Near(detail.ActualWidth, width) || !Near(detail.ActualHeight, height) ||
                           (title = TextBlocks(detail).SingleOrDefault(x => x.Text == label)) is null ||
                           !Near(title.FontSize, font) || title.ActualWidth <= 0 || title.ActualHeight <= 0)
                    {
                        if (clock.Elapsed > TimeSpan.FromSeconds(4))
                            throw new TimeoutException($"Expected {width}x{height} DIPs and {font:F2} title; got " +
                                $"{detail.ActualWidth:F2}x{detail.ActualHeight:F2}, {title?.FontSize:F2}.");
                        await Task.Delay(30);
                    }

                    // Font size and measured box, not just requested inputs.
                    double max = 1000 * scale;
                    if (!Near(title.MaxWidth, max) || !Near(title.LineHeight, font) ||
                        title.MaxLines != 2 || title.TextTrimming != TextTrimming.CharacterEllipsis ||
                        title.CharacterSpacing != (isLong ? 28 : 20) || title.FontWeight.Weight != 700 ||
                        title.FontFamily.Source != "ms-appx:///Assets/Fonts/MiSans-700.ttf#MiSans" ||
                        (isLong
                            ? title.ActualWidth < .85 * max || title.ActualWidth > max + 1 ||
                              Math.Abs(title.ActualHeight - 2 * font) > .25 * font
                            : title.ActualWidth < 1.5 * font || title.ActualWidth > 2.5 * font ||
                              Math.Abs(title.ActualHeight - font) > .25 * font))
                        throw new InvalidOperationException($"Detail title geometry mismatch {width}x{height} " +
                            $"{(isLong ? "long" : "short")} measured {title.ActualWidth:F2}x{title.ActualHeight:F2}; " +
                            $"max={title.MaxWidth:F2}, size={title.FontSize:F2}, line={title.LineHeight:F2}.");

                    var inner = detail.Children.OfType<ScrollViewer>().Single();
                    if (inner.ScrollableHeight < 220 || !action.IsEnabled ||
                        !action.Focus(FocusState.Keyboard) ||
                        !ReferenceEquals(FocusManager.GetFocusedElement(detail.XamlRoot), action))
                        throw new InvalidOperationException("Typography changed the detail action or scroll availability.");
                    ((IInvokeProvider)new ButtonAutomationPeer(action).GetPattern(PatternInterface.Invoke)).Invoke();
                    inner.ChangeView(null, 200, null, disableAnimation: true);
                    clock.Restart();
                    while (!invoked || Math.Abs(inner.VerticalOffset - 200) > 1)
                    {
                        if (clock.Elapsed > TimeSpan.FromSeconds(4))
                            throw new TimeoutException("Detail action or scroll stopped after setting typography.");
                        await Task.Delay(30);
                    }

                    Console.WriteLine(FormattableString.Invariant(
                        $"viora_detail_title_{width}_{height}_{(isLong ? "long" : "short")}=passed: box={title.ActualWidth:F2}x{title.ActualHeight:F2} DIP; font={title.FontSize:F2}; max={max:F2}"));
                }
            }
        }
        catch (Exception error)
        {
            Console.Error.WriteLine($"Owned detail geometry failed: {error.GetType().Name}: {error.Message}");
            Environment.ExitCode = 1;
        }
        finally
        {
            host?.Close();
            Exit();
        }

        static bool Near(double a, double b) => Math.Abs(a - b) <= .6;
        static IEnumerable<TextBlock> TextBlocks(DependencyObject item)
        {
            if (item is TextBlock text) yield return text;
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(item); i++)
                foreach (var child in TextBlocks(VisualTreeHelper.GetChild(item, i))) yield return child;
        }
    }
}
#endif
