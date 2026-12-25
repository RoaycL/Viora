using System;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Input;
using Windows.Foundation;
using Windows.System;

namespace Viora.WinUI;

internal sealed partial class ShellWindow
{
    private LegacyPopulatedHomeSurface? _populatedHome;
    private LegacyDetailSurface? _populatedDetail;
    private Control? _returnPosterFocus;

    private void OpenPopulatedDetail(LegacyDetailSurface detail, Control firstAction)
    {
        if (_populatedHome is not { } current || _populatedDetail is not null ||
            _root.XamlRoot is not { } root ||
            FocusManager.GetFocusedElement(root) is not Control poster || !IsDescendant(poster, current))
            throw new InvalidOperationException("The detail must open from the active Home poster.");
        _returnPosterFocus = poster;
        _populatedDetail = detail;
        _root.Children.Add(detail);
        current.Visibility = Visibility.Collapsed;
        detail.UpdateLayout();
        firstAction.Focus(FocusState.Keyboard);
    }

    private bool ClosePopulatedDetail()
    {
        FrameworkElement? current = _populatedHome;
#if VIORA_ENGINE
        // A detail over an engine page (which may itself lie over Home) returns to that page.
        if ((_enginePage ?? (FrameworkElement?)_engineHome) is { } engine) current = engine;
#endif
        if (current is null || _populatedDetail is not { } detail) return false;
        var poster = _returnPosterFocus;
        _populatedDetail = null;
        _returnPosterFocus = null;
#if DEBUG
        RetireFixtureDetailPlay(detail);
#endif
        _root.Children.Remove(detail);
        current.Visibility = Visibility.Visible;
        current.UpdateLayout();
#if VIORA_ENGINE
        if (poster is null && current is EngineHomeSurface top) return top.FocusHero(FocusState.Keyboard);
#endif
        // A detail opened by mouse may have had no focused poster to return to.
        if (poster is null)
            return current is LegacyPopulatedHomeSurface home ? home.FocusFirstPoster(FocusState.Keyboard) : current.Focus(FocusState.Keyboard);
        poster.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = false });
        return poster.Focus(FocusState.Keyboard);
    }


    private FrameworkElement MountPopulatedHome(LegacyPopulatedHomeSurface surface)
    {
        if (_selected != ShellPage.Home || _populatedHome is not null || _root.Children.Contains(surface))
            throw new InvalidOperationException("Populated Home must mount once on the Home shell.");
        _view.Visibility = Visibility.Collapsed;
        _welcomeBackdrop.Visibility = Visibility.Collapsed;
        int railIndex = _root.Children.IndexOf(_railShade);
        if (railIndex < 0) throw new InvalidOperationException("The navigation rail was not initialized.");
        _root.Children.Insert(railIndex, surface);
        _populatedHome = surface;
        return _root;
    }

    private void ClearPopulatedHome()
    {
        if (_populatedDetail is { } detail)
        {
#if DEBUG
            RetireFixtureDetailPlay(detail);
#endif
            _root.Children.Remove(detail);
        }
        if (_populatedHome is { } home)
        {
            _root.Children.Remove(home);
            _view.Visibility = Visibility.Visible;
        }
#if VIORA_ENGINE
        if (_engineHome is { } engineHome)
        {
            _root.Children.Remove(engineHome);
            _engineHome = null;
            _view.Visibility = Visibility.Visible;
        }
#endif
        _populatedDetail = null;
        _populatedHome = null;
        _returnPosterFocus = null;
    }

    private sealed record WelcomeAction(Button Button, StackPanel Content, TextBlock Label, SymbolIcon Icon,
        Viewbox Glyph, ScaleTransform Scale);

    private sealed record WelcomePage(ScrollViewer Scroll, Grid Hero, StackPanel Copy, Border Badge,
        TextBlock Tag, TextBlock Title, TranslateTransform TitleOffset, TextBlock Description, StackPanel Actions, WelcomeAction Add,
        WelcomeAction Tmdb, StackPanel Offline, TextBlock OfflineTitle, TextBlock OfflineNote,
        StackPanel Local, TextBlock LocalLabel, Button Open);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool GetCursorPos(out System.Drawing.Point point);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();

    private static System.Drawing.Point? CurrentMouseScreen() => GetCursorPos(out var point) ? point : null;

    private System.Drawing.Point? _lastShellMouse, _lastRailMouse;
    private Button? _mouseFocusedRail;

    private bool CanHoverWithMouse(PointerRoutedEventArgs e)
    {
        if (e.IsGenerated || e.Pointer.PointerDeviceType != PointerDeviceType.Mouse || e.Pointer.IsInContact ||
            _exiting || _draftDialogOpen || _choosingLibraryFile || _root.XamlRoot is not { } root ||
            GetForegroundWindow() != WinRT.Interop.WindowNative.GetWindowHandle(this) ||
            KeyDownNow(VirtualKey.Menu) || KeyDownNow(VirtualKey.Enter) || KeyDownNow(VirtualKey.Space)) return false;
        var p = e.GetCurrentPoint(_root).Properties;
        return !p.IsLeftButtonPressed && !p.IsMiddleButtonPressed && !p.IsRightButtonPressed &&
            !p.IsXButton1Pressed && !p.IsXButton2Pressed && VisualTreeHelper.GetOpenPopupsForXamlRoot(root).Count == 0;
    }

    private void LeaveMouseFocusedRail(PointerRoutedEventArgs e)
    {
        if (_mouseFocusedRail is not { } owner || CurrentMouseScreen() is not { } now || now == _lastRailMouse ||
            !CanHoverWithMouse(e) || _root.XamlRoot is not { } root) return;
        var p = e.GetCurrentPoint(_rail).Position;
        if (p.X >= 0 && p.Y >= 0 && p.X < _rail.ActualWidth && p.Y < _rail.ActualHeight) return;
        _mouseFocusedRail = null;
        if (!ReferenceEquals(owner, FocusManager.GetFocusedElement(root))) return;
        // The last content control stays valid across rail rows, not across a new page.
        if (_lastContent is { IsLoaded: true, IsEnabled: true } prior && IsDescendant(prior, _view) &&
            prior.Focus(FocusState.Programmatic)) return;
        FocusContent(FocusState.Programmatic);
    }

    private void OnShellPointerMove(object sender, PointerRoutedEventArgs e)
    {
        if (e.IsGenerated || e.Pointer.PointerDeviceType != PointerDeviceType.Mouse) return;
        // Layout can deliver a non-generated move at the same physical pixel.
        var previous = _lastShellMouse;
        var current = _lastShellMouse = CurrentMouseScreen();
        if (current is null || previous is null || current == previous) return;
        var source = e.OriginalSource as DependencyObject;
        bool inRail = IsDescendant(source, _rail);
        if (inRail) _lastRailMouse = current;
        else if (_mouseFocusedRail is not null) LeaveMouseFocusedRail(e);
        Button? button = null;
        if (inRail)
        {
            foreach (var (_, candidate, _) in _nav)
                if (IsDescendant(source, candidate)) { button = candidate; break; }
        }
        else if (_welcome is { } home && IsDescendant(source, home.Add.Button) && OwnsHomeDraftOrigin(home.Add.Button))
            button = home.Add.Button;
        if (button is not { IsLoaded: true, IsEnabled: true } ||
            (button.FocusState != FocusState.Unfocused && (!inRail || ReferenceEquals(_mouseFocusedRail, button))) ||
            !CanHoverWithMouse(e)) return;
        var p = e.GetCurrentPoint(button).Position;
        if (p.X < 0 || p.X >= button.ActualWidth || p.Y < 0 || p.Y >= button.ActualHeight) return;
        if (button.FocusState == FocusState.Unfocused && !button.Focus(FocusState.Pointer)) return;
        if (inRail) _mouseFocusedRail = button;
    }

    private WelcomePage? _welcome;
    private readonly Grid _welcomeBackdrop = new() { IsHitTestVisible = false, Visibility = Visibility.Collapsed };
    private readonly RadialGradientBrush _welcomeBaseGlow = new() { MappingMode = BrushMappingMode.Absolute };
    private readonly RadialGradientBrush _welcomeLightGlow = new() { MappingMode = BrushMappingMode.Absolute };
    private Size _welcomeBackdropSize;
    private static readonly SolidColorBrush WelcomeBadge = Brush(0x24FFFFFF);
    private static readonly SolidColorBrush WelcomePillBorder = Brush(0x2EFFFFFF);
    private static readonly SolidColorBrush WelcomeDisabled = Brush(0x8CFFFFFF);

    private void InitializeWelcomeBackdrop()
    {
        // Track physical movement across the whole shell. Enter/layout alone never focuses.
        _root.AddHandler(UIElement.PointerMovedEvent, new PointerEventHandler(OnShellPointerMove), true);
        Activated += (_, e) =>
        {
            _mouseFocusedRail = null;
            _lastRailMouse = null;
            _lastShellMouse = e.WindowActivationState == WindowActivationState.Deactivated ? null : CurrentMouseScreen();
        };
        // Flutter v0.17.8 art.dart/backdrop.dart; no images, account state or network.
        var angle = 150 * Math.PI / 180;
        var dx = Math.Sin(angle) / 2;
        var dy = -Math.Cos(angle) / 2;
        AddLayer(new LinearGradientBrush
        {
            StartPoint = new Point(.5 - dx, .5 - dy),
            EndPoint = new Point(.5 + dx, .5 + dy),
            GradientStops = Stops((0, 0xFF1A2233), (1, ShellLayout.Background)),
        });
        AddGlowStops(_welcomeBaseGlow, 0xFF1A2233, 0x001A2233);
        AddGlowStops(_welcomeLightGlow, 0xFF3A4766, 0x003A4766);
        AddLayer(_welcomeBaseGlow);
        AddLayer(_welcomeLightGlow);
        AddLayer(new LinearGradientBrush
        {
            StartPoint = new Point(0, .5), EndPoint = new Point(1, .5),
            GradientStops = Stops((0, 0x9907080B), (.32, 0x8007080B), (.65, 0x1F07080B), (1, 0x0007080B)),
        });
        AddLayer(new LinearGradientBrush
        {
            StartPoint = new Point(.5, 0), EndPoint = new Point(.5, 1),
            GradientStops = Stops((.4, 0x0007080B), (.66, 0xD907080B), (.82, ShellLayout.Background)),
        });

        void AddLayer(Brush brush) => _welcomeBackdrop.Children.Add(new Border { Background = brush });

        static void AddGlowStops(RadialGradientBrush brush, uint center, uint edge)
        {
            brush.GradientStops.Add(new GradientStop { Offset = 0, Color = Argb(center) });
            brush.GradientStops.Add(new GradientStop { Offset = 1, Color = Argb(edge) });
        }

        static GradientStopCollection Stops(params (double Offset, uint Value)[] stops)
        {
            var values = new GradientStopCollection();
            foreach (var (offset, color) in stops)
                values.Add(new GradientStop { Offset = offset, Color = Argb(color) });
            return values;
        }
    }

    private void ShowWelcome()
    {
        var hero = new Grid();
        var copy = new StackPanel { HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Bottom };
        var tag = new TextBlock { Text = "开始使用", FontFamily = BodyFont, Foreground = White, CharacterSpacing = 50 };
        var badge = new Border { Child = tag, Background = WelcomeBadge, HorizontalAlignment = HorizontalAlignment.Left };
        var titleOffset = new TranslateTransform();
        var title = new TextBlock
        {
            Text = "欢迎使用 Viora", FontFamily = ChromeBold, FontWeight = new() { Weight = 900 },
            // DirectWrite advances differ from Skia even at the same MiSans size.
            Foreground = White, CharacterSpacing = 38, TextWrapping = TextWrapping.Wrap,
            LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
            RenderTransform = titleOffset,
        };
        var description = new TextBlock
        {
            Text = "可添加 Emby / Jellyfin 等服务器草稿。当前预览不会连接服务器。\nTMDB 设置与在线推荐尚未接入。",
            FontFamily = BodyFont, Foreground = Secondary, TextWrapping = TextWrapping.Wrap,
            LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
        };
        var add = MakeWelcomeAction("添加服务器", Symbol.Add, enabled: true);
        WireHomeDraftKeyboard(add.Button);
        AutomationProperties.SetHelpText(add.Button, "打开本机服务器草稿，不连接服务器。");
        var tmdb = MakeWelcomeAction("设置 TMDB", Symbol.Video, enabled: false);
        AutomationProperties.SetHelpText(tmdb.Button, "原生预览尚未接入 TMDB 设置。");
        var actions = new StackPanel { Orientation = Orientation.Horizontal };
        actions.Children.Add(add.Button);
        actions.Children.Add(tmdb.Button);
        copy.Children.Add(badge);
        copy.Children.Add(title);
        copy.Children.Add(description);
        copy.Children.Add(actions);
        hero.Children.Add(copy);

        // v0.17.8 shows the first recommendation's unconfigured status here,
        // not a row of placeholder films. This preview has no TMDB editor.
        var offline = new StackPanel();
        var offlineTitle = new TextBlock
        {
            Text = "正在热映", FontFamily = ChromeBold, Foreground = White, TextWrapping = TextWrapping.Wrap,
        };
        var offlineNote = new TextBlock
        {
            Text = "配置 TMDB 后显示（原生预览尚未接入）",
            FontFamily = BodyFont, Foreground = Secondary, TextWrapping = TextWrapping.Wrap,
        };
        offline.Children.Add(offlineTitle);
        offline.Children.Add(offlineNote);

        // Keep the real local action distinctly labeled; no fake settings action.
        var local = new StackPanel { Orientation = Orientation.Horizontal };
        var localLabel = new TextBlock
        {
            Text = "本地播放", FontFamily = BodyFont, Foreground = Secondary, VerticalAlignment = VerticalAlignment.Center,
        };
        var open = new Button { Content = "打开视频", FontFamily = BodyFont };
        open.Click += (_, _) => OpenPlayer();
        AddAccelerator(open, VirtualKey.O, VirtualKeyModifiers.Control, () => OpenPlayer());
        local.Children.Add(localLabel);
        local.Children.Add(open);
        var stack = new StackPanel();
        stack.Children.Add(hero);
        stack.Children.Add(offline);
        stack.Children.Add(local);
        var scroll = new ScrollViewer
        {
            Content = stack, HorizontalContentAlignment = HorizontalAlignment.Stretch,
            HorizontalScrollMode = ScrollMode.Disabled, VerticalScrollBarVisibility = ScrollBarVisibility.Hidden,
        };
        _welcome = new WelcomePage(scroll, hero, copy, badge, tag, title, titleOffset, description, actions, add, tmdb,
            offline, offlineTitle, offlineNote, local, localLabel, open);
        _lastShellMouse = CurrentMouseScreen();
        _view.Children.Add(scroll);
        MountHomeRows(stack);
        _pageFocus = add.Button;
    }

    private WelcomeAction MakeWelcomeAction(string text, Symbol symbol, bool enabled)
    {
        var label = new TextBlock { Text = text, VerticalAlignment = VerticalAlignment.Center };
        var icon = new SymbolIcon(symbol);
        var glyph = new Viewbox { Child = icon, VerticalAlignment = VerticalAlignment.Center };
        var content = new StackPanel { Orientation = Orientation.Horizontal };
        content.Children.Add(glyph);
        content.Children.Add(label);
        var scale = new ScaleTransform();
        var button = new Button
        {
            Style = (Style)Application.Current.Resources["VioraShellChromeButton"],
            Content = content, IsEnabled = enabled,
            VerticalAlignment = VerticalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            RenderTransformOrigin = new Point(0, .5), RenderTransform = scale,
        };
        AutomationProperties.SetName(button, text);
        var item = new WelcomeAction(button, content, label, icon, glyph, scale);
        if (enabled)
        {
            button.GotFocus += (_, _) => PaintWelcomeAction(item);
            button.LostFocus += (_, _) => DispatcherQueue.TryEnqueue(() => PaintWelcomeAction(item));
        }
        return item;
    }

    private static void PaintWelcomeAction(WelcomeAction item)
    {
        bool focused = item.Button.IsEnabled && item.Button.FocusState != FocusState.Unfocused;
        item.Button.Background = focused ? White : SearchIdle;
        item.Button.BorderBrush = focused ? Neutral : WelcomePillBorder;
        item.Label.Foreground = item.Icon.Foreground =
            !item.Button.IsEnabled ? WelcomeDisabled : focused ? RailFocusInk : White;
        item.Scale.ScaleX = item.Scale.ScaleY = focused ? ShellLayout.RailFocusScale : 1;
    }

    private void LayoutWelcome(double s)
    {
        _welcomeBackdrop.Visibility = _welcome is null ? Visibility.Collapsed : Visibility.Visible;
        if (_welcome is not { } home) return;
        double width = _root.ActualWidth, height = _root.ActualHeight;
        if (width > 0 && height > 0 && _welcomeBackdropSize != new Size(width, height))
        {
            _welcomeBackdropSize = new Size(width, height);
            SetGlow(_welcomeBaseGlow, .18, .85, .75);
            SetGlow(_welcomeLightGlow, .75, .30, .72);
        }

        home.Scroll.MaxHeight = height > 0 ? height : double.PositiveInfinity;
        home.Hero.MinHeight = ShellHomeLayout.HeroHeight(height, s);
        home.Copy.MaxWidth = ShellHomeLayout.CopyWidth * s;
        home.Copy.Margin = new Thickness(0, 0, 0, ShellHomeLayout.ButtonBottom * s);
        home.Badge.Padding = new Thickness(12 * s, 4 * s, 12 * s, 4 * s);
        home.Badge.CornerRadius = new CornerRadius(6 * s);
        home.Tag.FontSize = 20 * s;
        home.Title.FontSize = ShellHomeLayout.Title * s;
        home.Title.LineHeight = ShellHomeLayout.Title * s;
        home.Title.Margin = new Thickness(0, 22 * s, 0, 22 * s);
        // Align the painted baseline without moving the badge, actions or shelves.
        home.TitleOffset.Y = 11 * s;
        home.Description.FontSize = ShellHomeLayout.Body * s;
        home.Description.LineHeight = ShellHomeLayout.Body * 1.7 * s;
        home.Actions.Margin = new Thickness(0, 40 * s, 0, 0);
        home.Actions.Spacing = ShellHomeLayout.ActionGap * s;
        SizeAction(home.Add, large: true);
        SizeAction(home.Tmdb, large: false);

        // Reserve the old action origin, but let system text scaling grow the section as needed.
        home.Offline.MinHeight = ShellHomeLayout.OfflineActionTop * s;
        home.Offline.Padding = new Thickness(0, ShellHomeLayout.OfflineStatusTop * s, 0, ShellHomeLayout.OfflineStatusTop * s);
        home.OfflineTitle.FontSize = ShellHomeLayout.OfflineStatusTitle * s;
        home.OfflineTitle.Margin = new Thickness(0, 0, 0, ShellHomeLayout.OfflineStatusGap * s);
        home.OfflineNote.FontSize = ShellHomeLayout.OfflineStatusNote * s;
        home.Local.Margin = new Thickness(0, 0, 0, 40 * s);
        home.Local.Spacing = 14 * s;
        home.LocalLabel.FontSize = ShellHomeLayout.OfflineStatusNote * s;
        home.Open.MinHeight = ShellHomeLayout.OfflineActionHeight * s;
        home.Open.CornerRadius = new CornerRadius(ShellHomeLayout.OfflineActionHeight * s / 2);
        home.Open.FontSize = ShellHomeLayout.Body * s;
        LayoutHomeRows(s);

        void SetGlow(RadialGradientBrush brush, double x, double y, double radius)
        {
            brush.Center = brush.GradientOrigin = new Point(width * x, height * y);
            brush.RadiusX = brush.RadiusY = Math.Min(width, height) * radius;
        }

        void SizeAction(WelcomeAction action, bool large)
        {
            double size = (large ? ShellHomeLayout.PrimaryHeight : ShellHomeLayout.SecondaryHeight) * s;
            action.Button.Height = size;
            action.Button.CornerRadius = new CornerRadius(size / 2);
            action.Button.BorderThickness = new Thickness(s);
            action.Button.Padding = new Thickness(28 * s, 0, (large ? 40 : 32) * s, 0);
            action.Content.Spacing = 12 * s;
            action.Glyph.Width = action.Glyph.Height = (large ? 32 : 28) * s;
            action.Label.FontSize = (large ? 26 : 24) * s;
            action.Label.FontFamily = large ? ChromeBold : BodyFont;
            action.Label.FontWeight = new() { Weight = (ushort)(large ? 700 : 500) };
            PaintWelcomeAction(action);
        }
    }

    private void QueueHomeHeroBack(FocusState state)
    {
        if (_root.XamlRoot is not { } root ||
            FocusManager.GetFocusedElement(root) is not DependencyObject focused) return;

#if VIORA_ENGINE
        if (_engineHome is { } top)
        {
            if (IsDescendant(focused, top)) top.BackToTop(state);
            return;
        }
#endif
        var populated = _populatedHome;
        var welcome = _welcome;
        (ScrollViewer Scroll, FrameworkElement Hero, Button Target) home;
        if (populated is not null) home = populated.BackHero;
        else if (welcome is not null) home = (welcome.Scroll, welcome.Hero, welcome.Add.Button);
        else return;

        if (!IsDescendant(focused, home.Scroll) ||
            (IsDescendant(focused, home.Hero) && home.Scroll.VerticalOffset <= .01)) return;

        // The routed key/XButton observers may cancel an old reveal, including
        // a handled Escape. Apply only this exact Home request after they run.
        bool StillOwned() => !_exiting && !_draftDialogOpen && !_choosingLibraryFile &&
            _selected == ShellPage.Home && !_catalogOpen && _populatedDetail is null &&
            ReferenceEquals(_root.XamlRoot, root) && ReferenceEquals(_populatedHome, populated) &&
            ReferenceEquals(_welcome, welcome) && home.Scroll.IsLoaded && ReferenceEquals(home.Scroll.XamlRoot, root) &&
            ReferenceEquals(FocusManager.GetFocusedElement(root), focused) && IsDescendant(focused, home.Scroll);

        void FocusHeroAtTop()
        {
            if (StillOwned() && home.Scroll.VerticalOffset <= .01 && !ReferenceEquals(focused, home.Target))
                home.Target.Focus(state);
        }

        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.High, () =>
        {
            if (!StillOwned()) return;
#if DEBUG
            populated?.CancelFixtureKeyboardReveal();
#endif
            if (home.Scroll.VerticalOffset <= .01)
            {
                FocusHeroAtTop();
                return;
            }

            // As on Flutter, make the CTA reachable first. WinUI may refuse
            // focus while the deeply scrolled Recent/Added viewport clips it.
            void StopWaiting()
            {
                home.Scroll.ViewChanged -= Arrived;
                home.Scroll.Unloaded -= Unloaded;
            }
            void Arrived(object? _, ScrollViewerViewChangedEventArgs args)
            {
                if (args.IsIntermediate) return;
                StopWaiting();
                DispatcherQueue.TryEnqueue(FocusHeroAtTop);
            }
            void Unloaded(object sender, RoutedEventArgs args) => StopWaiting();
            home.Scroll.ViewChanged += Arrived;
            home.Scroll.Unloaded += Unloaded;
            if (!home.Scroll.ChangeView(null, 0, null, disableAnimation: true))
            {
                StopWaiting();
                FocusHeroAtTop();
            }
        });
    }

    private bool NavigateWelcome(DependencyObject? focused, VirtualKey key)
    {
        if (_welcome is not { } home) return false;
        if (key == VirtualKey.Down && ReferenceEquals(focused, home.Add.Button))
            return home.Open.Focus(FocusState.Keyboard);
        if (key == VirtualKey.Up && ReferenceEquals(focused, home.Open))
            return home.Add.Button.Focus(FocusState.Keyboard);
        return NavigateHomeRows(focused, key);
    }
}
