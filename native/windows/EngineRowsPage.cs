#if VIORA_ENGINE
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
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
    private readonly Border _shade = new() { Background = PlayerUi.Brush(ShellLayout.Background), Opacity = 0, IsHitTestVisible = false };
    private readonly List<Line> _lines = [];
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
        public List<(string Key, Control Target)> Stops { get; } = [];
        public List<CardPicture?> Loads { get; } = [];
        private int _first, _end;

        public void ShowRange(int first, int end)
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

    /// <summary>Cards that fill the width in rows, built only near the screen (lib/ui/widgets/fill_grid.dart).</summary>
    protected sealed class Wall : Line
    {
        private readonly EngineRowsPage _page;
        private readonly MediaCardShape _shape;
        private readonly ItemsRepeater _items;
        private readonly UniformGridLayout _layout = new() { MinRowSpacing = 32, MinColumnSpacing = 24 };
        // The repeater asks for data, not an index. Give it cheap positions so
        // realizing a card never scans the entire library to find its ordinal.
        private sealed record Position(int Index);
        private ObservableCollection<Position> _positions = [];
        private Func<int, MediaCard> _card = null!;
        private Func<int, string> _key = null!;
        private readonly Dictionary<object, (int Index, CardPicture? Picture)> _placed = [];
        private double _cell;
        private int _columns = 1;

        /// <summary>The last rows are near: a page can ask for more.</summary>
        public Action? NearEnd { get; init; }
        public int Count => _positions.Count;

        public Wall(EngineRowsPage page, string id, MediaCardShape shape) : base(id, new ItemsRepeater())
        {
            (_page, _shape, _items) = (page, shape, (ItemsRepeater)View);
            _items.Layout = _layout;
            _items.VerticalCacheLength = 0.75;
            _items.Margin = new Thickness(page.Leading, 0, Right, 0);
            _items.ItemTemplate = new Factory(this);
            _items.ItemsSource = _positions;
        }

        /// <summary>Shows these cards; the ones that only go on after those there are added.</summary>
        public void Show(IReadOnlyList<MediaCard> cards)
        {
            var same = Count > 0 && cards.Count >= Count;
            for (var i = 0; same && i < Count; i++)
            {
                var c = _card(i);
                var next = cards[i];
                same = c.Key == next.Key && c.Subtitle == next.Subtitle && c.Title == next.Title &&
                    c.Caption == next.Caption && c.Progress == next.Progress && c.Resources == next.Resources;
            }
            if (same)
            {
                _card = i => cards[i];
                _key = i => cards[i].Key;
                while (Count < cards.Count) _positions.Add(new Position(Count));
                return;
            }
            Show(cards.Count, i => cards[i], i => cards[i].Key);
        }

        public void Show(int count, Func<int, MediaCard> card, Func<int, string> key)
        {
            var focused = _page.XamlRoot is { } root && FocusManager.GetFocusedElement(root) is Control at && Find(at) >= 0 ? at.FocusState : FocusState.Unfocused;
            _items.ItemsSource = null;
            (_card, _key) = (card, key);
            if (Count != count)
                _positions = new(Enumerable.Range(0, count).Select(i => new Position(i)));
            _items.ItemsSource = _positions;
            if (focused != FocusState.Unfocused) Entry()?.Focus(focused);
        }

        public void Fit(double width)
        {
            var (card, extent) = (EngineRowsPage.Size(_shape).Width, EngineRowsPage.Size(_shape).Extent);
            var room = Math.Max(card, width - _page.Leading - Right);
            var columns = Math.Max(1, (int)((room + 24) / (card + 24)));
            while ((room - 24 * (columns - 1)) / columns > card * 1.3) columns++;
            var cell = Math.Floor((room - 24 * (columns - 1)) / columns * 10) / 10 - .1;
            if (columns == _columns && Math.Abs(cell - _cell) < .2) return;
            (_columns, _cell) = (columns, cell);
            _layout.MaximumRowsOrColumns = columns;
            (_layout.MinItemWidth, _layout.MinItemHeight) = (cell, extent * cell / card);
            _items.ItemsSource = null;
            _items.ItemsSource = _positions;
        }

        public override int Find(object at) => _placed.TryGetValue(at, out var slot) ? slot.Index : -1;
        public override void ReleasePictures() => ShowPictures(false);
        public void ShowPictures(bool visible)
        {
            foreach (var slot in _placed.Values) slot.Picture?.Show(visible);
        }
        public override string? KeyAt(int stop) => stop >= 0 && stop < Count ? _key(stop) : null;

        public override Control? Next(int stop, VirtualKey key)
        {
            var to = key switch
            {
                VirtualKey.Left => stop % _columns == 0 ? -1 : stop - 1,
                VirtualKey.Right => stop % _columns == _columns - 1 ? -1 : stop + 1,
                VirtualKey.Up => stop - _columns,
                // The last row may be short.
                _ => stop / _columns == (Count - 1) / _columns ? -1 : Math.Min(stop + _columns, Count - 1),
            };
            return At(to);
        }

        public override Control? Entry()
        {
            if (Remembered is { } key)
                for (var i = 0; i < Count; i++)
                    if (_key(i) == key) return At(i);
            return At(0);
        }

        public override FrameworkElement Shown(Control target) => target;

        private Button? At(int index)
        {
            if (index < 0 || index >= Count || _cell <= 0 || !_items.IsLoaded || _items.XamlRoot is null ||
                _items.ItemsSourceView is not { } source || index >= source.Count) return null;
            try
            {
                var slot = (FrameworkElement)_items.GetOrCreateElement(index);
                slot.UpdateLayout();
                return slot.Tag is Button button && Find(button) == index ? button : null;
            }
            catch (Exception e) when (e.HResult == unchecked((int)0x80070490))
            {
                // A repeater re-layout can recycle the requested element during focus transfer.
                EngineTrial.AppLog.Fault("Wall.Focus", e);
                return null;
            }
        }

        private sealed class Factory(Wall wall) : IElementFactory
        {
            public UIElement GetElement(ElementFactoryGetArgs args)
            {
                var index = ((Position)args.Data).Index;
                var card = wall._card(index);
                var (slot, target, load) = wall._page.Card(card, wall._shape);
                slot.Height = EngineRowsPage.Size(wall._shape).Extent;
                var view = new Viewbox { Width = wall._cell, Child = slot, Tag = target, VerticalAlignment = VerticalAlignment.Top };
                wall._placed[target] = (index, load);
                wall._page.Follow(wall, wall._key(index), target);
                load?.Show(wall._page._artVisible);
                if (wall.NearEnd is not null && index >= wall.Count - wall._columns * 2)
                    wall._page.DispatcherQueue.TryEnqueue(() => { if (wall._items.IsLoaded) wall.NearEnd(); });
                return view;
            }

            public void RecycleElement(ElementFactoryRecycleArgs args)
            {
                if (args.Element is FrameworkElement { Tag: { } target } && wall._placed.Remove(target, out var slot))
                    slot.Picture?.Show(false);
            }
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
        Loaded += (_, _) => { Resize(); ShowArt(Visibility == Visibility.Visible); };
        Unloaded += (_, _) => ShowArt(false);
        RegisterPropertyChangedCallback(VisibilityProperty, (_, _) => ShowArt(IsLoaded && Visibility == Visibility.Visible));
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

    /// <summary>A card took the focus (keys or pointer).</summary>
    protected virtual void Used(MediaCard card) { }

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
    protected void Cover(FrameworkElement view) => _design.Children.Add(view);
    /// <summary>Something under what the page scrolls.</summary>
    protected void Under(FrameworkElement view) => _design.Children.Insert(0, view);
    protected void Uncover(FrameworkElement view) => _design.Children.Remove(view);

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
        var state = focused is null || old >= 0 && _lines[old] is Wall ? FocusState.Programmatic : _lines[old].Stops[stop].Target.FocusState;
        if (old >= 0)
        {
            line.Remembered = _lines[old].Remembered;
            if (_lines[old].Scroll is { } was && line.Scroll is { } now && _lines[old].Stops.FirstOrDefault().Key == line.Stops.FirstOrDefault().Key)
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
            var next = line.Stops.FirstOrDefault(s => s.Key == focused).Target ?? line.Stops.Select(s => s.Target).FirstOrDefault(Usable);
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

    private void Follow(Line line, string key, Control target) => target.GotFocus += (_, _) =>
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
    protected void Order(params string[] ids) => _lines.Sort((a, b) => Array.IndexOf(ids, a.Id).CompareTo(Array.IndexOf(ids, b.Id)));

    private void Reveal(Line line, Control target)
    {
        if (!IsLoaded || XamlRoot is not { } root || !target.IsLoaded || !ReferenceEquals(target.XamlRoot, root)
            || !ReferenceEquals(line.View.XamlRoot, root) || !ReferenceEquals(Column.XamlRoot, root)) return;
        if (line.Scroll is { } scroll)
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
    private int _paintTurn;

    // Pages below a detail layer stay loaded but collapsed. Keep their scroll position
    // and files, not their decoded posters and full-screen textures.
    private void ShowArt(bool visible)
    {
        if (_artVisible == visible) return;
        _artVisible = visible;
        if (!visible)
        {
            _paintTurn++;
            foreach (var picture in _pictures) picture.Source = null;
            foreach (var line in _lines) line.ReleasePictures();
            return;
        }
        if (_backdropArt is not null) Paint(_backdropArt);
        foreach (var wall in Walls) wall.ShowPictures(true);
        LoadVisible();
    }

    /// <summary>Only the screen and a short margin on either side hold decoded pictures.</summary>
    private void LoadVisible()
    {
        var height = _design.Height;
        if (double.IsNaN(height) || !_artVisible) return;
        foreach (var line in _lines)
        {
            if (line.Pitch <= 0 || line.Loads.Count == 0 || line.View.XamlRoot is not { } root ||
                !ReferenceEquals(root, Column.XamlRoot)) continue;
            var top = line.View.TransformToVisual(Column).TransformPoint(new Point(0, 0)).Y - Scroll.VerticalOffset;
            if (top > height + 480 || top + line.View.ActualHeight < -480)
            {
                line.ReleasePictures();
                continue;
            }
            var offset = line.Scroll?.HorizontalOffset ?? 0;
            var first = (int)Math.Max(0, offset / line.Pitch - 2);
            var end = (int)((offset + _design.Width) / line.Pitch) + 3;
            line.ShowRange(first, Math.Min(end, line.Loads.Count));
        }
    }

    // ---- pieces ----

    private static Image Picture() => new() { Stretch = Stretch.UniformToFill, Opacity = 0, IsHitTestVisible = false };

    /// <summary>The picture behind the page; the one before fades out under it.</summary>
    protected void Paint(MediaArt? art)
    {
        _backdropArt = art;
        if (_artVisible) _ = PaintBackdrop(art, ++_paintTurn);
    }

    private async Task PaintBackdrop(MediaArt? art, int turn)
    {
        var decoded = art is null ? null : await art.Decode();
        if (turn != _paintTurn) return;
        var old = _pictures[_front];
        _front = 1 - _front;
        var next = _pictures[_front];
        next.Source = decoded;
        Fade(next, decoded is null ? 0 : 1);
        Fade(old, 0);
    }

    private void Fade(Image element, double to)
    {
        var fade = new DoubleAnimation { To = to, Duration = TimeSpan.FromMilliseconds(Motion ? 400 : 0) };
        Storyboard.SetTarget(fade, element);
        Storyboard.SetTargetProperty(fade, "Opacity");
        var board = new Storyboard { Children = { fade } };
        // The animation can outlive its image. Do not capture a decoded bitmap in its callback.
        element.Tag = null;
        if (to == 0 && element.Source is not null)
        {
            var turn = _paintTurn;
            element.Tag = turn;
            board.Completed += (_, _) => { if (element.Tag is int id && id == turn) element.Source = null; };
        }
        board.Begin();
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
        Draw();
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
        var pill = new Border
        {
            Height = height, CornerRadius = new CornerRadius(height / 2), BorderThickness = new Thickness(1),
            Padding = new Thickness(icon is null ? 32 : 28, 0, large ? 40 : 32, 0), Child = line,
        };
        button.Content = pill;
        Watch(button, on =>
        {
            pill.Background = on ? PlayerUi.Brush(run is null ? 0x33FFFFFFu : 0xFFFFFFFFu) : ShellWindow.ControlGlass;
            pill.BorderBrush = PlayerUi.Brush(on ? 0xFFFFFFFFu : 0x2EFFFFFFu);
            var ink = PlayerUi.Brush(run is null ? PlayerUi.TextTertiary : on ? PlayerUi.Ink : 0xFFFFFFFF);
            words.Foreground = ink;
            if (icon is not null) mark.Child = PlayerIcons.Create(icon, glyph, ink);
        });
        if (run is not null) button.Click += (_, _) => run();
        return button;
    }

    /// <summary>The stable round button, 68 across.</summary>
    protected static Button Round(string name, string icon, Action run)
    {
        var button = Bare(name);
        ToolTipService.SetToolTip(button, name);
        var disc = new Border { Width = 68, Height = 68, CornerRadius = new CornerRadius(34), BorderThickness = new Thickness(1) };
        button.Content = disc;
        Watch(button, on =>
        {
            disc.Background = on ? PlayerUi.Brush(0xFFFFFFFFu) : ShellWindow.ControlGlass;
            disc.BorderBrush = PlayerUi.Brush(on ? 0xFFFFFFFFu : 0x2EFFFFFFu);
            disc.Child = PlayerIcons.Create(icon, 28, PlayerUi.Brush(on ? PlayerUi.Ink : 0xFFFFFFFF));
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

    /// <summary>A titled row of cards.</summary>
    protected Line Cards(string id, MediaRow model)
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
        var line = new Line(id, section) { Scroll = scroll, Pitch = size.Width + size.Gap };
        BindRowInput(section, scroll, items);
        foreach (var card in model.Cards)
        {
            var (slot, target, load) = Card(card, model.Shape);
            items.Children.Add(slot);
            line.Stops.Add((card.Key, target));
            line.Loads.Add(load);
        }
        scroll.ViewChanged += (_, _) => LoadVisible();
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
            if (target.FocusState == FocusState.Unfocused) target.Focus(FocusState.Pointer);
        };
        frame.PointerExited += (_, _) => { over = false; Draw(); };
        target.GotFocus += (_, _) =>
        {
            Draw();
            Used(model);
        };
        target.LostFocus += (_, _) => Draw();
        target.Click += (_, _) => model.Open();
        if (model.Menu is { } menu) target.RightTapped += (_, e) => { e.Handled = true; menu(); };

        return (slot, target, model.Picture is null ? null : new CardPicture(picture, model.Picture, over0));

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
