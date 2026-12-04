import 'package:flutter/material.dart';
import 'package:flutter/foundation.dart';
import 'package:flutter/rendering.dart' show ScrollCacheExtent;
import 'package:flutter/gestures.dart';
import 'package:flutter/services.dart';

import '../../app/platform_profile.dart';
import '../../app/theme.dart';
import '../focus/row_focus.dart';
import '../focus/input_mode.dart';
import '../widgets/image_sizing.dart';

typedef FocusRowItemBuilder = Widget Function(BuildContext context, int index, FocusNode node);

/// 横向滚动的一行卡片（首页 / 详情页通用）。
///
/// - 关键线滚动：焦点卡片固定在内容区左侧（x = [leading]），行内容滚动
/// - 行记忆：注册到 [RowFocusScope]，↑↓ 回到本行时恢复上次位置
/// - 聚焦时整行纵向滚到视口 [verticalAlignment] 处
class FocusRow extends StatefulWidget {
  /// 卡片显示的缩放：手机整体缩小到 0.76（竖屏一行露出三张多海报）。
  /// 预取海报时要按同样的比例算图片尺寸，否则预取的和卡片实际请求的不是同一档
  static double get cardScale => PlatformProfile.isPhone ? 0.76 : 1.0;

  const FocusRow({
    super.key,
    required this.rowIndex,
    required this.itemCount,
    required this.itemExtent,
    required this.height,
    required this.itemBuilder,
    this.title,
    this.trailing,
    this.gap = VSpace.rowGap,
    double? leading,
    this.verticalAlignment = 0.32,
    this.onItemFocused,
    this.initialIndex = 0,
    this.itemKeys,
    this.autoScrollVertical = true,
    this.forwardShiftWheelAtEdge = false,
    // 命名参数不能是私有的，只能在初始化列表里赋值
    // ignore: prefer_initializing_formals
  }) : _leading = leading;

  /// 初始位置：行一出现就滚到这一项，↓ 进入本行时焦点也落在这里（如详情页当前看到的那一集）
  final int initialIndex;
  final List<Object>? itemKeys;
  final bool autoScrollVertical;
  final bool forwardShiftWheelAtEdge;

  final int rowIndex;
  final int itemCount;

  /// 单个元素宽度（不含间距）
  final double itemExtent;

  /// 元素区域高度（卡片 + 标题文字）
  final double height;
  final FocusRowItemBuilder itemBuilder;
  final String? title;
  final Widget? trailing;
  final double gap;
  final double? _leading;

  /// 行的左边距（关键线），默认与内容左边距对齐（电视和 Windows 不同）
  double get leading => _leading ?? VSpace.contentLeft;
  final double verticalAlignment;
  final ValueChanged<int>? onItemFocused;

  /// 为焦点放大和外发光预留的上下空间
  static const focusBleed = 28.0;

  @override
  State<FocusRow> createState() => _FocusRowState();
}

class _FocusRowState extends State<FocusRow> implements RevealableFocusRow {
  /// 手机：卡片整体缩小到 0.76（竖屏一行露出三张多海报），间距也收窄
  static double get _k => FocusRow.cardScale;
  double get _extent => widget.itemExtent * _k;
  double get _gap => PlatformProfile.isPhone ? widget.gap * 0.67 : widget.gap;

  Widget _scaled(Widget child) => _k == 1
      ? child
      : FittedBox(
          fit: BoxFit.fitWidth,
          alignment: Alignment.topLeft,
          child: SizedBox(
            width: widget.itemExtent,
            height: widget.height,
            child: Builder(builder: (context) => scaleImageDensity(context, _k, child)),
          ),
        );

  late final ScrollController _scroll;
  final _nodes = <Object, FocusNode>{};
  RowFocusController? _controller;
  int _remembered = 0;

  @override
  int get length => widget.itemCount;

  @override
  int get rememberedIndex => _remembered;

  @override
  FocusNode nodeAt(int index) {
    final key = widget.itemKeys?[index] ?? index;
    return _nodes.putIfAbsent(key, () {
      final node = FocusNode(debugLabel: 'row${widget.rowIndex}#$index');
      node.addListener(() {
        final i = widget.itemKeys?.indexOf(key) ?? index;
        if (node.hasPrimaryFocus && i >= 0 && i < widget.itemCount) _onItemFocused(i);
      });
      return node;
    });
  }

  @override
  Future<FocusNode?> revealNode(int index) async {
    if (!mounted || index < 0 || index >= length) return null;
    var node = nodeAt(index);
    if (node.context != null) return node;
    if (!_scroll.hasClients) return null;
    _scroll.jumpTo((index * (_extent + _gap)).clamp(0.0, _scroll.position.maxScrollExtent));
    await WidgetsBinding.instance.endOfFrame;
    if (!mounted || index >= length) return null;
    node = nodeAt(index);
    return node.context == null ? null : node;
  }

  @override
  int? indexOfNode(FocusNode node) {
    for (final entry in _nodes.entries) {
      if (!identical(entry.value, node)) continue;
      final index = widget.itemKeys?.indexOf(entry.key) ?? entry.key as int;
      return index >= 0 && index < length ? index : null;
    }
    return null;
  }

  @override
  void initState() {
    super.initState();
    _remembered = widget.itemCount == 0 ? 0 : widget.initialIndex.clamp(0, widget.itemCount - 1);
    _scroll = ScrollController(
      initialScrollOffset: _remembered * (_extent + _gap),
      keepScrollOffset: widget.itemKeys == null,
    );
    if (_reveal) {
      _scroll.addListener(_revealVisible);
      WidgetsBinding.instance.addPostFrameCallback((_) => _revealVisible(initial: true));
    }
  }

  // ───────── 浏览动画：横向滚动时，新进入画面的卡片从下往上依次浮现 ─────────
  // Windows 和关掉低配模式的电视做；电视低配模式不做

  late final bool _reveal = !PerfMode.lite;

  /// 第一次布局前先按屏幕宽度估计哪些卡片在画面里（它们直接显示，不闪一下），布局后再按实际宽度校正
  void _estimateRevealed() {
    if (!_reveal || _revealed.value >= 0 || widget.itemCount == 0) return;
    final stride = _extent + _gap;
    final offset = _remembered * stride;
    _revealed.value = ((offset + MediaQuery.sizeOf(context).width - widget.leading) / stride).floor().clamp(
      0,
      widget.itemCount - 1,
    );
  }

  /// 已经出现过的最后一张卡片（之后的卡片进入画面时播放浮现动画）；-1 = 还没布局
  final _revealed = ValueNotifier(-1);

  /// 每张卡片开始浮现的时间（依次错开）
  final _revealAt = <int, Duration>{};
  final _revealClock = Stopwatch()..start();

  /// 上次的画面宽度（窗口变宽时校正）
  double? _revealViewport;

  static const _revealStagger = Duration(milliseconds: 55);

  void _revealVisible({bool initial = false}) {
    if (!mounted || !_scroll.hasClients || !_scroll.position.hasViewportDimension) return;
    final p = _scroll.position;
    final last = ((p.pixels + p.viewportDimension - widget.leading) / (_extent + _gap)).floor().clamp(
      -1,
      widget.itemCount - 1,
    );
    // 第一次显示（页面打开）时屏幕上的卡片直接显示，不做动画
    if (initial || _revealed.value < 0 || VMotion.reduced(context)) {
      if (last > _revealed.value) _revealed.value = last;
      return;
    }
    if (last <= _revealed.value) return;
    final now = _revealClock.elapsed;
    for (var i = _revealed.value + 1, k = 0; i <= last; i++, k++) {
      _revealAt[i] = now + _revealStagger * k;
    }
    _revealed.value = last;
  }

  @override
  void didChangeDependencies() {
    super.didChangeDependencies();
    _estimateRevealed();
    final controller = RowFocusScope.of(context);
    if (!identical(controller, _controller)) {
      _controller?.unregister(widget.rowIndex, this);
      _controller = controller..register(widget.rowIndex, this);
    }
  }

  @override
  void didUpdateWidget(FocusRow oldWidget) {
    super.didUpdateWidget(oldWidget);
    // 数据后到（卡片数从 0 变成 N）：同样先估计哪些卡片在画面里
    if (oldWidget.itemCount == 0) {
      _estimateRevealed();
    } else if (_reveal && oldWidget.itemCount != widget.itemCount) {
      // 卡片数变了（比如退出播放后「继续观看」多了一项）：画面里新出现的卡片直接显示，不等滚动
      WidgetsBinding.instance.addPostFrameCallback((_) => _revealVisible(initial: true));
    }
    if (oldWidget.rowIndex != widget.rowIndex) {
      _controller?.unregister(oldWidget.rowIndex, this);
      _controller?.register(widget.rowIndex, this);
    }
    final keys = widget.itemKeys;
    final oldKeys = oldWidget.itemKeys;
    var focusedMoved = false;
    if (keys != null && oldKeys != null && _remembered < oldKeys.length && !listEquals(oldKeys, keys)) {
      // 列表前面插入 / 删除了元素：行记忆跟着作品走；持有焦点的卡片换了位置时把行滚到它新的位置
      final oldKey = oldKeys[_remembered];
      final moved = keys.indexOf(oldKey);
      focusedMoved = moved >= 0 && moved != _remembered && _nodes[oldKey]?.hasFocus == true;
      if (moved >= 0) _remembered = moved;
    }
    if (_remembered >= widget.itemCount) _remembered = 0;
    if (keys != null && !listEquals(oldKeys, keys)) {
      final moved = _remembered;
      WidgetsBinding.instance.addPostFrameCallback((_) {
        if (!mounted) return;
        if (focusedMoved && _scroll.hasClients) {
          _scroll.jumpTo((moved * (_extent + _gap)).clamp(0.0, _scroll.position.maxScrollExtent));
        }
        final retired = _nodes.keys.where((k) => !widget.itemKeys!.contains(k) && _nodes[k]!.context == null).toList();
        for (final key in retired) {
          _nodes.remove(key)?.dispose();
        }
      });
    }
  }

  @override
  void dispose() {
    _controller?.unregister(widget.rowIndex, this);
    for (final node in _nodes.values) {
      node.dispose();
    }
    _scroll.removeListener(_revealVisible);
    _scroll.dispose();
    _revealed.dispose();
    super.dispose();
  }

  void _onItemFocused(int index) {
    _remembered = index;
    widget.onItemFocused?.call(index);
    // 鼠标悬停 / 点击带来的焦点不滚动，布局保持不动
    if (!InputMode.shouldAutoScroll) return;

    if (_scroll.hasClients) {
      final position = _scroll.position;
      final target = (index * (_extent + _gap)).clamp(0.0, position.maxScrollExtent);
      if (VMotion.reduced(context)) {
        _scroll.jumpTo(target);
      } else {
        _scroll.animateTo(target, duration: VMotion.scroll, curve: Curves.easeOutCubic);
      }
    }
    if (widget.autoScrollVertical) {
      Scrollable.ensureVisible(
        context,
        alignment: widget.verticalAlignment,
        duration: VMotion.duration(context, VMotion.scroll),
        curve: Curves.easeOutCubic,
      );
    }
  }

  void _forwardEdgeScroll(PointerSignalEvent event) {
    if (event is! PointerScrollEvent || event.kind != PointerDeviceKind.mouse || !_scroll.hasClients) return;
    final keys = HardwareKeyboard.instance.logicalKeysPressed;
    if (!keys.contains(LogicalKeyboardKey.shiftLeft) && !keys.contains(LogicalKeyboardKey.shiftRight)) return;
    final delta = event.scrollDelta.dy;
    final row = _scroll.position;
    if (delta == 0 || (row.pixels + delta).clamp(row.minScrollExtent, row.maxScrollExtent) != row.pixels) return;
    final parent = Scrollable.maybeOf(context, axis: Axis.vertical)?.position;
    if (parent == null ||
        (parent.pixels + delta).clamp(parent.minScrollExtent, parent.maxScrollExtent) == parent.pixels) {
      return;
    }
    // 行内可以移动时交给 Flutter；只有行边界的 Shift+滚轮才转交纵向页面。
    GestureBinding.instance.pointerSignalResolver.register(event, (e) {
      InputMode.markPointer();
      parent.pointerScroll((e as PointerScrollEvent).scrollDelta.dy);
    });
  }

  @override
  Widget build(BuildContext context) {
    final title = widget.title;
    return Column(
      crossAxisAlignment: CrossAxisAlignment.start,
      mainAxisSize: MainAxisSize.min,
      children: [
        if (title != null)
          Padding(
            padding: EdgeInsets.only(left: widget.leading, right: VSpace.safeH),
            child: Row(
              children: [
                Text(title, style: VText.rowTitle.copyWith(color: const Color(0xEBFFFFFF))),
                const Spacer(),
                ?widget.trailing,
              ],
            ),
          ),
        // 关键线左侧裁掉：已滚过的卡片不在导航栏后面露出。
        ClipRect(
          clipper: _LeftEdgeClipper(widget.leading - FocusRow.focusBleed),
          child: SizedBox(
            height: widget.height * _k + FocusRow.focusBleed * 2,
            child: NotificationListener<ScrollMetricsNotification>(
              // 窗口变宽（最大化、拖大窗口）时画面里多出来的卡片直接显示，不等滚动
              // （只看画面宽度：滚动时列表估算的总长度也会变，那时要照常播放浮现动画）
              onNotification: (n) {
                final w = n.metrics.viewportDimension;
                if (_reveal && w != _revealViewport) {
                  final grew = _revealViewport != null && w > _revealViewport!;
                  _revealViewport = w;
                  if (grew) _revealVisible(initial: true);
                }
                return false;
              },
              child: Listener(
                onPointerSignal: widget.forwardShiftWheelAtEdge && PlatformProfile.isDesktop
                    ? _forwardEdgeScroll
                    : null,
                child: ListView.separated(
                  controller: _scroll,
                  scrollDirection: Axis.horizontal,
                  clipBehavior: Clip.none,
                  // 屏幕外提前构建的范围：电视 800 像素（左右各多两三张卡），电脑 1600，手机 700。
                  // 电视上每行少建一半屏外卡片，首页十来行加起来少解码几十张海报。
                  // 手机竖屏画布只有 720 宽，1600 等于每行在屏外多建两屏多（约九张）卡片：进首页那一帧要多建上千个控件
                  scrollCacheExtent: ScrollCacheExtent.pixels(
                    PlatformProfile.isTv
                        ? 800
                        : PlatformProfile.isPhone
                        ? 700
                        : 1600,
                  ),
                  padding: EdgeInsets.fromLTRB(widget.leading, FocusRow.focusBleed, VSpace.safeH, FocusRow.focusBleed),
                  itemCount: widget.itemCount,
                  findItemIndexCallback: widget.itemKeys == null
                      ? null
                      : (key) {
                          final i = widget.itemKeys!.indexOf((key as ValueKey<Object>).value);
                          return i < 0 ? null : i;
                        },
                  separatorBuilder: (_, _) => SizedBox(width: _gap),
                  itemBuilder: (context, index) => SizedBox(
                    key: widget.itemKeys == null ? null : ValueKey(widget.itemKeys![index]),
                    width: _extent,
                    child: _scaled(
                      _reveal
                          ? _RiseIn(
                              index: index,
                              revealed: _revealed,
                              startAt: () => _revealAt[index],
                              clock: _revealClock,
                              child: widget.itemBuilder(context, index, nodeAt(index)),
                            )
                          : widget.itemBuilder(context, index, nodeAt(index)),
                    ),
                  ),
                ),
              ),
            ),
          ),
        ),
      ],
    );
  }
}

class _LeftEdgeClipper extends CustomClipper<Rect> {
  const _LeftEdgeClipper(this.left);

  final double left;

  @override
  Rect getClip(Size size) => Rect.fromLTRB(left, -200, size.width + 200, size.height + 200);

  @override
  bool shouldReclip(_LeftEdgeClipper oldClipper) => oldClipper.left != left;
}

/// Windows 浏览动画：卡片还没进入画面时隐藏，进入画面时从下往上浮现（依次错开）。
/// 打开页面时屏幕上已有的卡片、系统减少动画时直接显示
class _RiseIn extends StatefulWidget {
  const _RiseIn({
    required this.index,
    required this.revealed,
    required this.startAt,
    required this.clock,
    required this.child,
  });

  final int index;
  final ValueListenable<int> revealed;
  final Duration? Function() startAt;
  final Stopwatch clock;
  final Widget child;

  @override
  State<_RiseIn> createState() => _RiseInState();
}

class _RiseInState extends State<_RiseIn> with SingleTickerProviderStateMixin {
  late final _c = AnimationController(vsync: this, duration: const Duration(milliseconds: 420));
  late final _curve = CurvedAnimation(parent: _c, curve: Curves.easeOutCubic);

  @override
  void initState() {
    super.initState();
    if (widget.revealed.value < 0) {
      // 还没布局：等第一次布局决定
      widget.revealed.addListener(_onReveal);
    } else if (widget.index <= widget.revealed.value) {
      _start();
    } else {
      widget.revealed.addListener(_onReveal);
    }
  }

  void _onReveal() {
    if (widget.index > widget.revealed.value) return;
    widget.revealed.removeListener(_onReveal);
    _start();
  }

  void _start() {
    final at = widget.startAt();
    if (at == null) {
      _c.value = 1; // 打开页面时就在画面里：直接显示
      return;
    }
    final wait = at - widget.clock.elapsed;
    if (wait <= Duration.zero) {
      _c.forward();
    } else {
      Future<void>.delayed(wait, () {
        if (mounted) _c.forward();
      });
    }
  }

  @override
  void dispose() {
    widget.revealed.removeListener(_onReveal);
    _curve.dispose();
    _c.dispose();
    super.dispose();
  }

  @override
  Widget build(BuildContext context) {
    return AnimatedBuilder(
      animation: _curve,
      child: widget.child,
      // 结构始终不变（动画结束后也包着 Opacity / Transform）：换结构会让卡片重建、丢掉焦点和正在进行的点击
      builder: (context, child) {
        final t = _curve.value;
        return Opacity(
          opacity: t,
          child: Transform.translate(offset: Offset(0, (1 - t) * 36), child: child),
        );
      },
    );
  }
}
