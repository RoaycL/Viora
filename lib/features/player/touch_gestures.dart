import 'dart:async';

import 'package:flutter/material.dart';

import '../../app/theme.dart';
import '../../core/platform/device_controls.dart';
import '../../ui/glass/glass.dart';

/// 手机播放页的手势层（铺满画面，在控制栏下面）：
///
/// - 单击：显示 / 隐藏控制栏（打开面板时先关面板）
/// - 双击：左边三分之一快退、右边三分之一快进、中间暂停 / 播放
/// - 左右滑：拖动进度（松手跳过去，预览由播放页显示）
/// - 左半边上下滑：亮度（只改本应用窗口）；右半边上下滑：系统媒体音量
/// - 长按：按住时 2 倍速，松开恢复
class PlayerTouchLayer extends StatefulWidget {
  const PlayerTouchLayer({
    super.key,
    required this.onTap,
    required this.onDoubleTap,
    required this.onSeekStart,
    required this.onSeekUpdate,
    required this.onSeekEnd,
    required this.onLongPressStart,
    required this.onLongPressEnd,
  });

  final VoidCallback onTap;

  /// 双击的位置：-1 左边、0 中间、1 右边
  final ValueChanged<int> onDoubleTap;
  final VoidCallback onSeekStart;

  /// 从开始拖动累计的水平距离，按画面宽度算（-1 ~ 1）
  final ValueChanged<double> onSeekUpdate;

  /// 松手（true = 跳过去；false = 取消）
  final ValueChanged<bool> onSeekEnd;
  final VoidCallback onLongPressStart;
  final VoidCallback onLongPressEnd;

  @override
  State<PlayerTouchLayer> createState() => _PlayerTouchLayerState();
}

enum _Drag { none, seek, brightness, volume }

class _PlayerTouchLayerState extends State<PlayerTouchLayer> {
  _Drag _drag = _Drag.none;
  Offset _start = Offset.zero;
  Offset _total = Offset.zero;
  double _from = 0.5;

  /// 正在调的亮度 / 音量（0~1），显示在画面中间
  double? _level;
  Timer? _hide;
  Offset _doubleTapAt = Offset.zero;

  /// 指示器显示的是亮度还是音量（松手后到隐藏前也保持）
  _Drag _shownKind = _Drag.volume;

  /// 长按加速中
  bool _fast = false;

  void _endFast() {
    if (!_fast) return;
    _fast = false;
    widget.onLongPressEnd();
  }

  /// 拖动多远才判断方向
  static const _slop = 18.0;

  @override
  void dispose() {
    _hide?.cancel();
    if (_drag == _Drag.seek) widget.onSeekEnd(false);
    super.dispose();
  }

  /// 竖向手势的起始亮度 / 音量还没读到：这期间只累计移动，不写入（不然会先按旧的起点跳一下）
  bool _levelReady = false;

  Future<void> _beginVertical(_Drag kind) async {
    _drag = kind;
    _shownKind = kind;
    _levelReady = false;
    final current = kind == _Drag.brightness ? await DeviceControls.brightness() : await DeviceControls.volume();
    if (!mounted || _drag != kind) return;
    _from = current ?? 0.5;
    _levelReady = true;
    _applyVertical();
  }

  void _applyVertical() {
    final h = context.size?.height ?? 1;
    // 从下往上滑整个画面高度的 80% 就是 0 → 100%
    final value = (_from - _total.dy / (h * 0.8)).clamp(0.0, 1.0);
    if (_drag == _Drag.brightness) {
      unawaited(DeviceControls.setBrightness(value));
    } else {
      unawaited(DeviceControls.setVolume(value));
    }
    _hide?.cancel();
    setState(() => _level = value);
  }

  void _onPanStart(DragStartDetails d) {
    _start = d.localPosition;
    _total = Offset.zero;
    _drag = _Drag.none;
  }

  void _onPanUpdate(DragUpdateDetails d) {
    _total += d.delta;
    final size = context.size ?? Size.zero;
    if (size.isEmpty) return;
    switch (_drag) {
      case _Drag.none:
        if (_total.distance < _slop) return;
        if (_total.dx.abs() > _total.dy.abs()) {
          _drag = _Drag.seek;
          widget.onSeekStart();
          widget.onSeekUpdate(_total.dx / size.width);
        } else {
          unawaited(_beginVertical(_start.dx < size.width / 2 ? _Drag.brightness : _Drag.volume));
        }
      case _Drag.seek:
        widget.onSeekUpdate(_total.dx / size.width);
      case _Drag.brightness || _Drag.volume:
        if (_levelReady) _applyVertical();
    }
  }

  void _onPanEnd(bool commit) {
    final drag = _drag;
    _drag = _Drag.none;
    if (drag == _Drag.seek) widget.onSeekEnd(commit);
    if (drag == _Drag.brightness || drag == _Drag.volume) {
      _hide?.cancel();
      _hide = Timer(const Duration(milliseconds: 700), () {
        if (mounted) setState(() => _level = null);
      });
    }
  }

  @override
  Widget build(BuildContext context) {
    final level = _level;
    return Stack(
      fit: StackFit.expand,
      children: [
        GestureDetector(
          behavior: HitTestBehavior.opaque,
          onTap: widget.onTap,
          onDoubleTapDown: (d) => _doubleTapAt = d.localPosition,
          onDoubleTap: () {
            final w = context.size?.width ?? 1;
            final x = _doubleTapAt.dx / w;
            widget.onDoubleTap(x < 1 / 3 ? -1 : (x > 2 / 3 ? 1 : 0));
          },
          onLongPressStart: (_) {
            _fast = true;
            widget.onLongPressStart();
          },
          onLongPressEnd: (_) => _endFast(),
          onLongPressCancel: _endFast,
          onPanStart: _onPanStart,
          onPanUpdate: _onPanUpdate,
          onPanEnd: (_) => _onPanEnd(true),
          onPanCancel: () => _onPanEnd(false),
        ),
        if (level != null)
          IgnorePointer(
            child: Center(
              child: Glass(
                radius: VRadius.panel,
                padding: const EdgeInsets.symmetric(horizontal: 36, vertical: 24),
                child: Column(
                  mainAxisSize: MainAxisSize.min,
                  children: [
                    Icon(
                      _isBrightness
                          ? Icons.brightness_6_rounded
                          : (level == 0 ? Icons.volume_off_rounded : Icons.volume_up_rounded),
                      size: 52,
                      color: Colors.white,
                    ),
                    const SizedBox(height: 16),
                    SizedBox(
                      width: 240,
                      child: ClipRRect(
                        borderRadius: BorderRadius.circular(4),
                        child: LinearProgressIndicator(
                          value: level,
                          minHeight: 8,
                          color: Colors.white,
                          backgroundColor: const Color(0x33FFFFFF),
                        ),
                      ),
                    ),
                    const SizedBox(height: 12),
                    Text('${(level * 100).round()}%', style: numericStyle(VText.label)),
                  ],
                ),
              ),
            ),
          ),
      ],
    );
  }

  bool get _isBrightness => _shownKind == _Drag.brightness;
}
