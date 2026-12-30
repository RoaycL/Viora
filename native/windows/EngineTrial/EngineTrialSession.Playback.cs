// The shell feeds confirmed player positions to Rust. Rust owns persistence, network
// ordering, throttling, coalescing and recovery across launches.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using uniffi.viora_engine;

namespace Viora.WinUI.EngineTrial;

internal sealed partial class EngineTrialSession
{
    public event Action<string>? PlaybackWarning;
    private void WarnPlayback(string message) => PlaybackWarning?.Invoke(message);

    private async Task ReplayPlayback(string server, ServerAccount account)
    {
        var started = Environment.TickCount64;
        try
        {
            var count = await _store.ReplayPlayback(server, ScopeOf(server), account);
            if (count > 0) AppLog.Write($"operation=playback stage=replay elapsedMs={Environment.TickCount64 - started} outcome=ok count={count}");
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            AppLog.Write($"operation=playback stage=replay elapsedMs={Environment.TickCount64 - started} outcome=failed errorCode={error.GetType().Name}");
            if (ReferenceEquals(account, AccountOf(server))) PlaybackWarning?.Invoke("上次的播放进度还未同步，请检查服务器连接");
        }
    }

    private long ResumePosition(string server, MediaItem item, MediaSource source) =>
        _store.ResumeAcross([new ResumeCopy(ScopeOf(server), item.Id, item.UserData, true,
            source.RuntimeMs is > 0 ? source.RuntimeMs : item.RuntimeMs)]);

    // Each server item has one bookmark. Use the chosen file's duration even
    // when an earlier entry for the same item is a different cut.
    public long ResumeAt(IEnumerable<PlayerSource> options, PlayerSource? chosen) =>
        _store.ResumeAcross(options.DistinctBy(o => (o.ServerId, o.Item.Id)).Select(o =>
        {
            var selected = chosen is not null && o.ServerId == chosen.ServerId && o.Item.Id == chosen.Item.Id;
            var version = selected ? chosen! : o;
            return new ResumeCopy(ScopeOf(o.ServerId), o.Item.Id, version.Item.UserData, selected, version.RuntimeMs);
        })
            .Where(copy => copy.AccountScope.Length > 0).ToArray());

    public PlaybackRecorder BeginPlayback(TrialPlayback playback)
    {
        PlaybackRun run;
        if (playback.Session is { } session)
        {
            CheckCurrent(session);
            run = _store.OpenPlayback(session.ServerId, ScopeOf(session.ServerId), session.Account, playback.Source, playback.PlaySessionId, null);
        }
        else if (playback.Download is { State: DownloadState.Done } entry)
        {
            if (!AllowsDownload(entry, Settings.Parental(), new()))
                throw new FormException("此下载不属于当前账号，或已被家长模式隐藏");
            run = _store.OpenPlayback(entry.ServerId, entry.Account, null, entry.Source, null, entry.Id);
        }
        else throw new FormException("下载尚未完成，无法播放");
        return new PlaybackRecorder(this, playback, run);
    }

    // One per viewing, shared across decoder fallback and subtitle changes. Only the UI
    // dispatcher submits samples. Each concurrent flush holds its own reference until done.
    internal sealed class PlaybackRecorder(EngineTrialSession engine, TrialPlayback playback, PlaybackRun run) : IDisposable
    {
        private readonly string _id = Guid.NewGuid().ToString("N");
        private int _references = 1;
        public long? LastPosition { get; private set; }
        public bool Closed { get; private set; }

        public Task Sample(long actualMs, bool paused) => Record(LastPosition is null ? ReportKind.Start : ReportKind.Progress, actualMs, paused, false);

        public Task Stop(long? actualMs, bool ended, long? durationMs = null)
        {
            // A failed open is not a view. During an unconfirmed seek keep the last measured
            // position rather than the target, a preview or a spurious shutdown zero.
            try
            {
                var at = actualMs is > 0 ? actualMs : LastPosition ?? actualMs;
                return at is long ms ? Record(ReportKind.Stopped, ms, false, ended, durationMs) : Task.CompletedTask;
            }
            finally { Dispose(); }
        }

        private async Task Record(ReportKind kind, long ms, bool paused, bool ended, long? durationMs = null)
        {
            if (Closed) return;
            var started = Environment.TickCount64;
            var flush = false;
            try
            {
                if (!playback.Offline) engine.Owner(playback);
                flush = kind == ReportKind.Stopped ? run.RecordStop(ms, ended, durationMs) : run.Record(kind, ms, paused, ended);
                LastPosition = ms;
                if (!flush) return;
                Interlocked.Increment(ref _references);
                await run.Flush();
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                var phase = flush ? "flush" : "record";
                AppLog.Write($"operation=playback sessionId={_id} stage={kind} phase={phase} elapsedMs={Environment.TickCount64 - started} outcome=failed errorCode={error.GetType().Name}");
                if (kind == ReportKind.Stopped || !flush && kind == ReportKind.Start)
                    engine.WarnPlayback(flush ? "播放进度已保存在本机，服务器未确认，下次登录时重试" : "本次播放进度未能保存，请检查登录状态和磁盘空间");
            }
            finally { if (flush) Release(); }
        }

        private void Release() { if (Interlocked.Decrement(ref _references) == 0) run.Dispose(); }

        public void Dispose()
        {
            if (Closed) return;
            Closed = true;
            try { playback.Session?.Dispose(); }
            finally { Release(); }
        }
    }
}
