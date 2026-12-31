#if VIORA_ENGINE
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Viora.WinUI.EngineTrial;
using Viora.WinUI.Mpv;
using Windows.Foundation;
using VirtualKey = Windows.System.VirtualKey;

namespace Viora.WinUI;

internal enum MediaCardShape { Poster, Landscape, Person, Brand, Source, Library }

internal sealed record MediaCard(string Key, string Title, Action Open)
{
    public string? Suffix { get; init; }
    public string? Subtitle { get; init; }
    /// <summary>In a wide card's corner: 「已入库」; with a tick when chosen.</summary>
    public string? Tag { get; init; }
    public bool Chosen { get; init; }
    /// <summary>「3 个资源」 in a poster's corner.</summary>
    public int? Resources { get; init; }
    /// <summary>A card without a picture draws itself (a version in 播放资源); the action paints it in focus or not.</summary>
    public Func<(FrameworkElement View, Action<bool> Paint)>? Drawn { get; init; }
    /// <summary>On a wide card's picture: 「看到 26:16」.</summary>
    public string? Caption { get; init; }
    public double? Progress { get; init; }
    public Action? Play { get; init; }
    /// <summary>Right click.</summary>
    public Action? Menu { get; init; }
    public Func<Task<MediaArt?>>? Picture { get; init; }
    /// <summary>Shown at the top while the card is in focus.</summary>
    public HomeFeature? Feature { get; init; }
    /// <summary>Runs when 首页's card has been in focus, or under the pointer, for 0.8 s.</summary>
    public Action? Rest { get; init; }
}

internal sealed record MediaRow(string Title, MediaCardShape Shape, IReadOnlyList<MediaCard> Cards);

/// <summary>
/// A page of rows over a full picture, as the stable app draws 首页 and 详情 (lib/ui/widgets/backdrop.dart,
/// lib/ui/rows/focus_row.dart, lib/ui/rows/cards.dart, lib/ui/widgets/buttons.dart). All sizes are on the
/// 2240-wide design canvas. Arrow keys walk along a line and between lines, each remembering its place.
/// </summary>
internal abstract class EngineRowsPage : Grid
{
    protected const double Right = ShellLayout.SafeRight, Bleed = 28, RowHeader = 48;

    protected readonly double Leading;
    protected readonly bool Motion = new Windows.UI.ViewManagement.UISettings().AnimationsEnabled;
    protected readonly StackPanel Column = new();
    protected readonly ScrollViewer Scroll;
    private readonly double _shadeDepth;
    private readonly Grid _design = new() { HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top };
    private readonly ScaleTransform _scale = new();
    private readonly Image[] _pictures = [Picture(), Picture()];
    private readonly DecodedArt?[] _backdrops = new DecodedArt?[2];
    private readonly Border _shade = new() { Background = PlayerUi.Brush(ShellLayout.Background), Opacity = 0, IsHitTestVisible = false };
    private readonly List<Line> _lines = [];
    protected IEnumerable<Line> CardRows => _lines.Where(line => line.Scroll is not null);
    protected IEnumerable<Wall> Walls => _lines.OfType<Wall>();
    private int _front;
    private Control? _last;
    private Point? _pointer;

    /// <summary>One line of things to reach with the keys: buttons, chips or cards.</summary>
    protected class Line(string id, FrameworkElement view)
    {
        public string Id => id;
        public FrameworkElement View => view;
        public ScrollViewer? Scroll { get; init; }
        public Control? HeaderAction { get; set; }
        public List<(string Key, Control Target)> Stops { get; } = [];
        public List<CardPicture?> Loads { get; } = [];
        private int _first, _end;

        public virtual int PictureCount => Loads.Count;
        public virtual void ShowRange(int first, int end)
        {
            if (first == _first && end == _end) return;
            for (var i = _first; i < _end; i++)
                if (i < first || i >= end) Loads[i]?.Show(false);
            for (var i = first; i < end; i++)
                if (i < _first || i >= _end) Loads[i]?.Show(true);
            (_first, _end) = (first, end);
        }

        public virtual void ReleasePictures() => ShowRange(0, 0);
        /// <summary>A card's place along the line; 0 for buttons of their own widths.</summary>
        public double Pitch { get; init; }
        /// <summary>The first line shows the whole top of the page with it.</summary>
        public bool ToTop { get; init; }
        public string? Remembered { get; set; }

        public virtual int Find(object at) => Stops.FindIndex(s => ReferenceEquals(s.Target, at));
        public virtual string? KeyAt(int stop) => stop >= 0 && stop < Stops.Count ? Stops[stop].Key : null;
        public virtual Control? AtKey(string key) => Stops.FirstOrDefault(s => s.Key == key).Target;
        /// <summary>What an arrow key reaches from a stop without leaving the line; null leaves it.</summary>
        public virtual Control? Next(int stop, VirtualKey key)
        {
            if (key is not (VirtualKey.Left or VirtualKey.Right)) return null;
            var way = key == VirtualKey.Left ? -1 : 1;
            for (var i = stop + way; i >= 0 && i < Stops.Count; i += way)
                if (Usable(Stops[i].Target)) return Stops[i].Target;
            return null;
        }
        /// <summary>Where the keys come in: the place last used, else the first.</summary>
        public virtual Control? Entry() => Stops.Where(s => s.Key == Remembered).Concat(Stops).Select(s => s.Target).FirstOrDefault(Usable);
        /// <summary>What came to the page's own edges: a card in a wall is looked at by itself.</summary>
        public virtual FrameworkElement Shown(Control target) => View;
    }

    /// <summary>Fixed-size grid. The total height is arithmetic. Only rows in
    /// and around the viewport, and one keyboard focus target, need controls.</summary>
    protected sealed class Wall : Line
    {
        private sealed record Cell(Viewbox View, Button Button, CardPicture? Picture);
        private readonly EngineRowsPage _page;
        private readonly MediaCardShape _shape;
        private readonly Canvas _canvas;
        private readonly Dictionary<int, Cell> _placed = [];
        private Func<int, MediaCard> _card = null!;
        private Func<int, string> _key = null!;
        private double _cell, _stride;
        private int _columns = 1, _count;
        private bool _arranging;

        public Wall(EngineRowsPage page, string id, MediaCardShape shape) : base(id, new Canvas())
        {
            (_page, _shape, _canvas) = (page, shape, (Canvas)View);
            _canvas.Margin = new Thickness(page.Leading, 0, Right, 0);
            _canvas.Loaded += (_, _) => UpdateVisible();
        }

        public Action? NearEnd { get; set; }

        public (string Key, int Index, double Offset)? Anchor()
        {
            if (_count == 0 || _stride <= 0 || !_canvas.IsLoaded ||
                _canvas.XamlRoot is not { } root || !ReferenceEquals(root, _page.Column.XamlRoot)) return null;
            var top = _page.Scroll.VerticalOffset - _canvas.TransformToVisual(_page.Column).TransformPoint(new Point()).Y;
            var row = Math.Clamp((int)Math.Floor(top / _stride), 0, (_count - 1) / _columns);
            var index = row * _columns;
            return (_key(index), index, top - row * _stride);
        }

        public void Restore(int index, double offset)
        {
            if (index < 0 || index >= _count || _stride <= 0 || !_canvas.IsLoaded ||
                _canvas.XamlRoot is not { } root || !ReferenceEquals(root, _page.Column.XamlRoot)) return;
            Remembered = _key(index);
            _page.Scroll.UpdateLayout();
            var top = _canvas.TransformToVisual(_page.Column).TransformPoint(new Point()).Y;
            var y = top + index / _columns * _stride + offset;
            _page.Scroll.ChangeView(null, Math.Clamp(y, 0, _page.Scroll.ScrollableHeight), null, true);
        }

        // Existing cells retain their keys, focus and artwork on append.
        public void Extend(int count)
        {
            _count = count;
            Resize();
        }

        public void Show(IReadOnlyList<MediaCard> cards) =>
            Show(cards.Count, i => cards[i], i => cards[i].Key);

        public void Show(int count, Func<int, MediaCard> card, Func<int, string> key, Func<int, bool>? unchanged = null)
        {
            // A partial refresh can append thousands of offscreen results. Inspect
            // only realized cells and keep their focus, pictures and pointer state.
            var state = FocusState.Unfocused;
            _arranging = true;
            try
            {
                foreach (var (index, slot) in _placed.ToArray())
                {
                    if (index < count && unchanged?.Invoke(index) == true) continue;
                    if (slot.Button.FocusState != FocusState.Unfocused) state = slot.Button.FocusState;
                    slot.Picture?.Show(false);
                    _placed.Remove(index);
                    _canvas.Children.Remove(slot.View);
                }
            }
            finally { _arranging = false; }
            (_count, _card, _key) = (count, card, key);
            Resize();
            if (state != FocusState.Unfocused && _canvas.IsLoaded) Entry()?.Focus(state);
        }

        public void Fit(double width)
        {
            var (card, _, _, _, extent) = EngineRowsPage.Size(_shape);
            var room = Math.Max(card, width - _page.Leading - Right);
            var columns = Math.Max(1, (int)((room + 24) / (card + 24)));
            while ((room - 24 * (columns - 1)) / columns > card * 1.3) columns++;
            var cell = (room - 24 * (columns - 1)) / columns;
            if (columns == _columns && Math.Abs(cell - _cell) < .2) return;
            (_columns, _cell, _stride) = (columns, cell, extent * cell / card + 32);
            foreach (var (i, slot) in _placed) Position(i, slot.View);
            Resize();
        }

        private void Resize()
        {
            _canvas.Height = Math.Max(0, ((_count + _columns - 1) / _columns) * _stride - 32);
            UpdateVisible();
        }

        private void Position(int i, Viewbox view)
        {
            view.Width = _cell;
            view.Height = _stride - 32;
            Canvas.SetLeft(view, (i % _columns) * (_cell + 24));
            Canvas.SetTop(view, (i / _columns) * _stride);
        }

        public void UpdateVisible()
        {
            if (_arranging || _stride <= 0 || !_page._artVisible || !_canvas.IsLoaded ||
                _canvas.XamlRoot is not { } root || !ReferenceEquals(root, _page.Column.XamlRoot)) return;
            var height = _page._design.Height;
            if (!double.IsFinite(height)) return;
            var offset = _page.Scroll.VerticalOffset - _canvas.TransformToVisual(_page.Column).TransformPoint(new Point(0, 0)).Y;
            // A scrollbar jump skips the intervening rows entirely.
            var first = Math.Max(0, (int)Math.Floor(offset / _stride) - 1) * _columns;
            var end = Math.Min(_count, ((int)Math.Ceiling((offset + height) / _stride) + 1) * _columns);
            _arranging = true;
            try
            {
                foreach (var (index, slot) in _placed.ToArray())
                {
                    if (index >= first && index < end) continue;
                    slot.Picture?.Show(false);
                    // Removing the focused button would move focus into the navigation rail.
                    if (slot.Button.FocusState != FocusState.Unfocused) continue;
                    _placed.Remove(index);
                    _canvas.Children.Remove(slot.View);
                }
                for (var i = first; i < end; i++) Get(i).Picture?.Show(true);
            }
            finally { _arranging = false; }
            if (_count > 0 && end >= _count - _columns) NearEnd?.Invoke();
        }

        private Cell Get(int index)
        {
            if (_placed.TryGetValue(index, out var current)) return current;
            var (slot, target, picture) = _page.Card(_card(index), _shape);
            slot.Height = EngineRowsPage.Size(_shape).Extent;
            var view = new Viewbox { Child = slot };
            Position(index, view);
            var cell = _placed[index] = new Cell(view, target, picture);
            _page.Follow(this, _key(index), target);
            _canvas.Children.Add(view);
            return cell;
        }

        public override int Find(object at)
        {
            foreach (var (index, cell) in _placed)
                if (ReferenceEquals(cell.Button, at)) return index;
            return -1;
        }

        public override void ReleasePictures()
        {
            foreach (var cell in _placed.Values) cell.Picture?.Show(false);
        }

        public override string? KeyAt(int stop) => stop >= 0 && stop < _count ? _key(stop) : null;

        // Virtualized cells are not in Line.Stops. Anchor the source menu
        // only to a live button without realizing any off-screen cards.
        public override Control? AtKey(string key)
        {
            foreach (var (index, cell) in _placed)
                if (index < _count && _key(index) == key && cell.Button.IsLoaded) return cell.Button;
            return null;
        }

        public override Control? Next(int stop, VirtualKey key)
        {
            var to = key switch
            {
                VirtualKey.Left => stop % _columns == 0 ? -1 : stop - 1,
                VirtualKey.Right => stop % _columns == _columns - 1 ? -1 : stop + 1,
                VirtualKey.Up => stop - _columns,
                _ => stop / _columns == (_count - 1) / _columns ? -1 : Math.Min(stop + _columns, _count - 1),
            };
            return At(to);
        }

        public override Control? Entry()
        {
            if (Remembered is { } key)
                for (var i = 0; i < _count; i++)
                    if (_key(i) == key) return At(i);
            return At(0);
        }

        public override FrameworkElement Shown(Control target) => target;

        private Button? At(int index)
        {
            if (index < 0 || index >= _count || _cell <= 0 || !_canvas.IsLoaded || !_page._artVisible) return null;
            var slot = Get(index);
            if (!slot.Button.IsLoaded) slot.View.UpdateLayout();
            return slot.Button;
        }
    }

    /// <param name="plain">A page without a picture: only the background, or a glow over it.</param>
    protected EngineRowsPage(double leading, double shadeDepth, string? seed = null, bool plain = false, UIElement? glow = null)
    {
        (Leading, _shadeDepth) = (leading, shadeDepth);
        Background = PlayerUi.Brush(ShellLayout.Background);
        _design.RenderTransform = _scale;
        Children.Add(_design);
        if (seed is not null) _design.Children.Add(new Border { Background = LegacyMediaPosterRail.NoCover(seed), IsHitTestVisible = false });
        if (glow is not null) Children.Insert(0, glow);
        if (!plain)
        {
            foreach (var picture in _pictures) _design.Children.Add(picture);
            _design.Children.Add(Shade(new(0, 0), new(1, 0), (0, 0x9907080B), (.32, 0x8007080B), (.65, 0x1F07080B), (1, 0x0007080B)));
            _design.Children.Add(Shade(new(0, 0), new(0, 1), (.4, 0x0007080B), (.66, 0xD907080B), (.82, 0xFF07080B)));
            _design.Children.Add(_shade);
        }
        Scroll = new ScrollViewer
        {
            Content = Column, IsTabStop = false, VerticalScrollBarVisibility = ScrollBarVisibility.Hidden, BringIntoViewOnFocusChange = false,
            HorizontalScrollMode = ScrollMode.Disabled, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, UseSystemFocusVisuals = false,
        };
        Scroll.ViewChanged += (_, _) =>
        {
            _shade.Opacity = Math.Clamp(Scroll.VerticalOffset / 500, 0, 1) * _shadeDepth;
            LoadVisible();
            Scrolled();
        };
        _design.Children.Add(Scroll);
        SizeChanged += (_, _) => Resize();
        long visibilityToken = 0;
        Loaded += (_, _) =>
        {
            visibilityToken = RegisterPropertyChangedCallback(VisibilityProperty, (_, _) => ShowArt(IsLoaded && Visibility == Visibility.Visible));
            Resize();
            ShowArt(Visibility == Visibility.Visible);
        };
        Unloaded += (_, _) =>
        {
            UnregisterPropertyChangedCallback(VisibilityProperty, visibilityToken);
            ShowArt(false);
        };
        Column.SizeChanged += (_, _) => LoadVisible();
        // The page scrolls itself (Reveal); a button that takes the focus while the page fills must not pull it down.
        Column.BringIntoViewRequested += (_, e) => e.Handled = true;
        AddHandler(PreviewKeyDownEvent, new KeyEventHandler((_, _) => _moved = true), true);
        AddHandler(PointerPressedEvent, new PointerEventHandler((_, _) => _moved = true), true);
    }

    /// <summary>
    /// The reader has used the page. Before that the focus only comes and goes as the page fills (XAML gives it to
    /// whatever is there first), and must not scroll the page or stay below its main button.
    /// </summary>
    private bool _moved;

    /// <summary>The page's size on the design canvas changed.</summary>
    protected abstract void Fit(double width, double height);

    protected virtual void Scrolled() { }

    protected virtual void Used(MediaCard card, CardPicture? picture, bool pointer) { }
    protected virtual void PointerLeftCard(MediaCard card) { }

    private void Resize()
    {
        if (ActualWidth < 1 || ActualHeight < 1) return;
        var k = ShellLayout.Scale(ActualWidth);
        _scale.ScaleX = _scale.ScaleY = k;
        double width = ActualWidth / k, height = ActualHeight / k;
        _design.Width = width;
        _design.Height = height;
        foreach (var picture in _pictures) (picture.Width, picture.Height) = (width, height);
        Fit(width, height);
        LoadVisible();
    }

    /// <summary>Something over the whole page (a panel); null-safe to take away with <see cref="Uncover"/>.</summary>
    protected void Cover(FrameworkElement view)
    {
        // Covered again while it was still going away: it comes back from where it is.
        if (!_design.Children.Contains(view)) _design.Children.Add(view);
        view.IsHitTestVisible = true;
        Surface(view).IsHitTestVisible = true;
        Mpv.Motion.PopIn(Surface(view), view);
    }

    /// <summary>The panel itself inside a cover: the last thing in it, over the dimmed page.</summary>
    private static UIElement Surface(FrameworkElement view) => view is Panel { Children.Count: > 0 } p ? p.Children[^1] : view;
    /// <summary>Something under what the page scrolls.</summary>
    protected void Under(FrameworkElement view) => _design.Children.Insert(0, view);
    /// <summary>Keep the same legibility gradients and scrolling controls over a video as over a still.</summary>
    protected void OverBackdrop(FrameworkElement view) => _design.Children.Insert(_design.Children.IndexOf(_pictures[^1]) + 1, view);
    protected void Uncover(FrameworkElement view) => Mpv.Motion.PopOut(Surface(view), () =>
    {
        if (!view.IsHitTestVisible) _design.Children.Remove(view);
    }, view);

    // ---- focus ----

    private static bool Usable(Control b) => b.Visibility == Visibility.Visible && b.IsEnabled;

    /// <summary>Back on the card a page was opened from.</summary>
    public bool FocusLast(FocusState state) =>
        _last is { IsLoaded: true, IsEnabled: true, XamlRoot: { } root } last &&
        ReferenceEquals(root, XamlRoot) && last.Focus(state) || FocusFirst(state);

    /// <summary>The page's first button or card. While the page has none yet it holds the focus itself, so that the navigation does not take it and open.</summary>
    public virtual bool FocusFirst(FocusState state)
    {
        if (_lines.OrderByDescending(l => l.Id == FirstLine).Select(l => l.Entry()).FirstOrDefault(e => e is not null) is { } entry) return entry.Focus(state);
        Scroll.IsTabStop = true;
        _held = state;
        return Scroll.Focus(FocusState.Programmatic);
    }

    private FocusState? _held;

    /// <summary>The first thing to reach is there: it takes the focus the page held for it.</summary>
    private void HandOver()
    {
        if (_held is not { } state) return;
        _held = null;
        if (XamlRoot is { } root && ReferenceEquals(FocusManager.GetFocusedElement(root), Scroll)) FocusFirst(state);
        if (_held is null) Scroll.IsTabStop = false;
    }

    /// <summary>The line that takes the focus when the page opens; the top one without.</summary>
    protected string? FirstLine { get; set; }

    /// <summary>Back from further down: to the top and its button. False when already there.</summary>
    public bool BackToTop(FocusState state)
    {
        if (Scroll.VerticalOffset < 1 && At().Line == 0) return false;
        Scroll.ChangeView(null, 0, null, !Motion);
        return FocusFirst(state);
    }

    private (int Line, int Stop) At()
    {
        if (XamlRoot is not { } root || FocusManager.GetFocusedElement(root) is not { } at) return (-1, -1);
        for (var i = 0; i < _lines.Count; i++)
            if (_lines[i].Find(at) is var j and >= 0) return (i, j);
        return (-1, -1);
    }

    /// <summary>Arrow keys: along a line, and between lines to the place last used there. False leaves the page (to the rail).</summary>
    public virtual bool Navigate(VirtualKey key)
    {
        if (_menu is { IsOpen: true } menu) return menu.Key(key);
        _moved = true;
        var (line, stop) = At();
        if (line < 0) return false;
        if (key is not (VirtualKey.Left or VirtualKey.Right or VirtualKey.Up or VirtualKey.Down)) return false;
        if (_lines[line].Next(stop, key) is { } next) return next.Focus(FocusState.Keyboard);
        if (key is VirtualKey.Left or VirtualKey.Right) return key == VirtualKey.Right;
        var way = key == VirtualKey.Up ? -1 : 1;
        for (var i = line + way; i >= 0 && i < _lines.Count; i += way)
            if (_lines[i].Entry() is { } entry) return entry.Focus(FocusState.Keyboard);
        return true;
    }

    // ---- a menu over the page ----

    private PlayerMenu? _menu;
    public virtual bool HasOverlay => MenuOpen;
    protected bool MenuOpen => _menu is { IsOpen: true };

    /// <summary>The stable context menu, at a button or (without one) where the pointer is.</summary>
    protected void OpenMenu(string title, Func<IReadOnlyList<PlayerMenuItem>> items, FrameworkElement by, Point? at = null, double? width = null)
    {
        if (_menu is null)
        {
            _menu = new PlayerMenu();
            _design.Children.Add(_menu);
            // Enter chooses in the menu, not on the button that opened it.
            PreviewKeyDown += (_, e) =>
            {
                if (_menu.IsOpen) e.Handled = _menu.Key(e.Key);
            };
        }
        var box = by.TransformToVisual(_design).TransformBounds(new Rect(0, 0, by.ActualWidth, by.ActualHeight));
        // A wide row's menu hangs at its right end, under the value it changes.
        if (width is { } w) box = new Rect(box.Right - w, box.Y, w, box.Height);
        _menu.Open(title, items, at is { } p ? new Rect(p.X, p.Y, 0, 0) : box, keyboard: by is Control { FocusState: FocusState.Keyboard }, width ?? 340);
    }

    protected Point PointOf(RightTappedRoutedEventArgs e) => e.GetPosition(_design);

    /// <summary>Back closes a menu or a panel first; false when there was none.</summary>
    public virtual bool Dismiss()
    {
        if (_menu is not { IsOpen: true } menu) return false;
        menu.Pop();
        return true;
    }

    // ---- lines ----

    // A page can be detached and mounted again on Back. Only the first layout
    // needs the starting position. Later loads must keep the user's last drag.
    protected static void SetInitialOffset(ScrollViewer row, double offset)
    {
        if (row.IsLoaded) row.ChangeView(offset, null, null, true);
        else row.Loaded += Once;
        void Once(object sender, RoutedEventArgs e)
        {
            row.Loaded -= Once;
            row.ChangeView(offset, null, null, true);
        }
    }

    /// <summary>Puts <paramref name="line"/> where the one of the same name was, or at the end; focus inside stays on the same thing.</summary>
    protected void Put(Line line, Panel into)
    {
        var old = _lines.FindIndex(l => l.Id == line.Id);
        var (at, stop) = At();
        var focused = old >= 0 && at == old ? _lines[old].KeyAt(stop) : null;
        var state = focused is not null && XamlRoot is { } root && FocusManager.GetFocusedElement(root) is Control selected
            ? selected.FocusState : FocusState.Programmatic;
        if (old >= 0)
        {
            line.Remembered = _lines[old].Remembered;
            if (_lines[old].Scroll is { } was && line.Scroll is { } now && _lines[old].KeyAt(0) == line.KeyAt(0))
            {
                var offset = was.HorizontalOffset;
                if (offset > 0) SetInitialOffset(now, offset);
            }
            if (!ReferenceEquals(_lines[old], line)) _lines[old].ReleasePictures();
            _lines[old] = line;
        }
        else _lines.Add(line);
        into.Children.Clear();
        into.Children.Add(line.View);
        foreach (var (key, target) in line.Stops) Follow(line, key, target);
        if (focused is not null)
        {
            var next = line.AtKey(focused) ?? line.Entry();
            if (next is null) FocusFirst(state);
            else if (next.IsLoaded) next.Focus(state);
            else
            {
                next.Loaded += Once;
                void Once(object sender, RoutedEventArgs e) { next.Loaded -= Once; next.Focus(state); }
            }
        }
        else if (!_moved && line.ToTop && at > 0 && line.Stops.Select(s => s.Target).FirstOrDefault(Usable) is { } main)
        {
            main.Loaded += Take;
            void Take(object sender, RoutedEventArgs e) { main.Loaded -= Take; if (!_moved) main.Focus(FocusState.Programmatic); }
        }
        if (_held is not null && line.Entry() is { } first)
        {
            if (first.IsLoaded) HandOver();
            else first.Loaded += (_, _) => HandOver();
        }
        LoadVisible();
    }

    protected void Follow(Line line, string key, Control target) => target.GotFocus += (_, _) =>
    {
        _last = target;
        line.Remembered = key;
        if (_moved && target.FocusState == FocusState.Keyboard) Reveal(line, target);
    };

    /// <summary>Takes a line away (nothing to show); focus inside goes to the first line.</summary>
    protected void RemoveRow(string id, Panel from)
    {
        var old = _lines.FindIndex(l => l.Id == id);
        var inside = old >= 0 && At().Line == old;
        if (old >= 0)
        {
            _lines[old].ReleasePictures();
            _lines.RemoveAt(old);
        }
        from.Children.Clear();
        if (inside) FocusFirst(FocusState.Programmatic);
    }

    /// <summary>Takes every line away: other things come in their place.</summary>
    protected void Clear()
    {
        foreach (var line in _lines) line.ReleasePictures();
        _lines.Clear();
        _last = null;
        Column.Children.Clear();
    }

    /// <summary>Lines are walked in the order they stand on the page.</summary>
    protected void Order(params string[] ids)
    {
        var positions = new Dictionary<string, int>(ids.Length, StringComparer.Ordinal);
        for (var i = 0; i < ids.Length; i++) positions.TryAdd(ids[i], i);
        _lines.Sort((a, b) => positions.GetValueOrDefault(a.Id, -1).CompareTo(positions.GetValueOrDefault(b.Id, -1)));
    }

    private void Reveal(Line line, Control target)
    {
        if (!IsLoaded || XamlRoot is not { } root || !target.IsLoaded || !ReferenceEquals(target.XamlRoot, root)
            || !ReferenceEquals(line.View.XamlRoot, root) || !ReferenceEquals(Column.XamlRoot, root)) return;
        if (line.Scroll is { } scroll && !ReferenceEquals(target, line.HeaderAction))
        {
            var box = target.TransformToVisual((UIElement)scroll.Content).TransformBounds(new Rect(0, 0, target.ActualWidth, target.ActualHeight));
            double left = box.Left, right = box.Right + Bleed;
            if (left < scroll.HorizontalOffset) scroll.ChangeView(Math.Max(0, left), null, null, !Motion);
            else if (right > scroll.HorizontalOffset + scroll.ViewportWidth) scroll.ChangeView(right - scroll.ViewportWidth, null, null, !Motion);
        }
        // A line chosen with the keys comes to about a third of the way down.
        var view = line.Shown(target);
        var top = view.TransformToVisual(Column).TransformPoint(new Point(0, 0)).Y;
        var to = line.ToTop ? 0 : Math.Clamp(top - (Scroll.ViewportHeight - view.ActualHeight) * 0.32, 0, Math.Max(0, Scroll.ScrollableHeight));
        if (Math.Abs(to - Scroll.VerticalOffset) >= 1) Scroll.ChangeView(null, to, null, !Motion);
    }

    private bool _artVisible;
    private MediaArt? _backdropArt;
    private CancellationTokenSource? _painting;
    private Storyboard? _crossfade;

    // Pages below a detail layer stay loaded but collapsed. Keep their scroll position
    // and files, not their decoded posters and full-screen textures.
    private void ShowArt(bool visible)
    {
        if (_artVisible == visible) return;
        _artVisible = visible;
        if (!visible)
        {
            _painting?.Cancel();
            EndFade();
            MediaArt.SetBackdrop(_pictures[_front], ref _backdrops[_front], null);
            _pictures[_front].Opacity = 0;
            foreach (var line in _lines) line.ReleasePictures();
            return;
        }
        if (_backdropArt is not null) Paint(_backdropArt);
        LoadVisible();
    }

    /// <summary>Only the screen and a short margin on either side hold decoded pictures.</summary>
    private void LoadVisible()
    {
        var height = _design.Height;
        if (double.IsNaN(height) || !_artVisible) return;
        foreach (var line in _lines)
        {
            if (line is Wall wall) { wall.UpdateVisible(); continue; }
            if (line.Pitch <= 0 || line.PictureCount == 0 || line.View.XamlRoot is not { } root ||
                !ReferenceEquals(root, Column.XamlRoot)) continue;
            var top = line.View.TransformToVisual(Column).TransformPoint(new Point(0, 0)).Y - Scroll.VerticalOffset;
            if (top > height + 480 || top + line.View.ActualHeight < -480)
            {
                line.ReleasePictures();
                continue;
            }
            var offset = line.Scroll?.HorizontalOffset ?? 0;
            var (first, end) = PlayerRules.VisibleCards(offset, _design.Width, line.Pitch, line.PictureCount);
            line.ShowRange(first, end);
        }
    }

    // ---- pieces ----

    private static Image Picture() => new() { Stretch = Stretch.UniformToFill, Opacity = 0, IsHitTestVisible = false };

    /// <summary>The picture behind the page; the one before fades out under it.</summary>
    protected void Paint(MediaArt? art, Task<MediaArt?>? fallback = null)
    {
        if (art == _backdropArt && art is not null &&
            (_painting is { IsCancellationRequested: false } || _pictures[_front].Source is not null)) return;
        _backdropArt = art;
        if (_artVisible) _ = PaintBackdrop(art, fallback);
    }

    private async Task PaintBackdrop(MediaArt? art, Task<MediaArt?>? fallback)
    {
        _painting?.Cancel();
        using var painting = new CancellationTokenSource();
        _painting = painting;
        try
        {
            var decoded = art is null ? null : await art.Decode(painting.Token);
            // A missing, slow or corrupt backdrop can still have a valid episode still or poster.
            // Reuse the card's successful file request without sharing ownership of its pixels.
            if (decoded is null && fallback is not null &&
                await fallback.WaitAsync(painting.Token) is { } card && card != art)
            {
                decoded = await card.Decode(painting.Token);
                if (!painting.IsCancellationRequested && decoded is not null) _backdropArt = card;
            }
            if (painting.IsCancellationRequested) { decoded?.Dispose(); return; }
            // Finish the old transition before reusing either image. A fast
            // switch must not let an old Completed handler clear the new one.
            if (_crossfade is not null) EndFade();
            var old = _pictures[_front];
            _front = 1 - _front;
            var next = _pictures[_front];
            MediaArt.SetBackdrop(next, ref _backdrops[_front], decoded);
            if (!Motion || (old.Source is null && decoded is null)) { EndFade(); return; }
            var board = _crossfade = new Storyboard();
            if (decoded is not null) Fade(next, 1);
            if (old.Source is not null) Fade(old, 0);
            board.Completed += Faded;
            board.Begin();

            void Fade(Image target, double to)
            {
                var fade = new DoubleAnimation { To = to, Duration = TimeSpan.FromMilliseconds(400) };
                Storyboard.SetTarget(fade, target);
                Storyboard.SetTargetProperty(fade, "Opacity");
                board.Children.Add(fade);
            }
        }
        catch (OperationCanceledException) when (painting.IsCancellationRequested) { }
        finally { if (ReferenceEquals(_painting, painting)) _painting = null; }
    }

    private void Faded(object? sender, object? args)
    {
        if (ReferenceEquals(sender, _crossfade)) EndFade();
    }

    private void EndFade()
    {
        if (_crossfade is { } board)
        {
            _crossfade = null;
            board.Completed -= Faded;
            board.Stop();
        }
        var old = _pictures[1 - _front];
        MediaArt.SetBackdrop(old, ref _backdrops[1 - _front], null);
        old.Opacity = 0;
        _pictures[_front].Opacity = _pictures[_front].Source is null ? 0 : 1;
    }

    protected static Border Shade(Point from, Point to, params (double Offset, uint Color)[] stops)
    {
        var brush = new LinearGradientBrush { StartPoint = from, EndPoint = to };
        foreach (var (offset, color) in stops) brush.GradientStops.Add(new GradientStop { Offset = offset, Color = PlayerUi.Argb(color) });
        return new Border { Background = brush, IsHitTestVisible = false };
    }

    protected static Button Bare(string name)
    {
        var button = new Button
        {
            Style = (Style)Application.Current.Resources["VioraShellChromeButton"], Padding = new Thickness(0), BorderThickness = new Thickness(0),
            MinWidth = 0, MinHeight = 0, UseSystemFocusVisuals = false, Background = PlayerUi.Brush(0),
            HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Stretch,
        };
        if (name.Length > 0) AutomationProperties.SetName(button, name);
        return button;
    }

    /// <summary>Calls <paramref name="paint"/> when the pointer or the keyboard comes and goes.</summary>
    protected static void Watch(Button button, Action<bool> paint)
    {
        var over = false;
        void Draw() => paint(button.IsEnabled && (over || button.FocusState == FocusState.Keyboard));
        button.PointerEntered += (_, _) => { over = true; Draw(); };
        button.PointerExited += (_, _) => { over = false; Draw(); };
        button.GotFocus += (_, _) => Draw();
        button.LostFocus += (_, _) => Draw();
        if (button.Content is Border face) Mpv.Motion.Soften(face);
        Draw();
        Mpv.Motion.Press(button);
    }

    /// <summary>The stable pill button: 76 high for the main action, 68 for the others. Without an action it is dim but still takes the focus.</summary>
    protected static Button Pill(string label, string? icon, Action? run, bool large = false)
    {
        var button = Bare(label);
        var words = PlayerUi.Text(large ? 26 : 24, bold: large);
        words.Text = label;
        double glyph = large ? 32 : 28, height = large ? 76 : 68;
        var mark = new Border { Width = glyph, Height = glyph };
        var line = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12, Children = { words } };
        if (icon is not null) line.Children.Insert(0, mark);
        var radius = new CornerRadius(height / 2);
        // Glass below, a white face that fades in over it, the words on top.
        var glass = new Border { CornerRadius = radius, BorderThickness = new Thickness(1) };
        var face = Mpv.Motion.Fading(new Border { CornerRadius = radius, Background = PlayerUi.Brush(0xFFFFFFFF), Opacity = 0 });
        var pill = new Border { Height = height, Padding = new Thickness(icon is null ? 32 : 28, 0, large ? 40 : 32, 0), Child = line };
        button.Content = new Grid { Height = height, Children = { glass, face, pill } };
        Watch(button, on =>
        {
            glass.Background = on && run is null ? PlayerUi.Brush(0x33FFFFFFu) : ShellWindow.ControlGlass;
            glass.BorderBrush = PlayerUi.Brush(on ? 0xFFFFFFFFu : 0x2EFFFFFFu);
            face.Opacity = on && run is not null ? 1 : 0;
            var ink = PlayerUi.Brush(run is null ? PlayerUi.TextTertiary : on ? PlayerUi.Ink : 0xFFFFFFFF);
            words.Foreground = ink;
            if (icon is not null) mark.Child = PlayerIcons.Create(icon, glyph, ink);
        });
        if (run is not null) button.Click += (_, _) => run();
        return button;
    }

    protected static void PillLabel(Button button, string text)
    {
        var label = (TextBlock)PillLine(button).Children[^1];
        if (label.Text == text) return;
        label.Text = text;
        AutomationProperties.SetName(button, text);
    }

    /// <summary>The icon and words of a <see cref="Pill"/>.</summary>
    protected static StackPanel PillLine(Button button) => (StackPanel)((Border)((Grid)button.Content).Children[^1]).Child;

    /// <summary>The stable round button, 68 across.</summary>
    protected static Button Round(string name, string icon, Action run)
    {
        var button = Bare(name);
        ToolTipService.SetToolTip(button, name);
        var disc = new Border { Width = 68, Height = 68, CornerRadius = new CornerRadius(34), BorderThickness = new Thickness(1), Background = ShellWindow.ControlGlass };
        var face = Mpv.Motion.Fading(new Border { Width = 68, Height = 68, CornerRadius = new CornerRadius(34), Background = PlayerUi.Brush(0xFFFFFFFF), Opacity = 0 });
        var mark = new Border { Width = 68, Height = 68 };
        button.Content = new Grid { Width = 68, Height = 68, Children = { disc, face, mark } };
        Watch(button, on =>
        {
            disc.BorderBrush = PlayerUi.Brush(on ? 0xFFFFFFFFu : 0x2EFFFFFFu);
            face.Opacity = on ? 1 : 0;
            mark.Child = PlayerIcons.Create(icon, 28, PlayerUi.Brush(on ? PlayerUi.Ink : 0xFFFFFFFF));
        });
        button.Click += (_, _) => run();
        return button;
    }

    /// <summary>A season or a resolution: 56 high, brighter when chosen.</summary>
    protected static Button Chip(string label, bool chosen, Action run)
    {
        var button = Bare(label);
        var words = PlayerUi.Text(22, bold: chosen);
        words.Text = label;
        words.MaxWidth = 268;
        var pill = new Border { Height = 56, CornerRadius = new CornerRadius(28), Padding = new Thickness(26, 0, 26, 0), Child = words };
        Mpv.Motion.Soften(pill);
        button.Content = pill;
        Watch(button, on =>
        {
            pill.Background = PlayerUi.Brush(on ? 0xFFFFFFFFu : chosen ? 0x33FFFFFFu : 0x0DFFFFFFu);
            words.Foreground = PlayerUi.Brush(on ? PlayerUi.Ink : 0xFFFFFFFF);
        });
        button.Click += (_, _) => run();
        return button;
    }

    /// <summary>A line whose things the page has placed itself.</summary>
    protected static Line Placed(string id, FrameworkElement view, IEnumerable<(string Key, Control Target)> stops, bool toTop = false)
    {
        var line = new Line(id, view) { ToTop = toTop };
        line.Stops.AddRange(stops);
        return line;
    }

    /// <summary>Buttons next to each other; they scroll sideways when the window is narrow.</summary>
    protected Line Buttons(string id, IEnumerable<(string Key, Control Target)> buttons, double gap = 18, bool toTop = false)
    {
        var items = new StackPanel { Orientation = Orientation.Horizontal, Spacing = gap, Margin = new Thickness(Leading, 0, Right, 0) };
        var scroll = Sideways(items);
        var line = new Line(id, new Grid { Children = { scroll } }) { Scroll = scroll, ToTop = toTop };
        BindRowInput(line.View, scroll, items);
        foreach (var (key, target) in buttons)
        {
            target.VerticalAlignment = VerticalAlignment.Center;
            items.Children.Add(target);
            line.Stops.Add((key, target));
        }
        return line;
    }

    // An X-only ScrollViewer converts vertical wheel input to horizontal motion.
    // Bypass just that viewer so the page keeps its native wheel speed and inertia.
    protected static void BindRowInput(FrameworkElement host, ScrollViewer row, StackPanel items)
    {
        BindMouseDrag(row, items);
        row.Background = null; // Let the page receive input outside the cards.
        PointerRoutedEventArgs? toPage = null;
        items.PointerWheelChanged += (_, e) =>
        {
            var wheel = e.GetCurrentPoint(items).Properties;
            if (wheel.IsHorizontalMouseWheel || wheel.MouseWheelDelta == 0) return;
            // As in FocusRow, Shift scrolls the row until it reaches that edge.
            if ((e.KeyModifiers & Windows.System.VirtualKeyModifiers.Shift) != 0 &&
                (wheel.MouseWheelDelta > 0 ? row.HorizontalOffset > 0 : row.HorizontalOffset < row.ScrollableWidth))
                return;
            toPage = e;
            e.Handled = true;
        };
        host.AddHandler(PointerWheelChangedEvent, new PointerEventHandler((_, e) =>
        {
            if (!ReferenceEquals(e, toPage)) return;
            toPage = null;
            e.Handled = false;
        }), handledEventsToo: true);
    }

    // Standalone strips also support mouse drags but retain native horizontal
    // wheel handling. Keep a click until the mouse actually travels along the row.
    protected static void BindMouseDrag(ScrollViewer row, StackPanel items)
    {
        items.Background = PlayerUi.Brush(0); // Include gaps between the cards.
        uint? pointer = null;
        Point start = default;
        double offset = 0;
        bool dragging = false;
        UIElement? pressed = null;
        void Reset()
        {
            pointer = null;
            pressed = null;
            dragging = false;
        }
        items.AddHandler(PointerPressedEvent, new PointerEventHandler((_, e) =>
        {
            if (e.Pointer.PointerDeviceType != Microsoft.UI.Input.PointerDeviceType.Mouse) return;
            var point = e.GetCurrentPoint(row);
            if (!point.Properties.IsLeftButtonPressed || row.ScrollableWidth <= 0) return;
            Reset();
            pointer = e.Pointer.PointerId;
            start = point.Position;
            offset = row.HorizontalOffset;
            for (var node = e.OriginalSource as DependencyObject; node != null && node != row; node = VisualTreeHelper.GetParent(node))
                if (node is Microsoft.UI.Xaml.Controls.Primitives.ButtonBase button) { pressed = button; break; }
        }), handledEventsToo: true);
        row.AddHandler(PointerMovedEvent, new PointerEventHandler((_, e) =>
        {
            if (pointer != e.Pointer.PointerId) return;
            var point = e.GetCurrentPoint(row);
            if (!point.Properties.IsLeftButtonPressed) { Reset(); return; }
            var dx = start.X - point.Position.X;
            if (!dragging)
            {
                if (Math.Abs(dx) < 6 || Math.Abs(dx) < Math.Abs(start.Y - point.Position.Y)) return;
                pressed?.ReleasePointerCapture(e.Pointer);
                pressed = null;
                if (!row.CapturePointer(e.Pointer)) { Reset(); return; }
                dragging = true;
            }
            e.Handled = true;
            row.ChangeView(Math.Clamp(offset + dx, 0, row.ScrollableWidth), null, null, true);
        }), handledEventsToo: true);
        row.AddHandler(PointerReleasedEvent, new PointerEventHandler((_, e) =>
        {
            if (pointer != e.Pointer.PointerId) return;
            if (dragging)
            {
                e.Handled = true;
                row.ReleasePointerCapture(e.Pointer);
            }
            Reset();
        }), handledEventsToo: true);
        row.PointerCanceled += (_, e) => { if (pointer == e.Pointer.PointerId) Reset(); };
        row.PointerCaptureLost += (_, e) => { if (pointer == e.Pointer.PointerId && ReferenceEquals(e.OriginalSource, row)) Reset(); };
        row.Unloaded += (_, _) => Reset();
    }

    protected static ScrollViewer Sideways(StackPanel items) => new()
    {
        Content = items, IsTabStop = false, HorizontalScrollMode = ScrollMode.Enabled, HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden,
        VerticalScrollMode = ScrollMode.Disabled, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled, BringIntoViewOnFocusChange = false,
    };

    protected static (double Width, double Height, double Radius, double Gap, double Extent) Size(MediaCardShape shape) => shape switch
    {
        MediaCardShape.Landscape => (400, 225, 16, 24, 301),
        MediaCardShape.Person => (160, 160, 80, 40, 228),
        MediaCardShape.Brand => (300, 170, 16, 24, 170),
        MediaCardShape.Source => (440, 220, 16, 24, 220),
        MediaCardShape.Library => (400, 225, 16, 24, 225),
        _ => (220, 330, 16, 24, 406),
    };

    protected static double HeightOf(MediaCardShape shape, bool titled = true) => (titled ? RowHeader : 0) + Size(shape).Extent + Bleed * 2;

    // Long seasons share native row gestures and keyboard navigation. Only the
    // viewport, its neighbours and a currently focused card own XAML elements.
    private sealed class EpisodeStrip(EngineRowsPage page, string id, FrameworkElement view, Canvas panel, MediaRow model)
        : Line(id, view)
    {
        private readonly Dictionary<int, (FrameworkElement Slot, Button Target, CardPicture? Load)> _visible = [];
        private bool _arranging;
        public override int PictureCount => model.Cards.Count;
        public override string? KeyAt(int index) => index >= 0 && index < PictureCount ? model.Cards[index].Key : null;
        public override int Find(object at)
        {
            foreach (var (index, cell) in _visible) if (ReferenceEquals(cell.Target, at)) return index;
            return -1;
        }
        public override Control? AtKey(string key)
        {
            for (var i = 0; i < PictureCount; i++) if (KeyAt(i) == key) return At(i);
            return null;
        }
        public override Control? Entry() => (Remembered is { } key ? AtKey(key) : null) ?? At(0);
        public override Control? Next(int stop, VirtualKey key) => key switch
        {
            VirtualKey.Left => At(stop - 1), VirtualKey.Right => At(stop + 1), _ => null,
        };
        private Button? At(int i)
        {
            if (i < 0 || i >= PictureCount) return null;
            if (!_visible.TryGetValue(i, out var cell))
            {
                var card = model.Cards[i];
                cell = _visible[i] = page.Card(card, model.Shape);
                Canvas.SetLeft(cell.Slot, Pitch * i);
                page.Follow(this, card.Key, cell.Target);
                panel.Children.Add(cell.Slot);
                if (!_arranging && panel.IsLoaded && !cell.Target.IsLoaded) cell.Slot.UpdateLayout();
            }
            return cell.Target;
        }
        public override void ShowRange(int first, int end)
        {
            if (_arranging) return;
            _arranging = true;
            try
            {
                foreach (var (index, cell) in _visible.ToArray())
                {
                    if (index >= first && index < end) continue;
                    cell.Load?.Show(false);
                    if (cell.Target.FocusState != FocusState.Unfocused) continue;
                    panel.Children.Remove(cell.Slot);
                    _visible.Remove(index);
                }
                for (var i = first; i < end; i++)
                {
                    At(i);
                    _visible[i].Load?.Show(true);
                }
            }
            finally { _arranging = false; }
        }
    }

    /// <summary>A titled row of cards.</summary>
    protected Line Cards(string id, MediaRow model, bool longSeason = false)
    {
        var size = Size(model.Shape);
        // Cards that went past the left edge do not show behind the navigation.
        var items = new StackPanel { Orientation = Orientation.Horizontal, Spacing = size.Gap, Margin = new Thickness(Bleed, Bleed, Right, Bleed) };
        var scroll = Sideways(items);
        scroll.Margin = new Thickness(Leading - Bleed, 0, 0, 0);
        var section = new StackPanel { Height = HeightOf(model.Shape, model.Title.Length > 0) };
        if (model.Title.Length > 0)
        {
            var heading = PlayerUi.Text(28, bold: true, color: 0xEBFFFFFF);
            heading.Text = model.Title;
            heading.Margin = new Thickness(Leading, 0, Right, 0);
            AutomationProperties.SetHeadingLevel(heading, Microsoft.UI.Xaml.Automation.Peers.AutomationHeadingLevel.Level2);
            section.Children.Add(heading);
        }
        section.Children.Add(scroll);
        BindRowInput(section, scroll, items);
        scroll.ViewChanged += (_, _) => LoadVisible();
        var pitch = size.Width + size.Gap;
        if (longSeason)
        {
            var canvas = new Canvas { Width = pitch * model.Cards.Count - size.Gap, Height = size.Extent };
            items.Children.Add(canvas);
            canvas.Loaded += (_, _) => LoadVisible();
            return new EpisodeStrip(this, id, section, canvas, model) { Scroll = scroll, Pitch = pitch };
        }
        var line = new Line(id, section) { Scroll = scroll, Pitch = pitch };
        foreach (var card in model.Cards)
        {
            var (slot, target, load) = Card(card, model.Shape);
            items.Children.Add(slot);
            line.Stops.Add((card.Key, target));
            line.Loads.Add(load);
        }
        return line;
    }

    private (FrameworkElement Slot, Button Target, CardPicture? Load) Card(MediaCard model, MediaCardShape shape)
    {
        var size = Size(shape);
        var picture = new Image { Stretch = shape == MediaCardShape.Brand ? Stretch.Uniform : Stretch.UniformToFill };
        var art = new Grid
        {
            Width = size.Width, Height = size.Height, CornerRadius = new CornerRadius(size.Radius),
            Background = shape == MediaCardShape.Brand ? PlayerUi.Brush(0xFFF2F2F5) : LegacyMediaPosterRail.NoCover(model.Key),
        };
        if (shape == MediaCardShape.Brand) picture.Margin = new Thickness(56, 48, 56, 48);
        art.Children.Add(picture);
        Action<bool>? drawn = null;
        if (model.Drawn is { } draw)
        {
            (var view, drawn) = draw();
            art.Background = PlayerUi.Brush(0);
            art.Children.Add(view);
        }
        TextBlock? over0 = null;
        if (shape == MediaCardShape.Library)
        {
            art.Children.Add(Shade(new(0, 0), new(0, 1), (0, 0), (1, 0xB3000000)));
            // The server's own cover has the name on it already.
            over0 = PlayerUi.Text(28, bold: true);
            over0.Text = model.Title;
            over0.VerticalAlignment = VerticalAlignment.Bottom;
            over0.Margin = new Thickness(24, 0, 24, 20);
            over0.Visibility = model.Picture is null ? Visibility.Visible : Visibility.Collapsed;
            art.Children.Add(over0);
        }
        if (shape == MediaCardShape.Poster && model.Resources is { } copies)
        {
            var words = PlayerUi.Text(14, bold: true, color: copies > 0 ? 0xFFB4F7CB : PlayerUi.TextSecondary);
            words.Text = copies > 0 ? $"{copies} 个资源" : "无资源";
            art.Children.Add(new Border
            {
                Child = words, Background = PlayerUi.Brush(copies > 0 ? 0xCC0E3A22 : 0xA6000000), CornerRadius = new CornerRadius(6), Padding = new Thickness(10, 3, 10, 3),
                BorderBrush = PlayerUi.Brush(copies > 0 ? 0x665BE38Au : 0x33FFFFFFu), BorderThickness = new Thickness(1),
                HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(12, 12, 0, 0), IsHitTestVisible = false,
            });
        }
        if (shape == MediaCardShape.Landscape)
        {
            art.Children.Add(Shade(new(0, 0), new(0, 1), (.5, 0), (1, 0x99000000)));
            if (model.Tag is { Length: > 0 } tag)
            {
                var words = PlayerUi.Text(16, color: 0xE6FFFFFF);
                words.Text = tag;
                words.MaxWidth = 260;
                var label = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children = { words } };
                if (model.Chosen) label.Children.Insert(0, PlayerIcons.Create(PlayerIcons.CheckCircle, 16, PlayerUi.Brush(0xE6FFFFFF)));
                art.Children.Add(new Border
                {
                    Child = label, Background = PlayerUi.Brush(0x8C101216), CornerRadius = new CornerRadius(6), Padding = new Thickness(10, 4, 10, 4),
                    HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(16, 14, 0, 0), IsHitTestVisible = false,
                });
            }
            if (model.Caption is { Length: > 0 } caption)
            {
                var words = PlayerUi.Text(18, color: 0xE0FFFFFF);
                words.Text = caption;
                words.HorizontalAlignment = HorizontalAlignment.Left;
                words.VerticalAlignment = VerticalAlignment.Bottom;
                words.Margin = new Thickness(16, 0, 0, 24);
                art.Children.Add(words);
            }
            if (model.Progress is { } progress)
                art.Children.Add(new Border
                {
                    Height = 4, CornerRadius = new CornerRadius(2), Background = PlayerUi.Brush(0x40FFFFFF), Margin = new Thickness(16, 0, 16, 12),
                    VerticalAlignment = VerticalAlignment.Bottom, IsHitTestVisible = false,
                    Child = new Border
                    {
                        CornerRadius = new CornerRadius(2), Background = PlayerUi.Brush(0xFFFFFFFF), HorizontalAlignment = HorizontalAlignment.Left,
                        Width = 368 * Math.Clamp(progress, 0, 1),
                    },
                });
        }
        var ring = new Border { CornerRadius = new CornerRadius(size.Radius), BorderBrush = PlayerUi.Brush(0xFFFFFFFF), BorderThickness = new Thickness(2), Opacity = 0, IsHitTestVisible = false };
        art.Children.Add(ring);

        var target = Bare(model.Title);
        target.Content = art;
        target.CornerRadius = new CornerRadius(size.Radius);
        AutomationProperties.SetHelpText(target, string.Join("，", new[] { model.Suffix, model.Subtitle, model.Caption }.Where(s => !string.IsNullOrEmpty(s))));
        var grow = new ScaleTransform();
        var frame = new Grid { RenderTransform = grow, RenderTransformOrigin = new Point(.5, .5), Children = { target }, HorizontalAlignment = HorizontalAlignment.Center };
        Button? quick = null;
        if (model.Play is { } play)
        {
            // Under the pointer: ▶ plays at once; the rest of the card does what the card does.
            quick = Bare("直接播放");
            quick.IsTabStop = false;
            quick.AllowFocusOnInteraction = false;
            quick.Width = quick.Height = 48;
            quick.CornerRadius = new CornerRadius(24);
            quick.Content = new Border { CornerRadius = new CornerRadius(24), Background = PlayerUi.Brush(0xFFFFFFFF), Child = PlayerIcons.Create(PlayerIcons.PlayArrow, 32, PlayerUi.Brush(PlayerUi.Ink)) };
            quick.HorizontalAlignment = HorizontalAlignment.Right;
            quick.VerticalAlignment = shape == MediaCardShape.Landscape ? VerticalAlignment.Top : VerticalAlignment.Bottom;
            quick.Margin = shape == MediaCardShape.Landscape ? new Thickness(0, 12, 14, 0) : new Thickness(0, 0, 12, 12);
            quick.Visibility = Visibility.Collapsed;
            quick.Click += (_, _) => play();
            frame.Children.Add(quick);
        }

        var slot = new StackPanel { Width = size.Width, Children = { frame } };
        if (shape == MediaCardShape.Person)
        {
            slot.Children.Add(Centered(model.Title, 20, 0xFFFFFFFF, 12));
            if (model.Subtitle is { Length: > 0 } role) slot.Children.Add(Centered(role, 16, PlayerUi.TextTertiary, 0));
        }
        else if (shape is MediaCardShape.Poster or MediaCardShape.Landscape)
        {
            var title = PlayerUi.Text(22, color: 0xE0FFFFFF);
            title.Text = model.Title;
            title.Margin = new Thickness(0, 12, 0, 0);
            if (model.Suffix is { Length: > 0 } suffix)
                title.Inlines.Add(new Microsoft.UI.Xaml.Documents.Run { Text = "  " + suffix, Foreground = PlayerUi.Brush(PlayerUi.TextTertiary) });
            slot.Children.Add(title);
            if (model.Subtitle is { Length: > 0 } line)
            {
                var sub = PlayerUi.Text(18, color: PlayerUi.TextTertiary);
                sub.Text = line;
                sub.Margin = new Thickness(0, 4, 0, 0);
                slot.Children.Add(sub);
            }
        }

        var load = model.Picture is null ? null : new CardPicture(picture, model.Picture, over0);
        var over = false;
        void Draw()
        {
            var on = over || target.FocusState == FocusState.Keyboard;
            ring.Opacity = on ? 1 : 0;
            drawn?.Invoke(on);
            if (quick is not null) quick.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
            Grow(grow, on ? 1.04 : 1);
        }
        // Only a real move counts: a page scrolling under a still pointer must not change anything.
        frame.PointerMoved += (_, e) =>
        {
            var at = e.GetCurrentPoint(null).Position;
            if (_pointer is { } last && Math.Abs(last.X - at.X) < 1 && Math.Abs(last.Y - at.Y) < 1) return;
            _pointer = at;
            if (over) return;
            over = true;
            Draw();
            // Pointer focus can survive an exit. Every real re-entry must renew the preview,
            // whereas restoring focus after a row refresh is not a new hover.
            Used(model, load, pointer: true);
            if (target.FocusState == FocusState.Unfocused) target.Focus(FocusState.Pointer);
        };
        void Leave()
        {
            if (!over) return;
            over = false;
            PointerLeftCard(model);
        }
        frame.PointerExited += (_, e) =>
        {
            // Returning to the exact same pixel is still a real move.
            if (!e.IsGenerated) _pointer = null;
            Leave();
            Draw();
        };
        if (model.Feature is not null) frame.Unloaded += (_, _) => Leave();
        target.GotFocus += (_, _) =>
        {
            Draw();
            if (target.FocusState == FocusState.Keyboard) Used(model, load, pointer: false);
        };
        target.LostFocus += (_, _) => Draw();
        target.Click += (_, _) => model.Open();
        if (model.Menu is { } menu) target.RightTapped += (_, e) => { e.Handled = true; menu(); };

        return (slot, target, load);

        static TextBlock Centered(string text, double size, uint color, double top)
        {
            var words = PlayerUi.Text(size, color: color);
            words.Text = text;
            words.TextAlignment = TextAlignment.Center;
            words.Margin = new Thickness(-10, top, -10, 0);
            return words;
        }
    }

    private void Grow(ScaleTransform transform, double to)
    {
        if (!Motion) return;
        var board = new Storyboard();
        foreach (var axis in new[] { "ScaleX", "ScaleY" })
        {
            var step = new DoubleAnimation { To = to, Duration = TimeSpan.FromMilliseconds(150), EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } };
            Storyboard.SetTarget(step, transform);
            Storyboard.SetTargetProperty(step, axis);
            board.Children.Add(step);
        }
        board.Begin();
    }

    /// <summary>「已经到底了」 between two lines.</summary>
    protected Grid End()
    {
        var words = PlayerUi.Text(20, color: PlayerUi.TextTertiary);
        words.Text = "已经到底了";
        words.Margin = new Thickness(20, 0, 20, 0);
        var line = new Grid { Height = 112, Padding = new Thickness(Leading, 48, Right, 24) };
        for (var i = 0; i < 3; i++)
        {
            line.ColumnDefinitions.Add(new ColumnDefinition { Width = i == 1 ? GridLength.Auto : new GridLength(1, GridUnitType.Star) });
            FrameworkElement part = i == 1 ? words : new Border { Height = 1, Background = PlayerUi.Brush(0x1FFFFFFF), VerticalAlignment = VerticalAlignment.Center };
            SetColumn(part, i);
            line.Children.Add(part);
        }
        return line;
    }
}
#endif
