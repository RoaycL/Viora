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
    internal async Task VerifySearchWindowAsync()
    {
        if (SearchEndpoint() is null) throw new InvalidOperationException("Expected the synthetic provider.");
        var budget = Stopwatch.StartNew();
        async Task Wait(string step, Func<bool> ready)
        {
            while (!ready())
            {
                if (budget.Elapsed > TimeSpan.FromSeconds(24)) throw new TimeoutException("WinUI search: " + step);
                await Task.Delay(40);
            }
        }

        async Task OpenSearch()
        {
            Invoke(_search);
            await Wait("search input", () => _selected == ShellPage.Search && _searchScroll is { IsLoaded: true } &&
                _pageFocus is TextBox { IsLoaded: true });
        }

        async Task LoadCatalog()
        {
            Invoke(_nav.Single(page => page.Page == ShellPage.Library).Button);
            await Wait("test library card", () => _selected == ShellPage.Library &&
                _catalogCard is { IsLoaded: true } card && _view.Children.Contains(card));
            Invoke(_catalogCard!);
            await Wait("catalog request completed", () => _catalogOpen &&
                _view.Children.OfType<TextBlock>().Any(text => text.Text != "正在读取测试片库…" &&
                    text.Text != "服务器片库 · 测试预览"));
        }

        TextBlock Status() => _view.Children.OfType<TextBlock>().Single(text =>
            Microsoft.UI.Xaml.Automation.AutomationProperties.GetAutomationId(text) == "SearchStatus");
        StackPanel Results() => (StackPanel)_searchScroll!.Content;
        await Wait("visible shell", () => Hwnd(this) != IntPtr.Zero && AppWindow.IsVisible &&
            _root.XamlRoot is { IsHostVisible: true } && _search.IsLoaded);
        await OpenSearch();
        if (Status().Text != SearchUnavailable || Results().Children.Count != 0)
            throw new InvalidOperationException("Unloaded catalog appeared searchable.");

        await LoadCatalog();
        if (_searchCatalog?.Count != 102 ||
            _view.Children.OfType<ScrollViewer>().Single().Content is not StackPanel { Children.Count: 20 })
            throw new InvalidOperationException("Expected 102 complete rows and only 20 preview rows.");
        await OpenSearch();
        var input = (TextBox)_pageFocus!;
        var bar = _view.Children.OfType<Grid>().Single();
        var submit = bar.Children.OfType<Button>().Single(x => x.Content as string == "搜索");
        var clear = bar.Children.OfType<Button>().Single(x => x.Content as string == "清空");
        var peer = FrameworkElementAutomationPeer.CreatePeerForElement(input) ?? new TextBoxAutomationPeer(input);
        if (peer.GetPattern(PatternInterface.Value) is not IValueProvider value || !input.Focus(FocusState.Keyboard))
            throw new InvalidOperationException("Search input is not focusable or has no UIA value pattern.");

        const string title = "第 101 集 · 雪国の記憶 🎬 — São João";
        value.SetValue(title);
        await Wait("typed title", () => input.Text == title);
        if (Results().Children.Count != 0 || Status().Text != "已加载 102 项。请输入片名。")
            throw new InvalidOperationException("Typing submitted the query.");
        Invoke(submit);
        await Wait("second-page exact title", () => Results().Children.Count == 1 &&
            Results().Children[0] is Button { IsLoaded: true, Content: TextBlock { Text: "电影 · " + title } });
        var result = (Button)Results().Children[0];
        Invoke(result);
        await Wait("selected library position", () => Status().Text == "已选择测试片库第 102 项，共 102 项。" &&
            ReferenceEquals(result, FocusManager.GetFocusedElement(_root.XamlRoot)));
        value.SetValue("　 ");
        await Wait("blank reset", () => Results().Children.Count == 0 && Status().Text == "已加载 102 项。请输入片名。");
        value.SetValue("不存在");
        await Wait("new query", () => input.Text == "不存在");
        Invoke(submit);
        await Wait("no matches", () => Status().Text == SearchEmpty && Results().Children.Count == 0);
        Invoke(clear);
        await Wait("clear and refocus", () => input.Text.Length == 0 && Status().Text == "已加载 102 项。请输入片名。" &&
            ReferenceEquals(input, FocusManager.GetFocusedElement(_root.XamlRoot)));

        await LoadCatalog();
        if (_searchCatalog is not null || _view.Children.OfType<ScrollViewer>().Any())
            throw new InvalidOperationException("Page-two failure preserved a stale or partial catalog.");
        await OpenSearch();
        if (Status().Text != SearchUnavailable || Results().Children.Count != 0 || _playerWindow is not null)
            throw new InvalidOperationException("Failed refresh reported no matches or started playback.");

        // A fresh load after the transient rejection can be searched, but changing
        // the fixture binding must evict its visible results without another request.
        await LoadCatalog();
        await OpenSearch();
        var fresh = (TextBox)_pageFocus!;
        fresh.Text = "１０１";
        Invoke(_view.Children.OfType<Grid>().Single().Children.OfType<Button>().Single(x => x.Content as string == "搜索"));
        await Wait("recovered catalog", () => Results().Children.Count == 1);
        Environment.SetEnvironmentVariable("VIORA_DEBUG_PROVIDER", null); // Only in this disposable child.
        await Wait("binding invalidation", () => _searchCatalog is null && Status().Text == SearchUnavailable &&
            Results().Children.Count == 0 && fresh.Text == "");
    }
}
#endif
