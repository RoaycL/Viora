import 'package:flutter/widgets.dart';

import '../../app/theme.dart';
import 'art.dart';

/// 全屏动态背景：背景图交叉淡入 + 左侧与底部压暗（效果图同款）。
Widget _latestTwo(Widget? current, List<Widget> previous) =>
    Stack(alignment: Alignment.center, children: [if (previous.isNotEmpty) previous.last, ?current]);

class PageBackdrop extends StatelessWidget {
  const PageBackdrop({
    super.key,
    required this.art,
    this.image,
    this.imageKey,
    this.imageDecoded = false,
    this.dimLeft = true,
    this.fadeBottomFrom = 0.4,
  });

  final ArtSpec art;

  /// 真实背景图（盖在 [art] 上，加载完成前显示 [art]）；[imageKey] 变化时交叉淡入
  final Widget? image;
  final Object? imageKey;

  /// [image] 已解码、会整张不透明地直接显示：不在它下面再画占位渐变（三层全屏渐变，切换淡入时每帧都要混合，屏幕越大越费）
  final bool imageDecoded;
  final bool dimLeft;

  /// 从屏幕高度的哪个比例开始向底部渐隐到背景色
  final double fadeBottomFrom;

  @override
  Widget build(BuildContext context) {
    // 单独一层：卡片焦点动画、轮播文字变化时不连带重绘整屏背景图（电视 GPU 弱，影响明显）
    return RepaintBoundary(
      child: Stack(
        fit: StackFit.expand,
        children: [
          AnimatedSwitcher(
            duration: VMotion.duration(context, VMotion.backdrop),
            // 切换时只保留「新图 + 上一张」两层。焦点 / 鼠标移得快时默认会叠着三四张全屏大图一起淡出，
            // 既占内存又拖慢 GPU（每层都要整屏混合；电脑全屏 / 最大化时整屏更大，切封面会卡）
            layoutBuilder: _latestTwo,
            child: image == null
                ? ArtView(art, key: ValueKey(art), lightCenter: const Alignment(0.5, -0.4))
                : Stack(
                    key: ValueKey(imageKey ?? art),
                    fit: StackFit.expand,
                    children: [
                      if (!imageDecoded) ArtView(art, lightCenter: const Alignment(0.5, -0.4)),
                      image!,
                    ],
                  ),
          ),
          if (dimLeft)
            const DecoratedBox(
              decoration: BoxDecoration(
                gradient: LinearGradient(
                  // 左侧压暗减轻：背景图延伸到导航栏下方，同时保证 Hero 文字可读
                  stops: [0, 0.32, 0.65, 1],
                  colors: [Color(0x9907080B), Color(0x8007080B), Color(0x1F07080B), Color(0x0007080B)],
                ),
              ),
            ),
          DecoratedBox(
            decoration: BoxDecoration(
              gradient: LinearGradient(
                begin: Alignment.topCenter,
                end: Alignment.bottomCenter,
                stops: [fadeBottomFrom, fadeBottomFrom + 0.26, fadeBottomFrom + 0.42],
                colors: const [Color(0x0007080B), Color(0xD907080B), VColors.background],
              ),
            ),
          ),
        ],
      ),
    );
  }
}

/// 首页最近显示的背景（图片 + 占位渐变）：搜索页垫一张模糊的同款背景，不再是纯黑
final lastHomeBackdrop = ValueNotifier<(ImageProvider?, ArtSpec)?>(null);

/// 模糊背景：取 [lastHomeBackdrop] 缩到很小再放大铺满（等于重度模糊，比实时模糊滤镜省得多，电视也不卡），
/// 再压一层深色保证文字可读。首页还没出过背景时只用占位渐变
class BlurredBackdrop extends StatelessWidget {
  const BlurredBackdrop({super.key, required this.child});

  final Widget child;

  @override
  Widget build(BuildContext context) {
    return Stack(
      fit: StackFit.expand,
      children: [
        RepaintBoundary(
          child: ValueListenableBuilder<(ImageProvider?, ArtSpec)?>(
            valueListenable: lastHomeBackdrop,
            builder: (context, b, _) => Stack(
              fit: StackFit.expand,
              children: [
                ArtView(
                  b?.$2 ?? const ArtSpec(Color(0xFF1A2233), Color(0xFF07080B), Color(0xFF3A4766)),
                  lightCenter: const Alignment(0.5, -0.4),
                ),
                if (b?.$1 case final image?)
                  Image(
                    // 首页的图片已经按屏幕宽度缩放过（ResizeImage）：取里面的原图再缩，两层 ResizeImage 套在一起会解码失败
                    image: ResizeImage(
                      image is ResizeImage ? image.imageProvider : image,
                      width: 48,
                      policy: ResizeImagePolicy.fit,
                    ),
                    fit: BoxFit.cover,
                    filterQuality: FilterQuality.medium,
                    gaplessPlayback: true,
                    errorBuilder: (_, _, _) => const SizedBox.shrink(),
                  ),
                const DecoratedBox(
                  decoration: BoxDecoration(
                    gradient: LinearGradient(
                      begin: Alignment.topCenter,
                      end: Alignment.bottomCenter,
                      colors: [Color(0x9907080B), Color(0xD907080B)],
                    ),
                  ),
                ),
              ],
            ),
          ),
        ),
        child,
      ],
    );
  }
}
