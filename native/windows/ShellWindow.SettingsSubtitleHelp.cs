using System;
using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Windows.Foundation;
using Windows.System;
using ThemeSettings = Microsoft.UI.System.ThemeSettings;

namespace Viora.WinUI;

internal sealed partial class ShellWindow
{
    private const string SubtitleHelpText =
        "从下次打开本地视频起生效。“跟随片源”保留片源默认字幕。" +
        "指定语言时自动匹配，同等匹配优先内嵌；找不到匹配则沿用片源默认。" +
        "“不显示”关闭起播字幕，但播放时仍可手动选择。";

    private const double SubtitleHoverWidth = 520;
    private const double SubtitleHoverHorizontalPadding = 14;
    private static readonly Microsoft.UI.Xaml.Media.SolidColorBrush SubtitleHoverFill = Brush(0xF21C1F2A);

    private sealed record SettingsSubtitleHelp(TextBlock Label, StackPanel Header, Button Button,
        FontIcon Icon, ToolTip Hover, TextBlock HoverBody, Flyout Details, TextBlock DetailsBody)
    {
        internal Button? FromChoice { get; set; }
        internal double Scale { get; set; } = ShellLayout.MinimumScale;
        internal double AppliedHoverScale { get; set; } = double.NaN;
        internal bool AppliedHoverSkin { get; set; }
        internal bool UseHoverSkin { get; set; }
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

        label.VerticalAlignment = VerticalAlignment.Center;
        var header = new StackPanel { Orientation = Orientation.Horizontal };
        header.Children.Add(label);
        header.Children.Add(button);
        var help = new SettingsSubtitleHelp(label, header, button, glyph, hover, hoverBody, details, detailsBody);
        settings.SubtitleHelp = help;

        ThemeSettings? theme = null;
        TypedEventHandler<ThemeSettings, object>? themeChanged = null;
        button.Loaded += (_, _) =>
        {
            try
            {
                var owner = ThemeSettings.CreateForWindowId(AppWindow.Id);
                TypedEventHandler<ThemeSettings, object> changed = (_, _) =>
                    DispatcherQueue.TryEnqueue(() =>
                    {
                        if (ReferenceEquals(theme, owner) && button.IsLoaded) RefreshHoverTheme();
                    });
                owner.Changed += changed;
                theme = owner;
                themeChanged = changed;
            }
            catch (Exception error) when (error is COMException or ArgumentException or InvalidOperationException)
            {
                // Native styling is optional; an unavailable contrast read keeps the stock presenter.
            }
            RefreshHoverTheme();
        };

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
            var owner = theme;
            var changed = themeChanged;
            theme = null;
            themeChanged = null;
            if (owner is not null && changed is not null) owner.Changed -= changed;
            RefreshHoverTheme();
        };
        return header;

        void RefreshHoverTheme()
        {
            bool styled = false;
            try { styled = theme is { HighContrast: false }; }
            catch (Exception error) when (error is COMException or ArgumentException or InvalidOperationException) { }
            help.UseHoverSkin = styled;
            LayoutSubtitleHover(help);
        }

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
        help.Scale = s;
        help.DetailsBody.MaxWidth = 520 * s;
        help.DetailsBody.FontSize = ShellSettingsLayout.Label * s;
        LayoutSubtitleHover(help);
    }

    private static void LayoutSubtitleHover(SettingsSubtitleHelp help)
    {
        double s = help.Scale;
        bool useSkin = help.UseHoverSkin;
        if (help.AppliedHoverScale == s && help.AppliedHoverSkin == useSkin) return;
        help.AppliedHoverScale = s;
        help.AppliedHoverSkin = useSkin;

        var hover = help.Hover;
        var body = help.HoverBody;
        body.MaxWidth = (SubtitleHoverWidth - (useSkin ? 2 * SubtitleHoverHorizontalPadding : 0)) * s;
        body.FontSize = (useSkin ? 18 : ShellSettingsLayout.Label) * s;
        if (useSkin)
        {
            // Style this one native presenter, not the ToolTip template or native flyout.
            hover.Background = SubtitleHoverFill;
            hover.BorderThickness = new Thickness(0);
            hover.CornerRadius = new CornerRadius(10 * s);
            hover.MaxWidth = SubtitleHoverWidth * s;
            hover.Padding = new Thickness(SubtitleHoverHorizontalPadding * s, 10 * s,
                SubtitleHoverHorizontalPadding * s, 10 * s);
            body.Foreground = White;
            body.LineHeight = 27 * s;
            return;
        }

        // Let the original native contrast theme and tooltip defaults own the hover.
        hover.ClearValue(Control.BackgroundProperty);
        hover.ClearValue(Control.BorderThicknessProperty);
        hover.ClearValue(Control.CornerRadiusProperty);
        hover.ClearValue(FrameworkElement.MaxWidthProperty);
        hover.ClearValue(Control.PaddingProperty);
        body.ClearValue(TextBlock.ForegroundProperty);
        body.ClearValue(TextBlock.LineHeightProperty);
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
