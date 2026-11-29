import 'package:flutter/material.dart';
import 'package:flutter_riverpod/flutter_riverpod.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:package_info_plus/package_info_plus.dart';
import 'package:shared_preferences/shared_preferences.dart';
import 'package:viora/app/app.dart';
import 'package:viora/app/platform_profile.dart';
import 'package:viora/app/theme.dart';
import 'package:viora/features/player/touch_gestures.dart';
import 'package:viora/ui/focus/input_mode.dart';
import 'package:viora/features/mine/mine_page.dart';
import 'package:viora/ui/nav/phone_nav_bar.dart';
import 'package:viora/ui/nav/side_nav_rail.dart';
import 'package:viora/ui/nav/top_tab_bar.dart';
import 'package:viora/ui/scale/design_scale.dart';
import 'package:viora/ui/widgets/fill_grid.dart';

import 'focus_navigation_test.dart' show tmdbFixtures, unmount;

/// 手机竖屏（411×914dp）
Future<void> pumpPhone(WidgetTester tester, {Size physical = const Size(1080, 2400)}) async {
  SharedPreferences.setMockInitialValues({});
  PackageInfo.setMockInitialValues(
    appName: 'Viora',
    packageName: 'viora',
    version: '0.17.8',
    buildNumber: '1',
    buildSignature: '',
  );
  PlatformProfile.debugOverride = PlatformProfile.phone;
  InputMode.markPointer();
  autoCheckUpdatesOnLaunch = false;
  tester.view.physicalSize = physical;
  tester.view.devicePixelRatio = 2.625;
  addTearDown(tester.view.reset);
  await tester.pumpWidget(ProviderScope(overrides: tmdbFixtures, child: const VioraApp()));
  await tester.pumpAndSettle();
}

void main() {
  tearDown(() => PlatformProfile.debugOverride = PlatformProfile.desktop);

  test('手机按屏幕短边缩放：竖屏横屏字一样大，平板封顶', () {
    expect(DesignScale.phoneScale(const Size(411, 914)), closeTo(0.571, 0.001));
    expect(DesignScale.phoneScale(const Size(914, 411)), DesignScale.phoneScale(const Size(411, 914)));
    expect(DesignScale.phoneScale(const Size(1280, 800)), 0.9);
  });

  test('手机网格竖屏放三列海报，电视 / Windows 列数不变', () {
    PlatformProfile.debugOverride = PlatformProfile.phone;
    // 720 宽的画布减去两边 32 的边距
    final phone = fillGridLayout(656, 220, 24, 1.3);
    expect(phone.$1, 3);
    PlatformProfile.debugOverride = PlatformProfile.tv;
    expect(fillGridLayout(1728, 220, 24, 1.3).$1, 7);
  });

  test('手机边距：没有电视的过扫描安全区，导航在底部', () {
    PlatformProfile.debugOverride = PlatformProfile.phone;
    expect(VSpace.safeH, 32);
    expect(VSpace.contentLeft, 32);
    PlatformProfile.debugOverride = PlatformProfile.tv;
    expect(VSpace.safeH, 96);
    PlatformProfile.debugOverride = PlatformProfile.desktop;
    expect(VSpace.contentLeft, 176);
  });

  testWidgets('手机用底部导航栏：点「观看记录」切换页面，没有侧边栏和电视标签栏', (tester) async {
    await pumpPhone(tester);
    expect(find.byType(PhoneNavBar), findsOneWidget);
    expect(find.byType(SideNavRail), findsNothing);
    expect(find.byType(TopTabBar), findsNothing);
    // 首页右上角有搜索
    expect(find.byType(PhoneSearchButton), findsOneWidget);
    await tester.tap(find.descendant(of: find.byType(PhoneNavBar), matching: find.text('观看记录')));
    await tester.pumpAndSettle();
    expect(find.byType(PhoneSearchButton), findsNothing);
    expect(find.byType(PhoneMineButton), findsNothing);
    expect(find.text('观看记录'), findsWidgets);
    await unmount(tester);
  });

  testWidgets('底部导航栏四项；首页左上角头像进「我的」，收藏从那里进去，返回回到「我的」', (tester) async {
    await pumpPhone(tester);
    final nav = find.byType(PhoneNavBar);
    for (final label in ['首页', '资源库', '观看记录', '设置']) {
      expect(find.descendant(of: nav, matching: find.text(label)), findsOneWidget);
    }
    expect(find.descendant(of: nav, matching: find.text('收藏')), findsNothing);
    await tester.tap(find.byType(PhoneMineButton));
    await tester.pumpAndSettle();
    expect(find.text('收藏'), findsOneWidget);
    expect(find.text('下载'), findsOneWidget);
    expect(find.byType(PhoneBackButton), findsOneWidget);
    await tester.tap(find.text('收藏'));
    await tester.pumpAndSettle();
    await tester.tap(find.byIcon(Icons.arrow_back_rounded));
    await tester.pumpAndSettle();
    expect(find.text('下载'), findsOneWidget);
    await tester.tap(find.byIcon(Icons.arrow_back_rounded));
    await tester.pumpAndSettle();
    expect(find.byType(PhoneMineButton), findsOneWidget);
    // 在「我的」点底栏的首页回到首页
    await tester.tap(find.byType(PhoneMineButton));
    await tester.pumpAndSettle();
    expect(find.text('下载'), findsOneWidget);
    await tester.tap(find.descendant(of: find.byType(PhoneNavBar), matching: find.text('首页')));
    await tester.pumpAndSettle();
    expect(find.byType(PhoneMineButton), findsOneWidget);
    await unmount(tester);
  });

  testWidgets('手机设置的单选项是下拉框：点开选一项', (tester) async {
    await pumpPhone(tester);
    await tester.tap(find.descendant(of: find.byType(PhoneNavBar), matching: find.text('设置')));
    await tester.pumpAndSettle();
    await tester.tap(find.text('播放'));
    await tester.pumpAndSettle();
    expect(find.text('256 MB'), findsOneWidget);
    expect(find.text('512 MB'), findsNothing);
    await tester.tap(find.text('256 MB'));
    await tester.pumpAndSettle();
    await tester.tap(find.text('512 MB').last);
    await tester.pumpAndSettle();
    expect(find.text('512 MB'), findsOneWidget);
    expect(find.text('256 MB'), findsNothing);
    await unmount(tester);
  });

  testWidgets('下拉菜单打开时按返回键只关掉菜单，不离开设置', (tester) async {
    await pumpPhone(tester);
    await tester.tap(find.descendant(of: find.byType(PhoneNavBar), matching: find.text('设置')));
    await tester.pumpAndSettle();
    await tester.tap(find.text('播放'));
    await tester.pumpAndSettle();
    await tester.tap(find.text('256 MB'));
    await tester.pumpAndSettle();
    expect(find.text('512 MB'), findsOneWidget);
    await tester.binding.handlePopRoute();
    await tester.pumpAndSettle();
    expect(find.text('512 MB'), findsNothing);
    expect(find.text('256 MB'), findsOneWidget);
    await unmount(tester);
  });

  testWidgets('手机设置：先列分类，点进去整屏显示，返回回到分类列表', (tester) async {
    await pumpPhone(tester);
    await tester.tap(find.descendant(of: find.byType(PhoneNavBar), matching: find.text('设置')));
    await tester.pumpAndSettle();
    expect(find.text('关于与更新'), findsOneWidget);
    expect(find.text('播放预加载'), findsNothing);
    await tester.tap(find.text('播放'));
    await tester.pumpAndSettle();
    expect(find.text('播放预加载'), findsOneWidget);
    await tester.tap(find.byIcon(Icons.arrow_back_rounded).first);
    await tester.pumpAndSettle();
    expect(find.text('关于与更新'), findsOneWidget);
    // 「界面模式」只在安卓上有
    await tester.tap(find.text('界面与窗口'));
    await tester.pumpAndSettle();
    expect(find.textContaining('界面模式'), findsOneWidget);
    await unmount(tester);
  });

  testWidgets('输入法弹出时底部导航栏收起，内容区缩到键盘上面', (tester) async {
    await pumpPhone(tester);
    expect(find.byType(PhoneNavBar), findsOneWidget);
    tester.view.viewInsets = const FakeViewPadding(bottom: 800);
    await tester.pumpAndSettle();
    expect(find.byType(PhoneNavBar), findsNothing);
    tester.view.resetViewInsets();
    await tester.pumpAndSettle();
    expect(find.byType(PhoneNavBar), findsOneWidget);
    await unmount(tester);
  });

  testWidgets('手机横屏也能用，底部导航栏变矮', (tester) async {
    await pumpPhone(tester, physical: const Size(2400, 1080));
    expect(tester.getSize(find.byType(PhoneNavBar)).height, 80);
    await unmount(tester);
  });

  group('播放手势', () {
    late List<String> log;
    Future<void> pumpLayer(WidgetTester tester) async {
      log = [];
      tester.view.physicalSize = const Size(900, 400);
      tester.view.devicePixelRatio = 1;
      addTearDown(tester.view.reset);
      await tester.pumpWidget(
        MaterialApp(
          home: PlayerTouchLayer(
            onTap: () => log.add('tap'),
            onDoubleTap: (side) => log.add('double $side'),
            onSeekStart: () => log.add('seek start'),
            onSeekUpdate: (f) => log.add('seek ${f.toStringAsFixed(1)}'),
            onSeekEnd: (commit) => log.add('seek end $commit'),
            onLongPressStart: () => log.add('fast'),
            onLongPressEnd: () => log.add('normal'),
          ),
        ),
      );
    }

    testWidgets('单击显示控制栏，双击两侧快退快进、中间暂停', (tester) async {
      await pumpLayer(tester);
      await tester.tapAt(const Offset(450, 200));
      await tester.pump(const Duration(milliseconds: 400));
      expect(log, ['tap']);
      for (final x in [100.0, 450.0, 800.0]) {
        await tester.tapAt(Offset(x, 200));
        await tester.pump(const Duration(milliseconds: 50));
        await tester.tapAt(Offset(x, 200));
        await tester.pump(const Duration(milliseconds: 400));
      }
      expect(log, ['tap', 'double -1', 'double 0', 'double 1']);
    });

    testWidgets('左右滑拖进度，松手跳过去', (tester) async {
      await pumpLayer(tester);
      await tester.dragFrom(const Offset(300, 200), const Offset(450, 0));
      await tester.pumpAndSettle();
      expect(log.first, 'seek start');
      expect(log[log.length - 2], 'seek 0.5');
      expect(log.last, 'seek end true');
    });

    testWidgets('长按 2 倍速，松开恢复', (tester) async {
      await pumpLayer(tester);
      final g = await tester.startGesture(const Offset(450, 200));
      await tester.pump(const Duration(seconds: 1));
      expect(log, ['fast']);
      await g.up();
      await tester.pumpAndSettle();
      expect(log, ['fast', 'normal']);
    });
  });
}
