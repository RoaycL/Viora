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
  autoCheckUpdatesOnLaunch = false;
  ConfigStore.vault = MemoryVault();
  // No persistent credentials, proxy, TMDB, authenticating server or write endpoints.
  final bytes = base64Decode(_art);
  final server = await HttpServer.bind(InternetAddress.loopbackIPv4, 0, shared: false);
  server.listen((request) async {
    if (request.method != 'GET' ||
        request.uri.path != '/Items/film-tv/Images/Backdrop/0' ||
        request.uri.queryParameters['tag'] != 'owned-wide') {
      request.response.statusCode = HttpStatus.notFound;
    } else {
      request.response.headers.contentType = ContentType('image', 'jpeg');
      request.response.contentLength = bytes.length;
      request.response.add(bytes);
      _served++;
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

Future<void> verifySelectedHome() async {
  final elapsed = Stopwatch()..start();
  while (elapsed.elapsed < const Duration(seconds: 12)) {
    final nodes = FocusManager.instance.rootScope.descendants
        .where((node) => node.context?.mounted == true && node.debugLabel == 'row2#2')
        .toList(growable: false);
    if (nodes.length == 1) {
      final node = nodes.single;
      if (!node.hasPrimaryFocus) node.requestFocus();
      if (node.hasPrimaryFocus && _served > 0) {
        // The compatible screenshot guard separately checks owned visible pixels and viewport.
        final temp = Directory.systemTemp.path;
        await File('$temp${Platform.pathSeparator}flutter-home-ready').writeAsString('$pid', flush: true);
        return;
      }
    }
    await Future<void>.delayed(const Duration(milliseconds: 100));
  }
  throw StateError('The exact selected Flutter card/backdrop fixture did not become ready.');
}
