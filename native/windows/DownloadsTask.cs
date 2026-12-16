using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Viora.WinUI;

// A single-use owner for one fixed Debug transfer. The UI cannot supply a path,
// server, key or range. A paused task has no live network worker or deadline.
internal sealed partial class DownloadRangeLoopback : IAsyncDisposable
{
    internal const string WindowMarker =
        "VIORA_WINUI_TRANSFER: start, pause, explicit If-Range resume, verified playback and focus restored.";
    internal const string PauseMarker = "VIORA_WINUI_PAUSED: checkpoint flushed before exit.";
    internal const string RestartMarker = "VIORA_WINUI_RESTART: no automatic GET; explicit resume, frame and focus restored.";
    internal const int Cut = 1024;
    private const string OwnerFile = "fixture.owner";
    private readonly Guid _session;
    private readonly FileStream? _lease;
    private string Checkpoint => DownloadsFixture.PausedIndex(Cut, _session);
    internal int RequestCount { get; private set; }
    internal enum Phase { Idle, Starting, Downloading, Pausing, Paused, Resuming, Completed, Cancelled, Failed }
    private readonly object _gate = new();
    private readonly byte[] _source;
    private readonly CancellationTokenSource _stop = new();
    private readonly CancellationTokenSource _pause = new();
    private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Task _worker = Task.CompletedTask;
    private Phase _phase;
    internal Phase State { get { lock (_gate) return _phase; } }
    internal int Received { get; private set; }
    internal Exception? Failure { get; private set; }
    internal string Root { get; }
    private string Index => Path.Combine(Root, DownloadsFixture.IndexFile);
    private string Media => Path.Combine(Root, DownloadsFixture.MediaFile);
    private string Part => Media + ".part";

    // Only the harness creates/cleans a restart scope. The child accepts a random
    // attempt ID, never an arbitrary path; a second process cannot claim the writer.
    private static string RestartRoot(Guid id) =>
        Path.Combine(Path.GetTempPath(), $"viora-winui-restart-{id:N}");

    private static void CheckDirectory(string root) =>
        Check((File.GetAttributes(root) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) ==
            FileAttributes.Directory, "expected a private fixture directory");

    private static FileStream Claim(Guid id)
    {
        var root = RestartRoot(id);
        CheckDirectory(root);
        string owner = Path.Combine(root, OwnerFile);
        Check((File.GetAttributes(owner) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == 0,
            "invalid owner file");
        var lease = File.Open(owner, FileMode.Open, FileAccess.Read, FileShare.None);
        try
        {
            Span<byte> bytes = stackalloc byte[16];
            lease.ReadExactly(bytes);
            Check(lease.ReadByte() == -1 && new Guid(bytes) == id, "not the expected fixture owner");
            return lease;
        }
        catch { lease.Dispose(); throw; }
    }

    internal DownloadRangeLoopback(byte[] source, Guid? session = null, bool restore = false)
    {
        Check(CatalogPreview.IsFixtureClip(source), "unknown sample");
        _source = (byte[])source.Clone();
        _session = session ?? Guid.NewGuid();
        Check(_session != Guid.Empty && (!restore || session.HasValue), "missing attempt identity");
        Root = session.HasValue ? RestartRoot(_session) : Directory.CreateTempSubdirectory("viora-winui-transfer-").FullName;
        if (!session.HasValue) return;
        _lease = Claim(_session);
        try
        {
            if (restore)
            {
                Received = ReadPrefix().Bytes.Length;
                _phase = Phase.Paused; // no worker, deadline, or network until Resume
            }
            else CheckLayout(paused: false);
        }
        catch { _lease.Dispose(); throw; }
    }

    private void CheckLayout(bool paused)
    {
        CheckDirectory(Root);
        int entries = 0;
        foreach (var path in Directory.EnumerateFileSystemEntries(Root))
        {
            Check((_lease != null && Path.GetFileName(path) == OwnerFile) || (paused && (path == Part || path == Index)),
                "unexpected or unfinished file in download directory");
            entries++;
        }
        Check(entries == (paused ? 2 : 0) + (_lease == null ? 0 : 1), "incomplete download directory");
    }

    internal Task StartAsync()
    {
        lock (_gate)
        {
            Check(_phase == Phase.Idle, "only an idle task can start");
            _phase = Phase.Starting;
            _worker = Task.Run(() => RunAsync(resume: false));
            return _started.Task;
        }
    }

    internal Task PauseAsync()
    {
        Task worker;
        lock (_gate)
        {
            Check(_phase == Phase.Downloading, "nothing to pause");
            _phase = Phase.Pausing;
            worker = _worker;
        }
        _pause.Cancel();
        return worker;
    }

    internal Task ResumeAsync()
    {
        lock (_gate)
        {
            Check(_phase == Phase.Paused, "resume requires an acknowledged pause");
            _phase = Phase.Resuming;
            return _worker = Task.Run(() => RunAsync(resume: true));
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

    private async Task RunAsync(bool resume)
    {
        try
        {
            // Bound each network operation, not the time a user leaves a task paused.
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
            deadline.CancelAfter(TimeSpan.FromSeconds(20));
            var token = deadline.Token;
            token.ThrowIfCancellationRequested();
            var saved = resume ? ReadPrefix() : null;
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start(1);
            using var client = Client(listener);
            if (saved == null) await ReceivePrefixAsync(client, listener, token);
            else await ReceiveSuffixAsync(client, listener, saved, token);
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
        }
    }

    private async Task ReceivePrefixAsync(HttpClient client, TcpListener listener, CancellationToken token)
    {
        using var start = CancellationTokenSource.CreateLinkedTokenSource(token, _pause.Token);
        RequestCount++;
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
            CheckLayout(paused: false);
            WriteNew(Part, interrupted.Saved!.Bytes);
            WriteNew(Index, Encoding.UTF8.GetBytes(Checkpoint));
            ReadPrefix();
            _phase = Phase.Paused;
        }
    }

    private async Task ReceiveSuffixAsync(HttpClient client, TcpListener listener, Partial saved,
        CancellationToken token)
    {
        var suffix = new Reply(206, _source[Cut..], Total - Cut, $"bytes {Cut}-{Total - 1}/{Total}");
        RequestCount++;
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

    private Partial ReadPrefix()
    {
        CheckLayout(paused: true);
        Check(DownloadsFixture.Read(Root, Checkpoint).Result ==
            DownloadsFixture.Outcome.Paused, "paused identity or files changed");
        using var file = DownloadsFixture.OpenRegular(Part);
        Check(file.Length == Cut && file.Length > 0 && file.Length < Total, "invalid partial length");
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
        if (_lease != null) _lease.Dispose(); // restart scope outlives either app process
        else
        {
            DeleteFiles(Root);
            Directory.Delete(Root);
        }
    }

    private static void DeleteFiles(string root)
    {
        CheckDirectory(root);
        var media = Path.Combine(root, DownloadsFixture.MediaFile);
        var index = Path.Combine(root, DownloadsFixture.IndexFile);
        foreach (var file in new[] { media + ".part", media, index, media + ".new", index + ".new" }) File.Delete(file);
    }
}
