// Hosted visual fixture only. Built as an alternate entry point from exact v0.17.8.
import 'dart:async';
import 'dart:convert';
import 'dart:io';

import 'package:flutter/material.dart';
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

void observeHome(bool Function() requestExactFocus) {
  if (_selectionScheduled) return;
  _selectionScheduled = true;
  _stage('home-mounted');
  WidgetsBinding.instance.addPostFrameCallback((_) => unawaited(_confirm(requestExactFocus)));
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

Future<void> _confirm(bool Function() requestExactFocus) async {
  final elapsed = Stopwatch()..start();
  while (elapsed.elapsed < const Duration(seconds: 13)) {
    if (!_selected) requestExactFocus();
    if (_selected && _served > 0) {
      await _writePid('flutter-home-ready');
      final finished = File(_proofPath('flutter-home-done'));
      final capture = Stopwatch()..start();
      while (!await finished.exists() && capture.elapsed < const Duration(seconds: 10)) {
        await Future<void>.delayed(const Duration(milliseconds: 50));
      }
      if (_selected && await finished.exists()) {
        await _writePid('flutter-home-confirmed');
        return;
      }
      throw StateError('Owned Flutter third-card focus changed during proof.');
    }
    await Future<void>.delayed(const Duration(milliseconds: 420));
  }
  throw StateError('Owned Flutter populated Home could not focus and load the admitted artwork.');
}
