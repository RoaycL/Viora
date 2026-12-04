import 'package:flutter/material.dart';
import 'package:flutter/services.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:go_router/go_router.dart';
import 'package:viora/app/platform_profile.dart';
import 'package:viora/data/tmdb/tmdb_client.dart';

import 'home_lazy_test.dart' show pumpHome;

void main() {
  tearDown(() => PlatformProfile.debugOverride = PlatformProfile.desktop);

  testWidgets('电视：播出平台页往下翻远再往回翻，回收后重建的第一行不抢焦点', (tester) async {
    await pumpHome(
      tester,
      overrides: [
        tmdbNetworkProvider.overrideWith(
          (ref, id) async => [for (var i = 0; i < 200; i++) TmdbTitle(id: i + 1, isTv: true, title: '剧集$i')],
        ),
      ],
    );
    GoRouter.of(tester.element(find.byType(Navigator).first)).push('/tmdb/network/1?name=测试');
    await tester.pumpAndSettle();
    FocusNode? focus() => FocusManager.instance.primaryFocus;
    final first = focus();
    expect(first?.debugLabel, 'tmdb-grid');
    for (var i = 0; i < 12; i++) {
      await tester.sendKeyEvent(LogicalKeyboardKey.arrowDown);
      await tester.pumpAndSettle();
    }
    // 第一行已经被回收
    expect(first!.context?.mounted ?? false, isFalse);
    final scroll = tester.state<ScrollableState>(find.byType(Scrollable).last).position;
    // 一行一行往回翻：第一行进入预建范围、重新建起来时，焦点不能被它拉回顶部
    var last = scroll.pixels;
    for (var i = 0; i < 9; i++) {
      await tester.sendKeyEvent(LogicalKeyboardKey.arrowUp);
      await tester.pumpAndSettle();
      expect(scroll.pixels, greaterThan(0), reason: '第 ${i + 1} 次 ↑');
      expect(last - scroll.pixels, lessThan(800), reason: '第 ${i + 1} 次 ↑ 一下跳了太远');
      last = scroll.pixels;
    }
    expect(focus()?.debugLabel, 'tmdb-grid');
  });
}
