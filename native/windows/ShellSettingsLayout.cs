using System;

namespace Viora.WinUI;

// Windows layout in v0.17.8 settings_page.dart and compact ui/widgets/form.dart.
internal static class ShellSettingsLayout
{
    public const double CategoryWidth = 340;
    public const double Gutter = 48;
    public const double Title = 40;
    public const double TitleGap = 24;
    public const double SearchHeight = 48;
    public const double SearchGap = 20;
    public const double CategoryHeight = 48;
    public const double CategoryGap = 10;
    public const double CategoryFont = 19;
    public const double CategoryIcon = 21;
    public const double CategoryPadding = 16;
    public const double CategoryInnerGap = 14;
    public const double ActiveWidth = 3;
    public const double ActiveHeight = 20;
    public const double PanelPadding = 36;
    public const double PanelRadius = 24;
    public const double SectionTitle = 24;
    public const double SectionGap = 16;
    public const double Label = 17;
    public const double LabelGap = 8;
    public const double GroupGap = 20;
    public const double ChoiceHeight = 44;
    public const double ChoiceFont = 18;
    public const double ChoicePadding = 22;
    public const double ChoiceGap = 10;

    public const uint Panel = 0x0DFFFFFF;
    public const uint PanelBorder = 0x14FFFFFF;
    public const uint CategorySelected = 0x14FFFFFF;
    public const uint Search = 0x0FFFFFFF;
    public const uint ChoiceIdle = 0x0AFFFFFF;
    public const uint ChoiceSelected = 0x29FFFFFF;
    public const uint ChoiceSelectedBorder = 0xB3FFFFFF;

    public static double PanelHeight(double viewportHeight, double scale) =>
        Math.Max(0, viewportHeight - (ShellLayout.PageTop + ShellLayout.SafeTop) * scale);
}
