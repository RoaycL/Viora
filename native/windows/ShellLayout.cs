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
