using System.Net;
using System.Net.Sockets;

namespace Viora.WinUI;

internal sealed partial class DownloadRangeLoopback
{
    internal static async Task VerifyAsync(byte[] clip)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var client = Client(listener);

        async Task<Result> Probe(Reply reply, Partial? saved = null)
        {
            var serve = ServeAsync(listener, reply, saved, timeout.Token);
            var transfer = TransferAsync(client, saved, timeout.Token);
            await Task.WhenAll(serve, transfer);
            return await transfer;
        }

        const int cut = 1024;
        var full = new Reply(200, clip, Total);
        var clean = await Probe(full);
        Check(clean is { Plan: 1, Finish: 3, Verified: not null } && clean.Verified.SequenceEqual(clip),
            "clean 200");

        var interrupted = await Probe(full with { Body = clip[..cut] });
        Check(interrupted is { Plan: 1, Finish: < 0, Verified: null, Saved.ETag: Tag } &&
            interrupted.Saved.Bytes.SequenceEqual(clip[..cut]), "short 200 must retain only the observed prefix");
        var saved = interrupted.Saved!;
        var suffix = new Reply(206, clip[cut..], Total - cut, $"bytes {cut}-{Total - 1}/{Total}");
        var resumed = await Probe(suffix, saved);
        Check(resumed is { Plan: 2, Finish: 3, Verified: not null } && resumed.Verified.SequenceEqual(clip),
            "matching strong validator and exact suffix");
        var restart = await Probe(full with { ETag = "\"viora-v2\"" }, saved);
        Check(restart is { Plan: 1, Finish: 3, Verified: not null } && restart.Verified.SequenceEqual(clip),
            "ignored range must restart in new staging");

        foreach (var (reason, reply) in new (string, Reply)[]
        {
            ("changed ETag", suffix with { ETag = "\"viora-v2\"" }),
            ("weak ETag", suffix with { ETag = "W/" + Tag }),
            ("missing ETag", suffix with { ETag = null }),
            ("duplicate ETag", suffix with { ExtraHeader = "ETag: \"viora-v2\"" }),
            ("duplicate Content-Range", suffix with { ExtraHeader = "Content-Range: " + suffix.Range }),
            ("transfer encoding", suffix with { ExtraHeader = "Transfer-Encoding: chunked" }),
            ("duplicate type", suffix with { ExtraHeader = "Content-Type: video/mp4\r\nContent-Type: multipart/byteranges" }),
            ("encoded body", suffix with { ExtraHeader = "Content-Encoding: gzip" }),
            ("multipart body", suffix with { ExtraHeader = "Content-Type: multipart/byteranges; boundary=BAD" }),
            ("malformed range on 200", full with { Range = "bytes broken" }),
            ("missing Content-Range", suffix with { Range = null }),
            ("malformed Content-Range", suffix with { Range = "bytes broken" }),
            ("wrong range unit", suffix with { Range = $"items {cut}-{Total - 1}/{Total}" }),
            ("overlap", suffix with { Range = $"bytes {cut - 1}-{Total - 1}/{Total}" }),
            ("wrong total", suffix with { Range = $"bytes {cut}-{Total - 1}/{Total + 1}" }),
            ("wrong length", suffix with { Body = suffix.Body[..^1], Length = suffix.Length - 1 }),
            ("416 equal prefix size", new Reply(416, [], 0, $"bytes */{cut}")),
            ("416 equal expected size", new Reply(416, [], 0, $"bytes */{Total}")),
        })
        {
            var rejected = await Probe(reply, saved);
            Check(rejected is { Plan: < 0, Finish: null, Verified: null } && rejected.Saved == saved, reason);
        }

        var shortRetry = await Probe(suffix with { Body = suffix.Body[..^1] }, saved);
        Check(shortRetry is { Plan: 2, Finish: < 0, Verified: null } && shortRetry.Saved == saved,
            "short 206 must not commit");
        var wrong = clip[cut..];
        wrong[^1] ^= 1;
        var corrupt = await Probe(suffix with { Body = wrong }, saved);
        Check(corrupt is { Plan: 2, Finish: 3, Verified: null } && corrupt.Saved == saved,
            "completed transfer is not a digest check");
        Check(saved.Bytes.SequenceEqual(clip[..cut]), "original prefix changed");
        Console.WriteLine("Windows download loopback: short 200 resumed by If-Range; restart, invalid ranges, 416 and digest checked.");
    }

    internal static async Task VerifyControlsAsync(byte[] clip)
    {
        static void Refuse(Func<Task> action)
        {
            try { _ = action(); }
            catch (InvalidDataException) { return; }
            throw new InvalidOperationException("Out-of-order download action accepted.");
        }

        static async Task Pause(DownloadRangeLoopback task)
        {
            Refuse(task.ResumeAsync);
            var first = task.StartAsync();
            Refuse(task.StartAsync);
            await first;
            Check(task.State == Phase.Downloading && task.Received == Cut && !Directory.EnumerateFileSystemEntries(task.Root).Any(),
                $"first GET failed or prewrote the sample: {task.Failure}");
            Refuse(task.ResumeAsync);
            await task.PauseAsync();
            Refuse(task.PauseAsync);
            Check(task.State == Phase.Paused && task._worker.IsCompleted &&
                DownloadsFixture.Read(task.Root).Result == DownloadsFixture.Outcome.Paused &&
                !File.Exists(task.Media) && File.ReadAllBytes(task.Part).SequenceEqual(task._source[..Cut]),
                $"pause did not checkpoint the actual prefix: {task.Failure}");
        }

        await using (var task = new DownloadRangeLoopback(clip))
        {
            await Pause(task);
            var contenders = Enumerable.Range(0, 4).Select(_ => Task.Run(async () =>
            {
                try { await task.ResumeAsync(); return true; }
                catch (InvalidDataException) { return false; }
            }));
            Check((await Task.WhenAll(contenders)).Count(accepted => accepted) == 1, "more than one resume writer");
            Refuse(task.ResumeAsync);
            Check(task.State == Phase.Completed && task.Received == Total && !File.Exists(task.Part) &&
                DownloadsFixture.Read(task.Root).Clip?.SequenceEqual(clip) == true,
                $"explicit resume did not publish exact clip: {task.Failure}");
            task.Cancel();
            Check(task.State == Phase.Completed, "late cancellation clobbered completion");
        }

        foreach (var edit in new Action<DownloadRangeLoopback>[]
        {
            task => File.Delete(task.Part),
            task => File.WriteAllBytes(task.Part, new byte[Cut]),
            task => File.WriteAllText(task.Index, task.Checkpoint.Replace("fixture-user-id", "other")),
            task => File.WriteAllText(task.Index, DownloadsFixture.PausedIndex(Cut - 1, task._session)),
            task => File.WriteAllBytes(task.Media, [7]),
        })
        {
            await using var task = new DownloadRangeLoopback(clip);
            await Pause(task);
            edit(task);
            if (File.Exists(task.Media))
                Check(DownloadsFixture.Read(task.Root).Result == DownloadsFixture.Outcome.Uncommitted, "two files");
            await task.ResumeAsync();
            Check(task.State == Phase.Failed && task.Failure != null &&
                (!File.Exists(task.Media) || File.ReadAllBytes(task.Media).SequenceEqual(new byte[] { 7 })),
                "resumed a removed, replaced, ambiguous or foreign copy");
        }

        await using (var task = new DownloadRangeLoopback(clip))
        {
            await task.StartAsync();
            task.Cancel();
            await task._worker;
            Check(task.State == Phase.Cancelled && !Directory.EnumerateFileSystemEntries(task.Root).Any(),
                "cancellation wrote a checkpoint");
        }
        await using (var task = new DownloadRangeLoopback(clip))
        {
            await Pause(task);
            Task resume;
            lock (task._gate)
            {
                resume = task.ResumeAsync();
                task.Cancel(); // invalidate the page before a worker can publish
            }
            await resume;
            Check(task.State == Phase.Cancelled && !File.Exists(task.Media) &&
                File.ReadAllBytes(task.Part).SequenceEqual(clip[..Cut]), "late callback published");
        }
        Console.WriteLine("Windows transfer controls: pause, explicit resume, duplicate guard, cancellation and stale files checked.");
    }

    // A fresh harness-owned directory outlives both child processes. Children may
    // release the exclusive lease, but can neither create a scope nor clean it up.
    internal sealed class RestartScope : IDisposable
    {
        internal Guid Id { get; } = Guid.NewGuid();
        internal string Root => RestartRoot(Id);
        internal RestartScope()
        {
            Check(!Directory.Exists(Root), "restart scope already exists");
            Directory.CreateDirectory(Root);
            CheckDirectory(Root);
            WriteNew(Path.Combine(Root, OwnerFile), Id.ToByteArray());
        }

        public void Dispose()
        {
            using (Claim(Id)) DeleteFiles(Root);
            File.Delete(Path.Combine(Root, OwnerFile));
            Directory.Delete(Root);
        }
    }

    internal static async Task VerifyRestartAsync(byte[] clip)
    {
        using var scope = new RestartScope();
        string index = Path.Combine(scope.Root, DownloadsFixture.IndexFile);
        string media = Path.Combine(scope.Root, DownloadsFixture.MediaFile);
        string part = media + ".part";
        string checkpoint = DownloadsFixture.PausedIndex(Cut, scope.Id);

        async Task RefuseRestore(string reason)
        {
            try { await using var duplicate = new DownloadRangeLoopback(clip, scope.Id, restore: true); }
            catch (Exception error) when (error is InvalidDataException or IOException) { return; }
            throw new InvalidOperationException("Reopened invalid checkpoint: " + reason);
        }

        await RefuseRestore("no checkpoint");
        await using (var before = new DownloadRangeLoopback(clip, scope.Id))
        {
            await before.StartAsync();
            await before.PauseAsync();
            Check(before.State == Phase.Paused && before.RequestCount == 1, "failed to pause before shutdown");
            await RefuseRestore("first writer still active");
        }

        Check(File.ReadAllText(index) == checkpoint && File.ReadAllBytes(part).SequenceEqual(clip[..Cut]),
            "closing a paused owner lost its checkpoint");
        foreach (var replacement in new[]
        {
            checkpoint.Replace("synthetic-emby", "wrong-server"), checkpoint.Replace("fixture-user-id", "wrong-user"),
            checkpoint.Replace("\na\n", "\nb\n"), checkpoint.Replace("\nsecond\n", "\nfirst\n"),
            checkpoint.Replace(Tag, "W/" + Tag), checkpoint.Replace(Tag, "\"viora-v2\""),
            DownloadsFixture.PausedIndex(Cut, Guid.NewGuid()), DownloadsFixture.PausedIndex(Cut - 1, scope.Id),
            checkpoint + "\n", DownloadsFixture.CompletedIndex,
        })
        {
            File.WriteAllText(index, replacement);
            await RefuseRestore("stale or malformed manifest");
        }
        File.WriteAllText(index, checkpoint);
        File.Delete(part);
        await RefuseRestore("missing prefix");
        foreach (byte[] invalid in new byte[][] { [], clip[..(Cut - 1)], clip, new byte[Cut] })
        {
            File.WriteAllBytes(part, invalid);
            await RefuseRestore("invalid prefix");
        }
        File.WriteAllBytes(part, clip[..Cut]);
        foreach (string conflict in new[] { media, media + ".new", index + ".new" })
        {
            File.WriteAllBytes(conflict, [7]);
            await RefuseRestore("conflicting final or stale staging");
            Check(File.ReadAllBytes(conflict).SequenceEqual(new byte[] { 7 }), "altered conflicting file");
            File.Delete(conflict);
        }

        await using (var stale = new DownloadRangeLoopback(clip, scope.Id, restore: true))
        {
            File.WriteAllBytes(part, new byte[Cut]); // after listing, before the explicit action
            await stale.ResumeAsync();
            Check(stale.State == Phase.Failed && stale.RequestCount == 0 && !File.Exists(media), "stale resume sent a GET");
        }
        File.WriteAllBytes(part, clip[..Cut]);
        await using (var after = new DownloadRangeLoopback(clip, scope.Id, restore: true))
        {
            await RefuseRestore("second restored writer");
            Check(after.State == Phase.Paused && after.Received == Cut && after.RequestCount == 0 &&
                after._worker.IsCompleted && !File.Exists(media), "automatic transfer after restart");
            await after.ResumeAsync();
            Check(after.State == Phase.Completed && after.RequestCount == 1 && !File.Exists(part) &&
                DownloadsFixture.Read(scope.Root).Clip?.SequenceEqual(clip) == true, "explicit restart did not complete");
        }
        await RefuseRestore("already committed");
        Console.WriteLine("Windows restart: exclusive owner, exact validator and prefix, no automatic GET, explicit resume checked.");
    }
}
