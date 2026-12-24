using System.Collections.Generic;
using Microsoft.UI.Input;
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
        internal SettingsSubtitleHelp? SubtitleHelp { get; set; }
    }

    private sealed record SeekCycleRow(Button Button, TextBlock Title, TextBlock Help);
    private SettingsView? _settings;
    private System.Action? _cancelSettingsPanelEntry;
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
#if !VIORA_ENGINE
        rail.Children.Add(availability);
#endif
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
        // Own adjacent enabled category traversal and the verified first Tab out
        // of the empty editor. Keep all other native tab destinations unchanged.
        root.PreviewKeyDown += (_, args) =>
        {
            if (args.Handled || args.Key is not (VirtualKey.Tab or VirtualKey.Up or VirtualKey.Down) ||
                args.KeyStatus.IsMenuKeyDown || Modifier(VirtualKey.Control) || Modifier(VirtualKey.LeftWindows) ||
                Modifier(VirtualKey.RightWindows) || _draftDialogOpen || _exiting ||
                !ReferenceEquals(_settings, settings) || _selected != ShellPage.Settings ||
                _writingPreference || _writingAppearance || rail.XamlRoot is not { } xamlRoot ||
                FocusManager.GetFocusedElement(xamlRoot) is not Control current ||
                args.OriginalSource is not DependencyObject origin || !IsDescendant(origin, current)) return;
            bool shift = Modifier(VirtualKey.Shift);
            if (shift && args.Key != VirtualKey.Tab) return;
            int from = categories.FindIndex(category => ReferenceEquals(category.Button, current));
            int to = -1;
            if (from >= 0)
            {
                int step = args.Key == VirtualKey.Up || shift ? -1 : 1;
                for (int i = from + step; (uint)i < (uint)categories.Count; i += step)
                    if (categories[i].Button is { IsEnabled: true, IsTabStop: true, Visibility: Visibility.Visible })
                    { to = i; break; }
            }
            else if (args.Key == VirtualKey.Tab && !shift && ReferenceEquals(current, searchInput) &&
                !searchView.Composing && string.IsNullOrWhiteSpace(searchInput.Text) && railScroll.Visibility == Visibility.Visible)
            {
                // The empty editor is immediately before the category list. Do
                // not predict native focus across windows or consume IME/result keys.
                to = categories.FindIndex(category => category.Button is
                    { IsEnabled: true, IsTabStop: true, Visibility: Visibility.Visible });
            }
            if (to < 0) return;
            var next = categories[to].Button;
            if (!next.IsEnabled || !next.IsTabStop || !next.Focus(FocusState.Keyboard)) return;
            args.Handled = true;
            if (!ReferenceEquals(_settings, settings) || !ReferenceEquals(FocusManager.GetFocusedElement(xamlRoot), next)) return;
            _keyboard = true;
            if (settings.ActiveCategory != to) SelectSettingsCategory(to);
            else Layout();
        };
        ConnectSettingsSearch(settings);
        return settings;

        static bool Modifier(VirtualKey key) =>
            (InputKeyboardSource.GetKeyStateForCurrentThread(key) & Windows.UI.Core.CoreVirtualKeyStates.Down) != 0;

        void AddCategory(string name, Symbol symbol, bool enabled = false, SearchCategory searchKey = SearchCategory.None)
        {
#if VIORA_ENGINE
            enabled = true; // every section has its engine settings
#endif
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

    private bool FocusPlaybackChoices() =>
        _settings is not null && _pageFocus?.Focus(_keyboard ? FocusState.Keyboard : FocusState.Programmatic) == true;

    private bool NavigateSettings(DependencyObject? focused, VirtualKey key)
    {
        if (NavigateSubtitleHelp(focused, key)) return true;
        if (key != VirtualKey.Right || _selected != ShellPage.Settings || _settings is not { } settings ||
            focused is not Button source || !ReferenceEquals(source, settings.Categories[settings.ActiveCategory].Button) ||
            _pageFocus is not { IsEnabled: true } target) return false;
        if (FocusPlaybackChoices()) return true;
        if (target.IsLoaded || !source.IsLoaded || source.XamlRoot is not { } root ||
            !ReferenceEquals(source, FocusManager.GetFocusedElement(root))) return false;

        // Tab synchronously rebuilds the right pane, but the next native key can
        // arrive before its controls are loaded. Retain only this explicit Right.
        _cancelSettingsPanelEntry?.Invoke();
        bool pending = true;
        target.Loaded += Enter;
        source.LosingFocus += LeavingSource;
        settings.Root.Unloaded += Abandon;
        Activated += WindowActivated;
        _cancelSettingsPanelEntry = Cancel;
        return true;

        void Cancel()
        {
            if (!pending) return;
            pending = false;
            _cancelSettingsPanelEntry = null;
            target.Loaded -= Enter;
            source.LosingFocus -= LeavingSource;
            settings.Root.Unloaded -= Abandon;
            Activated -= WindowActivated;
        }
        void Abandon(object sender, RoutedEventArgs args) => Cancel();
        void LeavingSource(UIElement sender, LosingFocusEventArgs args)
        {
            if (ReferenceEquals(args.OldFocusedElement, source) && !ReferenceEquals(args.NewFocusedElement, source)) Cancel();
        }
        void WindowActivated(object sender, WindowActivatedEventArgs args)
        {
            if (args.WindowActivationState == WindowActivationState.Deactivated) Cancel();
        }
        void Enter(object sender, RoutedEventArgs args)
        {
            if (!pending) return;
            Cancel();
            if (!_exiting && !_draftDialogOpen && _selected == ShellPage.Settings &&
                ReferenceEquals(_settings, settings) && ReferenceEquals(target, _pageFocus) &&
                ReferenceEquals(source, settings.Categories[settings.ActiveCategory].Button) &&
                ReferenceEquals(source.XamlRoot, root) && ReferenceEquals(target.XamlRoot, root) &&
                ReferenceEquals(source, FocusManager.GetFocusedElement(root)) && target.IsEnabled)
                target.Focus(FocusState.Keyboard);
        }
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
        else if (settings.Categories[index].SearchKey == SearchCategory.Appearance) PopulateAppearanceSettings(settings);
#if VIORA_ENGINE
        PopulateEngineSettings(settings, index);
#endif
        Layout();
    }
}
