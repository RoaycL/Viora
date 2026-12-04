import 'package:flutter/material.dart';

import '../../app/theme.dart';
import '../glass/glass.dart';
import '../widgets/status_bar.dart';

/// Windows 右上角：服务器在线状态 + 时间、搜索按钮（和电视顶部标签栏右侧一样）。
/// 用鼠标点；键盘用 Ctrl+F 或 / 打开搜索，所以不参与方向键焦点
class TopRightBar extends StatelessWidget {
  const TopRightBar({super.key, required this.searchActive, required this.onSearch, this.blurEnabled = true});

  /// 当前在搜索页（图标常亮）
  final bool searchActive;
  final VoidCallback onSearch;

  /// 只有首页背后是背景大图、值得实时模糊；其他页面上海报、列表从下面滚过，
  /// 每帧重新模糊这两块很费，换成深色底（结构不变，回首页再打开）
  final bool blurEnabled;

  @override
  Widget build(BuildContext context) {
    // 时间和搜索两块玻璃模糊参数相同、互不重叠：放进同一个 BackdropGroup，每帧只读一次背景。
    // 它们浮在滚动的页面上，页面一动就要重新模糊
    return ExcludeFocus(
      child: BackdropGroup(
        child: Row(
          mainAxisSize: MainAxisSize.min,
          children: [
            StatusBar(compact: true, blurEnabled: blurEnabled),
            const SizedBox(width: 14),
            _SearchButton(active: searchActive, blurEnabled: blurEnabled, onTap: onSearch),
          ],
        ),
      ),
    );
  }
}

class _SearchButton extends StatefulWidget {
  const _SearchButton({required this.active, required this.blurEnabled, required this.onTap});

  final bool active;
  final bool blurEnabled;
  final VoidCallback onTap;

  @override
  State<_SearchButton> createState() => _SearchButtonState();
}

class _SearchButtonState extends State<_SearchButton> {
  bool _hover = false;

  @override
  Widget build(BuildContext context) {
    final lit = _hover;
    final fill = widget.active ? const Color(0x33FFFFFF) : VColors.glassFill;
    return Tooltip(
      message: '搜索（Ctrl+F）',
      waitDuration: const Duration(milliseconds: 500),
      child: Semantics(
        button: true,
        selected: widget.active,
        label: '搜索',
        child: MouseRegion(
          cursor: SystemMouseCursors.click,
          onEnter: (_) => setState(() => _hover = true),
          onExit: (_) => setState(() => _hover = false),
          child: GestureDetector(
            onTap: widget.onTap,
            // 和左边的时钟一样是磨砂玻璃圆钮（原来是一块不模糊的半透明色）；鼠标移上去变白
            child: lit
                ? AnimatedContainer(
                    duration: VMotion.duration(context, VMotion.focus),
                    width: 50,
                    height: 50,
                    decoration: const BoxDecoration(shape: BoxShape.circle, color: Colors.white),
                    child: Icon(
                      Icons.search_rounded,
                      size: 28,
                      color: lit
                          ? VColors.background
                          : widget.active
                          ? Colors.white
                          : const Color(0xD9FFFFFF),
                    ),
                  )
                : Glass(
                    radius: 25,
                    blur: 20,
                    blurEnabled: widget.blurEnabled,
                    width: 50,
                    height: 50,
                    fill: widget.blurEnabled ? fill : Color.alphaBlend(fill, VColors.glassUnder),
                    child: Icon(
                      Icons.search_rounded,
                      size: 28,
                      color: lit
                          ? VColors.background
                          : widget.active
                          ? Colors.white
                          : const Color(0xD9FFFFFF),
                    ),
                  ),
          ),
        ),
      ),
    );
  }
}
