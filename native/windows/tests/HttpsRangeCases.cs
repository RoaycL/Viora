using System;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Client = Viora.WinUI.ProviderDiscovery.HttpsProvider;
using Reason = Viora.WinUI.ProviderDiscovery.HttpsProvider.Reason;

internal static class HttpsRangeCases
{
    internal const string SampleTag = "\"viora,Media-v1!\"";
    private const string ReplacementTag = "\"viora,Media-replacement!\"";
    private const string Item = "film 1";
    private const string Source = "preferred α";
    private const string SpanTarget = "/Videos/film%201/stream.mp4?Static=true&MediaSourceId=preferred%20%CE%B1";
    private const string MetadataTarget = "/Items/film%201/PlaybackInfo?UserId=a%20b&IsPlayback=false&AutoOpenLiveStream=false";
    private const string Metadata = """
        {"PlaySessionId":"range-session","MediaSources":[
          {"Id":"preferred α","Container":"mp4","Protocol":"File","SupportsDirectPlay":true,
           "MediaStreams":[{"Type":"Video","Codec":"h264"},{"Type":"Audio","Codec":"aac"}]}]}
        """;

    private static void Check(bool ok)
    {
        if (!ok) throw new InvalidOperationException("Synthetic HTTPS Range verification failed.");
    }

    internal static byte[] Sample(string path)
    {
        using var file = File.OpenRead(path);
        var b64 = new byte[96 * 1024 + 1];
        int n = file.ReadAtLeast(b64, b64.Length, false);
        Check(n < b64.Length);
        using var compressed = new MemoryStream(Convert.FromBase64String(Encoding.ASCII.GetString(b64, 0, n)));
        using var gzip = new GZipStream(compressed, CompressionMode.Decompress);
        var sample = new byte[847742];
        gzip.ReadExactly(sample);
        Check(gzip.ReadByte() == -1 &&
            Convert.ToHexString(SHA256.HashData(sample)).Equals(
                "89b0337447d4cc322e6bc0debf18370a2856cbaa79fddab2ae4415c8b6dcb005", StringComparison.OrdinalIgnoreCase));
        return sample;
    }

    internal static async Task Run(Fixture server, Fixture alternate, X509Certificate2 root, string login, string token, string fixturePath)
    {
        byte[] sample = Sample(fixturePath);
        string redirect = alternate.Origin + "/redirect-sink";
        async Task Reject(Func<Task> call, Reason reason, Reason? other = null, string? mode = null)
        {
            try { await call(); }
            catch (Client.Failure ex) when (ex.Code == reason || ex.Code == other)
            {
                string output = ex.ToString();
                Check(ex.InnerException is null && !output.Contains(token) && !output.Contains("fixture-password") &&
                    !output.Contains(redirect) && !output.Contains(SampleTag) && !output.Contains(ReplacementTag));
                return;
            }
            throw new InvalidOperationException($"Expected Range rejection: {reason} ({mode})");
        }

        async Task<Client.Account> SignIn(Client client, int provider, string prefix)
        {
            string product = provider == 1 ? "Emby Server" : "Jellyfin Server";
            server.Expect(provider, prefix + "/System/Info/Public", "{\"Id\":\"synthetic-server\",\"ProductName\":\"" + product + "\"}");
            var probe = await client.DiscoverAsync();
            server.Expect(provider, prefix + "/Users/AuthenticateByName", login);
            return await client.LoginAsync(probe);
        }

        async Task<Client.PlaybackReceipt> Pick(Client client, Client.Account account, int provider, string prefix)
        {
            server.Expect(provider, prefix + MetadataTarget, Metadata, token, postBody: """{"UserId":"a b"}""");
            return await client.InspectPlaybackAsync(account, Item, Source);
        }

        async Task<Client.MediaLease> Boot(Client client, Client.Account account, Client.PlaybackReceipt pick,
            int provider = 2, string prefix = "", byte[]? entity = null, string tag = SampleTag)
        {
            server.ExpectRange(provider, prefix + SpanTarget, token, 0, 0, entity ?? sample, ifRange: null, responseTag: tag);
            var media = await client.OpenMediaLeaseAsync(account, pick);
            Check(media.Size == (entity ?? sample).LongLength);
            return media;
        }

        async Task Retired(Client a, Client.Account account, Client.MediaLease lease)
        {
            await Reject(() => a.ReadMediaRangeAsync(account, lease, 0, 0), Reason.Stale);
            await Reject(() => Task.Run(() => a.PublishMediaBytes(account, lease, default,
                () => throw new InvalidOperationException("Retired media published."))), Reason.Stale);
        }

        const string path = "/proxy/%E8%A7%86%E9%A2%91";
        foreach (int provider in new[] { 1, 2 })
        {
            string prefix = provider == 1 ? path + "/emby" : path;
            using var client = new Client(server.Origin + path, provider, server.Port, root);
            using var foreign = new Client(alternate.Origin + path, provider, alternate.Port, root);
            var account = await SignIn(client, provider, prefix);
            var receipt = await Pick(client, account, provider, prefix);
            await Reject(() => foreign.OpenMediaLeaseAsync(account, receipt), Reason.Stale);
            await Reject(() => client.OpenMediaLeaseAsync(account, new Client.PlaybackReceipt(Item, Source, "range-session")), Reason.Stale);
            var media = await Boot(client, account, receipt, provider, prefix);
            await Reject(() => client.OpenMediaLeaseAsync(account, receipt), Reason.Stale);
            await Reject(() => foreign.ReadMediaRangeAsync(account, media, 0, 5), Reason.Stale);
            await Reject(() => client.ReadMediaRangeAsync(account, new Client.MediaLease(media.Size), 0, 5), Reason.Stale);
            foreach (var (first, last) in new[] { (-1L, 0L), (5L, 4L), (0L, 65536L), (0L, long.MaxValue), (0L, sample.LongLength) })
                await Reject(() => client.ReadMediaRangeAsync(account, media, first, last), Reason.InvalidEndpoint);
            int checkedBytes = 0;
            foreach (var (first, last) in new[] { (0, 65535), (120000, 185535), (330601, 396136), (650921, 716456),
                (sample.Length - 73, sample.Length - 1) })
            {
                server.ExpectRange(provider, prefix + SpanTarget, token, first, last, sample);
                byte[] got = await client.ReadMediaRangeAsync(account, media, first, last);
                Check(got.AsSpan().SequenceEqual(sample.AsSpan(first, last - first + 1)));
                checkedBytes += got.Length;
            }
            Check(checkedBytes >= 256 * 1024);
            var revised = await Pick(client, account, provider, prefix);
            await Retired(client, account, media);
            Check(client.OwnsPlayback(account, revised));
            server.Verify();
            alternate.Verify();
        }

        using var api = new Client(server.Origin, 2, server.Port, root);
        var active = await SignIn(api, 2, "");
        foreach (string kind in new[] { "whole", "unsatisfiable", "wrong-first", "wrong-last", "invalid-total",
            "long-length", "missing-tag", "weak-tag", "duplicate-tag", "malformed-tag", "obs-tag", "long-tag", "truncated", "redirect" })
        {
            var selected = await Pick(api, active, 2, "");
            server.ExpectRange(2, SpanTarget, token, 0, 0, sample, kind, redirect, ifRange: null);
            var reason = kind == "redirect" ? Reason.Redirect : Reason.InvalidResponse;
            await Reject(() => api.OpenMediaLeaseAsync(active, selected), reason, kind == "truncated" ? Reason.Unavailable : null, "probe:" + kind);
            await Reject(() => api.OpenMediaLeaseAsync(active, selected), Reason.Stale);
            server.Verify();
            alternate.Verify();
        }

        byte[] changed = (byte[])sample.Clone();
        changed[65535] ^= 0x7f;
        foreach (string kind in new[] { "same-size-206", "same-size-200", "unsatisfiable", "wrong-first", "wrong-last", "wrong-total",
            "long-length", "missing-tag", "weak-tag", "duplicate-tag", "duplicate-content-range",
            "wrong-type", "multipart", "encoded", "chunked", "truncated", "redirect" })
        {
            var receipt = await Pick(api, active, 2, "");
            var pin = await Boot(api, active, receipt);
            server.ExpectRange(2, SpanTarget, token, 65535, 65653,
                kind.StartsWith("same-size-", StringComparison.Ordinal) ? changed : sample, kind, redirect);
            await Reject(() => api.ReadMediaRangeAsync(active, pin, 65535, 65653),
                kind == "redirect" ? Reason.Redirect : Reason.InvalidResponse, kind == "truncated" ? Reason.Unavailable : null, "range:" + kind);
            await Retired(api, active, pin);
            await Reject(() => api.OpenMediaLeaseAsync(active, receipt), Reason.Stale);
            server.Verify();
            alternate.Verify();
        }
        var replacement = await Boot(api, active, await Pick(api, active, 2, ""), entity: changed, tag: ReplacementTag);
        server.ExpectRange(2, SpanTarget, token, 65535, 65535, changed, ifRange: ReplacementTag, responseTag: ReplacementTag);
        Check(await api.ReadMediaRangeAsync(active, replacement, 65535, 65535) is [var changedByte] && changedByte == changed[65535]);
        api.RetireMediaLease(active, replacement);
        await Retired(api, active, replacement);

        async Task<(Task<T> Pending, TaskCompletionSource Release)> Hold<T>(int last, Func<Task<T>> start, string? tag)
        {
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            server.ExpectRange(2, SpanTarget, token, 0, last, sample, hold: ctx =>
            {
                started.SetResult();
                return release.Task.WaitAsync(ctx.RequestAborted);
            }, ifRange: tag);
            Task<T> pending = start();
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            return (pending, release);
        }

        using (var cancellation = new CancellationTokenSource())
        {
            var attempt = await Pick(api, active, 2, "");
            var held = await Hold(0, () => api.OpenMediaLeaseAsync(active, attempt, cancellation.Token), tag: null);
            await Reject(() => api.OpenMediaLeaseAsync(active, attempt), Reason.Stale);
            cancellation.Cancel();
            try { await held.Pending; Check(false); }
            catch (OperationCanceledException e) when (e.CancellationToken == cancellation.Token) { }
            held.Release.TrySetResult();
            await Reject(() => api.OpenMediaLeaseAsync(active, attempt), Reason.Stale);
        }

        var oldProbe = await Pick(api, active, 2, "");
        var old = await Hold(0, () => api.OpenMediaLeaseAsync(active, oldProbe), tag: null);
        active = await SignIn(api, 2, "");
        old.Release.SetResult();
        await Reject(() => old.Pending, Reason.Stale);

        var current = await Boot(api, active, await Pick(api, active, 2, ""));
        using (var cancellation = new CancellationTokenSource())
        {
            var held = await Hold(127, () => api.ReadMediaRangeAsync(active, current, 0, 127, cancellation.Token), SampleTag);
            await Reject(() => api.ReadMediaRangeAsync(active, current, 128, 255), Reason.Busy);
            cancellation.Cancel(); // Native seek cancels one dispatch but does not re-pin.
            try { await held.Pending; Check(false); }
            catch (OperationCanceledException e) when (e.CancellationToken == cancellation.Token) { }
            held.Release.TrySetResult();
        }
        server.ExpectRange(2, SpanTarget, token, 23, 23, sample);
        Check(await api.ReadMediaRangeAsync(active, current, 23, 23) is [var one] && one == sample[23]);

        var stale = await Hold(127, () => api.ReadMediaRangeAsync(active, current, 0, 127), SampleTag);
        active = await SignIn(api, 2, "");
        stale.Release.TrySetResult();
        await Reject(() => stale.Pending, Reason.Stale);
        await Retired(api, active, current);
        current = await Boot(api, active, await Pick(api, active, 2, ""));
        server.ExpectRange(2, SpanTarget, token, 23, 23, sample, "unauthorized");
        await Reject(() => api.ReadMediaRangeAsync(active, current, 23, 23), Reason.Unauthorized);
        await Retired(api, active, current);

        // Large virtual entity: actual TLS bootstrap and last-byte request, without a large file.
        active = await SignIn(api, 2, "");
        var sparsePick = await Pick(api, active, 2, "");
        server.ExpectRangeBody(2, SpanTarget, token, 0, 0, long.MaxValue, new byte[] { 0xA5 }, ifRange: null);
        var sparse = await api.OpenMediaLeaseAsync(active, sparsePick);
        Check(sparse.Size == long.MaxValue);
        using var group = new Viora.WinUI.HttpsMediaCursorGroup(sparse.Size,
            (first, last, cancel) => api.ReadMediaRangeAsync(active, sparse, first, last, cancel),
            (cancel, publish) => api.PublishMediaBytes(active, sparse, cancel, publish));
        using var cursor = group.Open(long.MaxValue - 1);
        server.ExpectRangeBody(2, SpanTarget, token, long.MaxValue - 1, long.MaxValue - 1,
            long.MaxValue, new byte[] { 0x5A });
        Check(await cursor.ReadAsync(uint.MaxValue, false, bytes => bytes, default) is [0x5A] &&
            cursor.Position == long.MaxValue);
        Check((await cursor.ReadAsync(uint.MaxValue, false, bytes => bytes, default)).Length == 0);
        api.RetireMediaLease(active, sparse);
        await Retired(api, active, sparse);
        server.Verify();
        alternate.Verify();
        Console.WriteLine("viora_https_range=passed");
    }
}

sealed partial class Fixture
{
    private static bool RangeRequest(HttpContext ctx, int provider, string target, string token, string? ifRange,
        long first, long last, int port)
    {
        var r = ctx.Request;
        string identity = "MediaBrowser Client=\"Viora\", Device=\"Native Fixture\", DeviceId=\"viora-loopback\", Version=\"1\"";
        if (provider == 2) identity += $", Token=\"{token}\"";
        return ctx.Features.Get<IHttpRequestFeature>()?.RawTarget == target && r.Host.Value == $"127.0.0.1:{port}" &&
            r.Method == "GET" && r.Protocol == "HTTP/1.1" && r.ContentLength is not > 0 && !r.Headers.ContainsKey("Cookie") &&
            r.Headers[provider == 1 ? "X-Emby-Authorization" : "Authorization"] == identity &&
            !r.Headers.ContainsKey(provider == 1 ? "Authorization" : "X-Emby-Authorization") &&
            (provider == 1 ? r.Headers["X-Emby-Token"] == token : !r.Headers.ContainsKey("X-Emby-Token")) &&
            (ifRange is null ? !r.Headers.ContainsKey("If-Range") : r.Headers.IfRange == ifRange) &&
            !r.Headers.ContainsKey("If-Modified-Since") && !r.Headers.ContainsKey("If-Unmodified-Since") &&
            r.Headers.Connection == "close" && r.Headers.Range == FormattableString.Invariant($"bytes={first}-{last}") &&
            r.Headers.AcceptEncoding == "identity" && r.Headers.Accept == "video/mp4";
    }

    // Bootstrap doesn't count as a decoder read or seek witness.
    internal void ServeVerifiedRanges(int provider, string target, string token, byte[] sample, Action<int, int> accepted)
    {
        int probed = 0;
        SetFallback(async ctx =>
        {
            var r = ctx.Request;
            string range = r.Headers.Range.ToString();
            var bounds = range.StartsWith("bytes=", StringComparison.Ordinal) ? range[6..].Split('-') : [];
            bool boot = !r.Headers.ContainsKey("If-Range");
            if (bounds.Length != 2 ||
                !int.TryParse(bounds[0], NumberStyles.None, CultureInfo.InvariantCulture, out int first) ||
                !int.TryParse(bounds[1], NumberStyles.None, CultureInfo.InvariantCulture, out int last) ||
                first < 0 || last < first || last >= sample.Length || last - first >= 64 * 1024 ||
                !RangeRequest(ctx, provider, target, token, boot ? null : HttpsRangeCases.SampleTag, first, last, Port) ||
                (boot ? first != 0 || last != 0 || Interlocked.Exchange(ref probed, 1) != 0 : Volatile.Read(ref probed) != 1))
            {
                Unexpected(ctx);
                return;
            }
            if (!boot) accepted(first, last);
            var reply = ctx.Response;
            reply.StatusCode = 206;
            reply.ContentLength = last - first + 1;
            reply.ContentType = "video/mp4";
            reply.Headers.ETag = HttpsRangeCases.SampleTag;
            reply.Headers.ContentRange = FormattableString.Invariant($"bytes {first}-{last}/{sample.Length}");
            await reply.Body.WriteAsync(sample.AsMemory(first, last - first + 1), ctx.RequestAborted);
        });
    }

    internal void ExpectRange(int provider, string target, string token, int first, int last, byte[] sample,
        string kind = "valid", string? location = null, Func<HttpContext, Task>? hold = null,
        string? ifRange = HttpsRangeCases.SampleTag, string responseTag = HttpsRangeCases.SampleTag) =>
        ExpectRangeBody(provider, target, token, first, last, sample.LongLength,
            kind == "same-size-200" ? sample : sample.AsMemory(first, last - first + 1),
            kind, location, hold, ifRange, responseTag);

    internal void ExpectRangeBody(int provider, string target, string token, long first, long last, long size,
        ReadOnlyMemory<byte> bytes, string kind = "valid", string? location = null, Func<HttpContext, Task>? hold = null,
        string? ifRange = HttpsRangeCases.SampleTag, string responseTag = HttpsRangeCases.SampleTag)
    {
        _steps.Enqueue(async ctx =>
        {
            if (!RangeRequest(ctx, provider, target, token, ifRange, first, last, Port))
            {
                Unexpected(ctx);
                return;
            }

            var response = ctx.Response;
            response.StatusCode = kind switch
            {
                "whole" or "same-size-200" => 200, "unsatisfiable" => 416, "redirect" => 307, "unauthorized" => 401, _ => 206,
            };
            response.ContentType = kind switch
            {
                "wrong-type" => "audio/mp4", "multipart" => "multipart/byteranges; boundary=fake", _ => "video/mp4",
            };
            response.Headers.LastModified = "Wed, 16 Dec 2026 03:04:05 GMT"; // unchanged even for replacements
            if (kind == "redirect") response.Headers.Location = location;
            if (kind != "missing-tag")
                response.Headers.ETag = kind switch
                {
                    "weak-tag" => "W/" + responseTag,
                    "malformed-tag" => "no-quotes",
                    "obs-tag" => "\"viora-é\"",
                    "long-tag" => "\"" + new string('x', 255) + "\"",
                    "same-size-206" or "same-size-200" => "\"viora,Media-replacement!\"",
                    _ => responseTag,
                };
            if (kind == "duplicate-tag") response.Headers.Append("ETag", responseTag);
            if (kind == "encoded") response.Headers.ContentEncoding = "gzip";
            long lower = kind == "wrong-first" ? first + 1 : first;
            long upper = kind == "wrong-last" ? last + 1 : last;
            long total = kind switch { "wrong-total" => size + 1, "invalid-total" => 0, _ => size };
            if (response.StatusCode == 206)
                response.Headers.ContentRange = FormattableString.Invariant($"bytes {lower}-{upper}/{total}");
            if (kind == "duplicate-content-range") response.Headers.Append("Content-Range", response.Headers.ContentRange);
            if (kind == "chunked") response.Headers.TransferEncoding = "chunked";
            else response.ContentLength = bytes.Length + (kind == "long-length" ? 1 : 0);
            if (hold is not null)
            {
                await response.StartAsync();
                await hold(ctx);
            }
            await response.Body.WriteAsync(kind == "truncated" ? bytes[..^1] : bytes);
            if (kind == "long-length") await response.Body.WriteAsync(new byte[1]);
            if (kind == "truncated")
            {
                await response.Body.FlushAsync();
                ctx.Abort();
            }
        });
    }
}
