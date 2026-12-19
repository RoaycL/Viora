using System;

namespace Viora.WinUI;

// Flutter v0.17.8 home_page.dart:_Welcome, home_hero.dart:heightOf and PillButton.
internal static class ShellHomeLayout
{
    public const double CopyWidth = 980;
    public const double ButtonBottom = 56;
    public const double Title = 112;
    public const double Body = 24;
    public const double ActionGap = 32;
    public const double PrimaryHeight = 76;
    public const double SecondaryHeight = 68;

    // v0.17.8 home_page.dart:_HomeRowStatus for the first non-Hero section.
    public const double OfflineStatusTop = 12;
    public const double OfflineStatusTitle = 28;
    public const double OfflineStatusGap = 20;
    public const double OfflineStatusNote = 22;
    public const double OfflineActionTop = 120;
    public const double OfflineActionHeight = 68;

    // Inputs and return are window DIPs; the constants are in design units.
    public static double HeroHeight(double viewportHeight, double scale) =>
        Math.Clamp(viewportHeight * .68, 600 * scale, 1100 * scale);
}
