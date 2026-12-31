#if VIORA_ENGINE
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Windows.Storage.Pickers;
using Viora.WinUI.EngineTrial;
using Windows.System;

namespace Viora.WinUI.Mpv;

internal sealed partial class MpvPlayerPage
{
    private readonly PlaybackReview _review = new();
    private readonly TemporarySpeed _boost = new();
    private const string BoostSetting = "player.boostKey";
    private VirtualKey _boostKey = VirtualKey.H;
    private bool _boostHintShown;

    private void LoadBoostKey()
    {
        try
        {
            var saved = _engine.LocalText(BoostSetting);
            if (saved == "-") _boostKey = VirtualKey.None;
            else if (saved.Length == 1 && TemporarySpeed.Conflict(saved) is null) _boostKey = (VirtualKey)saved[0];
        }
        catch (Exception e) when (e is not OutOfMemoryException) { AppLog.Fault("Player.LoadBoostKey", e); }
    }

    private void ReleaseBoost()
    {
        if (!_boost.Active) return;
        if (!_boost.End(rate => _mpv?.SetSpeed(rate) == true) && !_closed)
            Toast("恢复倍速失败，请重新选择倍速");
    }

    private bool BarFocused => _seekBar.FocusState == FocusState.Keyboard || _volumeSlider.FocusState == FocusState.Keyboard;

    private bool ReviewKey(VirtualKey key, bool repeat, bool shift, bool control)
    {
        if (_menu.IsOpen || _panel is not null || _adjuster is not null) return false;
        if (control)
        {
            if (shift || key is not (VirtualKey.G or VirtualKey.S)) return false;
            if (!repeat) _ = key == VirtualKey.G ? ShowReviewDialog(shortcuts: false) : SaveScreenshot();
            return true;
        }
        if (key == VirtualKey.F1 || key == (VirtualKey)191 && shift)
        {
            if (!repeat) _ = ShowReviewDialog(shortcuts: true);
            return true;
        }
        if (key == VirtualKey.F6 && !_mini)
        {
            if (repeat) return true;
            ShowOsd();
            if (_seekBar.FocusState == FocusState.Keyboard) { ShowVolumePop(true); _volumeSlider.Focus(FocusState.Keyboard); }
            else if (_volumeSlider.FocusState == FocusState.Keyboard) Focus(FocusState.Programmatic);
            else _seekBar.Focus(FocusState.Keyboard);
            return true;
        }
        if (_volumeSlider.FocusState == FocusState.Keyboard)
        {
            switch (key)
            {
                case VirtualKey.Home: SetVolume(0); return true;
                case VirtualKey.End: SetVolume(1, unmute: true); return true;
                case VirtualKey.Left or VirtualKey.Down: SetVolume(_volume - 0.05, unmute: true); return true;
                case VirtualKey.Right or VirtualKey.Up: SetVolume(_volume + 0.05, unmute: true, held: repeat); return true;
            }
        }
        if (_seekBar.FocusState == FocusState.Keyboard)
        {
            switch (key)
            {
                case VirtualKey.Home: SeekTo(0); return true;
                case VirtualKey.End: SeekTo(_durationS); return true;
                case VirtualKey.PageUp: SeekBy(60); return true;
                case VirtualKey.PageDown: SeekBy(-60); return true;
            }
        }
        if (key == VirtualKey.B)
        {
            if (!repeat) { if (shift) ClearReview(); else MarkReview(); }
            return true;
        }
        if (!shift && key is (VirtualKey)188 or (VirtualKey)190 && _paused)
        {
            if (!repeat) _ = StepFrame(back: key == (VirtualKey)188);
            return true;
        }
        if (shift || key != _boostKey || key == VirtualKey.None) return false;
        if (!repeat && _loaded && !_paused && !_finished && !_switching && _mpv is { } player)
        {
            var speed = player.GetDouble("speed") ?? _rate;
            if (!_boost.Begin(speed, player.SetSpeed)) Toast("临时倍速不可用");
            else if (!_boostHintShown)
            {
                _boostHintShown = true;
                Toast($"临时加速 · 松开 {_boostKey} 恢复 {PlayerRules.Rate(speed)}x");
            }
        }
        return true;
    }

    private IReadOnlyList<PlayerMenuItem> ReviewItems()
    {
        List<PlayerMenuItem> rows =
        [
            new("精确跳转", PlayerIcons.TimerOutlined, () => _ = ShowReviewDialog(shortcuts: false)) { Value = "Ctrl+G", ClosesAll = true },
            new(_review.Active ? "退出区间循环" : _review.A.HasValue ? "设置 B 点" : "设置 A 点", PlayerIcons.Replay, MarkReview)
            {
                Value = "B", ClosesAll = true, Detail = _review.A is long start
                    ? $"A {MarkerTime(start)}" + (_review.B is long end ? $"  ·  B {MarkerTime(end)}" : "  ·  在结束位置再按一次 B")
                    : "先标记起点，再标记终点",
            },
        ];
        if (_review.A.HasValue && !_review.Active)
            rows.Add(new("清除 A 点", PlayerIcons.Replay, () => ClearReview()) { Value = "Shift+B", ClosesAll = true });
        if (_paused)
        {
            rows.Add(new("上一帧", PlayerIcons.SkipPrevious, () => _ = StepFrame(true)) { Value = ",", ClosesAll = true });
            rows.Add(new("下一帧", PlayerIcons.SkipNext, () => _ = StepFrame(false)) { Value = ".", ClosesAll = true });
        }
        rows.Add(new("保存视频截图", PlayerIcons.SaveAlt, () => _ = SaveScreenshot())
            { Value = "Ctrl+S", ClosesAll = true, Detail = "PNG · 仅视频画面，不含字幕和弹幕" });
        return rows;
    }

    private static string MarkerTime(long ms) => $"{PlayerRules.Clock(ms / 1000d)}.{ms % 1000:000}";

    private void UpdateReviewMarks()
    {
        var marks = _segments.SelectMany(s => new[] { s.StartMs / 1000d, s.EndMs / 1000d }).ToList();
        if (_review.A is long start) marks.Add(start / 1000d);
        if (_review.B is long end) marks.Add(end / 1000d);
        _seekBar.Mark(marks);
    }

    private bool ClearReview()
    {
        if (_review.A is null) return true;
        if (_review.Active && _mpv?.ClearLoop() != true) { Toast("退出循环失败，请重试"); return false; }
        _review.Clear();
        if (_stream is { } stream) stream.Recorder.Looping = false;
        UpdateReviewMarks();
        Toast("已清除循环标记");
        return true;
    }

    private void MarkReview()
    {
        if (_switching || _finished || _stream is not { } stream || _mpv is not { } mpv) return;
        if (_review.Active) { ClearReview(); return; }
        if (_seek.Preview.HasValue || ActualPosition() is not long at || _durationS <= 0)
        {
            Toast("请在视频定位完成后设置循环");
            return;
        }
        if (!_review.Mark(at, (long)(_durationS * 1000)))
        {
            Toast("B 点需比 A 点至少晚 0.25 秒");
            return;
        }
        StopCountdown();
        ShowSkip(null);
        ShowOsd();
        if (_review.A is long start && _review.B is long end)
        {
            if (!mpv.SetLoop(start, end))
            {
                _review.Clear();
                UpdateReviewMarks();
                Toast("当前视频不支持区间循环");
                return;
            }
            stream.Recorder.Looping = true;
            CancelPreload();
            UpdateReviewMarks();
            if (SubmitSeek(start / 1000d, exact: true)) Toast("已开启区间循环 · 按 B 退出");
            return;
        }
        UpdateReviewMarks();
        Toast($"A 点 {MarkerTime(at)} · 到终点再按 B");
    }

    private async Task StepFrame(bool back)
    {
        if (!_loaded || _switching || _finished || !_paused || _mpv is not { } mpv) return;
        var turn = _mediaTurn;
        CancelPreviewSeek();
        try
        {
            if (!await mpv.StepFrame(back) && !_closed && turn == _mediaTurn) Toast("当前画面无法逐帧定位");
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            AppLog.Fault("Player.StepFrame", e);
            if (!_closed && turn == _mediaTurn) Toast("逐帧定位失败");
        }
    }

    private async Task ShowReviewDialog(bool shortcuts)
    {
        if (_dialog || _closed || _switching || !IsLoaded || XamlRoot is null) return;
        if (!shortcuts && (!_loaded || _durationS <= 0 || _finished)) { Toast("当前视频无法定位"); return; }
        var turn = _mediaTurn;
        CancelGestures();
        CancelPreviewSeek();
        _dialog = true;
        ShowPointer(true);
        try
        {
            var field = shortcuts
                ? new DialogParts.Field("按住临时倍速（单个英文字母，留空关闭）", _boostKey != VirtualKey.None ? _boostKey.ToString() : "", "未启用", 2)
                : new DialogParts.Field("跳转到（时:分:秒.毫秒、分:秒或秒数）", "", "例如 01:23.500", 24);
            var input = field.Box;
            FrameworkElement help = shortcuts ? DialogParts.Scroll(DialogParts.Shortcuts(
            [
                ("← → 或 J / L", $"快退、快进 {Math.Max(1, _host.SeekSeconds())} 秒，按住加快"),
                ("Shift + ← →", "跳转 60 秒"),
                ("0–9", "按百分比跳转"),
                ("Home / End", "起点、终点"),
                ("Ctrl + G", "精确跳转"),
                ("Shift + 拖动进度条", "精确定位"),
                (", / .", "暂停时上一帧、下一帧"),
                ("B", "设置 A、B 点或退出循环"),
                ("Shift + B", "清除标记"),
                ("S", "跳过当前片段"),
                ("N / Shift + N", "下一集、上一集"),
                ("[ ]", "变速"),
                ("\\", "原速"),
                ("空格 / K", "播放或暂停"),
                ("Enter", "确认或播放"),
                ("↑ ↓", "音量"),
                ("M", "静音"),
                ("A", "音轨"),
                ("C", "字幕"),
                ("Ctrl + ← →", "字幕延时"),
                ("D", "弹幕"),
                ("F / F11", "全屏"),
                ("P", "小窗"),
                ("I", "媒体信息"),
                ("Ctrl + S", "保存画面（不含字幕和弹幕）"),
                ("F6", "聚焦进度、音量、画面"),
                ("菜单键", "播放设置"),
                ("? / F1", "快捷键"),
                ("Esc", "返回"),
            ]), XamlRoot, 330, 300) : DialogParts.Words($"当前 {PlayerRules.Clock(_positionS)}  /  总时长 {PlayerRules.Clock(_durationS)}");
            var dialog = PlayerUi.Dress(new ContentDialog
            {
                XamlRoot = XamlRoot, RequestedTheme = ElementTheme.Dark,
                Title = shortcuts ? "播放快捷键" : "精确跳转",
                PrimaryButtonText = shortcuts ? "保存" : "跳转", CloseButtonText = "取消",
                Content = DialogParts.Stack(20, help, field.View),
            });
            string Key() => PlaybackReview.Input(input.Text);
            void Validate()
            {
                var error = shortcuts ? TemporarySpeed.Conflict(Key()) :
                    PlaybackReview.Timestamp(input.Text, _durationS).HasValue ? null : "请输入片长范围内的有效时间";
                dialog.IsPrimaryButtonEnabled = error is null;
                field.Error = input.Text.Length > 0 ? error : null;
            }
            input.TextChanged += (_, _) => Validate();
            dialog.Opened += (_, _) => input.Focus(FocusState.Keyboard);
            // Enter saves too; DefaultButton would swap the button's look (see DialogParts).
            var entered = false;
            field.Entered = () =>
            {
                if (!dialog.IsPrimaryButtonEnabled) return;
                entered = true;
                dialog.Hide();
            };
            Validate();
            var answer = await dialog.ShowAsync();
            if (answer != ContentDialogResult.Primary && !entered || _closed) return;
            if (shortcuts)
            {
                var key = Key();
                if (TemporarySpeed.Conflict(key) is not null) return;
                _engine.SetLocalText(BoostSetting, key.Length == 0 ? "-" : key);
                _boostKey = key.Length == 0 ? VirtualKey.None : (VirtualKey)key[0];
                _boostHintShown = false;
            }
            else if (turn == _mediaTurn && _loaded && !_switching && !_finished &&
                PlaybackReview.Timestamp(input.Text, _durationS) is double at)
            {
                SeekTo(at, exact: true);
                ShowOsd();
            }
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            AppLog.Fault("Player.ReviewDialog", e);
            if (!_closed) Toast(shortcuts ? "快捷键设置失败" : "精确跳转失败");
        }
        finally { _dialog = false; if (!_closed && IsLoaded) Focus(FocusState.Programmatic); }
    }

    private async Task SaveScreenshot()
    {
        if (_dialog || _closed || !IsLoaded || !_loaded || _switching || _mpv is not { } mpv) return;
        var turn = _mediaTurn;
        bool Current() => !_closed && turn == _mediaTurn && ReferenceEquals(mpv, _mpv);
        CancelGestures();
        CancelPreviewSeek();
        _dialog = true;
        ShowPointer(true);
        var resume = !mpv.Paused;
        try
        {
            if (resume) mpv.Paused = true;
            var picker = new FileSavePicker(_host.Window.Id)
            {
                SuggestedFileName = $"Viora-{DateTime.Now:yyyyMMdd-HHmmss}", DefaultFileExtension = ".png",
            };
            picker.FileTypeChoices.Add("PNG 视频画面（不含字幕和弹幕）", [".png"]);
            var file = await picker.PickSaveFileAsync();
            if (file is null || !Current()) return;
            await VideoScreenshot.Save(file.Path, mpv.CaptureVideo, Current);
            if (Current()) Toast("已保存视频画面：" + System.IO.Path.GetFileName(file.Path), 4);
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            AppLog.Write($"operation=playback stage=screenshot outcome=failed errorCode={e.GetType().Name} hr={e.HResult}");
            if (Current()) Toast("截图失败，请确认当前画面和 PNG 文件的保存位置", 4);
        }
        finally
        {
            _dialog = false;
            if (Current() && resume && !_switching && !_sleepStopped && _host.Window.IsVisible) mpv.Paused = false;
            if (!_closed && IsLoaded) Focus(FocusState.Programmatic);
        }
    }
}
#endif
