#if VIORA_ENGINE
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Viora.WinUI.Mpv;
using VirtualKey = Windows.System.VirtualKey;

namespace Viora.WinUI;

/// <summary>
/// The stable app's pages without a picture behind them (资源库, a server, a library, 收藏, 观看记录, 搜索, 下载,
/// 设置): a title line, then sections one under the other. A section is a panel of the page; what is in it is
/// put there with <see cref="EngineRowsPage.Put"/>, so it can change while the rest stays.
/// </summary>
internal abstract class EngineListPage : EngineRowsPage
{
    protected const uint Accent = 0xFFA9B6FF, Muted = 0x66FFFFFF, Good = 0xFF5BE38A, Warn = 0xFFFFC56B, Bad = 0xFFFF6B6B;

    private readonly List<string> _order = [];
    private double _width;

    protected EngineListPage(UIElement? glow = null, double bottom = 200) : base(ShellLayout.ContentLeft, 0, plain: true, glow: glow) =>
        Column.Padding = new Thickness(0, ShellLayout.PageTop, 0, bottom);

    /// <summary>For a page that places what it scrolls itself.</summary>
    protected EngineListPage(double leading) : base(leading, 0, plain: true) { }

    /// <summary>The page is on the screen for the first time.</summary>
    public virtual void Start() { }

    /// <summary>The page is on the screen again (back from a deeper one).</summary>
    public virtual void Return() { }

    protected double Room => Math.Max(400, _width - Leading - Right);

    protected override void Fit(double width, double height)
    {
        _width = width;
        foreach (var wall in Walls) wall.Fit(width);
    }

    /// <summary>A place for one line, below what is there already.</summary>
    protected StackPanel Section(string id, double top = 0)
    {
        var place = new StackPanel { Margin = new Thickness(0, top, 0, 0) };
        _order.Add(id);
        Column.Children.Add(place);
        return place;
    }

    protected void Set(StackPanel place, Line line)
    {
        Put(line, place);
        Order(_order.ToArray());
    }

    protected Wall NewWall(StackPanel place, string id, MediaCardShape shape)
    {
        var wall = new Wall(this, id, shape);
        if (_width > 0) wall.Fit(_width);
        Set(place, wall);
        return wall;
    }

    protected void AddMargin(FrameworkElement view, double top = 0, double bottom = 0) => view.Margin = new Thickness(Leading, top, Right, bottom);

    protected static TextBlock Words(string text, double size, uint color = 0xFFFFFFFF, bool bold = false, bool wrap = false)
    {
        var words = PlayerUi.Text(size, bold: bold, color: color);
        words.Text = text;
        if (wrap) words.TextWrapping = TextWrapping.Wrap;
        return words;
    }

    protected static TextBlock Title(string text)
    {
        var words = PlayerUi.Text(48, bold: true);
        words.Text = text;
        words.FontWeight = new() { Weight = 900 };
        words.CharacterSpacing = 42;
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetHeadingLevel(words, Microsoft.UI.Xaml.Automation.Peers.AutomationHeadingLevel.Level1);
        return words;
    }

    /// <summary>The title, a quiet note on its baseline and, at the right edge, <paramref name="right"/>.</summary>
    protected (Grid View, TextBlock Note) Header(string title, string note, double gap, double bottom, params Control[] right)
    {
        var words = Words(note, 20, PlayerUi.TextTertiary);
        words.Margin = new Thickness(gap, 12, 0, 0);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 16, HorizontalAlignment = HorizontalAlignment.Right };
        foreach (var b in right) buttons.Children.Add(b);
        var view = new Grid { MinHeight = 68, RowSpacing = 0 };
        view.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        view.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        view.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        view.ColumnDefinitions.Add(new ColumnDefinition());
        view.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var heading = Title(title);
        heading.MaxWidth = 1000;
        // Auto columns otherwise measure a long library name and all the sort
        // buttons at full width, pushing the last buttons beyond the viewport.
        void FitHeading()
        {
            var room = view.ActualWidth;
            if (room <= 0) return;
            var below = buttons.ActualWidth + 300 > room;
            SetRow(buttons, below ? 1 : 0);
            SetColumn(buttons, below ? 0 : 2);
            SetColumnSpan(buttons, below ? 3 : 1);
            buttons.Margin = new Thickness(0, below ? 12 : 0, 0, 0);
            var available = room - (below ? 0 : buttons.ActualWidth);
            heading.MaxWidth = Math.Clamp(available - Math.Min(200, available / 3), 0, 1000);
        }
        view.SizeChanged += (_, _) => FitHeading();
        buttons.SizeChanged += (_, _) => FitHeading();
        SetColumn(words, 1);
        SetColumn(buttons, 2);
        view.Children.Add(heading);
        view.Children.Add(words);
        view.Children.Add(buttons);
        AddMargin(view, bottom: bottom);
        return (view, words);
    }

    /// <summary>The empty state every page shares: an icon in a ring, a line, an explanation.</summary>
    protected FrameworkElement Hint(string icon, string title, string text, double top = 0)
    {
        var about = Words(text, 22, PlayerUi.TextTertiary, wrap: true);
        about.TextAlignment = TextAlignment.Center;
        about.LineHeight = 35;
        var head = Words(title, 32, bold: true, wrap: true);
        head.TextAlignment = TextAlignment.Center;
        head.Margin = new Thickness(0, 28, 0, 12);
        return new StackPanel
        {
            MaxWidth = 720, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(Leading, top, Right, 0),
            Children =
            {
                new Border
                {
                    Width = 120, Height = 120, CornerRadius = new CornerRadius(60), Background = PlayerUi.Brush(0x0FFFFFFF),
                    BorderBrush = PlayerUi.Brush(0x14FFFFFF), BorderThickness = new Thickness(1), HorizontalAlignment = HorizontalAlignment.Center,
                    Child = PlayerIcons.Create(icon, 56, PlayerUi.Brush(PlayerUi.TextTertiary)),
                },
                head, about,
            },
        };
    }

    /// <summary>Cards still on their way: the same places, empty.</summary>
    protected FrameworkElement Waiting(MediaCardShape shape, int rows)
    {
        var (width, height, radius, gap, extent) = Size(shape);
        var all = new StackPanel { Spacing = 32, Margin = new Thickness(Leading, 0, 0, 0) };
        for (var r = 0; r < rows; r++)
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = gap, Height = extent };
            for (var x = 0.0; x < 2240 - Leading; x += width + gap)
                row.Children.Add(new Border { Width = width, Height = height, CornerRadius = new CornerRadius(radius), Background = PlayerUi.Brush(0x0DFFFFFF), VerticalAlignment = VerticalAlignment.Top });
            all.Children.Add(row);
        }
        return all;
    }

    /// <summary>What went wrong, and 重试.</summary>
    protected Line Failure(string id, string text, Action retry)
    {
        var words = Words(text, 22, Bad, wrap: true);
        var again = Pill("重试", PlayerIcons.Refresh, retry);
        again.HorizontalAlignment = HorizontalAlignment.Left;
        var view = new StackPanel { Spacing = 20, Margin = new Thickness(Leading, 12, Right, 0), Children = { words, again } };
        return Placed(id, view, [("retry", again)]);
    }

    /// <summary>A small pill: a filter (white when chosen) or, with an icon, something to run again.</summary>
    protected static Button SmallChip(string label, bool chosen, Action run, string? icon = null)
    {
        var button = Bare(label);
        var words = Words(label, 18, bold: chosen);
        words.MaxWidth = 360;
        var mark = new Border();
        var line = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { words } };
        if (icon is not null) line.Children.Insert(0, mark);
        var pill = new Border { CornerRadius = new CornerRadius(22), Padding = new Thickness(18, 9, 18, 9), BorderThickness = new Thickness(1), Child = line };
        button.Content = pill;
        Watch(button, on =>
        {
            pill.Background = PlayerUi.Brush(chosen ? 0xFFFFFFFFu : on ? 0x29FFFFFFu : 0x14FFFFFFu);
            pill.BorderBrush = PlayerUi.Brush(chosen || button.FocusState == FocusState.Keyboard ? 0xFFFFFFFFu : 0x1FFFFFFFu);
            var ink = PlayerUi.Brush(chosen ? ShellLayout.Background : on ? 0xFFFFFFFF : 0xCCFFFFFF);
            words.Foreground = ink;
            if (icon is not null) mark.Child = PlayerIcons.Create(icon, 18, ink);
        });
        button.Click += (_, _) => run();
        return button;
    }

    // ---- a question over the page ----

    private (FrameworkElement View, Button No, Button Yes, TaskCompletionSource<bool> Answer, Control? Back)? _asked;

    /// <summary>The stable confirm dialog. Esc and a click beside it are 取消.</summary>
    protected Task<bool> Ask(string title, string message, string confirm, string icon, bool dangerous = false)
    {
        Answer(false);
        var answer = new TaskCompletionSource<bool>();
        var back = XamlRoot is { } root ? FocusManager.GetFocusedElement(root) as Control : null;
        var no = Pill("取消", null, () => Answer(false));
        var yes = Pill(confirm, icon, () => Answer(true));
        if (dangerous) Redden(yes, icon, confirm);
        var text = Words(message, 20, PlayerUi.TextSecondary, wrap: true);
        text.LineHeight = 30;
        text.Margin = new Thickness(0, 12, 0, 32);
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 16, HorizontalAlignment = HorizontalAlignment.Right, Children = { no, yes } };
        SetRow(actions, 1);
        var panel = new Border
        {
            MaxWidth = 640, Margin = new Thickness(24), CornerRadius = new CornerRadius(24), Background = PlayerUi.Brush(0xF2171920), BorderBrush = PlayerUi.Brush(0x14FFFFFF), BorderThickness = new Thickness(1),
            Padding = new Thickness(40, 36, 40, 32), VerticalAlignment = VerticalAlignment.Center,
            Child = new Grid
            {
                RowDefinitions = { new RowDefinition(), new RowDefinition { Height = GridLength.Auto } },
                Children =
                {
                    new ScrollViewer
                    {
                        Content = new StackPanel { Children = { Words(title, 32, bold: true, wrap: true), text } },
                        IsTabStop = false, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollMode = ScrollMode.Disabled,
                    },
                    actions,
                },
            },
        };
        var cover = new Grid { Background = PlayerUi.Brush(0x8C07080B), Children = { panel }, TabFocusNavigation = KeyboardNavigationMode.Cycle };
        cover.Tapped += (_, e) => { if (ReferenceEquals(e.OriginalSource, cover)) Answer(false); };
        cover.RightTapped += (_, e) => e.Handled = true;
        _asked = (cover, no, yes, answer, back);
        Cover(cover);
        DialogChanged?.Invoke();
        no.Loaded += (_, _) => no.Focus(back?.FocusState == FocusState.Keyboard ? FocusState.Keyboard : FocusState.Programmatic);
        return answer.Task;
    }

    private static void Redden(Button button, string icon, string label)
    {
        var pill = (Border)button.Content;
        var line = (StackPanel)pill.Child;
        void Draw()
        {
            var on = button.FocusState == FocusState.Keyboard;
            var ink = PlayerUi.Brush(on ? 0xFFC62828 : Bad);
            ((TextBlock)line.Children[1]).Foreground = ink;
            ((Border)line.Children[0]).Child = PlayerIcons.Create(icon, 28, ink);
        }
        // After the pill has drawn itself.
        button.PointerEntered += (_, _) => { Draw(); };
        button.PointerExited += (_, _) => Draw();
        button.GotFocus += (_, _) => Draw();
        button.LostFocus += (_, _) => Draw();
        Draw();
    }

    private void Answer(bool yes)
    {
        if (_asked is not { } asked) return;
        _asked = null;
        Uncover(asked.View);
        DialogChanged?.Invoke();
        if (asked.Back is not { XamlRoot: not null } back || !back.Focus(FocusState.Programmatic)) FocusFirst(FocusState.Programmatic);
        asked.Answer.TrySetResult(yes);
    }

    // ---- a form over the page ----

    private sealed record OpenForm(FrameworkElement View, StackPanel Rows, ScrollViewer Scroll, List<IReadOnlyList<Control>> Stops, Control? Back, Action? Closed);
    private OpenForm? _form;
    private bool _saving;

    /// <summary>One row of a form: what it looks like and what the keys reach in it, left to right.</summary>
    protected sealed record FormRow(FrameworkElement View, params Control[] Stops)
    {
        public double Gap { get; init; } = 20;
        public static implicit operator FormRow(EngineForm.Field field) => new(field.View, field.Stops.ToArray());
        public static implicit operator FormRow(EngineForm.Toggle toggle) => new(toggle.View, toggle.View);
        /// <summary>Two boxes side by side.</summary>
        public static FormRow Pair(EngineForm.Field left, EngineForm.Field right)
        {
            var row = new Grid { ColumnSpacing = 20 };
            row.ColumnDefinitions.Add(new ColumnDefinition());
            row.ColumnDefinitions.Add(new ColumnDefinition());
            SetColumn(right.View, 1);
            row.Children.Add(left.View);
            row.Children.Add(right.View);
            return new FormRow(row, left.Stops.Concat(right.Stops).ToArray());
        }
    }

    /// <summary>
    /// The stable form dialog. It stays open when <paramref name="save"/> gives false; Esc and a click beside it are 取消.
    /// </summary>
    protected void OpenFormDialog(string title, string? about, IReadOnlyList<FormRow> rows, Func<Task<bool>> save, string saveLabel = "保存", Action? closed = null)
    {
        Button? yes = null;
        async void Save()
        {
            if (_saving || _form is not { } mine) return;
            _saving = true;
            PillLabel(yes!, "保存中…");
            var done = false;
            try { done = await save(); }
            catch (Exception e) when (e is not OutOfMemoryException) { Say(EngineTrial.EngineTrialSession.Describe(e)); }
            finally
            {
                _saving = false;
                PillLabel(yes!, saveLabel);
            }
            if (done && ReferenceEquals(_form, mine)) CloseForm();
        }
        var no = Pill("取消", null, CloseForm);
        yes = Pill(saveLabel, PlayerIcons.Check, Save);
        ShowForm(title, about, rows, [no, yes], 920, closed, new Thickness(40, 36, 40, 32));
        foreach (var box in rows.SelectMany(r => r.Stops)) box.KeyDown += (_, e) =>
        {
            if (e.Key == VirtualKey.Enter && box is TextBox or PasswordBox) { e.Handled = true; Save(); }
        };
    }

    /// <summary>A short line at the bottom of the window.</summary>
    protected virtual void Say(string text) { }

    protected void ShowForm(string? title, string? about, IReadOnlyList<FormRow> rows, IReadOnlyList<Button> buttons, double width, Action? closed, Thickness padding, FrameworkElement? footer = null)
    {
        CloseForm();
        var back = XamlRoot is { } root ? FocusManager.GetFocusedElement(root) as Control : null;
        var body = new StackPanel();
        var stops = new List<IReadOnlyList<Control>>();
        AddRows(body, stops, rows);
        var scroll = new ScrollViewer { Content = body, IsTabStop = false, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollMode = ScrollMode.Disabled };
        var inside = new Grid { RowDefinitions = { new RowDefinition { Height = GridLength.Auto }, new RowDefinition(), new RowDefinition { Height = GridLength.Auto } } };
        var head = new StackPanel { Spacing = 10, Margin = new Thickness(0, 0, 0, title is null ? 0 : 28) };
        if (title is not null) head.Children.Add(Words(title, 32, bold: true, wrap: true));
        if (about is not null)
        {
            var words = Words(about, 20, PlayerUi.TextSecondary, wrap: true);
            words.LineHeight = 30;
            head.Children.Add(words);
        }
        inside.Children.Add(head);
        SetRow(scroll, 1);
        inside.Children.Add(scroll);
        if (buttons.Count > 0)
        {
            var line = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 16, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 32, 0, 0) };
            foreach (var b in buttons) line.Children.Add(b);
            var bottom = footer is null ? line : new StackPanel { Children = { footer, line } };
            SetRow(bottom, 2);
            inside.Children.Add(bottom);
            stops.Add(buttons);
        }
        var panel = new Border
        {
            MaxWidth = width, Margin = new Thickness(24, 60, 24, 60), CornerRadius = new CornerRadius(24), Background = PlayerUi.Brush(0xF2171920),
            BorderBrush = PlayerUi.Brush(0x14FFFFFF), BorderThickness = new Thickness(1), Padding = padding,
            VerticalAlignment = VerticalAlignment.Center, Child = inside,
        };
        var cover = new Grid { Background = PlayerUi.Brush(0x8C07080B), Children = { panel }, TabFocusNavigation = KeyboardNavigationMode.Cycle };
        cover.Tapped += (_, e) => { if (ReferenceEquals(e.OriginalSource, cover)) CloseForm(); };
        cover.RightTapped += (_, e) => e.Handled = true;
        _form = new OpenForm(cover, body, scroll, stops, back, closed);
        Cover(cover);
        DialogChanged?.Invoke();
        var first = stops.SelectMany(s => s).FirstOrDefault();
        if (first is not null) first.Loaded += Once;
        void Once(object sender, RoutedEventArgs e)
        {
            first.Loaded -= Once;
            first.Focus(back?.FocusState == FocusState.Keyboard ? FocusState.Keyboard : FocusState.Programmatic);
        }
    }

    private static void AddRows(StackPanel body, List<IReadOnlyList<Control>> stops, IReadOnlyList<FormRow> rows)
    {
        for (var i = 0; i < rows.Count; i++)
        {
            rows[i].View.Margin = new Thickness(0, i == 0 ? 0 : rows[i].Gap, 0, 0);
            body.Children.Add(rows[i].View);
            if (rows[i].Stops.Length > 0) stops.Add(rows[i].Stops);
        }
    }

    /// <summary>Other rows in the open form (devices were found); a control that is still there keeps the focus.</summary>
    protected void ChangeForm(IReadOnlyList<FormRow> rows)
    {
        if (_form is not { } form || XamlRoot is not { } root) return;
        var focused = FocusManager.GetFocusedElement(root) as Control;
        var offset = form.Scroll.VerticalOffset;
        var buttons = form.Stops[^1];
        form.Rows.Children.Clear();
        form.Stops.Clear();
        AddRows(form.Rows, form.Stops, rows);
        form.Stops.Add(buttons);
        form.Rows.UpdateLayout();
        form.Scroll.ChangeView(null, offset, null, true);
        if (focused is not null && form.Stops.Any(s => s.Contains(focused))) focused.Focus(FocusState.Programmatic);
        else form.Stops[0][0].Focus(FocusState.Programmatic);
    }

    public override bool HasOverlay => FormOpen || Busy;
    internal bool HasDialog => FormOpen || _asked is not null;
    internal Action? DialogChanged { get; set; }
    protected bool FormOpen => _form is not null;
    /// <summary>A menu or a question is open and takes the keys.</summary>
    protected bool Busy => _asked is not null || MenuOpen;

    protected void CloseForm()
    {
        if (_form is not { } form) return;
        _form = null;
        Uncover(form.View);
        DialogChanged?.Invoke();
        form.Closed?.Invoke();
        if (form.Back is not { XamlRoot: not null } back || !back.Focus(FocusState.Programmatic)) FocusLast(FocusState.Programmatic);
    }

    private void WalkForm(OpenForm form, VirtualKey key)
    {
        var at = XamlRoot is { } root ? FocusManager.GetFocusedElement(root) as Control : null;
        var row = form.Stops.FindIndex(s => at is not null && s.Contains(at));
        if (row < 0) { form.Stops[0][0].Focus(FocusState.Keyboard); return; }
        var place = form.Stops[row].ToList().IndexOf(at!);
        if (key is VirtualKey.Left or VirtualKey.Right)
        {
            var to = place + (key == VirtualKey.Left ? -1 : 1);
            if (to >= 0 && to < form.Stops[row].Count) form.Stops[row][to].Focus(FocusState.Keyboard);
            return;
        }
        var next = row + (key == VirtualKey.Up ? -1 : 1);
        if (next < 0 || next >= form.Stops.Count) return;
        // The last line's main button is at its right end.
        var target = next == form.Stops.Count - 1 ? form.Stops[next][^1] : form.Stops[next][Math.Min(place, form.Stops[next].Count - 1)];
        target.Focus(FocusState.Keyboard);
        target.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = false, VerticalAlignmentRatio = .5 });
    }

    public override bool Navigate(VirtualKey key)
    {
        if (_asked is null && _form is { } form)
        {
            WalkForm(form, key);
            return true;
        }
        if (_asked is not { } asked) return base.Navigate(key);
        if (key is VirtualKey.Left or VirtualKey.Up) asked.No.Focus(FocusState.Keyboard);
        else asked.Yes.Focus(FocusState.Keyboard);
        return true;
    }

    public override bool Dismiss()
    {
        if (_asked is not null) { Answer(false); return true; }
        if (_form is null) return base.Dismiss();
        CloseForm();
        return true;
    }
}
#endif
