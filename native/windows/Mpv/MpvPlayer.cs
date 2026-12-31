#if VIORA_ENGINE || VIORA_MPV_TEST
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace Viora.WinUI.Mpv;

/// <summary>
/// A libmpv player: loads a stream (with request headers), and reports position,
/// length, pause, buffering and the end of the file on its event thread. Callers
/// marshal to their UI thread. The picture comes from <see cref="MpvRenderer"/>.
/// </summary>
internal sealed unsafe class MpvPlayer : IDisposable
{
    private const ulong ObsPosition = 1, ObsDuration = 2, ObsPause = 3, ObsCache = 4, ObsBuffering = 5, ObsSpeed = 6,
        ObsTracks = 9, ObsEof = 10, ObsSecondText = 11, ObsMainText = 12, ObsDropped = 13;
    private long _dropped = -1;
    internal long Dropped => Interlocked.Read(ref _dropped);

    private IntPtr _ctx;
    private readonly Thread _events;
    private volatile bool _closing;
    private volatile bool _awaitingStart;
    private bool _loopSet;
    private double? _pendingStart;
    private string[] _pendingSubtitles = [];
    private sealed record PendingCommand(ulong Id, TaskCompletionSource<bool> Result);
    private PendingCommand? _subtitleCommand, _reviewCommand;
    private ulong _commandId;

    public IntPtr Handle => _ctx;

    public event Action<double>? PositionChanged;
    public event Action<double>? DurationChanged;
    public event Action<bool>? PausedChanged;
    /// <summary>How far ahead is buffered (seconds of the file, demuxer-cache-time).</summary>
    public event Action<double>? CacheChanged;
    public event Action<bool>? BufferingChanged;
    public event Action<double>? SpeedChanged;
    public event Action? TracksChanged;
    public event Action<string>? PrimaryTextChanged;
    public event Action<string>? SecondTextChanged;
    public event Action? FileLoaded;
    public event Action? PlaybackRestarted;
    public event Action<ulong, int>? SeekRejected;
    public event Action? VideoChanged;
    /// <summary>The last frame is shown (the file stays open and paused).</summary>
    public event Action? Finished;
    /// <summary>reason (MpvNative.EndFile*) and mpv's error code.</summary>
    public event Action<int, int>? EndFile;
    public event Action<string>? Log;

    // ANGLE can lose the paused frame if mpv rebuilds its shader chain in
    // place. Install picture options before the renderer sees the first frame.
    public bool ScaleRejected { get; }
    public bool MappingRejected { get; }
    public SubtitleShader SubtitleShader { get; } = new();
    public MpvPlayer(string userAgent, bool highQuality = false, bool mapHdr = false)
    {
        _ctx = MpvNative.Create();
        if (_ctx == IntPtr.Zero) throw new InvalidOperationException("mpv_create failed");
        foreach (var (name, value) in new[]
        {
            ("vo", "libmpv"), ("hwdec", "auto-safe"), ("keep-open", "yes"), ("idle", "yes"), ("osc", "no"),
            ("input-default-bindings", "no"), ("input-vo-keyboard", "no"), ("terminal", "no"), ("ytdl", "no"),
            ("cache", "yes"), ("demuxer-max-bytes", "150MiB"), ("demuxer-max-back-bytes", "50MiB"),
            ("audio-client-name", "Viora"), ("user-agent", userAgent), ("sub-auto", "no"),
            ("subs-fallback", "yes"), ("sub-codepage", "auto"), ("slang", "chi,zho,zh,chs,sc,zh-Hans,zh-CN"),
            ("volume-max", "200"), ("alang", "chi,zho,zh,jpn,ja,eng,en"), ("network-timeout", "30"),
        })
        {
            MpvNative.SetOptionString(_ctx, name, value);
        }
        // ANGLE's separable Lanczos passes intermittently produce black frames
        // when players are recreated on WARP. Keep both profiles on the EWA path.
        if (MpvNative.SetOptionString(_ctx, "scale", highQuality ? "ewa_lanczossharp" : "ewa_lanczos") < 0)
            ScaleRejected = highQuality;
        if (mapHdr && MpvNative.SetOptionString(_ctx, "tone-mapping", "mobius") < 0) MappingRejected = true;
        MpvTrace.Write("created");
        var error = MpvNative.Initialize(_ctx);
        MpvTrace.Write($"initialized {error}");
        if (error < 0)
        {
            MpvNative.TerminateDestroy(_ctx);
            _ctx = IntPtr.Zero;
            throw new InvalidOperationException("mpv_initialize: " + MpvNative.Error(error));
        }
        MpvNative.RequestLogMessages(_ctx, "warn");
        MpvNative.ObserveProperty(_ctx, ObsPosition, "time-pos", MpvNative.FormatDouble);
        MpvNative.ObserveProperty(_ctx, ObsDuration, "duration", MpvNative.FormatDouble);
        MpvNative.ObserveProperty(_ctx, ObsPause, "pause", MpvNative.FormatFlag);
        MpvNative.ObserveProperty(_ctx, ObsCache, "demuxer-cache-time", MpvNative.FormatDouble);
        MpvNative.ObserveProperty(_ctx, ObsBuffering, "paused-for-cache", MpvNative.FormatFlag);
        MpvNative.ObserveProperty(_ctx, ObsSpeed, "speed", MpvNative.FormatDouble);
        MpvNative.ObserveProperty(_ctx, ObsEof, "eof-reached", MpvNative.FormatFlag);
        MpvNative.ObserveProperty(_ctx, ObsDropped, "frame-drop-count", MpvNative.FormatInt64);
        MpvNative.ObserveProperty(_ctx, ObsTracks, "track-list/count", MpvNative.FormatInt64);
        _events = new Thread(Pump) { IsBackground = true, Name = "mpv events" };
        _events.Start();
    }

    /// <summary>Opens <paramref name="url"/> with these request headers, from <paramref name="startMs"/>; subtitles are added once it is loaded.</summary>
    /// <returns>The monotonic tick at which loadfile was issued.</returns>
    public long Load(string url, IReadOnlyDictionary<string, string>? headers, long startMs, IEnumerable<string>? subtitles = null, bool paused = false)
    {
        // A/B options survive loadfile, including loads after the page has
        // already switched to a new recorder and discarded its old markers.
        if (_loopSet && !ClearLoop()) throw new InvalidOperationException("无法清除上一段视频的循环标记");
        // Header values go in one comma-separated list; a value with a comma would split, so it is left out.
        var fields = (headers ?? new Dictionary<string, string>())
            .Where(h => !h.Key.Equals("User-Agent", StringComparison.OrdinalIgnoreCase) && !h.Value.Contains(','))
            .Select(h => $"{h.Key}: {h.Value}");
        MpvNative.SetPropertyString(_ctx, "http-header-fields", string.Join(",", fields));
        if (headers is not null && headers.TryGetValue("User-Agent", out var ua)) MpvNative.SetPropertyString(_ctx, "user-agent", ua);
        Interlocked.Exchange(ref _subtitleCommand, null)?.Result.TrySetResult(false);
        Set("secondary-sid", "no");
        Set("sid", "auto");
        Set("aid", "auto");
        _awaitingStart = true;
        _pendingStart = startMs > 0 ? startMs / 1000.0 : null;
        MpvNative.SetPropertyString(_ctx, "start", _pendingStart is { } s ? s.ToString("0.###", CultureInfo.InvariantCulture) : "none");
        _pendingSubtitles = subtitles?.ToArray() ?? [];
        MpvNative.SetPropertyString(_ctx, "pause", paused ? "yes" : "no");
        var issued = Environment.TickCount64;
        if (!Command("loadfile", url, "replace"))
        {
            _awaitingStart = false;
            throw new InvalidOperationException("播放器未接受打开请求");
        }
        return issued;
    }

    public bool Command(params string[] args) => Send(0, args);

    private bool Send(ulong id, params string[] args)
    {
        if (_ctx == IntPtr.Zero) return false;
        var array = MpvNative.Args(args);
        try { return MpvNative.CommandAsync(_ctx, id, array) >= 0; }
        finally { MpvNative.FreeArgs(array); }
    }

    public bool Set(string name, string value) =>
        _ctx != IntPtr.Zero && MpvNative.SetPropertyString(_ctx, name, value) >= 0;

    // Keep the full display cadence (including 59.94 Hz). With the libmpv
    // render API the host, not mpv, knows which monitor owns the window.
    public double InterpolationHz { get; private set; }
    public bool Interpolate(double hz)
    {
        if (hz == InterpolationHz) return true;
        if (hz is >= 20 and <= 1000 && Set("display-fps-override", hz.ToString("0.######", CultureInfo.InvariantCulture)) &&
            Set("video-sync", "display-resample") && Set("tscale", "linear") && Set("interpolation", "yes"))
        {
            InterpolationHz = hz;
            return true;
        }
        // Never leave display sync forced on an unknown monitor or after partial setup.
        InterpolationHz = 0;
        bool reset = Set("interpolation", "no") & Set("video-sync", "audio") & Set("display-fps-override", "0");
        return reset && hz == 0;
    }

    public static bool IsHdrTransfer(string? transfer) => transfer is "pq" or "hlg" or "smpte2084" or "arib-std-b67";

    // Color conversion and the DXGI transfer function must agree. Run on the
    // control thread only. mpv forbids synchronous property access in Draw.
    internal bool TargetHdr(bool enable)
    {
        if (enable && Set("target-prim", "bt.2020") && Set("target-trc", "pq") &&
            Set("dither-depth", "10")) return true;
        bool reset = Set("target-prim", "auto") & Set("target-trc", "auto") & Set("dither-depth", "auto");
        if (!reset) throw new InvalidOperationException("播放器未能恢复 SDR 色彩输出");
        return !enable;
    }

    public string? Get(string name)
    {
        if (_ctx == IntPtr.Zero) return null;
        var p = MpvNative.GetPropertyString(_ctx, name);
        if (p == IntPtr.Zero) return null;
        try { return MpvNative.Utf8(p); }
        finally { MpvNative.Free(p); }
    }

    public double? GetDouble(string name)
    {
        if (_ctx == IntPtr.Zero) return null;
        double value;
        return MpvNative.GetProperty(_ctx, name, MpvNative.FormatDouble, &value) >= 0 ? value : null;
    }

    public bool Paused
    {
        get => Get("pause") == "yes";
        set => Set("pause", value ? "yes" : "no");
    }

    // Distinguish seek replies from concurrent subtitle imports on the same event queue.
    private const ulong SeekTag = 1UL << 63;
    public bool Seek(double seconds, ulong request = 0) =>
        Send(SeekTag | request, "seek", Math.Max(0, seconds).ToString("0.###", CultureInfo.InvariantCulture), "absolute");

    public bool SeekExact(double seconds, ulong request = 0) =>
        Send(SeekTag | request, "seek", Math.Max(0, seconds).ToString("0.###", CultureInfo.InvariantCulture), "absolute+exact");

    public bool SetSpeed(double speed) => Set("speed", speed.ToString("0.###", CultureInfo.InvariantCulture));
    public bool ClearLoop()
    {
        if (!(Set("ab-loop-b", "no") & Set("ab-loop-a", "no"))) return false;
        _loopSet = false;
        return true;
    }

    public bool SetLoop(long startMs, long endMs)
    {
        if (startMs < 0 || endMs <= startMs) return false;
        static string Time(long ms) => (ms / 1000m).ToString("0.000", CultureInfo.InvariantCulture);
        if (!Set("ab-loop-a", Time(startMs))) return false;
        _loopSet = true;
        if (Set("ab-loop-b", Time(endMs))) return true;
        ClearLoop();
        return false;
    }

    // A queued command may still fail in the decoder or on disk. Do not
    // acknowledge it until the corresponding mpv reply has arrived.
    public Task<bool> StepFrame(bool back) => Paused
        ? ReviewCommand(back ? "frame-back-step" : "frame-step") : Task.FromResult(false);
    public Task<bool> CaptureVideo(string path) => ReviewCommand("screenshot-to-file", path, "video");
    private Task<bool> ReviewCommand(params string[] args)
    {
        var pending = new PendingCommand(Interlocked.Increment(ref _commandId), new(TaskCreationOptions.RunContinuationsAsynchronously));
        if (Interlocked.CompareExchange(ref _reviewCommand, pending, null) is not null) return Task.FromResult(false);
        if (!Send(pending.Id, args)) Complete(ref _reviewCommand, pending.Id, false);
        return pending.Result.Task;
    }
    /// <summary>In percent; past 100 is mpv's boost.</summary>
    public void SetVolume(double volume) => Set("volume", Math.Clamp(volume, 0, 200).ToString("0", CultureInfo.InvariantCulture));

    /// <summary>Audio, video and subtitle tracks of the loaded file.</summary>
    public List<MpvTrack> Tracks()
    {
        var list = new List<MpvTrack>();
        if (!int.TryParse(Get("track-list/count"), out var count)) return list;
        for (int i = 0; i < count; i++)
        {
            string? P(string key) => Get($"track-list/{i}/{key}");
            if (!long.TryParse(P("id"), out var id)) continue;
            var type = P("type") ?? "";
            list.Add(new MpvTrack(id, type, P("title"), P("lang"), P("codec"), P("selected") == "yes",
                P("external") == "yes", int.TryParse(P("demux-channel-count"), out var ch) ? ch : null,
                type == "audio" ? P("demux-channels") : null, type == "audio" && P("commentary") == "yes",
                type == "audio" && P("visual-impaired") == "yes"));
        }
        return list;
    }

    public bool SelectAudio(long id) => Set("aid", id.ToString(CultureInfo.InvariantCulture));
    public SubtitlePair Subtitles => new(long.TryParse(Get("sid"), out var main) ? main : null,
        long.TryParse(Get("secondary-sid"), out var second) ? second : null);

    public bool WatchPrimaryText(bool enable)
    {
        if (_ctx == IntPtr.Zero) return false;
        MpvNative.UnobserveProperty(_ctx, ObsMainText);
        return !enable || MpvNative.ObserveProperty(_ctx, ObsMainText, "sub-text", MpvNative.FormatString) >= 0;
    }

    public bool WatchSecondText(bool enable)
    {
        if (_ctx == IntPtr.Zero) return false;
        MpvNative.UnobserveProperty(_ctx, ObsSecondText);
        if (!enable) return Set("secondary-sub-visibility", "yes");
        if (MpvNative.ObserveProperty(_ctx, ObsSecondText, "secondary-sub-text", MpvNative.FormatString) < 0) return false;
        if (Set("secondary-sub-visibility", "no")) return true;
        MpvNative.UnobserveProperty(_ctx, ObsSecondText);
        return false;
    }

    /// <summary>The file's own chapters: start in seconds, and name.</summary>
    public List<(double Start, string Name)> Chapters()
    {
        var list = new List<(double, string)>();
        if (!int.TryParse(Get("chapter-list/count"), out var count)) return list;
        for (int i = 0; i < count; i++)
            if (GetDouble($"chapter-list/{i}/time") is { } at) list.Add((at, Get($"chapter-list/{i}/title")?.Trim() ?? ""));
        return list;
    }

    /// <summary>Load without changing sid. The reply confirms decoding, not just queueing.</summary>
    public Task<bool> AddSubtitle(string path, string title, string language)
    {
        var pending = new PendingCommand(Interlocked.Increment(ref _commandId), new(TaskCreationOptions.RunContinuationsAsynchronously));
        Interlocked.Exchange(ref _subtitleCommand, pending)?.Result.TrySetResult(false);
        if (!Send(pending.Id, "sub-add", path, "auto", title, language))
            Complete(ref _subtitleCommand, pending.Id, false);
        return pending.Result.Task;
    }

    private static void Complete(ref PendingCommand? slot, ulong id, bool accepted)
    {
        var pending = Volatile.Read(ref slot);
        if (pending?.Id == id && ReferenceEquals(pending, Interlocked.CompareExchange(ref slot, null, pending)))
            pending.Result.TrySetResult(accepted);
    }

    // Several server subtitles can arrive at the same time. A count or last ID cannot identify this file.
    public long? ExternalSubtitle(string path)
    {
        if (int.TryParse(Get("track-list/count"), out var count))
            for (var i = count - 1; i >= 0; i--)
                if (Get($"track-list/{i}/external-filename") == path && Get($"track-list/{i}/type") == "sub" &&
                    long.TryParse(Get($"track-list/{i}/id"), out var id)) return id;
        return null;
    }

    private void Pump()
    {
        while (!_closing)
        {
            var e = MpvNative.WaitEvent(_ctx, 1.0);
            if (e == null) continue;
            if (e->EventId == MpvNative.EventCommandReply && e->ReplyUserdata != 0)
            {
                if ((e->ReplyUserdata & SeekTag) != 0)
                {
                    if (e->Error < 0) SeekRejected?.Invoke(e->ReplyUserdata & ~SeekTag, e->Error);
                }
                else
                {
                    Complete(ref _subtitleCommand, e->ReplyUserdata, e->Error >= 0);
                    Complete(ref _reviewCommand, e->ReplyUserdata, e->Error >= 0);
                }
                continue;
            }
            // loadfile replace queues the outgoing file's end and sometimes
            // a late seek restart before the new file's START_FILE.
            if (e->EventId == MpvNative.EventStartFile) _awaitingStart = false;
            if (_awaitingStart && e->EventId is not (MpvNative.EventShutdown or MpvNative.EventLogMessage)) continue;
            switch (e->EventId)
            {
                case MpvNative.EventNone:
                    continue;
                case MpvNative.EventShutdown:
                    Interlocked.Exchange(ref _reviewCommand, null)?.Result.TrySetResult(false);
                    return;
                case MpvNative.EventPropertyChange:
                    OnProperty(e->ReplyUserdata, (MpvNative.EventProperty*)e->Data);
                    break;
                case MpvNative.EventFileLoaded:
                    if (_pendingStart is not null) { MpvNative.SetPropertyString(_ctx, "start", "none"); _pendingStart = null; }
                    foreach (var sub in _pendingSubtitles)
                        if (!Command("sub-add", sub, "auto")) MpvTrace.Write("subtitle command rejected");
                    _pendingSubtitles = [];
                    FileLoaded?.Invoke();
                    break;
                case MpvNative.EventVideoReconfig:
                    VideoChanged?.Invoke();
                    break;
                case MpvNative.EventPlaybackRestart:
                    PlaybackRestarted?.Invoke();
                    break;
                case MpvNative.EventEndFile:
                    var end = (MpvNative.EndFileData*)e->Data;
                    EndFile?.Invoke(end->Reason, end->Error);
                    break;
                case MpvNative.EventLogMessage:
                    var log = (MpvNative.LogMessageData*)e->Data;
                    // Messages can quote addresses: hosts and query strings stay out of our log.
                    var text = $"{MpvNative.Utf8(log->Prefix)}: {MpvNative.Utf8(log->Text)?.TrimEnd()}";
                    Log?.Invoke(System.Text.RegularExpressions.Regex.Replace(text, @"https?://\S+", "<url>"));
                    break;
            }
        }
    }

    private void OnProperty(ulong id, MpvNative.EventProperty* p)
    {
        if (id is ObsSecondText or ObsMainText)
        {
            var text = p->Format == MpvNative.FormatString && p->Data != IntPtr.Zero
                ? MpvNative.Utf8(*(IntPtr*)p->Data) ?? "" : "";
            if (id == ObsMainText) PrimaryTextChanged?.Invoke(text);
            else SecondTextChanged?.Invoke(text);
            return;
        }
        if (p->Format == MpvNative.FormatNone || p->Data == IntPtr.Zero)
        {
            if (id == ObsDropped) Interlocked.Exchange(ref _dropped, -1);
            if (id == ObsTracks) TracksChanged?.Invoke();
            return;
        }
        double D() => *(double*)p->Data;
        bool F() => *(int*)p->Data != 0;
        switch (id)
        {
            case ObsDropped: Interlocked.Exchange(ref _dropped, *(long*)p->Data); break;
            case ObsPosition: PositionChanged?.Invoke(D()); break;
            case ObsDuration: DurationChanged?.Invoke(D()); break;
            case ObsPause: PausedChanged?.Invoke(F()); break;
            case ObsCache: CacheChanged?.Invoke(D()); break;
            case ObsBuffering: BufferingChanged?.Invoke(F()); break;
            case ObsSpeed: SpeedChanged?.Invoke(D()); break;
            case ObsEof: if (F()) Finished?.Invoke(); break;
            case ObsTracks: TracksChanged?.Invoke(); break;
        }
    }

    /// <summary>Stops playback and frees mpv. Dispose the renderer first.</summary>
    public void Dispose()
    {
        if (_ctx == IntPtr.Zero) return;
        Interlocked.Exchange(ref _subtitleCommand, null)?.Result.TrySetResult(false);
        _closing = true;
        MpvNative.Wakeup(_ctx);
        if (Thread.CurrentThread != _events) _events.Join();
        var ctx = _ctx;
        _ctx = IntPtr.Zero;
        MpvNative.TerminateDestroy(ctx);
        SubtitleShader.Dispose();
        Interlocked.Exchange(ref _reviewCommand, null)?.Result.TrySetResult(false);
    }
}
#endif
