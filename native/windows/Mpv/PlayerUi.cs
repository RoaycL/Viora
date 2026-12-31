#if VIORA_ENGINE
using System;
using Microsoft.UI;
using Microsoft.UI.Input;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace Viora.WinUI.Mpv;

/// <summary>
/// Building blocks of the player page, in the stable app's sizes and colours
/// (lib/features/player/player_osd.dart, lib/ui/glass/glass.dart, lib/app/theme.dart).
/// Everything is laid out on its 2240-wide design canvas; the page scales it.
/// </summary>
internal static class PlayerUi
{
    public const uint Ink = 0xFF0B0C10;
    public const uint TextSecondary = 0xC7FFFFFF;
    public const uint TextTertiary = 0x8CFFFFFF;
    public const uint Ok = 0xFF5BE38A;
    public const uint Warn = 0xFFFFC56B;
    public const double SafeH = 96, SafeV = 54;

    public static readonly FontFamily Regular = new("ms-appx:///Assets/Fonts/MiSans-400.ttf#MiSans");
    public static readonly FontFamily Bold = new("ms-appx:///Assets/Fonts/MiSans-700.ttf#MiSans");

    public static Color Argb(uint argb) => Color.FromArgb((byte)(argb >> 24), (byte)(argb >> 16), (byte)(argb >> 8), (byte)argb);

    public static SolidColorBrush Brush(uint argb) => new(Argb(argb));

    public static TextBlock Text(double size, bool bold = false, uint color = 0xFFFFFFFF, bool tabular = false)
    {
        var text = new TextBlock
        {
            FontSize = size, Foreground = Brush(color), FontFamily = bold ? Bold : Regular,
            FontWeight = bold ? FontWeights.SemiBold : FontWeights.Normal, VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis, TextWrapping = TextWrapping.NoWrap, IsHitTestVisible = false,
        };
        if (tabular) Microsoft.UI.Xaml.Documents.Typography.SetNumeralAlignment(text, FontNumeralAlignment.Tabular);
        return text;
    }

    /// <summary>The frosted glass over the video: a light tint, white mist fading downwards, a thin edge.</summary>
    public static Border Glass(double radius, Thickness padding, UIElement? child)
    {
        var mist = new Border
        {
            CornerRadius = new CornerRadius(radius), Padding = padding, Child = child,
            Background = new LinearGradientBrush
            {
                StartPoint = new Windows.Foundation.Point(0.5, 0), EndPoint = new Windows.Foundation.Point(0.5, 1),
                GradientStops =
                {
                    new GradientStop { Color = Argb(0x14FFFFFF), Offset = 0 },
                    new GradientStop { Color = Argb(0x05FFFFFF), Offset = 1 },
                },
            },
        };
        return new Border
        {
            CornerRadius = new CornerRadius(radius), BorderBrush = Brush(0x24FFFFFF), BorderThickness = new Thickness(1), Child = mist,
            Background = new AcrylicBrush
            {
                TintColor = Argb(0xFF14161C), TintOpacity = 0.32, TintLuminosityOpacity = 0.2, FallbackColor = Argb(0xE61C1E25),
            },
        };
    }

    /// <summary>
    /// The one surface of every popup (menus, the 字幕 panel, dialogs, forms): see-through frosted glass.
    /// Two acrylic layers, each with only a light tint: the inner one blurs what the outer one already
    /// blurred, so whatever is behind melts into soft colour instead of showing as text, while the
    /// low tint lets the picture's colours through. A lit top edge, a faint white sheen and a thin outline.
    /// </summary>
    public static Border Popup(double radius, Thickness padding, UIElement? child)
    {
        var corner = new CornerRadius(radius);
        var sheen = new Border
        {
            CornerRadius = corner, Padding = padding, Child = child,
            Background = new LinearGradientBrush
            {
                StartPoint = new Windows.Foundation.Point(0.5, 0), EndPoint = new Windows.Foundation.Point(0.5, 1),
                GradientStops =
                {
                    new GradientStop { Color = Argb(0x1CFFFFFF), Offset = 0 },
                    new GradientStop { Color = Argb(0x06FFFFFF), Offset = 0.45 },
                    new GradientStop { Color = Argb(0x02FFFFFF), Offset = 1 },
                },
            },
        };
        var deeper = new Border
        {
            CornerRadius = corner, Child = sheen,
            Background = new AcrylicBrush
            {
                TintColor = Argb(0xFF101218), TintOpacity = 0.12, TintLuminosityOpacity = 0.18, FallbackColor = Argb(0x00000000),
            },
        };
        return new Border
        {
            CornerRadius = corner, BorderThickness = new Thickness(1), Child = deeper, Tag = sheen,
            Background = new AcrylicBrush
            {
                TintColor = Argb(0xFF14161D), TintOpacity = 0.26, TintLuminosityOpacity = 0.42, FallbackColor = Argb(0xF01C1E25),
            },
            BorderBrush = new LinearGradientBrush
            {
                StartPoint = new Windows.Foundation.Point(0.5, 0), EndPoint = new Windows.Foundation.Point(0.5, 1),
                GradientStops =
                {
                    new GradientStop { Color = Argb(0x4DFFFFFF), Offset = 0 },
                    new GradientStop { Color = Argb(0x14FFFFFF), Offset = 0.5 },
                    new GradientStop { Color = Argb(0x0FFFFFFF), Offset = 1 },
                },
            },
        };
    }

    private static readonly System.Collections.Generic.HashSet<Border> s_frosted = [];

    /// <summary>
    /// Makes a <see cref="Glass"/> or <see cref="Popup"/> surface that sits over the video see-through.
    /// An AcrylicBrush can't blur the video: the SwapChainPanel's picture is composed outside XAML, so
    /// acrylic over it samples nothing and shows a flat dark tint. Over the video the surface is only a
    /// light tint, and the player blurs the picture under every frosted surface on screen
    /// (<see cref="Frosted"/>, <see cref="MpvBlur"/>).
    /// </summary>
    public static Border Frost(Border glass)
    {
        glass.Background = Brush(0x6B101217);
        if (glass.Child is Border inner && inner.Background is AcrylicBrush) inner.Background = null;
        glass.Loaded += (_, _) => s_frosted.Add(glass);
        glass.Unloaded += (_, _) => s_frosted.Remove(glass);
        return glass;
    }

    /// <summary>Every frosted surface currently in a window (UI thread only).</summary>
    public static System.Collections.Generic.IReadOnlyCollection<Border> Frosted => s_frosted;

    /// <summary>The border of a <see cref="Popup"/> whose Child is the content passed in.</summary>
    public static Border PopupContent(Border popup) => (Border)popup.Tag;

    /// <summary>
    /// A system <see cref="ContentDialog"/> in the popup look: the same glass, radius and outline as
    /// menus and forms, MiSans, and pill buttons (white for the main action).
    /// </summary>
    public static T Dress<T>(T dialog) where T : ContentDialog
    {
        var surface = Popup(24, new Thickness(0), null);
        dialog.RequestedTheme = ElementTheme.Dark;
        dialog.Background = surface.Background;
        dialog.BorderBrush = surface.BorderBrush;
        dialog.BorderThickness = new Thickness(1);
        dialog.CornerRadius = new CornerRadius(24);
        dialog.FontFamily = Regular;
        dialog.Resources["ContentDialogPadding"] = new Thickness(32, 28, 32, 24);
        dialog.Resources["ContentDialogTitleMargin"] = new Thickness(0, 0, 0, 14);
        dialog.Resources["ContentDialogButtonSpacing"] = 12.0;
        dialog.Resources["ContentDialogTopOverlay"] = Brush(0);
        dialog.Resources["ContentDialogSeparatorBorderBrush"] = Brush(0);
        dialog.Resources["ContentDialogSmokeFill"] = Brush(0x8C07080B);
        if (dialog.Title is string title)
        {
            var heading = Text(22, bold: true);
            heading.Text = title;
            heading.TextWrapping = TextWrapping.Wrap;
            dialog.Title = heading;
        }
        if (dialog.Content is string words)
        {
            var body = Text(16, color: TextSecondary);
            body.Text = words;
            body.TextWrapping = TextWrapping.Wrap;
            body.LineHeight = 26;
            dialog.Content = body;
        }
        dialog.PrimaryButtonStyle = DialogButton(primary: true);
        dialog.SecondaryButtonStyle = DialogButton(primary: false);
        dialog.CloseButtonStyle = DialogButton(primary: false);
        return dialog;
    }

    private static Style DialogButton(bool primary)
    {
        var style = new Style(typeof(Button));
        style.Setters.Add(new Setter(Control.BackgroundProperty, Brush(primary ? 0xFFFFFFFFu : 0x1FFFFFFFu)));
        style.Setters.Add(new Setter(Control.ForegroundProperty, Brush(primary ? Ink : 0xFFFFFFFFu)));
        style.Setters.Add(new Setter(Control.BorderThicknessProperty, new Thickness(0)));
        style.Setters.Add(new Setter(Control.CornerRadiusProperty, new CornerRadius(20)));
        style.Setters.Add(new Setter(Control.FontFamilyProperty, Bold));
        style.Setters.Add(new Setter(Control.FontSizeProperty, 15.0));
        style.Setters.Add(new Setter(FrameworkElement.MinHeightProperty, 40.0));
        style.Setters.Add(new Setter(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Stretch));
        return style;
    }

    private static readonly System.Text.RegularExpressions.Regex Failed = new("失败|错误|无法|不能|不可用|没有|未能|出错|超时|不支持|断开|拒绝|请先|请检查");
    private static readonly System.Text.RegularExpressions.Regex Done = new("^已|成功|完成");

    /// <summary>提示's mark: a warning for what failed, a tick for what is done, else a plain note (as TvStage.kt's ToastView).</summary>
    public static UIElement NoteMark(string message, double size) =>
        Failed.IsMatch(message) ? PlayerIcons.Create(PlayerIcons.WarningCircle, size, Brush(Warn))
        : Done.IsMatch(message) ? PlayerIcons.Create(PlayerIcons.CheckCircle, size, Brush(Ok))
        : PlayerIcons.Create(PlayerIcons.InfoOutlined, size, Brush(TextSecondary));

    /// <summary>The 提示 pill: popup glass, the mark, then the words.</summary>
    public static Border Note(TextBlock words, Border mark, double radius = 30) =>
        Popup(radius, new Thickness(22, 14, 30, 14), new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12, Children = { mark, words } });

    /// <summary>「4K」 / 「HDR10」 in a thin frame.</summary>
    public static Border Badge(string text, uint color)
    {
        const double height = 30;
        var words = Text(height * 0.58, bold: true, color: color);
        words.Text = text;
        return new Border
        {
            Height = height, Padding = new Thickness(height * 0.28, 0, height * 0.28, 0), CornerRadius = new CornerRadius(height * 0.18),
            BorderBrush = Brush(color), BorderThickness = new Thickness(height / 14), Child = words,
        };
    }

    /// <summary>The picture's range: 「杜比视界」 as Dolby writes it, the other kinds in a frame, SDR small and grey.</summary>
    public static FrameworkElement RangeBadge(string range)
    {
        TextBlock Word(string text, double size, Windows.UI.Text.FontWeight weight, uint color = 0xFFFFFFFF)
        {
            var words = Text(size, color: color);
            (words.Text, words.FontWeight, words.VerticalAlignment) = (text, weight, VerticalAlignment.Center);
            return words;
        }
        if (range == "SDR") return Word(range, 16.5, Microsoft.UI.Text.FontWeights.SemiBold, 0x99FFFFFF);
        if (range != "杜比视界") return Badge(range, 0xFFFFD27A);
        return new StackPanel
        {
            Orientation = Orientation.Horizontal, Height = 30, Spacing = 6,
            Children =
            {
                PlayerIcons.Create(PlayerIcons.Dolby, 24, Brush(0xFFFFFFFF)), Word("DOLBY", 16.8, Microsoft.UI.Text.FontWeights.ExtraBold), Word("VISION", 16.8, Microsoft.UI.Text.FontWeights.Light),
            },
        };
    }

    /// <summary>A button that never takes the keyboard: every key belongs to the player.</summary>
    private static Button Bare(string name, double radius, uint idle)
    {
        var button = new Button
        {
            IsTabStop = false, AllowFocusOnInteraction = false, Padding = new Thickness(0), BorderThickness = new Thickness(0),
            CornerRadius = new CornerRadius(radius), MinWidth = 0, MinHeight = 0, UseSystemFocusVisuals = false,
            HorizontalContentAlignment = HorizontalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center, RenderTransformOrigin = new Windows.Foundation.Point(0.5, 0.5),
            RenderTransform = new CompositeTransform(),
        };
        AutomationProperties.SetName(button, name);
        Background(button, idle, 0xFFFFFFFF);
        return button;
    }

    public static void Background(Button button, uint idle, uint hover)
    {
        button.Background = Brush(idle);
        button.Resources["ButtonBackgroundPointerOver"] = Brush(hover);
        button.Resources["ButtonBackgroundPressed"] = Brush(hover);
        button.Resources["ButtonBackgroundDisabled"] = Brush(0);
    }

    /// <summary>Calls <paramref name="paint"/> when the pointer comes and goes, and grows the button a little.</summary>
    private static void Hover(Button button, double scale, Action<bool> paint)
    {
        var over = false;
        void Set(bool on)
        {
            on = on && button.IsEnabled;
            over = on;
            Motion.Scale(button, on ? scale : 1);
            paint(on);
        }
        Motion.Press(button, button, () => over ? scale : 1);
        button.PointerEntered += (_, _) => Set(true);
        button.PointerExited += (_, _) => Set(false);
        button.PointerCanceled += (_, _) => Set(false);
        button.PointerCaptureLost += (_, e) => { if (!IsOver(button, e)) Set(false); };
        button.IsEnabledChanged += (_, _) => Set(false);
        paint(false);
    }

    private static bool IsOver(FrameworkElement element, PointerRoutedEventArgs e)
    {
        var p = e.GetCurrentPoint(element).Position;
        return p.X >= 0 && p.Y >= 0 && p.X <= element.ActualWidth && p.Y <= element.ActualHeight;
    }

    /// <summary>Separate translucent buttons keep the picture between them clear for subtitles.</summary>
    public static Button TextButton(TextBlock label, Action click, bool selected = false)
    {
        var button = Bare(label.Text, 18, 0);
        button.Margin = new Thickness(12, 0, 0, 0);
        button.Padding = new Thickness(21, 10, 21, 10);
        button.BorderThickness = new Thickness(1);
        SelectTextButton(button, selected);
        button.Content = label;
        button.Click += (_, _) => click();
        Hover(button, 1.035, on => label.Foreground = Brush(on ? Ink : 0xFFFFFFFF));
        return button;
    }

    public static void SelectTextButton(Button button, bool selected)
    {
        button.Background = Brush(selected ? 0x40FFFFFFu : 0x5010141Cu);
        button.BorderBrush = Brush(selected ? 0xB3FFFFFFu : 0x33FFFFFFu);
    }

    public static TextBlock ButtonLabel(string text)
    {
        var label = Text(26, bold: true);
        label.Text = text;
        return label;
    }

    /// <summary>A pill in the slider panel: 「恢复默认」「完成」.</summary>
    public static Button Pill(string text, bool primary, Action click)
    {
        var label = Text(19, bold: true, color: primary ? Ink : 0xFFFFFFFF);
        label.Text = text;
        var button = Bare(text, 22, primary ? 0xFFFFFFFF : 0x1FFFFFFFu);
        Background(button, primary ? 0xFFFFFFFF : 0x1FFFFFFFu, primary ? 0xFFFFFFFF : 0x1FFFFFFFu);
        button.Height = 44;
        button.Padding = new Thickness(24, 0, 24, 0);
        button.Content = label;
        button.Click += (_, _) => click();
        Hover(button, 1.04, _ => { });
        return button;
    }

    /// <summary>A round icon button; the icon and name can change while it is shown.</summary>
    public sealed class IconButton
    {
        private readonly Func<string, bool, UIElement> _draw;
        private string _icon;
        private bool _hover;
        private string _name;

        public Button View { get; }

        public IconButton(string icon, string name, Action click, double iconSize = 32, double size = 64, Func<string, bool, UIElement>? draw = null)
        {
            _icon = icon;
            _name = name;
            _draw = draw ?? ((data, hover) => PlayerIcons.Create(data, iconSize,
                Brush(!View!.IsEnabled ? TextTertiary : hover ? Ink : 0xFFFFFFFF)));
            View = Bare(name, size / 2, 0);
            View.Width = View.Height = size;
            View.Margin = new Thickness(4, 0, 4, 0);
            ToolTipService.SetToolTip(View, name);
            View.Click += (_, _) => click();
            Hover(View, 1.06, on => { _hover = on; Draw(); });
        }

        public void Set(string icon, string name)
        {
            if (icon == _icon && name == _name) return;
            _icon = icon;
            _name = name;
            AutomationProperties.SetName(View, name);
            ToolTipService.SetToolTip(View, name);
            Draw();
        }

        public void Draw() => View.Content = _draw(_icon, _hover);

        /// <summary>A soft disc behind the icon while what it opened is showing.</summary>
        public void Select(bool on) => View.Background = Brush(on ? 0x2EFFFFFFu : 0);
    }

    /// <summary>A bar button's words (「1080P」「选集」「倍速」): bold, no frame, dark on the hover disc.</summary>
    public static UIElement WordGlyph(string text, bool hover)
    {
        var words = Text(26, bold: true, color: hover ? Ink : 0xFFFFFFFF);
        words.Text = text;
        words.TextTrimming = TextTrimming.None;
        words.HorizontalAlignment = HorizontalAlignment.Center;
        return words;
    }

    /// <summary>「弹」 in a ring; a slash across it while danmaku is off.</summary>
    public static UIElement DanmakuGlyph(bool on, bool hover)
    {
        var color = hover ? Ink : 0xFFFFFFFF;
        var word = Text(14, bold: true, color: color);
        word.Text = "弹";
        word.HorizontalAlignment = HorizontalAlignment.Center;
        var glyph = new Grid { Width = 36, Height = 36, IsHitTestVisible = false };
        glyph.Children.Add(new Border
        {
            Width = 26, Height = 26, CornerRadius = new CornerRadius(13), BorderBrush = Brush(color), BorderThickness = new Thickness(2), Child = word,
        });
        if (!on)
        {
            glyph.Children.Add(new Border
            {
                Width = 34, Height = 2.6, CornerRadius = new CornerRadius(1.3), Background = Brush(color),
                BorderBrush = Brush(hover ? 0xFFFFFFFF : Ink), BorderThickness = new Thickness(0.6),
                VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center,
                RenderTransformOrigin = new Windows.Foundation.Point(0.5, 0.5), RenderTransform = new RotateTransform { Angle = -45 },
            });
        }
        return glyph;
    }

    /// <summary>「弹」 in a rounded frame with a gear on its corner: the 弹幕设置 button beside the on/off one.</summary>
    public static UIElement DanmakuSettingsGlyph(bool hover)
    {
        var color = hover ? Ink : 0xFFFFFFFF;
        var word = Text(14, bold: true, color: color);
        word.Text = "弹";
        word.HorizontalAlignment = HorizontalAlignment.Center;
        // The disc under the gear keeps it apart from the frame.
        var gear = new Border
        {
            Width = 19, Height = 19, CornerRadius = new CornerRadius(9.5), Background = Brush(hover ? 0xFFFFFFFF : Ink),
            HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Bottom,
            Child = PlayerIcons.Create(PlayerIcons.Settings, 17, Brush(color)),
        };
        return new Grid
        {
            Width = 36, Height = 36, IsHitTestVisible = false,
            Children =
            {
                new Border { Width = 28, Height = 26, CornerRadius = new CornerRadius(6), BorderBrush = Brush(color), BorderThickness = new Thickness(2), Child = word },
                gear,
            },
        };
    }

    /// <summary>A thin line between groups of bar buttons.</summary>
    public static Border Separator() => new()
    {
        Width = 1.5, Height = 26, Margin = new Thickness(14, 0, 14, 0), Background = Brush(0x4DFFFFFF),
        VerticalAlignment = VerticalAlignment.Center, IsHitTestVisible = false,
    };

    /// <summary>+1 for a wheel turn away from the viewer, -1 towards.</summary>
    public static int Wheel(PointerRoutedEventArgs e, UIElement on) => e.GetCurrentPoint(on).Properties.MouseWheelDelta > 0 ? 1 : -1;
}
#endif
