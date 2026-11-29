import 'package:flutter/services.dart';

import '../../app/platform_profile.dart';

/// 安卓的屏幕方向、窗口亮度、系统媒体音量（原生 `viora/device`，见 DeviceChannel.kt）。
///
/// - 电视：始终横屏
/// - 手机：页面跟随系统旋转（竖屏 / 横屏），播放页切横屏（两个方向都行，跟着传感器）
abstract final class DeviceControls {
  static const _channel = MethodChannel('viora/device');

  static const _landscape = [DeviceOrientation.landscapeLeft, DeviceOrientation.landscapeRight];

  /// 应用页面的方向
  static Future<void> applyAppOrientation() async {
    if (PlatformProfile.isTv) {
      await SystemChrome.setPreferredOrientations(_landscape);
    } else if (PlatformProfile.isPhone) {
      await SystemChrome.setPreferredOrientations(const [
        DeviceOrientation.portraitUp,
        DeviceOrientation.landscapeLeft,
        DeviceOrientation.landscapeRight,
      ]);
    }
  }

  /// 手机打开播放页：横屏
  static Future<void> enterPlayer() async {
    if (!PlatformProfile.isPhone) return;
    await SystemChrome.setPreferredOrientations(_landscape);
  }

  /// 手机离开播放页：恢复页面方向、亮度跟随系统
  static Future<void> exitPlayer() async {
    if (!PlatformProfile.isPhone) return;
    await applyAppOrientation();
    await setBrightness(-1);
  }

  /// 本应用窗口的亮度（0~1）；读不到时 null
  static Future<double?> brightness() async {
    try {
      return await _channel.invokeMethod<double>('getBrightness');
    } catch (_) {
      return null;
    }
  }

  /// 设置本应用窗口的亮度（0~1，负数 = 跟随系统），不改系统设置
  static Future<void> setBrightness(double value) async {
    try {
      await _channel.invokeMethod<void>('setBrightness', {'value': value});
    } catch (_) {}
  }

  /// 系统媒体音量（0~1）；读不到时 null
  static Future<double?> volume() async {
    try {
      return await _channel.invokeMethod<double>('getVolume');
    } catch (_) {
      return null;
    }
  }

  static Future<void> setVolume(double value) async {
    try {
      await _channel.invokeMethod<void>('setVolume', {'value': value});
    } catch (_) {}
  }
}
