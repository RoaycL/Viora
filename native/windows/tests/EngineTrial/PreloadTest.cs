using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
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
            check(_offsets.Count == (fault == Reply.ShortBody ? 1 : 2),
                $"preload stops at {fault} without claiming the remaining ranges");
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
        check(_offsets.SequenceEqual([0L, Size - (2 << 20) * 2 / 10, Size / 2]),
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
