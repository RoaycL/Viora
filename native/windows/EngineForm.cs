#if VIORA_ENGINE
using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Viora.WinUI.Mpv;

namespace Viora.WinUI;

/// <summary>
/// The stable form controls (lib/ui/widgets/form.dart): a box with its label above, a switch across the whole
/// row, a row of choices. <c>compact</c> is their smaller form in 设置.
/// </summary>
internal static partial class EngineForm
{
    /// <summary>One text box with its label; <see cref="Stops"/> is what the keys reach, left to right.</summary>
    internal sealed class Field
    {
        private readonly TextBox? _text;
        private readonly PasswordBox? _secret;
        private readonly TextBlock _label, _helper;

        public StackPanel View { get; }
        public Control Input => (Control?)_text ?? _secret!;
        public IReadOnlyList<Control> Stops { get; }
        public Action? Changed { get; set; }
        public Action? Entered { get; set; }

        public string Text
        {
            get => _text?.Text ?? _secret!.Password;
            set { if (_text is not null) _text.Text = value; else _secret!.Password = value; }
        }

        public string Label { set { _label.Text = value; AutomationProperties.SetName(Input, value); } }

        public string Hint { set { if (_text is not null) _text.PlaceholderText = value; else _secret!.PlaceholderText = value; } }

        public string? Helper
        {
            set
            {
                _helper.Text = value ?? "";
                _helper.Visibility = string.IsNullOrEmpty(value) ? Visibility.Collapsed : Visibility.Visible;
            }
        }

        public Field(string label, string value = "", string hint = "", bool secret = false, bool compact = false, string? help = null)
        {
            double height = compact ? 52 : 68, size = compact ? 19 : 22;
            _label = PlayerUi.Text(compact ? 17 : 20, color: PlayerUi.TextTertiary);
            _helper = PlayerUi.Text(compact ? 16 : 18, color: 0x66FFFFFF);
            _helper.TextWrapping = TextWrapping.Wrap;
            _helper.Margin = new Thickness(0, 8, 0, 0);
            if (secret) _secret = new PasswordBox { PasswordRevealMode = PasswordRevealMode.Hidden };
            else _text = new TextBox { IsSpellCheckEnabled = false, IsTextPredictionEnabled = false, PlaceholderForeground = PlayerUi.Brush(0x66FFFFFF) };
            Bare(Input, size);
            var frame = new Border { Height = height, CornerRadius = new CornerRadius(14), BackgroundSizing = BackgroundSizing.OuterBorderEdge, Child = Input };
            void Draw()
            {
                var on = Input.FocusState != FocusState.Unfocused;
                frame.Background = PlayerUi.Brush(on ? 0x24FFFFFFu : compact ? 0x0AFFFFFFu : 0x12FFFFFFu);
                frame.BorderBrush = PlayerUi.Brush(on ? 0xFFFFFFFFu : compact ? 0x14FFFFFFu : 0x1FFFFFFFu);
                var line = on ? compact ? 2 : 3 : 1;
                frame.BorderThickness = new Thickness(line);
                // The words stay where they are when the edge grows.
                frame.Padding = new Thickness((compact ? 19 : 23) - line, 0, (compact ? 19 : 23) - line, 0);
            }
            Input.GotFocus += (_, _) => Draw();
            Input.LostFocus += (_, _) => Draw();
            frame.Tapped += (_, _) => Input.Focus(FocusState.Pointer);
            Draw();
            Input.KeyDown += (_, e) =>
            {
                if (e.Key != Windows.System.VirtualKey.Enter || Entered is null) return;
                e.Handled = true;
                Entered();
            };
            var row = new Grid { ColumnSpacing = 12 };
            row.ColumnDefinitions.Add(new ColumnDefinition());
            row.Children.Add(frame);
            var stops = new List<Control> { Input };
            if (_secret is { } box)
            {
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                var eye = Eye(box, height, compact);
                Grid.SetColumn(eye, 1);
                row.Children.Add(eye);
                stops.Add(eye);
            }
            Stops = stops;
            Label = label;
            Hint = hint;
            Helper = null;
            Text = value;
            if (_text is not null) _text.TextChanged += (_, _) => Changed?.Invoke();
            else _secret!.PasswordChanged += (_, _) => Changed?.Invoke();
            row.Margin = new Thickness(0, compact ? 8 : 10, 0, 0);
            if (help is not null) AutomationProperties.SetHelpText(Input, help);
            View = new StackPanel { Children = { WithHelp(_label, help), row, _helper } };
        }

        private static Button Eye(PasswordBox box, double side, bool compact)
        {
            var eye = Press("显示密码");
            var face = new Border { Width = side, Height = side, CornerRadius = new CornerRadius(14) };
            eye.Content = face;
            void Draw(bool on)
            {
                var shown = box.PasswordRevealMode == PasswordRevealMode.Visible;
                face.Background = PlayerUi.Brush(on ? 0xFFFFFFFFu : compact ? 0x0AFFFFFFu : 0x12FFFFFFu);
                face.Child = PlayerIcons.Create(shown ? PlayerIcons.VisibilityOff : PlayerIcons.Visibility, compact ? 22 : 28, PlayerUi.Brush(on ? PlayerUi.Ink : 0xFFFFFFFF));
            }
            var draw = Follow(eye, Draw);
            eye.Click += (_, _) =>
            {
                box.PasswordRevealMode = box.PasswordRevealMode == PasswordRevealMode.Visible ? PasswordRevealMode.Hidden : PasswordRevealMode.Visible;
                var name = box.PasswordRevealMode == PasswordRevealMode.Visible ? "隐藏密码" : "显示密码";
                AutomationProperties.SetName(eye, name);
                ToolTipService.SetToolTip(eye, name);
                draw();
            };
            return eye;
        }
    }

    /// <summary>Takes the system's own frame off a text box: the page draws one round it.</summary>
    public static void Bare(Control box, double size)
    {
        foreach (var state in new[] { "", "PointerOver", "Focused", "Disabled" })
        {
            box.Resources["TextControlBackground" + state] = PlayerUi.Brush(0);
            box.Resources["TextControlBorderBrush" + state] = PlayerUi.Brush(0);
            box.Resources["TextControlForeground" + state] = PlayerUi.Brush(0xFFFFFFFF);
            box.Resources["TextControlPlaceholderForeground" + state] = PlayerUi.Brush(0x66FFFFFF);
        }
        box.Resources["TextControlBorderThemeThickness"] = new Thickness(0);
        box.Resources["TextControlBorderThemeThicknessFocused"] = new Thickness(0);
        box.Resources["TextControlThemeMinHeight"] = 0d;
        box.Resources["TextControlThemePadding"] = new Thickness(0);
        (box.FontFamily, box.FontSize, box.Foreground, box.Background) = (PlayerUi.Regular, size, PlayerUi.Brush(0xFFFFFFFF), PlayerUi.Brush(0));
        (box.BorderThickness, box.Padding, box.MinHeight, box.VerticalAlignment) = (new Thickness(0), new Thickness(0), 0, VerticalAlignment.Center);
        box.UseSystemFocusVisuals = false;
        // Its own little × would stand beside the page's buttons.
        box.Loaded += (_, _) =>
        {
            if (Find(box, "DeleteButton") is { } clear) (clear.Width, clear.MinWidth, clear.Opacity, clear.IsHitTestVisible) = (0, 0, 0, false);
        };
    }

    private static FrameworkElement? Find(DependencyObject under, string name)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(under); i++)
        {
            var child = VisualTreeHelper.GetChild(under, i);
            if (child is FrameworkElement found && found.Name == name) return found;
            if (Find(child, name) is { } deeper) return deeper;
        }
        return null;
    }

    internal static Button Press(string name)
    {
        var button = new Button
        {
            Style = (Style)Application.Current.Resources["VioraShellChromeButton"], Padding = new Thickness(0), BorderThickness = new Thickness(0),
            MinWidth = 0, MinHeight = 0, UseSystemFocusVisuals = false, Background = PlayerUi.Brush(0),
            HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Stretch,
        };
        AutomationProperties.SetName(button, name);
        return button;
    }

    /// <summary>Draws now and whenever the pointer or the keyboard comes and goes; the result draws again.</summary>
    internal static Action Follow(Button button, Action<bool> paint)
    {
        var over = false;
        void Draw() => paint(over || button.FocusState == FocusState.Keyboard);
        button.PointerEntered += (_, _) => { over = true; Draw(); };
        button.PointerExited += (_, _) => { over = false; Draw(); };
        button.GotFocus += (_, _) => Draw();
        button.LostFocus += (_, _) => Draw();
        if (button.Content is Border face) Motion.Soften(face);
        Draw();
        // A whole row only gives a little.
        Motion.Press(button, depth: button.HorizontalAlignment == HorizontalAlignment.Stretch ? 0.985 : 0.95);
        return Draw;
    }

    /// <summary>A switch: the whole row turns it.</summary>
    internal sealed class Toggle
    {
        private readonly TextBlock _note;
        private readonly Border _tip = new() { VerticalAlignment = VerticalAlignment.Center };
        private readonly bool _compact;
        private readonly Border _track, _knob;
        private readonly string _label;
        private bool _on, _drawn;

        public Button View { get; }

        public bool On
        {
            get => _on;
            set
            {
                var first = !_drawn;
                _drawn = true;
                _on = value;
                _track.Background = PlayerUi.Brush(value ? 0xFF5B8CFF : 0x33FFFFFF);
                // The knob slides over instead of jumping to the other end.
                var x = value ? _track.Width - 8 - _knob.Width : 0;
                if (first) _knob.RenderTransform = new CompositeTransform { TranslateX = x };
                else Motion.Slide(_knob, x);
                AutomationProperties.SetName(View, $"{_label}，{(value ? "开" : "关")}");
            }
        }

        public string? Note
        {
            set
            {
                // In 设置 a note waits behind an 「i」.
                var tucked = _compact && !string.IsNullOrWhiteSpace(value);
                _note.Text = value ?? "";
                _note.Visibility = tucked || string.IsNullOrEmpty(value) ? Visibility.Collapsed : Visibility.Visible;
                _tip.Child = tucked ? Tip(value!) : null;
                AutomationProperties.SetHelpText(View, value ?? "");
            }
        }

        public Toggle(string label, bool on, Action<bool> changed, string? note = null, bool compact = false)
        {
            (_label, _compact) = (label, compact);
            View = Press(label);
            View.HorizontalAlignment = HorizontalAlignment.Stretch;
            var words = PlayerUi.Text(compact ? 19 : 22);
            words.Text = label;
            Grid.SetColumn(_tip, 1);
            _note = PlayerUi.Text(compact ? 16 : 18, color: PlayerUi.TextTertiary);
            _note.TextWrapping = TextWrapping.Wrap;
            double knob = compact ? 22 : 28;
            _knob = new Border { Width = knob, Height = knob, CornerRadius = new CornerRadius(knob / 2), Background = PlayerUi.Brush(0xFFFFFFFF) };
            _knob.HorizontalAlignment = HorizontalAlignment.Left;
            _track = new Border { Width = compact ? 52 : 64, Height = compact ? 30 : 36, CornerRadius = new CornerRadius(14), Padding = new Thickness(4), Child = _knob, VerticalAlignment = VerticalAlignment.Center };
            Motion.Soften(_track);
            var row = new Grid { ColumnSpacing = 16 };
            row.ColumnDefinitions.Add(new ColumnDefinition());
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.Children.Add(new StackPanel { VerticalAlignment = VerticalAlignment.Center, Spacing = 2, Children = { new Grid { HorizontalAlignment = HorizontalAlignment.Left, ColumnSpacing = 8, ColumnDefinitions = { new ColumnDefinition(), new ColumnDefinition { Width = GridLength.Auto } }, Children = { words, _tip } }, _note } });
            Grid.SetColumn(_track, 1);
            row.Children.Add(_track);
            var face = new Border
            {
                MinHeight = compact ? 56 : 72, CornerRadius = new CornerRadius(14), Child = row,
                Padding = compact ? new Thickness(20, 8, 20, 8) : new Thickness(24, 12, 24, 12),
            };
            View.Content = face;
            Follow(View, over =>
            {
                face.Background = PlayerUi.Brush(over ? compact ? 0x1AFFFFFFu : 0x29FFFFFFu : compact ? 0x08FFFFFFu : 0x0DFFFFFFu);
                face.BorderBrush = PlayerUi.Brush(View.FocusState == FocusState.Keyboard ? 0xFFFFFFFFu : 0u);
                face.BorderThickness = new Thickness(View.FocusState == FocusState.Keyboard ? 2 : 0);
            });
            On = on;
            Note = note;
            View.Click += (_, _) => { On = !On; changed(On); };
        }
    }

    /// <summary>One of several, all in sight.</summary>
    public static Button Choice(string label, bool chosen, Action run, UIElement? logo = null)
    {
        var button = Press(label);
        var words = PlayerUi.Text(22, bold: chosen);
        words.Text = label;
        var line = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12, Children = { words } };
        if (logo is not null) line.Children.Insert(0, new Viewbox { Width = 30, Height = 30, Child = logo });
        var pill = new Border { Height = 60, CornerRadius = new CornerRadius(30), Padding = new Thickness(30, 0, 30, 0), Child = line, BorderThickness = new Thickness(2) };
        button.Content = pill;
        AutomationProperties.SetItemStatus(button, chosen ? "已选" : "");
        Follow(button, on =>
        {
            pill.Background = PlayerUi.Brush(on ? 0xFFFFFFFFu : chosen ? 0x33FFFFFFu : 0x0DFFFFFFu);
            pill.BorderBrush = PlayerUi.Brush(chosen || on ? 0xFFFFFFFFu : 0u);
            words.Foreground = PlayerUi.Brush(on ? PlayerUi.Ink : 0xFFFFFFFF);
        });
        button.Click += (_, _) => run();
        return button;
    }
}
#endif
