#if DEBUG
using System;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.System;

namespace Viora.WinUI;

internal sealed partial class ShellWindow
{
    private CatalogSearch? _searchCatalog;
    private ScrollViewer? _searchScroll;
    private Action? _clearSearch;
    private CancellationTokenSource? _searchOpening;
    private const string SearchInputId = "FixtureSearchQuery";
    private const string SearchUnavailable = "没有可搜索的测试片库，请先在资源库中加载模拟服务器片库。";
    private const string SearchEmpty = "已加载的测试片库中没有匹配的片名。";

    private static string? SearchEndpoint() => Environment.GetEnvironmentVariable("VIORA_DEBUG_CATALOG") == "1"
        ? Environment.GetEnvironmentVariable("VIORA_DEBUG_PROVIDER") : null;

    private void CancelSearchOpening()
    {
        var previous = _searchOpening;
        _searchOpening = null;
        previous?.Cancel(); // The opening task owns disposal.
    }

    private void CheckSearchBinding()
    {
        if (_searchCatalog is not { } catalog || (!_exiting && catalog.Endpoint == SearchEndpoint())) return;
        _searchCatalog = null;
        _clearSearch?.Invoke();
    }

    private void ShowCatalogSearch()
    {
        var bar = new Grid { ColumnSpacing = 10 };
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var input = new TextBox { PlaceholderText = "输入片名，按 Enter 搜索", FontFamily = BodyFont };
        AutomationProperties.SetName(input, "搜索已加载测试片库中的片名");
        AutomationProperties.SetAutomationId(input, SearchInputId);
        var submit = new Button { Content = "搜索", FontFamily = BodyFont };
        var clear = new Button { Content = "清空", FontFamily = BodyFont };
        Grid.SetColumn(submit, 1);
        Grid.SetColumn(clear, 2);
        bar.Children.Add(input);
        bar.Children.Add(submit);
        bar.Children.Add(clear);
        _pageFocus = input;
        var notice = new TextBlock { Foreground = Secondary, FontFamily = BodyFont, TextWrapping = TextWrapping.Wrap };
        AutomationProperties.SetAutomationId(notice, "SearchStatus");
        AutomationProperties.SetLiveSetting(notice, AutomationLiveSetting.Polite);
        var rows = new StackPanel { Spacing = 8, XYFocusKeyboardNavigation = XYFocusKeyboardNavigationMode.Enabled };
        var scroll = new ScrollViewer { Content = rows };
        AutomationProperties.SetName(scroll, "测试片库搜索结果");
        _searchScroll = scroll;
        _view.Children.Add(new TextBlock
        {
            Text = "仅搜索已加载的测试片库 · 最多显示 100 项 · 仅标有「播放样片」的结果可播放。",
            FontFamily = BodyFont, Foreground = Secondary, TextWrapping = TextWrapping.Wrap,
        });
        _view.Children.Add(bar);
        _view.Children.Add(notice);
        _view.Children.Add(scroll);

        string? submitted = null;
        bool Current() => !_exiting && _selected == ShellPage.Search && ReferenceEquals(scroll, _searchScroll);

        void Reset()
        {
            CancelSearchOpening();
            submitted = null;
            if (_lastContent is { } last && IsDescendant(last, rows)) _lastContent = null;
            rows.Children.Clear();
            notice.Text = _searchCatalog is null ? SearchUnavailable : $"已加载 {_searchCatalog.Count} 项。请输入片名。";
        }

        async Task ActivateAsync(CatalogSearch catalog, int index, Button button, TextBlock text)
        {
            bool Live()
            {
                if (!Current()) return false;
                CheckSearchBinding();
                return ReferenceEquals(catalog, _searchCatalog) && submitted == input.Text &&
                    button.IsLoaded && button.IsEnabled && rows.Children.Contains(button);
            }

            if (!Live() || _searchOpening is not null) return;
            text.TextWrapping = TextWrapping.Wrap;
            text.TextTrimming = TextTrimming.None;
            string selected = $"已选择测试片库第 {index + 1} 项，共 {catalog.Count} 项。";
            notice.Text = selected;
            button.Focus(FocusState.Programmatic);
            if (!catalog.HasSample(index)) return;
            if (_playerWindow is not null)
            {
                notice.Text = "请先关闭播放窗口，再播放测试样片。";
                return;
            }

            using var opening = new CancellationTokenSource();
            _searchOpening = opening;
            var cancel = opening.Token;
            try
            {
                notice.Text = "正在重新确认测试片库和指定样片…";
                if (_catalogStopReport is { } report) await report.WaitAsync(cancel);
                if (cancel.IsCancellationRequested || !Live()) return;
                var sample = await Task.Run(() => catalog.ReadSampleAsync(index, SearchEndpoint, cancel), cancel);
                if (cancel.IsCancellationRequested || !Live()) return;
                if (_playerWindow is not null)
                {
                    notice.Text = "已打开其他播放窗口，未切换视频。";
                    return;
                }
                notice.Text = selected;
                button.Focus(FocusState.Programmatic);
                PlaySample(sample, fromSearch: true);
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                if (cancel.IsCancellationRequested || !Live()) return;
                _searchCatalog = null;
                Reset();
                notice.Text = error switch
                {
                    UnauthorizedAccessException => "测试账号已失效，请重新加载片库。",
                    InvalidDataException => error.Message,
                    _ => $"无法验证测试样片，请重新加载片库。 (0x{error.HResult:X8})",
                };
                input.Focus(FocusState.Programmatic);
            }
            finally { if (ReferenceEquals(opening, _searchOpening)) _searchOpening = null; }
        }

        void Submit()
        {
            if (!Current()) return;
            CheckSearchBinding();
            Reset();
            if (_searchCatalog is not { } catalog || string.IsNullOrWhiteSpace(input.Text)) return;
            int[] hits;
            try { hits = catalog.Find(input.Text); }
            catch (Exception error) when (error is ArgumentOutOfRangeException or EncoderFallbackException)
            {
                notice.Text = "请输入有效片名，最多 256 个 UTF-8 字节。";
                return;
            }
            catch (Exception error) when (error is InvalidDataException or DllNotFoundException or
                BadImageFormatException or EntryPointNotFoundException)
            {
                notice.Text = $"无法搜索完整测试片库，请检查片名长度和原生组件。 (0x{error.HResult:X8})";
                return;
            }

            submitted = input.Text;
            notice.Text = hits.Length == 0 ? SearchEmpty : $"显示 {hits.Length} 项匹配结果。";
            foreach (int index in hits)
            {
                var row = catalog[index];
                string label = $"{(row.Kind == "Movie" ? "电影" : "剧集")} · {row.Title}";
                if (catalog.HasSample(index)) label += " · 播放样片（版本 2）";
                var text = new TextBlock { Text = label, TextTrimming = TextTrimming.CharacterEllipsis };
                var button = new Button
                {
                    Content = text, FontFamily = BodyFont, HorizontalAlignment = HorizontalAlignment.Stretch,
                    HorizontalContentAlignment = HorizontalAlignment.Left,
                };
                AutomationProperties.SetName(button, catalog.HasSample(index) ? label : $"{label}，查看片库位置");
                button.Click += async (_, _) => await ActivateAsync(catalog, index, button, text);
                rows.Children.Add(button);
            }
            scroll.ChangeView(null, 0, null, true);
        }

        _clearSearch = () => { input.Text = ""; Reset(); };
        input.TextChanging += (_, _) =>
        {
            if (!Current()) return;
            submitted = null;
            CancelSearchOpening();
        };
        input.TextChanged += (_, _) =>
        {
            if (!Current()) return;
            CheckSearchBinding();
            if (submitted != input.Text) Reset();
        };
        input.KeyDown += (_, args) =>
        {
            if (args.Key != VirtualKey.Enter || args.Handled) return;
            args.Handled = true;
            if (!args.KeyStatus.WasKeyDown) Submit();
        };
        submit.Click += (_, _) => Submit();
        clear.Click += (_, _) =>
        {
            if (!Current()) return;
            CheckSearchBinding();
            _clearSearch?.Invoke();
            input.Focus(FocusState.Programmatic);
        };
        Reset();
    }
}
#endif
