import 'dart:async';

import 'package:flutter/foundation.dart';
import 'package:flutter/gestures.dart';
import 'package:flutter/material.dart';
import 'package:flutter/services.dart';
import 'package:flutter_localizations/flutter_localizations.dart';
import 'package:flutter_riverpod/flutter_riverpod.dart';
import 'package:go_router/go_router.dart';

import '../core/log/app_log.dart';
import '../data/cache/snapshot_cache.dart';
import '../data/tmdb/tmdb_disk_cache.dart';
import '../data/config/config_store.dart';
import '../data/history/pending_reports.dart';
import '../data/cache/account_scope.dart';
import '../data/media/server_registry.dart';
import '../player/playback_cache.dart';
import '../ui/widgets/cached_image.dart';
import '../player/preload.dart';
import '../data/index/index_sync.dart';
import '../features/update/update_controller.dart';
import '../features/update/update_dialog.dart';

import '../ui/nav/phone_nav_bar.dart';
import '../ui/scale/design_scale.dart';
import '../ui/widgets/toast.dart';
import 'input/back_handler.dart';
import 'input/intents.dart';
import 'router.dart';
import '../ui/nav/side_nav_rail.dart' show NavItem;
import 'shell.dart';
import 'platform_profile.dart';
import 'theme.dart';
import 'window_frame.dart';
import '../ui/focus/input_mode.dart';
import '../features/sync/webdav_service.dart';
import '../data/download/downloads.dart';

/// 启动时的后台任务（检查更新、同步聚合索引）；测试环境中关闭。
bool autoCheckUpdatesOnLaunch = true;

class VioraApp extends ConsumerStatefulWidget {
  const VioraApp({super.key});

  @override
  ConsumerState<VioraApp> createState() => _VioraAppState();
}

class _VioraAppState extends ConsumerState<VioraApp> with WidgetsBindingObserver {
  late final GoRouter _router = buildRouter(observers: [_BackObserver(_updateCanGoBackAfterFrame)]);

  /// 首页第一次按返回后开始计时，计时期间再按一次退出
  Timer? _exitArmed;
  String? _lastLoggedPath;
  WebDavSync? _webdav;

  /// 电视：首页按返回提示「再按一次返回键退出」，2 秒内再按一次才退出
  static const exitConfirmWindow = Duration(seconds: 2);

  static bool _isBackKey(LogicalKeyboardKey k) =>
      k == LogicalKeyboardKey.goBack || k == LogicalKeyboardKey.escape || k == LogicalKeyboardKey.gameButtonB;

  @override
  void didChangeAppLifecycleState(AppLifecycleState state) {
    // 回到前台：网络可能刚恢复，立即复测离线的服务器（不用等定时复测）
    if (state == AppLifecycleState.resumed) ref.read(serverReachabilityProvider.notifier).recheckOffline();
  }

  /// Android 系统的返回（没被按键处理的返回键、返回手势）：电视上一律按应用内返回处理，永远不直接关闭应用
  @override
  Future<bool> didPopRoute() async {
    if (!PlatformProfile.isAndroid) return false;
    // 刚由按键处理过的那次返回，松开按键时系统又转来一次：丢掉，避免一次按键退两步
    if (!BackDedup.isEchoOfKey()) _handleBack();
    return true;
  }

  /// Windows 标题栏的返回按钮是否显示：不在顶层页面（首页 / 资源库 / 搜索 / 收藏 / 记录 / 设置）时显示
  final _canGoBack = ValueNotifier(false);

  static const _tabRoots = {'/', '/library', '/search', '/favorites', '/history', '/downloads', '/settings'};

  void _updateCanGoBack() {
    // 播放页左上角已经有自己的 ✕（跟着控制层显示 / 隐藏），标题栏不再重复放返回
    if (_topPath().startsWith('/play/')) {
      _canGoBack.value = false;
      return;
    }
    // 详情页、播放页是压栈打开的（路径不变），所以还要看能不能 pop
    final path = _router.routerDelegate.currentConfiguration.uri.path;
    // 手机：收藏、下载从「我的」进去，有返回按钮
    final root = _tabRoots.contains(path) && !(PlatformProfile.isPhone && PhoneNavBar.minePaths.contains(path));
    _canGoBack.value = _router.canPop() || !root;
  }

  /// 搜索快捷键（Ctrl+F、/、Find、手柄 Y）：播放中（包括小窗）和弹窗里不响应——跳到搜索页会直接关掉播放器
  void _openSearch() {
    if (_topPath().startsWith('/play/') || MiniPlayerWindow.active.value) return;
    final focus = FocusManager.instance.primaryFocus?.context;
    if (focus != null && ModalRoute.of(focus) is PopupRoute) return;
    _router.go('/search');
  }

  /// 最上面那一页的路径（压栈打开的页面取它自己的路径）
  String _topPath() {
    final config = _router.routerDelegate.currentConfiguration;
    if (config.isEmpty) return '';
    final last = config.last;
    return last is ImperativeRouteMatch ? last.matches.uri.path : config.uri.path;
  }

  /// 路由通知时导航器还没把新页面压进去（canPop 仍是 false），等这一帧建完再算
  void _scheduleCanGoBack() {
    // 记下当前页面（只有路径里的 ID，没有个人信息）：闪退时知道停在哪个页面
    final path = _router.routerDelegate.currentConfiguration.uri.path;
    if (path != _lastLoggedPath) {
      _lastLoggedPath = path;
      AppLog.add('[nav] $path');
    }
    _updateCanGoBack();
    _updateCanGoBackAfterFrame();
  }

  void _updateCanGoBackAfterFrame() {
    WidgetsBinding.instance.addPostFrameCallback((_) {
      if (mounted) _updateCanGoBack();
    });
  }

  @override
  void initState() {
    super.initState();
    InputMode.install();
    // 电视上要先于路由注册：系统返回先到这里（电脑上 didPopRoute 直接放行，只用来接收回到前台）
    WidgetsBinding.instance.addObserver(this);
    _router.routerDelegate.addListener(_scheduleCanGoBack);
    _autoCheckUpdate();
    // 下载列表先读进来：没网时从下载页或详情页直接播本地文件
    unawaited(Downloads.instance.load());
    // 上次异常退出时残留的播放缓存
    if (ref.read(configProvider).playback.clearCacheOnExit) PlaybackCache.clear();
    // WebDAV 同步：启动时同步一次，之后配置变化后自动同步（没填 WebDAV 时什么都不做）
    final container = ProviderScope.containerOf(context, listen: false);
    _webdav = WebDavSync.instance = WebDavSync(container);
    if (autoCheckUpdatesOnLaunch) _webdav!.start();
    if (autoCheckUpdatesOnLaunch) {
      // 稍后在后台：各服务器线路测速（选最快线路、更新在线状态），再同步聚合索引（docs/04-aggregation.md §2）
      // 上次没报到服务器的停止上报（退出播放后马上关了应用等）：补发，补完刷新继续观看
      Future<void>.delayed(const Duration(seconds: 1), () => _flushPendingReports(container));
      Future<void>.delayed(const Duration(seconds: 1), () async {
        // 电视同时最多测 4 台，不和首页加载抢网络
        await probeAllServers(container, concurrency: PlatformProfile.isTv ? 4 : 8);
        // 等首页加载完再在后台同步索引，不和首页抢服务器资源
        await Future<void>.delayed(const Duration(seconds: 8));
        await ref.read(indexSyncProvider.notifier).syncAll();
      });
      CachedNetImage.prune();
      // 旧版本把 TMDB 缓存存在 SharedPreferences 里：启动稳定后一次性清掉，并清理磁盘缓存和孤儿快照
      Future<void>.delayed(const Duration(seconds: 15), () async {
        await TmdbDiskCache.dropLegacyPreferences();
        await TmdbDiskCache.prune();
        await SnapshotCache.prune();
      });
    }
  }

  /// 启动后稍等片刻再静默检查更新，有新版本时弹窗。
  Future<void> _autoCheckUpdate() async {
    if (!autoCheckUpdatesOnLaunch) return;
    final controller = ref.read(updateControllerProvider.notifier);
    try {
      await controller.loadSettings();
    } catch (_) {
      // 设置读取失败时按默认值（自动检查）处理
    }
    if (!controller.settings.autoCheck) return;
    await Future<void>.delayed(const Duration(seconds: 3));
    final info = await controller.check(silent: true);
    final context = rootNavigatorKey.currentContext;
    if (info != null && context != null && context.mounted) await showUpdateDialog(context, info);
  }

  @override
  void dispose() {
    if (identical(WebDavSync.instance, _webdav)) WebDavSync.instance = null;
    _webdav?.dispose();
    WidgetsBinding.instance.removeObserver(this);
    _exitArmed?.cancel();
    _router.routerDelegate.removeListener(_scheduleCanGoBack);
    _canGoBack.dispose();
    _router.dispose();
    super.dispose();
  }

  /// 返回键（docs/07-input-control.md §2.1）：
  /// 页面自己的处理 → 导航栏回到内容 → 关闭弹层 / 出栈 → 回到首页。退出应用：电视在首页 2 秒内连按两次返回键。
  ///
  /// 电视（顶部标签栏）：在资源库、收藏等一级页面先回到标签栏，在标签栏上再按一次回首页；
  /// 首页仍是连按两次退出，不经过标签栏。
  void _handleBack() {
    if (backDispatcher.dispatch()) return;

    final shell = ShellController.instance;
    final path = _router.routerDelegate.currentConfiguration.uri.path;
    // 手机：点过底部导航栏后焦点留在那里，返回键不用先「回到内容」
    if (shell.railHasFocus && !PlatformProfile.isPhone) {
      if (!shell.topBar) {
        shell.focusContent();
        return;
      }
      if (path != '/') {
        _router.go('/');
        WidgetsBinding.instance.addPostFrameCallback((_) => shell.focusContent());
        return;
      }
      // 首页的标签栏：落到下面的退出确认
    } else {
      final navigator = rootNavigatorKey.currentState;
      if (navigator != null && navigator.canPop()) {
        navigator.pop();
        return;
      }
      if (shell.topBar && path != '/' && NavItem.values.any((i) => i.path == path)) {
        shell.focusRail();
        return;
      }
    }

    if (path != '/') {
      _router.go(parentLocation(path));
      return;
    }

    // 首页：电视 / 手机上第一次按返回提示，2 秒内再按一次退出；Windows 由窗口关闭按钮退出。
    if (!PlatformProfile.isAndroid) return;
    if (_exitArmed?.isActive ?? false) {
      _exitArmed!.cancel();
      SystemNavigator.pop();
      return;
    }
    _exitArmed = Timer(exitConfirmWindow, () {});
    showToast(PlatformProfile.isPhone ? '再返回一次退出 Viora' : '再按一次返回键退出 Viora');
  }

  Future<void> _flushPendingReports(ProviderContainer container) async {
    try {
      final sent = await PendingPlayReports.flush((r) {
        final client = container.read(serverClientProvider(r.serverId));
        return client != null && accountScope(client.server) == r.account ? client : null;
      });
      if (sent > 0) {
        final refresh = container.read(mediaFeedRefreshProvider.notifier);
        refresh.refresh(MediaFeedKind.resume);
        refresh.refresh(MediaFeedKind.recentlyPlayed);
      }
    } catch (e) {
      debugPrint('pending reports: $e');
    }
  }

  @override
  Widget build(BuildContext context) {
    final playback = ref.watch(configProvider.select((c) => c.playback));
    PlaybackPreloader.enabled = playback.preload;
    PlaybackPreloader.warmBytes = playback.warmMb * 1024 * 1024;
    return MaterialApp.router(
      title: 'Viora',
      // 固定简体中文：系统控件显示中文，且汉字使用简体字形（避免部分设备显示成日文字形）
      locale: const Locale('zh', 'CN'),
      supportedLocales: const [Locale('zh', 'CN')],
      localizationsDelegates: GlobalMaterialLocalizations.delegates,
      debugShowCheckedModeBanner: false,
      theme: buildTheme(),
      routerConfig: _router,
      scrollBehavior: const MaterialScrollBehavior().copyWith(
        scrollbars: false,
        dragDevices: PointerDeviceKind.values.toSet(),
      ),
      // 默认快捷键里的 Esc → 关闭弹层换成应用自己的返回（不响应按住不放的重复事件），两者同时存在时默认的会先匹配
      shortcuts: <ShortcutActivator, Intent>{
        for (final e in WidgetsApp.defaultShortcuts.entries)
          if (!(e.key is SingleActivator && _isBackKey((e.key as SingleActivator).trigger))) e.key: e.value,
        ...appShortcuts,
      },
      actions: <Type, Action<Intent>>{
        ...WidgetsApp.defaultActions,
        BackIntent: CallbackAction<BackIntent>(
          onInvoke: (_) {
            BackDedup.markKey();
            _handleBack();
            return null;
          },
        ),
        SearchIntent: CallbackAction<SearchIntent>(onInvoke: (_) => _openSearch()),
        SlashSearchIntent: SlashSearchAction(_openSearch),
        PageIntent: PageAction(),
        FullScreenIntent: CallbackAction<FullScreenIntent>(onInvoke: (_) => toggleFullScreen()),
      },
      // Material 提供默认文字样式（否则文字会以调试样式渲染）。
      builder: (context, child) => Material(
        type: MaterialType.transparency,
        child: _WithTitleBar(
          canGoBack: _canGoBack,
          onBack: _handleBack,
          // Windows 离屏幕近，界面按 2240 宽的画布缩放（比电视的 1920 小约 15%），更精致。
          // 窗口窄于约 1340 时不再继续缩小（否则 960 宽的窗口正文只有 10 像素），改为画布变窄、列数变少
          // 迷你播放器窗口（512×288，可缩到 320×180）的控件按整张画布排的，不用最小缩放
          child: ValueListenableBuilder<bool>(
            valueListenable: MiniPlayerWindow.active,
            builder: (context, mini, content) => DesignScale(
              designWidth: PlatformProfile.isDesktop ? 2240 : 1920,
              minScale: PlatformProfile.isDesktop && !mini ? 0.6 : 0,
              scaleFor: PlatformProfile.isPhone ? DesignScale.phoneScale : null,
              child: content!,
            ),
            child: Stack(
              children: [
                ?child,
                // 手机：左上角的返回按钮（子页面、详情页；播放页有自己的）。系统返回手势也一样
                if (PlatformProfile.isPhone) PhoneBackButton(visible: _canGoBack, onBack: _handleBack),
                const Positioned.fill(child: ToastOverlay()),
              ],
            ),
          ),
        ),
      ),
    );
  }
}

/// 应用壳内页面的上一级：媒体库网格 → 服务器 → 资源库；其他顶层页面 → 首页。
String parentLocation(String path) {
  // 手机：收藏、下载回到「我的」
  if (PlatformProfile.isPhone && PhoneNavBar.minePaths.contains(path)) return PhoneNavBar.minePath;
  final server = RegExp(r'^(/library/server/[^/]+)/lib/').firstMatch(path);
  if (server != null) return server[1]!;
  if (path.startsWith('/library/')) return '/library';
  return '/';
}

/// Windows：标题栏叠在最上层，不参与 1920 画布缩放
/// 鼠标侧键（后退键）也触发返回。
class _WithTitleBar extends StatelessWidget {
  const _WithTitleBar({required this.child, required this.canGoBack, required this.onBack});

  final Widget child;
  final ValueListenable<bool> canGoBack;
  final VoidCallback onBack;

  @override
  Widget build(BuildContext context) {
    if (!PlatformProfile.isDesktop) return child;
    return Listener(
      onPointerDown: (e) {
        if (e.buttons & kBackMouseButton != 0) onBack();
      },
      child: Stack(
        children: [
          Positioned.fill(child: child),
          if (isDesktopWindow)
            Positioned(
              left: 0,
              right: 0,
              top: 0,
              child: WindowTitleBar(canGoBack: canGoBack, onBack: onBack),
            ),
        ],
      ),
    );
  }
}

/// 压栈 / 出栈（详情页、播放页）时刷新标题栏的返回按钮
class _BackObserver extends NavigatorObserver {
  _BackObserver(this.onChange);

  final VoidCallback onChange;

  // 弹出菜单、对话框不算换页面（不然手机上打开下拉框时左上角会冒出返回按钮）
  @override
  void didPush(Route<dynamic> route, Route<dynamic>? previousRoute) {
    if (route is! PopupRoute) onChange();
  }

  @override
  void didPop(Route<dynamic> route, Route<dynamic>? previousRoute) {
    if (route is! PopupRoute) onChange();
  }

  @override
  void didRemove(Route<dynamic> route, Route<dynamic>? previousRoute) => onChange();

  @override
  void didReplace({Route<dynamic>? newRoute, Route<dynamic>? oldRoute}) => onChange();
}
