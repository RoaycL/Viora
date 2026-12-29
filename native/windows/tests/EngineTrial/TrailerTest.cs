using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using Viora.WinUI;
using Viora.WinUI.EngineTrial;

internal sealed class TrailerTest
{
    private const int Window = 512 * 1024, Size = 2 * Window + 37;
    private enum Reply { Valid, WrongOffset, NoRange, Unavailable, Stalled }
    private volatile Reply _reply;
    private int _lookups;
    private readonly ConcurrentQueue<long> _offsets = new();
    private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _resume = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public object Discover()
    {
        Interlocked.Increment(ref _lookups);
        return new[] { new
        {
            Id = "trailer", Type = "Trailer", MediaType = "Video", LocationType = "FileSystem",
            MediaSources = new[] { new { Id = "extra", Protocol = "File", Container = "mp4", SupportsDirectStream = true } },
        } };
    }

    // Adjacent windows have different contents, even at the same relative offset.
    private static byte[] Bytes(int first, int count)
    {
        var data = new byte[count];
        for (int i = 0; i < count; i++) data[i] = (byte)((first + i) % 251);
        return data;
    }

    public async Task Respond(HttpListenerContext context)
    {
        var reply = _reply;
        var range = RangeHeaderValue.Parse(context.Request.Headers["Range"]!).Ranges.Single();
        var first = checked((int)range.From!.Value);
        var last = checked((int)range.To!.Value);
        if (last != Math.Min(first + Window, Size) - 1) throw new InvalidOperationException("Unexpected trailer read window");
        _offsets.Enqueue(first);
        var response = context.Response;
        response.ContentType = "video/mp4";
        if (reply is Reply.Unavailable or Reply.NoRange)
        {
            response.StatusCode = reply == Reply.Unavailable ? 503 : 200;
            response.ContentLength64 = 0;
            return;
        }
        response.StatusCode = 206;
        var offset = reply == Reply.WrongOffset ? first + 1 : first;
        response.Headers["Content-Range"] = $"bytes {offset}-{last}/{Size}";
        var body = Bytes(offset, last - offset + 1);
        response.ContentLength64 = body.Length;
        if (reply == Reply.Stalled)
        {
            await response.OutputStream.WriteAsync(body.AsMemory(0, 4096));
            _started.TrySetResult();
            await _resume.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await response.OutputStream.WriteAsync(body.AsMemory(4096));
        }
        else await response.OutputStream.WriteAsync(body);
    }

    public async Task Run(EngineTrialSession session, Action<bool, string> check)
    {
        var id = session.ServerId!;
        check(!session.HomeTrailersEnabled && await session.HomeTrailer(id, "m1") is null && _lookups == 0,
            "home trailers are off by default, without a discovery request");
        session.HomeTrailersEnabled = true;
        var request = await session.HomeTrailer(id, "m1") ?? throw new InvalidOperationException("Missing local trailer");
        check(_lookups == 1 && _offsets.IsEmpty, "finding the trailer never fetches the movie or starts streaming");

        foreach (var fault in new[] { Reply.WrongOffset, Reply.NoRange, Reply.Unavailable })
        {
            _reply = fault;
            try
            {
                using var unexpected = await HomeTrailerStream.Open(request, default);
                check(false, $"trailer accepted {fault}");
            }
            catch (InvalidDataException) { check(_offsets.SequenceEqual([0L]), $"trailer rejects {fault} without retrying"); }
            _offsets.Clear();
        }

        using var stop = new CancellationTokenSource();
        _reply = Reply.Valid;
        using var stream = await HomeTrailerStream.Open(request, stop.Token);
        using var cursor = stream.Cursor();
        static Task<byte[]> Read(HttpsMediaCursorGroup.Cursor c, uint n) => c.ReadAsync(n, false, bytes => bytes, default);
        check(stream.Mime == "video/mp4" && cursor.Size == Size && (await Read(cursor, 24)).SequenceEqual(Bytes(0, 24)),
            "trailer opens the signed MP4 and serves its header");
        using var tail = cursor.InputAt(Size - 23);
        check((await Read(tail, 4096)).SequenceEqual(Bytes(Size - 23, 23)) && (await Read(tail, 1)).Length == 0 &&
            cursor.Position == 24 && _offsets.SequenceEqual([0L, Size - 23L]),
            "a decoder clone can read the MP4 index to EOF without moving the first cursor");

        // Restore the head window, then interrupt its replacement mid-body.
        check((await Read(cursor, 16)).SequenceEqual(Bytes(24, 16)), "trailer head is fetched again after a tail seek");
        _reply = Reply.Stalled;
        cursor.Seek(Window + 24);
        var published = false;
        var pending = cursor.ReadAsync(16, false, bytes => { published = true; return bytes; }, default);
        try
        {
            await _started.Task.WaitAsync(TimeSpan.FromSeconds(4));
            cursor.Seek(24);
            try { await pending.WaitAsync(TimeSpan.FromSeconds(3)); check(false, "old trailer read survived seek"); }
            catch (OperationCanceledException)
            {
                check(!published && cursor.Position == 24, "seeking cancels a stalled range before the decoder sees stale bytes");
            }
        }
        finally { _reply = Reply.Valid; _resume.TrySetResult(); }
        check((await Read(cursor, 24)).SequenceEqual(Bytes(24, 24)), "cancelled trailer fill cannot corrupt the previous window");
        stop.Cancel();
        try { await Read(cursor, 1); check(false, "closed preview served buffered data"); }
        catch (OperationCanceledException) { check(cursor.Position == 48, "leaving the home card invalidates even buffered reads"); }
        session.HomeTrailersEnabled = false;
    }
}
