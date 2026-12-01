import 'package:flutter/material.dart';
import 'package:flutter_riverpod/flutter_riverpod.dart';
import 'package:go_router/go_router.dart';

import '../../app/theme.dart';
import '../../data/config/config_store.dart';
import '../../ui/focus/focusable.dart';
import '../../ui/nav/side_nav_rail.dart' show NavItem;
import '../../ui/widgets/phone_list.dart';
import '../library/library_page.dart' show ServerUserAvatar;

/// 手机「我的」：从首页左上角的头像进来。上面是头像和用户名，下面是观看记录、收藏、下载
class MinePage extends ConsumerWidget {
  const MinePage({super.key});

  @override
  Widget build(BuildContext context, WidgetRef ref) {
    final servers = ref.watch(configProvider.select((c) => c.servers));
    final first = servers.firstOrNull;
    final name = first?.username.trim() ?? '';
    return ListView(
      padding: EdgeInsets.fromLTRB(VSpace.contentLeft, VSpace.pageTop, VSpace.safeH, 60),
      children: [
        Row(
          children: [
            MineAvatar(size: 120, serverId: first?.id),
            const SizedBox(width: 28),
            Expanded(
              child: Column(
                crossAxisAlignment: CrossAxisAlignment.start,
                children: [
                  Text(name.isEmpty ? '我的' : name, style: VText.h2, maxLines: 1, overflow: TextOverflow.ellipsis),
                  const SizedBox(height: 8),
                  Text(
                    servers.isEmpty ? '还没有添加服务器' : '${servers.length} 台服务器',
                    style: VText.label.copyWith(color: VColors.textTertiary),
                  ),
                ],
              ),
            ),
          ],
        ),
        const SizedBox(height: 44),
        PhoneGroup(
          children: [
            for (final (item, color) in const [
              (NavItem.history, Color(0xFFFF8A3D)),
              (NavItem.favorites, Color(0xFFFF5D7A)),
              (NavItem.downloads, Color(0xFF2FB5A0)),
            ])
              PhoneRow(icon: item.activeIcon, color: color, label: item.label, onSelect: () => context.go(item.path)),
          ],
        ),
      ],
    );
  }
}

/// 圆形头像：第一台服务器上的用户头像，取不到时显示人形图标
class MineAvatar extends StatelessWidget {
  const MineAvatar({super.key, required this.size, required this.serverId});

  final double size;
  final String? serverId;

  @override
  Widget build(BuildContext context) {
    final fallback = ColoredBox(
      color: const Color(0xFF2A2F3D),
      child: Icon(Icons.person_rounded, size: size * 0.6, color: const Color(0xB3FFFFFF)),
    );
    final id = serverId;
    return Container(
      width: size,
      height: size,
      clipBehavior: Clip.antiAlias,
      decoration: BoxDecoration(
        shape: BoxShape.circle,
        border: Border.all(color: VColors.glassBorder, width: 2),
      ),
      child: SizedBox.expand(
        child: id == null ? fallback : ServerUserAvatar(serverId: id, fallback: fallback),
      ),
    );
  }
}

/// 首页左上角的头像按钮：点进「我的」
class PhoneMineButton extends ConsumerWidget {
  const PhoneMineButton({super.key, required this.node});

  final FocusNode node;

  @override
  Widget build(BuildContext context, WidgetRef ref) {
    final serverId = ref.watch(configProvider.select((c) => c.servers.firstOrNull?.id));
    return VFocusable(
      semanticLabel: '我的',
      focusNode: node,
      radius: VRadius.pill,
      scale: 1,
      onActivate: () => context.go('/mine'),
      builder: (context, focused) => MineAvatar(size: 76, serverId: serverId),
    );
  }
}
