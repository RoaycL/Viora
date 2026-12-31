#if VIORA_ENGINE
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using uniffi.viora_engine;
using Viora.WinUI.EngineTrial;
using Windows.Foundation;

namespace Viora.WinUI.Mpv;

/// <summary>Playback menus, sliders, source drawer and episode strip.</summary>
internal sealed partial class MpvPlayerPage
{
    /// <summary>A setting row: its name, the current value at the end, and a submenu of values.</summary>
    private static PlayerMenuItem Sub(string name, string icon, string value, string title, Func<IReadOnlyList<PlayerMenuItem>> items) =>
        PlayerMenuItem.Sub(name, icon, title, items) with { Value = value };

    // Keyboard shortcuts can open a menu while a slider still owns the overlay.
    private bool PrepareMenu()
    {
        if (_closed || _mini || !IsLoaded) return false;
        CancelGestures();
        _adjuster?.Finish();
        if (_panel is PlayerSourcesPanel) ClosePanel();
        ShowOsd();
        ShowVolumePop(false);
        return true;
    }

    private void OpenMenu(string title, Func<IReadOnlyList<PlayerMenuItem>> items, Rect at, bool keyboard = false)
    {
        if (!PrepareMenu()) return;
        _menuKeyboard = keyboard;
        // Leave space for the current HDR brightness, track label and submenu arrow.
        _menu.Open(title, items, at, keyboard, width: 400);
    }

    private bool _menuKeyboard;

    /// <summary>Where a menu opens when no button did: a third down the middle.</summary>
    private Rect Center => new(_design.Width / 2, _design.Height / 3, 0, 0);

    /// <summary>Opens a menu over its bar button, which stays marked while the menu is open.</summary>
    private void OpenOver(PlayerUi.IconButton button, Action<Rect> open)
    {
        if (!PrepareMenu()) return;
        MarkOpen(null);
        open(Over(button));
        if (_menu.IsOpen) MarkOpen(button);
    }

    private PlayerUi.IconButton? _openButton;

    private void MarkOpen(PlayerUi.IconButton? button)
    {
        _openButton?.Select(false);
        _openButton = button;
        button?.Select(true);
    }

    // ---- 播放设置 ----

    private void OpenMoreMenu(Rect? at = null, bool keyboard = false)
    {
        if (at is { } point)
        {
            if (PrepareMenu()) { MarkOpen(null); Open(point); }
        }
        else OpenOver(_moreButton, Open);
        void Open(Rect where) => _menu.OpenPanel(new PlayerControlPanel(MorePanel), where, keyboard, width: 580);
    }

    /// <summary>
    /// Everything without a bar button of its own, on one panel: the values inline, what needs a list
    /// or a page as tiles at the end.
    /// </summary>
    private void MorePanel(PlayerControlPanel p)
    {
        p.Header("播放设置", DecoderStatus() + (PlayerSleep.Active ? $" · 睡眠定时：{PlayerSleep.Label}" : ""));
        void Pick(string label, params (string Text, bool On, Action Run)[] options) =>
            p.Segments(label, options.Select(o => new PlayerControlPanel.Segment(o.Text, o.On, () => { o.Run(); p.Refresh(); })).ToArray());
        Pick("画面比例", Fits.Select((name, i) => (name, i == _fit, (Action)(() => SetFit(i)))).ToArray());
        if (_context is not null)
        {
            var skips = _prefs.Skips;
            Pick("跳过片头", Modes("自动跳过", skips.Intro, m => skips with { Intro = m }));
            Pick("跳过片尾", Modes(IsEpisode ? "自动下一集" : "自动跳过", skips.Credits, m => skips with { Credits = m }));
        }
        Pick("解码方式", ("硬解优先", _prefs.HardwareDecoding, ToggleDecoding), ("仅软解", !_prefs.HardwareDecoding, ToggleDecoding));
        Pick("睡眠定时", [("关", !PlayerSleep.Active, () => { PlayerSleep.Clear(); _sleepStopped = false; Toast("已关闭睡眠定时"); }),
            ("播完", PlayerSleep.EndOfItem, () =>
            {
                PlayerSleep.AfterItem();
                _sleepStopped = false;
                StopCountdown();
                Toast(IsEpisode ? "本集播完后停止，不自动播下一集" : "播完后停止");
            }),
            .. PlayerSleep.Presets.Select(m => ($"{m}分", PlayerSleep.Minutes == m, (Action)(() =>
            {
                PlayerSleep.In(m);
                _sleepStopped = false;
                Toast($"{m} 分钟后暂停播放");
            })))]);
        p.Divider();
        p.Caption("画面增强 · 下次打开播放器生效");
        foreach (var item in PictureItems())
            p.Toggle(item.Label, item.Detail, item.Ticked == true, () => { item.Run?.Invoke(); p.Refresh(); });
        p.Divider();

        void Beside(FrameworkElement at, string title, Func<IReadOnlyList<PlayerMenuItem>> items) => _menu.OpenBeside(at, title, items, _menuKeyboard, 400);
        Action<FrameworkElement> Leave(Action run) => _ => { _menu.CloseAll(); run(); };
        List<(string, Action<FrameworkElement>)> tiles = [];
        if (Chapters() is { Count: >= 2 }) tiles.Add(("章节", at => Beside(at, "章节", ChapterItems)));
        if (_context is { } title && _durationS > 0)
            tiles.Add(("片头片尾标记", at => Beside(at, $"片头片尾标记（{(IsEpisode ? $"第 {title.Item.SeasonNumber ?? 0} 季各集通用" : "这部电影")}）", MarkItems)));
        tiles.Add(("定位与复看", at => Beside(at, "定位与复看", ReviewItems)));
        if (_context is { Reopen: { } reopen } context && _engine.Record(context.ServerId)?.Lines is { Length: > 1 } lines)
        {
            var current = context.Playback.Session?.LineId;
            tiles.Add(("播放线路", at => Beside(at, "切换线路 · 仅本次播放", () => lines.Select(l => PlayerMenuItem.Option(
                l.Name + (l.LatencyMs is { } ms ? $" · {ms} ms" : ""), l.Id == current, () =>
                {
                    if (l.Id != current && ReferenceEquals(context, _context))
                        _ = HandOver(() => reopen(l.Id), sameTitle: true, notice: "正在切换播放线路…");
                }) with { ClosesAll = true }).ToList())));
        }
        if (IsEpisode) tiles.Add(("上一集", Leave(() => PlayNeighbour(-1))));
        tiles.Add(("快捷键", Leave(() => _ = ShowReviewDialog(shortcuts: true))));
        tiles.Add(("媒体信息", Leave(ToggleInfo)));
        p.Tiles(tiles);
    }

    private (string, bool, Action)[] Modes(string auto, SkipMode now, Func<SkipMode, SkipModes> with) =>
        new[] { (SkipMode.Auto, auto), (SkipMode.Button, "显示按钮"), (SkipMode.Off, "关闭") }
            .Select(m => (m.Item2, m.Item1 == now, (Action)(() => SetSkips(with(m.Item1))))).ToArray();

    /// <summary>The same setting as 设置 → 片头片尾, in force at once for what is playing.</summary>
    private void SetSkips(SkipModes modes)
    {
        try { _prefs.Skips = modes; }
        catch (EngineException e) { Toast("跳过设置未保存：" + EngineTrialSession.Describe(e)); return; }
        ShowSkip(null);
        _segmentSession?.Dispose();
        _segmentSession = modes.Session(_context?.Item);
        _segmentSession.SetSegments(_segments.ToArray());
    }

    private static readonly string[] Fits = ["适应", "填满", "拉伸"];
    private int _fit;

    private const string SharpScale = "mpv_scale", MapHdr = "mpv_tone-mapping";

    private IReadOnlyList<PlayerMenuItem> PictureItems() =>
    [
        Setting(AutoHdr, "自动切换 Windows HDR", "播放 HDR 时开启，结束后恢复原状态"),
        Setting(SuperResolution, "RTX 视频超分", "需 RTX 显卡及驱动支持，仅放大 SDR"),
        Setting(Interpolation, "时域插帧", "按屏幕刷新率补帧，运动时可能有重影"),
        Setting(SharpScale, "高质量放大", "放大时锐化细节，可能增加显卡负载"),
        Setting(MapHdr, "HDR 转 SDR · Möbius", "仅在 SDR 输出时压缩高光"),
    ];

    private PlayerMenuItem Setting(string key, string label, string detail)
    {
        var on = _engine.Local(key);
        return PlayerMenuItem.Option(label, on, () =>
        {
            try { _engine.SetLocal(key, !on); }
            catch (EngineException e)
            {
                Toast("画面设置未保存：" + EngineTrialSession.Describe(e));
                return;
            }
            var step = key switch
            {
                AvoidPeople => PlayStep.Mask, AutoHdr => PlayStep.Hdr, SuperResolution => PlayStep.Rtx,
                Interpolation => PlayStep.Interpolation, SharpScale => PlayStep.Scaling, _ => PlayStep.ToneMap,
            };
            _journal.Record(step, on ? PlayResult.Off : PlayResult.On);
            if (key == AvoidPeople)
            {
                _avoidPeople = !on;
                UpdateMask();
                Toast("AI 弹幕防遮挡" + (_avoidPeople ? "已开启" : "已关闭"));
            }
            else Toast($"{label}已{(on ? "关闭" : "开启")}，下次打开播放器生效", 4);
        }) with { Detail = detail };
    }

    // An option rejection identifies a specific filter. A generic runtime
    // shader error cannot identify the culprit, so don't erase other preferences.
    private void ResetPicture(MpvPlayer mpv)
    {
        if (!ReferenceEquals(_mpv, mpv) || !_enhanced) return;
        _enhanced = false;
        try
        {
            if (mpv.ScaleRejected) _engine.SetLocal(SharpScale, false);
            if (mpv.MappingRejected) _engine.SetLocal(MapHdr, false);
            if (!mpv.ScaleRejected && !mpv.MappingRejected && _interpolate)
            {
                _interpolate = false;
                _refreshFailed = !mpv.Interpolate(0);
                _journal.Record(PlayStep.Interpolation, _refreshFailed ? PlayResult.Failed : PlayResult.Fallback);
                Toast("画面增强异常，本次播放暂停插帧");
                return;
            }
            _journal.Record(PlayStep.Display, PlayResult.Rejected);
            Toast("播放器未能应用画面增强，请检查画质设置", 4);
        }
        catch (EngineException e) { Toast("画面增强无法使用，未能保存设置：" + EngineTrialSession.Describe(e)); }
    }

    private bool _enhanced;

    /// <summary>Whole picture with bars; filled and cropped; stretched.</summary>
    private void SetFit(int fit)
    {
        _fit = fit;
        _mpv?.Set("keepaspect", fit == 2 ? "no" : "yes");
        _mpv?.Set("panscan", fit == 1 ? "1" : "0");
        Toast("画面比例：" + Fits[fit]);
    }

    private string DecoderStatus() => (_loaded ? _mpv?.Get("hwdec-current") : null) switch
    {
        null or "" => "解码状态未知",
        "no" => "软解（CPU）",
        var hw => $"硬解 · {hw}",
    };

    private void ToggleDecoding()
    {
        var on = !_prefs.HardwareDecoding;
        if (_mpv?.Set("hwdec", on ? "auto-safe" : "no") != true)
        {
            MpvTrace.Write($"operation=hwdec preferHardware={on} outcome=rejected");
            Toast("播放器未能切换解码方式，已保留原设置");
            return;
        }
        try { _prefs.HardwareDecoding = on; }
        catch (EngineException e)
        {
            Toast("本次已切换，未能保存解码设置：" + EngineTrialSession.Describe(e));
            return;
        }
        Toast(on ? "已启用硬解优先，不支持时使用软解" : "已改为仅软解，4K 片源可能卡顿");
    }

    /// <summary>The server's chapters, else the file's own (a server may not have read them, a download has no server).</summary>
    private List<(double Start, string Name)> Chapters() => _chapters.Count >= 2 ? _chapters : _mpv?.Chapters() ?? [];

    private IReadOnlyList<PlayerMenuItem> ChapterItems()
    {
        var chapters = Chapters();
        var now = chapters.FindLastIndex(c => c.Start <= _positionS + 0.5);
        return chapters.Select((c, i) => PlayerMenuItem.Option(c.Name.Length == 0 ? $"第 {i + 1} 章" : c.Name, i == now, () => SeekTo(c.Start))
            with { Value = PlayerRules.Clock(c.Start) }).ToList();
    }

    // ---- 倍速 ----

    private void OpenRateMenu() => OpenOver(_rateButton, at => _menu.Open("倍速", RateItems, at, _menuKeyboard = false, width: 220));

    private IReadOnlyList<PlayerMenuItem> RateItems() => PlayerRules.Rates.Select(r =>
        PlayerMenuItem.Option($"{r.ToString("0.0#", System.Globalization.CultureInfo.InvariantCulture)}x", Math.Abs(_rate - r) < 0.001,
            () => { _rate = r; SetRate(r); })).ToList();

    // ---- 音轨 ----

    private void OpenAudioMenu(bool keyboard = false)
    {
        if (_mpv?.Tracks().Any(t => t.Type == "audio") != true) { Toast("没有可选的音轨"); return; }
        OpenOver(_audioButton, at => _menu.OpenPanel(new PlayerControlPanel(AudioPanel), at, keyboard, width: 480));
    }

    private AudioSelection? _pendingAudio;

    /// <summary>The 音轨 panel: tracks as cards, then 音画同步 as a stepper.</summary>
    private void AudioPanel(PlayerControlPanel p)
    {
        var tracks = _mpv?.Tracks().Where(t => t.Type == "audio").ToList() ?? [];
        var current = tracks.FirstOrDefault(t => t.Selected);
        p.Header("音轨", $"{tracks.Count} 条音轨{(current is null ? "" : " · 正在播放 " + TrackName(current))}");
        foreach (var t in tracks)
        {
            var meta = new List<string>();
            if (!string.IsNullOrWhiteSpace(t.Title) && !string.IsNullOrWhiteSpace(t.Language) && t.Language != "und") meta.Add(t.Language!);
            if (t.Channels is > 0 and var ch) meta.Add(ch switch { 1 => "单声道", 2 => "立体声", 6 => "5.1", 8 => "7.1", _ => $"{ch} 声道" });
            if (t.External) meta.Add("外挂");
            p.Choice(TrackName(t), string.Join(" · ", meta), t.Codec?.ToUpperInvariant(), t.Id == current?.Id, () => PickAudio(t.Id));
        }
        p.Divider();
        var spec = AdjustSpec.AudioDelay;
        var delay = _mpv?.GetDouble("audio-delay");
        void Delay(double seconds)
        {
            var v = spec.Snap(seconds);
            if (_mpv is not { } player || !SetAudioDelay(player, v))
            {
                Toast("音画同步调整未生效，请重试");
            }
            else
            {
                try { _prefs.AudioDelayMs = (int)Math.Round(v * 1000); }
                catch (EngineException e) { Toast("本次调整已生效，未能保存：" + EngineTrialSession.Describe(e)); }
            }
            p.Refresh();
        }
        p.Stepper("音画同步", delay is { } d ? PlayerRules.AudioDelay(d) : "暂不可用",
            way => Delay((delay ?? 0) + way * spec.Fine), () => Delay(0));
    }

    private static bool SetAudioDelay(MpvPlayer player, double seconds)
    {
        if (AudioSelection.ApplyDelay(seconds, v => player.Set("audio-delay", Number(v)),
            () => player.GetDouble("audio-delay"))) return true;
        AppLog.Write("operation=playback stage=audioDelay outcome=unconfirmed");
        return false;
    }

    private void PickAudio(long id, bool announce = false, bool remember = true)
    {
        if (!_loaded || _mpv?.SelectAudio(id) != true)
        {
            AppLog.Write($"operation=playback stage=selectAudio outcome=rejected track={id}");
            _journal.Record(PlayStep.Audio, PlayResult.Rejected);
            Toast("切换音轨失败");
            return;
        }
        _pendingAudio = new(id, Environment.TickCount64, announce, remember);
        CheckAudioSelection();
    }

    // Check immediately, then only while a request is pending on the existing 250 ms UI tick.
    private void CheckAudioSelection()
    {
        if (_pendingAudio is not { } pending || !_loaded || _mpv is not { } player) return;
        if (pending.Confirmed(player.Tracks()) is { } track)
        {
            _journal.Record(PlayStep.Audio, PlayResult.Confirmed, Environment.TickCount64 - pending.Started);
            if (pending.Remember) _subtitles.RememberAudio(track);
            if (pending.Announce) Toast("音轨：" + track.Label);
        }
        else
        {
            if (!pending.Expired(Environment.TickCount64)) return;
            _journal.Record(PlayStep.Audio, PlayResult.Timeout, Environment.TickCount64 - pending.Started);
            AppLog.Write($"operation=playback stage=selectAudio outcome=unconfirmed track={pending.Id}");
            Toast("未能确认音轨切换，已保留原有偏好");
        }
        _pendingAudio = null;
        _menu.RefreshPanel(AudioPanel);
    }

    private void CycleAudio()
    {
        var tracks = _mpv?.Tracks().Where(t => t.Type == "audio").ToList() ?? [];
        if (tracks.Count == 0) return;
        var index = tracks.FindIndex(t => _pendingAudio is { } pending ? t.Id == pending.Id : t.Selected);
        PickAudio(tracks[(index + 1) % tracks.Count].Id, announce: true);
    }

    // ---- 字幕 ----

    /// <summary>The 字幕 panel: tracks as cards on top, then every setting inline, over the 字幕 button.</summary>
    private void OpenSubtitleMenu(bool keyboard = false)
    {
        OpenOver(_subtitleButton, at => _menu.OpenPanel(new PlayerControlPanel(SubtitlePanel), at, keyboard, width: 500));
    }

    private double _subtitleDelay, _secondDelay;

    private void SubtitlePanel(PlayerControlPanel p)
    {
        var tracks = _mpv?.Tracks().Where(t => t.Type == "sub").ToList() ?? [];
        var (now, second) = _mpv?.Subtitles ?? default;
        void Then(Action change) { change(); p.Refresh(); }

        var current = tracks.FirstOrDefault(t => t.Id == now);
        p.Header("字幕", tracks.Count == 0 ? "这个视频没有字幕" : $"{tracks.Count} 条字幕 · {(current is null ? "主字幕已关闭" : "主字幕 " + TrackName(current))}",
            _context is null ? null : "在线搜索", PlayerIcons.TravelExplore, at => _menu.OpenBeside(at, "在线搜索字幕", () =>
            [
                new("中文字幕", PlayerIcons.Translate, () => _ = SearchSubtitles(SubtitleLanguage.Chinese, "中文")) { ClosesAll = true },
                new("英文字幕", PlayerIcons.Translate, () => _ = SearchSubtitles(SubtitleLanguage.English, "英文")) { ClosesAll = true },
            ]));
        p.Choice("关闭全部字幕", "同时关闭主字幕和副字幕", null, now is null && second is null, () => Then(() => PickSubtitle(null)));
        if (second is not null && TranslationText is null)
            p.Choice("仅显示副字幕", "关闭主字幕，保留副字幕", null, now is null, () => Then(() => PickSubtitle(null, keepSecond: true)));
        foreach (var t in tracks)
            p.Choice(TrackName(t), (t.Id == second ? "副字幕 · " : "") + TrackMeta(t), CodecTag(t.Codec), t.Id == now, () => Then(() => PickSubtitle(t.Id)));

        p.Divider();
        p.Link("副字幕", TranslationText is not null ? "AI 翻译" : tracks.FirstOrDefault(t => t.Id == second) is { } s2 ? TrackName(s2) : "关",
            at => _menu.OpenBeside(at, "副字幕 · 仅支持与主字幕不同的文字轨道", () =>
            [
                PlayerMenuItem.Option("关闭副字幕", second is null && TranslationText is null, () => PickSubtitle(null, true)),
                .. tracks.Where(t => t.IsText && t.Id != now).Select(t => PlayerMenuItem.Option(TrackName(t), t.Id == second && TranslationText is null, () => PickSubtitle(t.Id, true))),
            ]));
        p.Link("导入字幕文件", "本机", at => _menu.OpenBeside(at, "选择本机字幕", () =>
        [
            new("设为主字幕", PlayerIcons.Subtitles, () => _ = ImportLocalSubtitle(false)) { ClosesAll = true },
            new("设为副字幕", PlayerIcons.SubtitlesOutlined, () => _ = ImportLocalSubtitle(true)) { ClosesAll = true },
        ]));
        TranslationMenu(p);
        p.Divider();
        PlayerControlPanel.Segment[] Values((double, string)[] options, double value, Action<double> write, Func<string, string>? text = null) =>
            options.Select(o => new PlayerControlPanel.Segment(text?.Invoke(o.Item2) ?? o.Item2, o.Item1 == value, () => Then(() => write(o.Item1)))).ToArray();
        p.Segments("主字幕大小", Values(PlayerPreferences.SubtitleScales, _prefs.SubtitleScale, v => { _prefs.SubtitleScale = v; StyleSubtitles(); }));
        p.Segments("副字幕大小", Values(PlayerPreferences.SubtitleScales, _prefs.SecondSubtitleScale, v => { _prefs.SecondSubtitleScale = v; StyleSubtitles(); }));
        p.Slider("双语间距", 0, 8, 0.5, _prefs.SubtitleGap, v => v == 0 ? "默认" : $"{v:0.#}%",
            v => { _subtitleGap = v; PlaceSubtitles(); },
            v => { _prefs.SubtitleGap = _subtitleGap = v; PlaceSubtitles(); });
        var look = _prefs.SubtitleLook;
        void Use(SubtitleLook next) => Then(() => { _prefs.SubtitleLook = next; StyleSubtitles(); });
        p.Swatches("颜色", SubtitleLook.Colors.Select(o => (o.Item1, o.Item2, o.Item1 == look.Color, (Action)(() => Use(look with { Color = o.Item1 })))).ToList());
        p.Segments("边框", SubtitleLook.Edges.Select(o => new PlayerControlPanel.Segment(o.Item2, o.Item1 == look.Edge, () => Use(look with { Edge = o.Item1 }))).ToArray());
        if (look.Edge != "box")
            p.Segments(look.Edge == "shadow" ? "阴影" : "粗细",
                SubtitleLook.Outlines.Select(o => new PlayerControlPanel.Segment(o.Item2, o.Item1 == look.Outline, () => Use(look with { Outline = o.Item1 }))).ToArray());
        p.Slider("位置", 0, 60, 1, Math.Clamp(100 - _prefs.SubtitlePosition, 0, 60), v => v == 0 ? "默认" : $"上移 {Math.Round(v)}%",
            v => { _subtitlePosition = 100 - (int)Math.Round(v); PlaceSubtitles(); },
            v =>
            {
                _prefs.SubtitlePosition = _subtitlePosition = 100 - (int)Math.Round(v);
                PlaceSubtitles();
            });
        p.Stepper("主字幕延迟", PlayerRules.Shift(_subtitleDelay, "推后", "提前"),
            way => Then(() => SetSubtitleDelay(_subtitleDelay + way * 0.1)), () => Then(() => SetSubtitleDelay(0)));
        if (TranslationText is null)
            p.Stepper("副字幕延迟", PlayerRules.Shift(_secondDelay, "推后", "提前"),
                way => Then(() => SetSubtitleDelay(_secondDelay + way * 0.1, true)), () => Then(() => SetSubtitleDelay(0, true)));
        p.Divider();
        p.Header("HDR 字幕亮度", _graphicRejected ? "图形字幕调节不可用 · 保留原样" : OutputIsHdr ? "HDR10 输出 · 左侧文字预览亮度" : "SDR 输出 · 仅预览，切至 HDR10 后生效",
            "重置", null, _ => Then(() => { _prefs.ResetSubtitleBrightness(); StyleSubtitles(); }));
        void Light(string title, double gain, Action<double> save, uint color) =>
            p.Segments(title, Values(PlayerPreferences.HdrBrightness, gain,
                v => { save(v); StyleSubtitles(); }, label => label.Replace("（原样）", "")), SubtitleExposure.Tint(color, gain));
        Light("文字字幕", _prefs.HdrSubtitleBrightness, v => _prefs.HdrSubtitleBrightness = v, look.Color);
        Light("图形字幕", _prefs.HdrGraphicBrightness, v => _prefs.HdrGraphicBrightness = v, 0xFFFFFFFF);
        Light("翻译副字幕", _prefs.HdrTranslationBrightness, v => _prefs.HdrTranslationBrightness = v, look.Color);
    }

    private static string TrackName(MpvTrack t) =>
        !string.IsNullOrWhiteSpace(t.Title) ? t.Title!.Trim()
        : !string.IsNullOrWhiteSpace(t.Language) && t.Language != "und" ? t.Language!
        : $"轨道 {t.Id}";

    private static string TrackMeta(MpvTrack t)
    {
        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(t.Title) && !string.IsNullOrWhiteSpace(t.Language) && t.Language != "und") parts.Add(t.Language!);
        parts.Add(t.External ? "外挂" : "内嵌");
        if (!t.IsText) parts.Add("图形字幕");
        return string.Join(" · ", parts);
    }

    private static string? CodecTag(string? codec) => codec?.ToLowerInvariant() switch
    {
        null or "" => null,
        "subrip" or "srt" => "SRT",
        "ass" or "ssa" => "ASS",
        "webvtt" => "VTT",
        "hdmv_pgs_subtitle" => "PGS",
        "dvd_subtitle" => "VobSub",
        "dvb_subtitle" => "DVB",
        "mov_text" => "TX3G",
        var other => other.ToUpperInvariant(),
    };

    private bool PickSubtitle(long? id, bool secondary = false, bool keepSecond = false)
    {
        if (_closed || !_loaded || _mpv is not { } mpv) return false;
        _subtitleRequest++;
        var tracks = mpv.Tracks().Where(t => t.Type == "sub").ToList();
        var target = tracks.FirstOrDefault(t => t.Id == id);
        if (id is not null && target is null) { Toast("这条字幕已不可用，请重新选择"); return false; }
        var current = mpv.Subtitles;
        if (secondary && target is not null)
        {
            if (!target.IsText) { Toast("图形字幕不能作为副字幕"); return false; }
            if (current.Main == id) { Toast("副字幕不能和主字幕相同"); return false; }
        }
        var next = keepSecond ? current with { Main = null }
            : secondary ? current with { Second = id }
            : new SubtitlePair(id, id is null || id == current.Second ? null : current.Second);
        if (!next.Apply(() => mpv.Subtitles, mpv.Set))
        {
            _journal.Record(PlayStep.Subtitle, PlayResult.Rejected);
            Toast("播放器未能切换字幕，请重新选择");
            return false;
        }
        StopTranslation();
        _journal.Record(PlayStep.Subtitle, next.Main is null && next.Second is null ? PlayResult.Off : PlayResult.Confirmed);
        _subtitles.Remember(tracks.FirstOrDefault(t => t.Id == next.Main), tracks.FirstOrDefault(t => t.Id == next.Second));
        StyleSubtitles();
        return true;
    }

    private void CycleSubtitle()
    {
        var tracks = _mpv?.Tracks().Where(t => t.Type == "sub").ToList() ?? [];
        var main = _mpv?.Subtitles.Main;
        var at = tracks.FindIndex(t => t.Id == main) + 1;
        var next = at < tracks.Count ? tracks[at] : null;
        if (PickSubtitle(next?.Id)) Toast("字幕：" + (next?.Label ?? "关闭"));
    }

    private bool SetSubtitleDelay(double seconds, bool secondary = false)
    {
        var value = Math.Round(Math.Clamp(seconds, -10, 10), 2);
        if (_mpv?.Set(secondary ? "secondary-sub-delay" : "sub-delay", Number(value)) != true)
        {
            Toast("播放器未能调整字幕延迟");
            return false;
        }
        if (secondary) _secondDelay = value;
        else _subtitleDelay = value;
        return true;
    }

    private void ShiftSubtitle(double by)
    {
        if (SetSubtitleDelay(_subtitleDelay + by))
            Toast("字幕延迟：" + PlayerRules.Shift(_subtitleDelay, "推后", "提前"));
    }

    /// <summary>Only the latest search or manual selection may update the active file.</summary>
    private async Task SearchSubtitles(SubtitleLanguage language, string name)
    {
        if (!_loaded || _context is not { } context) return;
        var request = ++_subtitleRequest;
        bool Same() => !_closed && _loaded && request == _subtitleRequest && ReferenceEquals(_context, context);
        Toast($"正在搜索{name}字幕…", 30);
        try
        {
            var found = await context.Subtitles(language);
            if (!Same()) return;
            if (found.Labels.Count == 0)
            {
                Toast(found.Errors.Count > 0 ? "搜索字幕失败：" + string.Join("；", found.Errors)
                    : found.Denied ? "当前账号没有字幕管理权限：请在服务器的用户设置里允许管理字幕" : $"没有找到{name}字幕", 4);
                return;
            }
            Toast(found.Errors.Count > 0 ? string.Join("；", found.Errors) : $"找到 {found.Labels.Count} 条{name}字幕");
            OpenMenu($"{name}字幕 · {found.Labels.Count} 个结果",
                () => found.Labels.Select((label, i) => PlayerMenuItem.Sub(label, PlayerIcons.ClosedCaptionOutlined, "将字幕添加到", () =>
                [
                    new("设为主字幕", PlayerIcons.Subtitles, () => _ = Use(found, i, false)) { ClosesAll = true },
                    new("设为副字幕", PlayerIcons.SubtitlesOutlined, () => _ = Use(found, i, true)) { ClosesAll = true },
                ])).ToList(),
                Over(_subtitleButton));
        }
        catch (Exception e) when (e is not OutOfMemoryException) { if (Same()) Toast("搜索字幕失败：" + EngineTrialSession.Describe(e), 4); }

        async Task Use(ServerOnlineSubtitles found, int index, bool secondary)
        {
            if (!Same()) return;
            var download = ++_subtitleRequest;
            bool Current() => !_closed && _loaded && download == _subtitleRequest && ReferenceEquals(_context, context);
            Toast("正在下载字幕…", 30);
            try
            {
                var path = await found.Download(index);
                if (!Current() || _mpv is null) return;
                if (path is null)
                {
                    Toast("字幕已下载到服务器，重新打开播放后可在字幕菜单里选择", 4);
                    return;
                }
                await ImportSubtitle(path, found.Labels[index], language == SubtitleLanguage.Chinese ? "zh" : "en", secondary, download);
            }
            catch (Exception e) when (e is not OutOfMemoryException) { if (Current()) Toast("下载字幕失败：" + EngineTrialSession.Describe(e), 4); }
        }
    }

    private async Task ImportLocalSubtitle(bool secondary)
    {
        if (_dialog || _closed || !_loaded || _switching || !IsLoaded) return;
        int request = ++_subtitleRequest;
        CancelGestures();
        _dialog = true;
        try
        {
            ShowPointer(true);
            var picker = new Microsoft.Windows.Storage.Pickers.FileOpenPicker(_host.Window.Id) { CommitButtonText = "载入字幕" };
            foreach (string extension in new[] { ".srt", ".vtt", ".ass", ".ssa" }) picker.FileTypeFilter.Add(extension);
            var file = await picker.PickSingleFileAsync();
            if (file is null || _closed || request != _subtitleRequest || !_loaded || _switching) return;
            var name = System.IO.Path.GetFileName(file.Path);
            await ImportSubtitle(file.Path, name, "und", secondary, request);
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            if (_closed || request != _subtitleRequest) return;
            AppLog.Write($"operation=playback stage=subtitleFile outcome=failed errorCode={e.GetType().Name}");
            Toast("无法载入字幕文件，请检查格式和读取权限");
        }
        finally
        {
            _dialog = false;
            if (!_closed && IsLoaded) Focus(FocusState.Programmatic);
        }
    }

    private async Task<bool> ImportSubtitle(string path, string label, string language, bool secondary, int request)
    {
        if (_mpv is not { } mpv) return false;
        bool Same() => !_closed && _loaded && request == _subtitleRequest && ReferenceEquals(mpv, _mpv);
        if (!Same()) return false;
        var id = mpv.ExternalSubtitle(path);
        if (id is null)
        {
            try
            {
                _subtitles.ImportStarted();
                var accepted = await mpv.AddSubtitle(path, label, language).WaitAsync(TimeSpan.FromSeconds(15));
                if (!Same()) return false;
                if (!accepted || (id = mpv.ExternalSubtitle(path)) is null)
                {
                    Toast("播放器未能加载这条字幕，请检查格式或换一条", 4);
                    return false;
                }
            }
            catch (TimeoutException)
            {
                if (Same()) Toast("加载字幕超时，原字幕保持不变", 4);
                return false;
            }
        }
        if (!PickSubtitle(id, secondary)) return false;
        Toast((secondary ? "已加载副字幕：" : "已加载主字幕：") + label);
        return true;
    }

    // ---- 弹幕 ----

    private bool CanLoadSavedComments => _danmakuTrack is null && _context is { } context &&
        EngineTrialSession.HasComments(context.Playback);

    private string DanmakuStatus => _comments.Loading ? _comments.Status!
        : _danmakuTrack is { } track ? $"{(DanmakuOn ? "开" : "关")} · {track.Comments.Length} 条"
        : CanLoadSavedComments ? "离线弹幕 · 关"
        : !_engine.DanmakuReady ? "未配置服务器" : _comments.Status ?? "未加载";

    private void OpenDanmakuMenu(bool keyboard = false)
    {
        if (_context is null) return;
        if (!_engine.DanmakuReady && _danmakuTrack is null && !CanLoadSavedComments) { Toast("还没有配置弹幕服务器：设置 → 弹幕"); return; }
        OpenOver(_danmakuSetup, at => _menu.OpenPanel(new PlayerControlPanel(DanmakuPanel), at, keyboard, width: 500));
    }

    /// <summary>The 弹幕 panel: on/off, the look inline, the time shift as a stepper, then finding other comments.</summary>
    private void DanmakuPanel(PlayerControlPanel p)
    {
        if (_context is not { } context) return;
        var target = VioraEngineMethods.DanmakuTarget(context.ServerId, context.Item);
        var status = _comments.Status is { } note ? $" · {note}" : "";
        p.Header("弹幕", _danmakuTrack is { } track ? $"{track.Source} · {track.Comments.Length} 条{status}" : DanmakuStatus);
        if (_comments.RetryKeys is { Length: > 0 } retry)
            p.Command(PlayerIcons.Refresh, $"只重试失败的弹幕源（{retry.Length}）", _button =>
            {
                if (!ReferenceEquals(retry, _comments.RetryKeys)) return;
                _menu.CloseAll();
                _ = LoadDanmaku(context, target, () => _engine.MatchDanmaku(target, retry: retry), announce: true);
            }, opens: false);
        if (_danmakuTrack is not null) p.Toggle("显示弹幕", null, DanmakuOn, () => { ToggleDanmaku(); p.Refresh(); });
        else if (CanLoadSavedComments && !_comments.Loading)
            p.Command(PlayerIcons.Refresh, "显示离线弹幕", _ => { _menu.CloseAll(); ToggleDanmaku(); }, opens: false);
        var avoid = Setting(AvoidPeople, "AI 弹幕防遮挡", "本机识别画面中的人物，不上传画面");
        p.Toggle(avoid.Label, avoid.Detail, avoid.Ticked == true, () => { avoid.Run?.Invoke(); p.Refresh(); });
        p.Divider();
        void Style((double, string)[] options, double value, Action<double> write, string label) =>
            p.Segments(label, options.Select(o => new PlayerControlPanel.Segment(o.Item2, o.Item1 == value, () =>
            {
                write(o.Item1);
                ApplyDanmakuStyle();
                p.Refresh();
            })).ToArray());
        Style(PlayerPreferences.DanmakuAreas, _prefs.DanmakuArea, v => _prefs.DanmakuArea = v, "显示区域");
        Style(PlayerPreferences.DanmakuFonts, _prefs.DanmakuFont, v => _prefs.DanmakuFont = v, "字号");
        Style(PlayerPreferences.DanmakuOpacities, _prefs.DanmakuOpacity, v => _prefs.DanmakuOpacity = v, "不透明度");
        Style(PlayerPreferences.DanmakuSpeeds, _prefs.DanmakuSpeed, v => _prefs.DanmakuSpeed = v, "滚动速度");
        var spec = AdjustSpec.DanmakuShift;
        void Shift(double seconds)
        {
            _danmaku.ShiftMs = (long)Math.Round(spec.Snap(seconds) * 1000);
            _engine.SetDanmakuShift(target, _danmaku.ShiftMs);
            p.Refresh();
        }
        p.Stepper("时间偏移", PlayerRules.Shift(_danmaku.ShiftMs / 1000.0, "延后", "提前"), way => Shift(_danmaku.ShiftMs / 1000.0 + way * spec.Fine), () => Shift(0));
        p.Divider();
        if (!_engine.DanmakuReady) return;
        p.Command(PlayerIcons.Search, $"搜索「{target.Title}」并选择", at => { _menu.CloseAll(); _ = SearchDanmaku(context, target, target.Title); });
        p.Command(PlayerIcons.Keyboard, "按关键词搜索…", at => { _menu.CloseAll(); _ = AskDanmakuKeyword(context, target); });
        p.Command(PlayerIcons.Refresh, "重新自动匹配", at => { _menu.CloseAll(); _ = LoadDanmaku(context, target, () => _engine.MatchDanmaku(target, ignoreChoice: true), announce: true); }, opens: false);
    }

    private async Task AskDanmakuKeyword(PlayerContext context, DanmakuTarget target)
    {
        var box = new TextBox { Text = target.Title, PlaceholderText = "输入作品名，比如中文名或别名" };
        box.SelectAll();
        var dialog = PlayerUi.Dress(new ContentDialog
        {
            Title = "搜索弹幕", Content = box, PrimaryButtonText = "搜索", CloseButtonText = "取消", DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot, RequestedTheme = ElementTheme.Dark,
        });
        CancelGestures();
        _dialog = true;
        ShowPointer(true);
        try
        {
            if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            if (!_closed && IsLoaded) Toast("搜索弹幕失败：" + EngineTrialSession.Describe(e));
            return;
        }
        finally
        {
            _dialog = false;
            if (!_closed && IsLoaded) Focus(FocusState.Programmatic);
        }
        if (!_closed && box.Text.Trim() is { Length: > 0 } keyword && ReferenceEquals(_context, context)) await SearchDanmaku(context, target, keyword);
    }

    /// <summary>Works first, then the picked work's episodes; the season's other episodes follow the pick.</summary>
    private async Task SearchDanmaku(PlayerContext context, DanmakuTarget target, string keyword)
    {
        int search = ++_danmakuSearch;
        bool Same() => !_closed && search == _danmakuSearch && ReferenceEquals(_context, context);
        Toast($"正在搜索弹幕「{keyword}」…", 30);
        try
        {
            var works = await _engine.DanmakuFind(target, keyword);
            if (!Same()) return;
            if (works.Length == 0) { Toast($"没有搜到「{keyword}」的弹幕"); return; }
            Toast($"找到 {works.Length} 个作品");
            OpenMenu($"选择作品 · {works.Length} 个结果", () => works.Take(40).Select(w => new PlayerMenuItem(
                    w.EpisodeCount is { } n ? $"{w.Title} · {n} 集" : w.Title, PlayerIcons.MovieFilterOutlined, () => _ = Pick(w)) { ClosesAll = true }).ToList(),
                Over(_danmakuSetup));
        }
        catch (Exception e) when (e is not OutOfMemoryException) { if (Same()) Toast("搜索弹幕失败：" + EngineTrialSession.Describe(e), 4); }

        async Task Pick(DanmakuAnime work)
        {
            try
            {
                var episodes = await _engine.DanmakuEpisodesOf(work);
                if (!Same()) return;
                if (episodes.Length == 0) { Toast("这个作品没有可用的集"); return; }
                void Load(int i)
                {
                    if (!Same()) return;
                    _ = LoadDanmaku(context, target, () => _engine.DownloadDanmaku(work, episodes[i]), announce: true,
                        shift => _engine.RememberDanmaku(target, work, episodes[i], i, shift));
                }
                if (episodes.Length == 1) { Load(0); return; }
                OpenMenu($"选择集 · {work.Title}", () => episodes.Select((e, i) => PlayerMenuItem.Option(
                    e.Title, target.Episode is { } n && e.Number == n, () => Load(i)) with { ClosesAll = true }).ToList(),
                    Over(_danmakuSetup));
            }
            catch (Exception e) when (e is not OutOfMemoryException) { if (Same()) Toast("获取集列表失败：" + EngineTrialSession.Describe(e), 4); }
        }
    }

    // ---- 片头片尾标记 ----

    private IReadOnlyList<PlayerMenuItem> MarkItems()
    {
        if (_context is null) return [];
        long at = (long)(_positionS * 1000), length = (long)(_durationS * 1000);
        static string C(long ms) => PlayerRules.Clock(ms / 1000.0);
        static string From(SkipSegment s) => s.Provider == "manual" ? "手动标记" : "来自" + PlayerRules.ProviderName(s.Provider);
        var m = _mark;
        var intro = _segments.FirstOrDefault(s => s.Kind == SegmentType.Intro);
        var credits = _segments.FirstOrDefault(s => s.Kind == SegmentType.Credits);
        var items = new List<PlayerMenuItem>
        {
            new($"片头到这里结束（{C(at)}）", PlayerIcons.FirstPage, () =>
            {
                if (at <= (m.IntroStartMs ?? 0)) Toast("片头结束要在片头开始之后");
                else Save(m with { IntroEndMs = at }, $"片头 {C(m.IntroStartMs ?? 0)}–{C(at)}");
            }) { Detail = intro is null ? "现在：没有片头" : $"现在：片头 {C(intro.StartMs)}–{C(intro.EndMs)}（{From(intro)}）" },
            new($"片头从这里开始（{C(at)}）", PlayerIcons.FirstPage, () =>
            {
                // Some shows open with a scene before the 片头: an end before the new start no longer holds.
                var next = m.IntroEndMs is { } end && end <= at ? new ManualMark(at, null, m.CreditsFromEndMs) : m with { IntroStartMs = at };
                Save(next, $"片头从 {C(at)} 开始{(next.IntroEndMs is null ? "，请再标记片头结束" : "")}");
            }) { Detail = m.IntroStartMs is { } start ? $"手动标记的片头现在从 {C(start)} 开始" : "手动标记的片头默认从 00:00 开始" },
            new($"片尾从这里开始（{C(at)}）", PlayerIcons.LastPage, () =>
            {
                if (at >= length || m.IntroEndMs is { } end && at <= end) Toast("片尾开始要在片头之后、结尾之前");
                else Save(m with { CreditsFromEndMs = length - at }, $"片尾从结尾前 {C(length - at)} 开始");
            }) { Detail = credits is null ? "现在：没有片尾" : $"现在：片尾从 {C(credits.StartMs)} 开始，结尾前 {C(length - credits.StartMs)}（{From(credits)}）" },
        };
        if (m.IntroEndMs is not null || m.IntroStartMs is not null)
            items.Add(new("清除片头标记", PlayerIcons.BackspaceOutlined, () => Save(m with { IntroStartMs = null, IntroEndMs = null }, "已清除片头标记"))
                { Detail = $"手动标记：{C(m.IntroStartMs ?? 0)}–{(m.IntroEndMs is { } e ? C(e) : "未标结束")}" });
        items.Add(PlayerMenuItem.Sub("片头固定为开头 N 秒", PlayerIcons.FirstPage, "片头固定为开头多少秒", () => new long[] { 30, 45, 60, 75, 90, 105, 120, 150, 180 }
                .Select(s => PlayerMenuItem.Option($"{s} 秒", _mark.IntroEndMs == s * 1000 && (_mark.IntroStartMs ?? 0) == 0,
                    () => Save(new ManualMark(null, s * 1000, _mark.CreditsFromEndMs), $"片头 00:00–{C(s * 1000)}")) with { Value = "跳到 " + C(s * 1000) }).ToList(),
            m.IntroEndMs is { } fixedEnd && (m.IntroStartMs ?? 0) == 0 ? $"现在：开头 {fixedEnd / 1000} 秒" : "不用播放到那里，直接选秒数"));
        items.Add(PlayerMenuItem.Sub("片尾固定为结尾 N 秒", PlayerIcons.LastPage, "片尾固定为结尾多少秒", () => new long[] { 30, 60, 90, 120, 150, 180, 240, 300 }
                .Select(s => PlayerMenuItem.Option($"{s} 秒", _mark.CreditsFromEndMs == s * 1000,
                    () => Save(_mark with { CreditsFromEndMs = s * 1000 }, $"片尾从结尾前 {C(s * 1000)} 开始"))).ToList(),
            m.CreditsFromEndMs is { } tail ? $"现在：结尾 {tail / 1000} 秒" : "不用播放到那里，直接选秒数"));
        if (m.CreditsFromEndMs is { } fromEnd)
            items.Add(new("清除片尾标记", PlayerIcons.BackspaceOutlined, () => Save(m with { CreditsFromEndMs = null }, "已清除片尾标记")) { Detail = $"手动标记：结尾前 {C(fromEnd)}" });
        return items;

        void Save(ManualMark mark, string what)
        {
            if (_context is not { } context) return;
            _mark = mark;
            _engine.SaveMark(context.ServerId, context.Item, mark);
            // What was just marked is not skipped in this viewing: the position is right on its edge.
            MergeSegments();
            foreach (var s in _segments.Where(s => s.Provider == "manual" && at >= s.StartMs - 1000 && at < s.EndMs)) _segmentSession?.IgnoreSegment(s);
            Toast(what.StartsWith('已') ? what : $"已标记：{what}{(IsEpisode ? "，本季其他集自动沿用" : "")}");
        }
    }

    // ---- the slider panel ----

    private void Adjust(AdjustSpec spec, double value, Action<double> changed, Action<double> done)
    {
        _menu.CloseAll();
        ClosePanel();
        _adjuster?.Finish();
        HideOsd();
        ShowPointer(true);
        _adjuster = new PlayerAdjuster(spec, value, changed, v =>
        {
            if (_adjuster is not { } open) return;
            _adjuster = null;
            _design.Children.Remove(open);
            changed(v);
            done(v);
            Focus(FocusState.Programmatic);
            PlaceRightOverlays();
        }, _prefs.SubtitleScale);
        _design.Children.Add(_adjuster);
        PlaceRightOverlays();
    }

    // ---- Playback sources float above the controls. Episodes replace the button row. ----

    private void OpenPanel(PlayerPanel panel)
    {
        CancelGestures();
        _adjuster?.Finish();
        ClosePanel();
        _panel = panel;
        ShowVolumePop(false);
        if (panel is PlayerSourcesPanel)
        {
            _info.Visibility = Visibility.Collapsed;
            _osd.Children.Add(panel);
            _seekBar.InfoPanel = panel;
            _qualityButton.Select(true);
        }
        else
        {
            _panelHost.Child = panel;
            _panelHost.Visibility = Visibility.Visible;
            _row.Visibility = Visibility.Collapsed;
            _shadeStop.Offset = 0.4;
        }
        ShowOsd();
        AfterOsd();
    }

    private void ClosePanel()
    {
        if (_panel is not { } panel) return;
        _panel = null;
        if (panel is PlayerSourcesPanel sources)
        {
            sources.Detach();
            _osd.Children.Remove(sources);
            _seekBar.InfoPanel = _info;
            _qualityButton.Select(false);
        }
        else
        {
            _panelHost.Child = null;
            _panelHost.Visibility = Visibility.Collapsed;
            _row.Visibility = Visibility.Visible;
            _shadeStop.Offset = 0.62;
        }
        KeepOsd();
        AfterOsd();
    }

    private void OpenSources()
    {
        if (_panel is PlayerSourcesPanel) { ClosePanel(); return; }
        if (_context is not { } context || _stream is not { } stream || _switching) return;
        var known = _engine.Ranked(KnownSources(context), context.ServerId);
        if (!context.Playback.Offline) _elsewhere ??= new(_engine, context.Playback);
        SourceSearch RetrySources(SourceBatch previous) => _elsewhere = new(_engine, context.Playback, previous);
        OpenPanel(new PlayerSourcesPanel(context.VersionKey, known, _elsewhere, RetrySources, _engine, context.ServerId,
            RecoveryPosition(stream), Runtime(context), ClosePanel, option =>
        {
            ClosePanel();
            if (!ReferenceEquals(_context, context) || _switching ||
                option.VersionKey == context.VersionKey) return;
            _ = HandOver(() => context.PrepareSource(option), sameTitle: true);
        }));
    }

    private void OpenEpisodes()
    {
        if (_context is not { } context || !IsEpisode) return;
        if (_episodes is { IsCompletedSuccessfully: true, Result.Incomplete: true } partial)
        {
            // Ask the missing libraries again, but show what was found right away:
            // an offline server would otherwise blank the panel for its whole timeout.
            _episodesSoFar = partial.Result;
            _episodes = null;
            _ = FindNeighbours(context);
        }
        OpenPanel(new PlayerEpisodesPanel(Episodes(context), _episodesSoFar, context.Picture, episode =>
        {
            ClosePanel();
            if (ReferenceEquals(_context, context) && !episode.Is(context.ServerId, context.Item.Id)) _ = GoTo(episode);
        }));
    }
}
#endif
