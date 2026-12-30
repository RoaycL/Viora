using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using uniffi.viora_engine;
using Viora.WinUI.EngineTrial;

internal sealed class PreloadTest
{
    private const int Size = 16 << 20;
    private enum Reply { WrongOffset, IgnoredOffset, ShortBody, Stalled, Valid, NoRanges }
    private volatile Reply _reply;
    private readonly ConcurrentQueue<long> _offsets = new();
    private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _resume = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _end = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public static async Task Offline(Action<bool, string> check)
    {
        await CacheRules(check);
        StartupLog(check);

        var ranges = new ParallelRanges();
        using var http = new HttpClient(ranges);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await EngineTrialSession.ReadWarmSpots(http, new PlaybackRequest("http://localhost/", []),
            [(0, 1), (9, 1), (5, 1)], 10, stop.Token);
        check(ranges.Offsets.SequenceEqual([0L, 9L, 5L]), "tail and resume overlap after the head succeeds");
    }

    private static async Task CacheRules(Action<bool, string> check)
    {
        var identity = new ClientIdentity("test", "test", "test", "1", "test");
        using var owner = new ServerAccount(ServerKind.Emby, "http://localhost", "test", identity);
        using var other = new ServerAccount(ServerKind.Emby, "http://localhost", "test", identity);
        var info = new PlaybackInfo([new MediaSource("s", "m", "mp4", null, null, null, null, false, null, [])], null);
        var pending = new TaskCompletionSource<PlaybackInfo>();
        long now = 0;
        var calls = 0;
        var cache = new EngineTrialSession.PlaybackInfoCache(() => now, (_, _) =>
            ++calls == 1 ? pending.Task : Task.FromResult(info));
        var first = cache.Request(owner, "m");
        check(cache.Request(owner, "m") == first && calls == 1 && cache.Take(other, "m") is null &&
            cache.Take(owner, "m") == first && cache.Take(owner, "m") is null,
            "only the same login joins a pending request and playback consumes it once");
        pending.SetResult(info);
        check(cache.Take(owner, "m") is null, "completion cannot put a consumed request back");

        var next = cache.Request(owner, "episode");
        now = 149_999;
        check(cache.Request(owner, "episode", 30_000) == next, "episode info lasts through the required window");
        now++;
        check(cache.Request(owner, "episode", 30_000) != next, "refresh exactly at the needMs boundary");
        var card = cache.Request(owner, "card");
        check(cache.Take(owner, "different", nextEpisode: true) is null && cache.Take(owner, "episode") is null &&
            cache.Take(owner, "card") == card, "a different episode clears the prediction but preserves other cards");
        _ = cache.Request(owner, "m");
        now += 180_000;
        check(cache.Take(owner, "m") is null, "requests expire three minutes after the ask");
        for (var i = 0; i < 65; i++) _ = cache.Request(owner, i.ToString());
        check(cache.Take(owner, "0") is null && cache.Take(owner, "1") is not null, "the oldest request is evicted first");

        var bad = new TaskCompletionSource<PlaybackInfo>();
        var reply = bad.Task;
        cache = new(() => now, (_, _) => reply);
        var failed = cache.Request(owner, "m");
        bad.SetException(new IOException());
        try { await failed; } catch (IOException) { }
        reply = Task.FromResult(new PlaybackInfo([], null));
        check(cache.Request(owner, "m") == reply && cache.Take(owner, "m") is null,
            "failed requests are replaced and empty answers cannot be taken");

        reply = Task.FromCanceled<PlaybackInfo>(new CancellationToken(true));
        _ = cache.Request(owner, "cancelled");
        check(cache.Take(owner, "cancelled") is null, "cancelled requests cannot be taken");
    }

    private static void StartupLog(Action<bool, string> check)
    {
        var timing = new PlaybackStartup(10, 11, 13, cacheHit: true, local: false, ServerKind.Emby) { IntroReady = 16 };
        timing.Load(20);
        timing.Restarted(21);
        timing.FileLoaded(25);
        timing.Restarted(31);
        timing.Restarted(42);
        var logs = AppLog.Text("").Split('\n').Where(line => line.Contains("stage=startup")).ToArray();
        check(logs.Length == 1 && logs[0].Contains("info=1 cache=hit stream=2 intro=3 load=4 loaded=5 firstFrame=6 total=21 local=false serverKind=Emby"),
            "startup logs adjacent intervals once after file load, ignoring seeks");
    }

    private sealed class ParallelRanges : HttpMessageHandler
    {
        public readonly List<long> Offsets = [];
        private readonly TaskCompletionSource _both = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken stop)
        {
            var from = request.Headers.Range!.Ranges.Single().From!.Value;
            Offsets.Add(from);
            if (Offsets.Count == 3) _both.TrySetResult();
            if (from > 0) await _both.Task.WaitAsync(stop);
            var body = new ByteArrayContent([1]);
            body.Headers.ContentRange = new ContentRangeHeaderValue(from, from, 10);
            return new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = body };
        }
    }

    public async Task Respond(HttpListenerContext context)
    {
        var reply = _reply;
        var range = RangeHeaderValue.Parse(context.Request.Headers["Range"]!).Ranges.Single();
        var from = range.From!.Value;
        var count = checked((int)(range.To!.Value - from + 1));
        _offsets.Enqueue(from);
        var response = context.Response;
        response.SendChunked = true;
        response.ContentType = "video/mp4";
        if (reply != Reply.NoRanges && !(reply == Reply.IgnoredOffset && from > 0))
        {
            var start = reply == Reply.WrongOffset ? 0 : from;
            response.StatusCode = 206;
            response.Headers["Content-Range"] = $"bytes {start}-{start + count - 1}/{Size}";
        }
        if (reply == Reply.ShortBody) count--;
        if (reply == Reply.Stalled || reply == Reply.IgnoredOffset && from > 0) count = 1;
        await response.OutputStream.WriteAsync(new byte[count]);
        if (reply == Reply.Stalled)
        {
            _started.TrySetResult();
            await _resume.Task.WaitAsync(TimeSpan.FromSeconds(10));
        }
        if (reply == Reply.NoRanges) await _end.Task.WaitAsync(TimeSpan.FromSeconds(10));
    }

    private bool AllSpots() => _offsets.FirstOrDefault(-1) == 0 &&
        _offsets.Skip(1).Order().SequenceEqual([Size / 2, Size - (2 << 20) * 2 / 10]);

    public async Task Run(EngineTrialSession session, PlayerSource original, Action<bool, string> check)
    {
        var edge = EngineTrialSession.WarmSpots(2 << 20, long.MaxValue, long.MaxValue, long.MaxValue - 1);
        check(edge[^1].From == long.MaxValue - edge[^1].Count &&
            EngineTrialSession.WarmSpots(2 << 20, 100, null, 0).Single() == (0L, 100L),
            "resume offsets stay inside the media even for extreme durations and tiny clips");
        var source = original with { Source = original.Source with { ItemId = "warm", Size = Size, RuntimeMs = 100_000 } };
        var limit = TimeSpan.FromSeconds(5);
        foreach (var fault in new[] { Reply.WrongOffset, Reply.IgnoredOffset, Reply.ShortBody })
        {
            _reply = fault;
            await session.Preload(source, 50_000).WaitAsync(limit);
            check(fault == Reply.ShortBody ? _offsets.SequenceEqual([0L]) : AllSpots(),
                $"preload rejects {fault} and only a valid head starts both remaining ranges");
            _offsets.Clear();
        }

        _reply = Reply.Stalled;
        using var stop = new CancellationTokenSource();
        try
        {
            var pending = session.Preload(source, 50_000, stop.Token);
            await _started.Task.WaitAsync(limit);
            await session.Preload(source, 50_000).WaitAsync(limit);
            stop.Cancel();
            await pending.WaitAsync(limit);
            check(_offsets.SequenceEqual([0L]), "a single in-flight read stops during the response body");
        }
        finally { _resume.TrySetResult(); }

        _offsets.Clear();
        _reply = Reply.Valid;
        await session.Preload(source, 50_000).WaitAsync(limit);
        await session.Preload(source, 50_000).WaitAsync(limit);
        check(AllSpots(),
            "failed and cancelled preloads can retry immediately, successful ranges are read once");

        _offsets.Clear();
        _reply = Reply.NoRanges;
        try
        {
            await session.Preload(source with { Source = source.Source with { Id = "no-ranges" } }, 50_000).WaitAsync(limit);
            check(_offsets.SequenceEqual([0L]), "an unbounded 200 stops at the head budget without requesting the same head twice");
        }
        finally { _end.TrySetResult(); }
    }
}
