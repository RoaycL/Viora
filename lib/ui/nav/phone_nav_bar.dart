import 'package:flutter/foundation.dart';
import 'package:flutter/material.dart';

import '../../app/theme.dart';
import '../focus/focusable.dart';
import 'side_nav_rail.dart' show NavItem;

/// 手机底部导航栏：四个一级页面（首页、资源库、收藏、我的），图标 + 文字，当前页面高亮。
/// 观看记录、下载、设置都在「我的」里；搜索在首页右上角（[PhoneSearchButton]）。
///
/// 底部留出系统导航栏 / 手势条的高度（[bottomInset]），背景是不透明的深色，内容不会透到下面。
/// 接上键盘时也能用方向键：在内容最下面按 ↓ 进来，←→ 切换，↑ 回到内容。
class PhoneNavBar extends StatelessWidget {
  const PhoneNavBar({
    super.key,
    required this.active,
    required this.nodes,
    required this.onSelect,
    this.bottomInset = 0,
  });

  final NavItem active;
  final Map<String, FocusNode> nodes;
  final ValueChanged<NavItem> onSelect;

  /// 系统导航栏的高度（画布像素）
  final double bottomInset;

  static const items = [NavItem.home, NavItem.library, NavItem.favorites, NavItem.settings];

  /// 手机上从「我的」进去的页面（有返回按钮，返回回到「我的」）
  static const minePaths = {'/history', '/downloads'};

  /// 底部导航栏上的名字：设置页在手机上是「我的」
  static String shortLabel(NavItem item) => item == NavItem.settings ? '我的' : item.label;

  static IconData iconOf(NavItem item) => item == NavItem.settings ? Icons.person_outline_rounded : item.icon;

  /// 当前页面高亮哪一项：观看记录、下载、搜索算在「我的」/ 首页下面
  static NavItem tabFor(NavItem active) => switch (active) {
    NavItem.history || NavItem.downloads => NavItem.settings,
    NavItem.search => NavItem.home,
    _ => active,
  };

  /// 横屏时更矮（图标和文字左右排）
  static double heightOf(BuildContext context) {
    final size = MediaQuery.sizeOf(context);
    return size.width > size.height ? 80.0 : VSpace.phoneNavBar;
  }

  @override
  Widget build(BuildContext context) {
    return Container(
      height: heightOf(context) + bottomInset,
      padding: EdgeInsets.only(bottom: bottomInset),
      decoration: const BoxDecoration(
        color: Color(0xF20C0E13),
        border: Border(top: BorderSide(color: VColors.glassBorder)),
      ),
      child: FocusTraversalGroup(
        policy: OrderedTraversalPolicy(),
        child: Row(
          children: [
            for (final (i, item) in items.indexed)
              Expanded(
                child: FocusTraversalOrder(
                  order: NumericFocusOrder(i.toDouble()),
                  child: _Tab(item: item, node: nodes[item.path]!, active: item == tabFor(active), onSelect: onSelect),
                ),
              ),
          ],
        ),
      ),
    );
  }
}

class _Tab extends StatelessWidget {
  const _Tab({required this.item, required this.node, required this.active, required this.onSelect});

  final NavItem item;
  final FocusNode node;
  final bool active;
  final ValueChanged<NavItem> onSelect;

  @override
  Widget build(BuildContext context) {
    return VFocusable(
      semanticLabel: item.label,
      selected: active,
      focusNode: node,
      radius: VRadius.md,
      scale: 1,
      onActivate: () => onSelect(item),
      builder: (context, focused) {
        final color = active ? VColors.accent : const Color(0x9EFFFFFF);
        final size = MediaQuery.sizeOf(context);
        final wide = size.width > size.height;
        return SizedBox.expand(
          child: Flex(
            direction: wide ? Axis.horizontal : Axis.vertical,
            mainAxisAlignment: MainAxisAlignment.center,
            children: [
              AnimatedContainer(
                duration: VMotion.duration(context, VMotion.focus),
                width: 76,
                height: 44,
                decoration: BoxDecoration(
                  color: active ? const Color(0x29A9B6FF) : const Color(0x00A9B6FF),
                  borderRadius: BorderRadius.circular(VRadius.pill),
                ),
                child: Icon(PhoneNavBar.iconOf(item), size: 36, color: active ? Colors.white : color),
              ),
              SizedBox(width: wide ? 8 : 0, height: wide ? 0 : 6),
              Text(
                PhoneNavBar.shortLabel(item),
                maxLines: 1,
                style: TextStyle(
                  fontSize: 22,
                  height: 1.1,
                  color: active ? Colors.white : color,
                  fontWeight: active ? FontWeight.w700 : FontWeight.w400,
                ),
              ),
            ],
          ),
        );
      },
    );
  }
}

/// 手机右上角的搜索按钮（和页面标题在同一行）
class PhoneSearchButton extends StatelessWidget {
  const PhoneSearchButton({super.key, required this.node, required this.active, required this.onSelect});

  final FocusNode node;
  final bool active;
  final ValueChanged<NavItem> onSelect;

  @override
  Widget build(BuildContext context) {
    return VFocusable(
      semanticLabel: NavItem.search.label,
      selected: active,
      focusNode: node,
      radius: VRadius.pill,
      scale: 1,
      onActivate: () => onSelect(NavItem.search),
      builder: (context, focused) => Container(
        width: 76,
        height: 76,
        decoration: BoxDecoration(
          shape: BoxShape.circle,
          color: active ? const Color(0x40FFFFFF) : const Color(0x33000000),
          border: Border.all(color: VColors.glassBorder),
        ),
        child: const Icon(Icons.search_rounded, size: 40, color: Colors.white),
      ),
    );
  }
}

/// 手机左上角的返回按钮：不在一级页面时显示（服务器、媒体库、详情页……）。
/// 放在整个应用的最上层，位置避开状态栏；应用壳里的子页面会整体下移给它让出一行（[VSpace.phoneBackRow]）
class PhoneBackButton extends StatelessWidget {
  const PhoneBackButton({super.key, required this.visible, required this.onBack});

  final ValueListenable<bool> visible;
  final VoidCallback onBack;

  @override
  Widget build(BuildContext context) {
    final padding = MediaQuery.paddingOf(context);
    return Positioned(
      left: VSpace.safeH - 12 + padding.left,
      top: padding.top + 12,
      child: ValueListenableBuilder<bool>(
        valueListenable: visible,
        builder: (context, show, _) => show
            ? ExcludeFocus(
                child: Semantics(
                  button: true,
                  label: '返回',
                  child: GestureDetector(
                    behavior: HitTestBehavior.opaque,
                    onTap: onBack,
                    child: Container(
                      width: 76,
                      height: 76,
                      decoration: BoxDecoration(
                        shape: BoxShape.circle,
                        color: const Color(0x59000000),
                        border: Border.all(color: VColors.glassBorder),
                      ),
                      child: const Icon(Icons.arrow_back_rounded, size: 40, color: Colors.white),
                    ),
                  ),
                ),
              )
            : const SizedBox.shrink(),
      ),
    );
  }
}
