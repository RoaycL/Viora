using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.System;
using Windows.UI;
using Windows.UI.Text;
using ShapePath = Microsoft.UI.Xaml.Shapes.Path;
using ThemeSettings = Microsoft.UI.System.ThemeSettings;

namespace Viora.WinUI;

internal sealed partial class ShellWindow
{
    private sealed class NavigationRow(ShellPage page, Button button, TextBlock label, StackPanel content,
        Grid iconSlot, ShapePath icon, ShapePath activeIcon, Viewbox glyph, ScaleTransform scale)
    {
        internal ShellPage Page { get; } = page;
        internal Button Button { get; } = button;
        internal TextBlock Label { get; } = label;
        internal StackPanel Content { get; } = content;
        internal Grid IconSlot { get; } = iconSlot;
        internal ShapePath Icon { get; } = icon;
        internal ShapePath ActiveIcon { get; } = activeIcon;
        internal Viewbox Glyph { get; } = glyph;
        internal ScaleTransform Scale { get; } = scale;
    }

    private static readonly SolidColorBrush ChromeBackground = Brush(ShellLayout.Background);
    private static readonly SolidColorBrush ChromeGlass = Brush(ShellLayout.Glass);
    // Shared in-app acrylic keeps the artwork behind small controls out of focus.
    // Windows uses the solid fallback when transparency is disabled.
    private static AcrylicBrush Frosted(uint tint, double opacity, uint fallback) => new()
    {
        TintColor = Argb(tint), TintOpacity = opacity, TintLuminosityOpacity = 0.2,
        FallbackColor = Argb(fallback),
    };
    internal static readonly AcrylicBrush ControlGlass = Frosted(0xFF33363F, 0.24, 0xFF1B1C20);
    private static readonly AcrylicBrush SearchActiveGlass = Frosted(0xFF737886, 0.36, 0xFF3A3C42);
    private static readonly AcrylicBrush RailOpen = Frosted(ShellLayout.RailOpen | 0xFF000000, 0.32, 0xFF1C1E25);
    private static readonly SolidColorBrush ChromeBorder = Brush(ShellLayout.GlassBorder);
    private static readonly SolidColorBrush RailSelected = Brush(ShellLayout.RailSelected);
    private static readonly SolidColorBrush RailIdleInk = Brush(ShellLayout.RailIdleInk);
    private static readonly SolidColorBrush RailFocusInk = Brush(ShellLayout.RailFocusInk);
    private static readonly SolidColorBrush SearchIdle = Brush(ShellLayout.SearchIdle);
    private static readonly SolidColorBrush SearchSelected = Brush(ShellLayout.SearchSelected);
    private static readonly SolidColorBrush SearchIdleInk = Brush(ShellLayout.SearchIdleInk);
    private static readonly FontFamily ChromeBold = new("ms-appx:///Assets/Fonts/MiSans-700.ttf#MiSans");

    private readonly Border _rail = new() { HorizontalAlignment = HorizontalAlignment.Left };
    private readonly Border _railShade = new() { IsHitTestVisible = false, Visibility = Visibility.Collapsed };
    private readonly StackPanel _pages = new();
    private readonly StackPanel _railFooter = new();
    private readonly List<(ShellPage Page, Button Button, NavigationRow Visual)> _nav = [];
    /// <summary>The mark at the top of the rail follows 桌面图标, like the taskbar's.</summary>
    private void ShowLogo(bool light) => _logo.Background = new ImageBrush
    {
        ImageSource = new BitmapImage(new Uri($"ms-appx:///Assets/Images/{(light ? "app_icon_light" : "app_icon")}.png")),
    };

    private readonly StackPanel _logoRow = new() { Orientation = Orientation.Horizontal };
    private readonly Grid _logoSlot = new();
    private readonly Border _logo = new() { HorizontalAlignment = HorizontalAlignment.Center };
    private readonly TextBlock _logoWordmark = new()
    {
        Text = "Viora", FontFamily = ChromeBold, FontWeight = new() { Weight = 800 },
        Foreground = White, VerticalAlignment = VerticalAlignment.Center, CharacterSpacing = 17,
    };
    private readonly Border _railRule = new() { HorizontalAlignment = HorizontalAlignment.Left };
    private readonly StackPanel _top = new()
    {
        Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
        VerticalAlignment = VerticalAlignment.Top,
    };
    private readonly Border _clockPill = new() { VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _clock = new() { VerticalAlignment = VerticalAlignment.Center };
    private readonly Button _search = new();
    private readonly SymbolIcon _searchIcon = new(Symbol.Find);
    private readonly Viewbox _searchGlyph = new();
    private bool _searchHovered, _glassAllowed;
    private ThemeSettings? _chromeThemeSettings;

    private static Color Argb(uint value) => Color.FromArgb((byte)(value >> 24),
        (byte)(value >> 16), (byte)(value >> 8), (byte)value);

    private static SolidColorBrush Brush(uint value) => new(Argb(value));

    private void InitializeChrome()
    {
        var style = (Style)Application.Current.Resources["VioraShellChromeButton"];
        _railShade.Background = new LinearGradientBrush
        {
            StartPoint = new Windows.Foundation.Point(0, .5), EndPoint = new Windows.Foundation.Point(1, .5),
            GradientStops = new GradientStopCollection
            {
                new() { Color = Argb(0xD907080B), Offset = .15 },
                new() { Color = Argb(0x0007080B), Offset = .5 },
            },
        };
        _rail.BorderBrush = ChromeBorder;
        _rail.Loaded += InitializeRailContrast;
        _rail.PointerEntered += (_, _) => { _hover = true; Layout(); };
        _rail.PointerExited += (_, e) =>
        {
            _hover = false;
            LeaveMouseFocusedRail(e);
            Layout();
        };
        _rail.GotFocus += (_, _) => Layout();
        _rail.LostFocus += (_, _) => DispatcherQueue.TryEnqueue(Layout);

        var navGrid = new Grid();
        navGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        navGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        ShowLogo(light: false);
        _logoSlot.Children.Add(_logo);
        _logoRow.Children.Add(_logoSlot);
        _logoRow.Children.Add(_logoWordmark);
        _pages.Children.Add(_logoRow);
        AddPage(_pages, ShellPage.Home, style);
        AddPage(_pages, ShellPage.Library, style);
        AddPage(_pages, ShellPage.Favorites, style);
        AddPage(_pages, ShellPage.History, style);
        AddPage(_pages, ShellPage.Downloads, style);
#if VIORA_ENGINE
        _pages.Children.Add(_pinColumn);
#endif
        navGrid.Children.Add(new ScrollViewer
        {
            Content = _pages, HorizontalContentAlignment = HorizontalAlignment.Stretch,
            HorizontalScrollMode = ScrollMode.Disabled, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Hidden,
        });
        _railRule.Background = Brush(ShellLayout.RailRule);
        _railFooter.Children.Add(_railRule);
        AddPage(_railFooter, ShellPage.Settings, style);
        Grid.SetRow(_railFooter, 1);
        navGrid.Children.Add(_railFooter);
        _rail.Child = navGrid;

        _clock.Foreground = Brush(ShellLayout.ClockInk);
        _clock.FontFamily = ChromeBold;
        _clock.FontWeight = new() { Weight = 600 };
        Microsoft.UI.Xaml.Documents.Typography.SetNumeralAlignment(_clock, FontNumeralAlignment.Tabular);
#if VIORA_ENGINE
        _clockPill.Child = new StackPanel { Orientation = Orientation.Horizontal, Children = { _statusDot, _clock } };
        _clockPill.Loaded += WatchServerStatus;
#else
        _clockPill.Child = _clock;
#endif
        _clockPill.BorderBrush = ChromeBorder;
        _search.Style = style;
        _search.HorizontalContentAlignment = HorizontalAlignment.Center;
        _search.VerticalContentAlignment = VerticalAlignment.Center;
        _searchGlyph.Child = _searchIcon;
        _search.Content = _searchGlyph;
        _search.BorderBrush = Brush(ShellLayout.SearchBorder);
        AutomationProperties.SetName(_search, ShellLayout.Label(ShellPage.Search));
#if VIORA_ENGINE
        ToolTipService.SetToolTip(_search, "搜索（Ctrl+F 或 /）");
        _search.Click += (_, _) => OpenSearch();
        AddAccelerator(_search, VirtualKey.F, VirtualKeyModifiers.Control, OpenSearch);
#else
        ToolTipService.SetToolTip(_search, "搜索（Ctrl+F）");
        _search.Click += (_, _) => SelectPage(ShellPage.Search);
        AddAccelerator(_search, VirtualKey.F, VirtualKeyModifiers.Control, () => SelectPage(ShellPage.Search));
#endif
        _search.PointerEntered += (_, _) => { _searchHovered = true; PaintSearch(); };
        _search.PointerExited += (_, _) => { _searchHovered = false; PaintSearch(); };
        _search.GotFocus += (_, _) => PaintSearch();
        _search.LostFocus += (_, _) => DispatcherQueue.TryEnqueue(PaintSearch);
        _top.Children.Add(_clockPill);
        _top.Children.Add(_search);
    }

    private void AddPage(Panel parent, ShellPage page, Style style)
    {
        var label = new TextBlock { Text = ShellLayout.Label(page), VerticalAlignment = VerticalAlignment.Center };
        var row = new StackPanel { Orientation = Orientation.Horizontal };
        // Selection chooses the filled glyph. Keyboard focus only changes its ink.
        ShapePath LoadIcon(string suffix) =>
            (ShapePath)((DataTemplate)Application.Current.Resources[$"VioraRail{page}{suffix}"]).LoadContent();
        var icon = LoadIcon("");
        var activeIcon = page == ShellPage.History ? icon : LoadIcon("Active");
        var glyph = new Viewbox { Child = icon, HorizontalAlignment = HorizontalAlignment.Center };
        var iconSlot = new Grid();
        iconSlot.Children.Add(glyph);
        row.Children.Add(iconSlot);
        row.Children.Add(label);
        var scale = new ScaleTransform();
        var button = new Button
        {
            Style = style, Content = row, BorderThickness = new Thickness(0),
            HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Left,
            VerticalContentAlignment = VerticalAlignment.Center,
            RenderTransformOrigin = new Windows.Foundation.Point(0, .5), RenderTransform = scale,
        };
        var nav = new NavigationRow(page, button, label, row, iconSlot, icon, activeIcon, glyph, scale);
        AutomationProperties.SetName(button, label.Text);
        button.Click += (_, _) => SelectPage(page);
        parent.Children.Add(button);
        _nav.Add((page, button, nav));
    }

    private void InitializeRailContrast(object sender, RoutedEventArgs args)
    {
        _rail.Loaded -= InitializeRailContrast;
        try
        {
            var theme = ThemeSettings.CreateForWindowId(AppWindow.Id);
            _glassAllowed = !theme.HighContrast;
            _chromeThemeSettings = theme;
            theme.Changed += OnRailContrastChanged;
            Closed += (_, _) =>
            {
                theme.Changed -= OnRailContrastChanged;
                _chromeThemeSettings = null;
            };
        }
        catch (COMException)
        {
            // Do not introduce a decorative effect when contrast cannot be read.
            _glassAllowed = false;
        }
        Layout();
    }

    private void OnRailContrastChanged(ThemeSettings sender, object args)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_exiting || _chromeThemeSettings is not { } theme) return;
            bool allowed = !theme.HighContrast;
            if (_glassAllowed == allowed) return;
            _glassAllowed = allowed;
            Layout();
        });
    }

    private void LayoutChrome(double s, bool expanded)
    {
        _rail.Width = (expanded ? ShellLayout.RailExpanded : ShellLayout.RailCollapsed) * s;
        _rail.VerticalAlignment = _compactNavigation ? VerticalAlignment.Center : VerticalAlignment.Stretch;
        // Released v0.17.8 centers the navigation rail in compact mode. A
        // short screen still uses the original bounded, scrollable stack.
        _rail.MaxHeight = _compactNavigation
            ? Math.Max(0, Math.Min(561 * s, _root.ActualHeight - 2 * ShellLayout.SafeTop * s))
            : double.PositiveInfinity;
        _rail.Margin = new Thickness(ShellLayout.RailLeft * s, ShellLayout.SafeTop * s, 0, ShellLayout.SafeTop * s);
        _rail.Padding = new Thickness(0, ShellLayout.RailVerticalPadding * s, 0, ShellLayout.RailVerticalPadding * s);
        _rail.CornerRadius = new CornerRadius(ShellLayout.RailRadius * s);
        _rail.BorderThickness = new Thickness(s);
        // Keep the side insets inside the scroll viewport. Left-anchored focus scaling
        // paints into the right inset for both page and pinned server buttons.
        // Count the border in the inset so the collapsed rail still fits a 56-unit slot.
        double inset = ShellLayout.RailHorizontalPadding * s - _rail.BorderThickness.Left;
        // Share the divider gap with the viewport so the last pin can grow downwards.
        double bottomInset = ShellLayout.RuleTop * s / 2;
        _pages.Padding = new Thickness(inset, 0, inset, bottomInset);
        _railFooter.Padding = new Thickness(inset, 0, inset, 0);
        _rail.Background = !_glassAllowed ? ChromeGlass : expanded ? RailOpen : ControlGlass;
        _railShade.Visibility = expanded ? Visibility.Visible : Visibility.Collapsed;

        _pages.Spacing = ShellLayout.RailRowGap * s;
        _logoSlot.Width = ShellLayout.RailRow * s;
        _logo.Width = _logo.Height = ShellLayout.Logo * s;
        _logo.CornerRadius = new CornerRadius(ShellLayout.RailRowRadius * s);
        _logoRow.Spacing = ShellLayout.LogoWordmarkGap * s;
        _logoRow.Margin = new Thickness(0, 0, 0, (ShellLayout.LogoBottomGap - ShellLayout.RailRowGap) * s);
        _logoWordmark.FontSize = ShellLayout.LogoWordmark * s;
        _logoWordmark.Visibility = expanded ? Visibility.Visible : Visibility.Collapsed;
        _railRule.Width = ShellLayout.RuleWidth * s;
        _railRule.Height = s;
        _railRule.Margin = new Thickness(ShellLayout.RuleLeft * s, ShellLayout.RuleTop * s - bottomInset, 0, ShellLayout.RuleBottom * s);
        foreach (var (_, _, nav) in _nav)
        {
            nav.Button.Height = nav.IconSlot.Width = ShellLayout.RailRow * s;
            nav.Button.CornerRadius = new CornerRadius(ShellLayout.RailRowRadius * s);
            nav.Content.Spacing = ShellLayout.RailLabelGap * s;
            nav.Glyph.Width = nav.Glyph.Height = ShellLayout.Glyph * s;
            nav.Label.FontSize = ShellLayout.RailLabel * s;
            nav.Label.Visibility = expanded ? Visibility.Visible : Visibility.Collapsed;
            PaintRow(nav);
        }
#if VIORA_ENGINE
        LayoutPins(s, expanded);
#endif

        _top.Margin = new Thickness(0, ShellLayout.SafeTop * s, ShellLayout.SafeRight * s, 0);
        _top.Spacing = ShellLayout.StatusGap * s;
#if VIORA_ENGINE
        _statusDot.Width = _statusDot.Height = 10 * s;
        _statusDot.Margin = new Thickness(0, 0, 12 * s, 0);
#endif
        _clockPill.Background = _glassAllowed ? ControlGlass : ChromeGlass;
        _clockPill.Padding = new Thickness(ShellLayout.ClockHorizontalPadding * s, ShellLayout.ClockVerticalPadding * s,
            ShellLayout.ClockHorizontalPadding * s, ShellLayout.ClockVerticalPadding * s);
        _clockPill.CornerRadius = new CornerRadius(ShellLayout.Search * s / 2);
        _clockPill.BorderThickness = new Thickness(s);
        _clock.FontSize = ShellLayout.RailLabel * s;
        _search.Width = _search.Height = ShellLayout.Search * s;
        _search.CornerRadius = new CornerRadius(ShellLayout.Search * s / 2);
        _search.BorderThickness = new Thickness(s);
        _searchGlyph.Width = _searchGlyph.Height = ShellLayout.Glyph * s;
        PaintSearch();
    }

    private void PaintRow(NavigationRow nav)
    {
        bool active = nav.Page == _selected;
        bool focused = nav.Button.FocusState != FocusState.Unfocused;
        nav.Button.Background = focused ? White : active ? RailSelected : Neutral;
        var icon = active ? nav.ActiveIcon : nav.Icon;
        if (nav.Glyph.Child != icon) nav.Glyph.Child = icon;
        nav.Label.Foreground = icon.Fill = focused ? RailFocusInk : active ? White : RailIdleInk;
        nav.Label.FontFamily = active ? ChromeBold : BodyFont;
        nav.Scale.ScaleX = nav.Scale.ScaleY = focused ? ShellLayout.RailFocusScale : 1;
    }

    private void PaintSearch()
    {
        bool active = _selected == ShellPage.Search, lit = _searchHovered || _search.FocusState != FocusState.Unfocused;
        _search.Background = lit ? White : _glassAllowed
            ? active ? SearchActiveGlass : ControlGlass
            : active ? SearchSelected : SearchIdle;
        _searchIcon.Foreground = lit ? ChromeBackground : active ? White : SearchIdleInk;
    }
}
