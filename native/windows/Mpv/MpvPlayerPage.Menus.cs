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

    private void OpenMenu(string title, Func<IReadOnlyList<PlayerMenuItem>> items, Rect at, bool keyboard = false)
    {
        if (_closed || _mini || !IsLoaded) return;
        if (_panel is PlayerSourcesPanel) ClosePanel();
        ShowOsd();
        _menuKeyboard = keyboard;
        // Leave space for the current HDR brightness, track label and submenu arrow.
        _menu.Open(title, items, at, keyboard, width: 400);
    }

    private bool _menuKeyboard;

    /// <summary>Where a menu opens when no button did: a third down the middle.</summary>
    private Rect Center => new(_design.Width / 2, _design.Height / 3, 0, 0);

    // ---- 更多 ----

    private void OpenMoreMenu(Rect at, bool keyboard) => OpenMenu("播放设置", MoreItems, at, keyboard);

    private IReadOnlyList<PlayerMenuItem> MoreItems()
    {
        var tracks = _mpv?.Tracks() ?? [];
        var audio = tracks.Count(t => t.Type == "audio");
        var items = new List<PlayerMenuItem>
        {
            audio == 0
                ? new("音轨", PlayerIcons.Audiotrack, () => Toast("没有可选的音轨")) { Value = "0 条" }
                : new("音轨", PlayerIcons.Audiotrack, () => OpenAudioMenu(_menuKeyboard)) { Value = $"{audio} 条", ClosesAll = true, Opens = true },
            new("字幕", PlayerIcons.Subtitles, () => OpenSubtitleMenu(_menuKeyboard)) { Value = $"{tracks.Count(t => t.Type == "sub")} 条", ClosesAll = true, Opens = true },
        };
        if (_context is { } context)
        {
            items.Add(_engine.DanmakuReady
                ? new("弹幕", PlayerIcons.ChatOutlined, () => OpenDanmakuMenu(_menuKeyboard)) { Value = DanmakuStatus, ClosesAll = true, Opens = true }
                : new("弹幕", PlayerIcons.ChatOutlined, () => OpenDanmakuMenu()) { Value = DanmakuStatus });
            items.Add(new("切换资源（所有服务器）", PlayerIcons.SwapHoriz, OpenSources) { ClosesAll = true, Opens = true });
            if (IsEpisode) items.Add(new("选集", PlayerIcons.VideoLibraryOutlined, OpenEpisodes) { ClosesAll = true, Opens = true });
        }
        items.Add(Sub("倍速", PlayerIcons.Speed, $"{PlayerRules.Rate(_rate)}x", "倍速", RateItems));
        if (Chapters() is { Count: >= 2 } chapters)
            items.Add(Sub("章节", PlayerIcons.BookmarksOutlined, $"{chapters.Count} 个", "章节", ChapterItems));
        items.Add(Sub("睡眠定时", PlayerIcons.BedtimeOutlined, PlayerSleep.Label, "睡眠定时", SleepItems));
        items.Add(Sub("画面比例", PlayerIcons.AspectRatio, Fits[_fit], "画面比例",
            () => Fits.Select((label, i) => PlayerMenuItem.Option(label, i == _fit, () => SetFit(i))).ToList()));
        items.Add(PlayerMenuItem.Sub("画面增强", PlayerIcons.AutoAwesome, "画面增强 · 下次打开生效", PictureItems));
        if (IsEpisode) items.Add(new("上一集", PlayerIcons.SkipPrevious, () => PlayNeighbour(-1)) { ClosesAll = true });
        if (_context is { } title && _durationS > 0)
            items.Add(Sub("片头片尾标记", PlayerIcons.BookmarkAddOutlined, _mark.IsEmpty ? "" : "已标记",
                $"片头片尾标记（{(IsEpisode ? $"第 {title.Item.SeasonNumber ?? 0} 季各集通用" : "这部电影")}）", MarkItems));
        var policy = _prefs.HardwareDecoding ? "硬解优先" : "仅软解";
        items.Add(new(policy, PlayerIcons.DeveloperBoard, ToggleDecoding) { Value = DecoderStatus() });
        items.Add(new("媒体信息", PlayerIcons.InfoOutlined, ToggleInfo));
        return items;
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
            if (key == AvoidPeople)
            {
                _avoidPeople = !on;
                UpdateMask();
                Toast("AI 弹幕防遮挡" + (_avoidPeople ? "已开启" : "已关闭"));
            }
            else Toast($"{label}已{(on ? "关闭" : "开启")}，下次打开播放器生效", 4);
        }) with { Detail = detail };
    }

    // The driver compiles the shader after accepting the option. Do not
    // keep retrying a failed profile when the viewer reopens the player.
    private void ResetPicture(MpvPlayer mpv)
    {
        if (!ReferenceEquals(_mpv, mpv) || !_enhanced) return;
        _enhanced = false;
        try
        {
            _engine.SetLocal(SharpScale, false);
            _engine.SetLocal(MapHdr, false);
            if (_interpolate) _engine.SetLocal(Interpolation, false);
            AppLog.Write("operation=playback stage=shader outcome=disabled");
            Toast("显卡未能应用画面增强，重新打开播放器将使用默认画面", 4);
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

    private IReadOnlyList<PlayerMenuItem> SleepItems()
    {
        var items = new List<PlayerMenuItem>
        {
            PlayerMenuItem.Option("关闭", !PlayerSleep.Active, () => { PlayerSleep.Clear(); _sleepStopped = false; Toast("已关闭睡眠定时"); }),
            PlayerMenuItem.Option(IsEpisode ? "本集播完" : "播完", PlayerSleep.EndOfItem, () =>
            {
                PlayerSleep.AfterItem();
                _sleepStopped = false;
                StopCountdown();
                Toast(IsEpisode ? "本集播完后停止，不自动播下一集" : "播完后停止");
            }),
        };
        items.AddRange(PlayerSleep.Presets.Select(m => PlayerMenuItem.Option($"{m} 分钟", false, () =>
        {
            PlayerSleep.In(m);
            _sleepStopped = false;
            Toast($"{m} 分钟后暂停播放");
        })));
        if (PlayerSleep.Deadline is not null) items.Add(new("现在", PlayerIcons.BedtimeOutlined) { Value = PlayerSleep.Label });
        return items;
    }

    // ---- 倍速 ----

    private void OpenRateMenu() => OpenMenu("倍速", RateItems, RectOf(_rateButton));

    private IReadOnlyList<PlayerMenuItem> RateItems() => PlayerRules.Rates.Select(r =>
        PlayerMenuItem.Option($"{r.ToString("0.0#", System.Globalization.CultureInfo.InvariantCulture)}x", Math.Abs(_rate - r) < 0.001,
            () => { _rate = r; SetRate(r); })).ToList();

    // ---- 音轨 ----

    private void OpenAudioMenu(bool keyboard = false)
    {
        if (_mpv?.Tracks().Any(t => t.Type == "audio") != true) { Toast("没有可选的音轨"); return; }
        if (_closed || _mini || !IsLoaded) return;
        if (_panel is PlayerSourcesPanel) ClosePanel();
        ShowOsd();
        _menu.OpenPanel(new PlayerControlPanel(AudioPanel), RectOf(_audioButton.View), keyboard, width: 480);
    }

    // A pick reaches mpv a moment later; the menu that stays open shows it at once.
    private long? _audioPick, _subtitlePick;
    private bool _subtitlePicked;

    /// <summary>The 音轨 panel: tracks as cards, then 音画同步 as a stepper.</summary>
    private void AudioPanel(PlayerControlPanel p)
    {
        var tracks = _mpv?.Tracks().Where(t => t.Type == "audio").ToList() ?? [];
        var now = tracks.Any(t => t.Id == _audioPick) ? _audioPick : tracks.FirstOrDefault(t => t.Selected)?.Id;
        var current = tracks.FirstOrDefault(t => t.Id == now);
        p.Header("音轨", $"{tracks.Count} 条音轨{(current is null ? "" : " · 正在播放 " + TrackName(current))}");
        foreach (var t in tracks)
        {
            var meta = new List<string>();
            if (!string.IsNullOrWhiteSpace(t.Title) && !string.IsNullOrWhiteSpace(t.Language) && t.Language != "und") meta.Add(t.Language!);
            if (t.Channels is > 0 and var ch) meta.Add(ch switch { 1 => "单声道", 2 => "立体声", 6 => "5.1", 8 => "7.1", _ => $"{ch} 声道" });
            if (t.External) meta.Add("外挂");
            p.Choice(TrackName(t), string.Join(" · ", meta), t.Codec?.ToUpperInvariant(), t.Id == now, () => { PickAudio(t.Id); p.Refresh(); });
        }
        p.Divider();
        var spec = AdjustSpec.AudioDelay;
        void Delay(double seconds)
        {
            var v = spec.Snap(seconds);
            _mpv?.Set("audio-delay", Number(v));
            _prefs.AudioDelayMs = (int)Math.Round(v * 1000);
            p.Refresh();
        }
        p.Stepper("音画同步", PlayerRules.AudioDelay(_prefs.AudioDelayMs / 1000.0), way => Delay(_prefs.AudioDelayMs / 1000.0 + way * spec.Fine), () => Delay(0));
    }

    private void PickAudio(long id)
    {
        _audioPick = id;
        _mpv?.SelectAudio(id);
    }

    private void CycleAudio()
    {
        var tracks = _mpv?.Tracks().Where(t => t.Type == "audio").ToList() ?? [];
        if (tracks.Count == 0) return;
        var next = tracks[(tracks.FindIndex(t => t.Selected) + 1) % tracks.Count];
        PickAudio(next.Id);
        Toast("音轨：" + next.Label);
    }

    // ---- 字幕 ----

    /// <summary>The 字幕 panel: tracks as cards on top, then every setting inline, below the 字幕 button.</summary>
    private void OpenSubtitleMenu(bool keyboard = false)
    {
        if (_closed || _mini || !IsLoaded) return;
        if (_panel is PlayerSourcesPanel) ClosePanel();
        ShowOsd();
        _menu.OpenPanel(new PlayerControlPanel(SubtitlePanel), RectOf(_subtitleButton.View), keyboard, width: 500);
    }

    private double _subtitleDelay;

    private void SubtitlePanel(PlayerControlPanel p)
    {
        var tracks = _mpv?.Tracks().Where(t => t.Type == "sub").ToList() ?? [];
        var second = _mpv?.SecondSubtitle;
        var now = _subtitlePicked && (_subtitlePick is null || tracks.Any(t => t.Id == _subtitlePick))
            ? _subtitlePick : tracks.FirstOrDefault(t => t.Selected && t.Id != second)?.Id;
        void Then(Action change) { change(); p.Refresh(); }

        var current = tracks.FirstOrDefault(t => t.Id == now);
        p.Header("字幕", tracks.Count == 0 ? "这个视频没有字幕" : $"{tracks.Count} 条字幕 · {(current is null ? "当前关闭" : "正在显示 " + TrackName(current))}",
            _context is null ? null : "在线搜索", PlayerIcons.TravelExplore, at => _menu.OpenBeside(at, "在线搜索字幕", () =>
            [
                new("中文字幕", PlayerIcons.Translate, () => _ = SearchSubtitles(SubtitleLanguage.Chinese, "中文")) { ClosesAll = true },
                new("英文字幕", PlayerIcons.Translate, () => _ = SearchSubtitles(SubtitleLanguage.English, "英文")) { ClosesAll = true },
            ]));
        p.Choice("关闭字幕", "不显示字幕", null, now is null, () => Then(() => PickSubtitle(null)));
        foreach (var t in tracks)
            p.Choice(TrackName(t), TrackMeta(t), CodecTag(t.Codec), t.Id == now, () => Then(() => PickSubtitle(t.Id)));

        p.Divider();
        PlayerControlPanel.Segment[] Values((double, string)[] options, double value, Action<double> write, Func<string, string>? text = null) =>
            options.Select(o => new PlayerControlPanel.Segment(text?.Invoke(o.Item2) ?? o.Item2, o.Item1 == value, () => Then(() => write(o.Item1)))).ToArray();
        p.Segments("大小", Values(PlayerPreferences.SubtitleScales, _prefs.SubtitleScale, v => { _prefs.SubtitleScale = v; StyleSubtitles(); }));
        var look = _prefs.SubtitleLook;
        void Use(SubtitleLook next) => Then(() => { _prefs.SubtitleLook = next; StyleSubtitles(); });
        p.Swatches("颜色", SubtitleLook.Colors.Select(o => (o.Item1, o.Item2, o.Item1 == look.Color, (Action)(() => Use(look with { Color = o.Item1 })))).ToList());
        p.Segments("边框", SubtitleLook.Edges.Select(o => new PlayerControlPanel.Segment(o.Item2, o.Item1 == look.Edge, () => Use(look with { Edge = o.Item1 }))).ToArray());
        if (look.Edge != "box")
            p.Segments(look.Edge == "shadow" ? "阴影" : "粗细",
                SubtitleLook.Outlines.Select(o => new PlayerControlPanel.Segment(o.Item2, o.Item1 == look.Outline, () => Use(look with { Outline = o.Item1 }))).ToArray());
        p.Segments("HDR 亮度", Values(PlayerPreferences.HdrBrightness, _prefs.HdrSubtitleBrightness, v =>
        {
            _prefs.HdrSubtitleBrightness = v;
            StyleSubtitles();
            if (!(_context is { } c && PlayerRules.Range(c.Source) != "SDR")) Toast("HDR 字幕亮度只在播放 HDR / 杜比视界片源时生效");
        }, label => label.Replace("（原样）", "")));
        p.Slider("位置", 0, 60, 1, Math.Clamp(100 - _prefs.SubtitlePosition, 0, 60), v => v == 0 ? "默认" : $"上移 {Math.Round(v)}%",
            v => { _liftPreview = 100 - (int)Math.Round(v); PlaceSubtitles(); },
            v =>
            {
                _prefs.SubtitlePosition = 100 - (int)Math.Round(v);
                _liftPreview = null;
                PlaceSubtitles();
            });
        p.Stepper("延迟", PlayerRules.Shift(_subtitleDelay, "推后", "提前"),
            way => Then(() => SetSubtitleDelay(Math.Clamp(_subtitleDelay + way * 0.1, -10, 10))), () => Then(() => SetSubtitleDelay(0)));
        if (tracks.Count(t => t.IsText) > 1 || tracks.Count > 1)
        {
            p.Divider();
            p.Link("第二字幕（双语）", tracks.FirstOrDefault(t => t.Id == second) is { } s2 ? TrackName(s2) : "关", at => _menu.OpenBeside(at,
                "第二字幕：显示在主字幕下方，只支持文字字幕", () =>
                {
                    var on = _mpv?.SecondSubtitle;
                    void Pick(long? id) { if (_mpv is { } mpv) { mpv.SecondSubtitle = id; PlaceSubtitles(); } }
                    return
                    [
                        PlayerMenuItem.Option("关闭", on is null, () => Pick(null)),
                        .. tracks.Where(t => t.IsText && t.Id != now).Select(t => PlayerMenuItem.Option(TrackName(t), t.Id == on, () => Pick(t.Id))),
                    ];
                }));
        }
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

    private void PickSubtitle(long? id)
    {
        (_subtitlePick, _subtitlePicked) = (id, true);
        if (id is not null && _mpv?.SecondSubtitle == id) _mpv.SecondSubtitle = null;
        _subtitleChosen = true;
        _mpv?.SelectSubtitle(id);
        PlaceSubtitles();
    }

    private void CycleSubtitle()
    {
        var tracks = _mpv?.Tracks().Where(t => t.Type == "sub").ToList() ?? [];
        var at = tracks.FindIndex(t => t.Selected && t.Id != _mpv?.SecondSubtitle) + 1;
        var next = at < tracks.Count ? tracks[at] : null;
        PickSubtitle(next?.Id);
        Toast("字幕：" + (next?.Label ?? "关闭"));
    }

    private void SetSubtitleDelay(double seconds)
    {
        _subtitleDelay = Math.Round(seconds, 2);
        _mpv?.Set("sub-delay", Number(_subtitleDelay));
    }

    private void ShiftSubtitle(double by)
    {
        SetSubtitleDelay(_subtitleDelay + by);
        Toast("字幕延迟：" + PlayerRules.Shift(_subtitleDelay, "推后", "提前"));
    }

    /// <summary>The server's plugins, OpenSubtitles and 射手网: the results open as a menu; the one picked is added and shown at once.</summary>
    private async Task SearchSubtitles(SubtitleLanguage language, string name)
    {
        if (_context is not { } context) return;
        bool Same() => !_closed && ReferenceEquals(_context, context);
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
                () => found.Labels.Select((label, i) => new PlayerMenuItem(label, PlayerIcons.ClosedCaptionOutlined, () => _ = Use(found, i))).ToList(),
                RectOf(_subtitleButton.View));
        }
        catch (Exception e) when (e is not OutOfMemoryException) { if (Same()) Toast("搜索字幕失败：" + EngineTrialSession.Describe(e), 4); }

        async Task Use(ServerOnlineSubtitles found, int index)
        {
            Toast("正在下载字幕…", 30);
            try
            {
                var path = await found.Download(index);
                if (!Same() || _mpv is null) return;
                if (path is null)
                {
                    Toast("字幕已下载到服务器，重新打开播放后可在字幕菜单里选择", 4);
                    return;
                }
                _subtitlePicked = false;
                _mpv.AddSubtitle(path, select: true);
                Toast("已加载字幕：" + found.Labels[index]);
            }
            catch (Exception e) when (e is not OutOfMemoryException) { if (Same()) Toast("下载字幕失败：" + EngineTrialSession.Describe(e), 4); }
        }
    }

    // ---- 弹幕 ----

    private string DanmakuStatus => _danmakuLoading ? "加载中…"
        : _danmakuTrack is { } track ? $"{(DanmakuOn ? "开" : "关")} · {track.Comments.Length} 条"
        : !_engine.DanmakuReady ? "未配置服务器" : _danmakuError is null ? "未加载" : "未匹配";

    private void OpenDanmakuMenu(bool keyboard = false)
    {
        if (_context is null) return;
        if (!_engine.DanmakuReady) { Toast("还没有配置弹幕服务器：设置 → 接口与网络"); return; }
        if (_closed || _mini || !IsLoaded) return;
        if (_panel is PlayerSourcesPanel) ClosePanel();
        ShowOsd();
        _menu.OpenPanel(new PlayerControlPanel(DanmakuPanel), RectOf(_danmakuButton.View), keyboard, width: 500);
    }

    /// <summary>The 弹幕 panel: on/off, the look inline, the time shift as a stepper, then finding other comments.</summary>
    private void DanmakuPanel(PlayerControlPanel p)
    {
        if (_context is not { } context) return;
        var target = VioraEngineMethods.DanmakuTarget(context.ServerId, context.Item);
        p.Header("弹幕", _danmakuTrack is { } track ? $"{track.Source} · {track.Comments.Length} 条" : DanmakuStatus);
        if (_danmakuTrack is not null) p.Toggle("显示弹幕", null, DanmakuOn, () => { ToggleDanmaku(); p.Refresh(); });
        var avoid = Setting(AvoidPeople, "AI 弹幕防遮挡", "本机识别画面中的人物，不上传画面");
        p.Toggle(avoid.Label, avoid.Detail, avoid.Ticked == true, () => { avoid.Run?.Invoke(); p.Refresh(); });
        p.Divider();
        void Style((double, string)[] options, double value, Action<double> write, string label) =>
            p.Segments(label, options.Select(o => new PlayerControlPanel.Segment(o.Item2, o.Item1 == value, () =>
            {
                write(o.Item1);
                ApplyDanmakuStyle();
                ShowDanmaku(true);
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
        p.Command(PlayerIcons.Search, $"搜索「{target.Title}」并选择", at => { _menu.CloseAll(); _ = SearchDanmaku(context, target, target.Title); });
        p.Command(PlayerIcons.Keyboard, "按关键词搜索…", at => { _menu.CloseAll(); _ = AskDanmakuKeyword(context, target); });
        p.Command(PlayerIcons.Refresh, "重新自动匹配", at => { _menu.CloseAll(); _ = LoadDanmaku(context, context.Danmaku, announce: true); }, opens: false);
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
        _dialog = true;
        ShowPointer(true);
        try
        {
            if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
        }
        finally
        {
            _dialog = false;
            Focus(FocusState.Programmatic);
        }
        if (box.Text.Trim() is { Length: > 0 } keyword && ReferenceEquals(_context, context)) await SearchDanmaku(context, target, keyword);
    }

    /// <summary>Works first, then the picked work's episodes; the season's other episodes follow the pick.</summary>
    private async Task SearchDanmaku(PlayerContext context, DanmakuTarget target, string keyword)
    {
        bool Same() => !_closed && ReferenceEquals(_context, context);
        Toast($"正在搜索弹幕「{keyword}」…", 30);
        try
        {
            var works = await _engine.DanmakuFind(target, keyword);
            if (!Same()) return;
            if (works.Length == 0) { Toast($"没有搜到「{keyword}」的弹幕"); return; }
            Toast($"找到 {works.Length} 个作品");
            OpenMenu($"选择作品 · {works.Length} 个结果", () => works.Take(40).Select(w => new PlayerMenuItem(
                    w.EpisodeCount is { } n ? $"{w.Title} · {n} 集" : w.Title, PlayerIcons.MovieFilterOutlined, () => _ = Pick(w)) { ClosesAll = true }).ToList(),
                RectOf(_danmakuButton.View));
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
                    ShowDanmaku(true);
                    _ = LoadDanmaku(context, async () => (await _engine.DanmakuPick(target, work, episodes[i], i), _engine.DanmakuShiftOf(target)), announce: true);
                }
                if (episodes.Length == 1) { Load(0); return; }
                OpenMenu($"选择集 · {work.Title}", () => episodes.Select((e, i) => PlayerMenuItem.Option(
                    e.Title, target.Episode is { } n && e.Number == n, () => Load(i)) with { ClosesAll = true }).ToList(),
                    RectOf(_danmakuButton.View));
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
        ClosePanel();
        _panel = panel;
        if (panel is PlayerSourcesPanel)
        {
            _info.Visibility = Visibility.Collapsed;
            _osd.Children.Add(panel);
            _seekBar.InfoPanel = panel;
            PlayerUi.SelectTextButton(_qualityButton, true);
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
            PlayerUi.SelectTextButton(_qualityButton, false);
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
        IReadOnlyList<PlayerSource> known = context.Sources;
        Task<IReadOnlyList<PlayerSource>>? more;
        // Opened from a detail page: it has already asked every server, so show what it lists.
        if (context.Listed?.Invoke(context.VersionKey) is { } listed)
            (known, more) = ([.. listed.Known, .. context.Sources], listed.All);
        else
        {
            // Asked once per title: other servers may need signing in and an index update.
            if (_elsewhere is null || _elsewhere.IsFaulted || _elsewhere.IsCanceled) _elsewhere = _engine.SourcesEverywhere(context.Playback);
            more = _elsewhere;
        }
        OpenPanel(new PlayerSourcesPanel(context.VersionKey, known, more, RecoveryPosition(stream), Runtime(context), ClosePanel, option =>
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
        OpenPanel(new PlayerEpisodesPanel(Episodes(context), context.Item.Id, context.Picture, episode =>
        {
            ClosePanel();
            if (episode.Id != context.Item.Id) _ = GoTo(episode);
        }));
    }
}
#endif
