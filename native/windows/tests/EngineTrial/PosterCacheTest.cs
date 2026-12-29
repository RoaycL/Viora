using uniffi.viora_engine;
using Viora.WinUI.EngineTrial;

internal static class PosterCacheTest
{
    public static async Task Run(Action<bool, string> check, string dir)
    {
        check(PosterCache.DecodeSize(4000, 6000, 440) == (440, 660)
            && PosterCache.DecodeSize(7680, 4320, 1920) == (1920, 1080)
            && PosterCache.DecodeSize(185, 278, 320) == (185, 278),
            "large art fits its target while a small portrait stays at native resolution");
        check(PosterCache.DecodeSize(100, 10000, 440) == (9, 880)
            && PosterCache.DecodeSize(8192, 8192, 440) is null
            && PosterCache.DecodeSize(uint.MaxValue, 1, 440) is null
            && PosterCache.DecodeSize(0, 100, 440) is null,
            "narrow posters have a height limit and impossible headers never reach decode");
        var cache = new PosterCache(Path.Combine(dir, "image-limits"), (_, _, _, _) => Task.FromResult<PlaybackRequest?>(null));
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource<PlaybackRequest?>(TaskCreationOptions.RunContinuationsAsynchronously);
        int calls = 0;
        Task<PlaybackRequest?> Request()
        {
            Interlocked.Increment(ref calls);
            started.TrySetResult();
            return finish.Task;
        }
        var requests = Enumerable.Range(0, 32).Select(_ => cache.File("same", Request)).ToArray();
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        finish.SetResult(null);
        await Task.WhenAll(requests);
        check(calls == 1, "simultaneous views share a single in-flight poster request");
        await cache.File("same", Request);
        check(calls == 2, "a failed poster request can be retried immediately");

        check(!await PosterCache.CopyImage(Stream.Null, Stream.Null, default), "an empty body cannot poison the poster cache");
        check(await PosterCache.CopyImage(new Chunks(PosterCache.MaxBytes), Stream.Null, default)
            && !await PosterCache.CopyImage(new Chunks(PosterCache.MaxBytes + 1), Stream.Null, default),
            "poster byte limit also applies to a chunked reply without Content-Length");
        using var abort = new CancellationTokenSource();
        var stalled = PosterCache.CopyImage(new Stalled(), Stream.Null, abort.Token);
        abort.Cancel();
        try { await stalled.WaitAsync(TimeSpan.FromSeconds(5)); }
        catch (OperationCanceledException) { }
        check(stalled.IsCanceled, "a stalled poster body obeys the request deadline after headers");
    }

    private sealed class Chunks(int remaining) : MemoryStream
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var n = Math.Min(remaining, buffer.Length);
            remaining -= n;
            return ValueTask.FromResult(n);
        }
    }

    private sealed class Stalled : MemoryStream
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return 0;
        }
    }
}
