#if VIORA_ENGINE
using System;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Viora.WinUI.EngineTrial;

namespace Viora.WinUI.Mpv;

internal sealed partial class MpvPlayerPage
{
    private const string AutoHdr = "mpv_auto_hdr", SuperResolution = "mpv_rtx_vsr",
        Interpolation = "mpv_interpolation", AvoidPeople = "mpv_danmaku_people";

    private readonly WindowsHdr _display = new();
    private bool _autoHdr, _superResolution, _interpolate, _avoidPeople;
    private bool _sourceHdr, _hasVideo, _displayBusy, _refreshFailed, _sampling;
    private int _displayEpoch;
    private long _checkHzAfter;

    // Use mpv's decoded signal, not a filename or library label. A transcoded
    // copy of an HDR movie can be SDR, or have a different source resolution.
    private void VideoChanged()
    {
        if (_closed || !_loaded || _finished || _error.Visibility == Visibility.Visible ||
            _mpv is not { } mpv || _renderer is not { } renderer) return;
        if (_autoHdr || _superResolution)
        {
            var gamma = mpv.Get("video-params/gamma");
            _hasVideo = gamma is not (null or "" or "unknown" or "auto");
            _sourceHdr = MpvPlayer.IsHdrTransfer(gamma);
            var w = (int)(mpv.GetDouble("dwidth") ?? 0);
            var h = (int)(mpv.GetDouble("dheight") ?? 0);
            // The OS request may finish after another source or monitor was selected.
            _displayEpoch++;
            if (!_sourceHdr && _autoHdr) _ = _display.UpdateAsync(0, false);
            SetOutput(renderer, _autoHdr && _sourceHdr && renderer.HdrRequested,
                _superResolution && _hasVideo && !_sourceHdr, w, h);
        }
        CheckDisplay();
    }

    private void SetOutput(MpvRenderer renderer, bool hdr, bool rtx, int w = 0, int h = 0)
    {
        try { renderer.SetOutput(hdr, rtx, w, h); }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            AppLog.Fault("Player.Color", e);
            ReleasePlayer(clear: false);
            Fail("无法恢复正确的画面色彩，请重新打开播放器");
            return;
        }
        if (renderer.HdrRejected) _ = _display.UpdateAsync(0, false);
    }

    private async void CheckDisplay()
    {
        if ((!_autoHdr && !_interpolate) || _displayBusy || _closed || !_loaded || _finished || _error.Visibility == Visibility.Visible ||
            _mpv is not { } mpv || _renderer is not { } renderer) return;
        var allowHdr = _autoHdr && _sourceHdr && !renderer.IsSoftware && !renderer.HdrRejected;
        long now = Environment.TickCount64;
        bool refresh = _interpolate && !_refreshFailed && now >= _checkHzAfter;
        var hdr = _display.UpdateAsync(_host.Handle, allowHdr);
        if (!allowHdr && !refresh) return;
        var epoch = _displayEpoch;
        var hwnd = _host.Handle;
        _displayBusy = true;
        try
        {
            bool active = await hdr;
            if (_closed || epoch != _displayEpoch || !ReferenceEquals(renderer, _renderer)) return;
            if (allowHdr && active != renderer.HdrRequested)
            {
                SetOutput(renderer, active, false);
                refresh = _interpolate && !_refreshFailed;
            }
            if (!refresh || !ReferenceEquals(mpv, _mpv)) return;
            var hz = await Task.Run(() => WindowsHdr.RefreshRate(hwnd));
            if (_closed || epoch != _displayEpoch || !ReferenceEquals(mpv, _mpv)) return;
            _checkHzAfter = now + 3000;
            if (hz == mpv.InterpolationHz) return;
            _refreshFailed = !mpv.Interpolate(hz);
            AppLog.Write($"operation=playback stage=interpolation refreshHz={hz:0.###} accepted={!_refreshFailed}");
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            AppLog.Fault("Player.Display", e);
            if (!_closed && epoch == _displayEpoch) StopOutput();
        }
        finally { _displayBusy = false; }
    }

    private void StopOutput()
    {
        _displayEpoch++;
        _sourceHdr = _hasVideo = false;
        _ = _display.UpdateAsync(0, false);
        DisableMask();
        if (_renderer is { } renderer && (_autoHdr || _superResolution)) SetOutput(renderer, false, false);
    }

    private string? HdrStatus => !_autoHdr ? null : !_sourceHdr ? "等待 HDR 片源" :
        _renderer is { IsSoftware: true } ? "软件渲染 · 保持 SDR" :
        _renderer is { HdrRejected: true } ? "无法输出 HDR10，已回退 SDR" :
        _renderer is { HdrActive: true } ? "HDR10 · 10 位 PQ · BT.2020" : _display.Status;

    private string? RtxStatus => !_superResolution ? null : _sourceHdr ? "仅处理 SDR 片源" :
        !_hasVideo ? "等待片源信息" : _renderer?.RtxStatus ?? "等待画面放大";

    private string? InterpolationStatus(MpvPlayer player)
    {
        if (!_interpolate) return null;
        if (_refreshFailed) return "插帧不可用";
        if (player.InterpolationHz == 0) return "未获取到屏幕刷新率";
        if (player.Get("display-sync-active") != "yes") return "等待显示同步";
        return $"时域插帧 · {player.InterpolationHz:0.##} Hz";
    }

    private void UpdateMask()
    {
        if (!_avoidPeople || _closed || !_loaded || _finished || !DanmakuOn ||
            _danmaku.Comments.Length == 0 || _renderer is not { } renderer)
        {
            DisableMask();
            return;
        }
        if (!_clockReady || _seek.Waiting || _sampling) return;
        var mask = _danmaku.PersonMask ??= new PersonMask();
        _sampling = true;
        renderer.Analyze(new(() => mask.CanAccept, mask.Submit, mask.Clear));
    }

    // Discard queued GPU and CPU work but keep a warm model across seeks.
    private void PauseMask()
    {
        if (!_sampling) return;
        _sampling = false;
        _renderer?.Analyze(null);
    }

    private void DisableMask()
    {
        PauseMask();
        if (_danmaku.PersonMask is not { } mask) return;
        _danmaku.PersonMask = null;
        mask.Dispose();
    }
}
#endif
