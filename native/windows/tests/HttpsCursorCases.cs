using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Viora.WinUI;

static class HttpsCursorCases
{
    internal static async Task Run()
    {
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
