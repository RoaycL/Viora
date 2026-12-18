#!/usr/bin/env dotnet
#:include ../PlayerChrome.cs
#:property PublishAot=false
using System;
using Viora.WinUI;

var design = PlayerChrome.AtWidth(2240);
Check(design.HorizontalInset == 96 && design.TopInset == 54 && design.TitleSize == 32,
    "Follows v0.17.8 desktop safe area and title type.");
Check(design.TopButton == 64 && design.TitleGap == 16 && design.StatusSize == 22 && design.NoticeBottom == 42,
    "Keeps the shipped PlayerOsd control geometry.");
Check(design.TimeColumn == 120 && design.TimeText == 24 && design.BottomRowGap == 14 &&
    design.PlayWidth == 76 && design.PlayGlyph == 50, "Follows the old playback bar dimensions.");
var desktop = PlayerChrome.AtWidth(1600);
CloseTo(desktop.HorizontalInset, 1600d / 2240 * 96);
CloseTo(desktop.TitleSize, 1600d / 2240 * 32);
Check(PlayerChrome.AtWidth(1280).SeekPreviewScale == .6 && PlayerChrome.AtWidth(960).SeekPreviewScale == .6 &&
    PlayerChrome.AtWidth(double.NaN).SeekPreviewScale == .6, "Maintains the old desktop minimum scale.");
Check(PlayerChrome.AutoHideSeconds == 5, "Preserves the stable hide interval.");
Check(!PlayerChrome.HasVisibleNotice(PlayerChrome.PlayingShortcutHint, true), "No permanent debug footer during playback.");
Check(PlayerChrome.HasVisibleNotice("解码失败 (0x80004005)", true) &&
    PlayerChrome.HasVisibleNotice(PlayerChrome.PlayingShortcutHint, false), "Keep errors and idle guidance visible.");
Console.WriteLine("viora_winui_stable_player_chrome=passed");

static void CloseTo(double measured, double expected) =>
    Check(Math.Abs(measured - expected) < .0001, "Stable design is proportionally scaled.");

static void Check(bool ok, string reason)
{
    if (!ok) throw new InvalidOperationException(reason);
}
