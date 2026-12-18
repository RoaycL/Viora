// Isolated hosted shape proof: exact DetailLayout/DesignScale and owned seed only.
import 'dart:async';
import 'dart:convert';
import 'dart:io';

import 'package:flutter/material.dart';
import 'package:flutter_localizations/flutter_localizations.dart';
import 'package:window_manager/window_manager.dart';

import 'app/theme.dart';
import 'features/detail/detail_layout.dart';
import 'ui/scale/design_scale.dart';
import 'ui/widgets/buttons.dart';

const _title = '夜航';
const _label = '电影 · 只读片库';
const _action = '返回首页';
const _art64 = '__OWNED_DETAIL_JPEG_BASE64__';

String proofPath(String name) {
  final temp = Platform.environment['TEMP'];
  if (temp == null ||
      !temp.toLowerCase().endsWith(r'viora-detail-shape-control\flutter-profile\temp') ||
      !File('$temp${Platform.pathSeparator}fixture-only').existsSync()) {
    throw StateError('An isolated owned shape proof profile is required.');
  }
  return '$temp${Platform.pathSeparator}$name';
}

Future<void> writeProof(String name) async {
  final file = await File(proofPath('$name.tmp')).writeAsString('$pid', flush: true);
  await file.rename(proofPath(name));
}

Future<void> main() async {
  WidgetsFlutterBinding.ensureInitialized();
  proofPath('flutter-detail-ready');
  await windowManager.ensureInitialized();
  await windowManager.waitUntilReadyToShow(
    const WindowOptions(size: Size(1600, 900), minimumSize: Size(960, 540),
      center: true, backgroundColor: Color(0xFF07080B), title: 'Viora', titleBarStyle: TitleBarStyle.hidden),
    () async { await windowManager.show(); await windowManager.focus(); },
  );
  runApp(MaterialApp(
    title: 'Viora', theme: buildTheme(), locale: const Locale('zh', 'CN'),
    supportedLocales: const [Locale('zh', 'CN')],
    localizationsDelegates: GlobalMaterialLocalizations.delegates,
    debugShowCheckedModeBanner: false,
    home: const Material(child: DesignScale(designWidth: 2240, minScale: .6, child: _Shape())),
  ));
}

class _Shape extends StatefulWidget {
  const _Shape();
  @override
  State<_Shape> createState() => _ShapeState();
}

class _ShapeState extends State<_Shape> {
  final _focus = FocusNode(debugLabel: 'Owned detail back');
  final _art = MemoryImage(base64Decode(_art64));
  bool _scheduled = false;
  int _actions = 0;

  @override
  void didChangeDependencies() {
    super.didChangeDependencies();
    if (_scheduled) return;
    _scheduled = true;
    WidgetsBinding.instance.addPostFrameCallback((_) => unawaited(_ready()));
  }

  Future<void> _ready() async {
    if (!mounted) return;
    Object? decodeError;
    await precacheImage(_art, context, onError: (error, _) => decodeError = error);
    if (!mounted || decodeError != null) throw StateError('Owned JPEG failed to decode.');
    final watch = Stopwatch()..start();
    while (mounted && !_focus.hasFocus && watch.elapsed < const Duration(seconds: 5)) {
      _focus.requestFocus();
      await Future<void>.delayed(const Duration(milliseconds: 80));
    }
    if (!mounted || !_focus.hasFocus || _actions != 0) throw StateError('The owned action is not in its expected state.');
    await writeProof('flutter-detail-ready');
    final done = File(proofPath('flutter-detail-done'));
    watch.reset();
    while (mounted && !done.existsSync() && watch.elapsed < const Duration(seconds: 15)) {
      await Future<void>.delayed(const Duration(milliseconds: 40));
    }
    if (mounted && done.existsSync() && _focus.hasFocus && _actions == 0) {
      await writeProof('flutter-detail-confirmed');
    }
  }

  @override
  Widget build(BuildContext context) => DetailLayout(
    seed: 'film-tv',
    backdrop: Image(image: _art, fit: BoxFit.cover, alignment: Alignment.topRight),
    info: Text(_title, maxLines: 2, overflow: TextOverflow.ellipsis,
      style: DefaultTextStyle.of(context).style.merge(VText.titleFor(_title))),
    buttons: PillButton(focusNode: _focus, autofocus: true, label: _action, onPressed: () => _actions++),
    below: const [Padding(padding: EdgeInsets.only(left: VSpace.safeH),
      child: Text(_label, style: VText.body))],
  );

  @override
  void dispose() { _focus.dispose(); super.dispose(); }
}
