// Scope: a read-only probe for exact Windows v0.17.8 Settings. Never use in a release build.
import 'dart:async';
import 'dart:convert';
import 'dart:io';
import 'package:flutter/material.dart';
import 'package:flutter_riverpod/flutter_riverpod.dart';
import 'app/app.dart';
import 'data/config/app_config.dart';
import 'data/config/config_store.dart';

class _OwnedSettingsStore extends ConfigStore {
  @override
  AppConfig build() => AppConfig(deviceId: 'windows-settings-proof');
  @override
  bool get loaded => true;
  @override
  Future<void> load() async {}
}

class _DenyDartHttp extends HttpOverrides {
  @override
  HttpClient createHttpClient(SecurityContext? context) =>
      throw StateError('Network is not part of the owned Settings proof.');
}

bool get settingsProbeActive {
  final temp = Platform.environment['TEMP'];
  return Platform.isWindows && temp != null &&
      temp.toLowerCase().endsWith(r'viora-settings-pair-control\flutter-profile\temp') &&
      File('$temp\\fixture-only').existsSync();
}

ProviderContainer makeSettingsContainer() {
  if (!settingsProbeActive) throw StateError('Expected an isolated Settings fixture.');
  autoCheckUpdatesOnLaunch = false;
  HttpOverrides.global = _DenyDartHttp();
  ConfigStore.vault = MemoryVault();
  return ProviderContainer(overrides: [configProvider.overrideWith(_OwnedSettingsStore.new)]);
}

bool _watching = false;
void observeSettings(
    BuildContext page, GlobalKey group, GlobalKey panel, bool Function() expectedSelection) {
  if (_watching || !settingsProbeActive) return;
  _watching = true;
  final temp = Platform.environment['TEMP']!;
  File file(String name) => File('$temp\\$name');
  void signal(String name, Object payload) {
    final staging = file('$name.tmp')..writeAsStringSync(jsonEncode(payload), flush: true);
    staging.renameSync(file(name).path);
  }
  final pending = <String, (int, int)>{'960x540': (960, 540), '1600x900': (1600, 900)};
  final deadline = Stopwatch()..start();
  Timer.periodic(const Duration(milliseconds: 45), (timer) {
    if (!page.mounted || deadline.elapsed > const Duration(seconds: 80)) {
      timer.cancel();
      return;
    }
    if (!expectedSelection()) return;
    final controls = group.currentContext?.findRenderObject();
    final shell = panel.currentContext?.findRenderObject();
    if (controls is! RenderBox || shell is! RenderBox ||
        !controls.attached || !controls.hasSize || !shell.attached || !shell.hasSize) return;
    final view = View.of(page);
    if (view.devicePixelRatio != 1) return;
    var groupFocused = false;
    final context = FocusManager.instance.primaryFocus?.context;
    if (identical(group.currentContext, context)) groupFocused = true;
    context?.visitAncestorElements((element) {
      if (!identical(element, group.currentContext)) return true;
      groupFocused = true;
      return false;
    });
    if (groupFocused) return;
    if (!file('flutter-settings-ready').existsSync()) signal('flutter-settings-ready', pid);
    Map<String, double> bounds(RenderBox box) {
      final p = box.localToGlobal(Offset.zero);
      final q = box.localToGlobal(Offset(box.size.width, box.size.height));
      return {'x': p.dx, 'y': p.dy, 'width': q.dx - p.dx, 'height': q.dy - p.dy};
    }
    final entries = pending.entries.toList();
    for (final entry in entries) {
      final (w, h) = entry.value;
      if (!file('flutter-settings-request-${entry.key}').existsSync() ||
          view.physicalSize != Size(w.toDouble(), h.toDouble())) continue;
      final p = bounds(shell), s = bounds(controls);
      if (s['y']! < p['y']! || s['y']! + s['height']! > p['y']! + p['height']!) continue;

      final anchorCandidates = <RenderBox>[];
      void visitAnchor(Element child) {
        final widget = child.widget;
        if (widget is Icon && widget.icon == Icons.info_outline_rounded) {
          final box = child.findRenderObject();
          if (box is RenderBox && box.attached && box.hasSize) anchorCandidates.add(box);
        }
        child.visitChildren(visitAnchor);
      }
      group.currentContext!.visitChildElements(visitAnchor);
      if (anchorCandidates.length != 1) continue;
      final anchor = bounds(anchorCandidates.single);
      final stateFile = 'flutter-settings-state-${entry.key}';
      if (!file(stateFile).existsSync()) {
        signal(stateFile, {
          'pid': pid, 'route': '/settings', 'category': 'playback', 'choice': 'auto',
          'neutralChoice': true, 'panel': p, 'subtitle': s, 'anchor': anchor, 'width': w, 'height': h, 'dpi': 96,
        });
      }
      const expected = '片子里有这种语言时起播自动选上，内封字幕优先；没有就沿用片源默认的字幕';
      final bodies = <RenderBox>[];
      void visitBody(Element child) {
        final w = child.widget;
        if (w is RichText && w.text.toPlainText() == expected) {
          final box = child.findRenderObject();
          if (box is RenderBox && box.attached && box.hasSize && box.size.width > 0 && box.size.height > 0) {
            bodies.add(box);
          }
        }
        child.visitChildren(visitBody);
      }
      final root = WidgetsBinding.instance.rootElement;
      root?.visitChildren(visitBody);
      final closedFile = 'flutter-settings-closed-${entry.key}';
      if (!file(closedFile).existsSync() &&
          file('flutter-settings-closed-request-${entry.key}').existsSync() && bodies.isEmpty) {
        signal(closedFile, {'pid': pid, 'width': w, 'height': h, 'dpi': 96, 'visibleKnownText': false});
      }
      if (!file(closedFile).existsSync() ||
          !file('flutter-settings-hover-request-${entry.key}').existsSync() || bodies.length != 1) continue;
      final body = bounds(bodies.single);
      if (body['y']! + body['height']! >= anchor['y']! + anchor['height']!) continue;
      final openFile = 'flutter-settings-hover-${entry.key}';
      if (!file(openFile).existsSync()) {
        signal(openFile, {
          'pid': pid, 'width': w, 'height': h, 'dpi': 96, 'anchor': anchor, 'body': body,
          'visibleKnownText': true, 'nativeAlternateOpen': false,
        });
      }
      if (!file('flutter-settings-still-open-request-${entry.key}').existsSync()) continue;
      signal('flutter-settings-still-open-${entry.key}', {
        'pid': pid, 'width': w, 'height': h, 'dpi': 96, 'visibleKnownText': true, 'nativeAlternateOpen': false,
      });
      pending.remove(entry.key);

    }
    if (pending.isEmpty && file('flutter-settings-done').existsSync()) {
      signal('flutter-settings-confirmed', pid);
      timer.cancel();
    }
  });
}
