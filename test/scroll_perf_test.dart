import 'package:flutter/gestures.dart';
import 'package:flutter/material.dart';
import 'package:flutter_riverpod/flutter_riverpod.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:viora/app/platform_profile.dart';
import 'package:viora/ui/focus/focusable.dart';
import 'package:viora/ui/glass/glass.dart';
import 'package:viora/ui/widgets/image_sizing.dart';

Widget host(Widget child) => ProviderScope(
  child: MaterialApp(home: Scaffold(body: child)),
);

void main() {
  tearDown(() => PlatformProfile.debugOverride = PlatformProfile.desktop);

  testWidgets('手机：滚动内容里的玻璃不做实时模糊，固定浮层照常模糊', (tester) async {
    PlatformProfile.debugOverride = PlatformProfile.phone;
    await tester.pumpWidget(
      host(
        Column(
          children: [
            const Glass(key: ValueKey('fixed'), child: SizedBox(width: 100, height: 40)),
            Expanded(
              child: ListView(
                children: const [Glass(key: ValueKey('scrolling'), child: SizedBox(width: 100, height: 40))],
              ),
            ),
          ],
        ),
      ),
    );
    expect(find.descendant(of: find.byKey(const ValueKey('fixed')), matching: find.byType(BackdropFilter)), findsOne);
    expect(
      find.descendant(of: find.byKey(const ValueKey('scrolling')), matching: find.byType(BackdropFilter)),
      findsNothing,
    );
  });

  testWidgets('Windows：滚动内容里的玻璃也不做实时模糊', (tester) async {
    PlatformProfile.debugOverride = PlatformProfile.desktop;
    await tester.pumpWidget(host(ListView(children: const [Glass(child: SizedBox(width: 100, height: 40))])));
    expect(find.byType(BackdropFilter), findsNothing);
    await tester.pumpWidget(host(const Glass(child: SizedBox(width: 100, height: 40))));
    expect(find.byType(BackdropFilter), findsOne);
  });

  testWidgets('关掉模糊时保持结构：BackdropFilter 还在但不生效，子控件不重建', (tester) async {
    PlatformProfile.debugOverride = PlatformProfile.desktop;
    final key = GlobalKey();
    Widget glass(bool on) => host(
      Glass(
        blurEnabled: on,
        child: SizedBox(key: key, width: 100, height: 40),
      ),
    );
    await tester.pumpWidget(glass(true));
    final before = key.currentContext;
    expect(tester.widget<BackdropFilter>(find.byType(BackdropFilter)).enabled, isTrue);
    await tester.pumpWidget(glass(false));
    expect(tester.widget<BackdropFilter>(find.byType(BackdropFilter)).enabled, isFalse);
    expect(identical(key.currentContext, before), isTrue);
  });

  testWidgets('触屏：手指按下就划走不画按下效果；按住不动才画', (tester) async {
    PlatformProfile.debugOverride = PlatformProfile.phone;
    var taps = 0;
    await tester.pumpWidget(
      host(
        ListView(
          children: [
            VFocusable(onActivate: () => taps++, builder: (_, _) => const SizedBox(width: 300, height: 200)),
            const SizedBox(height: 2000),
          ],
        ),
      ),
    );
    double scale() => tester.widget<AnimatedScale>(find.byType(AnimatedScale)).scale;
    final center = tester.getCenter(find.byType(VFocusable));

    // 按下后立刻划动：一直没有按下效果，也不触发点击
    final swipe = await tester.startGesture(center, kind: PointerDeviceKind.touch);
    await tester.pump();
    expect(scale(), 1.0);
    await swipe.moveBy(const Offset(0, -80));
    await tester.pump();
    await swipe.moveBy(const Offset(0, -80));
    await tester.pump(const Duration(milliseconds: 200));
    expect(scale(), 1.0);
    await swipe.up();
    await tester.pumpAndSettle();
    expect(taps, 0);

    // 按住不动超过按下判定时间：显示按下效果，松开后执行
    await tester.drag(find.byType(ListView), const Offset(0, 500));
    await tester.pumpAndSettle();
    final hold = await tester.startGesture(tester.getCenter(find.byType(VFocusable)), kind: PointerDeviceKind.touch);
    await tester.pump(kPressTimeout + const Duration(milliseconds: 20));
    expect(scale(), lessThan(1.0));
    await hold.up();
    await tester.pumpAndSettle();
    expect(taps, 1);
    expect(scale(), 1.0);
  });

  testWidgets('缩小显示的卡片按实际大小选图片尺寸，放大不改', (tester) async {
    late double shrunk, enlarged;
    await tester.pumpWidget(
      MediaQuery(
        data: const MediaQueryData(devicePixelRatio: 2),
        child: Builder(
          builder: (context) => Column(
            children: [
              scaleImageDensity(
                context,
                0.76,
                Builder(
                  builder: (c) {
                    shrunk = MediaQuery.devicePixelRatioOf(c);
                    return const SizedBox();
                  },
                ),
              ),
              scaleImageDensity(
                context,
                1.2,
                Builder(
                  builder: (c) {
                    enlarged = MediaQuery.devicePixelRatioOf(c);
                    return const SizedBox();
                  },
                ),
              ),
            ],
          ),
        ),
      ),
    );
    expect(shrunk, closeTo(1.52, 1e-9));
    expect(enlarged, 2);
  });
}
