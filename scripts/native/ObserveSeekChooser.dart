// Observer only. The ordinary Settings page, popup, dismissal and preferences own every UI transition.
import 'dart:async';
import 'dart:convert';
import 'dart:io';
import 'package:flutter/material.dart';
import 'package:flutter/rendering.dart';
import 'package:viora/app/app.dart';
import 'package:viora/main.dart' as stable;
import 'package:viora/ui/focus/focusable.dart';
import 'package:viora/ui/nav/side_nav_rail.dart';
import 'package:viora/ui/widgets/form.dart';

Future<void> main() async {
  autoCheckUpdatesOnLaunch=false;
  await stable.main();
  final dir=Directory.systemTemp;
  if(!Platform.isWindows || !dir.path.toLowerCase().endsWith(r'\viora-seek-reference\temp'))throw StateError('Not isolated');
  final request=File(dir.path+r'\seek-request.txt');
  int serial=0;
  Timer.periodic(const Duration(milliseconds:70),(_){
    if(!request.existsSync())return;
    final n=int.tryParse(request.readAsStringSync().trim());
    if(n==null||n<=serial||n>240)return;
    serial=n;
    final m=<String,Object?>{'n':n,'pid':pid,'ready':false};
    try{
      final a=<Element>[];
      void visit(Element e){a.add(e);e.visitChildElements(visit);}
      WidgetsBinding.instance.rootElement!.visitChildElements(visit);
      final rail=a.singleWhere((e)=>e.widget is SideNavRail).widget as SideNavRail;
      final nav=a.singleWhere((e)=>e.widget is VFocusable && (e.widget as VFocusable).semanticLabel=='设置' && identical((e.widget as VFocusable).focusNode,rail.nodes['/settings']));
      List<double> rect(Element e){
        final r=e.findRenderObject() as RenderBox;
        final box=Rect.fromPoints(r.localToGlobal(Offset.zero),r.localToGlobal(r.size.bottomRight(Offset.zero)));
        if(!r.attached||!box.isFinite||box.isEmpty)throw StateError('bad bounds');
        return [box.left,box.top,box.width,box.height];
      }
      final v=View.of(nav);
      if(v.devicePixelRatio!=1)throw StateError('wrong DPI');
      m.addAll({'ready':true,'nav':rect(nav),'page':rail.active.name,'width':v.physicalSize.width,'height':v.physicalSize.height,'menu':<Object>[]});
      final choices=a.where((e)=>e.widget is VChoice<int> && (e.widget as VChoice<int>).label.startsWith('快进 / 快退步长'));
      if(choices.isNotEmpty && rail.active.name=='settings'){
        final e=choices.single, c=e.widget as VChoice<int>;
        final row=a.singleWhere((it)=>it.widget is VFocusable && (it.widget as VFocusable).semanticLabel==c.label);
        final view=Scrollable.of(row).context;
        final box=rect(row), clip=rect(view as Element);
        m.addAll({'selected':c.value,'compact':InfoTipScope.compact(e),'row':box,'clip':clip});
        final items=<Map<String,Object?>>[];
        for(final entry in a.where((e)=>e.widget is InkWell && ModalRoute.of(e)?.isCurrent==true && ModalRoute.of(e) is PopupRoute)){
          final inner=<Element>[];
          void part(Element p){inner.add(p);p.visitChildElements(part);}
          entry.visitChildElements(part);
          final labels=inner.map((p)=>p.widget).whereType<Text>().map((p)=>p.data).where((p)=>const ['5 秒','10 秒','15 秒','30 秒'].contains(p)).toList();
          if(labels.length!=1)continue;
          items.add({'value':labels.single,'rect':rect(entry),'check':inner.map((p)=>p.widget).whereType<Icon>().any((ic)=>ic.icon==Icons.check_rounded)});
        }
        m['menu']=items;
      }
    }catch(e){m['ready']=false;m['reason']=e.toString();}
    final res=File(dir.path+r'\seek-response-'+n.toString()+'.json');
    File(res.path+'.tmp')..writeAsStringSync(jsonEncode(m))..renameSync(res.path);
  });
}
