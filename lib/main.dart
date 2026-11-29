import 'dart:async';

import 'package:flutter/foundation.dart';
import 'package:flutter/material.dart';
import 'package:flutter/services.dart';
import 'package:flutter_riverpod/flutter_riverpod.dart';
import 'package:media_kit/media_kit.dart';
import 'package:package_info_plus/package_info_plus.dart';
import 'package:path_provider/path_provider.dart';
import 'package:shared_preferences/shared_preferences.dart';

import 'app/app.dart';
import 'app/desktop_tray.dart';
import 'app/platform_profile.dart';
import 'app/window_frame.dart';
import 'core/log/app_log.dart';
import 'core/log/memory_watch.dart';
import 'core/platform/device_controls.dart';
import 'data/config/config_store.dart';
import 'data/history/play_history.dart';
import 'data/media/server_registry.dart';
import 'data/segments/segment_http.dart';
import 'data/subtitles/online_subtitles.dart';
import 'data/tmdb/tmdb_client.dart';
import 'features/update/app_version.dart';
import 'ui/focus/input_mode.dart';
import 'ui/widgets/cached_image.dart';

Future<void> main() async {
  final launch = Stopwatch()..start();
  WidgetsFlutterBinding.ensureInitialized();
  AppLog.install();
  // 电视低配模式：界面开始构建前读好
  await PerfMode.load();
  // 安卓：电视还是手机（界面、导航、操作方式不同），界面开始构建前定下来
  await PlatformProfile.detect();
  await DeviceControls.applyAppOrientation();
  if (PlatformProfile.isPhone) {
    // 手机：内容画到状态栏、导航栏下面（页面按安全区留边），系统栏图标用浅色（界面是深色的）
    unawaited(SystemChrome.setEnabledSystemUIMode(SystemUiMode.edgeToEdge));
    SystemChrome.setSystemUIOverlayStyle(
      const SystemUiOverlayStyle(
        statusBarColor: Color(0x00000000),
        statusBarIconBrightness: Brightness.light,
        systemNavigationBarColor: Color(0x00000000),
        systemNavigationBarIconBrightness: Brightness.light,
      ),
    );
    // 触屏：不显示焦点框（接上键盘按方向键后才显示）
    InputMode.markPointer();
  }
  // 日志实时写文件、记录内存：闪退后重新打开导出日志，能看到闪退前的情况
  if (!kIsWeb) {
    try {
      await AppLog.attachFile(await getApplicationSupportDirectory());
    } catch (_) {}
  }
  MemoryWatch.instance.start();
  if (PlatformProfile.isTv) {
    // 电视（常见 2GB 内存）：已解码图片缓存从默认 100MB / 1000 张降到 80MB / 300 张，同时最多下载 4 张图。
    // 系统内存不足时 Flutter 会自动清空这份缓存
    PaintingBinding.instance.imageCache
      ..maximumSize = 300
      ..maximumSizeBytes = 80 << 20;
    CachedNetImage.maxDownloads = 4;
    TmdbClient.maxRequests = 4;
  } else if (PlatformProfile.isPhone) {
    // 手机内存比电视盒子充裕，但比电脑紧：解码图片缓存 160MB / 600 张，同时最多下载 6 张图
    PaintingBinding.instance.imageCache
      ..maximumSize = 600
      ..maximumSizeBytes = 160 << 20;
    CachedNetImage.maxDownloads = 6;
  } else if (PlatformProfile.isDesktop) {
    // 电脑内存充足：已解码图片缓存加大到 320MB / 2000 张（默认 100MB）。背景图解码到 1920 宽每张约 8MB，
    // 默认缓存只够十来张，鼠标在卡片间来回移动时背景图被挤出缓存、要重新解码，切换时会顿一下
    PaintingBinding.instance.imageCache
      ..maximumSize = 2000
      ..maximumSizeBytes = 320 << 20;
  }
  MediaKit.ensureInitialized();
  await initDesktopWindow();
  await DesktopTray.instance.init();
  try {
    appVersion = withPrerelease((await PackageInfo.fromPlatform()).version);
    segmentClientVersion = appVersion;
    subtitleClientVersion = appVersion;
  } catch (_) {}

  // 先读入本地配置（服务器、线路、代理、UA），再启动界面
  final container = ProviderContainer();
  await container.read(configProvider.notifier).load();
  await PlayHistory.load();
  final beforeUi = launch.elapsedMilliseconds;
  runApp(UncontrolledProviderScope(container: container, child: const VioraApp()));
  // 启动耗时（进入界面前 / 首帧）和本地设置文件大小：首次打开卡顿时从日志里能看出卡在哪一段
  WidgetsBinding.instance.addPostFrameCallback((_) => _logStartup(beforeUi, launch.elapsedMilliseconds));
}

Future<void> _logStartup(int beforeUi, int firstFrame) async {
  var prefs = '';
  try {
    final p = await SharedPreferences.getInstance();
    var bytes = 0;
    for (final k in p.getKeys()) {
      final v = p.get(k);
      bytes += k.length + (v is String ? v.length : 8);
    }
    prefs = ' prefs=${p.getKeys().length} keys ~${bytes ~/ 1024}KB';
  } catch (_) {}
  AppLog.add('[startup] before_ui=${beforeUi}ms first_frame=${firstFrame}ms$prefs');
  await _logLastExits();
}

/// 安卓：上几次进程结束的原因（系统记录，Android 11+）。闪退后导出日志能看出是内存不足被杀、原生崩溃还是 ANR
Future<void> _logLastExits() async {
  if (kIsWeb || defaultTargetPlatform != TargetPlatform.android) return;
  try {
    final exits = await const MethodChannel('viora/diag').invokeListMethod<String>('lastExits');
    for (final e in exits ?? const <String>[]) {
      AppLog.add('[exit] $e');
    }
  } catch (_) {}
}
