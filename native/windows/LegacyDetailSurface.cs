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

    /// <summary>Title art (a TMDB logo) in place of the title text.</summary>
    internal void ShowTitleArt(FrameworkElement art)
    {
        int at = _summary.Children.IndexOf(_info);
        if (at < 0) at = 0;
        foreach (var old in _summary.Children)
            if (old is Image) { _summary.Children.Remove(old); break; }
        if (_summary.Children.IndexOf(_info) is var i and >= 0) _summary.Children[i] = art;
        else _summary.Children.Insert(at, art);
    }

    /// <summary>Whether <paramref name="below"/> is this page's lower part.</summary>
    internal bool Contains(UIElement below) => ReferenceEquals(_below.Child, below);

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
            _scrollShade.Opacity = .5 * Math.Clamp(_scroll.VerticalOffset / (500 * DetailScale()), 0, 1);
    }

    private double DetailScale() => ShellLayout.Scale(ActualWidth);

    private void SetViewport()
    {
        var scale = DetailScale();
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
