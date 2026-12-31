#if VIORA_ENGINE
using System;
using System.Collections.Generic;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Shapes;
using Windows.System;

namespace Viora.WinUI.Mpv;

/// <summary>What <see cref="PlayerMenu"/> shows instead of rows: one view that handles its own keys.</summary>
internal interface IPlayerMenuPanel
{
    FrameworkElement View { get; }
    /// <summary>Asks the menu to rebuild, measure and place the panel again after a value changed.</summary>
    Action? Relayout { set; }
    /// <summary>Builds the content again with the current values.</summary>
    void Rebuild();
    /// <summary>Keys other than Esc / Back; true when used.</summary>
    bool Key(VirtualKey key);
    void ShowKeyboard();
}

/// <summary>
/// A popup panel with its controls inline (字幕): choices are cards, segmented buttons, swatches,
/// a slider and a stepper instead of submenus. Built again after every change, so it always shows
/// the current values. Keys: ↑↓ rows, ←→ change the value in place, Enter picks.
/// </summary>
internal sealed class PlayerControlPanel : IPlayerMenuPanel
{
    private const uint Hover = 0x14FFFFFF;

    private sealed class Row
    {
        public required Border View { get; init; }
        /// <summary>← / → : another value of the row, or a step of a slider.</summary>
        public Action<int>? Move { get; init; }
        public Action? Enter { get; init; }
        public uint Idle { get; init; }
    }

    private readonly Action<PlayerControlPanel> _build;
    private readonly StackPanel _rows = new() { Spacing = 0 };
    private readonly ScrollViewer _scroll;
    private readonly List<Row> _keys = [];
    private int _at = -1, _entry = -1;
    private bool _keyboard;

    public FrameworkElement View { get; }
    public Action? Relayout { private get; set; }

    public PlayerControlPanel(Action<PlayerControlPanel> build)
    {
        _build = build;
        _scroll = new ScrollViewer
        {
            Content = _rows, IsTabStop = false, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollMode = ScrollMode.Auto, HorizontalScrollMode = ScrollMode.Disabled,
            Padding = new Thickness(10, 10, 10, 4),
        };
        View = _scroll;
        Rebuild();
    }

    public bool Builds(Action<PlayerControlPanel> build) => _build == build;

    /// <summary>Shows the new values; the keyboard stays on the same row.</summary>
    public void Refresh()
    {
        if (Relayout is { } relayout) relayout();
        else Rebuild();
    }

    public void Rebuild()
    {
        _rows.Children.Clear();
        _keys.Clear();
        _entry = -1;
        _build(this);
        if (_keys.Count == 0) _at = -1;
        else if (_at >= _keys.Count) _at = _keys.Count - 1;
        Paint();
    }

    public void ShowKeyboard()
    {
        _keyboard = true;
        if (_at < 0 && _keys.Count > 0) _at = Math.Max(0, _entry);
        Paint();
    }

    public bool Key(VirtualKey key)
    {
        if (_keys.Count == 0) return true;
        if (!_keyboard) { ShowKeyboard(); if (key is VirtualKey.Up or VirtualKey.Down) return true; }
        switch (key)
        {
            case VirtualKey.Down: _at = (_at + 1) % _keys.Count; break;
            case VirtualKey.Up: _at = (_at - 1 + _keys.Count) % _keys.Count; break;
            case VirtualKey.Left: _keys[_at].Move?.Invoke(-1); return true;
            case VirtualKey.Right: _keys[_at].Move?.Invoke(1); return true;
            case VirtualKey.Enter or VirtualKey.Space: _keys[_at].Enter?.Invoke(); return true;
            default: return true;
        }
        Paint();
        _keys[_at].View.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = false });
        return true;
    }

    private void Paint()
    {
        for (int i = 0; i < _keys.Count; i++)
        {
            var on = _keyboard && i == _at;
            _keys[i].View.Background = PlayerUi.Brush(on ? Mix(_keys[i].Idle) : _keys[i].Idle);
        }
    }

    // The keyboard row is a little lighter than it would be at rest.
    private static uint Mix(uint idle) => idle == 0 ? 0x1AFFFFFFu : idle + 0x10000000u;

    private Border Add(UIElement child, Thickness margin, uint idle = 0, Action<int>? move = null, Action? enter = null, double radius = 14)
    {
        var view = new Border { Child = child, Margin = margin, CornerRadius = new CornerRadius(radius), Background = PlayerUi.Brush(idle) };
        _rows.Children.Add(view);
        if (move is not null || enter is not null) _keys.Add(new Row { View = view, Move = move, Enter = enter, Idle = idle });
        return view;
    }

    private static void Clickable(FrameworkElement view, Action run, Action<bool>? hover = null)
    {
        view.Tapped += (_, e) => { e.Handled = true; run(); };
        if (hover is null) return;
        view.PointerEntered += (_, _) => hover(true);
        view.PointerExited += (_, _) => hover(false);
        view.PointerCanceled += (_, _) => hover(false);
    }

    // ---- building blocks ----

    /// <summary>The panel's name, a grey line under it, and an optional pill on the right.</summary>
    public void Header(string title, string summary, string? pill = null, string? pillIcon = null, Action<FrameworkElement>? open = null)
    {
        var name = PlayerUi.Text(22, bold: true);
        name.Text = title;
        var small = PlayerUi.Text(14, color: PlayerUi.TextTertiary);
        small.Text = summary;
        var words = new StackPanel { Spacing = 2, Children = { name, small } };
        var line = new Grid { Margin = new Thickness(6, 2, 4, 12) };
        line.ColumnDefinitions.Add(new ColumnDefinition());
        line.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        line.Children.Add(words);
        Border? button = null;
        if (pill is not null && open is not null)
        {
            var label = PlayerUi.Text(15, color: 0xE6FFFFFF);
            label.Text = pill;
            var inside = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
            if (pillIcon is not null) inside.Children.Add(PlayerIcons.Create(pillIcon, 17, PlayerUi.Brush(0xE6FFFFFF)));
            inside.Children.Add(label);
            button = new Border
            {
                Child = inside, Padding = new Thickness(14, 8, 16, 8), CornerRadius = new CornerRadius(18), VerticalAlignment = VerticalAlignment.Center,
                Background = PlayerUi.Brush(0x14FFFFFF), BorderBrush = PlayerUi.Brush(0x1AFFFFFF), BorderThickness = new Thickness(1),
            };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(button, pill);
            var b = button;
            Clickable(button, () => open(b), on => b.Background = PlayerUi.Brush(on ? 0x29FFFFFFu : 0x14FFFFFFu));
            Grid.SetColumn(button, 1);
            line.Children.Add(button);
        }
        var b2 = button;
        Add(line, new Thickness(0), enter: b2 is null ? null : () => open!(b2), radius: 0);
    }

    /// <summary>One choice of several, as a card with a round radio mark.</summary>
    public void Choice(string label, string? meta, string? tag, bool on, Action pick)
    {
        var radio = new Grid { Width = 22, Height = 22, VerticalAlignment = VerticalAlignment.Center };
        radio.Children.Add(new Ellipse { Stroke = PlayerUi.Brush(on ? 0xFFFFFFFFu : 0x59FFFFFFu), StrokeThickness = 2 });
        if (on) radio.Children.Add(new Ellipse { Width = 10, Height = 10, Fill = PlayerUi.Brush(0xFFFFFFFF) });
        var name = PlayerUi.Text(18, bold: on, color: on ? 0xFFFFFFFF : 0xD9FFFFFF);
        name.Text = label;
        var words = new StackPanel { Spacing = 1, VerticalAlignment = VerticalAlignment.Center, Children = { name } };
        if (meta is { Length: > 0 })
        {
            var small = PlayerUi.Text(14, color: 0x73FFFFFF);
            small.Text = meta;
            words.Children.Add(small);
        }
        var line = new Grid { ColumnSpacing = 14, IsHitTestVisible = false };
        line.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        line.ColumnDefinitions.Add(new ColumnDefinition());
        line.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        line.Children.Add(radio);
        Grid.SetColumn(words, 1);
        line.Children.Add(words);
        if (tag is { Length: > 0 })
        {
            var badge = PlayerUi.Badge(tag, 0xCCFFFFFF);
            badge.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(badge, 2);
            line.Children.Add(badge);
        }
        var card = new Border
        {
            Child = line, Padding = new Thickness(14, 0, 14, 0), MinHeight = meta is { Length: > 0 } ? 62 : 52, CornerRadius = new CornerRadius(16),
            BorderThickness = new Thickness(1), BorderBrush = PlayerUi.Brush(on ? 0x2EFFFFFFu : 0),
        };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(card, label + (on ? "，已选" : ""));
        var idle = on ? 0x1CFFFFFFu : 0x08FFFFFFu;
        var row = Add(card, new Thickness(0, 0, 0, 8), idle, enter: pick, radius: 16);
        if (on && _entry < 0) _entry = _keys.Count - 1;
        card.Background = PlayerUi.Brush(0);
        Clickable(row, pick, h => row.Background = PlayerUi.Brush(h ? Mix(idle) : idle));
    }

    public void Divider() =>
        _rows.Children.Add(new Rectangle { Height = 1, Fill = PlayerUi.Brush(0x14FFFFFF), Margin = new Thickness(6, 8, 6, 8) });

    /// <summary>A group's small grey name.</summary>
    public void Caption(string text)
    {
        var name = PlayerUi.Text(14, color: PlayerUi.TextTertiary);
        name.Text = text;
        name.Margin = new Thickness(6, 4, 6, 2);
        _rows.Children.Add(name);
    }

    /// <summary>Entries side by side, three to a row; ←→ go through them like ↑↓.</summary>
    public void Tiles(IReadOnlyList<(string Label, Action<FrameworkElement> Run)> entries)
    {
        const int columns = 3;
        var grid = new Grid { ColumnSpacing = 8, RowSpacing = 8, Margin = new Thickness(4, 4, 4, 8) };
        for (int i = 0; i < columns; i++) grid.ColumnDefinitions.Add(new ColumnDefinition());
        for (int i = 0; i < entries.Count; i++)
        {
            var (label, run) = entries[i];
            if (i % columns == 0) grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var words = PlayerUi.Text(15, color: 0xE6FFFFFF);
            words.Text = label;
            words.HorizontalAlignment = HorizontalAlignment.Center;
            var tile = new Border { Child = words, Height = 40, CornerRadius = new CornerRadius(12), Background = PlayerUi.Brush(Hover) };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(tile, label);
            Clickable(tile, () => run(tile), h => tile.Background = PlayerUi.Brush(h ? 0x29FFFFFFu : Hover));
            Grid.SetRow(tile, i / columns);
            Grid.SetColumn(tile, i % columns);
            grid.Children.Add(tile);
            _keys.Add(new Row { View = tile, Idle = Hover, Enter = () => run(tile), Move = way =>
            {
                _at = Math.Clamp(_at + way, 0, _keys.Count - 1);
                Paint();
            } });
        }
        _rows.Children.Add(grid);
    }

    private Grid Setting(string label, UIElement control, uint labelColor = 0xB3FFFFFF)
    {
        var name = PlayerUi.Text(16, color: labelColor);
        name.Text = label;
        var line = new Grid { ColumnSpacing = 12, MinHeight = 50, Padding = new Thickness(6, 4, 6, 4) };
        line.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(86) });
        line.ColumnDefinitions.Add(new ColumnDefinition());
        line.Children.Add(name);
        Grid.SetColumn((FrameworkElement)control, 1);
        line.Children.Add(control);
        return line;
    }

    /// <summary>A few values side by side; the one in use is filled white.</summary>
    public sealed record Segment(string Text, bool On, Action Pick);

    public void Segments(string label, IReadOnlyList<Segment> options, uint labelColor = 0xB3FFFFFF)
    {
        var bar = new Grid
        {
            Background = PlayerUi.Brush(0x40000000), BorderBrush = PlayerUi.Brush(0x12FFFFFF), BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12), Padding = new Thickness(3), ColumnSpacing = 2,
        };
        var now = -1;
        for (int i = 0; i < options.Count; i++)
        {
            var (text, on, pick) = options[i];
            if (on) now = i;
            bar.ColumnDefinitions.Add(new ColumnDefinition());
            var words = PlayerUi.Text(15, bold: on, color: on ? PlayerUi.Ink : 0xA6FFFFFF);
            words.Text = text;
            words.HorizontalAlignment = HorizontalAlignment.Center;
            var cell = new Border
            {
                Child = words, Height = 34, CornerRadius = new CornerRadius(9), Background = PlayerUi.Brush(on ? 0xEBFFFFFFu : 0),
            };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(cell, $"{label} {text}{(on ? "，已选" : "")}");
            if (!on) Clickable(cell, pick, h => cell.Background = PlayerUi.Brush(h ? Hover : 0));
            Grid.SetColumn(cell, i);
            bar.Children.Add(cell);
        }
        Add(Setting(label, bar, labelColor), new Thickness(0), move: way =>
        {
            var next = Math.Clamp((now < 0 ? 0 : now) + way, 0, options.Count - 1);
            if (next != now) options[next].Pick();
        }, radius: 12);
    }

    /// <summary>Colour dots; the one in use has a white ring.</summary>
    public void Swatches(string label, IReadOnlyList<(uint Color, string Name, bool On, Action Pick)> options)
    {
        var dots = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12, VerticalAlignment = VerticalAlignment.Center };
        var now = -1;
        for (int i = 0; i < options.Count; i++)
        {
            var (color, name, on, pick) = options[i];
            if (on) now = i;
            var dot = new Ellipse { Width = 22, Height = 22, Fill = PlayerUi.Brush(color), Stroke = PlayerUi.Brush(0x33000000), StrokeThickness = 1 };
            var ring = new Border
            {
                Width = 32, Height = 32, CornerRadius = new CornerRadius(16), BorderThickness = new Thickness(2),
                BorderBrush = PlayerUi.Brush(on ? 0xFFFFFFFFu : 0), Background = PlayerUi.Brush(0), Child = dot,
            };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(ring, $"{label} {name}{(on ? "，已选" : "")}");
            ToolTipService.SetToolTip(ring, name);
            if (!on) Clickable(ring, pick, h => ring.BorderBrush = PlayerUi.Brush(h ? 0x66FFFFFFu : 0));
            dots.Children.Add(ring);
        }
        Add(Setting(label, dots), new Thickness(0), move: way =>
        {
            var next = Math.Clamp((now < 0 ? 0 : now) + way, 0, options.Count - 1);
            if (next != now) options[next].Pick();
        }, radius: 12);
    }

    /// <summary>A track with a white part and a round thumb. <paramref name="preview"/> while dragging, <paramref name="commit"/> on release.</summary>
    public void Slider(string label, double min, double max, double step, double value, Func<double, string> format,
        Action<double> preview, Action<double> commit)
    {
        var shown = PlayerUi.Text(15, color: 0x99FFFFFF, tabular: true);
        shown.Text = format(value);
        shown.HorizontalAlignment = HorizontalAlignment.Right;
        var fill = new Border { Height = 4, CornerRadius = new CornerRadius(2), Background = PlayerUi.Brush(0xE6FFFFFF), HorizontalAlignment = HorizontalAlignment.Left };
        var thumb = new Ellipse { Width = 18, Height = 18, Fill = PlayerUi.Brush(0xFFFFFFFF), HorizontalAlignment = HorizontalAlignment.Left };
        var track = new Grid { Height = 32, Background = PlayerUi.Brush(0), VerticalAlignment = VerticalAlignment.Center };
        track.Children.Add(new Border { Height = 4, CornerRadius = new CornerRadius(2), Background = PlayerUi.Brush(0x26FFFFFF) });
        track.Children.Add(fill);
        track.Children.Add(thumb);
        var current = value;
        void Show(double v)
        {
            current = v;
            var w = Math.Max(0, track.ActualWidth - 18);
            var at = max > min ? (v - min) / (max - min) : 0;
            fill.Width = Math.Max(0, at * w + 9);
            thumb.Margin = new Thickness(at * w, 0, 0, 0);
            shown.Text = format(v);
        }
        double At(PointerRoutedEventArgs e)
        {
            var x = e.GetCurrentPoint(track).Position.X - 9;
            var w = Math.Max(1, track.ActualWidth - 18);
            return Math.Clamp(min + Math.Round(x / w * (max - min) / step) * step, min, max);
        }
        track.SizeChanged += (_, _) => Show(current);
        var dragging = false;
        track.PointerPressed += (_, e) =>
        {
            e.Handled = true;
            dragging = track.CapturePointer(e.Pointer);
            Show(At(e));
            preview(current);
        };
        track.PointerMoved += (_, e) =>
        {
            if (!dragging) return;
            var v = At(e);
            if (v == current) return;
            Show(v);
            preview(v);
        };
        void Release(PointerRoutedEventArgs e)
        {
            if (!dragging) return;
            dragging = false;
            track.ReleasePointerCaptures();
            commit(current);
        }
        track.PointerReleased += (_, e) => { e.Handled = true; Release(e); };
        track.PointerCaptureLost += (_, e) => Release(e);
        track.Tapped += (_, e) => e.Handled = true;
        var control = new Grid { ColumnSpacing = 12 };
        control.ColumnDefinitions.Add(new ColumnDefinition());
        control.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(76) });
        control.Children.Add(track);
        Grid.SetColumn(shown, 1);
        control.Children.Add(shown);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(track, label);
        Add(Setting(label, control), new Thickness(0), move: way =>
        {
            var v = Math.Clamp(current + way * step, min, max);
            if (v == current) return;
            Show(v);
            commit(v);
        }, radius: 12);
    }

    /// <summary>− value +; Enter (or a click on the value) puts it back to zero.</summary>
    public void Stepper(string label, string value, Action<int> step, Action reset)
    {
        Border Button(string glyph, int way)
        {
            var text = PlayerUi.Text(20, color: 0xE6FFFFFF);
            text.Text = glyph;
            text.HorizontalAlignment = HorizontalAlignment.Center;
            var b = new Border { Child = text, Width = 44, Height = 34, CornerRadius = new CornerRadius(9), Background = PlayerUi.Brush(Hover) };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(b, way < 0 ? $"{label}减少" : $"{label}增加");
            Clickable(b, () => step(way), h => b.Background = PlayerUi.Brush(h ? 0x29FFFFFFu : Hover));
            return b;
        }
        var shown = PlayerUi.Text(15, bold: true, tabular: true);
        shown.Text = value;
        shown.HorizontalAlignment = HorizontalAlignment.Center;
        var middle = new Border { Child = shown, Background = PlayerUi.Brush(0) };
        ToolTipService.SetToolTip(middle, "点击恢复为 0");
        Clickable(middle, reset);
        var bar = new Grid
        {
            Background = PlayerUi.Brush(0x40000000), BorderBrush = PlayerUi.Brush(0x12FFFFFF), BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12), Padding = new Thickness(3),
        };
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        bar.ColumnDefinitions.Add(new ColumnDefinition());
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var minus = Button("−", -1);
        var plus = Button("+", 1);
        bar.Children.Add(minus);
        Grid.SetColumn(middle, 1);
        bar.Children.Add(middle);
        Grid.SetColumn(plus, 2);
        bar.Children.Add(plus);
        Add(Setting(label, bar), new Thickness(0), move: step, enter: reset, radius: 12);
    }

    /// <summary>On / off, with a grey line under the name.</summary>
    public void Toggle(string label, string? detail, bool on, Action flip)
    {
        var name = PlayerUi.Text(16, color: 0xE6FFFFFF);
        name.Text = label;
        var words = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center, Children = { name } };
        if (detail is { Length: > 0 })
        {
            var small = PlayerUi.Text(13, color: 0x73FFFFFF);
            small.Text = detail;
            words.Children.Add(small);
        }
        var knob = new Ellipse { Width = 20, Height = 20, Fill = PlayerUi.Brush(on ? PlayerUi.Ink : 0xFFFFFFFF), Margin = new Thickness(3), HorizontalAlignment = on ? HorizontalAlignment.Right : HorizontalAlignment.Left };
        var track = new Border
        {
            Width = 46, Height = 26, CornerRadius = new CornerRadius(13), Child = knob, VerticalAlignment = VerticalAlignment.Center,
            Background = PlayerUi.Brush(on ? 0xF2FFFFFFu : 0x33FFFFFFu),
        };
        var line = new Grid { MinHeight = 50, Padding = new Thickness(6, 4, 6, 4), ColumnSpacing = 12, IsHitTestVisible = false };
        line.ColumnDefinitions.Add(new ColumnDefinition());
        line.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        line.Children.Add(words);
        Grid.SetColumn(track, 1);
        line.Children.Add(track);
        Border? row = null;
        row = Add(line, new Thickness(0), move: _ => flip(), enter: flip, radius: 12);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(row, $"{label}，{(on ? "开" : "关")}");
        Clickable(row, flip, h => row.Background = PlayerUi.Brush(h ? Hover : 0));
    }

    /// <summary>An action with an icon; an arrow when it opens something.</summary>
    public void Command(string icon, string label, Action<FrameworkElement> run, bool opens = true)
    {
        var name = PlayerUi.Text(16, color: 0xE6FFFFFF);
        name.Text = label;
        var line = new Grid { MinHeight = 46, Padding = new Thickness(6, 0, 6, 0), ColumnSpacing = 12, IsHitTestVisible = false };
        line.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        line.ColumnDefinitions.Add(new ColumnDefinition());
        line.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var glyph = PlayerIcons.Create(icon, 20, PlayerUi.Brush(0xD9FFFFFF));
        line.Children.Add(glyph);
        Grid.SetColumn(name, 1);
        line.Children.Add(name);
        if (opens)
        {
            var arrow = PlayerIcons.Create(PlayerIcons.ChevronRight, 20, PlayerUi.Brush(0x66FFFFFF));
            Grid.SetColumn(arrow, 2);
            line.Children.Add(arrow);
        }
        Border? row = null;
        row = Add(line, new Thickness(0), enter: () => run(row!), radius: 12);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(row, label);
        Clickable(row, () => run(row), h => row.Background = PlayerUi.Brush(h ? Hover : 0));
    }

    /// <summary>A row at the bottom that opens a small menu beside it: name, value, arrow.</summary>
    public void Link(string label, string value, Action<FrameworkElement> open)
    {
        var name = PlayerUi.Text(16, color: 0xCCFFFFFF);
        name.Text = label;
        var now = PlayerUi.Text(15, color: 0x80FFFFFF);
        now.Text = value;
        now.MaxWidth = 220;
        var end = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2, Children = { now, PlayerIcons.Create(PlayerIcons.ChevronRight, 20, PlayerUi.Brush(0x66FFFFFF)) } };
        var line = new Grid { MinHeight = 48, Padding = new Thickness(6, 0, 6, 0), IsHitTestVisible = false };
        line.Children.Add(name);
        end.HorizontalAlignment = HorizontalAlignment.Right;
        end.VerticalAlignment = VerticalAlignment.Center;
        line.Children.Add(end);
        Border? row = null;
        row = Add(line, new Thickness(0), enter: () => open(row!), radius: 12);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(row, $"{label}，{value}");
        Clickable(row, () => open(row), h => row.Background = PlayerUi.Brush(h ? Hover : 0));
    }
}
#endif
