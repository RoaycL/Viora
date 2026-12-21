// Isolated hosted shape proof: exact DetailLayout/DesignScale and owned seed only.
import 'dart:async';
import 'dart:convert';
import 'dart:io';

import 'package:flutter/material.dart';
import 'package:flutter/rendering.dart';
import 'package:flutter_localizations/flutter_localizations.dart';
import 'package:window_manager/window_manager.dart';

import 'app/theme.dart';
import 'features/detail/detail_layout.dart';
import 'ui/scale/design_scale.dart';
import 'ui/widgets/buttons.dart';

const _short = '夜航';
const _long = '夜航北方海岸档案特别篇终章归来的星光';
late final String _fixture;
String get _title => _fixture == 'long' ? _long : _short;
const _label = '电影 · 只读片库';
const _action = '返回首页';
const _art64 = '__OWNED_DETAIL_JPEG_BASE64__';

String proofPath(String name) {
  final temp = Platform.environment['TEMP'];
  if (temp == null ||
      !temp.toLowerCase().endsWith('viora-detail-type-62-control\\flutter-$_fixture-profile\\temp') ||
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
  final scope = (Platform.environment['TEMP'] ?? '').toLowerCase();
  _fixture = scope.endsWith(r'viora-detail-type-62-control\flutter-long-profile\temp') ? 'long' : 'short';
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
  final _titleKey = GlobalKey();
  final _actionKey = GlobalKey();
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
    while (mounted && !done.existsSync() && watch.elapsed < const Duration(seconds: 25)) {
      await _measure(960, 540);
      await _measure(1600, 900);
      await Future<void>.delayed(const Duration(milliseconds: 40));
    }
    if (mounted && done.existsSync() && _focus.hasFocus && _actions == 0) {
      await writeProof('flutter-detail-confirmed');
    }
  }

  Future<void> _measure(int w, int h) async {
    final viewport = '${w}x$h';
    final request = File(proofPath('flutter-measure-$viewport'));
    final result = File('${request.path}.json');
    if (!request.existsSync() || result.existsSync()) return;
    final view = View.of(context);
    if (view.physicalSize.width != w || view.physicalSize.height != h) return;
    final paragraph = _titleKey.currentContext?.findRenderObject();
    final action = _actionKey.currentContext?.findRenderObject();
    if (paragraph is! RenderParagraph || action is! RenderBox ||
        !paragraph.hasSize || !action.hasSize || !_focus.hasFocus || _actions != 0) {
      throw StateError('Live Flutter Detail paragraph unavailable.');
    }
    Map<String, double> box(RenderBox obj) {
      final a = obj.localToGlobal(Offset.zero);
      final b = obj.localToGlobal(obj.size.bottomRight(Offset.zero));
      return {'x': a.dx, 'y': a.dy, 'width': b.dx - a.dx, 'height': b.dy - a.dy};
    }
    final at = paragraph.localToGlobal(Offset.zero);
    final dy = paragraph.localToGlobal(const Offset(0, 1)).dy - at.dy;
    final actual = paragraph.getDistanceToBaseline(TextBaseline.alphabetic, onlyReal: true);
    final painter = TextPainter(text: paragraph.text, textAlign: paragraph.textAlign,
      textDirection: paragraph.textDirection, textScaler: paragraph.textScaler,
      maxLines: paragraph.maxLines, ellipsis: paragraph.overflow == TextOverflow.ellipsis ? '\u2026' : null,
      locale: paragraph.locale, strutStyle: paragraph.strutStyle,
      textWidthBasis: paragraph.textWidthBasis, textHeightBehavior: paragraph.textHeightBehavior);
    final metrics = <Map<String, double>>[];
    var matches = false;
    try {
      painter.layout(minWidth: paragraph.constraints.minWidth, maxWidth: paragraph.constraints.maxWidth);
      final lines = painter.computeLineMetrics();
      matches = actual != null && lines.isNotEmpty &&
        (painter.height - paragraph.size.height).abs() < .05 &&
        (lines.first.baseline - actual).abs() < .05;
      if (matches) {
        for (final line in lines) {
          metrics.add({'baseline': at.dy + line.baseline * dy, 'ascent': line.ascent * dy,
            'descent': line.descent * dy, 'height': line.height * dy, 'width': line.width * dy});
        }
      }
    } finally { painter.dispose(); }
    final style = paragraph.text.style;
    final json = jsonEncode({'pid': pid, 'viewport': viewport, 'renderer': 'flutter',
      'fixture': _fixture, 'focused': _focus.hasFocus, 'text': paragraph.text.toPlainText(),
      'title': box(paragraph), 'action': box(action), 'firstBaseline': actual == null ? null : at.dy + actual * dy,
      'requestedFamily': style?.fontFamily, 'requestedWeight': style?.fontWeight?.value,
      'requestedFontSize': style?.fontSize, 'requestedHeight': style?.height,
      'lineMetricsCrossCheck': matches, 'lineMetrics': metrics});
    final tmp = await File('${result.path}.tmp').writeAsString(json, flush: true);
    await tmp.rename(result.path);
  }

  @override
  Widget build(BuildContext context) => DetailLayout(
    seed: 'film-tv',
    backdrop: Image(image: _art, fit: BoxFit.cover, alignment: Alignment.topRight),
    info: Text(_title, key: _titleKey, maxLines: 2, overflow: TextOverflow.ellipsis,
      style: DefaultTextStyle.of(context).style.merge(VText.titleFor(_title))),
    buttons: PillButton(key: _actionKey, focusNode: _focus, autofocus: true, label: _action, onPressed: () => _actions++),
    below: const [Padding(padding: EdgeInsets.only(left: VSpace.safeH),
      child: Text(_label, style: VText.body))],
  );

  @override
  void dispose() { _focus.dispose(); super.dispose(); }
}
