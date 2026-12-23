// Read-only observer copied into the verified v0.17.8 checkout only on the hosted runner.
import 'dart:async';
import 'dart:convert';
import 'dart:io';
import 'package:flutter/gestures.dart';
import 'package:flutter/material.dart';
import 'package:flutter/rendering.dart';
import 'package:viora/app/app.dart';
import 'package:viora/main.dart' as app;
import 'package:viora/ui/focus/focusable.dart';
import 'package:viora/ui/focus/row_focus.dart';
import 'package:viora/ui/nav/side_nav_rail.dart';

Future<void> main() async {
  final dir=Directory.systemTemp;
  if (!Platform.isWindows || !dir.path.toLowerCase().endsWith(r'\viora-rail-proof\temp')) throw StateError('Isolated profile required');
  autoCheckUpdatesOnLaunch=false;
  await app.main();
  final binding=WidgetsBinding.instance;
  int seq=0,moves=0,allHovers=0; Offset? last,lastAny; String lastType="none";
  binding.pointerRouter.addGlobalRoute((e) {
    if(e.kind==PointerDeviceKind.mouse){lastAny=e.position;lastType=e.runtimeType.toString();if(e is PointerHoverEvent)allHovers++;}
    if(e is PointerHoverEvent && !e.synthesized && e.kind==PointerDeviceKind.mouse && e.buttons==0){moves++;last=e.position;}
  });
  final request=File('${dir.path}/rail-request');
  Timer.periodic(const Duration(milliseconds:60),(_){
    if(!request.existsSync()) return;
    final n=int.tryParse(request.readAsStringSync())??0;
    if(n<=seq || n>600)return;
    seq=n;
    final ret=<String,Object?>{'seq':seq,'pid':pid,'ready':false};
    try{
      final rails=<Element>[], actions=<Element>[];
      void visit(Element e){if(e.widget is SideNavRail)rails.add(e);if(e.widget is VFocusable) actions.add(e);e.visitChildElements(visit);}
      binding.rootElement!.visitChildElements(visit);
      final rail=rails.single.widget as SideNavRail;
      final primary=FocusManager.instance.primaryFocus;
      final view=View.of(rails.single);
      if(view.devicePixelRatio!=1)throw StateError('unexpected DPI');
      final out=<String,Object?>{};
      for(final role in ['home','library','add']){
        final node=role=='home'?rail.nodes['/']:role=='library'?rail.nodes['/library']:null;
        final list=actions.where((e){
          final a=e.widget as VFocusable;
          if(node!=null)return identical(node,a.focusNode);
          if(a.semanticLabel!='添加服务器'||!a.enabled||a.focusNode==null)return false;
          bool welcome=false;
          e.visitAncestorElements((ancestor){final row=ancestor.widget;if(row is FocusButtonRow){welcome=row.rowIndex==0;return false;}return true;});
          return welcome && rail.active==NavItem.home;
        }).toList();
        if(list.isEmpty && role=='add' && rail.active!=NavItem.home)continue;
        if(list.length!=1)throw StateError('ambiguous '+role+' '+list.length.toString());
        final el=list.single, w=el.widget as VFocusable;
        final box=el.findRenderObject() as RenderBox;
        final rect=Rect.fromPoints(box.localToGlobal(Offset.zero),box.localToGlobal(box.size.bottomRight(Offset.zero)));
        bool descendant(RenderObject obj){for(RenderObject? p=obj;p!=null;p=p.parent){if(identical(p,box))return true;}return false;}
        bool hitHover(Offset p){
          final hit=HitTestResult();binding.hitTestInView(hit,p,view.viewId);
          return hit.path.any((h)=>h.target is RenderMouseRegion && (h.target as RenderMouseRegion).onHover!=null && descendant(h.target as RenderMouseRegion));
        }
        // Require two different points well within the same real hover listener.
        Offset? first,second;
        for(final rx in [.34,.52,.69,.78,.84,.90,.22]){
          final p=Offset((rect.left+rect.width*rx).roundToDouble(),rect.center.dy.roundToDouble());
          final p2=p+const Offset(3,0);
          if(hitHover(p)&&hitHover(p2)){first=p;second=p2;break;}
        }
        out[role]={'x':first?.dx,'y':first?.dy,'x2':second?.dx,'y2':second?.dy,
          'rw':rect.width,'rleft':rect.left,'top':rect.top,'rh':rect.height,
          'lastHit':last!=null&&hitHover(last!), 'id':identityHashCode(w.focusNode),
          'focus':identical(primary,w.focusNode)&&w.focusNode!.hasPrimaryFocus};
      }
      ret.addAll({'ready':true,'page':rail.active.name,'location':rail.location,'w':view.physicalSize.width,'h':view.physicalSize.height,'roles':out,'moves':moves,'all':allHovers,'kind':lastType,'rawX':lastAny?.dx,'rawY':lastAny?.dy,'mx':last?.dx,'my':last?.dy});
    }catch(e){ret['reason']=e.toString();}
    final path='${dir.path}/rail-response-$seq.json';
    File('$path.tmp')..writeAsStringSync(jsonEncode(ret))..renameSync(path);
  });
}