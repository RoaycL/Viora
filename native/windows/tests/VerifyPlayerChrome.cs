#!/usr/bin/env dotnet
#:include ../PlayerChrome.cs
#:property PublishAot=false
using System;
using Viora.WinUI;

var design = PlayerChrome.AtWidth(2240);
Check(design.HorizontalInset == 96 && design.TopInset == 54 && design.TitleSize == 32,
    "Follows v0.17.8 desktop safe area and title type.");
Check(design.TopButton == 64 && design.TopButtonSideInset == 4 && design.TitleLeadingGap == 16 &&
    design.TitleTrailingGap == 24 && design.ClockLeadingGap == 20 && design.StatusSize == 22 &&
    design.NoticeBottom == 42, "Keeps the shipped PlayerOsd control geometry.");
Check(design.TimeColumn == 120 && design.TimeText == 24 && design.BottomRowGap == 14 &&
    design.PlayWidth == 76 && design.PlayGlyph == 50, "Follows the old playback bar dimensions.");
var desktop = PlayerChrome.AtWidth(1600);
CloseTo(desktop.HorizontalInset, 1600d / 2240 * 96);
CloseTo(desktop.TitleSize, 1600d / 2240 * 32);
CheckHeader(desktop, 71.4285714, 131.4285714, 51.4285714, 17.1428571);
CheckHeader(PlayerChrome.AtWidth(960), 60, 110.4, 43.2, 14.4);
Check(PlayerChrome.AtWidth(1280).SeekPreviewScale == .6 && PlayerChrome.AtWidth(960).SeekPreviewScale == .6 &&
    PlayerChrome.AtWidth(double.NaN).SeekPreviewScale == .6, "Maintains the old desktop minimum scale.");
Check(PlayerChrome.AutoHideSeconds == 5, "Preserves the stable hide interval.");
Check(!PlayerChrome.HasVisibleNotice(PlayerChrome.PlayingShortcutHint, true), "No permanent debug footer during playback.");
Check(PlayerChrome.HasVisibleNotice("解码失败 (0x80004005)", true) &&
    PlayerChrome.HasVisibleNotice(PlayerChrome.PlayingShortcutHint, false), "Keep errors and idle guidance visible.");
Check(PlayerChrome.VolumeGlyph(0, false) == "\uE74F" &&
    PlayerChrome.VolumeGlyph(0.8, true) == "\uE74F" &&
    PlayerChrome.VolumeGlyph(double.Epsilon, false) == "\uE993" &&
    PlayerChrome.VolumeGlyph(Math.BitDecrement(.5), false) == "\uE993" &&
    PlayerChrome.VolumeGlyph(.5, false) == "\uE767" &&
    PlayerChrome.VolumeGlyph(1, false) == "\uE767", "Uses the exact legacy mute and half-volume boundaries.");
Check(PlayerChrome.RateChoiceLabel(1.25) == "1.25x" &&
    PlayerChrome.RateChoiceText("1.25x", 1.25, 1.25) == "1.25x  ✓" &&
    PlayerChrome.RateChoiceText("1.25x", 1.25, Math.BitIncrement(1.25)) == "1.25x" &&
    PlayerChrome.RateChoiceText("1x", 1, double.NaN) == "1x", "Marks only an exact applied rate, never a rounded guess.");
Console.WriteLine("viora_winui_stable_player_chrome=passed");

static void CheckHeader(PlayerChrome layout, double closeLeft, double titleLeft, double buttonPitch, double clockGap)
{
    CloseTo(layout.HorizontalInset + layout.TopButtonSideInset, closeLeft);
    CloseTo(layout.HorizontalInset + layout.TopButton + 2 * layout.TopButtonSideInset + layout.TitleLeadingGap, titleLeft);
    CloseTo(layout.TopButton + 2 * layout.TopButtonSideInset, buttonPitch);
    CloseTo(layout.ClockLeadingGap + layout.TopButtonSideInset, clockGap);
}

static void CloseTo(double measured, double expected) =>
    Check(Math.Abs(measured - expected) < .0001, "Stable design is proportionally scaled.");

static void Check(bool ok, string reason)
{
    if (!ok) throw new InvalidOperationException(reason);
}
