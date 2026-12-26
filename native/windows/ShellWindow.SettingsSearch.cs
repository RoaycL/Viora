using System;
using System.Collections.Generic;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;

namespace Viora.WinUI;

internal sealed partial class ShellWindow
{
    private sealed record SettingsSearchView(TextBox Input, ScrollViewer CategoriesHost,
        ScrollViewer ResultsHost, StackPanel Results)
    {
        internal bool Composing { get; set; }
        internal int Revision { get; set; }
        internal double Scale { get; set; } = 1;
        internal List<(Button Button, TextBlock Title, TextBlock Category)> Rows { get; } = [];
    }

    private sealed record SearchableSetting(SearchCategory Category, string Title, string Terms);
    // Only controls that this native Settings page actually implements; no media
    // search, old configuration data, or disabled categories enter this table.
    private static readonly SearchableSetting[] SearchableSettings =
    [
        new(SearchCategory.Playback, "默认字幕", "字幕语言 简体 繁体 英文 内封 内嵌 跟随片源 subtitle"),
        new(SearchCategory.Playback, "快进 / 快退步长", "快进 快退 步长 秒 seek step"),
        new(SearchCategory.Appearance, "左侧导航栏", "导航 紧凑 居中 navigation"),
    ];

    private static TextBox CreateSettingsSearchInput()
    {
        var input = new TextBox
        {
            PlaceholderText = "搜索设置", FontFamily = BodyFont, Foreground = White, MaxLength = 120,
            MinHeight = 0, Padding = new Thickness(0), BorderThickness = new Thickness(0),
            Background = Neutral, VerticalAlignment = VerticalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
        };
        AutomationProperties.SetAutomationId(input, "VioraSettingsSearch");
        AutomationProperties.SetName(input, "搜索设置");
        AutomationProperties.SetHelpText(input, "仅搜索已接入的原生设置。");
        return input;
    }

    private void ConnectSettingsSearch(SettingsView settings)
    {
        var search = settings.SearchView;
        search.Input.TextCompositionStarted += (_, _) => search.Composing = true;
        search.Input.TextCompositionEnded += (_, _) =>
        {
            search.Composing = false;
            RenderSettingsSearch(settings);
        };
        search.Input.TextChanged += (_, _) => RenderSettingsSearch(settings);
    }

    private bool IsMountedSettingsSearch(SettingsView settings) =>
        !_exiting && _selected == ShellPage.Settings && ReferenceEquals(_settings, settings);

    private bool OwnsSettingsSearchEditor() =>
        _settings is { } settings && IsMountedSettingsSearch(settings) && _root.XamlRoot is { } root &&
        IsDescendant(FocusManager.GetFocusedElement(root) as DependencyObject, settings.SearchView.Input);

    private void RenderSettingsSearch(SettingsView settings)
    {
        var search = settings.SearchView;
        if (!IsMountedSettingsSearch(settings) || search.Composing) return;

        int revision = ++search.Revision;
        var query = search.Input.Text;
        var words = query.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        bool hasQuery = words.Length != 0;
        search.CategoriesHost.Visibility = hasQuery ? Visibility.Collapsed : Visibility.Visible;
        search.ResultsHost.Visibility = hasQuery ? Visibility.Visible : Visibility.Collapsed;
        search.Rows.Clear();
        search.Results.Children.Clear();
        if (!hasQuery) return;

        foreach (var entry in SearchableSettings)
        {
            int target = settings.Categories.FindIndex(category => category.SearchKey == entry.Category &&
                category.Button.IsEnabled);
            if (target < 0) continue; // A disabled or unmounted route never becomes a result.
            var category = settings.Categories[target];
            string label = category.Label.Text;
            string corpus = $"{entry.Title} {label} {entry.Terms}";
            if (!Array.TrueForAll(words, word => corpus.Contains(word, StringComparison.OrdinalIgnoreCase))) continue;

            var title = new TextBlock { Text = entry.Title, FontFamily = BodyFont, Foreground = White };
            var group = new TextBlock { Text = label, FontFamily = BodyFont, Foreground = SettingsMuted };
            var labelBlock = new StackPanel();
            labelBlock.Children.Add(title);
            labelBlock.Children.Add(group);
            var result = new Button
            {
                Content = labelBlock, Background = Neutral, BorderThickness = new Thickness(0),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Left,
            };
            AutomationProperties.SetName(result, $"{entry.Title}，{label}");
            AutomationProperties.SetHelpText(result, "打开此分类，不修改设置。");
            result.Click += (_, _) =>
            {
                if (!IsMountedSettingsSearch(settings) || search.Composing || search.Revision != revision ||
                    _writingPreference || _writingAppearance || _draftDialogOpen || !category.Button.IsEnabled ||
                    !result.IsLoaded || !search.Rows.Exists(x => ReferenceEquals(x.Button, result))) return;

                // A held Enter must never land on a mutable choice. Route the
                // existing category only after reaching the inert text editor.
                var state = result.FocusState == FocusState.Keyboard ? FocusState.Keyboard : FocusState.Programmatic;
                if (!search.Input.Focus(state)) return;
                if (settings.ActiveCategory != target) SelectSettingsCategory(target);
                search.Input.Text = "";
            };
            search.Rows.Add((result, title, group));
            search.Results.Children.Add(result);
        }
        if (search.Rows.Count == 0)
        {
            var empty = new TextBlock
            {
                Text = "没有找到已接入的设置", FontFamily = BodyFont,
                Foreground = SettingsMuted, TextWrapping = TextWrapping.Wrap,
            };
            AutomationProperties.SetLiveSetting(empty, AutomationLiveSetting.Polite);
            search.Results.Children.Add(empty);
        }
        LayoutSettingsSearch(search, search.Scale);
    }

    private static void LayoutSettingsSearch(SettingsSearchView search, double s)
    {
        search.Scale = s;
        search.Input.FontSize = ShellSettingsLayout.CategoryFont * s;
        search.Results.Spacing = 6 * s;
        foreach (var (button, title, category) in search.Rows)
        {
            button.Padding = new Thickness(18 * s, 10 * s, 18 * s, 10 * s);
            button.CornerRadius = new CornerRadius(ShellLayout.RailRowRadius * s);
            title.FontSize = ShellSettingsLayout.CategoryFont * s;
            category.FontSize = 16 * s;
        }
        if (search.Rows.Count == 0 && search.Results.Children.Count == 1 && search.Results.Children[0] is TextBlock empty)
        {
            empty.Margin = new Thickness(8 * s, 8 * s, 0, 0);
            empty.FontSize = ShellSettingsLayout.CategoryFont * s;
        }
    }
}
