using System;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;

namespace Viora.WinUI;

// Shared presentation for provider items and metadata-only recommendations.
// Data, actions, focus restoration and navigation stay with the caller.
internal sealed class LegacyDetailSurface : Grid
{
    private readonly ScrollViewer _scroll;
    private readonly Border _hero;
    private readonly Border _below;
    private readonly FrameworkElement _info;
    private readonly TextBlock? _detailTitle;
    private readonly StackPanel _summary;
    private readonly StackPanel _page;
    private readonly Border _scrollShade;
    private readonly Windows.UI.ViewManagement.UISettings _uiSettings = new();

    internal LegacyDetailSurface(ImageSource? backdrop, Brush fallback, string title,
        UIElement actions, UIElement below)
        : this(backdrop, fallback, BuildDetailTitle(title), actions, below)
    {
        _detailTitle = (TextBlock)_info;
        ApplyTitleScale(ShellLayout.MinimumScale);
    }

    internal LegacyDetailSurface(
        ImageSource? backdrop, Brush fallback, FrameworkElement info,
        UIElement actions, UIElement below)
    {
        _info = info;
        Background = Paint(ShellLayout.Background);
        Children.Add(new Border
        {
            Background = fallback, IsHitTestVisible = false,
        });
        if (backdrop is not null)
        {
            Children.Add(new Image
            {
                Source = backdrop, Stretch = Stretch.UniformToFill,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                VerticalAlignment = VerticalAlignment.Stretch,
                IsHitTestVisible = false,
            });
        }

        Children.Add(Gradient(new(0, 0), new(1, 0),
            (0, 0x9907080B), (.32, 0x8007080B), (.65, 0x1F07080B), (1, 0x0007080B)));
        Children.Add(Gradient(new(.5, 0), new(.5, 1),
            (.4, 0x0007080B), (.66, 0xD907080B), (.82, ShellLayout.Background)));
        _scrollShade = new Border { Background = Paint(ShellLayout.Background), IsHitTestVisible = false, Opacity = 0 };
        Children.Add(_scrollShade);

        _summary = new StackPanel { VerticalAlignment = VerticalAlignment.Bottom };
        _info.HorizontalAlignment = HorizontalAlignment.Left;
        _summary.Children.Add(_info);
        _summary.Children.Add(actions);
        _hero = new Border { Child = _summary };
        _page = new StackPanel();
        _page.Children.Add(_hero);
        _below = new Border { Child = below };
        _page.Children.Add(_below);
        _scroll = new ScrollViewer
        {
            Content = _page, VerticalScrollMode = ScrollMode.Enabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Hidden,
            HorizontalScrollMode = ScrollMode.Disabled,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            IsTabStop = false,
        };
        Children.Add(_scroll);
        SizeChanged += (_, _) => SetViewport();
        _scroll.ViewChanged += (_, _) =>
            _scrollShade.Opacity = .5 * Math.Clamp(_scroll.VerticalOffset / (500 * Scale()), 0, 1);
    }

    private double Scale() => ShellLayout.Scale(ActualWidth);

    private void SetViewport()
    {
        var scale = Scale();
        var textScale = Math.Max(1, _uiSettings.TextScaleFactor);
        double minimum = 600 + (textScale - 1) * 280;
        _hero.MinHeight = Math.Clamp(ActualHeight * .68, minimum * scale, Math.Max(minimum, 1100) * scale);
        _hero.Padding = new Thickness(96 * scale, 72 * scale, 96 * scale, 56 * scale);
        _below.Padding = new Thickness(96 * scale, 0, 0, 0);
        _summary.Spacing = 36 * scale;
        _info.MaxWidth = Math.Min(1000 * scale, Math.Max(0, ActualWidth - 192 * scale));
        ApplyTitleScale(scale);
        _page.Padding = new Thickness(0, 0, 0, 24 * scale);
    }

    // Flutter v0.17.8 VText.titleFor and _Title: 8 UTF-16 units, two
    // lines, 2 design units tracking. The shipped MiSans family tops out at
    // weight 700; reuse that packaged bold face rather than a system font.
    private static double TitleSize(string text) => text.Length > 8 ? 72 : 100;

    private static TextBlock BuildDetailTitle(string title) => new()
    {
        Text = title,
        FontFamily = new FontFamily("ms-appx:///Assets/Fonts/MiSans-700.ttf#MiSans"),
        FontWeight = Microsoft.UI.Text.FontWeights.Bold,
        Foreground = Paint(0xFFFFFFFF),
        CharacterSpacing = (int)Math.Round(2000 / TitleSize(title)),
        TextWrapping = TextWrapping.Wrap,
        TextTrimming = TextTrimming.CharacterEllipsis,
        LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
        MaxLines = 2,
    };

    private void ApplyTitleScale(double scale)
    {
        if (_detailTitle is not { } title) return;
        var size = TitleSize(title.Text) * scale;
        title.FontSize = size;
        title.LineHeight = size;
    }

    // Detail's existing action keeps a real WinUI Button and its default
    // template in contrast themes. Only its normal-theme presentation changes.
    internal static Button MakeBackAction(Microsoft.UI.WindowId windowId)
    {
        var button = new Button { Content = "返回首页" };
        var scale = new ScaleTransform();
        var settings = new Windows.UI.ViewManagement.UISettings();
        var ink = Paint(0xFF0B0C10);
        var white = Paint(0xFFFFFFFF);
        var pressed = Paint(0xFFDFDFDF);
        var idle = Paint(0x1FFFFFFF);
        var edge = Paint(0x2EFFFFFF);
        var font = new FontFamily("ms-appx:///Assets/Fonts/MiSans-400.ttf#MiSans");
        Microsoft.UI.System.ThemeSettings? theme = null;
        XamlRoot? root = null;
        bool styled = false;
        long pressedToken = 0;

        void PaintCurrent()
        {
            if (root is null || root != button.XamlRoot) return;
            if (theme is null || theme.HighContrast)
            {
                if (!styled) return;
                styled = false;
                button.ClearValue(FrameworkElement.StyleProperty);
                button.ClearValue(FrameworkElement.HeightProperty);
                button.ClearValue(Control.FontFamilyProperty);
                button.ClearValue(Control.FontSizeProperty);
                button.ClearValue(Control.PaddingProperty);
                button.ClearValue(Control.HorizontalContentAlignmentProperty);
                button.ClearValue(Control.VerticalContentAlignmentProperty);
                button.ClearValue(Control.CornerRadiusProperty);
                button.ClearValue(Control.BackgroundProperty);
                button.ClearValue(Control.ForegroundProperty);
                button.ClearValue(Control.BorderBrushProperty);
                button.ClearValue(Control.BorderThicknessProperty);
                button.ClearValue(UIElement.RenderTransformProperty);
                button.ClearValue(UIElement.RenderTransformOriginProperty);
                return;
            }

            if (!styled)
            {
                styled = true;
                button.Style = (Style)Application.Current.Resources["VioraShellChromeButton"];
                button.FontFamily = font;
                button.HorizontalContentAlignment = HorizontalAlignment.Center;
                button.VerticalContentAlignment = VerticalAlignment.Center;
                button.RenderTransformOrigin = new Point(0, .5);
                button.RenderTransform = scale;
            }

            bool focused = button.FocusState != FocusState.Unfocused && button.IsEnabled;
            double s = ShellLayout.Scale(root.Size.Width);
            button.Height = 68 * s;
            button.CornerRadius = new CornerRadius(34 * s);
            // 32 design units per side, including the one-unit border.
            button.Padding = new Thickness(31 * s, 0, 31 * s, 0);
            button.FontSize = 24 * s;
            button.Background = focused ? (button.IsPressed ? pressed : white) : idle;
            button.Foreground = focused ? ink : white;
            button.BorderBrush = focused ? button.Background : edge;
            button.BorderThickness = new Thickness(s);
            scale.ScaleX = scale.ScaleY = focused && settings.AnimationsEnabled ? 1.02 : 1;
        }

        void OnRootChanged(XamlRoot sender, XamlRootChangedEventArgs args) => PaintCurrent();
        void OnThemeChanged(Microsoft.UI.System.ThemeSettings sender, object args) =>
            button.DispatcherQueue.TryEnqueue(() =>
            {
                if (ReferenceEquals(theme, sender)) PaintCurrent();
            });

        button.Loaded += (_, _) =>
        {
            if (root is not null || button.XamlRoot is not { } mounted) return;
            root = mounted;
            root.Changed += OnRootChanged;
            pressedToken = button.RegisterPropertyChangedCallback(Microsoft.UI.Xaml.Controls.Primitives.ButtonBase.IsPressedProperty,
                (_, _) => PaintCurrent());
            try
            {
                theme = Microsoft.UI.System.ThemeSettings.CreateForWindowId(windowId);
                theme.Changed += OnThemeChanged;
            }
            catch (Exception e) when (e is System.Runtime.InteropServices.COMException or ArgumentException or InvalidOperationException)
            {
                theme = null; // Keep the native template when contrast status is unavailable.
            }
            PaintCurrent();
        };
        button.Unloaded += (_, _) =>
        {
            if (theme is not null) theme.Changed -= OnThemeChanged;
            if (root is not null)
            {
                root.Changed -= OnRootChanged;
                button.UnregisterPropertyChangedCallback(Microsoft.UI.Xaml.Controls.Primitives.ButtonBase.IsPressedProperty, pressedToken);
            }
            theme = null;
            root = null;
        };
        button.GotFocus += (_, _) => PaintCurrent();
        button.LostFocus += (_, _) => button.DispatcherQueue.TryEnqueue(PaintCurrent);
        return button;
    }

    private static Border Gradient(Point from, Point to, params (double Offset, uint Argb)[] stops)
    {
        var brush = new LinearGradientBrush { StartPoint = from, EndPoint = to };
        foreach (var (offset, argb) in stops)
            brush.GradientStops.Add(new GradientStop { Offset = offset, Color = ColorOf(argb) });
        return new Border { Background = brush, IsHitTestVisible = false };
    }

    private static SolidColorBrush Paint(uint argb) => new(ColorOf(argb));

    private static Windows.UI.Color ColorOf(uint argb) =>
        Windows.UI.Color.FromArgb((byte)(argb >> 24), (byte)(argb >> 16), (byte)(argb >> 8), (byte)argb);
}
