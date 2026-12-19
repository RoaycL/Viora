using System;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace Viora.WinUI;

internal sealed partial class LegacyPopulatedHomeSurface
{
    private readonly Border _titleFrame;
    private readonly Windows.UI.ViewManagement.UISettings _homeTextSettings = new();

    private static TextBlock BuildHomeHeroTitle() => new()
    {
        FontFamily = new FontFamily("ms-appx:///Assets/Fonts/MiSans-700.ttf#MiSans"),
        FontWeight = Microsoft.UI.Text.FontWeights.Bold,
        Foreground = Paint(0xFFFFFFFF),
        TextWrapping = TextWrapping.Wrap,
        TextTrimming = TextTrimming.CharacterEllipsis,
        LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
        MaxLines = 2,
        HorizontalAlignment = HorizontalAlignment.Left,
        VerticalAlignment = VerticalAlignment.Bottom,
    };

    private void ApplyHomeHeroTypography(double scale)
    {
        // v0.17.8 HomeHero and VText.titleFor: compact by actual Hero
        // height, UTF-16 title length, and two design units of tracking.
        bool compact = _hero.MinHeight < 740 * scale;
        bool longTitle = _title.Text.Length > 8;
        double fontSize = compact ? (longTitle ? 56 : 76) : (longTitle ? 72 : 100);
        double gap = compact ? 16 : 22;
        double textScale = Math.Max(1, _homeTextSettings.TextScaleFactor);
        _title.FontSize = fontSize * scale;
        _title.LineHeight = fontSize * scale;
        _title.CharacterSpacing = (int)Math.Round(2000 / fontSize);
        _titleFrame.MaxWidth = Math.Max(0, Math.Min(760 * scale, ActualWidth - (176 + 96) * scale));
        _titleFrame.MinHeight = (compact ? 76 : 100) * scale * textScale;
        // Round the maximum outwards: WinUI rounds around the physical
        // pixel grid, so a fractional 2× line limit would otherwise allow
        // only one complete line at some widths/DPI scales.
        double dpi = XamlRoot?.RasterizationScale ?? 1;
        double maxHeight = (compact ? 112 : 160) * scale * textScale;
        _titleFrame.MaxHeight = Math.Ceiling(maxHeight * dpi) / dpi;
        _heading.Spacing = gap * scale;

        // The old desktop no-Play information block was 20 design units
        // above the 56-unit bottom, still reserving two gaps and one body
        // line for an empty overview. Match that title anchor without
        // inventing text or moving the existing native Detail action.
        const double detailsHeight = 70, noPlayInfoInset = 20, summarySpacing = 20;
        double overviewLine = (compact ? 22 : 24) * 1.6 * textScale;
        bool hasSummary = _summary.Visibility == Visibility.Visible;
        _heading.Margin = new Thickness(0, 0, 0,
            (hasSummary ? summarySpacing : Math.Max(0, noPlayInfoInset + 2 * gap + overviewLine - detailsHeight)) * scale);
        _summary.Margin = new Thickness(0, 0, 0, summarySpacing * scale);
    }
}
