import 'dart:io' show Platform;

import 'package:flutter/foundation.dart' show kIsWeb;
import 'package:flutter/material.dart';

import 'platform_profile.dart';

/// 设计令牌，与效果图（docs/06-ui-design.md §2）一致。
/// 所有尺寸都基于 1920×1080 设计画布，由 [DesignScale] 统一缩放。
abstract final class VColors {
  static const background = Color(0xFF07080B);
  static const surface = Color(0xFF14161E);
  static const textPrimary = Color(0xFFFFFFFF);
  static const textSecondary = Color(0xC7FFFFFF); // 78%
  static const textTertiary = Color(0x8CFFFFFF); // 55%
  static const textMuted = Color(0x66FFFFFF); // 40%
  static const accent = Color(0xFFA9B6FF);
  static const rating = Color(0xFFFFD27A);
  static const dolbyVision = Color(0xFFC6B4FF);
  static const ok = Color(0xFF5BE38A);
  static const warn = Color(0xFFFFC56B);
  static const bad = Color(0xFFFF6B6B);
  static const adult = Color(0xFFFF8FA3);

  /// 磨砂玻璃
  static const glassFill = Color(0x14FFFFFF); // 8%
  static const glassFillStrong = Color(0x26FFFFFF); // 15%

  /// 不做实时模糊的玻璃浮在图片上时，先垫这层 85% 的深色再叠原来的填充色，文字照样清楚
  static const glassUnder = Color(0xD914161E);
  static const glassBorder = Color(0x17FFFFFF); // 9%
  static const glassHighlight = Color(0x1FFFFFFF);

  /// 焦点
  static const focusRing = Color(0xFFFFFFFF);
  static const focusGlow = Color(0x738CA0FF);
}

abstract final class VSpace {
  /// 安全区：电视 / Windows 约 5% 过扫描；手机没有过扫描，只留窄边（状态栏、导航栏另算，见 [phoneTopInset]）
  static double get safeH => PlatformProfile.isPhone ? 32.0 : 96.0;
  static double get safeV => PlatformProfile.isPhone ? 24.0 : 54.0;

  /// 内容左边距。Windows：收起态侧边栏占位（24 外边距 + 88 宽 + 64 间距）；
  /// 电视：导航在顶部标签栏，左边只留安全区，每行多放约半张海报；手机：导航在底部，同样只留安全区
  static double get contentLeft => PlatformProfile.isDesktop ? 176.0 : safeH;

  /// 页面标题的上边距。电视顶部有标签栏（[topBarBottom] 以上），页面从它下面开始
  /// 页面内容的顶端：电视在顶部标签栏下面；Windows 留出右上角搜索、服务器状态那一条；
  /// 手机在状态栏下面（右上角的搜索按钮和标题在同一行）
  static double get pageTop => switch (PlatformProfile.current) {
    PlatformProfile.tv => topBarBottom + 36,
    PlatformProfile.phone => phoneTopInset + 28,
    PlatformProfile.desktop => safeV + desktopTopBar,
  };

  /// 手机：状态栏高度（画布像素），由 [AppShell] 按系统安全区更新
  static double phoneTopInset = 0;

  /// 手机子页面（服务器、媒体库……）顶部给左上角返回按钮让出的一行
  static const phoneBackRow = 88.0;

  /// 手机底部导航栏的高度（不含系统导航栏）
  static const phoneNavBar = 112.0;

  /// Windows 页面顶部给右上角（服务器状态、时间、搜索）留的高度
  static const desktopTopBar = 76.0;

  /// 电视顶部标签栏底边的位置
  static const topBarBottom = 108.0;
  static const navRailWidth = 88.0;
  static const navRailExpandedWidth = 280.0;

  static const rowGap = 24.0;
  static const sectionGap = 48.0;
}

/// 圆角规格（统一用这几档）：内层元素圆角 ≈ 外层圆角 − 内边距，看起来同心
abstract final class VRadius {
  /// 卡片上的角标、小标签
  static const xs = 6.0;

  /// 导航项、菜单项、小按钮
  static const sm = 10.0;

  /// 设置行、输入框、开关行
  static const md = 14.0;

  /// 海报 / 横版卡片
  static const card = 16.0;

  /// 面板、导航栏、弹窗
  static const panel = 24.0;
  static const pill = 999.0;
}

abstract final class VMotion {
  static const focus = Duration(milliseconds: 150);
  static const scroll = Duration(milliseconds: 250);
  static const backdrop = Duration(milliseconds: 400);
  static const focusScale = 1.08;

  /// 系统要求减少动效时，控件直接呈现目标状态；焦点描边和按下反馈仍保留。
  static bool reduced(BuildContext context) => MediaQuery.maybeDisableAnimationsOf(context) ?? false;

  static Duration duration(BuildContext context, Duration normal) => reduced(context) ? Duration.zero : normal;
}

/// 系统字体回退：Windows 用微软雅黑，Android 用 Noto Sans CJK。
const _fontFallback = <String>[
  'Microsoft YaHei UI',
  'Microsoft YaHei',
  'Noto Sans CJK SC',
  'Noto Sans SC',
  'PingFang SC',
  'sans-serif',
];

/// Windows 的主字体用应用内置的小米 MiSans（完整字符集） [uiFontFamily]，不依赖系统字体（官方允许免费商用、嵌入软件，需注明使用了 MiSans）。
/// 之前用系统的微软雅黑（issue #56 第一次修复），在部分电脑上「倍速」两个字仍然一大一小、一高一低：
/// 系统字体的查找、字重匹配和小字号的 hinting 因机器而异，同一个词里的字可能落到不同字体 / 不同字形上。
/// 内置字体只有一套字形、去掉了 hinting，每台电脑画出来都一样；行高、基线和微软雅黑几乎相同，布局不变。
/// 扩展 A 以外的极生僻字才回退到微软雅黑。
const uiFontFamily = 'MiSans';
final String? _primaryFont = !kIsWeb && Platform.isWindows ? uiFontFamily : null;

/// 显示数字的文字样式（播放时间、进度、时钟、评分、倒计时）：用等宽数字（tnum），时间跳动时不左右晃。
/// Windows 上就是 MiSans 自带的等宽数字；安卓电视的系统字体 Roboto 也支持
TextStyle numericStyle(TextStyle style) =>
    style.copyWith(fontFeatures: [...?style.fontFeatures, const FontFeature.tabularFigures()]);

abstract final class VText {
  static const display = TextStyle(fontSize: 112, fontWeight: FontWeight.w900, height: 1, letterSpacing: 6);

  /// 作品大标题（首页 Hero 与详情页统一）：8 个字以内 100，更长 72，最多两行
  static TextStyle titleFor(String title) => display.copyWith(fontSize: title.length > 8 ? 72 : 100, letterSpacing: 2);
  static const h1 = TextStyle(fontSize: 48, fontWeight: FontWeight.w900, letterSpacing: 2);
  static const h2 = TextStyle(fontSize: 36, fontWeight: FontWeight.w700);

  /// 弹窗、侧边菜单、空状态的标题
  static const dialogTitle = TextStyle(fontSize: 32, fontWeight: FontWeight.w700);
  static const rowTitle = TextStyle(fontSize: 28, fontWeight: FontWeight.w700);

  /// 小一级的分组标题（Windows 紧凑设置里的分组、「最近搜索」）
  static const groupTitle = TextStyle(fontSize: 24, fontWeight: FontWeight.w600);

  /// 卡片 / 小节里的标题（服务器卡片名、设置里的小节）
  static const cardTitle = TextStyle(fontSize: 26, fontWeight: FontWeight.w700);
  static const body = TextStyle(fontSize: 24, height: 1.6);
  static const label = TextStyle(fontSize: 22);
  static const caption = TextStyle(fontSize: 20);

  /// Windows 紧凑设置行、输入框、下拉菜单的文字
  static const compact = TextStyle(fontSize: 19);
  static const small = TextStyle(fontSize: 18);

  /// 卡片上的次要信息（时间、统计、角色、状态）
  static const meta = TextStyle(fontSize: 16);

  /// 最小的角标文字（服务器类型、R18、资源数）
  static const tag = TextStyle(fontSize: 14);
}

ThemeData buildTheme() {
  const scheme = ColorScheme.dark(surface: VColors.background, primary: VColors.accent, onPrimary: Color(0xFF0B0C10));
  final base = ThemeData(
    useMaterial3: true,
    brightness: Brightness.dark,
    colorScheme: scheme,
    scaffoldBackgroundColor: VColors.background,
    fontFamily: _primaryFont,
    fontFamilyFallback: _fontFallback,
    // 焦点效果全部由 VFocusable 自绘，关掉 Material 默认高亮。
    focusColor: Colors.transparent,
    hoverColor: Colors.transparent,
    highlightColor: Colors.transparent,
    splashFactory: NoSplash.splashFactory,
  );
  return base.copyWith(
    textTheme: base.textTheme.apply(
      bodyColor: VColors.textPrimary,
      displayColor: VColors.textPrimary,
      fontFamily: _primaryFont,
      fontFamilyFallback: _fontFallback,
    ),
  );
}
