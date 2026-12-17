#if DEBUG
using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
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
                if (budget.Elapsed > TimeSpan.FromSeconds(32)) throw new TimeoutException("WinUI search: " + step);
                await Task.Delay(40);
            }
        }

        async Task OpenSearch()
        {
            Invoke(_search);
            await Wait("laid-out search input", () => _selected == ShellPage.Search && _searchScroll is { IsLoaded: true } &&
                _pageFocus is TextBox { IsLoaded: true, ActualWidth: > 0, ActualHeight: > 0, IsEnabled: true, IsTabStop: true });
            var edit = (TextBox)_pageFocus!;
            if (!edit.Focus(FocusState.Keyboard))
                throw new InvalidOperationException($"Search input rejected keyboard focus at {edit.ActualWidth} × {edit.ActualHeight}.");
            await Wait("actual search input keyboard focus", () =>
                ReferenceEquals(edit, FocusManager.GetFocusedElement(_root.XamlRoot)));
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
        const string title = "第 101 集 · 雪国の記憶 🎬 — São João";
        await SetSearchValueAsync(title);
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
        await SetSearchValueAsync("　 ");
        await Wait("blank reset", () => Results().Children.Count == 0 && Status().Text == "已加载 102 项。请输入片名。");
        await SetSearchValueAsync("不存在");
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
        await SetSearchValueAsync("１０１");
        await Wait("recovery input", () => fresh.Text == "１０１");
        Invoke(_view.Children.OfType<Grid>().Single().Children.OfType<Button>().Single(x => x.Content as string == "搜索"));
        await Wait("recovered catalog", () => Results().Children.Count == 1);
        Environment.SetEnvironmentVariable("VIORA_DEBUG_PROVIDER", null); // Only in this disposable child.
        await Wait("binding invalidation", () => _searchCatalog is null && Status().Text == SearchUnavailable &&
            Results().Children.Count == 0 && fresh.Text == "");
    }

    private async Task SetSearchValueAsync(string value)
    {
        // TextBox's built-in Value pattern is implemented by native UIA,
        // not the Microsoft.UI.Xaml managed IValueProvider projection.
        // Use the Windows inbox automation client across a process boundary.
        const string script = """
            $ErrorActionPreference = 'Stop'
            Add-Type -AssemblyName UIAutomationClient
            Add-Type -AssemblyName UIAutomationTypes
            $root = [System.Windows.Automation.AutomationElement]::FromHandle([IntPtr][long]$env:VIORA_SMOKE_HWND)
            $owner = [int]$env:VIORA_SMOKE_PID
            if ($root.Current.ProcessId -ne $owner) { throw 'Wrong search smoke window owner.' }
            $condition = [System.Windows.Automation.PropertyCondition]::new(
                [System.Windows.Automation.AutomationElement]::AutomationIdProperty, $env:VIORA_SMOKE_EDIT_ID)
            $edit = $root.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $condition)
            if ($null -eq $edit -or $edit.Current.ProcessId -ne $owner -or
                $edit.Current.ControlType -ne [System.Windows.Automation.ControlType]::Edit -or
                $edit.Current.IsOffscreen -or -not $edit.Current.IsKeyboardFocusable -or
                [string]::IsNullOrWhiteSpace($edit.Current.Name)) {
                throw 'The named, visible, focusable search textbox was not exposed to UI Automation.'
            }
            $pattern = $edit.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern)
            if ($pattern.Current.IsReadOnly) { throw 'Search UI Automation value is read-only.' }
            $pattern.SetValue($env:VIORA_SMOKE_VALUE)
            """;
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory,
            "WindowsPowerShell", "v1.0", "powershell.exe"))
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true,
        };
        foreach (string arg in new[] { "-NoLogo", "-NoProfile", "-NonInteractive", "-Mta", "-EncodedCommand",
            Convert.ToBase64String(Encoding.Unicode.GetBytes(script)) })
            start.ArgumentList.Add(arg);
        start.Environment["VIORA_SMOKE_HWND"] = Hwnd(this).ToInt64().ToString(CultureInfo.InvariantCulture);
        start.Environment["VIORA_SMOKE_PID"] = Environment.ProcessId.ToString(CultureInfo.InvariantCulture);
        start.Environment["VIORA_SMOKE_EDIT_ID"] = SearchInputId;
        start.Environment["VIORA_SMOKE_VALUE"] = value;
        using var client = Process.Start(start) ?? throw new InvalidOperationException("Cannot start the built-in UI Automation client.");
        var errors = client.StandardError.ReadToEndAsync();
        try { await client.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(7)); }
        catch (TimeoutException)
        {
            if (!client.HasExited) client.Kill();
            throw new TimeoutException("Timed out waiting for the native search ValuePattern.");
        }
        if (client.ExitCode != 0)
            throw new InvalidOperationException($"Native search ValuePattern failed: {await errors}");
    }
}
#endif
