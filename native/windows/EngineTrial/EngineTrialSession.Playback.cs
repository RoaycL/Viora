// The shell feeds confirmed player positions to Rust. Rust owns persistence, network
// ordering, throttling, coalescing and recovery across launches.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using uniffi.viora_engine;

namespace Viora.WinUI.EngineTrial;

// Monotonic milestones for one viewing. Report adjacent intervals so the stages
// add up to total, including any waiting for the chooser or the renderer.
internal sealed class PlaybackStartup(long started, long info, long stream, bool cacheHit, bool local, ServerKind? kind)
{
    public long IntroReady { get; set; }
    private long _load;
    public long? StartDelay(long at) => !_reported && _loaded is not null && at >= _load ? at - _load : null;
    private long? _loaded;
    private bool _reported;

    public void Load(long at)
    {
        _load = at;
        _loaded = null;
    }

    public void FileLoaded(long at)
    {
        if (at >= _load) _loaded ??= at;
    }

    // The existing firstFrame field times MPV_EVENT_PLAYBACK_RESTART. Keep
    // it comparable across versions and report DXGI presentation separately.
    public void Presented(long at)
    {
        if (_loaded is not { } loaded || at < loaded) return;
        AppLog.Write($"operation=playback stage=present afterLoadedMs={at - loaded} totalMs={at - started} loadTick={_load}");
    }

    public void Restarted(long at)
    {
        if (_reported || _loaded is not { } loaded || at < loaded) return;
        _reported = true;
        var serverKind = kind switch { null => "unknown", ServerKind.Fnos => "fnOS", var k => k.ToString() };
        AppLog.Write($"operation=playback stage=startup info={info - started} cache={(cacheHit ? "hit" : "miss")} " +
            $"stream={stream - info} intro={IntroReady - stream} load={_load - IntroReady} loaded={loaded - _load} " +
            $"firstFrame={at - loaded} total={at - started} local={(local ? "true" : "false")} serverKind={serverKind} loadTick={_load}");
    }
}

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
        _store.ResumeAcross(options.Where(o => chosen is null || chosen.SharesTimeline(o)).DistinctBy(o => (o.ServerId, o.Item.Id)).Select(o =>
        {
            var selected = chosen is not null && o.ServerId == chosen.ServerId && o.Item.Id == chosen.Item.Id;
            var version = selected ? chosen! : o;
            var scope = ScopeOf(o.ServerId);
            if (version.Owner is not null && version.Owner != scope) scope = "";
            return new ResumeCopy(scope, o.Item.Id, version.Item.UserData, selected, version.RuntimeMs);
        })
            .Where(copy => copy.AccountScope.Length > 0).ToArray());

    public async Task<PlayerSource?> DownloadedSource(string server, string item, string? source = null)
    {
        var entry = await LocalCopy(server, item, source);
        return entry is null ? null : SourceOf(entry);
    }

    public PlayerSource SourceOf(DownloadEntry entry) =>
        new(entry.ServerId, ServerName(entry.ServerId), KindOf(entry.ServerId), entry.Item, entry.Source);

    private async Task<DownloadEntry?> LocalCopy(string server, string item, string? source, string? owner = null)
    {
        var scope = owner ?? ScopeOf(server);
        if (scope.Length == 0) return null;
        var entry = await Task.Run(() => _store.PlayableDownload(server, item, scope, source));
        return entry is not null && AllowsDownload(entry, Settings.Parental(), new()) ? entry : null;
    }

    // Restore only the local credentials. A server probe must never delay file playback.
    public async Task<TrialPlayback?> LocalPlayback(ServerItem selected, string? sourceId, long? atMs, DownloadEntry? requested = null)
    {
        var server = selected.ServerId;
        var entry = await LocalCopy(server, selected.Item.Id, sourceId, requested?.Account);
        if (requested is not null && requested.Id != entry?.Id) throw new FormException("下载已不可用，或账号已切换");
        if (entry is null || requested is null && !VioraEngineMethods.MatchesDownloadItem(selected.Item, entry.Item)) return null;
        var playback = Offline(entry);
        if (atMs is long at) playback = playback with { StartMs = Math.Max(0, at) };
        if (AccountOf(server) is not null || _store.Server(server) is not { } record || SavedSession(server) is not { } saved)
            return playback;
        ServerAccount? restored = null;
        try
        {
            restored = new ServerAccount(record.Kind, Saved(record).Address, record.Username, IdentityFor(record));
            await restored.Restore(saved.UserId, saved.Token);
            return playback with { Restored = restored };
        }
        catch (EngineException)
        {
            restored?.Dispose();
            return playback;
        }
    }

    public bool AllowsPlayback(TrialPlayback playback) =>
        playback.Download is not { } entry || AllowsDownload(entry, Settings.Parental(), new());

    private ServerAccount? PlaybackAccount(TrialPlayback playback) => playback.Download is { } entry
        ? (ScopeOf(entry.ServerId) == entry.Account ? AccountOf(entry.ServerId) ?? playback.Restored : null)
        : Owner(playback);

    public PlaybackRecorder BeginPlayback(TrialPlayback playback)
    {
        PlaybackRun run;
        if (playback.Session is { } session)
        {
            CheckCurrent(session);
            run = _store.OpenPlayback(session.ServerId, ScopeOf(session.ServerId), session.Transport, playback.Source, playback.PlaySessionId, null);
        }
        else if (playback.Download is { State: DownloadState.Done } entry)
        {
            if (!AllowsPlayback(playback))
                throw new FormException("此下载不属于当前账号，或已被家长模式隐藏");
            run = _store.OpenPlayback(entry.ServerId, entry.Account, PlaybackAccount(playback), entry.Source, playback.PlaySessionId, entry.Id);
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
        public PlaybackStartup? Startup { get; set; }
        public bool Looping { get; set; }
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
                flush = kind != ReportKind.Stopped ? run.Record(kind, ms, paused, ended)
                    : Looping ? run.RecordLoopStop(ms, durationMs) : run.RecordStop(ms, ended, durationMs);
                LastPosition = ms;
                if (kind == ReportKind.Start && !playback.Offline && playback.Session is { RememberChoice: true })
                {
                    try { engine.RememberServer(playback.Item, playback.ServerId); }
                    catch (EngineException error) { AppLog.Write($"operation=playback stage=preference outcome=failed errorCode={error.GetType().Name}"); }
                }
                if (!flush) return;
                Interlocked.Increment(ref _references);
                await run.Flush();
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                var phase = flush ? "flush" : "record";
                AppLog.Write($"operation=playback sessionId={_id} stage={kind} phase={phase} elapsedMs={Environment.TickCount64 - started} outcome=failed errorCode={error.GetType().Name}");
                if (flush && playback.Offline) return;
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
            try { playback.Session?.Dispose(); playback.Restored?.Dispose(); }
            finally { Release(); }
        }
    }
}
