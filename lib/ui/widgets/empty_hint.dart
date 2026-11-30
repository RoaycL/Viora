import 'package:flutter/material.dart';

import '../../app/theme.dart';

/// 空状态：圆底图标 + 标题 + 一句说明，水平居中。搜索、收藏、观看记录、下载共用，各页的空状态长得一样
class EmptyHint extends StatelessWidget {
  const EmptyHint({super.key, required this.icon, required this.title, required this.subtitle, this.top = 0});

  final IconData icon;
  final String title;
  final String subtitle;

  /// 上方留白（列表页的空状态离标题远一点，不贴着页头）
  final double top;

  @override
  Widget build(BuildContext context) {
    return Padding(
      padding: EdgeInsets.only(top: top),
      child: Center(
        child: ConstrainedBox(
          constraints: const BoxConstraints(maxWidth: 720),
          child: Column(
            mainAxisSize: MainAxisSize.min,
            children: [
              Container(
                width: 120,
                height: 120,
                decoration: BoxDecoration(
                  shape: BoxShape.circle,
                  color: const Color(0x0FFFFFFF),
                  border: Border.all(color: const Color(0x14FFFFFF)),
                ),
                child: Icon(icon, size: 56, color: VColors.textTertiary),
              ),
              const SizedBox(height: 28),
              Text(title, style: VText.h2.copyWith(fontSize: 30), textAlign: TextAlign.center),
              const SizedBox(height: 12),
              Text(
                subtitle,
                style: VText.label.copyWith(color: VColors.textTertiary, height: 1.6),
                textAlign: TextAlign.center,
              ),
            ],
          ),
        ),
      ),
    );
  }
}
