import 'package:flutter/material.dart';
import 'package:flutter/rendering.dart' show ScrollCacheExtent;
import 'package:flutter_riverpod/flutter_riverpod.dart';

import '../../ui/widgets/skeleton.dart';
import '../../ui/widgets/fill_grid.dart';

import '../../app/platform_profile.dart';
import '../../app/theme.dart';
import '../../data/tmdb/tmdb_client.dart';
import '../../ui/focus/focus_auto_scroll.dart';
import '../../ui/rows/cards.dart';
import '../../ui/widgets/tmdb_image.dart';
import 'tmdb_cards.dart';

/// 人物作品
class TmdbPersonPage extends ConsumerWidget {
  const TmdbPersonPage({super.key, required this.id});

  final int id;

  @override
  Widget build(BuildContext context, WidgetRef ref) {
    final async = ref.watch(tmdbPersonProvider(id));
    final (person, credits) = async.value ?? (null, const <TmdbTitle>[]);
    return _TmdbGrid(
      loading: async.isLoading,
      error: async.hasError ? '加载失败：${async.error}' : null,
      header: person == null
          ? null
          : Row(
              crossAxisAlignment: CrossAxisAlignment.start,
              children: [
                ClipOval(
                  child: SizedBox(
                    width: 160,
                    height: 160,
                    child: TmdbImage(
                      path: person.profilePath,
                      kind: TmdbImageKind.profile,
                      width: 160,
                      fallbackSeed: 'p$id',
                    ),
                  ),
                ),
                const SizedBox(width: 40),
                Expanded(
                  child: Column(
                    crossAxisAlignment: CrossAxisAlignment.start,
                    children: [
                      Text(person.name, style: VText.h1),
                      const SizedBox(height: 8),
                      Text(
                        [?person.role, '${credits.length} 部作品'].join(' · '),
                        style: VText.caption.copyWith(color: VColors.textTertiary),
                      ),
                      if (person.biography?.isNotEmpty == true) ...[
                        const SizedBox(height: 16),
                        Text(
                          person.biography!,
                          maxLines: 3,
                          overflow: TextOverflow.ellipsis,
                          style: VText.body.copyWith(color: VColors.textSecondary),
                        ),
                      ],
                    ],
                  ),
                ),
              ],
            ),
      items: credits,
    );
  }
}

/// 播出平台的热门剧集
class TmdbNetworkPage extends ConsumerWidget {
  const TmdbNetworkPage({super.key, required this.id, required this.name});

  final int id;
  final String name;

  @override
  Widget build(BuildContext context, WidgetRef ref) {
    final async = ref.watch(tmdbNetworkProvider(id));
    final items = async.value ?? const <TmdbTitle>[];
    return _TmdbGrid(
      loading: async.isLoading,
      error: async.hasError ? '加载失败：${async.error}' : null,
      header: Row(
        crossAxisAlignment: CrossAxisAlignment.baseline,
        textBaseline: TextBaseline.alphabetic,
        children: [
          Text(name, style: VText.h1),
          const SizedBox(width: 20),
          Text('热门剧集 · ${items.length} 部', style: VText.caption.copyWith(color: VColors.textTertiary)),
        ],
      ),
      items: items,
    );
  }
}

class _TmdbGrid extends StatefulWidget {
  const _TmdbGrid({required this.items, this.header, this.loading = false, this.error});

  final Widget? header;
  final List<TmdbTitle> items;
  final bool loading;
  final String? error;

  @override
  State<_TmdbGrid> createState() => _TmdbGridState();
}

class _TmdbGridState extends State<_TmdbGrid> {
  /// 进页时自动聚焦第一张只做一次：网格按需构建，往下翻远了第一行会被回收，
  /// 往回翻时它重新建起来，不能再抢走正在移动的焦点
  bool _autofocused = false;

  bool _takeAutofocus() {
    if (_autofocused) return false;
    return _autofocused = true;
  }

  @override
  Widget build(BuildContext context) {
    final items = widget.items;
    final header = widget.header;
    final error = widget.error;
    final loading = widget.loading;
    // 懒加载：只建屏幕附近的几行。高产演员 / 播出平台动辄一两百部，原来一次全建，
    // 进页那一帧要同时建几百张卡片、去下载海报和补中文标题，转场淡入会卡一下
    return Material(
      color: VColors.background,
      child: FocusAutoScroll(
        child: CustomScrollView(
          scrollCacheExtent: ScrollCacheExtent.pixels(PlatformProfile.isTv ? 800 : 600),
          slivers: [
            SliverPadding(
              padding: EdgeInsets.fromLTRB(VSpace.safeH, 110, VSpace.safeH, 40),
              sliver: SliverToBoxAdapter(child: header ?? const SizedBox.shrink()),
            ),
            SliverPadding(
              padding: EdgeInsets.fromLTRB(VSpace.safeH, 0, VSpace.safeH, 200),
              sliver: error != null
                  ? SliverToBoxAdapter(
                      child: Text(error, style: VText.label.copyWith(color: VColors.bad)),
                    )
                  : loading && items.isEmpty
                  ? const SliverSkeletonGrid(count: 12)
                  : SliverFillGrid(
                      itemWidth: PosterCard.width,
                      itemCount: items.length,
                      itemBuilder: (context, i) => _GridTile(
                        key: ValueKey(items[i].key),
                        title: items[i],
                        takeAutofocus: i == 0 ? _takeAutofocus : null,
                      ),
                    ),
            ),
          ],
        ),
      ),
    );
  }
}

class _GridTile extends StatefulWidget {
  const _GridTile({super.key, required this.title, this.takeAutofocus});

  final TmdbTitle title;

  /// 第一张卡片：问页面要不要自动聚焦（每页只给一次）
  final bool Function()? takeAutofocus;

  @override
  State<_GridTile> createState() => _GridTileState();
}

class _GridTileState extends State<_GridTile> {
  final _node = FocusNode(debugLabel: 'tmdb-grid');

  @override
  void initState() {
    super.initState();
    if (widget.takeAutofocus?.call() ?? false) {
      WidgetsBinding.instance.addPostFrameCallback((_) => _node.requestFocus());
    }
  }

  @override
  void dispose() {
    _node.dispose();
    super.dispose();
  }

  @override
  Widget build(BuildContext context) => SizedBox(
    width: PosterCard.width,
    child: TmdbPosterCard(title: widget.title, node: _node),
  );
}
