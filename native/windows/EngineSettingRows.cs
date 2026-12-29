#if VIORA_ENGINE
using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Viora.WinUI.Mpv;

namespace Viora.WinUI;

// The rows of 设置 (lib/ui/widgets/form.dart VChoice, lib/ui/panels/form_dialog.dart SettingsEntry).
internal static partial class EngineForm
{
    /// <summary>The 「i」 and what it says under the pointer.</summary>
    public static FrameworkElement Tip(string text)
    {
        // ToolTips live outside the scaled page. Use native DIPs here.
        var words = PlayerUi.Text(13, color: PlayerUi.TextSecondary);
        words.Text = text;
        words.TextWrapping = TextWrapping.Wrap;
        words.TextTrimming = TextTrimming.None;
        words.LineHeight = 19;
        words.MaxWidth = 280;
        // Its background makes the whole square answer the pointer.
        var mark = new Border { Width = 26, Height = 26, Background = PlayerUi.Brush(0), Child = PlayerIcons.Create(PlayerIcons.InfoOutlined, 20, PlayerUi.Brush(PlayerUi.TextTertiary)) };
        AutomationProperties.SetName(mark, "说明");
        AutomationProperties.SetHelpText(mark, text);
        ToolTipService.SetToolTip(mark, new ToolTip
        {
            Content = words, MaxWidth = 304, Padding = new Thickness(10, 7, 10, 7), CornerRadius = new CornerRadius(7),
            Background = PlayerUi.Brush(0xF21C1F2A), BorderBrush = PlayerUi.Brush(0x1FFFFFFF), BorderThickness = new Thickness(1),
        });
        return mark;
    }

    /// <summary>「标题（说明）」 comes apart.</summary>
    private static (string Title, string? Note) Split(string label)
    {
        var at = label.IndexOf('（');
        return at > 0 && label.EndsWith('）') ? (label[..at], label[(at + 1)..^1]) : (label, null);
    }

    public static FrameworkElement WithHelp(TextBlock label, string? help)
    {
        if (string.IsNullOrWhiteSpace(help)) return label;
        AutomationProperties.SetHelpText(label, help);
        var tip = Tip(help);
        Grid.SetColumn(tip, 1);
        return new Grid
        {
            HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center,
            ColumnSpacing = 8, ColumnDefinitions = { new ColumnDefinition(), new ColumnDefinition { Width = GridLength.Auto } },
            Children = { label, tip },
        };
    }

    private static FrameworkElement Heading(string title, string? note)
    {
        var words = PlayerUi.Text(19);
        words.Text = title;
        return WithHelp(words, note);
    }

    private const double PickerTextLimit = 560;

    /// <summary>Measure on open, using the selected weight so changing the value doesn't resize the menu.</summary>
    public static double PickerMenuWidth(IEnumerable<string> options, double rowWidth)
    {
        // PlayerMenu: glass border and inset, row padding, gap and check mark.
        const double trim = 2 * (1 + 6 + 12) + 12 + 22;
        var label = PlayerUi.Text(18, bold: true);
        var available = new Windows.Foundation.Size(PickerTextLimit, double.PositiveInfinity);
        var longest = 0d;
        foreach (var text in options)
        {
            label.Text = text;
            label.Measure(available);
            longest = Math.Max(longest, label.DesiredSize.Width);
            if (longest >= PickerTextLimit) break;
        }
        return Math.Min(rowWidth, Math.Ceiling(longest) + trim);
    }

    /// <summary>A row with a value at its end; pressing it opens the values.</summary>
    public static Button Picker(string label, string value, Action<Button> open)
    {
        var (title, note) = Split(label);
        var button = Press($"{title}：{value}");
        button.HorizontalAlignment = HorizontalAlignment.Stretch;
        var heading = Heading(title, note);
        if (note is not null) AutomationProperties.SetHelpText(button, note);
        var now = PlayerUi.Text(17, color: PlayerUi.TextSecondary);
        now.Text = Split(value).Title;
        now.VerticalAlignment = VerticalAlignment.Center;
        now.MaxWidth = PickerTextLimit;
        var row = new Grid { ColumnSpacing = 12 };
        row.ColumnDefinitions.Add(new ColumnDefinition());
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var arrow = PlayerIcons.Create(PlayerIcons.UnfoldMore, 24, PlayerUi.Brush(PlayerUi.TextTertiary));
        Grid.SetColumn(now, 1);
        Grid.SetColumn(arrow, 2);
        row.Children.Add(heading);
        row.Children.Add(now);
        row.Children.Add(arrow);
        var face = new Border { MinHeight = 56, CornerRadius = new CornerRadius(14), BorderThickness = new Thickness(2), Padding = new Thickness(18, 6, 10, 6), Child = row };
        button.Content = face;
        Follow(button, on =>
        {
            face.Background = PlayerUi.Brush(on ? 0x1AFFFFFFu : 0x08FFFFFFu);
            face.BorderBrush = PlayerUi.Brush(button.FocusState == FocusState.Keyboard ? 0xFFFFFFFFu : 0u);
        });
        button.Click += (_, _) => open(button);
        return button;
    }

    /// <summary>A small button in a row; without words only its icon shows. Without an action it is dim.</summary>
    public static Button Small(string icon, string? label, string name, Action? run)
    {
        var button = Press(name);
        ToolTipService.SetToolTip(button, name);
        button.Opacity = run is null ? .55 : 1;
        var mark = new Border { Width = 22, Height = 22 };
        var line = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center, Children = { mark } };
        TextBlock? words = null;
        if (label is not null)
        {
            words = PlayerUi.Text(20);
            words.Text = label;
            line.Children.Add(words);
        }
        var face = new Border { Height = 48, CornerRadius = new CornerRadius(10), Padding = new Thickness(label is null ? 13 : 16, 0, label is null ? 13 : 16, 0), Child = line };
        button.Content = face;
        Follow(button, on =>
        {
            on = on && run is not null;
            face.Background = PlayerUi.Brush(on ? 0xFFFFFFFFu : 0x14FFFFFFu);
            var ink = PlayerUi.Brush(on ? PlayerUi.Ink : 0xFFFFFFFF);
            mark.Child = PlayerIcons.Create(icon, 22, ink);
            if (words is not null) words.Foreground = ink;
        });
        if (run is not null) button.Click += (_, _) => run();
        return button;
    }

    /// <summary>A switch by itself, for a row that has more than the switch.</summary>
    public static Button Switch(string name, bool on, Action<bool> changed)
    {
        var button = Press($"{name}，{(on ? "开" : "关")}");
        ToolTipService.SetToolTip(button, name);
        var track = new Border
        {
            Width = 64, Height = 36, CornerRadius = new CornerRadius(14), BorderThickness = new Thickness(2), Padding = new Thickness(4),
            Background = PlayerUi.Brush(on ? 0xFF5B8CFF : 0x33FFFFFF),
            Child = new Border { Width = 24, Height = 24, CornerRadius = new CornerRadius(12), Background = PlayerUi.Brush(0xFFFFFFFF), HorizontalAlignment = on ? HorizontalAlignment.Right : HorizontalAlignment.Left },
        };
        button.Content = track;
        Follow(button, over => track.BorderBrush = PlayerUi.Brush(over ? 0xFFFFFFFFu : 0u));
        button.Click += (_, _) => changed(!on);
        return button;
    }

    /// <summary>A title with what is set now, and its buttons at the end.</summary>
    public static FrameworkElement Entry(string title, string? note, string? status, IEnumerable<Control> controls)
    {
        var heading = Heading(title, note);
        var end = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12, VerticalAlignment = VerticalAlignment.Center };
        if (status is not null)
        {
            var words = PlayerUi.Text(18, color: PlayerUi.TextSecondary);
            words.Text = status;
            words.MaxWidth = 340;
            words.Margin = new Thickness(0, 0, 4, 0);
            words.VerticalAlignment = VerticalAlignment.Center;
            end.Children.Add(words);
        }
        foreach (var control in controls)
        {
            control.VerticalAlignment = VerticalAlignment.Center;
            end.Children.Add(control);
        }
        var row = new Grid { ColumnSpacing = 16 };
        row.ColumnDefinitions.Add(new ColumnDefinition());
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(end, 1);
        row.Children.Add(heading);
        row.Children.Add(end);
        return new Border { MinHeight = 56, CornerRadius = new CornerRadius(14), Padding = new Thickness(20, 8, 12, 8), Background = PlayerUi.Brush(0x08FFFFFF), Child = row };
    }
}
#endif
