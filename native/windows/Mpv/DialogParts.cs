#if VIORA_ENGINE
using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Shapes;

namespace Viora.WinUI.Mpv;

/// <summary>
/// What goes inside a <see cref="PlayerUi.Dress"/>ed dialog: the same cards, segmented buttons and
/// boxes as the player panels (<see cref="PlayerControlPanel"/>), in window pixels instead of the
/// 2240 canvas, and each one a real button, so Tab, the arrows and a screen reader reach it.
/// A dialog using these leaves DefaultButton alone: WinUI swaps the default button's style for its
/// own square accent one.
/// </summary>
internal static class DialogParts
{
    /// <summary>A dialog's content does not inherit its font, so every text sets MiSans itself.</summary>
    public static TextBlock Words(string text, double size = 15, uint color = PlayerUi.TextSecondary, bool bold = false)
    {
        var words = PlayerUi.Text(size, bold, color);
        words.Text = text;
        words.TextWrapping = TextWrapping.Wrap;
        words.TextTrimming = TextTrimming.None;
        return words;
    }

    public static StackPanel Stack(double spacing, params UIElement[] children)
    {
        var stack = new StackPanel { Spacing = spacing, XYFocusKeyboardNavigation = XYFocusKeyboardNavigationMode.Enabled };
        foreach (var child in children) stack.Children.Add(child);
        return stack;
    }

    /// <summary>
    /// The long part of a dialog, scrolling by itself so that the boxes and buttons under it stay in
    /// sight. <paramref name="rest"/> is the height everything else in the dialog needs.
    /// </summary>
    public static ScrollViewer Scroll(FrameworkElement content, XamlRoot root, double rest, double limit = double.PositiveInfinity)
    {
        content.Margin = new Thickness(0, 0, 14, 0);
        var scroll = new ScrollViewer { Content = content, IsTabStop = true, UseSystemFocusVisuals = false, HorizontalScrollMode = ScrollMode.Disabled };
        // A dialog is never taller than 756, whatever the window.
        void Fit() => scroll.MaxHeight = Math.Clamp(Math.Min(root.Size.Height, 756) - rest, 120, Math.Max(120, limit));
        void Resized(XamlRoot sender, XamlRootChangedEventArgs e) => Fit();
        scroll.Loaded += (_, _) => { Fit(); root.Changed += Resized; };
        scroll.Unloaded += (_, _) => root.Changed -= Resized;
        Fit();
        return scroll;
    }

    /// <summary>One text box with its label above and a line for what is wrong below.</summary>
    public sealed class Field
    {
        private readonly TextBlock _error = Words("", 14, PlayerUi.Warn);

        public TextBox Box { get; }
        public StackPanel View { get; }
        /// <summary>Enter inside the box.</summary>
        public Action? Entered { get; set; }

        public string? Error
        {
            set
            {
                _error.Text = value ?? "";
                // The line keeps its place, so the buttons don't jump while typing.
                AutomationProperties.SetHelpText(Box, value ?? "");
            }
        }

        public Field(string label, string value, string hint, int maxLength)
        {
            Box = new TextBox { Text = value, PlaceholderText = hint, MaxLength = maxLength, IsSpellCheckEnabled = false, IsTextPredictionEnabled = false };
            EngineForm.Bare(Box, 16);
            AutomationProperties.SetName(Box, label);
            var frame = new Border { Height = 44, CornerRadius = new CornerRadius(12), BackgroundSizing = BackgroundSizing.OuterBorderEdge, Child = Box };
            void Draw(bool on)
            {
                var line = on ? 2 : 1;
                frame.Background = PlayerUi.Brush(on ? 0x24FFFFFFu : 0x12FFFFFFu);
                frame.BorderBrush = PlayerUi.Brush(on ? 0xFFFFFFFFu : 0x1FFFFFFFu);
                frame.BorderThickness = new Thickness(line);
                frame.Padding = new Thickness(16 - line, 0, 16 - line, 0);
            }
            Box.GotFocus += (_, _) => Draw(true);
            Box.LostFocus += (_, _) => Draw(false);
            frame.Tapped += (_, _) => Box.Focus(FocusState.Pointer);
            Draw(false);
            Box.KeyDown += (_, e) =>
            {
                if (e.Key != Windows.System.VirtualKey.Enter) return;
                e.Handled = true;
                Entered?.Invoke();
            };
            _error.MinHeight = 20;
            View = new StackPanel { Spacing = 8, Children = { Words(label, 14, PlayerUi.TextTertiary), frame, _error } };
        }
    }

    /// <summary>A few values side by side; the one in use is filled white.</summary>
    public static Border Segments(string label, IReadOnlyList<string> options, int chosen, Action<int> pick)
    {
        var bar = new Grid { ColumnSpacing = 2 };
        var draws = new List<Action>();
        for (var i = 0; i < options.Count; i++)
        {
            var at = i;
            var words = PlayerUi.Text(15);
            words.Text = options[i];
            words.HorizontalAlignment = HorizontalAlignment.Center;
            var face = new Border { Height = 34, CornerRadius = new CornerRadius(9), Child = words };
            var cell = EngineForm.Press("");
            cell.HorizontalAlignment = HorizontalAlignment.Stretch;
            cell.Content = face;
            draws.Add(EngineForm.Follow(cell, over =>
            {
                var on = at == chosen;
                face.Background = PlayerUi.Brush(on ? 0xEBFFFFFFu : over ? 0x14FFFFFFu : 0);
                Ring(face, cell, light: on);
                words.Foreground = PlayerUi.Brush(on ? PlayerUi.Ink : 0xA6FFFFFF);
                words.FontFamily = on ? PlayerUi.Bold : PlayerUi.Regular;
                AutomationProperties.SetName(cell, $"{label} {options[at]}{(on ? "，已选" : "")}");
            }));
            cell.Click += (_, _) =>
            {
                if (chosen == at) return;
                chosen = at;
                foreach (var draw in draws) draw();
                pick(at);
            };
            bar.ColumnDefinitions.Add(new ColumnDefinition());
            Grid.SetColumn(cell, i);
            bar.Children.Add(cell);
        }
        return new Border
        {
            Child = bar, Padding = new Thickness(3), CornerRadius = new CornerRadius(12), BorderThickness = new Thickness(1),
            Background = PlayerUi.Brush(0x40000000), BorderBrush = PlayerUi.Brush(0x12FFFFFF),
        };
    }

    /// <summary>A card to choose: a round mark for one of several, a tick for any number.</summary>
    public sealed class Card
    {
        private readonly Action _draw;
        private bool _on;

        public Button View { get; }

        public bool On
        {
            get => _on;
            set { _on = value; _draw(); }
        }

        public Card(string label, bool on, bool many, Action click, bool enabled = true)
        {
            _on = on;
            View = EngineForm.Press(label);
            View.HorizontalAlignment = HorizontalAlignment.Stretch;
            View.IsEnabled = enabled;
            var mark = new Grid { Width = 20, Height = 20, VerticalAlignment = VerticalAlignment.Center };
            var words = Words(label);
            var line = new Grid { ColumnSpacing = 12, Children = { mark, words } };
            line.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            line.ColumnDefinitions.Add(new ColumnDefinition());
            Grid.SetColumn(words, 1);
            var face = new Border { MinHeight = 44, Padding = new Thickness(14, 8, 14, 8), CornerRadius = new CornerRadius(12), Child = line, Opacity = enabled ? 1 : 0.45 };
            View.Content = face;
            _draw = EngineForm.Follow(View, over =>
            {
                face.Background = PlayerUi.Brush((_on ? 0x1CFFFFFFu : 0x08FFFFFFu) + (over ? 0x10000000u : 0));
                Ring(face, View);
                words.Foreground = PlayerUi.Brush(_on ? 0xFFFFFFFF : 0xD9FFFFFF);
                AutomationProperties.SetName(View, label + (_on ? "，已选" : ""));
                mark.Children.Clear();
                if (many)
                    mark.Children.Add(new Border
                    {
                        CornerRadius = new CornerRadius(6), BorderThickness = new Thickness(_on ? 0 : 2), BorderBrush = PlayerUi.Brush(0x59FFFFFF),
                        Background = PlayerUi.Brush(_on ? 0xFFFFFFFFu : 0), Child = _on ? PlayerIcons.Create(PlayerIcons.Check, 14, PlayerUi.Brush(PlayerUi.Ink)) : null,
                    });
                else
                {
                    mark.Children.Add(new Ellipse { Stroke = PlayerUi.Brush(_on ? 0xFFFFFFFFu : 0x59FFFFFFu), StrokeThickness = 2 });
                    if (_on) mark.Children.Add(new Ellipse { Width = 10, Height = 10, Fill = PlayerUi.Brush(0xFFFFFFFF) });
                }
            });
            View.Click += (_, _) => click();
        }
    }

    /// <summary>One of several, all in sight, as cards.</summary>
    public sealed class Choices
    {
        private readonly Card[] _cards;
        private int _at;

        public StackPanel View { get; }

        public int At
        {
            get => _at;
            set
            {
                _at = value;
                for (var i = 0; i < _cards.Length; i++) _cards[i].On = i == value;
            }
        }

        public Choices(string label, IReadOnlyList<string> options, Action<int> pick)
        {
            _cards = options.Select((text, i) => new Card(text, i == 0, many: false, () => { At = i; pick(i); })).ToArray();
            View = new StackPanel { Spacing = 6, Children = { Words(label, 14, PlayerUi.TextTertiary) } };
            foreach (var card in _cards) View.Children.Add(card.View);
        }
    }

    /// <summary>A small action beside others (上一页).</summary>
    public static Button Pill(string label)
    {
        var button = EngineForm.Press(label);
        var words = PlayerUi.Text(14);
        words.Text = label;
        var face = new Border { Height = 34, CornerRadius = new CornerRadius(17), Padding = new Thickness(16, 0, 16, 0), Child = words };
        button.Content = face;
        EngineForm.Follow(button, over =>
        {
            face.Background = PlayerUi.Brush(over ? 0x29FFFFFFu : 0x14FFFFFFu);
            Ring(face, button);
        });
        button.IsEnabledChanged += (_, _) => face.Opacity = button.IsEnabled ? 1 : 0.4;
        return button;
    }

    /// <summary>Keys as small caps with what they do, in two columns read downwards.</summary>
    public static Grid Shortcuts(IReadOnlyList<(string Keys, string Does)> rows)
    {
        var table = new Grid { ColumnSpacing = 20, RowSpacing = 8 };
        table.ColumnDefinitions.Add(new ColumnDefinition());
        table.ColumnDefinitions.Add(new ColumnDefinition());
        var half = (rows.Count + 1) / 2;
        for (var i = 0; i < half; i++) table.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        for (var i = 0; i < rows.Count; i++)
        {
            var keys = PlayerUi.Text(13);
            keys.Text = rows[i].Keys;
            var cap = new Border
            {
                Child = keys, Padding = new Thickness(8, 3, 8, 3), CornerRadius = new CornerRadius(7), HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top,
                Background = PlayerUi.Brush(0x14FFFFFF), BorderBrush = PlayerUi.Brush(0x1AFFFFFF), BorderThickness = new Thickness(1),
            };
            var does = Words(rows[i].Does, 13);
            var line = new Grid { ColumnSpacing = 10, Children = { cap, does } };
            line.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            line.ColumnDefinitions.Add(new ColumnDefinition());
            Grid.SetColumn(does, 1);
            Grid.SetRow(line, i % half);
            Grid.SetColumn(line, i / half);
            table.Children.Add(line);
        }
        return table;
    }

    // The keyboard's place. The words stay where they are when the edge shows.
    private static void Ring(Border face, Button button, bool light = false)
    {
        var on = button.FocusState == FocusState.Keyboard;
        face.BorderThickness = new Thickness(on ? 2 : 0);
        face.BorderBrush = PlayerUi.Brush(on ? light ? 0xFF5B8CFFu : 0xFFFFFFFFu : 0);
    }
}
#endif
