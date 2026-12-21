// Hosted synthetic evidence only. This entry point is copied to the pinned legacy checkout temporarily.
// It reads live primaryFocus, widget identity, transformed geometry and pointer delivery. It never sets them.
import 'dart:async';
import 'dart:convert';
import 'dart:io';
import 'package:flutter/gestures.dart';
import 'package:flutter/material.dart';
import 'package:flutter/rendering.dart';
import 'package:viora/app/app.dart';
import 'package:viora/main.dart' as stable;
import 'package:viora/ui/focus/focusable.dart';
import 'package:viora/ui/nav/side_nav_rail.dart';

Future<void> main() async {
  autoCheckUpdatesOnLaunch = false;
  await stable.main();
  final directory = Directory.systemTemp;
  if (!Platform.isWindows || !directory.path.toLowerCase().endsWith(r'\viora-parity-empty-profile-flutter\temp')) {
    throw StateError('Expected the isolated hosted Flutter proof temp folder.');
  }
  final binding = WidgetsBinding.instance;
  int moves = 0;
  Offset? last;
  binding.pointerRouter.addGlobalRoute((e) {
    if (e is PointerHoverEvent && e.kind == PointerDeviceKind.mouse && e.buttons == 0 && !e.synthesized) {
      moves++;
      last = e.position;
    }
  });
  final request = File(directory.path + r'\hover-request.txt');
  int serial = 0;
  Timer.periodic(const Duration(milliseconds: 70), (_) {
    if (!request.existsSync()) return;
    final n = int.tryParse(request.readAsStringSync().trim());
    if (n == null || n <= serial || n > 200) return;
    serial = n;
    final response = <String, Object?>{'serial': n, 'pid': pid, 'ready': false};
    try {
      final nodes = <String, List<Element>>{'add': [], 'tmdb': [], 'rail': []};
      void visit(Element el) {
        final w = el.widget;
        if (w is SideNavRail) nodes['rail']!.add(el);
        if (w is VFocusable && w.semanticLabel == '\u6dfb\u52a0\u670d\u52a1\u5668') nodes['add']!.add(el);
        if (w is VFocusable && w.semanticLabel == '\u8bbe\u7f6e TMDB') nodes['tmdb']!.add(el);
        el.visitChildElements(visit);
      }
      binding.rootElement?.visitChildElements(visit);
      if (nodes.values.any((v) => v.length != 1)) throw StateError('missing or ambiguous roles ' + nodes.values.map((v)=>v.length).join(','));
      final add = nodes['add']!.single, other = nodes['tmdb']!.single;
      final nav = nodes['rail']!.single.widget as SideNavRail;
      final addWidget = add.widget as VFocusable;
      final addNode = addWidget.focusNode, railNode = nav.nodes['/'];
      if (!identical(nav.active, NavItem.home) || addNode == null || railNode == null || identical(addNode, railNode) ||
          !(other.widget as VFocusable).enabled || (other.widget as VFocusable).onActivate == null ||
          !addWidget.enabled || addWidget.onActivate == null) throw StateError('not the enabled empty Home roles');
      final focus = FocusManager.instance.primaryFocus;
      final box = add.findRenderObject();
      if (box is! RenderBox || !box.attached || !box.hasSize) throw StateError('Add geometry not available');
      final topLeft = box.localToGlobal(Offset.zero);
      final far = box.localToGlobal(box.size.bottomRight(Offset.zero));
      final rect = Rect.fromPoints(topLeft, far);
      final v = View.of(add);
      if (v.devicePixelRatio != 1 || !rect.isFinite || rect.isEmpty) throw StateError('invalid Add bounds or DPI');
      final x = (rect.left + rect.width * .80).round(), y = rect.center.dy.round();
      final hit = HitTestResult();
      binding.hitTestInView(hit, Offset(x.toDouble(), y.toDouble()), v.viewId);
      bool belongs(RenderObject t) {
        for (RenderObject? r=t; r!=null; r=r.parent) {
          if (identical(r, box)) return true;
        }
        return false;
      }
      final mouseHit = hit.path.any((e)=> e.target is RenderMouseRegion && belongs(e.target as RenderMouseRegion));
      response.addAll({'ready': true, 'width': v.physicalSize.width, 'height': v.physicalSize.height,
        'focus': identical(focus,addNode) && addNode.hasPrimaryFocus ? 'add-server'
          : identical(focus,railNode) && railNode.hasPrimaryFocus ? 'home-rail' : 'other',
        'left': rect.left, 'top': rect.top, 'w': rect.width, 'h': rect.height, 'x': x, 'y': y,
        'hit': mouseHit, 'moves': moves, 'mx': last?.dx, 'my': last?.dy});
    } catch(e) { response['reason'] = e.toString(); }
    final path = directory.path + r'\hover-response-' + n.toString() + '.json';
    File(path+'.tmp')..writeAsStringSync(jsonEncode(response))..renameSync(path);
  });
}
