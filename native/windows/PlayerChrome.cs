using System;
using System.Globalization;

namespace Viora.WinUI;

/// <summary>Desktop player metrics from Viora v0.17.8's theme and PlayerOsd.</summary>
internal readonly record struct PlayerChrome(
    double HorizontalInset, double TopInset, double TitleSize, double TopButton,
    double TitleLeadingGap, double StatusSize, double NoticeBottom, double SeekPreviewScale)
{
    // PlayerOsd: the icon inset is outside the button, not part of its hit area.
    internal double TitleTrailingGap => 24 * SeekPreviewScale;
    internal double ClockLeadingGap => 20 * SeekPreviewScale;
    internal double TopButtonSideInset => 4 * SeekPreviewScale;

    internal double TimeColumn => 120 * SeekPreviewScale;
    internal double TimeText => 24 * SeekPreviewScale;
    internal double BottomRowGap => 14 * SeekPreviewScale;
    internal double PlayWidth => 76 * SeekPreviewScale;
    internal double PlayGlyph => 50 * SeekPreviewScale;

    internal const int AutoHideSeconds = 5;
    internal const string IdleTitle = "Viora";
    internal const string PlayingShortcutHint = "空格 / K 暂停    ← → 或 J L 跳转    Shift + ← → 60 秒    0–9 定位    Esc 退出";

    internal static PlayerChrome AtWidth(double width)
    {
        double scale = double.IsFinite(width) ? Math.Max(.6, width / 2240d) : .6;
        return new(96 * scale, 54 * scale, 32 * scale, 64 * scale,
            16 * scale, 22 * scale, 42 * scale, scale);
    }

    // v0.17.8 uses the off glyph for mute OR exactly zero, low below 50%.
    // Segoe MDL2: Mute, Volume1 (one wave), and the existing Volume glyph.
    internal static string VolumeGlyph(double volume, bool muted) =>
        muted || volume == 0 ? "\uE74F" : volume < .5 ? "\uE993" : "\uE767";

    internal static string RateChoiceLabel(double rate) =>
        rate.ToString("0.##", CultureInfo.InvariantCulture) + "x";

    // These available steps are exactly representable. An unlisted backend
    // rate has no selection; rounding or marking the requested rate lies.
    internal static string RateChoiceText(string label, double rate, double applied) =>
        rate == applied ? label + "  ✓" : label;

    internal static bool HasVisibleNotice(string text, bool hasPlayer) =>
        !hasPlayer || !string.Equals(text, PlayingShortcutHint, StringComparison.Ordinal);
}
