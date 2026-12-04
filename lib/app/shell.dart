import 'dart:async';

import 'package:flutter/material.dart';
import 'package:go_router/go_router.dart';

import '../ui/focus/shell_focus.dart';
import '../features/home/home_page.dart';
import '../features/mine/mine_page.dart';
import '../ui/nav/phone_nav_bar.dart';
import '../ui/nav/side_nav_rail.dart';
import '../ui/nav/top_right_bar.dart';
import '../ui/nav/top_tab_bar.dart';
import 'platform_profile.dart';
import 'theme.dart';

/// 应用壳：导航 + 内容区，两者是独立的焦点区域。
/// - Windows：左侧导航栏，内容最左侧按 ← 进入，按 → 回到内容。
/// - 电视：顶部标签栏（[TopTabBar]），内容第一行按 ↑ 进入，按 ↓ 回到内容；页面往下翻时标签栏滑出屏幕。
/// - 手机：底部导航栏（[PhoneNavBar]），点按切换；右上角搜索按钮。内容避开状态栏、导航栏和横屏时的刘海
class AppShell extends StatefulWidget {
  const AppShell({super.key, required this.location, required this.child});

  final String location;
  final Widget child;

  @override
  State<AppShell> createState() => _AppShellState();
}

class _AppShellState extends State<AppShell> {
  final _railScope = FocusScopeNode(debugLabel: 'rail');
  final _contentScope = FocusScopeNode(debugLabel: 'content');

  /// 手机首页左上角头像按钮
  final _mineNode = FocusNode(debugLabel: 'mine');
  final _railNodes = <String, FocusNode>{
    for (final item in NavItem.values) item.path: FocusNode(debugLabel: 'nav:${item.path}'),
  };

  /// 电视用顶部标签栏
  final bool _topBar = PlatformProfile.isTv;

  /// 手机用底部导航栏
  final bool _phone = PlatformProfile.isPhone;

  /// 首页常驻：第一次打开后一直留在内容区底下，切到其他标签时只是隐藏（不画、不响应、动画暂停），
  /// 切回来直接显示，不用整页重建（原来每次切回首页都要重新构建上千个控件、重新取各行数据和海报）。
  /// 路由 `/` 本身只是一个空页面（[HomeRouteSlot]）
  final _homeScope = FocusScopeNode(debugLabel: 'home-keep');
  bool _homeBuilt = false;

  /// 首页的滚动位置在顶部附近（切回首页时电视标签栏按它显示 / 隐藏）
  bool _homeAtTop = true;

  /// 电视：首页隐藏太久就释放（盒子内存小，常驻的首页连同几十张海报一直占着内存）
  Timer? _homeDrop;
  static const _tvHomeKeep = Duration(minutes: 2);

  bool get _onHome => widget.location == '/';

  /// 整个外壳被详情页、播放页等全屏页面盖住（首页虽然还是当前标签，但看不见）
  bool _covered = false;

  void _syncHome() {
    if (_onHome && !_covered) {
      _homeDrop?.cancel();
      _homeDrop = null;
      _homeBuilt = true;
    } else if (_homeBuilt && PlatformProfile.isTv) {
      _homeDrop ??= Timer(_tvHomeKeep, () {
        _homeDrop = null;
        if (mounted && (!_onHome || _covered)) setState(() => _homeBuilt = false);
      });
    }
  }

  /// 内容区滚动在顶部附近（电视标签栏据此显示 / 隐藏）
  bool _atTop = true;
  bool _barFocused = false;

  /// 电视：焦点停在标签上一会儿就切到那个页面（不用按 OK）；快速划过的标签不切，免得每个页面都去请求服务器
  static const tabSwitchDelay = Duration(milliseconds: 280);
  Timer? _tabTimer;

  /// 正在用标签栏浏览页面：新页面的自动聚焦（首页的播放按钮、资源库第一台服务器……）不能把焦点从标签栏拿走，
  /// 按 ↓ / OK 进入内容时结束
  NavItem? _browsing;

  @override
  void initState() {
    super.initState();
    ShellController.instance._attach(this);
    _syncHome();
    _railScope.addListener(_onBarFocus);
    FocusManager.instance.addListener(_onFocusChange);
    if (_topBar) {
      for (final item in NavItem.values) {
        final node = _railNodes[item.path]!;
        node.addListener(() {
          if (node.hasPrimaryFocus) _onTabFocus(item);
        });
      }
    }
  }

  /// 搜索不跟着焦点切换：搜索页打开时焦点进输入框，电视上可能弹出输入法，仍然按 OK 进入
  void _onTabFocus(NavItem item) {
    _tabTimer?.cancel();
    if (item == NavItem.search) return;
    _tabTimer = Timer(tabSwitchDelay, () {
      if (!mounted || !_railNodes[item.path]!.hasPrimaryFocus) return;
      _browsing = item;
      // 手机：在「我的」等子页面点底栏的首页也要回到首页（这些页面算在首页下面，_active 也是首页）
      if (item != _active || (_phone && widget.location != item.path)) context.go(item.path);
    });
  }

  /// 焦点落在内容区的空容器上（页面路由打开时会把焦点拿到自己的 FocusScope 上；页面还在加载、
  /// 没有可聚焦的控件时就停在那里，方向键没有反应）：把焦点还给当前导航项，可以继续切换
  void _onFocusChange() {
    final primary = FocusManager.instance.primaryFocus;
    final inContent = primary != null && (primary == _contentScope || primary.ancestors.contains(_contentScope));
    final browsing = _browsing;
    if (browsing != null) {
      if (inContent) {
        // 用标签栏浏览时新页面自己抢走了焦点：还给标签
        scheduleMicrotask(() {
          if (mounted && _browsing == browsing) _railNodes[browsing.path]?.requestFocus();
        });
        return;
      }
      // 焦点去了标签栏、内容区以外的地方（弹窗、详情页……）：不再拦
      if (primary == null || !primary.ancestors.contains(_railScope)) _browsing = null;
    }
    if (primary is! FocusScopeNode || !inContent) return;
    if (_hasFocusableContent) return;
    scheduleMicrotask(() {
      if (!mounted || FocusManager.instance.primaryFocus != primary || _hasFocusableContent) return;
      // 焦点留在来的地方：从导航切过来的一级页面（收藏、观看记录……）还给导航；
      // 在内容里按 OK 进来的子页面（某台服务器、某个媒体库）留在页面里，内容到了由页面自己聚焦第一项
      // （↑ / ← 仍能回到导航）。不然加载时焦点先跳到导航、加载完又跳回内容
      if (!_onTabRoot) return;
      _railNodes[_active.path]?.requestFocus();
    });
  }

  bool get _onTabRoot =>
      NavItem.values.any((i) => i.path == widget.location) &&
      // 手机：收藏、下载是从「我的」进去的子页面
      !(_phone && PhoneNavBar.minePaths.contains(widget.location));

  void _onBarFocus() {
    if (_topBar && _barFocused != _railScope.hasFocus) setState(() => _barFocused = _railScope.hasFocus);
  }

  @override
  void didChangeDependencies() {
    super.didChangeDependencies();
    // 电视：从首页进详情、再去播放，首页一直在底下占着内存；盖住太久也和切到别的标签一样释放，回来时重建
    final covered = ModalRoute.isCurrentOf(context) == false;
    if (covered == _covered) return;
    _covered = covered;
    _syncHome();
  }

  @override
  void didUpdateWidget(AppShell oldWidget) {
    super.didUpdateWidget(oldWidget);
    if (oldWidget.location == widget.location) return;
    _syncHome();
    // 换页面后新页面从顶部开始；常驻的首页回到它离开时的位置
    _atTop = _onHome ? _homeAtTop : true;
  }

  bool _onScroll(ScrollNotification n) {
    if (!_topBar || n.depth != 0 || n.metrics.axis != Axis.vertical) return false;
    final atTop = n.metrics.pixels <= 40;
    if (atTop != _atTop) setState(() => _atTop = atTop);
    return false;
  }

  bool _onHomeScroll(ScrollNotification n) {
    if (n.depth == 0 && n.metrics.axis == Axis.vertical) _homeAtTop = n.metrics.pixels <= 40;
    return _onHome ? _onScroll(n) : false;
  }

  /// 内容区：当前路由，常驻的首页盖在上面（在首页时路由只是个空页面，但导航器仍会接住点击；
  /// 在其他页面时首页隐藏，不画、不接点击）
  Widget _content() => Stack(
    fit: StackFit.expand,
    children: [
      NotificationListener<ScrollNotification>(onNotification: _onScroll, child: widget.child),
      if (_homeBuilt)
        NotificationListener<ScrollNotification>(
          onNotification: _onHomeScroll,
          child: Offstage(
            offstage: !_onHome,
            child: TickerMode(
              enabled: _onHome,
              child: ExcludeFocus(
                excluding: !_onHome,
                child: FocusScope(node: _homeScope, child: const HomePage()),
              ),
            ),
          ),
        ),
    ],
  );

  /// 首页路由的空页面拿到焦点（路由切换时导航器会聚焦新页面）：转给常驻的首页
  void _forwardToHome() {
    // 正在用标签栏浏览：焦点留在标签上（由 _onFocusChange 还回去）
    if (!_onHome || !_homeBuilt || _browsing != null) return;
    if (_hasFocusableContent) focusContent();
  }

  @override
  void dispose() {
    ShellController.instance._detach(this);
    _tabTimer?.cancel();
    _homeDrop?.cancel();
    _homeScope.dispose();
    _railScope.removeListener(_onBarFocus);
    FocusManager.instance.removeListener(_onFocusChange);
    _railScope.dispose();
    _contentScope.dispose();
    _mineNode.dispose();
    for (final node in _railNodes.values) {
      node.dispose();
    }
    super.dispose();
  }

  NavItem get _active => NavItem.forLocation(widget.location);

  void focusRail() => _railNodes[_active.path]!.requestFocus();

  /// 回到内容区上次的焦点；页面还没有可聚焦的内容（加载中、空列表）时不动，焦点留在导航上，
  /// 可以继续切换（不然焦点落在页面的空容器上，方向键回不到导航，要等加载完才能动）
  void focusContent() {
    // 上次的焦点（通常是页面的 FocusScope，由它恢复具体控件；首页的卡片被回收时由首页按作品找回）。
    // 在首页：首页常驻在路由外面，回到它自己的焦点范围
    final last = _onHome && _homeBuilt ? _homeScope : _contentScope.focusedChild;
    if (!_hasFocusableContent) return;
    _browsing = null;
    _tabTimer?.cancel();
    if (last is FocusScopeNode && last.context != null && last.focusedChild == null) {
      // 页面还没有聚焦过任何控件（加载完之前焦点一直在导航上）：进入它的第一个控件
      last.requestFocus();
      last.nextFocus();
    } else if (last != null && last.context != null) {
      last.requestFocus();
    } else {
      _contentScope.requestFocus();
      _contentScope.nextFocus();
    }
  }

  /// 只看当前页面：切换后同一帧里上一个页面还在树上（转场完成后才移除）
  bool get _hasFocusableContent => _contentScope.traversalDescendants.any((n) {
    final context = n.context;
    return n is! FocusScopeNode && context != null && (ModalRoute.of(context)?.isCurrent ?? true);
  });

  void _select(NavItem item) {
    _browsing = null;
    _tabTimer?.cancel();
    // 手机：在「我的」等子页面点底栏的首页也要回到首页（这些页面算在首页下面，_active 也是首页）
    if (item != _active || (_phone && widget.location != item.path)) context.go(item.path);
    // 选中后进入内容区；新页面的 autofocus 会接管焦点。
    // 新页面还没有可聚焦的内容（收藏、观看记录加载中）：焦点回到刚选的导航项，可以继续切换，
    // 页面在后台加载，加载完按 ↓ / → 进入（新页面打开时路由会把焦点拿到它的空容器上）
    WidgetsBinding.instance.addPostFrameCallback((_) {
      if (!mounted) return;
      if (_hasFocusableContent) {
        focusContent();
      } else {
        _railNodes[item.path]?.requestFocus();
      }
    });
  }

  /// 手机：右上角搜索按钮只在首页显示（其他页面右上角有自己的按钮；底部导航栏放不下第七项）
  static const _phoneSearchOn = {NavItem.home};

  Widget _buildPhone(BuildContext context) {
    final mq = MediaQuery.of(context);
    // 子页面：标题下移一行，给左上角的返回按钮让位
    VSpace.phoneTopInset = mq.padding.top + (_onTabRoot ? 0 : VSpace.phoneBackRow);
    final content = Actions(
      actions: <Type, Action<Intent>>{
        DirectionalFocusIntent: EdgeAwareDirectionalAction((direction) {
          if (direction == TraversalDirection.down) focusRail();
          return true;
        }),
      },
      child: FocusScope(
        node: _contentScope,
        // 底部由导航栏占着：页面看到的底部安全区为 0；横屏时左右避开刘海
        child: MediaQuery.removePadding(
          context: context,
          removeBottom: true,
          removeLeft: true,
          removeRight: true,
          child: Padding(
            padding: EdgeInsets.only(left: mq.padding.left, right: mq.padding.right),
            child: _content(),
          ),
        ),
      ),
    );
    final showSearch = _onTabRoot && _phoneSearchOn.contains(_active);
    // 输入法弹出时：内容区缩到键盘上面（输入框能滚到看得见的地方），底部导航栏先收起来
    final keyboard = mq.viewInsets.bottom;
    return ShellFocus(
      focusRail: focusRail,
      focusContent: focusContent,
      bottomBar: true,
      child: ColoredBox(
        color: VColors.background,
        child: Column(
          children: [
            Expanded(
              child: Stack(
                children: [
                  Positioned.fill(
                    child: MediaQuery.removeViewInsets(context: context, removeBottom: true, child: content),
                  ),
                  // 首页左上角：头像，点进「我的」
                  if (showSearch)
                    Positioned(
                      left: VSpace.safeH + mq.padding.left,
                      top: VSpace.pageTop - 10,
                      child: PhoneMineButton(node: _mineNode),
                    ),
                  if (showSearch)
                    Positioned(
                      right: VSpace.safeH + mq.padding.right,
                      top: VSpace.pageTop - 10,
                      child: PhoneSearchButton(
                        node: _railNodes[NavItem.search.path]!,
                        active: false,
                        onSelect: _select,
                      ),
                    ),
                ],
              ),
            ),
            if (keyboard > 0)
              SizedBox(height: keyboard)
            else
              Actions(
                actions: <Type, Action<Intent>>{
                  DirectionalFocusIntent: EdgeAwareDirectionalAction((direction) {
                    if (direction == TraversalDirection.up) focusContent();
                    return true;
                  }),
                },
                child: FocusScope(
                  node: _railScope,
                  child: PhoneNavBar(
                    active: _active,
                    nodes: _railNodes,
                    onSelect: _select,
                    bottomInset: mq.padding.bottom,
                  ),
                ),
              ),
          ],
        ),
      ),
    );
  }

  @override
  Widget build(BuildContext context) {
    if (_phone) return _buildPhone(context);
    // 电视：内容第一行按 ↑ 进入标签栏、标签栏按 ↓ 回到内容；Windows：← 进入侧边栏、→ 回到内容
    final toBar = _topBar ? TraversalDirection.up : TraversalDirection.left;
    final toContent = _topBar ? TraversalDirection.down : TraversalDirection.right;
    final nav = _topBar
        ? TopTabBar(active: _active, nodes: _railNodes, visible: _atTop || _barFocused, onSelect: _select)
        : SideNavRail(
            active: _active,
            nodes: _railNodes,
            scope: _railScope,
            onPointerLeave: focusContent,
            onSelect: _select,
            location: widget.location,
            onOpenServer: (id) {
              _browsing = null;
              context.go('/library/server/$id');
              WidgetsBinding.instance.addPostFrameCallback((_) {
                if (mounted && _hasFocusableContent) focusContent();
              });
            },
          );
    return ShellFocus(
      focusRail: focusRail,
      focusContent: focusContent,
      topBar: _topBar,
      child: ColoredBox(
        color: VColors.background,
        child: Stack(
          children: [
            // 方向键处理放在 FocusScope 外层：焦点落在页面的空容器（FocusScope 本身）上时也能处理
            Positioned.fill(
              child: Actions(
                actions: <Type, Action<Intent>>{
                  DirectionalFocusIntent: EdgeAwareDirectionalAction((direction) {
                    if (direction == toBar) focusRail();
                    return true;
                  }),
                },
                child: FocusScope(node: _contentScope, child: _content()),
              ),
            ),
            Actions(
              actions: <Type, Action<Intent>>{
                DirectionalFocusIntent: EdgeAwareDirectionalAction((direction) {
                  if (direction == toContent) focusContent();
                  return true;
                }),
              },
              child: FocusScope(node: _railScope, child: nav),
            ),
            // Windows：右上角服务器状态、时间和搜索按钮（电视的在顶部标签栏里）
            if (!_topBar)
              Positioned(
                right: VSpace.safeH,
                top: VSpace.safeV,
                child: TopRightBar(
                  searchActive: _active == NavItem.search,
                  blurEnabled: widget.location == '/',
                  onSearch: () => _select(NavItem.search),
                ),
              ),
          ],
        ),
      ),
    );
  }
}

/// 供应用级返回键逻辑查询导航栏状态。
class ShellController {
  ShellController._();

  static final instance = ShellController._();

  _AppShellState? _state;

  void _attach(_AppShellState state) => _state = state;

  void _detach(_AppShellState state) {
    if (identical(_state, state)) _state = null;
  }

  bool get railHasFocus => _state?._railScope.hasFocus ?? false;

  /// 电视用顶部标签栏（返回键逻辑不同）
  bool get topBar => _state?._topBar ?? false;

  void focusContent() => _state?.focusContent();

  void focusRail() => _state?.focusRail();
}

/// 路由 `/` 的页面：首页本身常驻在应用壳里（见 [_AppShellState._content]），这里只是个空页面。
/// 导航器切到这个页面时会把焦点给它，转给首页
class HomeRouteSlot extends StatefulWidget {
  const HomeRouteSlot({super.key});

  @override
  State<HomeRouteSlot> createState() => _HomeRouteSlotState();
}

class _HomeRouteSlotState extends State<HomeRouteSlot> {
  FocusScopeNode? _scope;

  void _onScope() {
    if (_scope?.hasPrimaryFocus ?? false) {
      scheduleMicrotask(() {
        if (mounted && (_scope?.hasPrimaryFocus ?? false)) ShellController.instance._state?._forwardToHome();
      });
    }
  }

  @override
  void didChangeDependencies() {
    super.didChangeDependencies();
    final scope = FocusScope.of(context);
    if (identical(scope, _scope)) return;
    _scope?.removeListener(_onScope);
    // 空页面不参与方向键 / Tab 遍历：不然在首页按方向键会「移到」这个铺满内容区的空页面上
    _scope = scope
      ..skipTraversal = true
      ..addListener(_onScope);
    _onScope();
  }

  @override
  void dispose() {
    _scope?.removeListener(_onScope);
    super.dispose();
  }

  @override
  Widget build(BuildContext context) => const SizedBox.shrink();
}
