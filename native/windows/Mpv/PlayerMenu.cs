#if VIORA_ENGINE
using System;
using System.Collections.Generic;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
using Windows.System;

namespace Viora.WinUI.Mpv;

/// <summary>
/// One row: an action, or a submenu when <see cref="Items"/> is set. <see cref="ClosesAll"/>:
/// the action takes the screen over (a slider, a panel, a search), so no level stays open.
/// </summary>
internal sealed record PlayerMenuItem(string Label, string Icon, Action? Run = null)
{
    public string? Detail { get; init; }
    public string? Title { get; init; }
    public Func<IReadOnlyList<PlayerMenuItem>>? Items { get; init; }
    public bool ClosesAll { get; init; }
    /// <summary>One of several values: a tick in the icon column for the one in use, no icon.</summary>
    public bool? Ticked { get; init; }
    /// <summary>The setting's current value, dim at the end of the row instead of 「名称 · 值」.</summary>
    public string? Value { get; init; }
    /// <summary>Opens something else (a slider, a panel): an arrow, like a submenu.</summary>
    public bool Opens { get; init; }
    /// <summary>A group caption, not selectable; after other rows it starts with a thin line.</summary>
    public bool IsSection { get; init; }

    public static PlayerMenuItem Sub(string label, string icon, string title, Func<IReadOnlyList<PlayerMenuItem>> items, string? detail = null) =>
        new(label, icon) { Title = title, Items = items, Detail = detail };

    public static PlayerMenuItem Section(string label) => new(label, "") { IsSection = true };

    public static PlayerMenuItem Option(string label, bool on, Action run) => new(label, "", run) { Ticked = on };
}

/// <summary>
/// The stable app's compact popup menu (lib/ui/panels/context_menu.dart): 340 wide, below the
/// button that opened it, submenus beside their row. A pick in a submenu goes back to the menu
/// above, which shows the new value. Keys: ↑↓, Enter, → into a submenu, ← / Esc back.
/// </summary>
internal sealed class PlayerMenu : Grid
{
    private const double Edge = 16;
    private const double Gap = 10;
    private double _width = 340;
    private double _rootHeight;

    private sealed class Level
    {
        public required string Title { get; init; }
        public required Func<IReadOnlyList<PlayerMenuItem>> Build { get; init; }
        public required Grid Layer { get; init; }
        public required Func<Size, Point> Place { get; init; }
        public IReadOnlyList<PlayerMenuItem> Items { get; set; } = [];
        public List<Border> Rows { get; } = [];
        public ScrollViewer? Scroll { get; set; }
        public int Selected { get; set; } = -1;
        public double Width { get; init; }
        /// <summary>Instead of rows: a panel with its own controls (字幕).</summary>
        public IPlayerMenuPanel? Panel { get; init; }
        /// <summary>The border that holds <see cref="Panel"/>'s view now; emptied before the view moves to a new surface.</summary>
        public Border? Host { get; set; }
    }

    private readonly List<Level> _levels = [];

    public event Action? Closed;
    /// <summary>Over the player's video: the surfaces are frosted by the renderer instead of acrylic.</summary>
    public bool OverVideo { get; init; }
    public bool IsOpen => _levels.Count > 0;

    public void RefreshPanel(Action<PlayerControlPanel> build)
    {
        if (_levels.Count != 0 && _levels[^1].Panel is PlayerControlPanel panel && panel.Builds(build))
            panel.Refresh();
    }

    public PlayerMenu()
    {
        Visibility = Visibility.Collapsed;
        // A menu can have several levels anchored to rows in different
        // scrollers. After a resize the captured rectangles are obsolete.
        SizeChanged += (_, e) =>
        {
            if (IsOpen && e.PreviousSize.Width > 0 && e.PreviousSize.Height > 0) CloseAll();
        };
    }

    /// <summary>Below <paramref name="button"/> (above it when there is no room), or at a point when it is empty-sized.</summary>
    public void Open(string title, Func<IReadOnlyList<PlayerMenuItem>> items, Rect button, bool keyboard, double width = 340) =>
        Push(title, items, Anchor(button, width), keyboard);

    /// <summary>A panel with inline controls, placed like a menu below its button.</summary>
    public void OpenPanel(IPlayerMenuPanel panel, Rect button, bool keyboard, double width)
    {
        var place = Anchor(button, width);
        Push("", () => [], place, keyboard, panel);
    }

    /// <summary>A small menu beside <paramref name="anchor"/> (a row of the open panel); it closes back to the panel.</summary>
    public void OpenBeside(FrameworkElement anchor, string title, Func<IReadOnlyList<PlayerMenuItem>> items, bool keyboard = false, double beside = 340)
    {
        if (_levels.Count == 0) return;
        var at = anchor.TransformToVisual(this).TransformBounds(new Rect(0, 0, anchor.ActualWidth, anchor.ActualHeight));
        var menu = _levels[^1].Layer.Children.Count > 0 ? (FrameworkElement)_levels[^1].Layer.Children[0] : anchor;
        var whole = menu.TransformToVisual(this).TransformBounds(new Rect(0, 0, menu.ActualWidth, menu.ActualHeight));
        var width = _width;
        _width = beside;
        Push(title, items, size => new Point(whole.Right + 8 + size.Width > ActualWidth - Edge ? whole.Left - 8 - size.Width : whole.Right + 8, at.Top - 10), keyboard);
        _width = width;
    }

    private Func<Size, Point> Anchor(Rect button, double width)
    {
        CloseAll(notify: false);
        Visibility = Visibility.Visible;
        UpdateLayout(); // it was collapsed: its size places the menu
        _width = Math.Min(width, Math.Max(1, ActualWidth - 2 * Edge));
        var above = button.Top - Gap - Edge;
        // A tall panel stops below the player's title and clock while that leaves it enough room.
        if (OverVideo && button.Height > 0 && above > 700) above -= PlayerUi.SafeV + 64;
        var below = ActualHeight - Edge - button.Bottom - Gap;
        // A long list scrolls on the roomier side instead of covering its anchor.
        _rootHeight = button.Height > 0 ? Math.Max(above, below) : ActualHeight - 2 * Edge;
        return size =>
        {
            // The player's buttons are in the bottom bar: its panels stand centred over them.
            var x = OverVideo && button.Height > 0
                ? Math.Clamp(button.Left + (button.Width - size.Width) / 2, 0, Math.Max(0, ActualWidth - size.Width)) : button.Left;
            if (OverVideo && button.Height > 0 && size.Width <= ActualWidth - 2 * PlayerUi.SafeH) // in line with the timeline
                x = Math.Clamp(x, PlayerUi.SafeH, ActualWidth - PlayerUi.SafeH - size.Width);
            if (x + size.Width > ActualWidth - Edge) x = button.Right - size.Width;
            var y = button.Bottom + (button.Height > 0 ? Gap : 0);
            // Flip only for buttons. A right click stays at the pointer, clamped to the window in Fill.
            if (button.Height > 0 && size.Height > below && above > below)
                y = button.Top - Gap - size.Height;
            return new Point(x, y);
        };
    }

    private void Push(string title, Func<IReadOnlyList<PlayerMenuItem>> items, Func<Size, Point> place, bool keyboard, IPlayerMenuPanel? panel = null)
    {
        var layer = new Grid { Background = PlayerUi.Brush(0) };
        var level = new Level { Title = title, Build = items, Layer = layer, Place = place, Panel = panel, Width = _width };
        // A click beside a menu closes it, and only it.
        layer.PointerPressed += (_, e) =>
        {
            e.Handled = true;
            if (ReferenceEquals(e.OriginalSource, layer)) Pop();
        };
        layer.RightTapped += (_, e) => e.Handled = true;
        layer.DoubleTapped += (_, e) => e.Handled = true;
        layer.Tapped += (_, e) => e.Handled = true;
        _levels.Add(level);
        Children.Add(layer);
        if (panel is not null) panel.Relayout = () => { if (_levels.Contains(level)) Fill(level); };
        Fill(level);
        // The first level drops from its button; a level beside it slides in from the side.
        if (layer.Children.Count > 0)
            Motion.PopIn(layer.Children[0], rise: _levels.Count > 1 ? 0 : OverVideo ? 10 : -10, originY: OverVideo && _levels.Count == 1 ? 1 : 0);
        if (panel is not null) { if (keyboard) panel.ShowKeyboard(); }
        else if (keyboard) Select(level, Step(level, -1, 1));
    }

    private void Fill(Level level)
    {
        level.Items = level.Build();
        level.Rows.Clear();
        level.Layer.Children.Clear();
        if (level.Panel is { } panel)
        {
            panel.Rebuild();
            // The panel keeps one view for its whole life. A XAML element can only have one parent,
            // and FrameworkElement.Parent is not reliable once the old surface left the tree, so the
            // surface it sat in is remembered and emptied explicitly (else Border.Child throws E_INVALIDARG).
            if (level.Host is { } host) host.Child = null;
            if (panel.View.Parent is Border old) old.Child = null;
            level.Host = Place(level, panel.View, new Thickness(0), 22);
            return;
        }
        var rows = new StackPanel();
        for (int i = 0; i < level.Items.Count; i++) rows.Children.Add(Row(level, i));
        level.Scroll = new ScrollViewer
        {
            Content = rows, IsTabStop = false, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollMode = ScrollMode.Auto, HorizontalScrollMode = ScrollMode.Disabled,
        };
        var body = new Grid();
        body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        body.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        // Captions replace the menu's title when the rows come in groups.
        if (level.Title.Length > 0 && level.Items is not [{ IsSection: true }, ..])
        {
            var title = PlayerUi.Text(15, color: PlayerUi.TextTertiary);
            title.Text = level.Title;
            title.TextWrapping = TextWrapping.Wrap;
            title.MaxLines = 2;
            title.Margin = new Thickness(12, 8, 12, 6);
            body.Children.Add(title);
        }
        Grid.SetRow(level.Scroll, 1);
        body.Children.Add(level.Scroll);
        Place(level, body, new Thickness(6), 18);
        if (level.Selected >= 0) Select(level, Math.Min(level.Selected, level.Items.Count - 1));
    }

    /// <summary>Every popup's surface (menus, panels): the player's glass, measured and kept inside the window.</summary>
    private Border Place(Level level, UIElement body, Thickness padding, double radius)
    {
        var glass = PlayerUi.Popup(radius, padding, body);
        if (OverVideo) PlayerUi.Frost(glass);
        var width = level.Width > 0 ? level.Width : _width;
        glass.Width = width;
        var limit = ReferenceEquals(level, _levels[0]) ? _rootHeight : ActualHeight - 2 * Edge;
        glass.MaxHeight = Math.Min(Math.Max(100, limit), Math.Max(1, ActualHeight - 2 * Edge));
        glass.HorizontalAlignment = HorizontalAlignment.Left;
        glass.VerticalAlignment = VerticalAlignment.Top;
        level.Layer.Children.Add(glass);
        glass.Measure(new Size(width, glass.MaxHeight));
        var size = new Size(width, glass.DesiredSize.Height);
        var at = level.Place(size);
        glass.Margin = new Thickness(
            Math.Clamp(at.X, Edge, Math.Max(Edge, ActualWidth - size.Width - Edge)),
            Math.Clamp(at.Y, Edge, Math.Max(Edge, ActualHeight - size.Height - Edge)), 0, 0);
        return PlayerUi.PopupContent(glass);
    }

    private Border Row(Level level, int index)
    {
        var item = level.Items[index];
        if (item.IsSection) return Caption(level, item.Label, first: index == 0);
        var line = new Grid { ColumnSpacing = 12, IsHitTestVisible = false };
        line.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(22) });
        line.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        // Ticks and icons share one column, so every label starts at the same place.
        if (item.Ticked == true) line.Children.Add(PlayerIcons.Create(PlayerIcons.Check, 22, PlayerUi.Brush(0xFFFFFFFF)));
        else if (item.Ticked is null && item.Icon.Length > 0) line.Children.Add(PlayerIcons.Create(item.Icon, 21, PlayerUi.Brush(0xD9FFFFFF)));
        var label = PlayerUi.Text(18, bold: item.Ticked == true, color: item.Ticked == false ? 0xBFFFFFFF : 0xFFFFFFFF);
        label.Text = item.Label;
        FrameworkElement words = label;
        if (item.Detail is { } detail)
        {
            var small = PlayerUi.Text(14, color: PlayerUi.TextTertiary);
            small.Text = detail;
            words = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center, Children = { label, small } };
        }
        Grid.SetColumn(words, 1);
        line.Children.Add(words);
        // A zero-width third column still costs a 12 DIP gap. Simple pickers
        // measure only the check and the longest label, including its bold weight.
        if (item.Value is { Length: > 0 } || item.Items is not null || item.Opens)
        {
            line.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var end = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
            if (item.Value is { Length: > 0 } value)
            {
                var now = PlayerUi.Text(16, color: 0x80FFFFFF);
                now.Text = value;
                now.MaxWidth = 170;
                end.Children.Add(now);
            }
            if (item.Items is not null || item.Opens)
                end.Children.Add(PlayerIcons.Create(PlayerIcons.ChevronRight, 21, PlayerUi.Brush(0x66FFFFFF)));
            Grid.SetColumn(end, 2);
            line.Children.Add(end);
        }
        var row = new Border
        {
            Height = item.Detail is null ? 46 : 60, Padding = new Thickness(12, 0, 10, 0), CornerRadius = new CornerRadius(10),
            Background = PlayerUi.Brush(0), Child = line,
        };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(row,
            item.Label + (item.Value is { Length: > 0 } v ? "，" + v : "") + (item.Ticked == true ? "，已选" : ""));
        row.PointerEntered += (_, _) => Select(level, index, scroll: false);
        row.PointerExited += (_, _) => { if (level.Selected == index) Select(level, -1); };
        row.Tapped += (_, e) => { e.Handled = true; Activate(level, index, keyboard: false); };
        level.Rows.Add(row);
        return row;
    }

    /// <summary>A group's small grey name; a thin line above it separates it from the group before.</summary>
    private static Border Caption(Level level, string text, bool first)
    {
        var caption = PlayerUi.Text(15, color: PlayerUi.TextTertiary);
        caption.Text = text;
        caption.Margin = new Thickness(12, first ? 8 : 10, 12, 4);
        var stack = new StackPanel();
        if (!first) stack.Children.Add(new Border { Height = 1, Margin = new Thickness(10, 6, 10, 0), Background = PlayerUi.Brush(0x1AFFFFFF) });
        stack.Children.Add(caption);
        var row = new Border { Child = stack, IsHitTestVisible = false };
        level.Rows.Add(row);
        return row;
    }

    private static void Select(Level level, int index, bool scroll = true)
    {
        level.Selected = index;
        for (int i = 0; i < level.Rows.Count; i++)
            if (!level.Items[i].IsSection) level.Rows[i].Background = PlayerUi.Brush(i == index ? 0x1FFFFFFFu : 0);
        if (scroll && index >= 0 && index < level.Rows.Count)
            level.Rows[index].StartBringIntoView(new BringIntoViewOptions { AnimationDesired = false });
    }

    /// <summary>The next row the keyboard can land on, wrapping around and skipping captions.</summary>
    private static int Step(Level level, int from, int way)
    {
        var count = level.Items.Count;
        var i = from;
        for (int n = 0; n < count; n++)
        {
            i = i < 0 ? (way > 0 ? 0 : count - 1) : (i + way + count) % count;
            if (!level.Items[i].IsSection) return i;
        }
        return -1;
    }

    private void Activate(Level level, int index, bool keyboard)
    {
        if (_levels.Count == 0 || !ReferenceEquals(_levels[^1], level) || index < 0 || index >= level.Items.Count) return;
        var item = level.Items[index];
        if (item.IsSection) return;
        if (item.Items is { } items)
        {
            var row = level.Rows[index];
            // A keyboard shortcut may activate a freshly rebuilt row before layout.
            // A zero-sized row transforms to the window origin, not the menu.
            if (row.ActualWidth == 0 || row.ActualHeight == 0)
            {
                UpdateLayout();
                if (_levels.Count == 0 || !ReferenceEquals(_levels[^1], level) ||
                    row.ActualWidth == 0 || row.ActualHeight == 0 || !level.Rows.Contains(row)) return;
            }
            var at = row.TransformToVisual(this).TransformBounds(new Rect(0, 0, row.ActualWidth, row.ActualHeight));
            // Right of the row, or left of the whole menu when that doesn't fit.
            Push(item.Title ?? item.Label, items,
                size => new Point(at.Right + 6 + size.Width > ActualWidth - Edge ? at.Left - Edge - size.Width : at.Right + 6, at.Top - 10), keyboard);
            return;
        }
        if (item.ClosesAll) CloseAll();
        else Pop();
        var below = _levels.Count > 0 ? _levels[^1] : null;
        item.Run?.Invoke();
        // Show the new value in the level below. When the action opened something of its own (a panel,
        // another menu), that level was just built: building it a second time in the same tap is what
        // crashed 更多 → 弹幕 / 音轨 / 字幕.
        if (below is not null && _levels.Count > 0 && ReferenceEquals(_levels[^1], below)) Fill(below);
    }

    /// <summary>Closes the top level; the one below shows its new values.</summary>
    public void Pop()
    {
        if (_levels.Count == 0) return;
        var gone = _levels[^1].Layer;
        _levels.RemoveAt(_levels.Count - 1);
        gone.IsHitTestVisible = false;
        void Remove()
        {
            Children.Remove(gone);
            if (_levels.Count == 0 && Children.Count == 0) Visibility = Visibility.Collapsed;
        }
        if (gone.Children.Count > 0) Motion.PopOut(gone.Children[0], Remove); else Remove();
        if (_levels.Count > 0) Fill(_levels[^1]);
        else End(collapse: false);
    }

    public void CloseAll(bool notify = true)
    {
        if (_levels.Count == 0) return;
        _levels.Clear();
        Children.Clear();
        End(notify);
    }

    private void End(bool notify = true, bool collapse = true)
    {
        if (collapse) Visibility = Visibility.Collapsed;
        if (notify) Closed?.Invoke();
    }

#if DEBUG
    /// <summary>Taps the top level's row named <paramref name="label"/> as a pointer would (screenshot walk).</summary>
    internal bool ShotPick(string label)
    {
        if (_levels.Count == 0) return false;
        var top = _levels[^1];
        for (int i = 0; i < top.Items.Count; i++)
            if (!top.Items[i].IsSection && top.Items[i].Label == label) { Activate(top, i, keyboard: false); return true; }
        return false;
    }
#endif

    /// <summary>True when the menu used the key; it takes every navigation key while it is open.</summary>
    public bool Key(VirtualKey key)
    {
        if (_levels.Count == 0) return false;
        var top = _levels[^1];
        if (top.Panel is { } panel)
        {
            if (key is VirtualKey.Escape or VirtualKey.Back or VirtualKey.GoBack or VirtualKey.Application) Pop();
            else panel.Key(key);
            return true;
        }
        switch (key)
        {
            case VirtualKey.Down: Select(top, Step(top, top.Selected, 1)); break;
            case VirtualKey.Up: Select(top, Step(top, top.Selected, -1)); break;
            case VirtualKey.Enter: Activate(top, top.Selected, keyboard: true); break;
            case VirtualKey.Right when top.Selected >= 0 && top.Selected < top.Items.Count && top.Items[top.Selected].Items is not null:
                Activate(top, top.Selected, keyboard: true);
                break;
            case VirtualKey.Left or VirtualKey.Escape or VirtualKey.Back or VirtualKey.GoBack or VirtualKey.Application: Pop(); break;
        }
        return true;
    }
}
#endif
