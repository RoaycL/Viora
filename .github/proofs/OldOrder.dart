// Evidence entry point only. The exact legacy AppShell and LibraryPage render.
import 'dart:async';
import 'dart:convert';
import 'dart:io';
import 'package:flutter/material.dart';
import 'package:flutter/rendering.dart' show RenderBox;
import 'package:flutter_riverpod/flutter_riverpod.dart';
import 'package:shared_preferences/shared_preferences.dart';
import 'app/app.dart';
import 'app/router.dart';
import 'data/config/config_store.dart';
import 'features/library/library_page.dart';
import 'main.dart' as stable;
import 'ui/glass/glass.dart';
import 'ui/widgets/buttons.dart';

late final String _temp;
String _file(String leaf)=>'$_temp${Platform.pathSeparator}$leaf';
class _NoHttp extends HttpOverrides {
  @override HttpClient createHttpClient(SecurityContext? context) {
    throw StateError('The hosted zero-server Library capture makes no HTTP connections.');
  }
}
Future<void> _write(String leaf,Map<String,Object?> record) async {
  final tmp=await File(_file('$leaf.tmp')).writeAsString(jsonEncode(record),flush:true);
  await tmp.rename(_file(leaf));
}
Future<void> main() async {
  final temp=Platform.environment['TEMP'];
  if(!Platform.isWindows||temp==null||
      !temp.toLowerCase().endsWith(r'viora-exact-empty-library-control\flutter-profile\temp')) {
    throw StateError('Expected disposable empty-Library fixture profile.');
  }
  _temp=temp;
  if(await File(_file('owned-empty-library')).readAsString()!='isolated-hosted-empty-library-v1'){
    throw StateError('Expected empty Library sentinel.');
  }
  WidgetsFlutterBinding.ensureInitialized();
  HttpOverrides.global=_NoHttp();
  autoCheckUpdatesOnLaunch=false;
  ConfigStore.vault=MemoryVault();
  await (await SharedPreferences.getInstance()).setBool('viora.window.closeToTray',false);
  await (await SharedPreferences.getInstance()).setString('viora.config.v1', jsonEncode({
    'deviceId':'owned-offline-count','servers':[
      for(final name in ['Owned one','Owned two','Owned three']) {'id':name,'type':'emby','name':name,'lines':[],'username':'','indexEnabled':false}
    ]
  }));
  await stable.main();
  unawaited(_observe().catchError((Object error) async {
    await _write('flutter-library-error.json',{'pid':pid,'message':'$error'});
  }));
}
Iterable<Element> _walk(Element root) sync* {
  yield root;
  final kids=<Element>[];
  root.visitChildren(kids.add);
  for(final child in kids) { yield* _walk(child); }
}
Map<String,double> _bounds(Element e) {
  final box=e.findRenderObject();
  if(box is! RenderBox||!box.hasSize) throw StateError('No actual rendered Library box.');
  final a=box.localToGlobal(Offset.zero), b=box.localToGlobal(Offset(box.size.width,box.size.height));
  return {'left':a.dx,'top':a.dy,'width':b.dx-a.dx,'height':b.dy-a.dy};
}
Future<void> _wait(bool Function() ok,String phase,{int seconds=18}) async {
  final clock=Stopwatch()..start();
  while(!ok()) {
    if(clock.elapsed>Duration(seconds:seconds))throw StateError('Timeout: $phase');
    await Future<void>.delayed(const Duration(milliseconds:50));
  }
}
Element? _library() {
  final nav=rootNavigatorKey.currentContext;
  if(nav is! Element) return null;
  final cfg=ProviderScope.containerOf(nav,listen:false).read(configProvider);
  if(cfg.servers.length!=3) return null;
  if(cfg.servers.any((s)=>s.lines.isNotEmpty||s.loggedIn)) throw StateError('Non-fixture server.');
  return _walk(nav).where((e)=>e.widget is LibraryPage).singleOrNull;
}
final names=['Owned one','Owned two','Owned three'];
Element nav()=>rootNavigatorKey.currentContext! as Element;
Element row(int i)=>_walk(_library()!).singleWhere((e)=>e.widget is Text&&(e.widget as Text).data==names[i]);
Element? menu(String label)=>_walk(nav()).where((e)=>e.widget is Text&&(e.widget as Text).data==label).singleOrNull;
String order()=>ProviderScope.containerOf(nav(),listen:false).read(configProvider).servers.map((s)=>names.indexOf(s.id)).join();
Future<void> _observe() async {
 await _wait(()=>_library()!=null,'library mounted');
 await _write('ready.json',{'pid':pid,'route':'/library'});
 for(final size in [(960,540),(1600,900)]){
  final prefix=size.$1.toString();
  Future<void> awaitCommand(String key) async {await _wait(()=>File(_file('$prefix-$key.go')).existsSync(),key);}
  Future<void> report(String key,Map<String,Object?> values)=>_write('$prefix-$key.json',{'pid':pid,'route':'/library',...values});
  await awaitCommand('rows');
  await _wait((){
   final v=WidgetsBinding.instance.platformDispatcher.implicitView;
   return v!=null&&v.devicePixelRatio==1&&v.physicalSize==Size(size.$1.toDouble(),size.$2.toDouble());
  },'actual 96-DPI viewport');
  // Evidence-only setup: focus old regular first card; only actual OS input opens or selects a menu.
  Focus.of(row(0)).requestFocus();await _wait(()=>Focus.of(row(0)).hasFocus,'real first card');
  if(order()!='012') throw StateError('Expected initial/roundtrip order.');
  await report('rows',{'first':_bounds(row(0)),'middle':_bounds(row(1)),'last':_bounds(row(2)),'order':order()});
  for(final action in ['first','last','middle','back']){
   await awaitCommand(action);
   await _wait(()=>menu('编辑')!=null,action);
   await Future<void>.delayed(const Duration(milliseconds:320));
   final before=menu('向前移动'),after=menu('向后移动');
   final expectBefore=action=='last'||action=='middle',expectAfter=action!='last';
   if((before!=null)!=expectBefore||(after!=null)!=expectAfter) throw StateError('Wrong old neighbour choices: $action');
   await report(action,{'prev':before!=null,'next':after!=null,if(before!=null)'before':_bounds(before),if(after!=null)'after':_bounds(after)});
   await awaitCommand('$action-closed');
   await _wait(()=>menu('编辑')==null && order()==(action=='middle'?'102':'012'),'menu closed and config order');
   await Future<void>.delayed(const Duration(milliseconds:260));
   await report('$action-closed',{'order':order(),'moved':_bounds(row(1))});
  }
 }
}
