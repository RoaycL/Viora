import 'dart:io';

import 'package:flutter/foundation.dart';
import 'package:flutter/services.dart';
import 'package:shared_preferences/shared_preferences.dart';

/// 运行平台的操作方式（docs/07-input-control.md §0）。
///
/// 所有"电视和电脑操作不同"的地方都从这里判断，不要在页面里各自写 Platform 判断。
enum PlatformProfile {
  /// Android TV：遥控器（D-pad）为主，界面上不放返回按钮，用屏幕键盘输入
  tv,

  /// 安卓手机 / 平板：触屏为主，底部导航栏，竖屏横屏都能用；播放时自动横屏，手势调进度、亮度、音量
  phone,

  /// Windows：键盘 + 鼠标，界面上有返回按钮、窗口按钮，支持悬停、滚轮、拖动、物理键盘输入
  desktop;

  /// 安卓启动时先当电视，[detect] 再按设备和「界面模式」设置改成手机
  static PlatformProfile current = !kIsWeb && Platform.isAndroid ? tv : desktop;

  /// 测试用：模拟电视 / 手机 / 电脑的操作逻辑
  @visibleForTesting
  static set debugOverride(PlatformProfile p) => current = p;

  static bool get isTv => current == tv;
  static bool get isPhone => current == phone;
  static bool get isDesktop => current == desktop;

  /// 安卓（电视或手机）：系统返回键 / 返回手势、退到后台暂停、系统音量这些安卓共有的行为
  static bool get isAndroid => current != desktop;

  static const _modeKey = 'viora.android.uiMode';

  /// 「界面模式」设置（只在安卓上有，只存在本机；改了重启应用后生效）
  static final uiMode = ValueNotifier(AndroidUiMode.auto);

  /// 自动识别出的设备类型（不看设置）：设置页显示「自动（当前：手机）」
  static PlatformProfile detected = tv;

  /// 安卓：读「界面模式」设置；自动时问系统是不是电视（电视模式、Leanback、没有触摸屏）
  static Future<void> detect() async {
    if (kIsWeb || !Platform.isAndroid) return;
    try {
      final saved = (await SharedPreferences.getInstance()).getString(_modeKey);
      uiMode.value = AndroidUiMode.values.firstWhere((m) => m.name == saved, orElse: () => AndroidUiMode.auto);
    } catch (_) {}
    try {
      final tvDevice = await const MethodChannel('viora/device').invokeMethod<bool>('isTv');
      detected = tvDevice == false ? phone : tv;
    } catch (_) {
      // 旧版原生代码 / 读取失败：仍按电视
      detected = tv;
    }
    current = switch (uiMode.value) {
      AndroidUiMode.auto => detected,
      AndroidUiMode.tv => tv,
      AndroidUiMode.phone => phone,
    };
  }

  static Future<void> setUiMode(AndroidUiMode mode) async {
    uiMode.value = mode;
    try {
      await (await SharedPreferences.getInstance()).setString(_modeKey, mode.name);
    } catch (_) {}
  }
}

/// 安卓「界面模式」：自动识别，或者手动指定电视 / 手机（识别错了时用）
enum AndroidUiMode {
  auto('自动'),
  tv('电视'),
  phone('手机 / 平板');

  const AndroidUiMode(this.label);

  final String label;
}

/// 电视「流畅优先」（设置 → 通用与关于，默认开，只存在本机）。
///
/// 开着时关掉弱 GPU 吃不消的视觉效果：毛玻璃实时模糊、骨架屏呼吸、弹幕每秒 60 帧、卡片浮现动画、
/// 光晕模糊。关掉后电视和 Windows 一样显示完整效果（适合性能好的电视盒子）。
/// 图片解码尺寸、缓存大小、并发数、播放缓冲这些和内存、稳定性有关的限制不受它影响，电视上始终保留。
abstract final class PerfMode {
  static const _key = 'viora.tv.liteMode';

  /// 设置值（Windows 上不起作用）
  static final liteSetting = ValueNotifier(true);

  /// 现在是不是低配：电视且开着低配模式
  static bool get lite => PlatformProfile.isTv && liteSetting.value;

  static Future<void> load() async {
    try {
      liteSetting.value = (await SharedPreferences.getInstance()).getBool(_key) ?? true;
    } catch (_) {}
  }

  static Future<void> set(bool value) async {
    liteSetting.value = value;
    try {
      await (await SharedPreferences.getInstance()).setBool(_key, value);
    } catch (_) {}
  }

  @visibleForTesting
  static set debugLite(bool v) => liteSetting.value = v;
}
