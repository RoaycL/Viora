import 'package:flutter/material.dart';

import 'package:flutter/rendering.dart' show ScrollCacheExtent;
import 'package:flutter_riverpod/flutter_riverpod.dart';

import '../../app/platform_profile.dart';

import '../../ui/widgets/fill_grid.dart';
import '../../ui/widgets/skeleton.dart';

import '../../app/theme.dart';
import '../../data/config/config_store.dart';
import '../../data/index/media_index.dart';
import '../../data/media/media_models.dart';
import '../../data/media/server_registry.dart';
import '../../ui/focus/focus_auto_scroll.dart';
import '../../ui/rows/cards.dart';
import '../../ui/widgets/empty_hint.dart';
import '../browse/media_cards.dart';

/// 所有已登录服务器上收藏的电影 / 剧集，同一部作品合并
final favoritesProvider = Provider<AsyncValue<List<AggregatedTitle>>>((ref) {
  final config = ref.read(configProvider);
  return ref
      .watch(mediaFeedStateProvider(MediaFeedKind.favorites))
      .whenData((snapshot) => groupTitles(snapshot.items.where((it) => itemVisible(config, it)).toList()));
});

/// 最近看过：已看完的电影 / 单集按观看时间倒序，同一部剧只保留最近的一集
final recentlyPlayedProvider = Provider<AsyncValue<List<MediaItem>>>((ref) {
  final config = ref.read(configProvider);
  return ref
      .watch(mediaFeedStateProvider(MediaFeedKind.recentlyPlayed))
      .whenData((snapshot) => dedupeWatched(snapshot.items.where((it) => itemVisible(config, it))));
});

/// 继续观看 / 观看记录去重：单集按"剧名 + 季 + 集"，电影按作品键；保留先出现的（更近的）
List<MediaItem> dedupeWatched(Iterable<MediaItem> items) {
  final seen = <String>{};
  final out = <MediaItem>[];
  for (final it in items) {
    final key = it.kind == MediaKind.episode ? 'ep:${it.seriesName ?? it.seriesId}' : titleKeyOf(it);
    if (seen.add(key)) out.add(it);
  }
  return out;
}

class FavoritesPage extends ConsumerWidget {
  const FavoritesPage({super.key});

  @override
  Widget build(BuildContext context, WidgetRef ref) {
    final async = ref.watch(favoritesProvider);
    final feed = ref.watch(mediaFeedStateProvider(MediaFeedKind.favorites)).value;
    final note = feed?.note ?? '';
    return _CollectionScaffold(
      title: '收藏',
      itemWidth: PosterCard.width,
      subtitle: async.value == null ? '加载中…' : '${async.value!.length} 部作品${note.isEmpty ? '' : ' · $note'}',
      loading: async.value == null,
      empty: async.hasValue && async.value!.isEmpty
          ? ((feed?.failures ?? 0) > 0
                ? (icon: Icons.cloud_off_rounded, title: '暂时无法获取完整收藏', subtitle: '有服务器没有响应，请稍后刷新')
                : (icon: Icons.favorite_border_rounded, title: '还没有收藏', subtitle: '在作品详情页点「收藏」，就会出现在这里'))
          : null,
      itemCount: async.value?.length ?? 0,
      itemBuilder: (context, i) {
        final g = async.value![i];
        return _PosterTile(key: ValueKey('${g.primary.serverId}/${g.primary.id}'), title: g);
      },
    );
  }
}

class HistoryPage extends ConsumerWidget {
  const HistoryPage({super.key});

  @override
  Widget build(BuildContext context, WidgetRef ref) {
    final resume = dedupeWatched(ref.watch(resumeProvider).value ?? const []);
    final played = ref.watch(recentlyPlayedProvider).value ?? const <MediaItem>[];
    final resumeState = ref.watch(mediaFeedStateProvider(MediaFeedKind.resume));
    final playedState = ref.watch(mediaFeedStateProvider(MediaFeedKind.recentlyPlayed));
    final loading = resumeState.isLoading || playedState.isLoading;
    final syncing = loading || (resumeState.value?.refreshing ?? false) || (playedState.value?.refreshing ?? false);
    final names = {for (final s in ref.watch(configProvider).servers) s.id: s.displayName};
    final all = [...resume, ...played];
    return _CollectionScaffold(
      title: '观看记录',
      itemWidth: LandscapeCard.width,
      subtitle: all.isEmpty && loading
          ? '同步中…'
          : '继续观看 ${resume.length} · 最近看过 ${played.length}${syncing ? ' · 同步中' : ''}',
      loading: all.isEmpty && loading,
      empty: all.isEmpty && !loading
          ? (icon: Icons.history_rounded, title: '还没有观看记录', subtitle: '看过的电影和剧集会出现在这里，下次从上次停下的地方接着看')
          : null,
      itemCount: all.length,
      itemBuilder: (context, i) {
        final it = all[i];
        return _LandscapeTile(key: ValueKey('${it.serverId}/${it.id}'), item: it, server: names[it.serverId]);
      },
    );
  }
}

class _CollectionScaffold extends StatelessWidget {
  const _CollectionScaffold({
    required this.title,
    required this.subtitle,
    required this.itemCount,
    required this.itemBuilder,
    required this.itemWidth,
    this.empty,
    this.loading = false,
  });

  /// 还没有数据：显示和卡片同样排布的占位
  final bool loading;

  /// 卡片设计宽度（网格按它铺满整行）
  final double itemWidth;
  final String title;
  final String subtitle;
  final int itemCount;
  final IndexedWidgetBuilder itemBuilder;

  /// 没有内容时的空状态
  final ({IconData icon, String title, String subtitle})? empty;

  @override
  Widget build(BuildContext context) {
    // 懒加载网格：只建屏幕附近的几行（收藏可能有几百部，一次全建会卡住）；电视上多预建一些，方向键往下时下一行已经在
    return FocusAutoScroll(
      child: CustomScrollView(
        scrollCacheExtent: ScrollCacheExtent.pixels(PlatformProfile.isTv ? 800 : 400),
        slivers: [
          SliverPadding(
            padding: EdgeInsets.fromLTRB(VSpace.contentLeft, VSpace.pageTop, VSpace.safeH, 0),
            sliver: SliverToBoxAdapter(
              child: Padding(
                padding: const EdgeInsets.only(bottom: 40),
                child: Row(
                  crossAxisAlignment: CrossAxisAlignment.baseline,
                  textBaseline: TextBaseline.alphabetic,
                  children: [
                    Text(title, style: VText.h1),
                    const SizedBox(width: 20),
                    Text(subtitle, style: VText.caption.copyWith(color: VColors.textTertiary)),
                  ],
                ),
              ),
            ),
          ),
          SliverPadding(
            padding: EdgeInsets.fromLTRB(VSpace.contentLeft, 0, VSpace.safeH, 200),
            sliver: loading
                ? SliverSkeletonGrid(landscape: itemWidth == LandscapeCard.width)
                : empty != null
                ? SliverToBoxAdapter(
                    child: EmptyHint(icon: empty!.icon, title: empty!.title, subtitle: empty!.subtitle, top: 80),
                  )
                : SliverFillGrid(itemWidth: itemWidth, itemCount: itemCount, itemBuilder: itemBuilder),
          ),
        ],
      ),
    );
  }
}

class _PosterTile extends StatefulWidget {
  const _PosterTile({super.key, required this.title});

  final AggregatedTitle title;

  @override
  State<_PosterTile> createState() => _PosterTileState();
}

class _PosterTileState extends State<_PosterTile> {
  final _node = FocusNode(debugLabel: 'favorite');

  @override
  void dispose() {
    _node.dispose();
    super.dispose();
  }

  @override
  Widget build(BuildContext context) =>
      SizedBox(width: PosterCard.width, child: mediaPosterCard(context, widget.title.primary, _node));
}

class _LandscapeTile extends StatefulWidget {
  const _LandscapeTile({super.key, required this.item, this.server});

  final MediaItem item;
  final String? server;

  @override
  State<_LandscapeTile> createState() => _LandscapeTileState();
}

class _LandscapeTileState extends State<_LandscapeTile> {
  final _node = FocusNode(debugLabel: 'history');

  @override
  void dispose() {
    _node.dispose();
    super.dispose();
  }

  @override
  Widget build(BuildContext context) => SizedBox(
    width: LandscapeCard.width,
    child: mediaLandscapeCard(
      context,
      widget.item,
      _node,
      watchedOn: widget.server ?? '未知服务器',
      onMenu: () => openWatchedItem(context, widget.item),
    ),
  );
}
