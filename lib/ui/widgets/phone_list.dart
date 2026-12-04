import 'package:flutter/material.dart';

import '../../app/theme.dart';
import '../focus/focusable.dart';
import '../glass/glass.dart';

/// 手机列表的一组行（设置分类、「我的」页）（圆角卡片，行间细分隔线）
class PhoneGroup extends StatelessWidget {
  const PhoneGroup({super.key, required this.children});

  final List<Widget> children;

  @override
  Widget build(BuildContext context) {
    // 背后是纯色页面背景：模糊看不出效果，划动时却要每帧重算，不做实时模糊
    return Glass(
      radius: VRadius.panel,
      blur: 0,
      child: Column(
        children: [
          for (final (i, c) in children.indexed) ...[
            if (i > 0) const Divider(height: 1, thickness: 1, indent: 94, color: VColors.glassBorder),
            c,
          ],
        ],
      ),
    );
  }
}

/// 手机「我的」页的一行：图标、名字、右箭头
class PhoneRow extends StatelessWidget {
  const PhoneRow({super.key, required this.icon, required this.color, required this.label, required this.onSelect});

  final IconData icon;

  /// 图标的圆角底色
  final Color color;
  final String label;
  final VoidCallback onSelect;

  @override
  Widget build(BuildContext context) {
    return VFocusable(
      semanticLabel: label,
      radius: VRadius.md,
      scale: 1,
      onActivate: onSelect,
      builder: (context, focused) => Container(
        height: 92,
        color: focused ? const Color(0x14FFFFFF) : null,
        child: Row(
          children: [
            const SizedBox(width: 24),
            Container(
              width: 48,
              height: 48,
              decoration: BoxDecoration(color: color, borderRadius: BorderRadius.circular(13)),
              child: Icon(icon, size: 30, color: Colors.white),
            ),
            const SizedBox(width: 22),
            Expanded(child: Text(label, style: VText.label.copyWith(fontSize: 25))),
            const Icon(Icons.chevron_right_rounded, size: 34, color: VColors.textMuted),
            const SizedBox(width: 18),
          ],
        ),
      ),
    );
  }
}
