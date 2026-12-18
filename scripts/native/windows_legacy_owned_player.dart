// Hosted-only alternate entry; the production PlayerPage, OSD and mpv still render.
import 'dart:async';
import 'dart:convert';
import 'dart:io';
import 'package:crypto/crypto.dart';
import 'package:flutter/material.dart';
import 'package:flutter/rendering.dart' show RenderBox;
import 'package:flutter_riverpod/flutter_riverpod.dart';
import 'app/app.dart';
import 'app/router.dart';
import 'data/cache/account_scope.dart';
import 'data/config/app_config.dart';
import 'data/config/config_store.dart';
import 'data/download/downloads.dart';
import 'data/media/media_models.dart';
import 'features/player/player_osd.dart';
import 'features/player/player_page.dart';
import 'player/engine.dart';
import 'player/mpv_engine.dart';

const _sid='fixture-player', _uid='fixture-viewer', _iid='fixture-owned-video', _src='fixture-offline-mp4';
const _name='Viora offline synthetic chapters';
const _sha='bcee013714d5084fc8bcf41a654e66e982d1c25259c563d651d8c7e8ce1c6c87';
const _target=Duration(milliseconds:2718);
late final String _temp;
late final Uri _owned;
int _meta=0, _writes=0, _deniedStream=0, _localOpens=0, _blocked=0;

String _file(String name) => '$_temp${Platform.pathSeparator}$name';
Future<void> _json(String name, Map<String,Object?> body) async {
  final tmp=await File(_file('$name.tmp')).writeAsString(jsonEncode(body),flush:true);
  await tmp.rename(_file(name));
}

class _MemoryConfig extends ConfigStore {
  _MemoryConfig(this.config);
  final AppConfig config;
  @override AppConfig build() => config;
  @override bool get loaded => true;
  @override Future<void> load() async {}
  @override Future<void> update(AppConfig Function(AppConfig) change) async { state=change(state); }
}
class _OnlyLoopback extends HttpOverrides {
  _OnlyLoopback(this.port);
  final int port;
  @override HttpClient createHttpClient(SecurityContext? context) {
    final client=super.createHttpClient(context);
    client.connectionFactory=(url,proxyHost,proxyPort) {
      if(url.scheme!='http'||url.host!='127.0.0.1'||url.port!=port||proxyHost!=null) {
        _blocked++;
        throw const SocketException('non-fixture connection disabled');
      }
      return Socket.startConnect(InternetAddress.loopbackIPv4,port);
    };
    return client;
  }
}
class _ObservedMpv extends MpvEngine {
  _ObservedMpv(EngineOptions options):super(options:options);
  @override Future<void> open(EngineMedia media) async {
    if(_localOpens!=0||media.url!=_owned||media.headers.isNotEmpty||media.start!=_target) {
      throw StateError('Expected only one local owned file and exact seek target.');
    }
    _localOpens++;
    await _json('fixture-engine-open.json',{'pid':pid,'phase':'owned-real-mpv-open'});
    await super.open(media);
    unawaited(_freeze(this).catchError((Object error) async {
      await _json('fixture-error.json',{'kind':error.runtimeType.toString(),'message':'$error'});
    }));
  }
}
Future<ProviderContainer> makeContainer() async {
  final temp=Platform.environment['TEMP'];
  if(!Platform.isWindows||temp==null||!temp.toLowerCase().endsWith(r'viora-legacy-player-control\flutter-profile\temp')) {
    throw StateError('Expected disposable proof TEMP.');
  }
  _temp=temp;
  if(await File(_file('proof-sentinel')).readAsString()!='isolated-hosted-player-proof-v1') {
    throw StateError('Unowned fixture launch.');
  }
  final clip=File(_file('$_name.mp4'));
  final bytes=await clip.readAsBytes();
  if(bytes.length!=16029||sha256.convert(bytes).toString()!=_sha) throw StateError('Owned fixture digest differs.');
  _owned=clip.uri;
  await _json('fixture-bootstrap.json',{'pid':pid,'phase':'owned-file-verified'});
  autoCheckUpdatesOnLaunch=false;
  ConfigStore.vault=MemoryVault();
  final endpoint=await HttpServer.bind(InternetAddress.loopbackIPv4,0,shared:false);
  HttpOverrides.global=_OnlyLoopback(endpoint.port);
  endpoint.listen((req)async{
    try {
      final path=req.uri.path;
      if(req.method=='GET'&&path=='/Users/$_uid/Items/$_iid') {
        _meta++;
        req.response.headers.contentType=ContentType.json;
        req.response.write(jsonEncode({'Id':_iid,'Name':_name,'Type':'Movie','Chapters':<Object>[]}));
      } else if(req.method=='POST'&&
        const {'/Sessions/Playing','/Sessions/Playing/Progress','/Sessions/Playing/Stopped'}.contains(path)) {
        var size=0;
        await for(final part in req){ if((size+=part.length)>4096) throw StateError('oversized local report'); }
        _writes++;
        req.response.statusCode=HttpStatus.noContent;
      } else {
        if(path.contains('PlaybackInfo')||path.startsWith('/Videos/')||path.contains('/Download')) _deniedStream++;
        req.response.statusCode=HttpStatus.notFound;
      }
    } finally { await req.response.close(); }
  });
  final server=ServerConfig(id:_sid,type:ServerType.jellyfin,name:'Owned fixture',username:_uid,userId:_uid,
    token:'synthetic-loopback-only',indexEnabled:false,aggregate:false,
    lines:[ServerLine(id:'owned-loopback',name:'loopback',url:'http://127.0.0.1:${endpoint.port}')]);
  const row=MediaItem(serverId:_sid,id:_iid,kind:MediaKind.movie,name:_name);
  const source=MediaSourceInfo(serverId:_sid,itemId:_iid,id:_src,container:'mp4');
  final done=DownloadEntry(serverId:_sid,account:accountScope(server),item:row,source:source,path:clip.path,
    state:DownloadState.done,received:bytes.length,total:bytes.length);
  Downloads.debugDir=_temp;
  await File(_file('downloads.json')).writeAsString(jsonEncode([done.toJson()]),flush:true);
  await Downloads.instance.load();
  if(Downloads.instance.playable(_sid,_iid,account:accountScope(server),sourceId:_src)?.path!=clip.path) {
    throw StateError('Stock Downloads did not admit the scoped local clip.');
  }
  PlayerPage.debugEngineFactory=(options)=>_ObservedMpv(options);
  return ProviderContainer(overrides:[configProvider.overrideWith(()=>
    _MemoryConfig(AppConfig(deviceId:'hosted-offline-player-proof',servers:[server])))]);
}
Future<void> _until(bool Function() test,String phase,{int seconds=18}) async {
  final clock=Stopwatch()..start();
  while(!test()) {
    if(clock.elapsed>Duration(seconds:seconds)) throw StateError('Timed out: $phase');
    await Future<void>.delayed(const Duration(milliseconds:40));
  }
}
bool _pose(_ObservedMpv engine) {
  final s=engine.state.value;
  return !s.playing&&s.rate==1&&s.duration>_target&&(s.video.width??0)>0&&
    (s.position.inMilliseconds-_target.inMilliseconds).abs()<=42;
}
Future<void> _freeze(_ObservedMpv engine) async {
  await _until((){
    final s=engine.state.value;
    return s.playing&&s.duration>_target&&(s.video.width??0)>0;
  },'real mpv video ready');
  await engine.pause();
  await engine.seek(_target);
  await _until(()=>_pose(engine),'actual mpv paused seek readback');
  await Future<void>.delayed(const Duration(milliseconds:400));
  if(!_pose(engine)) throw StateError('Decoded fixture did not stay paused.');
  await _json('flutter-player-ready.json',{'pid':pid,'mpv':true});
  for(final size in [(1600,900),(960,540)]) {
    final label='${size.$1}x${size.$2}';
    await _until(()=>File(_file('measure-$label')).existsSync(),'host exact resize $label',seconds:25);
    await _until((){
      final view=WidgetsBinding.instance.platformDispatcher.implicitView;
      return view!=null&&view.devicePixelRatio==1&&view.physicalSize==Size(size.$1.toDouble(),size.$2.toDouble());
    },'Flutter actual 96 DPI client $label',seconds:7);
    final geometry=await _measure();
    if(!_pose(engine)||_deniedStream!=0||_localOpens!=1) throw StateError('Local fixture state differs.');
    final s=engine.state.value;
    await _json('flutter-player-$label.json',{
      'pid':pid,'fixture_sha256':_sha,'engine':'real mpv','local_opens':_localOpens,'denied_streams':_deniedStream,
      'loopback_metadata':_meta,'discarded_reports':_writes,'fixture_http_blocked':_blocked,
      'width':size.$1,'height':size.$2,'dpi':96,'position_ms':s.position.inMilliseconds,
      'duration_ms':s.duration.inMilliseconds,'frame_width':s.video.width,'frame_height':s.video.height,
      'paused':!s.playing,'rate':s.rate,'geometry':geometry,
    });
  }
  await _until(()=>File(_file('capture-done')).existsSync(),'host capture acknowledgement',seconds:25);
  if(!_pose(engine)||_deniedStream!=0||_meta<1) throw StateError('Final owned state not proved.');
  await _json('flutter-player-confirmed.json',{'pid':pid,'position_ms':engine.state.value.position.inMilliseconds,'paused':true});
}
Iterable<Element> _walk(Element root) sync* {
  yield root;
  final children=<Element>[];
  root.visitChildren(children.add);
  for(final child in children){yield* _walk(child);}
}
Map<String,Object> _bounds(Element element) {
  final object=element.findRenderObject();
  if(object is! RenderBox||!object.hasSize) throw StateError('Real render box missing.');
  final p=object.localToGlobal(Offset.zero),q=object.localToGlobal(Offset(object.size.width,object.size.height));
  return {'left':p.dx,'top':p.dy,'width':q.dx-p.dx,'height':q.dy-p.dy};
}
Future<Map<String,Object?>> _measure() async {
  await WidgetsBinding.instance.endOfFrame.timeout(const Duration(seconds:4));
  final nav=rootNavigatorKey.currentContext;
  if(nav is! Element) throw StateError('Legacy Navigator not mounted.');
  final osd=_walk(nav).singleWhere((e)=>e.widget is PlayerOsd);
  final widgets=_walk(osd).toList(growable:false);
  if((osd.widget as PlayerOsd).panel.name!='none') throw StateError('Legacy OSD panel not closed.');
  final result=<String,Object?>{'osd':_bounds(osd)};
  final labels=<String,String>{'close':'关闭','fullscreen':'全屏','audio':'音轨','subtitle':'字幕','more':'更多','pip':'小窗播放'};
  for(final target in labels.entries){
    final button=widgets.singleWhere((e)=>e.widget is OsdIconButton&&(e.widget as OsdIconButton).label==target.value);
    result[target.key]=_bounds(_walk(button).firstWhere((e)=>e.widget is AnimatedContainer));
  }
  result['title']=_bounds(widgets.singleWhere((e)=>e.widget is Text&&(e.widget as Text).data==_name));
  result['clock']=_bounds(widgets.singleWhere((e)=>e.widget.key==const ValueKey('osd-clock')));
  return result;
}
