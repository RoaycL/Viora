import 'dart:async';

import 'package:flutter/gestures.dart';
import 'package:flutter/material.dart';
import 'package:flutter/services.dart';

import '../../app/input/intents.dart';
import '../../app/platform_profile.dart';
import '../../app/theme.dart';
import 'input_mode.dart';

/// 可聚焦元素的统一外壳（docs/07-input-control.md §2）。
///
/// - 焦点态：放大 + 白色描边 + 外发光（[builder] 也能拿到 focused 自行绘制）
/// - 确认键：松开时执行 [onActivate]；按住 ≥500ms 改为 [onMenu]
/// - 鼠标：悬停即聚焦，左键执行，右键菜单
/// - 菜单键（MenuIntent）：[onMenu]
class VFocusable extends StatefulWidget {
  const VFocusable({
    super.key,
    required this.builder,
    this.focusNode,
    this.autofocus = false,
    this.onActivate,
    this.onMenu,
    this.onFocusChange,
    this.radius = VRadius.card,
    this.scale = VMotion.focusScale,
    this.alignment = Alignment.center,
    this.showRing = true,
    this.ringWidth = 3,
    this.enabled = true,
    this.semanticLabel,
    this.semanticValue,
    this.selected,
    this.toggled,
  });

  final Widget Function(BuildContext context, bool focused) builder;
  final FocusNode? focusNode;
  final bool autofocus;
  final VoidCallback? onActivate;
  final VoidCallback? onMenu;
  final ValueChanged<bool>? onFocusChange;
  final double radius;
  final double scale;
  final Alignment alignment;
  final bool showRing;
  final double ringWidth;

  /// 不可用控件仍能接收焦点，以免电视上的异步播放按钮使行导航失去锚点。
  /// 没有操作回调时也视为不可用，不响应确认、鼠标或辅助技术操作。
  final bool enabled;
  final String? semanticLabel;
  final String? semanticValue;
  final bool? selected;
  final bool? toggled;

  static const longPress = Duration(milliseconds: 500);

  @override
  State<VFocusable> createState() => _VFocusableState();
}

class _VFocusableState extends State<VFocusable> {
  FocusNode? _ownNode;
  FocusNode get _node => widget.focusNode ?? (_ownNode ??= FocusNode(debugLabel: 'VFocusable'));

  bool _focused = false;

  /// 鼠标正停在上面（Windows：用鼠标时只有悬停的控件显示焦点样式）
  bool _hovered = false;
  Timer? _pressTimer;
  bool _pressed = false;
  bool _longPressFired = false;
  LogicalKeyboardKey? _pressKey;

  bool get _enabled => widget.enabled && (widget.onActivate != null || widget.onMenu != null);

  void _cancelPress() {
    _pressTimer?.cancel();
    _pressKey = null;
    _longPressFired = false;
    if (_pressed) setState(() => _pressed = false);
  }

  @override
  void didUpdateWidget(VFocusable oldWidget) {
    super.didUpdateWidget(oldWidget);
    if (!_enabled || oldWidget.focusNode != widget.focusNode) _cancelPress();
  }

  @override
  void dispose() {
    _pressTimer?.cancel();
    _ownNode?.dispose();
    super.dispose();
  }

  void _handleFocusChange(bool focused) {
    if (!focused) _cancelPress();
    setState(() => _focused = focused);
    widget.onFocusChange?.call(focused);
  }

  void _activate() {
    if (!_enabled || widget.onActivate == null) return;
    _cancelPress();
    _node.requestFocus();
    widget.onActivate!();
  }

  void _menu() {
    if (!_enabled || widget.onMenu == null) return;
    _cancelPress();
    _node.requestFocus();
    widget.onMenu!();
  }

  KeyEventResult _handleKey(FocusNode node, KeyEvent event) {
    if (!confirmKeys.contains(event.logicalKey)) return KeyEventResult.ignored;
    if (!_enabled) return KeyEventResult.handled;
    if (event is KeyDownEvent) {
      if (_pressKey != null) return KeyEventResult.handled;
      _pressKey = event.logicalKey;
      setState(() => _pressed = true);
      _longPressFired = false;
      _pressTimer?.cancel();
      if (widget.onMenu != null) {
        _pressTimer = Timer(VFocusable.longPress, () {
          if (!mounted || !_node.hasFocus || !_enabled || _pressKey == null) return;
          _longPressFired = true;
          setState(() => _pressed = false);
          widget.onMenu?.call();
        });
      }
    } else if (event is KeyUpEvent && event.logicalKey == _pressKey) {
      final activate = _pressed && !_longPressFired;
      _cancelPress();
      if (activate) _activate();
    }
    // KeyRepeatEvent 也吞掉，避免长按时触发其他快捷键。
    return KeyEventResult.handled;
  }

  @override
  Widget build(BuildContext context) {
    // 手机触屏：点按后不显示焦点框、不放大、不按聚焦样式画（接上键盘按方向键后才显示）。
    // Windows 用鼠标时同理：进页面自动落下的焦点不画白框，只有鼠标悬停的控件显示；按方向键 / Tab 后照常显示
    final touch = InputMode.pointer && (PlatformProfile.isPhone || (PlatformProfile.isDesktop && !_hovered));
    final child = widget.builder(context, _focused && _enabled && !touch);
    final radius = BorderRadius.circular(widget.radius);
    final reduced = VMotion.reduced(context);
    final duration = VMotion.duration(context, VMotion.focus);
    final showRing = _focused && !touch && (widget.showRing || !_enabled);
    // Windows 离屏幕近：放大幅度减半、光晕更淡、描边更细；电视保持远距离也能看清的焦点效果
    final desktop = PlatformProfile.isDesktop;
    final scale = desktop ? 1 + (widget.scale - 1) * 0.5 : widget.scale;

    Widget decorated = AnimatedContainer(
      duration: duration,
      curve: Curves.easeOut,
      decoration: BoxDecoration(
        borderRadius: radius,
        boxShadow: showRing && _enabled && !reduced
            ? desktop
                  ? const [BoxShadow(color: Color(0x40000000), blurRadius: 24, offset: Offset(0, 10))]
                  : PerfMode.lite
                  // 电视低配模式：不要 50 像素的模糊光晕（焦点每移动一次，放大动画的每一帧都要在弱 GPU 上重画这圈大模糊），
                  // 只留一圈不模糊的外框
                  ? const [BoxShadow(color: Color(0x1FFFFFFF), spreadRadius: 6)]
                  : const [
                      BoxShadow(color: Color(0x1FFFFFFF), spreadRadius: 6),
                      BoxShadow(color: VColors.focusGlow, blurRadius: 50, offset: Offset(0, 18)),
                    ]
            : const [],
      ),
      foregroundDecoration: showRing || _pressed
          ? BoxDecoration(
              borderRadius: radius,
              color: _pressed ? const Color(0x1F000000) : null,
              border: showRing ? Border.all(color: VColors.focusRing, width: desktop ? 2 : widget.ringWidth) : null,
            )
          : null,
      child: child,
    );

    if (!reduced) {
      decorated = AnimatedScale(
        scale: _enabled ? (_focused && !touch ? scale : 1.0) * (_pressed ? 0.98 : 1.0) : 1.0,
        duration: duration,
        curve: Curves.easeOut,
        alignment: widget.alignment,
        child: decorated,
      );
    }

    return Semantics(
      container: true,
      button: widget.toggled == null,
      enabled: _enabled,
      focusable: _node.canRequestFocus,
      focused: _node.canRequestFocus ? _focused : null,
      onFocus: _node.canRequestFocus ? _node.requestFocus : null,
      selected: widget.selected,
      toggled: widget.toggled,
      label: widget.semanticLabel,
      value: widget.semanticValue,
      // 明确命名的控件由这里统一朗读，避免 Logo、图标和可视文字重复命名。
      excludeSemantics: widget.semanticLabel != null,
      onTap: _enabled && widget.onActivate != null ? _activate : null,
      onLongPress: _enabled && widget.onMenu != null ? _menu : null,
      child: Actions(
        actions: <Type, Action<Intent>>{
          if (widget.onMenu != null) MenuIntent: CallbackAction<MenuIntent>(onInvoke: (_) => _menu()),
        },
        child: Focus(
          focusNode: _node,
          autofocus: widget.autofocus,
          includeSemantics: false,
          onFocusChange: _handleFocusChange,
          onKeyEvent: _handleKey,
          child: MouseRegion(
            cursor: _enabled ? SystemMouseCursors.click : SystemMouseCursors.basic,
            // 只响应真实的鼠标移动（onHover），不用 onEnter：
            // 键盘滚动页面时静止的指针会"进入"新元素，不能因此抢走焦点。
            onHover: (_) {
              InputMode.markPointer();
              if (!_hovered) setState(() => _hovered = true);
              if (!_node.hasFocus) _node.requestFocus();
            },
            onExit: (_) {
              if (_hovered) setState(() => _hovered = false);
            },
            child: Listener(
              onPointerDown: (event) {
                InputMode.markPointer();
                if (event.buttons == kSecondaryMouseButton) {
                  _menu();
                } else if (event.kind == PointerDeviceKind.touch) {
                  // 触屏：手指按下时多半是要划动列表，不立刻画按下效果（缩小 + 压暗），
                  // 否则每次划动开头被按住的卡片都要缩一下再弹回，整张卡片跟着重绘。等确认是点按（onTapDown）再画
                } else if (_enabled && widget.onActivate != null && event.buttons == kPrimaryMouseButton) {
                  setState(() => _pressed = true);
                }
              },
              onPointerCancel: (_) => _cancelPress(),
              child: GestureDetector(
                excludeFromSemantics: true,
                behavior: HitTestBehavior.opaque,
                // 不可用控件仍消费点击，防止事件落到背后的 Hero 或播放画面。
                onTap: _activate,
                onTapDown: (details) {
                  // 触屏按住不动一小会儿（没有开始划动）才算按下
                  if (details.kind == PointerDeviceKind.touch && _enabled && widget.onActivate != null && !_pressed) {
                    setState(() => _pressed = true);
                  }
                },
                onTapUp: (_) => _cancelPress(),
                onTapCancel: _cancelPress,
                // 手机：长按打开菜单（电视长按确认键、Windows 右键）
                onLongPress: PlatformProfile.isPhone && _enabled && widget.onMenu != null ? _menu : null,
                child: decorated,
              ),
            ),
          ),
        ),
      ),
    );
  }
}
