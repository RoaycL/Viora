using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Windows.System;

namespace Viora.WinUI;

internal sealed partial class ShellWindow
{
    private const string SubtitleHelpText =
        "从下次打开本地视频起生效。“跟随片源”保留片源默认字幕。" +
        "指定语言时自动匹配，同等匹配优先内嵌；找不到匹配则沿用片源默认。" +
        "“不显示”关闭起播字幕，但播放时仍可手动选择。";

    private sealed record SettingsSubtitleHelp(TextBlock Label, StackPanel Header, Button Button,
        FontIcon Icon, ToolTip Hover, TextBlock HoverBody, Flyout Details, TextBlock DetailsBody)
    {
        internal Button? FromChoice { get; set; }
    }

    private UIElement MountSubtitleHelp(SettingsView settings, TextBlock label)
    {
        var glyph = new FontIcon
        {
            Glyph = "\uE946", // Info in the built-in Fluent and MDL2 fonts.
            Foreground = SettingsMuted,
            IsHitTestVisible = false,
        };
        var hoverBody = Body();
        var detailsBody = Body();
        var hover = new ToolTip { Content = hoverBody, Placement = PlacementMode.Top };
        var details = new Flyout { Content = detailsBody, Placement = FlyoutPlacementMode.Top };
        var button = new Button
        {
            Style = (Style)Application.Current.Resources["VioraShellChromeButton"],
            Content = glyph, Flyout = details, IsTabStop = true, UseSystemFocusVisuals = true,
            Background = Neutral, VerticalAlignment = VerticalAlignment.Center,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
        };
        AutomationProperties.SetName(button, "默认字幕说明");
        AutomationProperties.SetHelpText(button, SubtitleHelpText);
        ToolTipService.SetToolTip(button, hover);

        // Avoid two explanatory popups on a pointer activation after hovering.
        details.Opening += (_, _) =>
        {
            if (hover.IsOpen) hover.IsOpen = false;
            ToolTipService.SetToolTip(button, null);
        };
        details.Closed += (_, _) =>
        {
            if (button.IsLoaded) ToolTipService.SetToolTip(button, hover);
        };
        button.Unloaded += (_, _) =>
        {
            if (hover.IsOpen) hover.IsOpen = false;
            if (details.IsOpen) details.Hide();
        };

        label.VerticalAlignment = VerticalAlignment.Center;
        var header = new StackPanel { Orientation = Orientation.Horizontal };
        header.Children.Add(label);
        header.Children.Add(button);
        settings.SubtitleHelp = new(label, header, button, glyph, hover, hoverBody, details, detailsBody);
        return header;

        static TextBlock Body() => new()
        {
            Text = SubtitleHelpText, FontFamily = BodyFont, Foreground = White,
            TextWrapping = TextWrapping.Wrap,
        };
    }

    private static void LayoutSubtitleHelp(SettingsSubtitleHelp help, double s)
    {
        help.Header.Margin = new Thickness(0, 0, 0, ShellSettingsLayout.LabelGap * s);
        help.Header.Spacing = 8 * s;
        help.Button.Width = help.Button.Height = help.Icon.FontSize = 20 * s;
        help.HoverBody.MaxWidth = help.DetailsBody.MaxWidth = 520 * s;
        help.HoverBody.FontSize = help.DetailsBody.FontSize = ShellSettingsLayout.Label * s;
    }

    private bool DismissSubtitleHelp()
    {
        if (_settings?.SubtitleHelp is not { } help) return false;
        if (help.Details.IsOpen)
        {
            help.Details.Hide();
            return true;
        }
        if (!help.Hover.IsOpen || _root.XamlRoot is not { } root ||
            !ReferenceEquals(FocusManager.GetFocusedElement(root), help.Button)) return false;
        help.Hover.IsOpen = false;
        return true;
    }

    private bool NavigateSubtitleHelp(DependencyObject? focused, VirtualKey key)
    {
        if (_settings?.SubtitleHelp is not { } help) return false;
        if (key == VirtualKey.Up)
        {
            foreach (var (_, option) in _subtitles)
                if (ReferenceEquals(focused, option))
                {
                    help.FromChoice = option;
                    return help.Button.Focus(FocusState.Keyboard);
                }
        }
        if (key == VirtualKey.Down && ReferenceEquals(focused, help.Button))
        {
            var choice = help.FromChoice ?? _subtitles.Find(x => x.Value == (int)_subtitleChoice).Button;
            return choice?.Focus(FocusState.Keyboard) == true;
        }
        return false;
    }
}
