using System.Collections.Generic;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.System;

namespace Viora.WinUI;

internal sealed partial class ShellWindow
{
    private enum SearchCategory { None, Playback, Appearance }

    private sealed record SettingsCategory(Button Button, StackPanel Row, Border Marker, Viewbox Glyph,
        TextBlock Label, SearchCategory SearchKey);

    private sealed record SettingsView(Grid Root, ColumnDefinition RailColumn, ColumnDefinition Gutter,
        TextBlock Title, Border Search, Grid SearchRow, Viewbox SearchIcon, SettingsSearchView SearchView,
        StackPanel Rail, List<SettingsCategory> Categories, TextBlock Availability, Border Panel, StackPanel Section,
        TextBlock SectionTitle)
    {
        internal List<(TextBlock Label, ScrollViewer Scroll, StackPanel Options)> Rows { get; } = [];
        internal int ActiveCategory { get; set; }
        internal global::System.Action? CompleteCategoryTraversal { get; set; }
        internal SettingsSubtitleHelp? SubtitleHelp { get; set; }
    }

    private sealed record SeekCycleRow(Button Button, TextBlock Title, TextBlock Help);
    private SettingsView? _settings;
    private SeekCycleRow? _seekCycle;

    private static readonly SolidColorBrush SettingsPanelFill = Brush(ShellSettingsLayout.Panel);
    private static readonly SolidColorBrush SettingsPanelBorder = Brush(ShellSettingsLayout.PanelBorder);
    private static readonly SolidColorBrush SettingsCategoryFill = Brush(ShellSettingsLayout.CategorySelected);
    private static readonly SolidColorBrush SettingsSearchFill = Brush(ShellSettingsLayout.Search);
    private static readonly SolidColorBrush SettingsMuted = Brush(0x8CFFFFFF);
    private static readonly SolidColorBrush SettingsDisabled = Brush(0x66FFFFFF);
    private static readonly SolidColorBrush SettingsChoiceFill = Brush(ShellSettingsLayout.ChoiceIdle);
    private static readonly SolidColorBrush SettingsSelectedFill = Brush(ShellSettingsLayout.ChoiceSelected);
    private static readonly SolidColorBrush SettingsSelectedBorder = Brush(ShellSettingsLayout.ChoiceSelectedBorder);

    private SettingsView MountSettings()
    {
        var root = new Grid();
        // Record a one-use, routed Settings key, not the shell's last input mode.
        // A normal UIA/programmatic Focus() or mouse/touch focus carries no matching traversal.
        (DependencyObject Origin, VirtualKey Key)? pendingTraversal = null;
        int inputRevision = 0;
        root.PreviewKeyDown += (_, args) =>
        {
            int revision = ++inputRevision;
            pendingTraversal = null;
            if (args.Handled || args.Key is not (VirtualKey.Tab or VirtualKey.Up or VirtualKey.Down) ||
                root.XamlRoot is not { } xamlRoot ||
                FocusManager.GetFocusedElement(xamlRoot) is not DependencyObject origin ||
                !IsDescendant(origin, root)) return;
            pendingTraversal = (origin, args.Key);
            DispatcherQueue.TryEnqueue(() =>
            {
                if (inputRevision == revision) pendingTraversal = null;
            });
        };
        var leftColumn = new ColumnDefinition();
        var gutter = new ColumnDefinition();
        root.ColumnDefinitions.Add(leftColumn);
        root.ColumnDefinitions.Add(gutter);
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var left = new Grid();
        left.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        left.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        left.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        var title = new TextBlock { Text = "设置", FontFamily = ChromeBold, Foreground = White, CharacterSpacing = 50 };
        left.Children.Add(title);

        var search = new Border { Background = SettingsSearchFill };
        var searchRow = new Grid { VerticalAlignment = VerticalAlignment.Center };
        searchRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        searchRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var searchIcon = new Viewbox
        {
            Child = new SymbolIcon(Symbol.Find) { Foreground = SettingsMuted }, VerticalAlignment = VerticalAlignment.Center,
        };
        var searchInput = CreateSettingsSearchInput();
        Grid.SetColumn(searchInput, 1);
        searchRow.Children.Add(searchIcon);
        searchRow.Children.Add(searchInput);
        search.Child = searchRow;
        Grid.SetRow(search, 1);
        left.Children.Add(search);

        var categories = new List<SettingsCategory>();
        var rail = new StackPanel();
        AddCategory("播放", Symbol.Play, enabled: true, searchKey: SearchCategory.Playback);
        AddCategory("片头片尾", Symbol.Forward);
        AddCategory("弹幕", Symbol.Comment);
        AddCategory("媒体服务器", Symbol.Library);
        AddCategory("接口与网络", Symbol.World);
        AddCategory("同步与备份", Symbol.Sync);
        AddCategory("界面与窗口", Symbol.Setting, enabled: true, searchKey: SearchCategory.Appearance);
        AddCategory("家长控制", Symbol.ProtectedDocument);
        AddCategory("关于与更新", Symbol.Help);
        var availability = new TextBlock
        {
            Text = "灰色分类尚未接入", FontFamily = BodyFont, Foreground = SettingsMuted,
        };
        rail.Children.Add(availability);
        var railScroll = SettingsScroll(rail);
        Grid.SetRow(railScroll, 2);
        left.Children.Add(railScroll);
        var results = new StackPanel();
        var resultsScroll = SettingsScroll(results);
        resultsScroll.Visibility = Visibility.Collapsed;
        Grid.SetRow(resultsScroll, 2);
        left.Children.Add(resultsScroll);
        root.Children.Add(left);

        var section = new StackPanel();
        var sectionTitle = new TextBlock
        {
            Text = "播放", FontFamily = BodyFont, FontWeight = new() { Weight = 600 }, Foreground = White,
        };
        section.Children.Add(sectionTitle);
        var panel = new Border
        {
            Background = SettingsPanelFill, BorderBrush = SettingsPanelBorder, Child = SettingsScroll(section),
        };
        Grid.SetColumn(panel, 2);
        root.Children.Add(panel);
        _view.Children.Add(root);
        var searchView = new SettingsSearchView(searchInput, railScroll, resultsScroll, results);
        var settings = _settings = new SettingsView(root, leftColumn, gutter, title, search, searchRow, searchIcon, searchView,
            rail, categories, availability, panel, section, sectionTitle);
        ConnectSettingsSearch(settings);
        return settings;

        void AddCategory(string name, Symbol symbol, bool enabled = false, SearchCategory searchKey = SearchCategory.None)
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal };
            var marker = new Border { Background = Accent, VerticalAlignment = VerticalAlignment.Center };
            int index = categories.Count;
            bool active = index == 0;
            var ink = enabled ? White : SettingsDisabled;
            var glyph = new Viewbox
            {
                Child = new SymbolIcon(symbol) { Foreground = ink }, VerticalAlignment = VerticalAlignment.Center,
            };
            var label = new TextBlock
            {
                Text = name, FontFamily = BodyFont, Foreground = ink, VerticalAlignment = VerticalAlignment.Center,
                FontWeight = new() { Weight = (ushort)(active ? 600 : 400) },
            };
            row.Children.Add(marker);
            row.Children.Add(glyph);
            row.Children.Add(label);
            var button = new Button
            {
                Content = row, IsEnabled = enabled, HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Left, VerticalContentAlignment = VerticalAlignment.Center,
                Background = active ? SettingsCategoryFill : Neutral, BorderThickness = new Thickness(0),
            };
            AutomationProperties.SetName(button, name);
            if (enabled)
            {
                // Retain the stock keyboard focus indicator for this real category button.
                AutomationProperties.SetItemStatus(button, active ? "当前分类" : "");
                button.Click += (_, _) => SelectSettingsCategory(index);
                int focusRevision = 0;
                button.LosingFocus += (_, _) => focusRevision++;
                button.GettingFocus += (_, args) =>
                {
                    int revision = ++focusRevision;
                    if (pendingTraversal is not { } traversal ||
                        !ReferenceEquals(args.OldFocusedElement, traversal.Origin) ||
                        !ReferenceEquals(args.NewFocusedElement, button) ||
                        args.FocusState != FocusState.Keyboard || args.InputDevice != FocusInputDeviceKind.Keyboard ||
                        !IsCategoryTraversal(traversal.Key, args.Direction)) return;
                    pendingTraversal = null;

                    if (_settings is not { } owner || !ReferenceEquals(owner.Root, root) ||
                        owner.ActiveCategory == index) return;
                    // WinUI locks focus during GettingFocus. Wait for the original move,
                    // and never act on an abandoned or recycled Settings focus owner.
                    owner.CompleteCategoryTraversal = Complete;
                    if (!DispatcherQueue.TryEnqueue(Complete)) owner.CompleteCategoryTraversal = null;

                    void Complete()
                    {
                        if (owner.CompleteCategoryTraversal != Complete) return;
                        owner.CompleteCategoryTraversal = null;
                        if (revision != focusRevision || !IsMountedSettingsSearch(owner) ||
                            owner.ActiveCategory == index || _draftDialogOpen ||
                            owner.SearchView.CategoriesHost.Visibility != Visibility.Visible ||
                            !button.IsLoaded || !button.IsEnabled || root.XamlRoot is not { } xamlRoot ||
                            !ReferenceEquals(FocusManager.GetFocusedElement(xamlRoot), button)) return;
                        SelectSettingsCategory(index);
                    }
                };
            }
            else
            {
                AutomationProperties.SetHelpText(button, "原生预览尚未接入此分类。");
            }
            rail.Children.Add(button);
            categories.Add(new SettingsCategory(button, row, marker, glyph, label, searchKey));
        }

        static ScrollViewer SettingsScroll(StackPanel content) => new()
        {
            Content = content, HorizontalContentAlignment = HorizontalAlignment.Stretch,
            HorizontalScrollMode = ScrollMode.Disabled, VerticalScrollBarVisibility = ScrollBarVisibility.Hidden,
            IsTabStop = false,
        };
    }

    private void LayoutSettings(double s)
    {
        if (_settings is not { } settings) return;
        settings.Root.Height = ShellSettingsLayout.PanelHeight(_root.ActualHeight, s);
        settings.RailColumn.Width = new GridLength(ShellSettingsLayout.CategoryWidth * s);
        settings.Gutter.Width = new GridLength(ShellSettingsLayout.Gutter * s);
        settings.Title.FontSize = ShellSettingsLayout.Title * s;
        settings.Title.Margin = new Thickness(0, 0, 0, ShellSettingsLayout.TitleGap * s);
        settings.Search.Height = ShellSettingsLayout.SearchHeight * s;
        settings.Search.CornerRadius = new CornerRadius(ShellLayout.RailRowRadius * s);
        settings.Search.Padding = new Thickness(ShellSettingsLayout.CategoryPadding * s, 0, ShellSettingsLayout.CategoryPadding * s, 0);
        settings.Search.Margin = new Thickness(0, 0, 0, ShellSettingsLayout.SearchGap * s);
        settings.SearchRow.ColumnSpacing = ShellSettingsLayout.CategoryGap * s;
        settings.SearchIcon.Width = settings.SearchIcon.Height = 20 * s;
        LayoutSettingsSearch(settings.SearchView, s);
        settings.Rail.Spacing = ShellSettingsLayout.CategoryGap * s;
        for (int index = 0; index < settings.Categories.Count; index++)
        {
            var category = settings.Categories[index];
            category.Button.Height = ShellSettingsLayout.CategoryHeight * s;
            category.Button.CornerRadius = new CornerRadius(ShellLayout.RailRowRadius * s);
            category.Button.Padding = new Thickness(ShellSettingsLayout.CategoryPadding * s, 0, ShellSettingsLayout.CategoryPadding * s, 0);
            category.Row.Spacing = ShellSettingsLayout.CategoryInnerGap * s;
            category.Marker.Width = ShellSettingsLayout.ActiveWidth * s;
            category.Marker.Height = index == settings.ActiveCategory ? ShellSettingsLayout.ActiveHeight * s : 0;
            category.Marker.CornerRadius = new CornerRadius(2 * s);
            category.Glyph.Width = category.Glyph.Height = ShellSettingsLayout.CategoryIcon * s;
            category.Label.FontSize = ShellSettingsLayout.CategoryFont * s;
        }
        settings.Availability.FontSize = ShellSettingsLayout.Label * s;
        settings.Availability.Margin = new Thickness(ShellSettingsLayout.CategoryPadding * s, 0, 0, 0);
        settings.Panel.CornerRadius = new CornerRadius(ShellSettingsLayout.PanelRadius * s);
        settings.Panel.BorderThickness = new Thickness(s);
        settings.Section.Padding = new Thickness(ShellSettingsLayout.PanelPadding * s);
        settings.SectionTitle.FontSize = ShellSettingsLayout.SectionTitle * s;
        settings.SectionTitle.Margin = new Thickness(0, 0, 0, ShellSettingsLayout.SectionGap * s);
        foreach (var (label, scroll, options) in settings.Rows)
        {
            label.FontSize = ShellSettingsLayout.Label * s;
            if (settings.SubtitleHelp is { } help && ReferenceEquals(label, help.Label))
                LayoutSubtitleHelp(help, s);
            else
                label.Margin = new Thickness(0, 0, 0, ShellSettingsLayout.LabelGap * s);
            scroll.Margin = new Thickness(0, 0, 0, ShellSettingsLayout.GroupGap * s);
            options.Spacing = ShellSettingsLayout.ChoiceGap * s;
            foreach (Button button in options.Children)
            {
                button.Height = ShellSettingsLayout.ChoiceHeight * s;
                button.CornerRadius = new CornerRadius(button.Height / 2);
                button.Padding = new Thickness(ShellSettingsLayout.ChoicePadding * s, 0, ShellSettingsLayout.ChoicePadding * s, 0);
                button.BorderThickness = new Thickness(1.5 * s);
                ((TextBlock)button.Content).FontSize = ShellSettingsLayout.ChoiceFont * s;
            }
        }
        if (_seekCycle is { } seek)
        {
            seek.Button.MinHeight = 56 * s;
            seek.Button.CornerRadius = new CornerRadius(14 * s);
            seek.Button.Padding = new Thickness(20 * s, 8 * s, 20 * s, 8 * s);
            seek.Button.Margin = new Thickness(0, 0, 0, ShellSettingsLayout.GroupGap * s);
            seek.Title.FontSize = 19 * s;
            seek.Help.FontSize = 16 * s;
        }
        if (_preferenceNotice is { } notice)
        {
            notice.FontSize = ShellSettingsLayout.Label * s;
            notice.Margin = new Thickness(0, 0, 0, ShellSettingsLayout.SectionGap * s);
        }
        if (_seekImportButton is { } import)
        {
            import.Height = ShellSettingsLayout.SearchHeight * s;
            import.CornerRadius = new CornerRadius(import.Height / 2);
            import.FontSize = ShellSettingsLayout.CategoryFont * s;
            import.Padding = new Thickness(24 * s, 0, 24 * s, 0);
        }
    }

    private void AddSeekCycle(Panel parent)
    {
        var title = new TextBlock { FontFamily = BodyFont, Foreground = White, TextWrapping = TextWrapping.Wrap };
        var help = new TextBlock { FontFamily = BodyFont, Foreground = SettingsMuted, TextWrapping = TextWrapping.Wrap };
        AutomationProperties.SetAccessibilityView(title, AccessibilityView.Raw);
        AutomationProperties.SetAccessibilityView(help, AccessibilityView.Raw);
        var body = new StackPanel { IsHitTestVisible = false };
        body.Children.Add(title);
        body.Children.Add(help);
        var button = new Button
        {
            Content = body, AllowFocusWhenDisabled = true,
            HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Left,
            VerticalContentAlignment = VerticalAlignment.Center, Background = SettingsChoiceFill,
            BorderThickness = new Thickness(0),
        };
        var row = _seekCycle = new SeekCycleRow(button, title, help);
        AutomationProperties.SetAutomationId(button, "VioraSettingsSeekStep");
        button.PreviewKeyDown += (_, args) =>
        {
            if (args.KeyStatus.WasKeyDown && args.Key is (VirtualKey.Enter or VirtualKey.Space)) args.Handled = true;
        };
        button.Click += async (_, _) =>
        {
            if (!ReferenceEquals(_seekCycle, row) || _selected != ShellPage.Settings) return;
            int next = NextSeekSeconds();
            await SavePlaybackPreferenceAsync(() => _seekPreference.Write(next), () => _seekStepMs = next * 1000L);
        };
        parent.Children.Add(button);
    }

    // One activation advances through the same four choices as v0.17.8.
    private int NextSeekSeconds() => _seekStepMs switch
    {
        5_000 => 10,
        10_000 => 15,
        15_000 => 30,
        _ => 5,
    };

    private void RefreshSeekCycle()
    {
        if (_seekCycle is not { } row) return;
        long seconds = _seekStepMs / 1000;
        row.Button.IsEnabled = !_writingPreference;
        row.Title.Text = $"快进 / 快退步长：{seconds} 秒";
        row.Help.Text = $"按 Enter 或点击切换至 {NextSeekSeconds()} 秒；下次打开视频时生效。";
        AutomationProperties.SetName(row.Button, row.Title.Text);
        AutomationProperties.SetHelpText(row.Button, row.Help.Text);
        AutomationProperties.SetItemStatus(row.Button, $"当前 {seconds} 秒");
    }

    private Button MakeSettingChoice(string text, int value)
    {
        var button = new Button
        {
            Style = (Style)Application.Current.Resources["VioraShellChromeButton"],
            Content = new TextBlock { Text = text, FontFamily = BodyFont }, AllowFocusWhenDisabled = true,
            VerticalContentAlignment = VerticalAlignment.Center, HorizontalContentAlignment = HorizontalAlignment.Center,
        };
        AutomationProperties.SetName(button, text);
        button.GotFocus += (_, _) => PaintSettingChoice(button, Selected());
        button.LostFocus += (_, _) => DispatcherQueue.TryEnqueue(() => PaintSettingChoice(button, Selected()));
        return button;

        bool Selected() => value == (int)_subtitleChoice;
    }

    private static void PaintSettingChoice(Button button, bool selected)
    {
        bool focused = button.IsEnabled && button.FocusState != FocusState.Unfocused;
        button.Background = focused ? White : selected ? SettingsSelectedFill : SettingsChoiceFill;
        button.BorderBrush = selected && !focused ? SettingsSelectedBorder : Neutral;
        if (button.Content is TextBlock label)
        {
            label.Foreground = !button.IsEnabled ? SettingsMuted : focused ? RailFocusInk : White;
            label.FontWeight = new() { Weight = (ushort)(selected ? 600 : 400) };
        }
    }

    private static bool IsCategoryTraversal(VirtualKey key, FocusNavigationDirection direction) => key switch
    {
        VirtualKey.Tab => direction is FocusNavigationDirection.Next or FocusNavigationDirection.Previous,
        VirtualKey.Up => direction == FocusNavigationDirection.Up,
        VirtualKey.Down => direction == FocusNavigationDirection.Down,
        _ => false,
    };

    private bool FocusPlaybackChoices() =>
        _settings is not null && _pageFocus?.Focus(_keyboard ? FocusState.Keyboard : FocusState.Programmatic) == true;

    private bool NavigateSettings(DependencyObject? focused, VirtualKey key)
    {
        if (NavigateSubtitleHelp(focused, key)) return true;
        if (key != VirtualKey.Right || _settings is not { } settings) return false;

        // A following Right can arrive before the dispatch queued by Tab.
        // Complete only the same verified focus move before routing the key.
        settings.CompleteCategoryTraversal?.Invoke();
        return ReferenceEquals(focused, settings.Categories[settings.ActiveCategory].Button) && FocusPlaybackChoices();
    }

    private void SelectSettingsCategory(int index)
    {
        if (_settings is not { } settings || _writingPreference || _writingAppearance ||
            (uint)index >= (uint)settings.Categories.Count || !settings.Categories[index].Button.IsEnabled) return;
        if (settings.ActiveCategory == index) { FocusPlaybackChoices(); return; }
        settings.ActiveCategory = index;
        _lastContent = null;
        _pageFocus = null;
        _preferenceNotice = null;
        _seekImportButton = null;
        _seekCycle = null;
        _subtitles.Clear();
        settings.Rows.Clear();
        settings.Section.Children.Clear();
        settings.SubtitleHelp = null;
        settings.SectionTitle.Text = settings.Categories[index].Label.Text;
        settings.Section.Children.Add(settings.SectionTitle);
        for (int i = 0; i < settings.Categories.Count; i++)
        {
            var category = settings.Categories[i];
            bool active = i == index;
            category.Button.Background = active ? SettingsCategoryFill : Neutral;
            category.Label.FontWeight = new() { Weight = (ushort)(active ? 600 : 400) };
            AutomationProperties.SetItemStatus(category.Button, active ? "当前分类" : "");
        }
        if (index == 0) PopulatePlaybackSettings(settings);
        else PopulateAppearanceSettings(settings);
        Layout();
    }
}
