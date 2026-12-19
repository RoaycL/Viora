// Hosted visual fixture only. Built as an alternate entry point from exact v0.17.8.
import 'dart:async';
import 'dart:convert';
import 'dart:io';

import 'package:flutter/material.dart';
import 'package:flutter/rendering.dart';
import 'package:flutter_riverpod/flutter_riverpod.dart';

import 'app/app.dart';
import 'data/aggregate/tmdb_link.dart';
import 'data/config/app_config.dart';
import 'data/config/config_store.dart';
import 'data/index/media_index.dart';
import 'data/media/media_models.dart';

const _sid = 'fixture-server-tv';
const _art = '__SYNTHETIC_ART_BASE64__';
int _served = 0;
bool _selectionScheduled = false;
bool _selected = false;

String _proofPath(String name) {
  final temp = Platform.environment['TEMP'];
  if (temp == null ||
      !temp.toLowerCase().endsWith(r'viora-populated-home-control\flutter-profile\temp')) {
    throw StateError('Owned hosted proof profile is required.');
  }
  return '$temp${Platform.pathSeparator}$name';
}

void _stage(String name) {
  File(_proofPath(name)).writeAsStringSync('1');
}

Future<void> _writePid(String name) async {
  final tmp = await File(_proofPath('$name.tmp')).writeAsString('$pid', flush: true);
  await tmp.rename(_proofPath(name));
}

void noteSelection(int index, String id) {
  _selected = index == 2 && id == 'film-tv';
  if (_selected) _stage('focus-selected');
}

void observeHome(bool Function() requestExactFocus, double? Function() measureScroll, void Function() top) {
  if (_selectionScheduled) return;
  _selectionScheduled = true;
  _stage('home-mounted');
  WidgetsBinding.instance.addPostFrameCallback((_) => unawaited(_confirm(requestExactFocus, measureScroll, top)));
}

class _FixtureConfig extends ConfigStore {
  _FixtureConfig(this.fixture);
  final AppConfig fixture;
  @override
  AppConfig build() => fixture;
  @override
  bool get loaded => true;
  @override
  Future<void> load() async {}
}

Future<ProviderContainer> makeContainer() async {
  _stage('fixture-started');
  autoCheckUpdatesOnLaunch = false;
  ConfigStore.vault = MemoryVault();
  // No persistent credentials, proxy, TMDB, authenticating server or write endpoints.
  final bytes = base64Decode(_art);
  final server = await HttpServer.bind(InternetAddress.loopbackIPv4, 0, shared: false);
  server.listen((request) async {
    if (request.method != 'GET' ||
        request.uri.path != '/Items/film-tv/Images/Backdrop/0' ||
        request.uri.queryParameters['tag'] != 'owned-wide') {
      _stage('art-request-rejected');
      request.response.statusCode = HttpStatus.notFound;
    } else {
      request.response.headers.contentType = ContentType('image', 'jpeg');
      request.response.contentLength = bytes.length;
      request.response.add(bytes);
      if (_served++ == 0) _stage('owned-art-served');
    }
    await request.response.close();
  });
  final config = AppConfig(deviceId: 'hosted-home-only', servers: [
    ServerConfig(
      id: _sid, type: ServerType.jellyfin, name: '测试电影',
      username: 'fixture-user-tv', indexEnabled: false, aggregate: false,
      lines: [ServerLine(id: 'hosted-only', name: 'loopback', url: 'http://127.0.0.1:${server.port}')],
    ),
  ]);
  const rows = [
    MediaItem(serverId: _sid, id: 'film-decoy-a', kind: MediaKind.movie, name: '夜航'),
    MediaItem(serverId: _sid, id: 'film-decoy-b', kind: MediaKind.movie, name: '星图'),
    MediaItem(serverId: _sid, id: 'film-tv', kind: MediaKind.movie, name: '夜航',
      backdrop: ImageRef('film-tv', ImageKind.backdrop, tag: 'owned-wide')),
  ];
  return ProviderContainer(overrides: [
    configProvider.overrideWith(() => _FixtureConfig(config)),
    // Feed the known admitted identities, not a fake screenshot or fake provider login.
    // Same-label IDs intentionally remain distinct; old grouping/index behavior is not under test.
    recentlyAddedProvider.overrideWith((_) => [for (final row in rows) AggregatedTitle([row])]),
  ]);
}

Future<void> _waitDone(String marker, Duration duration) async {
  final done = File(_proofPath(marker));
  final elapsed = Stopwatch()..start();
  while (!await done.exists()) {
    if (elapsed.elapsed > duration) throw StateError('Owned Home capture acknowledgement timed out.');
    await Future<void>.delayed(const Duration(milliseconds: 50));
  }
}
bool _atTop(double? offset) => offset != null && offset.abs() <= .30;

Future<void> _confirm(bool Function() requestExactFocus, double? Function() measureScroll, void Function() top) async {
  final waiting = Stopwatch()..start();
  while (_served == 0 || !_atTop(measureScroll())) {
    if (waiting.elapsed > const Duration(seconds: 14)) {
      throw StateError('Untouched Home did not load the owned backdrop at scroll zero.');
    }
    await Future<void>.delayed(const Duration(milliseconds: 60));
  }
  await _writePid('flutter-top-ready');
  // No fixture request for focus or scrolling has run before either control frame.
  await _waitDone('flutter-top-done', const Duration(seconds: 12));
  if (!_atTop(measureScroll()) || _selected) throw StateError('Untouched legacy Home changed during control.');
  await _writePid('flutter-top-confirmed');

  final elapsed = Stopwatch()..start();
  while (elapsed.elapsed < const Duration(seconds: 13)) {
    if (!_selected) requestExactFocus();
    if (_selected && _served > 0) {
      final original = measureScroll();
      final data = original?.toStringAsFixed(3) ?? 'invalid';
      File(_proofPath('flutter-natural-scroll')).writeAsStringSync(data);
      top();
      await Future<void>.delayed(const Duration(milliseconds: 450));
      if (!_selected || !_atTop(measureScroll())) {
        throw StateError('Legacy film-tv focus did not survive the verified physical top anchor.');
      }
      await _writePid('flutter-home-ready');
      _observeActualTitleBaseline(measureScroll);
      final reader = Timer.periodic(const Duration(milliseconds: 70), (_) => _observeActualTitleBaseline(measureScroll));
      try {
        await _waitDone('flutter-home-done', const Duration(seconds: 12));
      } finally {
        reader.cancel();
      }
      if (_selected && _atTop(measureScroll())) {
        await _writePid('flutter-home-confirmed');
        return;
      }
      throw StateError('Owned Flutter third-card focus changed during proof.');
    }
    await Future<void>.delayed(const Duration(milliseconds: 420));
  }
  throw StateError('Owned Flutter populated Home could not focus and load the admitted artwork.');
}

final ownedWeightTitleKey = GlobalKey(debugLabel: 'owned-legacy-home-weight-title');

void _observeActualTitleBaseline(double? Function() measureScroll) {
  if (!_selected || !_atTop(measureScroll())) return;
  final context = ownedWeightTitleKey.currentContext;
  if (context == null || !context.mounted) return;
  final view = View.of(context);
  if (view.devicePixelRatio != 1) return;
  final w = view.physicalSize.width.round(), h = view.physicalSize.height.round();
  if (!((w == 960 && h == 540) || (w == 1600 && h == 900))) return;
  RenderParagraph? paragraph;
  void visit(RenderObject render) {
    if (render is RenderParagraph) { paragraph ??= render; return; }
    render.visitChildren(visit);
  }
  final render = context.findRenderObject();
  if (render == null || !render.attached) return;
  visit(render);
  final text = paragraph;
  if (text == null || !text.hasSize) return;
  final baseline = text.getDistanceToBaseline(TextBaseline.alphabetic, onlyReal: true);
  if (baseline == null || !baseline.isFinite) return;
  final point = text.localToGlobal(Offset(0, baseline));
  final bounds = text.localToGlobal(Offset.zero);
  final end = text.localToGlobal(Offset(text.size.width, text.size.height));
  File(_proofPath('flutter-title-baseline-${w}x${h}.json')).writeAsStringSync(jsonEncode({
    'pid': pid, 'width': w, 'height': h, 'dpi': 96, 'offset': measureScroll(),
    'paragraphLocalBaseline': baseline, 'actualAlphabeticY': point.dy,
    'paragraphTop': bounds.dy, 'paragraphLeft': bounds.dx, 'paragraphBottom': end.dy, 'paragraphRight': end.dx,
    'requestedWeight': text.text.style?.fontWeight?.toString(),
    'familyRequest': text.text.style?.fontFamily, 'font': text.text.style?.fontSize, 'lineHeightFactor': text.text.style?.height,
  }));
}
