#if VIORA_ENGINE
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using uniffi.viora_engine;
using Viora.WinUI.EngineTrial;

namespace Viora.WinUI;

// How the server pages come onto the window and go again. The pages themselves: ShellWindow.EnginePages.cs
// (资源库, a server, a library, 收藏, 观看记录, 搜索), ShellWindow.EngineDownloads.cs, ShellWindow.EngineServerForm.cs.
internal sealed partial class ShellWindow
{
    private Grid? _enginePage;
    private readonly Stack<Action> _engineBack = new();
    private bool InEngineChild => _engineBack.Count > 0 || _layers.Count > 0;
    private int _enginePageGeneration;

    /// <summary>
    /// Puts an engine page over the shell content (the rail stays on top). Pages are laid
    /// out on the stable app's 1920-wide design canvas and scaled to the window like the
    /// rest of the shell. <paramref name="scrolls"/>: wrap in a page scroller.
    /// </summary>
    private Grid MountEnginePage(FrameworkElement content, bool scrolls = true) => Mount(EnginePage(content, scrolls));

    /// <summary>The engine page on the screen, when it is one of the row pages (its own keys, menus and dialogs).</summary>
    private EngineRowsPage? TopRows => _layers.Count > 0 ? _layers[^1].View as EngineRowsPage
        : _enginePage is not null ? _enginePage as EngineRowsPage : _engineHome;

    /// <summary>Opens a page in place of the one there. <paramref name="deeper"/>: Esc comes back to that one, as it was.</summary>
    private void Go(EngineListPage page, bool deeper = false)
    {
        if (deeper && _enginePage is EngineListPage under)
            GoDeeper(() =>
            {
                Mount(under);
                under.Return();
                WhenLoaded(under, () => under.FocusLast(_keyboard ? FocusState.Keyboard : FocusState.Programmatic));
            });
        Mount(page);
        page.Start();
        WhenLoaded(page, () => page.FocusFirst(_keyboard ? FocusState.Keyboard : FocusState.Programmatic));
    }

    /// <summary>A page over the one on the screen, whatever that is.</summary>
    private void Over(EngineListPage page)
    {
        PushLayer(page);
        page.Start();
        WhenLoaded(page, () => page.FocusFirst(_keyboard ? FocusState.Keyboard : FocusState.Programmatic));
    }

    private void WhenLoaded(FrameworkElement page, Action then)
    {
        void Run()
        {
            if (!_exiting && ReferenceEquals(page, TopRows) && page.XamlRoot is { } root && ReferenceEquals(root, _root.XamlRoot)) then();
        }
        if (page.IsLoaded) { Run(); return; }
        page.Loaded += Once;
        void Once(object sender, RoutedEventArgs e)
        {
            page.Loaded -= Once;
            Run();
        }
    }

    /// <summary>Whether a page is still the one to fill in: not closed, not another one's turn.</summary>
    private bool Showing(EngineListPage page) => !_exiting &&
        (ReferenceEquals(_enginePage, page) || _layers.Any(l => ReferenceEquals(l.View, page)));

    private Grid Mount(Grid page)
    {
        AppLog.Page(page.GetType().Name);
        ClearEnginePage(keepBack: true);
        _view.Visibility = Visibility.Collapsed;
        _welcomeBackdrop.Visibility = Visibility.Collapsed;
        int railIndex = _root.Children.IndexOf(_railShade);
        _root.Children.Insert(Math.Max(0, railIndex), page);
        // Another place on the rail: the page fades in where it stands.
        Mpv.Motion.FadeIn(page);
        _enginePage = page;
        if (page is EngineListPage list)
        {
            list.DialogChanged = UpdateDialogChrome;
            UpdateDialogChrome();
        }
        UpdateCaption();
        PaintPins();
        return page;
    }

    // Main pages are below the global rail and clock. Modal dialogs fill that
    // same page, so neither overlay may paint or take input above a dialog.
    private void UpdateDialogChrome()
    {
        var modal = _enginePage is EngineListPage { HasDialog: true };
        _rail.Visibility = _top.Visibility = modal ? Visibility.Collapsed : Visibility.Visible;
        if (!modal) return;
        _hover = false;
        _railShade.Visibility = Visibility.Collapsed;
    }

    private Grid EnginePage(FrameworkElement content, bool scrolls = true)
    {
        var page = new Grid { Background = Brush(ShellLayout.Background) };
        page.Children.Add(CreateLibraryAmbient());
        var canvas = new Grid();
        page.Children.Add(new Viewbox { Stretch = Stretch.Fill, Child = canvas });
        void Fit(double width, double height)
        {
            if (width <= 0 || height <= 0) return;
            var s = ShellLayout.Scale(width);
            canvas.Width = width / s;
            canvas.Height = height / s;
        }
        Fit(_root.ActualWidth, _root.ActualHeight);
        page.SizeChanged += (_, e) => Fit(e.NewSize.Width, e.NewSize.Height);
        var padding = new Thickness(ShellLayout.ContentLeft, ShellLayout.PageTop, ShellLayout.SafeRight, scrolls ? 160 : 24);
        content.Margin = padding;
        if (scrolls)
        {
            canvas.Children.Add(new ScrollViewer
            {
                Content = content, VerticalScrollBarVisibility = ScrollBarVisibility.Hidden,
                HorizontalScrollMode = ScrollMode.Disabled, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                IsTabStop = false,
            });
        }
        else canvas.Children.Add(content);
        return page;
    }

    private void ClearEnginePage(bool keepBack = false)
    {
        _homeWarm?.Cancel();
        if (!keepBack) { _engineBack.Clear(); _enginePageGeneration++; ClearLayers(); }
        if (_enginePage is null) return;
        if (_enginePage is EngineListPage list) list.DialogChanged = null;
        if (_enginePage is SettingsPage settings) settings.Leave();
        if (!keepBack && _enginePage is SearchPage) Engine.ResetSearch();
        _root.Children.Remove(_enginePage);
        _enginePage = null;
        UpdateDialogChrome();
        if (_engineHome is { } home)
        {
            // A person's work or a network's shows lay over 首页: back on the card they came from.
            if (!keepBack) home.FocusLast(_keyboard ? FocusState.Keyboard : FocusState.Programmatic);
            return;
        }
        _view.Visibility = Visibility.Visible;
    }

    /// <summary>Esc / Back inside the engine pages; false at the first page (the shell takes over).</summary>
    private bool EngineBack()
    {
        if (TopRows?.Dismiss() == true) return true;
        if (PopLayer()) return true;
        if (_engineBack.Count == 0) return false;
        _engineBack.Pop()();
        return true;
    }

    private void GoDeeper(Action back) => _engineBack.Push(back);

    /// <summary>Focus moves into the page once it is in the tree (before that, Focus does nothing and the rail keeps it).</summary>
    private void FocusOnLoad(Control target)
    {
        var state = _keyboard ? FocusState.Keyboard : FocusState.Programmatic;
        if (target.IsLoaded) { target.Focus(state); return; }
        target.Loaded += Once;
        void Once(object sender, RoutedEventArgs e)
        {
            target.Loaded -= Once;
            target.Focus(state);
        }
    }

    private static TextBlock Heading(string text, double size = 56) => new()
    {
        Text = text, FontFamily = ChromeBold, FontWeight = new() { Weight = 900 }, FontSize = size,
        Foreground = White, CharacterSpacing = 42, VerticalAlignment = VerticalAlignment.Center,
        TextTrimming = TextTrimming.CharacterEllipsis,
    };

    private TextBlock Muted(string text, double size = 20) => new()
    {
        Text = text, FontFamily = BodyFont, FontSize = size, Foreground = Brush(0x8CFFFFFF),
        VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap,
    };

    private Button Pill(string text, Action click, bool primary = false)
    {
        var button = new Button
        {
            Content = text, FontFamily = ChromeBold, FontSize = 20, Height = 56, CornerRadius = new CornerRadius(28),
            Padding = new Thickness(28, 0, 28, 0), BorderBrush = ChromeBorder,
            Background = primary ? White : SearchIdle, Foreground = primary ? RailFocusInk : White,
        };
        button.GotFocus += (_, _) => { button.Background = White; button.Foreground = RailFocusInk; };
        button.LostFocus += (_, _) => { if (!primary) { button.Background = SearchIdle; button.Foreground = White; } };
        button.Click += (_, _) => click();
        return button;
    }
}
#endif
