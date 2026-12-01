import 'package:flutter/material.dart';
import 'package:flutter/services.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:go_router/go_router.dart';
import 'package:viora/app/platform_profile.dart';
import 'package:viora/features/home/home_page.dart';
import 'package:viora/ui/focus/input_mode.dart';

import 'home_lazy_test.dart' show pumpHome, verticalController;

Future<void> go(WidgetTester tester, String path) async {
  GoRouter.of(tester.element(find.byType(Navigator).first)).go(path);
  await tester.pumpAndSettle();
}

void main() {
  tearDown(() => PlatformProfile.debugOverride = PlatformProfile.desktop);

  for (final profile in [PlatformProfile.desktop, PlatformProfile.phone, PlatformProfile.tv]) {
    testWidgets('$profile：切到其他页面再回首页，首页不重建，滚动位置保留', (tester) async {
      await pumpHome(
        tester,
        profile: profile,
        viewport: profile == PlatformProfile.phone ? const Size(1080, 2400) : const Size(1920, 1080),
      );
      final home = tester.element(find.byType(HomePage));
      // 用鼠标 / 手指滚动（焦点不跟着走）
      InputMode.markPointer();
      addTearDown(InputMode.markKey);
      final scroll = verticalController(tester);
      scroll.jumpTo(600);
      await tester.pumpAndSettle();

      await go(tester, '/library');
      // 首页还在，但隐藏：不画、找不到（跳过隐藏的控件时）
      expect(find.byType(HomePage), findsNothing);
      expect(find.byType(HomePage, skipOffstage: false), findsOneWidget);
      expect(find.text('还没有媒体服务器'), findsOneWidget);

      await go(tester, '/');
      expect(identical(tester.element(find.byType(HomePage)), home), isTrue);
      expect(verticalController(tester).offset, 600);
    });
  }

  testWidgets('隐藏的首页不处理返回键，也不参与方向键焦点', (tester) async {
    await pumpHome(tester, profile: PlatformProfile.desktop);
    await go(tester, '/history');
    expect(find.text('还没有观看记录'), findsOneWidget);
    // 首页的控件都不能拿到焦点
    for (var i = 0; i < 6; i++) {
      await tester.sendKeyEvent(LogicalKeyboardKey.arrowDown);
      await tester.pumpAndSettle();
      final label = FocusManager.instance.primaryFocus?.debugLabel ?? '';
      expect(label.startsWith('hero'), isFalse, reason: label);
    }
  });

  testWidgets('电视：首页隐藏两分钟后释放，再回来重新构建', (tester) async {
    await pumpHome(tester, profile: PlatformProfile.tv);
    final home = tester.element(find.byType(HomePage));
    // 两分钟内回来过一次：之后再离开仍会按时释放
    await go(tester, '/library');
    await tester.pump(const Duration(minutes: 1));
    await go(tester, '/');
    expect(identical(tester.element(find.byType(HomePage)), home), isTrue);
    await go(tester, '/library');
    await tester.pump(const Duration(minutes: 3));
    await tester.pumpAndSettle();
    expect(find.byType(HomePage, skipOffstage: false), findsNothing);
    await go(tester, '/');
    expect(find.byType(HomePage), findsOneWidget);
    expect(identical(tester.element(find.byType(HomePage)), home), isFalse);
  });

  testWidgets('电视：首页被详情、播放等全屏页盖住太久也释放，返回时重建；其他平台不释放', (tester) async {
    for (final profile in [PlatformProfile.tv, PlatformProfile.desktop]) {
      await pumpHome(tester, profile: profile);
      final home = tester.element(find.byType(HomePage));
      final nav = Navigator.of(home, rootNavigator: true);
      nav.push(MaterialPageRoute<void>(builder: (_) => const Scaffold()));
      await tester.pumpAndSettle();
      await tester.pump(const Duration(minutes: 3));
      await tester.pumpAndSettle();
      final tv = profile == PlatformProfile.tv;
      expect(find.byType(HomePage, skipOffstage: false), tv ? findsNothing : findsOneWidget, reason: '$profile');
      nav.pop();
      await tester.pumpAndSettle();
      expect(find.byType(HomePage), findsOneWidget, reason: '$profile');
      expect(identical(tester.element(find.byType(HomePage)), home), !tv, reason: '$profile');
      await tester.pumpWidget(const SizedBox());
    }
  });
}
