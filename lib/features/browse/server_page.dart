import 'package:flutter/material.dart';
import 'package:flutter/rendering.dart' show ScrollCacheExtent;
import 'package:flutter_riverpod/flutter_riverpod.dart';
import 'package:go_router/go_router.dart';

import '../../app/theme.dart';
import '../../core/net/error_text.dart';
import '../../data/config/config_store.dart';
import '../../data/media/media_models.dart';
import '../../data/media/server_registry.dart';
import '../../ui/focus/focusable.dart';
import '../../ui/focus/row_focus.dart';
import '../../ui/rows/cards.dart';
import '../../ui/widgets/skeleton.dart';
import '../../ui/rows/focus_row.dart';
import '../../ui/widgets/buttons.dart';
import '../../ui/widgets/image_sizing.dart';
import '../../ui/widgets/server_image.dart';
import 'media_cards.dart';
import '../../ui/focus/input_mode.dart';

final _serverResumeProvider = FutureProvider.family<List<MediaItem>, String>((ref, serverId) async {
  final client = ref.watch(serverClientProvider(serverId));
  return client == null ? const [] : client.resume(limit: 16);
});

/// 单台服务器的首页：继续观看、媒体库、各媒体库最新。
class ServerPage extends ConsumerWidget {
  const ServerPage({super.key, required this.serverId});

  final String serverId;

  @override
  Widget build(BuildContext context, WidgetRef ref) {
    final server = ref.watch(configProvider.select((c) => c.server(serverId)));
    if (server == null) return const Center(child: Text('服务器不存在', style: VText.h2));
    final libraries = ref.watch(librariesProvider(serverId));
    final resume = ref.watch(_serverResumeProvider(serverId)).value ?? const <MediaItem>[];

    final header = Padding(
      padding: EdgeInsets.only(left: VSpace.contentLeft, bottom: 24),
      child: Row(
        crossAxisAlignment: CrossAxisAlignment.baseline,
        textBaseline: TextBaseline.alphabetic,
        children: [
          Text(server.name, style: VText.h1),
          const SizedBox(width: 20),
          Text(server.type.label, style: VText.caption.copyWith(color: VColors.textTertiary)),
        ],
      ),
    );
    // 各媒体库的「最新」行按需挂载：库多（十几个）时原来进页就同时发十几个请求、解码上百张海报，
    // 现在只建屏幕附近的几行，往下翻再建
    return RowFocusScope(
      child: CustomScrollView(
        scrollCacheExtent: const ScrollCacheExtent.pixels(1200),
        slivers: [
          SliverPadding(
            padding: EdgeInsets.only(top: VSpace.pageTop),
            sliver: SliverToBoxAdapter(child: header),
          ),
          ...switch (libraries) {
            AsyncError(:final error) => [
              SliverToBoxAdapter(
                child: _ErrorBox(message: errorText(error), onRetry: () => ref.invalidate(librariesProvider(serverId))),
              ),
            ],
            AsyncData(value: final libs) => [
              SliverToBoxAdapter(
                child: Column(
                  crossAxisAlignment: CrossAxisAlignment.start,
                  children: [
                    const RowAutoFocus(),
                    if (resume.isNotEmpty)
                      FocusRow(
                        rowIndex: 0,
                        title: '继续观看',
                        itemCount: resume.length,
                        itemExtent: LandscapeCard.width,
                        height: LandscapeCard.height,
                        itemBuilder: (context, i, node) => mediaLandscapeCard(
                          context,
                          resume[i],
                          node,
                          onMenu: () => openWatchedItem(context, resume[i]),
                        ),
                      ),
                    FocusRow(
                      rowIndex: 1,
                      title: '媒体库',
                      itemCount: libs.length,
                      itemExtent: 400,
                      height: 225,
                      itemBuilder: (context, i, node) => _LibraryCard(serverId: serverId, library: libs[i], node: node),
                    ),
                  ],
                ),
              ),
              SliverList.builder(
                itemCount: libs.length,
                itemBuilder: (context, i) => _LatestRow(rowIndex: 2 + i, serverId: serverId, library: libs[i]),
              ),
            ],
            // 加载中：和真实内容同样排布的占位（媒体库卡片一行 + 最近添加一行）
            _ => const [
              SliverToBoxAdapter(
                child: Column(
                  crossAxisAlignment: CrossAxisAlignment.start,
                  children: [
                    SkeletonRow(title: '媒体库', itemWidth: 400, imageHeight: 225),
                    SkeletonRow(title: '最近添加'),
                  ],
                ),
              ),
            ],
          },
          const SliverToBoxAdapter(child: SizedBox(height: 400)),
        ],
      ),
    );
  }
}

class _LibraryCard extends StatelessWidget {
  const _LibraryCard({required this.serverId, required this.library, required this.node});

  final String serverId;
  final Library library;
  final FocusNode node;

  @override
  Widget build(BuildContext context) {
    return VFocusable(
      focusNode: node,
      onActivate: () =>
          context.go('/library/server/$serverId/lib/${library.id}?name=${Uri.encodeComponent(library.name)}'),
      builder: (context, focused) => ClipRRect(
        borderRadius: BorderRadius.circular(VRadius.card),
        child: SizedBox(
          width: 400,
          height: 225,
          child: Stack(
            fit: StackFit.expand,
            children: [
              ServerImage(serverId: serverId, image: library.image, width: 400, fallbackSeed: library.id),
              const DecoratedBox(
                decoration: BoxDecoration(
                  gradient: LinearGradient(
                    begin: Alignment.topCenter,
                    end: Alignment.bottomCenter,
                    colors: [Color(0x00000000), Color(0xB3000000)],
                  ),
                ),
              ),
              // 服务器生成的媒体库封面通常已带名称，只在没有封面时显示文字
              if (library.image == null)
                Positioned(
                  left: 20,
                  bottom: 16,
                  child: Text(library.name, style: const TextStyle(fontSize: 28, fontWeight: FontWeight.w800)),
                ),
            ],
          ),
        ),
      ),
    );
  }
}

class _LatestRow extends ConsumerWidget {
  const _LatestRow({required this.rowIndex, required this.serverId, required this.library});

  final int rowIndex;
  final String serverId;
  final Library library;

  @override
  Widget build(BuildContext context, WidgetRef ref) {
    final items = ref.watch(latestProvider((serverId: serverId, libraryId: library.id))).value;
    if (items == null || items.isEmpty) return const SizedBox.shrink();
    return FocusRow(
      rowIndex: rowIndex,
      title: '最新 · ${library.name}',
      itemCount: items.length,
      itemExtent: PosterCard.width,
      height: PosterCard.height,
      itemBuilder: (context, i, node) => mediaPosterCard(context, items[i], node),
    );
  }
}

class _ErrorBox extends StatelessWidget {
  const _ErrorBox({required this.message, required this.onRetry});

  final String message;
  final VoidCallback onRetry;

  @override
  Widget build(BuildContext context) {
    return Padding(
      padding: EdgeInsets.only(left: VSpace.contentLeft, top: 20),
      child: Column(
        crossAxisAlignment: CrossAxisAlignment.start,
        children: [
          Text(message, style: VText.label.copyWith(color: VColors.bad)),
          const SizedBox(height: 24),
          PillButton(autofocus: true, icon: Icons.refresh_rounded, label: '重试', onPressed: onRetry),
        ],
      ),
    );
  }
}

/// 某个媒体库的全部内容（海报网格，滚动到底自动加载下一页）。
class LibraryGridPage extends ConsumerStatefulWidget {
  const LibraryGridPage({super.key, required this.serverId, required this.libraryId, required this.title});

  final String serverId;
  final String libraryId;
  final String title;

  @override
  ConsumerState<LibraryGridPage> createState() => _LibraryGridPageState();
}

class _LibraryGridPageState extends ConsumerState<LibraryGridPage> {
  static const _pageSize = 60;
  final _items = <MediaItem>[];

  /// 服务器上的分页位置：儿童模式在本地过滤掉的条目也算（Plex 没有服务器端分级过滤），不能用 _items.length
  int _offset = 0;
  int _total = -1;
  bool _loading = false;
  bool _loadScheduled = false;

  /// 进页时自动聚焦第一张只做一次：网格按需构建，往下翻远了第一行会被回收，
  /// 往回翻时它重新建起来，不能再抢走正在移动的焦点
  bool _autofocused = false;

  bool _takeAutofocus() {
    if (_autofocused) return false;
    return _autofocused = true;
  }

  String? _error;
  String _sort = 'DateCreated,SortName';

  @override
  void initState() {
    super.initState();
    _loadMore();
  }

  Future<void> _loadMore() async {
    if (_loading || (_total >= 0 && _offset >= _total)) return;
    // 只是防重入的锁，界面不看它：不为它刷新整个网格
    _loading = true;
    final sort = _sort;
    try {
      final client = ref.read(serverClientProvider(widget.serverId));
      if (client == null) throw StateError('服务器不存在');
      final added = <MediaItem>[];
      var offset = _offset;
      PagedItems page;
      // 一整页都被儿童模式过滤掉时接着取下一页，不然网格一直显示占位
      do {
        page = await client.items(
          parentId: widget.libraryId,
          start: offset,
          limit: _pageSize,
          sortBy: sort,
          sortOrder: sort.startsWith('SortName') ? 'Ascending' : 'Descending',
        );
        offset += page.receivedCount;
        added.addAll(page.items);
      } while (added.isEmpty && page.receivedCount > 0 && offset < page.total);
      if (!mounted || sort != _sort) return;
      setState(() {
        _items.addAll(added);
        _offset = offset;
        // 服务器提前没有更多条目：按已取到的位置结束
        _total = page.receivedCount == 0 ? offset : page.total;
        _error = null;
      });
    } catch (e) {
      if (mounted && sort == _sort) setState(() => _error = e.toString());
    } finally {
      _loading = false;
      if (mounted) {
        // 加载期间换了排序：_setSort 那次 _loadMore 因为正在加载直接返回了，这里按新排序重新取
        if (sort != _sort) _loadMore();
      }
    }
  }

  void _setSort(String sort) {
    if (sort == _sort) return;
    setState(() {
      _sort = sort;
      _items.clear();
      _offset = 0;
      _total = -1;
    });
    _loadMore();
  }

  @override
  Widget build(BuildContext context) {
    // 按画布宽度算列数（Windows 画布更宽，列数更多），卡片等比放大铺满每一格
    final columns =
        ((MediaQuery.sizeOf(context).width - VSpace.contentLeft - VSpace.safeH + 24) / (PosterCard.width + 24))
            .floor()
            .clamp(3, 12);
    // 每格实际宽度相对设计尺寸的比例：手机三列时卡片缩小显示，图片按缩小后的大小取（见 scaleImageDensity）
    final cell = (MediaQuery.sizeOf(context).width - VSpace.contentLeft - VSpace.safeH - 24 * (columns - 1)) / columns;
    final cellScale = cell / PosterCard.width;
    return CustomScrollView(
      scrollCacheExtent: const ScrollCacheExtent.pixels(1400),
      slivers: [
        SliverPadding(
          padding: EdgeInsets.fromLTRB(VSpace.contentLeft, VSpace.pageTop, VSpace.safeH, 24),
          sliver: SliverToBoxAdapter(
            child: Row(
              crossAxisAlignment: CrossAxisAlignment.center,
              children: [
                Flexible(
                  child: Text(widget.title, style: VText.h1, overflow: TextOverflow.ellipsis),
                ),
                const SizedBox(width: 20),
                if (_total >= 0) Text('$_total 部', style: VText.caption.copyWith(color: VColors.textTertiary)),
                const Spacer(),
                for (final (key, label) in const [
                  ('DateCreated,SortName', '最近添加'),
                  ('SortName', '名称'),
                  ('PremiereDate,SortName', '上映时间'),
                  ('CommunityRating,SortName', '评分'),
                ]) ...[
                  _SortChip(label: label, selected: _sort == key, onTap: () => _setSort(key)),
                  const SizedBox(width: 12),
                ],
              ],
            ),
          ),
        ),
        if (_error != null && _items.isEmpty)
          SliverToBoxAdapter(
            child: _ErrorBox(message: _error!, onRetry: _loadMore),
          ),
        SliverPadding(
          padding: EdgeInsets.fromLTRB(VSpace.contentLeft, 12, VSpace.safeH, 200),
          sliver: SliverGrid.builder(
            gridDelegate: SliverGridDelegateWithFixedCrossAxisCount(
              crossAxisCount: columns,
              mainAxisSpacing: 32,
              crossAxisSpacing: 24,
              childAspectRatio: PosterCard.width / PosterCard.height,
            ),
            // 第一页还没回来：同样网格的占位
            itemCount: _items.isEmpty && _error == null && _total != 0 ? columns * 3 : _items.length,
            itemBuilder: (context, i) {
              if (_items.isEmpty) {
                return const FittedBox(
                  fit: BoxFit.fitWidth,
                  alignment: Alignment.topLeft,
                  child: SkeletonShimmer(child: SkeletonCard()),
                );
              }
              // 快到底了取下一页：最后两行每张卡片都会走到这里，一帧只排一次
              if (i >= _items.length - columns * 2 && !_loadScheduled) {
                _loadScheduled = true;
                WidgetsBinding.instance.addPostFrameCallback((_) {
                  _loadScheduled = false;
                  if (mounted) _loadMore();
                });
              }
              return FittedBox(
                fit: BoxFit.fitWidth,
                alignment: Alignment.topLeft,
                child: scaleImageDensity(
                  context,
                  cellScale,
                  _GridPoster(item: _items[i], takeAutofocus: i == 0 ? _takeAutofocus : null),
                ),
              );
            },
          ),
        ),
      ],
    );
  }
}

class _GridPoster extends StatefulWidget {
  const _GridPoster({required this.item, this.takeAutofocus});

  final MediaItem item;

  /// 第一张海报：问页面要不要自动聚焦（每页只给一次）
  final bool Function()? takeAutofocus;

  @override
  State<_GridPoster> createState() => _GridPosterState();
}

class _GridPosterState extends State<_GridPoster> {
  final _node = FocusNode(debugLabel: 'grid');

  @override
  void initState() {
    super.initState();
    _node.addListener(() {
      if (_node.hasPrimaryFocus && InputMode.shouldAutoScroll) {
        Scrollable.ensureVisible(context, alignment: 0.4, duration: VMotion.scroll, curve: Curves.easeOutCubic);
      }
    });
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
  // 外层网格已经按格子缩放（FittedBox），这里不再套第二层
  Widget build(BuildContext context) =>
      SizedBox(width: PosterCard.width, height: PosterCard.height, child: mediaPosterCard(context, widget.item, _node));
}

class _SortChip extends StatelessWidget {
  const _SortChip({required this.label, required this.selected, required this.onTap});

  final String label;
  final bool selected;
  final VoidCallback onTap;

  @override
  Widget build(BuildContext context) {
    return VFocusable(
      radius: 999,
      scale: 1.05,
      showRing: false,
      onActivate: onTap,
      builder: (context, focused) => AnimatedContainer(
        duration: VMotion.focus,
        height: 52,
        padding: const EdgeInsets.symmetric(horizontal: 22),
        alignment: Alignment.center,
        decoration: BoxDecoration(
          color: focused ? Colors.white : (selected ? const Color(0x33FFFFFF) : const Color(0x0DFFFFFF)),
          borderRadius: BorderRadius.circular(999),
        ),
        child: Text(
          label,
          style: VText.caption.copyWith(
            color: focused ? const Color(0xFF0B0C10) : Colors.white,
            fontWeight: selected ? FontWeight.w700 : FontWeight.w400,
          ),
        ),
      ),
    );
  }
}
