import 'dart:ui' as ui;

import 'package:flutter/material.dart';
import 'package:flutter_riverpod/flutter_riverpod.dart';

import '../../app/platform_profile.dart';
import '../../app/theme.dart';

/// 磨砂玻璃的性能档位（docs/06-ui-design.md §2.1）。
enum GlassQuality {
  /// 全部实时模糊
  high,

  /// 小面积（面板 / OSD / 导航栏）实时模糊，大背景用预模糊
  medium,

  /// 不做实时模糊，用更不透明的深色面板代替
  low,
}

class GlassQualityNotifier extends Notifier<GlassQuality> {
  @override
  // 电视盒子 GPU 弱：实时模糊（BackdropFilter）每帧都要重新模糊整块背景，是首页卡顿的主要来源，
  // 电视低配模式（默认开）不做实时模糊，用更不透明的深色面板；关掉低配模式、Windows 保持磨砂效果
  GlassQuality build() {
    void changed() => state = PerfMode.lite ? GlassQuality.low : GlassQuality.medium;
    PerfMode.liteSetting.addListener(changed);
    ref.onDispose(() => PerfMode.liteSetting.removeListener(changed));
    return PerfMode.lite ? GlassQuality.low : GlassQuality.medium;
  }

  void set(GlassQuality q) => state = q;
}

final glassQualityProvider = NotifierProvider<GlassQualityNotifier, GlassQuality>(GlassQualityNotifier.new);

/// 磨砂玻璃容器：模糊 + 半透明填充 + 1px 描边 + 顶部高光。
class Glass extends ConsumerWidget {
  const Glass({
    super.key,
    required this.child,
    this.radius = VRadius.panel,
    this.blur = 28,
    this.fill = VColors.glassFill,
    this.border = VColors.glassBorder,
    this.padding,
    this.width,
    this.height,
    this.shadow,
    this.frost = false,
    this.blurEnabled = true,
  });

  final Widget child;
  final double radius;
  final double blur;
  final Color fill;
  final Color border;
  final EdgeInsetsGeometry? padding;
  final double? width;
  final double? height;

  /// 浮层（弹窗）用的投影；面板不需要
  final List<BoxShadow>? shadow;

  /// 浮在视频上的弹窗（播放页菜单、调节面板）：Windows 上换成更通透的磨砂玻璃——
  /// 底色只压 ~32%、加一层从上到下变淡的白色雾面、模糊更重，视频的颜色能透出来。
  /// 安卓的 ExoPlayer 画面是原生 SurfaceView，Flutter 模糊不到；电视低配模式不做模糊：都保持原来的 [fill]
  final bool frost;

  /// 暂时关掉模糊、但保持控件结构不变（子树不会重建、焦点不丢）：
  /// 背后只是纯色背景时（如左侧导航栏在首页以外的页面）模糊看不出来，却每帧都要算
  final bool blurEnabled;

  @override
  Widget build(BuildContext context, WidgetRef ref) {
    final quality = ref.watch(glassQualityProvider);
    if (frost && PlatformProfile.isDesktop && quality != GlassQuality.low) {
      return Glass(
        radius: radius,
        blur: 48,
        fill: const Color(0x5214161C),
        border: const Color(0x24FFFFFF),
        width: width,
        height: height,
        // 不加投影：半透明的玻璃会把底下的投影透出来，看起来像错位的一层
        child: DecoratedBox(
          // 雾面：上亮下暗的一层白，玻璃有厚度感，深色视频上也看得出是一块玻璃
          decoration: const BoxDecoration(
            gradient: LinearGradient(
              begin: Alignment.topCenter,
              end: Alignment.bottomCenter,
              colors: [Color(0x14FFFFFF), Color(0x05FFFFFF)],
            ),
          ),
          child: padding == null ? child : Padding(padding: padding!, child: child),
        ),
      );
    }
    final borderRadius = BorderRadius.circular(radius);
    final lowFill = Color.alphaBlend(fill, const Color(0xD914161E));

    final decorated = Container(
      width: width,
      height: height,
      padding: padding,
      decoration: BoxDecoration(
        color: quality == GlassQuality.low ? lowFill : fill,
        borderRadius: borderRadius,
        border: Border.all(color: border),
        boxShadow: shadow,
      ),
      // 顶部只留一根发丝高光（两端淡出），代替原来一整条渐变光带：边缘轻薄，不显得厚重
      foregroundDecoration: _TopHairline(radius: radius),
      child: child,
    );

    // blur 为 0：不做实时模糊（背景本来就是纯色的设置面板、弹窗，模糊只会在边缘糊出一圈光晕）
    if (quality == GlassQuality.low || blur == 0 || _skipBlurInScroll(context)) {
      return decorated;
    }
    final filter = ui.ImageFilter.compose(
      outer: ui.ImageFilter.blur(sigmaX: blur, sigmaY: blur, tileMode: TileMode.clamp),
      inner: const ColorFilter.matrix(_saturate160),
    );
    return ClipRRect(
      borderRadius: borderRadius,
      // 在 [BackdropGroup] 里（如 Windows 右上角的状态 + 时间 + 搜索）：几块玻璃共用一次背景读取
      child: BackdropGroup.of(context) == null
          ? BackdropFilter(filter: filter, enabled: blurEnabled, child: decorated)
          : BackdropFilter.grouped(filter: filter, enabled: blurEnabled, child: decorated),
    );
  }
}

/// 放在滚动内容里的玻璃不做实时模糊（所有平台）。
///
/// 实时模糊（BackdropFilter）没有缓存：页面一动，每块都要把底下已画好的内容读出来重新模糊。
/// 安卓用 Impeller，每块每帧还要拷一份整屏；Windows 首页滚动时大图上的标签、按钮、卡片角标也一起每帧重算，
/// 叠上左侧导航栏和右上角的玻璃，划动会掉帧。滚动内容里的玻璃底下大多是纯色背景或压暗过的图，不模糊几乎看不出区别。
/// 固定在屏幕上的浮层（导航栏、右上角时间和搜索、弹窗、菜单、播放控制栏）不在滚动视图里，照常模糊
bool _skipBlurInScroll(BuildContext context) => Scrollable.maybeOf(context) != null;

/// 玻璃顶边的一根 1px 高光：中间最亮、两端淡出，避开圆角
class _TopHairline extends Decoration {
  const _TopHairline({required this.radius});

  final double radius;

  @override
  BoxPainter createBoxPainter([VoidCallback? onChanged]) => _TopHairlinePainter(radius);
}

class _TopHairlinePainter extends BoxPainter {
  _TopHairlinePainter(this.radius);

  final double radius;

  @override
  void paint(Canvas canvas, Offset offset, ImageConfiguration configuration) {
    final size = configuration.size;
    if (size == null || size.width <= radius * 2) return;
    final inset = radius.clamp(0.0, size.width / 4);
    final rect = Rect.fromLTWH(offset.dx + inset, offset.dy + 0.5, size.width - inset * 2, 1);
    canvas.drawRect(
      rect,
      Paint()
        ..shader = const LinearGradient(colors: [Color(0x00FFFFFF), VColors.glassHighlight, Color(0x00FFFFFF)])
            .createShader(rect),
    );
  }
}

/// saturate(160%) 的颜色矩阵，让玻璃下的颜色更通透。
const List<double> _saturate160 = <double>[
  1.4722, -0.4290, -0.0432, 0, 0, //
  -0.1278, 1.1710, -0.0432, 0, 0, //
  -0.1278, -0.4290, 1.5568, 0, 0, //
  0, 0, 0, 1, 0, //
];
