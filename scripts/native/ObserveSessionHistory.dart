// Observe the stock ordinary tree; no flags route to History and no focus or data is set here.
import 'dart:async';
import 'dart:convert';
import 'dart:io';
import 'package:flutter/material.dart';
import 'package:flutter/rendering.dart';
import 'package:viora/main.dart' as stable;
import 'package:viora/app/app.dart';
import 'package:viora/ui/focus/focusable.dart';
import 'package:viora/ui/nav/side_nav_rail.dart';
import 'package:viora/ui/widgets/empty_hint.dart';

Future<void> main() async {
  autoCheckUpdatesOnLaunch=false;
  await stable.main();
  final dir=Directory.systemTemp;
  if(!Platform.isWindows || !dir.path.toLowerCase().endsWith(r'\viora-parity-empty-profile-flutter\temp'))throw StateError('Not the owned temporary profile');
  final req=File(dir.path+r'\hover-request.txt');
  int serial=0;
  Timer.periodic(const Duration(milliseconds:75),(_){
    if(!req.existsSync())return;
    final n=int.tryParse(req.readAsStringSync().trim());
    if(n==null || n<=serial || n>200)return;
    serial=n;
    final m=<String,Object?>{'pid':pid,'serial':n,'ready':false};
    try {
      final rails=<Element>[], items=<Element>[], labels=<Element>[], hints=<Element>[];
      void visit(Element e) {
        final w=e.widget;
        if(w is SideNavRail)rails.add(e);
        if(w is VFocusable && w.semanticLabel=='观看记录')items.add(e);
        if(w is EmptyHint && w.title=='还没有观看记录')hints.add(e);
        if(w is Text && (w.data=='观看记录'|| w.data=='继续观看 0 · 最近看过 0'))labels.add(e);
        e.visitChildElements(visit);
      }
      WidgetsBinding.instance.rootElement!.visitChildElements(visit);
      final r=rails.single.widget as SideNavRail, item=items.single;
      final histNode=r.nodes['/history']!;
      if(!identical((item.widget as VFocusable).focusNode,histNode))throw StateError('wrong history row');
      List<double> box(Element e){
        final b=e.findRenderObject() as RenderBox;
        if(!b.attached || !b.hasSize)throw StateError('unattached');
        final rect=Rect.fromPoints(b.localToGlobal(Offset.zero),b.localToGlobal(b.size.bottomRight(Offset.zero)));
        if(!rect.isFinite||rect.isEmpty)throw StateError('bad box');
        return [rect.left,rect.top,rect.width,rect.height];
      }
      final v=View.of(item);
      if(v.devicePixelRatio!=1)throw StateError('DPI');
      m.addAll({'ready':true,'width':v.physicalSize.width,'height':v.physicalSize.height,'nav':box(item),'active':r.active.name,'railFocus':histNode.hasPrimaryFocus});
      if(r.active==NavItem.history && hints.length==1){
        final e=hints.single, w=e.widget as EmptyHint;
        final disc=<Element>[], title=<Element>[], sub=<Element>[];
        void parts(Element c){
          final z=c.widget;
          if(z is Container && z.decoration is BoxDecoration && (z.decoration! as BoxDecoration).shape==BoxShape.circle)disc.add(c);
          if(z is Text && z.data==w.title)title.add(c);
          if(z is Text && z.data==w.subtitle)sub.add(c);
          c.visitChildElements(parts);
        }
        e.visitChildElements(parts);
        final count=labels.singleWhere((el)=>(el.widget as Text).data=='继续观看 0 · 最近看过 0');
        m.addAll({'empty':true,'disc':box(disc.single),'heading':box(title.single),'explanation':box(sub.single),'count':box(count),'oldTitle':w.title,'oldExplanation':w.subtitle});
      }
    }catch(e){m['reason']=e.runtimeType.toString()+': '+e.toString();}
    final file=File(dir.path+r'\hover-response-'+n.toString()+'.json');
    File(file.path+'.tmp')..writeAsStringSync(jsonEncode(m))..renameSync(file.path);
  });
}
