using System;

namespace Viora.WinUI;

internal enum ShellPage { Home, Library, Favorites, History, Downloads, Settings, Search }

internal static class ShellLayout
{
    // Stable lib/app/theme.dart, lib/app/app.dart and lib/ui/nav/side_nav_rail.dart.
    public const double Width = 2240;
    public const double MinimumScale = .6;
    public const double RailLeft = 24;
    public const double RailCollapsed = 88;
    public const double RailExpanded = 280;
    public const double ContentLeft = 176;
    public const double SafeTop = 54;
    public const double SafeRight = 96;
    public const double PageTop = 130;

    // Windows release v0.17.8: ui/nav/{side_nav_rail,top_right_bar}.dart,
    // ui/widgets/status_bar.dart and app/theme.dart. Distances are in 2240-wide design units.
    public const double RailHorizontalPadding = 16;
    public const double RailVerticalPadding = 28;
    public const double RailRadius = 24;
    public const double RailRow = 56;
    public const double RailRowGap = 14;
    public const double RailRowRadius = 10;
    public const double RailLabel = 22;
    public const double RailLabelGap = 4;
    public const double RailFocusScale = 1.04;
    public const double Glyph = 28;
    public const double Logo = 44;
    public const double LogoWordmark = 30;
    public const double LogoWordmarkGap = 10;
    public const double LogoBottomGap = 32;
    public const double RuleWidth = 32;
    public const double RuleLeft = 12;
    public const double RuleTop = 4;
    public const double RuleBottom = 18;
    public const double Search = 50;
    public const double ClockHorizontalPadding = 18;
    public const double ClockVerticalPadding = 8;
    public const double StatusGap = 14;

    public const uint Background = 0xFF07080B;
    public const uint Glass = 0x14FFFFFF;
    public const uint GlassBorder = 0x1FFFFFFF;
    public const uint RailOpen = 0x2914161E;
    public const uint RailSelected = 0x29FFFFFF;
    public const uint RailIdleInk = 0x9EFFFFFF;
    public const uint RailFocusInk = 0xFF0B0C10;
    public const uint RailRule = 0x24FFFFFF;
    public const uint ClockInk = 0xEBFFFFFF;
    public const uint SearchIdle = 0x1FFFFFFF;
    public const uint SearchSelected = 0x33FFFFFF;
    public const uint SearchBorder = 0x1AFFFFFF;
    public const uint SearchIdleInk = 0xD9FFFFFF;

    public const int StartupWidth = 1600;
    public const int StartupHeight = 900;

    // WorkArea and AppWindow are in physical pixels; the stable default is in DIPs.
    public static (int X, int Y, int Width, int Height) FirstWindow(
        int x, int y, int width, int height, uint dpi)
    {
        double scale = dpi is >= 96 and <= 768 ? dpi / 96d : 1;
        if (width <= 0 || height <= 0) return (x, y, 0, 0);
        int wide = (int)(StartupWidth * scale);
        int high = (int)(StartupHeight * scale);
        double fit = Math.Min(1, Math.Min(width / (double)wide, height / (double)high));
        wide = Math.Max(1, (int)Math.Floor(wide * fit));
        high = Math.Max(1, (int)Math.Floor(high * fit));
        return (x + (width - wide) / 2, y + (height - high) / 2, wide, high);
    }

    public static double Scale(double width) =>
        double.IsFinite(width) ? Math.Max(MinimumScale, width / Width) : MinimumScale;

    public static string Label(ShellPage page) => page switch
    {
        ShellPage.Home => "首页",
        ShellPage.Library => "资源库",
        ShellPage.Favorites => "收藏",
        ShellPage.History => "观看记录",
        ShellPage.Downloads => "下载",
        ShellPage.Settings => "设置",
        ShellPage.Search => "搜索",
        _ => throw new ArgumentOutOfRangeException(nameof(page)),
    };
}
