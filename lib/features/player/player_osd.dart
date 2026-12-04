import 'dart:async';
import 'dart:math' show max;

import 'package:flutter/gestures.dart';
import 'package:flutter/material.dart';
import 'package:flutter/rendering.dart' show RenderStack, ScrollCacheExtent;
import 'package:flutter_riverpod/flutter_riverpod.dart';

import '../../app/platform_profile.dart';
import '../../app/theme.dart';
import '../../app/window_frame.dart';
import '../../data/aggregate/sources.dart';
import '../../data/config/app_config.dart';
import '../../data/config/config_store.dart';
import '../../data/media/media_models.dart';
import '../../domain/models/segment.dart';
import '../../player/engine.dart';
import '../../player/trickplay.dart';
import '../../ui/widgets/brand_badges.dart';
import '../../ui/focus/focus_auto_scroll.dart';
import '../../ui/focus/focusable.dart';
import '../../ui/glass/glass.dart';
import '../../ui/rows/cards.dart';
import '../../ui/widgets/server_image.dart';
import '../../ui/widgets/skeleton.dart';
import '../browse/media_cards.dart' show formatClock;
import '../library/library_page.dart' show ServerTypeLogo;

/// 播放控制层下方显示的面板（替换按钮行）
enum OsdPanel { none, sources, episodes }

/// 播放控制层（docs/08-player.md §4）：
/// 顶部 = 关闭、标题、时间与网速、弹幕 / 小窗 / 全屏（仅 Windows）/ 音轨 / 字幕 / 更多；
/// 底部 = 进度条，以及播放暂停、下一集、清晰度（切换资源）、选集、倍速。
class PlayerOsd extends ConsumerWidget {
  const PlayerOsd({
    super.key,
    required this.state,
    required this.title,
    required this.source,
    required this.pendingSeek,
    required this.segments,
    required this.danmakuOn,
    required this.isEpisode,
    required this.hasNext,
    required this.panel,
    required this.playNode,
    this.topNode,
    required this.onBack,
    required this.onPlayPause,
    required this.onNext,
    required this.onSeek,
    required this.onDanmaku,
    required this.onDanmakuMenu,
    required this.onAudio,
    required this.onSubtitle,
    required this.onMore,
    required this.onSources,
    required this.onEpisodes,
    required this.onRate,
    required this.onHoverControls,
    this.panelChild,
    this.volume = 1,
    this.muted = false,
    this.onVolume,
    this.onMute,
    this.trickplay,
    this.onBottomBarHeight,
  });

  /// 底部控制栏（连同进度条上方一点空隙）从画面底部算起占多高（画面高度的比例）；字幕据此给它让位
  final ValueChanged<double>? onBottomBarHeight;

  /// 进度条缩略图（服务器生成了才有）：Windows 鼠标悬停 / 拖动进度条时显示
  final Trickplay? trickplay;

  /// Windows 音量（0–1）与静音；电视不显示音量控件（用遥控器调系统音量）
  final double volume;
  final bool muted;
  final ValueChanged<double>? onVolume;
  final VoidCallback? onMute;

  final EngineState state;
  final String title;
  final MediaSourceInfo? source;
  final Duration? pendingSeek;
  final List<Segment> segments;
  final bool danmakuOn;
  final bool isEpisode;
  final bool hasNext;
  final OsdPanel panel;
  final Widget? panelChild;

  /// 播放 / 暂停按钮的焦点（电视按 ↓ 时焦点落在这里）
  final FocusNode playNode;

  /// 右上角第一个按钮（弹幕）的焦点（电视按 ↑ 时焦点落在这里）
  final FocusNode? topNode;

  final VoidCallback onBack;
  final VoidCallback onPlayPause;
  final VoidCallback onNext;
  final ValueChanged<Duration> onSeek;
  final VoidCallback onDanmaku;
  final VoidCallback onDanmakuMenu;
  final VoidCallback onAudio;
  final VoidCallback onSubtitle;
  final VoidCallback onMore;
  final VoidCallback onSources;
  final VoidCallback onEpisodes;
  final VoidCallback onRate;

  /// 鼠标是否停在控制栏上（停着时不自动隐藏）
  final ValueChanged<bool> onHoverControls;

  @override
  Widget build(BuildContext context, WidgetRef ref) {
    final desktop = PlatformProfile.isDesktop;
    // Windows 上底部控制栏垫一块磨砂玻璃（mpv 是纹理，能模糊到画面）；电视低配和安卓保持渐变
    final frosted = desktop && ref.watch(glassQualityProvider) != GlassQuality.low;
    final pos = pendingSeek ?? state.position;
    final dur = state.duration;
    return Stack(
      fit: StackFit.expand,
      children: [
        IgnorePointer(
          child: DecoratedBox(
            decoration: BoxDecoration(
              gradient: LinearGradient(
                begin: Alignment.topCenter,
                end: Alignment.bottomCenter,
                stops: [0, 0.2, panel == OsdPanel.none ? 0.62 : 0.4, 1],
                colors: [
                  const Color(0xB3000000),
                  const Color(0x00000000),
                  const Color(0x00000000),
                  // 有磨砂玻璃托着时底部不用压那么黑，玻璃才透得出画面的颜色
                  frosted ? const Color(0x80000000) : const Color(0xE6000000),
                ],
              ),
            ),
          ),
        ),
        // ───── 顶部 ─────
        Positioned(
          left: VSpace.safeH,
          right: VSpace.safeH,
          top: VSpace.safeV,
          child: MouseRegion(
            onEnter: (_) => onHoverControls(true),
            onExit: (_) => onHoverControls(false),
            child: Row(
              children: [
                // Windows 用鼠标点关闭；手机点左上角返回；电视用遥控器返回键
                if (desktop || PlatformProfile.isPhone) ...[
                  OsdIconButton(
                    icon: desktop ? Icons.close_rounded : Icons.arrow_back_rounded,
                    label: desktop ? '关闭' : '返回',
                    onPressed: onBack,
                  ),
                  const SizedBox(width: 16),
                ],
                Expanded(
                  child: Text(
                    title,
                    maxLines: 1,
                    overflow: TextOverflow.ellipsis,
                    style: const TextStyle(
                      fontSize: 32,
                      fontWeight: FontWeight.w600,
                      shadows: [Shadow(color: Color(0x99000000), blurRadius: 12)],
                    ),
                  ),
                ),
                const SizedBox(width: 24),
                // 下载状态的长度一直在变（网速 / 已缓冲 x 分 x 秒）：放在按钮左边，变长变短只挤标题，不推动别的东西
                if (downloadStatus(state.speed, state.buffered - state.position) case final status?) ...[
                  Text(status, style: _statusStyle),
                  const SizedBox(width: 24),
                ],
                // 右上角的按钮也按顺序左右移动，到两端停住（按位置找时最左边的「弹幕」按 ← 会跳到底部）
                OrderedButtonRow(
                  mainAxisSize: MainAxisSize.min,
                  children: [
                    // 点击打开弹幕设置（开关、区域、字号……）；长按 / 右键直接开关
                    OsdIconButton(
                      focusNode: topNode,
                      label: danmakuOn ? '弹幕设置（弹幕：开）' : '弹幕设置（弹幕：关）',
                      onPressed: onDanmakuMenu,
                      onMenu: onDanmaku,
                      child: (focused) => _DanmakuGlyph(on: danmakuOn, focused: focused),
                    ),
                    if (desktop) ...[
                      OsdIconButton(
                        icon: Icons.picture_in_picture_alt_rounded,
                        iconSize: _TopIcon.pip,
                        label: '小窗播放',
                        onPressed: MiniPlayerWindow.toggle,
                      ),
                      ValueListenableBuilder<bool>(
                        valueListenable: windowFullScreen,
                        builder: (context, full, _) => OsdIconButton(
                          icon: full ? Icons.fullscreen_exit_rounded : Icons.fullscreen_rounded,
                          iconSize: _TopIcon.fullScreen,
                          label: full ? '退出全屏' : '全屏',
                          onPressed: toggleFullScreen,
                        ),
                      ),
                    ],
                    OsdIconButton(
                      icon: Icons.graphic_eq_rounded,
                      iconSize: _TopIcon.audio,
                      label: '音轨',
                      onPressed: onAudio,
                    ),
                    OsdIconButton(
                      icon: Icons.subtitles_outlined,
                      iconSize: _TopIcon.subtitle,
                      label: '字幕',
                      onPressed: onSubtitle,
                    ),
                    OsdIconButton(
                      icon: Icons.more_horiz_rounded,
                      iconSize: _TopIcon.more,
                      label: '更多',
                      onPressed: onMore,
                    ),
                  ],
                ),
                // 时间固定在最右边：位置不随下载状态变化
                const SizedBox(width: 20),
                const _Clock(),
              ],
            ),
          ),
        ),
        // ───── 底部 ─────
        Positioned(
          // 玻璃往外扩出内边距，里面的进度条和按钮位置不变
          left: VSpace.safeH - (frosted ? _barPad.left : 0),
          right: VSpace.safeH - (frosted ? _barPad.right : 0),
          bottom: VSpace.safeV - 12 - (frosted ? _barPad.bottom : 0),
          child: _ReportBarHeight(
            onChanged: onBottomBarHeight,
            child: MouseRegion(
              onEnter: (_) => onHoverControls(true),
              onExit: (_) => onHoverControls(false),
              child: _BottomBar(
                frosted: frosted,
                child: Column(
                  mainAxisSize: MainAxisSize.min,
                  children: [
                    Row(
                      children: [
                        SizedBox(width: 120, child: Text(formatClock(pos), style: _timeStyle)),
                        Expanded(
                          child: SeekBar(
                            position: pos,
                            duration: dur,
                            buffered: state.buffered,
                            segments: segments,
                            trickplay: trickplay,
                            onSeek: desktop ? onSeek : null,
                          ),
                        ),
                        SizedBox(
                          width: 120,
                          child: Text(formatClock(dur), textAlign: TextAlign.right, style: _timeStyle),
                        ),
                      ],
                    ),
                    const SizedBox(height: 14),
                    if (panel != OsdPanel.none && panelChild != null)
                      frosted ? _InsideGlass(child: panelChild!) : panelChild!
                    else
                      // ←→ 严格按顺序在按钮间移动：「下一集」和右边「分辨率」之间隔着大段空白，
                      // 按几何位置猜下一个按钮时电视上会过不去
                      OrderedButtonRow(
                        children: [
                          OsdIconButton(
                            focusNode: playNode,
                            icon: state.playing ? Icons.pause_rounded : Icons.play_arrow_rounded,
                            label: state.playing ? '暂停' : '播放',
                            size: 76,
                            iconSize: 50,
                            onPressed: onPlayPause,
                          ),
                          if (isEpisode)
                            OsdIconButton(
                              icon: Icons.skip_next_rounded,
                              label: '下一集',
                              iconSize: 40,
                              onPressed: hasNext ? onNext : null,
                            ),
                          if (desktop && onMute != null) ...[
                            OsdIconButton(
                              icon: muted || volume == 0
                                  ? Icons.volume_off_rounded
                                  : volume < 0.5
                                  ? Icons.volume_down_rounded
                                  : Icons.volume_up_rounded,
                              label: muted ? '取消静音' : '静音',
                              iconSize: 34,
                              onPressed: onMute,
                            ),
                            VolumeSlider(value: muted ? 0 : volume, onChanged: onVolume),
                          ],
                          const Spacer(),
                          if (source != null) OsdTextButton(label: _qualityLabel(source!), onPressed: onSources),
                          if (isEpisode) OsdTextButton(label: '选集', onPressed: onEpisodes),
                          OsdTextButton(label: state.rate == 1 ? '倍速' : '${_rate(state.rate)}x', onPressed: onRate),
                        ],
                      ),
                  ],
                ),
              ),
            ),
          ),
        ),
      ],
    );
  }

  static const _barPad = EdgeInsets.fromLTRB(28, 18, 28, 12);

  static final _timeStyle = numericStyle(
    const TextStyle(fontSize: 24, fontWeight: FontWeight.w600, fontFeatures: [FontFeature.tabularFigures()]),
  );

  static String _qualityLabel(MediaSourceInfo s) {
    final r = s.resolutionLabel;
    return r.isEmpty ? '资源' : r;
  }

  static String _rate(double r) => r == r.roundToDouble() ? r.toStringAsFixed(0) : '$r';
}

/// 每次布局后量一下底部控制栏的顶边离控制层底部多高（占控制层高度的比例），有变化就告诉播放页
class _ReportBarHeight extends StatefulWidget {
  const _ReportBarHeight({required this.onChanged, required this.child});

  final ValueChanged<double>? onChanged;
  final Widget child;

  @override
  State<_ReportBarHeight> createState() => _ReportBarHeightState();
}

class _ReportBarHeightState extends State<_ReportBarHeight> {
  double? _last;

  void _measure(Duration _) {
    if (!mounted || widget.onChanged == null) return;
    final bar = context.findRenderObject();
    // 控制层的根是铺满画面的 Stack：底部控制栏直接放在它里面
    final osd = context.findAncestorRenderObjectOfType<RenderStack>();
    if (bar is! RenderBox || osd == null || !bar.hasSize || !osd.hasSize || osd.size.height <= 0) return;
    final top = bar.localToGlobal(Offset.zero, ancestor: osd).dy;
    // 进度条上方的时间点 / 缩略图画在控制栏外面，字幕再多让出一点空隙
    final fraction = ((osd.size.height - top) / osd.size.height + 0.015).clamp(0.0, 0.9);
    if (_last != null && (fraction - _last!).abs() < 0.002) return;
    _last = fraction;
    widget.onChanged!(fraction);
  }

  @override
  Widget build(BuildContext context) {
    if (widget.onChanged != null) WidgetsBinding.instance.addPostFrameCallback(_measure);
    return widget.child;
  }
}

class _BottomBar extends StatelessWidget {
  const _BottomBar({required this.frosted, required this.child});

  final bool frosted;
  final Widget child;

  @override
  Widget build(BuildContext context) {
    if (!frosted) return child;
    // 玻璃只当背景画在后面，不包住控件：Glass 会裁掉子组件，进度条上方的时间和预览缩略图是画在进度条外面的
    return Stack(
      clipBehavior: Clip.none,
      children: [
        const Positioned.fill(child: Glass(radius: 28, frost: true, child: SizedBox.expand())),
        Padding(padding: PlayerOsd._barPad, child: child),
      ],
    );
  }
}

/// 玻璃里的选集 / 片源列表：卡片原本一直排到屏幕边，现在在内容的左右边缘处截齐（不在玻璃圆角处被硬切），
/// 右边淡出提示还能往后滚。上下和左边留出余量，焦点放大的卡片不被切边
class _InsideGlass extends StatelessWidget {
  const _InsideGlass({required this.child});

  final Widget child;

  @override
  Widget build(BuildContext context) {
    return ClipRect(
      clipper: const _HorizontalClip(),
      child: ShaderMask(
        blendMode: BlendMode.dstIn,
        shaderCallback: (rect) => LinearGradient(
          stops: [0, 1 - 48 / rect.width, 1],
          colors: const [Colors.white, Colors.white, Colors.transparent],
        ).createShader(rect),
        child: child,
      ),
    );
  }
}

class _HorizontalClip extends CustomClipper<Rect> {
  const _HorizontalClip();

  @override
  Rect getClip(Size size) => Rect.fromLTRB(-20, -40, size.width, size.height + 40);

  @override
  bool shouldReclip(_HorizontalClip oldClipper) => false;
}

/// 下载速度，如 6.1 MB/s / 850 KB/s
String formatSpeed(int bytesPerSecond) {
  if (bytesPerSecond >= 1 << 20) return '${(bytesPerSecond / (1 << 20)).toStringAsFixed(1)} MB/s';
  return '${(bytesPerSecond / 1024).round()} KB/s';
}

/// 右上角的下载状态。播放器是一阵一阵下载的：缓冲满了就停下、用掉一些再接着下，停下时速度就是 0
/// （不是断网）。所以速度为 0 但前面还有缓冲时显示「已缓冲 x」，两样都没有时才显示 0
String? downloadStatus(int? speed, Duration bufferedAhead) {
  if (speed == null) return null;
  if (speed > 0) return formatSpeed(speed);
  if (bufferedAhead >= const Duration(seconds: 5)) {
    final m = bufferedAhead.inMinutes, sec = bufferedAhead.inSeconds % 60;
    return '已缓冲 ${m > 0 ? '$m 分 ' : ''}${m > 0 && sec == 0 ? '' : '$sec 秒'}'.trim();
  }
  return formatSpeed(0);
}

/// 右上角各图标的字号。Material 图标在 24 格里实际占的大小差很多（全屏只有四个角、约 14 格；小窗约 22 格），
/// 同一个字号看起来一个大一个小：按图形实际大小分别换算，让每个图标看上去都约 26 像素
abstract final class _TopIcon {
  static const pip = 30.0;
  static const fullScreen = 40.0;
  static const audio = 32.0;
  static const subtitle = 30.0;
  static const more = 34.0;

  /// 「弹」字圆圈的直径
  static const danmaku = 26.0;
}

const _statusStyle = TextStyle(
  fontSize: 22,
  color: Color(0xD9FFFFFF),
  fontFeatures: [FontFeature.tabularFigures()],
  shadows: [Shadow(color: Color(0x99000000), blurRadius: 10)],
);

/// 右上角最右边的时间（时:分）
class _Clock extends StatefulWidget {
  const _Clock();

  @override
  State<_Clock> createState() => _ClockState();
}

class _ClockState extends State<_Clock> {
  Timer? _timer;

  @override
  void initState() {
    super.initState();
    _timer = Timer.periodic(const Duration(seconds: 10), (_) => setState(() {}));
  }

  @override
  void dispose() {
    _timer?.cancel();
    super.dispose();
  }

  @override
  Widget build(BuildContext context) {
    final now = TimeOfDay.now();
    return Text(
      '${now.hour.toString().padLeft(2, '0')}:${now.minute.toString().padLeft(2, '0')}',
      key: const ValueKey('osd-clock'),
      style: numericStyle(_statusStyle),
    );
  }
}

/// 圆形图标按钮：透明底，聚焦（电视）/ 悬停（Windows）时白底
class OsdIconButton extends StatelessWidget {
  const OsdIconButton({
    super.key,
    required this.label,
    required this.onPressed,
    this.icon,
    this.child,
    this.onMenu,
    this.focusNode,
    this.size = 64,
    this.iconSize = 32,
  });

  final IconData? icon;
  final Widget Function(bool focused)? child;
  final String label;
  final VoidCallback? onPressed;
  final VoidCallback? onMenu;
  final FocusNode? focusNode;
  final double size;
  final double iconSize;

  @override
  Widget build(BuildContext context) {
    return Tooltip(
      excludeFromSemantics: true,
      message: PlatformProfile.isDesktop ? label : '',
      waitDuration: const Duration(milliseconds: 600),
      child: Padding(
        padding: const EdgeInsets.symmetric(horizontal: 4),
        child: VFocusable(
          focusNode: focusNode,
          semanticLabel: label,
          radius: size / 2,
          scale: 1.06,
          showRing: false,
          onActivate: onPressed,
          onMenu: onMenu,
          builder: (context, focused) => AnimatedContainer(
            duration: VMotion.duration(context, VMotion.focus),
            width: size,
            height: size,
            alignment: Alignment.center,
            decoration: BoxDecoration(shape: BoxShape.circle, color: focused ? Colors.white : const Color(0x00FFFFFF)),
            child:
                child?.call(focused) ??
                Icon(
                  icon,
                  size: iconSize,
                  color: onPressed == null && onMenu == null
                      ? VColors.textTertiary
                      : (focused ? const Color(0xFF0B0C10) : Colors.white),
                  shadows: focused ? null : const [Shadow(color: Color(0x99000000), blurRadius: 10)],
                ),
          ),
        ),
      ),
    );
  }
}

/// 「弹」字图标；关闭时加一道斜线
class _DanmakuGlyph extends StatelessWidget {
  const _DanmakuGlyph({required this.on, required this.focused});

  final bool on;
  final bool focused;

  @override
  Widget build(BuildContext context) {
    final color = focused ? const Color(0xFF0B0C10) : Colors.white;
    return SizedBox(
      width: _TopIcon.danmaku,
      height: _TopIcon.danmaku,
      child: Stack(
        alignment: Alignment.center,
        children: [
          Container(
            decoration: BoxDecoration(
              shape: BoxShape.circle,
              // 线条粗细和 Material 图标（约 2 像素）一致，之前 2.4 粗、字也更大，比旁边的图标显得重
              border: Border.all(color: color, width: 2),
            ),
            alignment: Alignment.center,
            child: Text(
              '弹',
              style: TextStyle(fontSize: 14, height: 1, fontWeight: FontWeight.w600, color: color),
            ),
          ),
          if (!on)
            Transform.rotate(
              angle: -0.785,
              child: Container(
                width: 34,
                height: 2.6,
                decoration: BoxDecoration(
                  color: color,
                  borderRadius: BorderRadius.circular(2),
                  border: Border.all(color: focused ? Colors.white : const Color(0xFF0B0C10), width: 0.6),
                ),
              ),
            ),
        ],
      ),
    );
  }
}

/// 文字按钮（4K / 选集 / 倍速）
class OsdTextButton extends StatelessWidget {
  const OsdTextButton({super.key, required this.label, required this.onPressed, this.selected});

  final String label;
  final VoidCallback? onPressed;

  /// 选中态（面板里的分组标签）
  final bool? selected;

  @override
  Widget build(BuildContext context) {
    return Padding(
      padding: const EdgeInsets.only(left: 8),
      child: VFocusable(
        semanticLabel: label,
        selected: selected,
        radius: VRadius.sm,
        scale: 1.04,
        showRing: false,
        onActivate: onPressed,
        builder: (context, focused) => AnimatedContainer(
          duration: VMotion.duration(context, VMotion.focus),
          padding: const EdgeInsets.symmetric(horizontal: 22, vertical: 12),
          decoration: BoxDecoration(
            color: focused ? Colors.white : (selected == true ? const Color(0x33FFFFFF) : const Color(0x00FFFFFF)),
            borderRadius: BorderRadius.circular(VRadius.sm),
          ),
          child: Text(
            label,
            style: TextStyle(
              fontSize: 26,
              fontWeight: FontWeight.w600,
              color: focused ? const Color(0xFF0B0C10) : Colors.white,
              shadows: focused ? null : const [Shadow(color: Color(0x99000000), blurRadius: 10)],
            ),
          ),
        ),
      ),
    );
  }
}

/// Windows 音量滑块：点击 / 拖动设置音量，滚轮微调。不参与键盘焦点（↑↓ 在画面上就是调音量）
class VolumeSlider extends StatelessWidget {
  const VolumeSlider({super.key, required this.value, this.onChanged});

  final double value;
  final ValueChanged<double>? onChanged;

  static const width = 120.0;

  void _at(double dx) => onChanged?.call((dx / width).clamp(0.0, 1.0));

  @override
  Widget build(BuildContext context) {
    // 音量增强（超过 100%）时滑块变成琥珀色
    final fill = value > 1 ? const Color(0xFFFFB74D) : Colors.white;
    return ExcludeFocus(
      child: MouseRegion(
        cursor: SystemMouseCursors.click,
        child: Listener(
          onPointerSignal: (e) {
            if (e is PointerScrollEvent) {
              onChanged?.call((value + (e.scrollDelta.dy < 0 ? 0.05 : -0.05)).clamp(0.0, maxVolume));
            }
          },
          child: GestureDetector(
            behavior: HitTestBehavior.opaque,
            onTapDown: (d) => _at(d.localPosition.dx),
            onHorizontalDragUpdate: (d) => _at(d.localPosition.dx),
            child: SizedBox(
              key: const ValueKey('volume-slider'),
              width: width,
              height: 40,
              child: Center(
                child: Stack(
                  clipBehavior: Clip.none,
                  alignment: Alignment.centerLeft,
                  children: [
                    Container(
                      height: 5,
                      decoration: BoxDecoration(color: const Color(0x4DFFFFFF), borderRadius: BorderRadius.circular(3)),
                    ),
                    Container(
                      width: width * value.clamp(0.0, 1.0),
                      height: 5,
                      decoration: BoxDecoration(color: fill, borderRadius: BorderRadius.circular(3)),
                    ),
                    Positioned(
                      left: width * value.clamp(0.0, 1.0) - 7,
                      child: Container(
                        width: 14,
                        height: 14,
                        decoration: BoxDecoration(color: fill, shape: BoxShape.circle),
                      ),
                    ),
                  ],
                ),
              ),
            ),
          ),
        ),
      ),
    );
  }
}

/// 进度条：已播放、已缓冲、片头片尾标记；Windows 可以点击 / 拖动跳转，悬停显示时间
class SeekBar extends StatefulWidget {
  const SeekBar({
    super.key,
    required this.position,
    required this.duration,
    required this.buffered,
    this.segments = const [],
    this.trickplay,
    this.onSeek,
  });

  final Trickplay? trickplay;
  final Duration position;
  final Duration duration;
  final Duration buffered;
  final List<Segment> segments;

  /// null = 不响应鼠标（电视用 ←→ 快进快退）
  final ValueChanged<Duration>? onSeek;

  @override
  State<SeekBar> createState() => _SeekBarState();
}

class _SeekBarState extends State<SeekBar> {
  double? _hover;
  double? _drag;

  double _fraction(double dx, double width) => (dx / width).clamp(0.0, 1.0);

  Duration _at(double f) => Duration(milliseconds: (widget.duration.inMilliseconds * f).round());

  @override
  Widget build(BuildContext context) {
    final total = widget.duration.inMilliseconds;
    double frac(Duration d) => total <= 0 ? 0 : (d.inMilliseconds / total).clamp(0.0, 1.0);
    final interactive = widget.onSeek != null && total > 0;
    return LayoutBuilder(
      builder: (context, c) {
        final width = c.maxWidth;
        final active = _drag != null || _hover != null;
        final bar = CustomPaint(
          size: Size(width, 44),
          painter: _SeekPainter(
            played: _drag ?? frac(widget.position),
            buffered: frac(widget.buffered),
            marks: [
              for (final s in widget.segments) ...[frac(s.start), frac(s.end)],
            ],
            thick: active,
          ),
        );
        if (!interactive) return bar;
        final hoverAt = _drag ?? _hover;
        final tipWidth = widget.trickplay == null ? 120.0 : _thumbWidth;
        return MouseRegion(
          cursor: SystemMouseCursors.click,
          onHover: (e) => setState(() => _hover = _fraction(e.localPosition.dx, width)),
          onExit: (_) => setState(() => _hover = null),
          child: GestureDetector(
            behavior: HitTestBehavior.opaque,
            onTapUp: (d) => widget.onSeek!(_at(_fraction(d.localPosition.dx, width))),
            onHorizontalDragStart: (d) => setState(() => _drag = _fraction(d.localPosition.dx, width)),
            onHorizontalDragUpdate: (d) => setState(() => _drag = _fraction(d.localPosition.dx, width)),
            onHorizontalDragEnd: (_) {
              final f = _drag;
              setState(() => _drag = null);
              if (f != null) widget.onSeek!(_at(f));
            },
            child: Stack(
              clipBehavior: Clip.none,
              children: [
                bar,
                if (hoverAt != null)
                  Positioned(
                    left: (hoverAt * width - tipWidth / 2).clamp(0.0, max(0.0, width - tipWidth)),
                    bottom: 46,
                    width: tipWidth,
                    child: Column(
                      mainAxisSize: MainAxisSize.min,
                      children: [
                        if (widget.trickplay case final t?) ...[
                          TrickplayThumb(trickplay: t, position: _at(hoverAt), width: _thumbWidth),
                          const SizedBox(height: 6),
                        ],
                        Container(
                          padding: const EdgeInsets.symmetric(horizontal: 12, vertical: 6),
                          decoration: BoxDecoration(
                            color: const Color(0xE614161E),
                            borderRadius: BorderRadius.circular(VRadius.xs),
                          ),
                          child: Text(formatClock(_at(hoverAt)), style: const TextStyle(fontSize: 20)),
                        ),
                      ],
                    ),
                  ),
              ],
            ),
          ),
        );
      },
    );
  }
}

const _thumbWidth = 320.0;

/// 进度条缩略图：显示 [position] 处的画面。新的一张还没解码好时先留着上一张，拖动时不闪
class TrickplayThumb extends StatefulWidget {
  const TrickplayThumb({super.key, required this.trickplay, required this.position, required this.width});

  final Trickplay trickplay;
  final Duration position;
  final double width;

  @override
  State<TrickplayThumb> createState() => _TrickplayThumbState();
}

class _TrickplayThumbState extends State<TrickplayThumb> {
  TrickplayFrame? _frame;
  int _request = 0;

  @override
  void initState() {
    super.initState();
    _load();
  }

  @override
  void didUpdateWidget(TrickplayThumb old) {
    super.didUpdateWidget(old);
    if (old.position != widget.position || old.trickplay != widget.trickplay) _load();
  }

  Future<void> _load() async {
    final id = ++_request;
    final frame = await widget.trickplay.frameAt(widget.position);
    if (frame == null) return;
    // 只用最新一次请求的结果（快速拖动时早发的请求可能晚回来）
    if (!mounted || id != _request) {
      frame.dispose();
      return;
    }
    final old = _frame;
    setState(() => _frame = frame);
    old?.dispose();
  }

  @override
  void dispose() {
    _frame?.dispose();
    _frame = null;
    super.dispose();
  }

  @override
  Widget build(BuildContext context) {
    final height = widget.width / widget.trickplay.aspect;
    return Container(
      width: widget.width,
      height: height,
      clipBehavior: Clip.antiAlias,
      decoration: BoxDecoration(
        color: const Color(0xFF0B0C10),
        borderRadius: BorderRadius.circular(VRadius.xs),
        border: Border.all(color: const Color(0x66FFFFFF), width: 2),
      ),
      child: _frame == null ? null : CustomPaint(painter: _ThumbPainter(_frame!)),
    );
  }
}

class _ThumbPainter extends CustomPainter {
  _ThumbPainter(this.frame);

  final TrickplayFrame frame;

  @override
  void paint(Canvas canvas, Size size) {
    canvas.drawImageRect(frame.image, frame.src, Offset.zero & size, Paint()..filterQuality = FilterQuality.medium);
  }

  @override
  bool shouldRepaint(_ThumbPainter old) => old.frame != frame;
}

class _SeekPainter extends CustomPainter {
  _SeekPainter({required this.played, required this.buffered, required this.marks, required this.thick});

  final double played;
  final double buffered;
  final List<double> marks;
  final bool thick;

  @override
  void paint(Canvas canvas, Size size) {
    final h = thick ? 10.0 : 6.0;
    final y = size.height / 2;
    RRect bar(double from, double to) => RRect.fromRectAndRadius(
      Rect.fromLTRB(from * size.width, y - h / 2, to * size.width, y + h / 2),
      Radius.circular(h / 2),
    );
    canvas.drawRRect(bar(0, 1), Paint()..color = const Color(0x33FFFFFF));
    if (buffered > 0) canvas.drawRRect(bar(0, buffered), Paint()..color = const Color(0x59FFFFFF));
    if (played > 0) canvas.drawRRect(bar(0, played), Paint()..color = Colors.white);
    // 片头片尾的起止位置
    final mark = Paint()..color = const Color(0xFF0B0C10);
    for (final m in marks) {
      if (m <= 0 || m >= 1) continue;
      canvas.drawRect(Rect.fromCenter(center: Offset(m * size.width, y), width: 3, height: h), mark);
    }
    if (thick) canvas.drawCircle(Offset(played * size.width, y), 11, Paint()..color = Colors.white);
  }

  @override
  bool shouldRepaint(_SeekPainter old) =>
      old.played != played || old.buffered != buffered || old.thick != thick || old.marks.length != marks.length;
}

/// 横向滚动的卡片列表：遥控器移动焦点时自动滚到可见；鼠标滚轮横向滚动
class _HorizontalList extends StatefulWidget {
  const _HorizontalList({required this.height, required this.children});

  final double height;
  final List<Widget> children;

  @override
  State<_HorizontalList> createState() => _HorizontalListState();
}

class _HorizontalListState extends State<_HorizontalList> {
  final _controller = ScrollController();

  @override
  void dispose() {
    _controller.dispose();
    super.dispose();
  }

  @override
  Widget build(BuildContext context) {
    return Listener(
      onPointerSignal: (e) {
        if (e is PointerScrollEvent && _controller.hasClients) {
          final p = _controller.position;
          _controller.jumpTo((p.pixels + e.scrollDelta.dy + e.scrollDelta.dx).clamp(0.0, p.maxScrollExtent));
        }
      },
      child: SizedBox(
        height: widget.height,
        child: FocusAutoScroll(
          alignment: 0.5,
          child: SingleChildScrollView(
            controller: _controller,
            scrollDirection: Axis.horizontal,
            clipBehavior: Clip.none,
            child: Row(
              crossAxisAlignment: CrossAxisAlignment.start,
              children: [
                for (var i = 0; i < widget.children.length; i++) ...[
                  if (i > 0) const SizedBox(width: 20),
                  widget.children[i],
                ],
              ],
            ),
          ),
        ),
      ),
    );
  }
}

/// 横向懒加载列表（集列表）：只构建屏幕上和附近的卡片。一季几十上百集全部构建的话，每张卡片一张图，
/// 低配电视打开面板要卡几秒。打开时直接定位到 [initialIndex]（正在看的那一集）
class _LazyHorizontalList extends StatefulWidget {
  const _LazyHorizontalList({
    super.key,
    required this.height,
    required this.itemWidth,
    required this.itemCount,
    required this.itemBuilder,
    this.initialIndex = 0,
  });

  final double height;
  final double itemWidth;
  final int itemCount;
  final Widget Function(BuildContext context, int index) itemBuilder;
  final int initialIndex;

  static const gap = 20.0;

  @override
  State<_LazyHorizontalList> createState() => _LazyHorizontalListState();
}

class _LazyHorizontalListState extends State<_LazyHorizontalList> {
  ScrollController? _controller;

  @override
  void dispose() {
    _controller?.dispose();
    super.dispose();
  }

  @override
  Widget build(BuildContext context) {
    final extent = widget.itemWidth + _LazyHorizontalList.gap;
    return SizedBox(
      height: widget.height,
      child: LayoutBuilder(
        builder: (context, constraints) {
          // 正在看的那一集放在中间（和按方向键移动时的对齐方式一样）
          final controller = _controller ??= ScrollController(
            initialScrollOffset: (widget.initialIndex * extent - (constraints.maxWidth - widget.itemWidth) / 2).clamp(
              0.0,
              (widget.itemCount * extent - _LazyHorizontalList.gap - constraints.maxWidth).clamp(0.0, double.infinity),
            ),
          );
          return Listener(
            onPointerSignal: (e) {
              if (e is PointerScrollEvent && controller.hasClients) {
                final p = controller.position;
                controller.jumpTo((p.pixels + e.scrollDelta.dy + e.scrollDelta.dx).clamp(0.0, p.maxScrollExtent));
              }
            },
            child: FocusAutoScroll(
              alignment: 0.5,
              child: ListView.builder(
                controller: controller,
                scrollDirection: Axis.horizontal,
                clipBehavior: Clip.none,
                itemExtent: extent,
                // 左右各多构建约两张：按方向键时下一张已经在，焦点能移过去
                scrollCacheExtent: ScrollCacheExtent.pixels(extent * 2),
                itemCount: widget.itemCount,
                itemBuilder: (context, i) => Align(
                  alignment: Alignment.topLeft,
                  child: SizedBox(width: widget.itemWidth, child: widget.itemBuilder(context, i)),
                ),
              ),
            ),
          );
        },
      ),
    );
  }
}

/// 「播放资源」面板：所有服务器上的版本，按 4K / 1080P / 其他分组
class SourcesPanel extends ConsumerStatefulWidget {
  const SourcesPanel({
    super.key,
    required this.serverId,
    required this.itemId,
    required this.currentSourceId,
    required this.onPick,
    this.known = const [],
  });

  final String serverId;
  final String itemId;
  final String? currentSourceId;
  final ValueChanged<SourceOption> onPick;

  /// 已经知道的版本（正在播放的这台服务器上的）：查找其他服务器期间先显示它们，不让面板空着等
  final List<SourceOption> known;

  @override
  ConsumerState<SourcesPanel> createState() => _SourcesPanelState();
}

class _SourcesPanelState extends ConsumerState<SourcesPanel> with _PanelEntry {
  String? _group;

  bool _isCurrent(SourceOption o) => o.serverId == widget.serverId && o.source.id == widget.currentSourceId;

  @override
  Widget build(BuildContext context) {
    final async = ref.watch(sourceOptionsProvider((serverId: widget.serverId, itemId: widget.itemId)));
    final options = visibleSourceOptions(ref.read(configProvider), async.value ?? widget.known);
    final groups = [
      for (final g in const ['4K', '1080P', '其他'])
        if (options.any((o) => o.group == g)) g,
    ];
    final current = options.where(_isCurrent).firstOrNull;
    final group = _group ?? current?.group ?? groups.firstOrNull;
    final shown = options.where((o) => o.group == group).toList();
    final servers = ref.watch(configProvider.select((c) => c.servers));
    enterAfterBuild();
    return SizedBox(
      height: 270,
      child: Column(
        crossAxisAlignment: CrossAxisAlignment.start,
        children: [
          Row(
            children: [
              Text('播放资源：', style: VText.label.copyWith(fontWeight: FontWeight.w600)),
              for (final g in groups)
                OsdTextButton(label: g, selected: g == group, onPressed: () => setState(() => _group = g)),
              if (async.isLoading) ...[
                const SizedBox(width: 20),
                Text('正在查找各服务器上的资源…', style: VText.small.copyWith(color: VColors.textTertiary)),
              ],
              if (async.hasError) ...[
                const SizedBox(width: 20),
                Text('查找资源失败', style: VText.small.copyWith(color: VColors.bad)),
              ],
            ],
          ),
          const SizedBox(height: 16),
          _HorizontalList(
            height: 180,
            children: [
              for (final o in shown)
                _SourceCard(
                  option: o,
                  current: _isCurrent(o),
                  focusNode: _isCurrent(o) || (current == null && identical(o, shown.first)) ? entryNode : null,
                  logo: servers.where((s) => s.id == o.serverId).firstOrNull?.type,
                  onPick: () => widget.onPick(o),
                ),
            ],
          ),
        ],
      ),
    );
  }
}

class _SourceCard extends StatelessWidget {
  const _SourceCard({
    required this.option,
    required this.current,
    required this.focusNode,
    required this.logo,
    required this.onPick,
  });

  final SourceOption option;
  final bool current;
  final FocusNode? focusNode;
  final ServerType? logo;
  final VoidCallback onPick;

  @override
  Widget build(BuildContext context) {
    final s = option.source;
    const dim = TextStyle(fontSize: 20, color: Color(0xB3FFFFFF));
    return VFocusable(
      focusNode: focusNode,
      radius: VRadius.md,
      scale: 1.03,
      onActivate: onPick,
      builder: (context, focused) => AnimatedContainer(
        duration: VMotion.focus,
        width: 340,
        height: 160,
        padding: const EdgeInsets.fromLTRB(24, 20, 20, 18),
        decoration: BoxDecoration(
          color: focused ? const Color(0x40FFFFFF) : const Color(0x26FFFFFF),
          borderRadius: BorderRadius.circular(VRadius.md),
          border: Border.all(color: current ? const Color(0x99FFFFFF) : const Color(0x1AFFFFFF), width: 1.5),
        ),
        child: Column(
          crossAxisAlignment: CrossAxisAlignment.start,
          children: [
            Row(
              children: [
                Expanded(
                  child: Align(alignment: Alignment.centerLeft, child: VideoFormatBadges.of(s, height: 30)),
                ),
                Icon(
                  current ? Icons.check_circle_rounded : Icons.radio_button_unchecked_rounded,
                  size: 26,
                  color: current ? const Color(0xFF7BE07B) : const Color(0x66FFFFFF),
                ),
              ],
            ),
            const Spacer(),
            Row(
              children: [
                const Icon(Icons.sd_storage_outlined, size: 20, color: Color(0xB3FFFFFF)),
                const SizedBox(width: 6),
                Text(s.size == null ? '—' : '${(s.size! / 1073741824).toStringAsFixed(2)} GB', style: dim),
                const SizedBox(width: 20),
                const Icon(Icons.speed_rounded, size: 20, color: Color(0xB3FFFFFF)),
                const SizedBox(width: 6),
                Text(s.bitrate == null ? '—' : '${(s.bitrate! / 1000000).toStringAsFixed(2)} Mbps', style: dim),
              ],
            ),
            const SizedBox(height: 10),
            Row(
              children: [
                if (logo != null) ...[
                  SizedBox(width: 22, height: 22, child: ServerTypeLogo(logo!)),
                  const SizedBox(width: 8),
                ],
                Expanded(
                  child: Text(
                    option.serverName,
                    maxLines: 1,
                    overflow: TextOverflow.ellipsis,
                    style: dim.copyWith(color: Colors.white),
                  ),
                ),
              ],
            ),
          ],
        ),
      ),
    );
  }
}

/// 「选集」面板：本季所有集
class EpisodesPanel extends StatefulWidget {
  const EpisodesPanel({super.key, required this.episodes, required this.currentId, required this.onPick});

  final Future<List<MediaItem>> episodes;
  final String currentId;
  final ValueChanged<MediaItem> onPick;

  @override
  State<EpisodesPanel> createState() => _EpisodesPanelState();
}

class _EpisodesPanelState extends State<EpisodesPanel> with _PanelEntry {
  /// 选中的季（null = 正在看的那一季）
  int? _season;

  static String seasonLabel(int n) => n == 0 ? '特别篇' : '第 $n 季';

  @override
  Widget build(BuildContext context) {
    return SizedBox(
      // 标题行有季按钮时比纯文字高
      height: 310,
      child: FutureBuilder<List<MediaItem>>(
        future: widget.episodes,
        builder: (context, snap) {
          final all = snap.data ?? const <MediaItem>[];
          final current = all.where((e) => e.id == widget.currentId).firstOrNull;
          // 季按顺序排，特别篇（第 0 季）放最后
          final seasons = {for (final e in all) e.seasonNumber ?? 1}.toList()
            ..sort((a, b) => a == 0 ? 1 : (b == 0 ? -1 : a.compareTo(b)));
          final season = _season ?? current?.seasonNumber ?? seasons.firstOrNull;
          final eps = [
            for (final e in all)
              if ((e.seasonNumber ?? 1) == season) e,
          ];
          final hasCurrent = eps.any((e) => e.id == widget.currentId);
          enterAfterBuild();
          final loading = !snap.hasError && snap.connectionState != ConnectionState.done;
          // 加载中只显示「选集」，下面先放占位卡片，结果回来后原地淡入（不跳动）
          final status = snap.hasError
              ? '获取集列表失败'
              : loading
              ? '选集'
              : null;
          return Column(
            crossAxisAlignment: CrossAxisAlignment.start,
            children: [
              Row(
                children: [
                  Text(
                    status ??
                        (seasons.length > 1
                            ? '选集 · 共 ${eps.length} 集：'
                            : '选集${season == null ? '' : ' · ${seasonLabel(season)}'} · 共 ${eps.length} 集'),
                    style: VText.label.copyWith(fontWeight: FontWeight.w600),
                  ),
                  // 多季时可以切换季（和「播放资源」的分组按钮一样）
                  if (status == null && seasons.length > 1)
                    for (final n in seasons)
                      OsdTextButton(
                        label: seasonLabel(n),
                        selected: n == season,
                        onPressed: () => setState(() => _season = n),
                      ),
                ],
              ),
              const SizedBox(height: 16),
              AnimatedSwitcher(
                duration: VMotion.duration(context, const Duration(milliseconds: 220)),
                child: loading
                    ? const _EpisodeSkeletonRow(key: ValueKey('episodes-loading'))
                    : eps.isEmpty
                    ? const SizedBox.shrink()
                    : _LazyHorizontalList(
                        key: ValueKey(season),
                        height: 230,
                        itemWidth: _EpisodeCard.width,
                        itemCount: eps.length,
                        initialIndex: hasCurrent ? eps.indexWhere((e) => e.id == widget.currentId) : 0,
                        itemBuilder: (context, i) {
                          final e = eps[i];
                          return _EpisodeCard(
                            episode: e,
                            current: e.id == widget.currentId,
                            focusNode: e.id == widget.currentId || (!hasCurrent && i == 0) ? entryNode : null,
                            onPick: () => widget.onPick(e),
                          );
                        },
                      ),
              ),
            ],
          );
        },
      ),
    );
  }
}

/// 集列表还没返回时的占位：和集卡片一样大小（封面 + 一行标题），一排铺满
class _EpisodeSkeletonRow extends StatelessWidget {
  const _EpisodeSkeletonRow({super.key});

  @override
  Widget build(BuildContext context) {
    final count = (MediaQuery.sizeOf(context).width / (_EpisodeCard.width + _LazyHorizontalList.gap)).ceil();
    return ExcludeFocus(
      child: SkeletonShimmer(
        child: SizedBox(
          height: 230,
          child: OverflowBox(
            alignment: Alignment.topLeft,
            maxWidth: double.infinity,
            child: Row(
              crossAxisAlignment: CrossAxisAlignment.start,
              children: [
                for (var i = 0; i < count; i++) ...[
                  if (i > 0) const SizedBox(width: _LazyHorizontalList.gap),
                  SizedBox(
                    width: _EpisodeCard.width,
                    child: Column(
                      crossAxisAlignment: CrossAxisAlignment.start,
                      children: [
                        Container(
                          height: 180,
                          decoration: BoxDecoration(
                            color: const Color(0x1AFFFFFF),
                            borderRadius: BorderRadius.circular(VRadius.md),
                          ),
                        ),
                        const SizedBox(height: 14),
                        Container(
                          width: 150,
                          height: 18,
                          decoration: BoxDecoration(
                            color: const Color(0x14FFFFFF),
                            borderRadius: BorderRadius.circular(VRadius.xs),
                          ),
                        ),
                      ],
                    ),
                  ),
                ],
              ],
            ),
          ),
        ),
      ),
    );
  }
}

class _EpisodeCard extends StatelessWidget {
  const _EpisodeCard({required this.episode, required this.current, required this.onPick, this.focusNode});

  final MediaItem episode;
  final bool current;
  final FocusNode? focusNode;
  final VoidCallback onPick;

  static const width = 320.0;

  @override
  Widget build(BuildContext context) {
    final e = episode;
    return SizedBox(
      width: width,
      child: Column(
        crossAxisAlignment: CrossAxisAlignment.start,
        children: [
          VFocusable(
            focusNode: focusNode,
            radius: VRadius.md,
            scale: 1.04,
            onActivate: onPick,
            builder: (context, focused) => ClipRRect(
              borderRadius: BorderRadius.circular(VRadius.md),
              child: SizedBox(
                width: width,
                height: 180,
                child: Stack(
                  fit: StackFit.expand,
                  children: [
                    ServerImage(
                      serverId: e.serverId,
                      image: e.thumb ?? e.primary ?? e.backdrop,
                      width: width,
                      fallbackSeed: e.id,
                    ),
                    if (e.progress != null && e.progress! > 0)
                      Positioned(left: 0, right: 0, bottom: 0, child: ProgressLine(e.progress!)),
                    if (current)
                      Positioned(
                        left: 10,
                        top: 10,
                        child: Container(
                          padding: const EdgeInsets.symmetric(horizontal: 10, vertical: 3),
                          decoration: BoxDecoration(
                            color: VColors.accent,
                            borderRadius: BorderRadius.circular(VRadius.xs),
                          ),
                          child: Text('正在播放', style: VText.meta.copyWith(fontWeight: FontWeight.w600)),
                        ),
                      ),
                  ],
                ),
              ),
            ),
          ),
          const SizedBox(height: 10),
          Text(
            [
              if (e.episodeNumber != null) '第 ${e.episodeNumber} 集',
              // 名字本身就是「第 N 集」时不重复
              if (!RegExp(r'^第\s*\d+\s*[集话話]$').hasMatch(e.name.trim())) e.name,
            ].join('  '),
            maxLines: 1,
            overflow: TextOverflow.ellipsis,
            style: VText.label.copyWith(color: current ? Colors.white : const Color(0xCCFFFFFF)),
          ),
        ],
      ),
    );
  }
}

/// 一排按钮：←→ 按位置顺序移到左 / 右相邻的按钮，到两端停住；↑↓ 照常交给方向导航。
class OrderedButtonRow extends StatefulWidget {
  const OrderedButtonRow({super.key, required this.children, this.mainAxisSize = MainAxisSize.max});

  final List<Widget> children;

  /// 放在另一行里时用 min（只占按钮的宽度）
  final MainAxisSize mainAxisSize;

  @override
  State<OrderedButtonRow> createState() => _OrderedButtonRowState();
}

class _OrderedButtonRowState extends State<OrderedButtonRow> {
  final _group = FocusNode(debugLabel: 'osd-row', skipTraversal: true, canRequestFocus: false);

  @override
  void dispose() {
    _group.dispose();
    super.dispose();
  }

  @override
  Widget build(BuildContext context) => Actions(
    actions: <Type, Action<Intent>>{DirectionalFocusIntent: _StepAction(_group)},
    child: Focus(
      focusNode: _group,
      child: Row(mainAxisSize: widget.mainAxisSize, children: widget.children),
    ),
  );
}

class _StepAction extends Action<DirectionalFocusIntent> {
  _StepAction(this.group);

  final FocusNode group;

  /// 接管四个方向。左右在本行里按顺序移动；上下按位置找（和默认的方向导航一样）。
  /// 不能只接管左右、让上下「交给外层」：同一个 Actions 里禁用的动作不会再往外找，↑ 就被吞掉了
  /// （之前按钮行按 ↑ 到不了顶部的弹幕 / 音轨 / 字幕按钮）
  @override
  Object? invoke(DirectionalFocusIntent intent) {
    if (intent.direction == TraversalDirection.up || intent.direction == TraversalDirection.down) {
      FocusManager.instance.primaryFocus?.focusInDirection(intent.direction);
      return null;
    }
    final current = FocusManager.instance.primaryFocus;
    final buttons = group.traversalDescendants.where((n) => n.context != null).toList()
      ..sort((a, b) => a.rect.left.compareTo(b.rect.left));
    final i = current == null ? -1 : buttons.indexOf(current);
    if (i < 0) return null;
    final next = i + (intent.direction == TraversalDirection.right ? 1 : -1);
    if (next >= 0 && next < buttons.length) buttons[next].requestFocus();
    return null;
  }
}

/// 面板打开后把焦点放到「当前」那一项（当前版本 / 正在看的集，没有就第一项）。
/// 不能靠 autofocus：打开面板时刚按下的按钮被换掉，那一刻页面上还有焦点，autofocus 会被跳过，
/// 焦点随后落空，遥控器选不了面板里的东西；集列表是异步加载的，同样要等内容出来再进入。
mixin _PanelEntry<T extends StatefulWidget> on State<T> {
  final entryNode = FocusNode(debugLabel: 'panel-entry');
  bool _entered = false;

  /// 在 build 里调用：这一帧画完后，如果入口卡片已经出现，焦点移过去（只做一次）
  void enterAfterBuild() {
    if (_entered) return;
    WidgetsBinding.instance.addPostFrameCallback((_) {
      if (!mounted || _entered || entryNode.context == null) return;
      _entered = true;
      entryNode.requestFocus();
    });
  }

  @override
  void dispose() {
    entryNode.dispose();
    super.dispose();
  }
}
