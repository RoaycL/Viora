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
  if(cfg.servers.isNotEmpty) throw StateError('Expected no legacy server records.');
  return _walk(nav).where((e)=>e.widget is LibraryPage).singleOrNull;
}
Map<String,Object?> _measure(Element page) {
  final widgets=_walk(page).toList(growable:false);
  Element txt(String value)=>widgets.singleWhere((e)=>e.widget is Text&&(e.widget as Text).data==value);
  final title=txt('资源库');
  final empty=txt('还没有媒体服务器');
  final card=widgets.singleWhere((e)=>e.widget is Glass&&(e.widget as Glass).width==1000);
  final cta=widgets.singleWhere((e)=>e.widget is PillButton&&(e.widget as PillButton).label=='添加服务器');
  if(widgets.any((e)=>e.widget is Text&&((e.widget as Text).data=='添加本地视频'||(e.widget as Text).data=='测速全部'))){
    throw StateError('Wrong zero-server legacy Library state.');
  }
  bool focused = false;
  FocusManager.instance.primaryFocus?.context?.visitAncestorElements((e) {
    if (identical(e, cta)) { focused = true; return false; }
    return true;
  });
  return {'add_focused':focused,'title':_bounds(title),'add_server':_bounds(cta),'empty_heading':_bounds(empty),
    'empty_card':_bounds(card),'local_picker_present':false,'configured_servers':0};
}
Future<void> _observe() async {
  await _wait(()=>_library()!=null,'view /library mounted');
  await WidgetsBinding.instance.endOfFrame.timeout(const Duration(seconds:4));
  await _write('flutter-library-ready.json',{'pid':pid,'route':'/library',..._measure(_library()!)});
  for(final size in [(1600,900),(960,540)]) {
    final label='${size.$1}x${size.$2}';
    await _wait(()=>File(_file('measure-$label')).existsSync(),'capture $label');
    await _wait((){
      final view=WidgetsBinding.instance.platformDispatcher.implicitView;
      return view!=null&&view.devicePixelRatio==1&&view.physicalSize==Size(size.$1.toDouble(),size.$2.toDouble());
    },'Dart view $label at 96 DPI',seconds:8);
    await WidgetsBinding.instance.endOfFrame.timeout(const Duration(seconds:4));
    await _write('flutter-library-$label.json',{'pid':pid,'route':'/library','width':size.$1,'height':size.$2,
      'dpi':96,..._measure(_library()!)});
  }
}
