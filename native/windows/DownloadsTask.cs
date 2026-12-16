using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Viora.WinUI;

// A single-use owner for one fixed Debug transfer. The UI cannot supply a path,
// server, key or range. One worker serializes both requests and all disk writes.
internal sealed partial class DownloadRangeLoopback : IAsyncDisposable
{
    internal const string WindowMarker =
        "VIORA_WINUI_TRANSFER: start, pause, explicit If-Range resume, verified playback and focus restored.";
    internal const int Cut = 1024;
    internal enum Phase { Idle, Starting, Downloading, Pausing, Paused, Resuming, Completed, Cancelled, Failed }
    private readonly object _gate = new();
    private readonly byte[] _source;
    private readonly CancellationTokenSource _stop = new();
    private readonly CancellationTokenSource _pause = new();
    private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _paused = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _resume = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Task _worker = Task.CompletedTask;
    private Phase _phase;
    internal Phase State { get { lock (_gate) return _phase; } }
    internal int Received { get; private set; }
    internal Exception? Failure { get; private set; }
    internal string Root { get; }
    private string Index => Path.Combine(Root, DownloadsFixture.IndexFile);
    private string Media => Path.Combine(Root, DownloadsFixture.MediaFile);
    private string Part => Media + ".part";

    internal DownloadRangeLoopback(byte[] source)
    {
        Check(CatalogPreview.IsFixtureClip(source), "unknown sample");
        _source = (byte[])source.Clone();
        Root = Directory.CreateTempSubdirectory("viora-winui-transfer-").FullName;
    }

    internal Task StartAsync()
    {
        lock (_gate)
        {
            Check(_phase == Phase.Idle, "only an idle task can start");
            _phase = Phase.Starting;
            _stop.CancelAfter(TimeSpan.FromSeconds(20));
            _worker = Task.Run(RunAsync);
            return _started.Task;
        }
    }

    internal Task PauseAsync()
    {
        lock (_gate)
        {
            Check(_phase == Phase.Downloading, "nothing to pause");
            _phase = Phase.Pausing;
        }
        _pause.Cancel();
        return _paused.Task;
    }

    internal Task ResumeAsync()
    {
        lock (_gate)
        {
            Check(_phase == Phase.Paused, "resume requires an acknowledged pause");
            _phase = Phase.Resuming;
            _resume.SetResult();
            return _worker;
        }
    }

    internal void Cancel()
    {
        lock (_gate)
        {
            if (_phase is Phase.Completed or Phase.Cancelled or Phase.Failed) return;
            _phase = Phase.Cancelled; // linearize against the writer before interrupting I/O
        }
        _stop.Cancel();
    }

    private async Task RunAsync()
    {
        var token = _stop.Token;
        try
        {
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start(1);
            using var client = Client(listener);
            using var start = CancellationTokenSource.CreateLinkedTokenSource(token, _pause.Token);
            var receive = TransferAsync(client, null, start.Token, count =>
            {
                lock (_gate)
                {
                    if (_phase != Phase.Starting) return;
                    Received = count;
                    _phase = Phase.Downloading;
                    _started.SetResult();
                }
            });
            var serve = ServeAsync(listener, new Reply(200, _source[..Cut], Total), null, token, hold: receive);
            await Task.WhenAll(serve, receive);
            var interrupted = await receive;
            Check(interrupted is { Plan: 1, Finish: < 0, Verified: null, Saved.ETag: Tag } &&
                interrupted.Saved.Bytes.AsSpan().SequenceEqual(_source.AsSpan(0, Cut)), "unverified prefix");

            lock (_gate)
            {
                token.ThrowIfCancellationRequested();
                Check(_phase == Phase.Pausing, "unrequested interruption");
                WriteNew(Part, interrupted.Saved!.Bytes);
                WriteNew(Index, Encoding.UTF8.GetBytes(DownloadsFixture.PausedIndex(Cut)));
                ReadPrefix();
                _phase = Phase.Paused;
                _paused.SetResult(); // both files flushed and closed; first request drained
            }

            await _resume.Task.WaitAsync(token);
            token.ThrowIfCancellationRequested();
            var saved = ReadPrefix();
            var suffix = new Reply(206, _source[Cut..], Total - Cut, $"bytes {Cut}-{Total - 1}/{Total}");
            var reply = TransferAsync(client, saved, token);
            await Task.WhenAll(ServeAsync(listener, suffix, saved, token), reply);
            var result = await reply;
            Check(result is { Plan: 2, Finish: 3, Verified: not null }, "range or digest rejected");
            lock (_gate)
            {
                token.ThrowIfCancellationRequested();
                Check(_phase == Phase.Resuming, "stale completion");
                ReadPrefix(); // recheck the exact copy after the await, before publishing
                WriteNew(Media + ".new", result.Verified!);
                WriteNew(Index + ".new", Encoding.UTF8.GetBytes(DownloadsFixture.CompletedIndex));
                File.Move(Media + ".new", Media); // never overwrite an existing final
                File.Delete(Part);
                File.Move(Index + ".new", Index, overwrite: true);
                Check(DownloadsFixture.Read(Root).Result == DownloadsFixture.Outcome.Ready, "final readback failed");
                Received = Total;
                _phase = Phase.Completed;
            }
        }
        catch (Exception error)
        {
            lock (_gate)
            {
                if (_phase == Phase.Cancelled) return;
                Failure = error;
                _phase = Phase.Failed;
            }
        }
        finally
        {
            _started.TrySetResult();
            _paused.TrySetResult();
        }
    }

    private Partial ReadPrefix()
    {
        Check(DownloadsFixture.Read(Root, DownloadsFixture.PausedIndex(Cut)).Result ==
            DownloadsFixture.Outcome.Paused, "paused identity or files changed");
        using var file = DownloadsFixture.OpenRegular(Part);
        var bytes = new byte[Cut];
        file.ReadExactly(bytes);
        Check(file.ReadByte() == -1 && bytes.AsSpan().SequenceEqual(_source.AsSpan(0, Cut)), "prefix changed");
        return new Partial(bytes, Tag);
    }

    private static void WriteNew(string path, byte[] bytes)
    {
        using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        file.Write(bytes);
        file.Flush(flushToDisk: true);
    }

    public async ValueTask DisposeAsync()
    {
        Cancel();
        await _worker;
        _stop.Dispose();
        _pause.Dispose();
        foreach (var file in new[] { Part, Media, Index, Media + ".new", Index + ".new" }) File.Delete(file);
        Directory.Delete(Root);
    }
}
