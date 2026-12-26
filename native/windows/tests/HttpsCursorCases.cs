using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Viora.WinUI;

static class HttpsCursorCases
{
    internal static async Task Run()
    {
        await VerifyWideCursor();
        int delivered = 0;
        int peak = 0;
        int inFlight = 0;
        bool bound = true;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bool delay = false;
        TaskCompletionSource? uncooperative = null;
        using var group = new HttpsMediaCursorGroup(160000, async (first, last, cancel) =>
        {
            if (last - first + 1 > 64 * 1024) throw new InvalidOperationException("Oversize cursor fetch.");
            int active = Interlocked.Increment(ref inFlight);
            peak = Math.Max(peak, active);
            try
            {
                if (delay)
                {
                    entered.TrySetResult();
                    if (uncooperative is { } gate) await gate.Task;
                    else await Task.Delay(Timeout.Infinite, cancel);
                }
                await Task.Yield();
                return Enumerable.Range((int)first, (int)(last - first + 1)).Select(i => (byte)(i % 251)).ToArray();
            }
            finally { Interlocked.Decrement(ref inFlight); }
        }, (cancel, publish) =>
        {
            if (!bound) throw new InvalidOperationException("The synthetic account changed.");
            cancel.ThrowIfCancellationRequested();
            publish();
        });
        using var cursor = group.Open();
        using var same = cursor.Clone();
        using var tail = cursor.InputAt(159993);
        byte[] Deliver(byte[] data) { Interlocked.Increment(ref delivered); return data; }
        var longRead = cursor.ReadAsync(100000, false, Deliver, default);
        var cloneRead = same.ReadAsync(7, true, Deliver, default);
        Check((await longRead).SequenceEqual(Enumerable.Range(0, 100000).Select(i => (byte)(i % 251))));
        Check((await cloneRead).SequenceEqual(new byte[] { 0, 1, 2, 3, 4, 5, 6 }));
        Check(peak == 1 && cursor.Position == 100000 && same.Position == 7);
        Check((await tail.ReadAsync(10, false, Deliver, default)).Length == 7);
        Check((await tail.ReadAsync(1, true, Deliver, default)).Length == 0 && tail.Position == 160000);

        delay = true;
        uncooperative = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var old = cursor.ReadAsync(1, false, Deliver, default);
        await entered.Task;
        cursor.Seek(8);
        uncooperative.SetResult(); // old transport returned bytes despite cancellation
        await Canceled(old);
        uncooperative = null;
        Check(cursor.Position == 8 && delivered == 4);

        using (var cancel = new CancellationTokenSource())
        {
            entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
            var pending = cursor.ReadAsync(1, false, Deliver, cancel.Token);
            await entered.Task;
            cancel.Cancel();
            await Canceled(pending);
            Check(cursor.Position == 8 && delivered == 4);
        }
        delay = false;
        bound = false;
        try { await cursor.ReadAsync(1, false, Deliver, default); Check(false); }
        catch (InvalidOperationException e) when (e.Message == "The synthetic account changed.") { }
        Check(cursor.Position == 8 && delivered == 4);
        bound = true;
        delay = true;
        entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var closed = cursor.ReadAsync(1, false, Deliver, default);
        await entered.Task;
        group.Dispose();
        await Canceled(closed);
        Check(delivered == 4 && !cursor.CanRead && !same.CanRead);
        Console.WriteLine("viora_https_cursor=passed");
    }


    private static async Task VerifyWideCursor()
    {
        const long Size = long.MaxValue;
        const long High = (1L << 34) + 43;
        const int Chunk = 64 * 1024;
        const int MaxRead = 1024 * 1024;
        var requested = new System.Collections.Generic.List<(long First, long Last)>();
        bool hold = false;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        static byte Stamp(long position) => (byte)(position ^ (position >> 17) ^ (position >> 33));
        static byte[] Deliver(byte[] bytes) => bytes;
        async Task<byte[]> Sparse(long first, long last, CancellationToken cancel)
        {
            Check(first >= 0 && last >= first && last < Size && last - first < Chunk);
            requested.Add((first, last));
            if (hold)
            {
                started.SetResult();
                await release.Task; // Model a transport completion after cancellation.
            }
            else cancel.ThrowIfCancellationRequested();
            var bytes = new byte[checked((int)(last - first + 1))];
            for (int i = 0; i < bytes.Length; i++) bytes[i] = Stamp(checked(first + i));
            return bytes;
        }

        using var group = new HttpsMediaCursorGroup(Size, Sparse, (cancel, publish) =>
        {
            cancel.ThrowIfCancellationRequested();
            publish();
        });
        using var cursor = group.Open((long)int.MaxValue - 6);
        Check(group.Size == Size && cursor.Size == Size);
        Check((await cursor.ReadAsync(16, false, Deliver, default)).Length == 16 &&
            requested[^1] == ((long)int.MaxValue - 6, (long)int.MaxValue + 9) &&
            cursor.Position == (long)int.MaxValue + 10);

        cursor.Seek(High);
        using var same = cursor.Clone();
        using var next = cursor.InputAt(High + 7);
        byte[] a = await cursor.ReadAsync(17, false, Deliver, default);
        byte[] b = await next.ReadAsync(13, false, Deliver, default);
        Check(a.SequenceEqual(Enumerable.Range(0, 17).Select(i => Stamp(High + i))) &&
            b.SequenceEqual(Enumerable.Range(0, 13).Select(i => Stamp(High + 7 + i))) &&
            same.Position == High && cursor.Position == High + 17 && next.Position == High + 20);

        // Native UInt32 does not imply a safe Int32 allocation. A failed exact
        // request must not dispatch a range, change position, or publish bytes.
        int previous = requested.Count;
        foreach (uint tooLarge in new[] { (uint)MaxRead + 1, uint.MaxValue })
        {
            try
            {
                await same.ReadAsync<byte[]>(tooLarge, false, _ => throw new InvalidOperationException("Oversized exact read published."), default);
                Check(false);
            }
            catch (ArgumentOutOfRangeException error) when (error.ParamName == "requested") { }
        }
        Check(same.Position == High && requested.Count == previous);
        var partial = await same.ReadAsync(uint.MaxValue, true, Deliver, default);
        Check(partial.Length == Chunk && requested.Count == previous + 1 &&
            requested[^1] == (High, High + Chunk - 1) && same.Position == High + Chunk);

        previous = requested.Count;
        long offset = Size - MaxRead;
        using var end = cursor.InputAt(offset);
        var exact = await end.ReadAsync(MaxRead, false, Deliver, default);
        Check(exact.Length == MaxRead && exact[0] == Stamp(offset) && exact[^1] == Stamp(Size - 1) &&
            requested.Count == previous + MaxRead / Chunk && end.Position == Size);
        for (int i = 0; i < MaxRead / Chunk; i++)
        {
            long first = offset + i * Chunk;
            Check(requested[previous + i] == (first, first + (Chunk - 1)));
        }

        previous = requested.Count;
        Check((await end.ReadAsync(uint.MaxValue, false, Deliver, default)).Length == 0 &&
            (await end.ReadAsync(uint.MaxValue, true, Deliver, default)).Length == 0 &&
            requested.Count == previous && end.Position == Size);
        end.Seek(Size - 1);
        byte[] last = await end.ReadAsync(uint.MaxValue, false, Deliver, default);
        Check(last is [var one] && one == Stamp(Size - 1) && end.Position == Size &&
            requested.Count == previous + 1 && requested[^1] == (Size - 1, Size - 1));

        hold = true;
        end.Seek(Size - 7);
        var stale = end.ReadAsync<byte[]>(7, false, _ => throw new InvalidOperationException("Old wide read published."), default);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        end.Seek(High);
        release.SetResult();
        await Canceled(stale);
        Check(requested[^1] == (Size - 7, Size - 1) && end.Position == High);

        try { using var bad = new HttpsMediaCursorGroup(-1, Sparse, (_, publish) => publish()); Check(false); }
        catch (ArgumentOutOfRangeException error) when (error.ParamName == "size") { }
    }

    private static void Check(bool ok)
    {
        if (!ok) throw new InvalidOperationException("Media cursor generation test failed.");
    }

    private static async Task Canceled(Task operation)
    {
        try { await operation.WaitAsync(TimeSpan.FromSeconds(5)); }
        catch (OperationCanceledException) { return; }
        throw new InvalidOperationException("The old cursor published after being invalidated.");
    }
}
