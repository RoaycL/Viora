import 'package:flutter/widgets.dart';

import '../../app/platform_profile.dart';

/// 按设备实际分辨率决定图片尺寸（docs/06-ui-design.md §2.2）：
/// 设计稿上的宽度 × 每个设计像素对应的物理像素数（[DesignScale] 写进 MediaQuery.devicePixelRatio）。
/// 4K 电视请求更大的图保证清晰，小窗口请求小图省流量和内存。
abstract final class ImageSizing {
  /// 固定的几档尺寸（向上取最近一档）：窗口大小变化时不会反复换图；
  /// 媒体服务器（Emby / Jellyfin）每遇到一个新尺寸都要在 NAS 上现场缩放并缓存，档位少可以大幅减少 CPU 负载。
  static const tiers = [240, 360, 480, 720, 1080, 1440, 1920, 2560, 3840];

  /// 电视上全屏背景图的解码宽度
  static const tvBackdropWidth = 1280;

  /// 电脑上全屏背景图最大的解码宽度
  static const desktopBackdropWidth = 1920;

  static int physicalWidth(BuildContext context, double designWidth) {
    final dpr = MediaQuery.maybeDevicePixelRatioOf(context) ?? 1;
    final px = (designWidth * dpr).ceil();
    final w = tiers.firstWhere((t) => t >= px, orElse: () => tiers.last);
    // 电脑：全屏背景最多解码到 1920 宽。2K / 4K 屏全屏或最大化时按屏幕算要 2560 / 3840 宽，
    // 一张 4K 背景解码后 30MB 以上，切换封面时解码 + 上传显卡要几百毫秒，画面会顿一下；
    // 背景压在渐变和压暗下面，1920 宽放大看不出差别
    if (!PlatformProfile.isTv) return designWidth >= 1600 && w > desktopBackdropWidth ? desktopBackdropWidth : w;
    // 电视：全屏背景解码到 1280 宽（压在渐变和压暗下面看不出差别）。1920 宽一张约 8MB、1280 宽约 3.7MB，
    // 来回切换背景时内存峰值和解码耗时都少一半以上（2GB 电视操作快了会因内存不足闪退）。
    // TMDB 的背景图本来就是 1280 宽，Emby / Jellyfin 的按这个宽度向服务器要缩小后的图
    if (designWidth >= 1600) return tvBackdropWidth;
    // 其他图片最多解码到 1920 宽：4K 解码一张就要 30MB 以上内存、几百毫秒 CPU
    return w > 1920 ? 1920 : w;
  }
}

/// 子树被整体缩小显示时（手机上的海报行 / 网格把卡片按设计尺寸排好再缩到 0.76），
/// 把图片选尺寸用的像素比也乘上这个比例：图片按屏幕上实际的大小解码，不多解码、不多占显存。
/// 只缩不放：放大显示时仍按设计尺寸取图，免得电脑上网格放大后每张图跳到更大一档
Widget scaleImageDensity(BuildContext context, double scale, Widget child) {
  if (scale >= 1) return child;
  final mq = MediaQuery.maybeOf(context);
  if (mq == null) return child;
  return MediaQuery(
    data: mq.copyWith(devicePixelRatio: mq.devicePixelRatio * scale),
    child: child,
  );
}
