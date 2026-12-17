using System;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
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
        var sample = new byte[Client.FixtureMediaSize];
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
        async Task Reject(Func<Task> call, Reason reason, Reason? other = null)
        {
            try { await call(); }
            catch (Client.Failure ex) when (ex.Code == reason || ex.Code == other)
            {
                string output = ex.ToString();
                Check(ex.InnerException is null && !output.Contains(token) &&
                    !output.Contains("fixture-password") && !output.Contains(redirect));
                return;
            }
            throw new InvalidOperationException($"Expected Range rejection: {reason}");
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

        const string path = "/proxy/%E8%A7%86%E9%A2%91";
        foreach (int provider in new[] { 1, 2 })
        {
            string prefix = provider == 1 ? path + "/emby" : path;
            using var client = new Client(server.Origin + path, provider, server.Port, root);
            using var foreign = new Client(alternate.Origin + path, provider, alternate.Port, root);
            var account = await SignIn(client, provider, prefix);
            var receipt = await Pick(client, account, provider, prefix);
            await Reject(() => foreign.ReadMediaRangeAsync(account, receipt, 0, 5), Reason.Stale);
            await Reject(() => client.ReadMediaRangeAsync(account, new Client.PlaybackReceipt(Item, Source, "range-session"), 0, 5),
                Reason.Stale);
            foreach (var (first, last) in new[] { (-1L, 0L), (5L, 4L), (0L, 65536L), (0L, long.MaxValue), (0L, sample.LongLength) })
                await Reject(() => client.ReadMediaRangeAsync(account, receipt, first, last), Reason.InvalidEndpoint);
            int checkedBytes = 0;
            foreach (var (first, last) in new[] { (0, 65535), (120000, 185535), (330601, 396136), (650921, 716456),
                (sample.Length - 73, sample.Length - 1) })
            {
                server.ExpectRange(provider, prefix + SpanTarget, token, first, last, sample);
                byte[] got = await client.ReadMediaRangeAsync(account, receipt, first, last);
                Check(got.AsSpan().SequenceEqual(sample.AsSpan(first, last - first + 1)));
                checkedBytes += got.Length;
            }
            Check(checkedBytes >= 256 * 1024);
            var revised = await Pick(client, account, provider, prefix);
            await Reject(() => client.ReadMediaRangeAsync(account, receipt, 0, 5), Reason.Stale);
            Check(client.OwnsPlayback(account, revised));
            server.Verify();
            alternate.Verify();
        }

        using var api = new Client(server.Origin, 2, server.Port, root);
        var active = await SignIn(api, 2, "");
        var pick = await Pick(api, active, 2, "");
        foreach (string kind in new[] { "whole", "unsatisfiable", "wrong-first", "wrong-last", "wrong-total",
            "long-length", "missing-tag", "weak-tag", "changed-tag", "duplicate-tag", "duplicate-content-range",
            "wrong-type", "multipart", "encoded", "chunked", "truncated", "redirect" })
        {
            server.ExpectRange(2, SpanTarget, token, 65535, 65653, sample, kind, redirect);
            var reason = kind == "redirect" ? Reason.Redirect : Reason.InvalidResponse;
            await Reject(() => api.ReadMediaRangeAsync(active, pick, 65535, 65653), reason,
                kind == "truncated" ? Reason.Unavailable : null);
            server.Verify();
            alternate.Verify();
        }

        async Task<(Task<byte[]> Pending, TaskCompletionSource Release)> Hold(CancellationToken cancel = default)
        {
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            server.ExpectRange(2, SpanTarget, token, 0, 127, sample, hold: ctx =>
            {
                started.SetResult();
                return release.Task.WaitAsync(ctx.RequestAborted);
            });
            Task<byte[]> pending = api.ReadMediaRangeAsync(active, pick, 0, 127, cancel);
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            return (pending, release);
        }

        using (var cancellation = new CancellationTokenSource())
        {
            var held = await Hold(cancellation.Token);
            await Reject(() => api.ReadMediaRangeAsync(active, pick, 128, 255), Reason.Busy);
            cancellation.Cancel();
            try { await held.Pending; Check(false); }
            catch (OperationCanceledException e) when (e.CancellationToken == cancellation.Token) { }
            held.Release.TrySetResult();
            server.Verify();
        }
        var stale = await Hold();
        var next = await SignIn(api, 2, "");
        stale.Release.TrySetResult();
        await Reject(() => stale.Pending, Reason.Stale);
        await Reject(() => api.ReadMediaRangeAsync(next, pick, 0, 5), Reason.Stale);
        pick = await Pick(api, next, 2, "");
        server.ExpectRange(2, SpanTarget, token, 23, 23, sample);
        Check(await api.ReadMediaRangeAsync(next, pick, 23, 23) is [var only] && only == sample[23]);
        server.ExpectRange(2, SpanTarget, token, 23, 23, sample, "unauthorized");
        await Reject(() => api.ReadMediaRangeAsync(next, pick, 23, 23), Reason.Unauthorized);
        await Reject(() => api.ReadMediaRangeAsync(next, pick, 23, 23), Reason.Stale);
        server.Verify();
        alternate.Verify();
        Console.WriteLine("viora_https_range=passed");
    }
}

sealed partial class Fixture
{
    // Dynamic decoder reads are still constrained to the exact fixture route.
    internal void ServeVerifiedRanges(int provider, string target, string token, byte[] sample, Action<int, int> accepted)
    {
        SetFallback(async ctx =>
        {
            var r = ctx.Request;
            string identity = "MediaBrowser Client=\"Viora\", Device=\"Native Fixture\", DeviceId=\"viora-loopback\", Version=\"1\"";
            if (provider == 2) identity += $", Token=\"{token}\"";
            string range = r.Headers.Range.ToString();
            var bounds = range.StartsWith("bytes=", StringComparison.Ordinal) ? range[6..].Split('-') : [];
            if (ctx.Features.Get<IHttpRequestFeature>()?.RawTarget != target ||
                r.Host.Value != $"127.0.0.1:{Port}" || r.Method != "GET" || r.Protocol != "HTTP/1.1" ||
                r.ContentLength is > 0 || r.Headers.ContainsKey("Cookie") ||
                r.Headers[provider == 1 ? "X-Emby-Authorization" : "Authorization"] != identity ||
                r.Headers.ContainsKey(provider == 1 ? "Authorization" : "X-Emby-Authorization") ||
                (provider == 1 ? r.Headers["X-Emby-Token"] != token : r.Headers.ContainsKey("X-Emby-Token")) ||
                r.Headers.IfRange != Client.FixtureMediaETag || r.Headers.Connection != "close" ||
                r.Headers.AcceptEncoding != "identity" || r.Headers.Accept != "video/mp4" || bounds.Length != 2 ||
                !int.TryParse(bounds[0], NumberStyles.None, CultureInfo.InvariantCulture, out int first) ||
                !int.TryParse(bounds[1], NumberStyles.None, CultureInfo.InvariantCulture, out int last) ||
                first < 0 || last < first || last >= sample.Length || last - first >= 64 * 1024)
            {
                Unexpected(ctx);
                return;
            }
            accepted(first, last);
            var reply = ctx.Response;
            reply.StatusCode = 206;
            reply.ContentLength = last - first + 1;
            reply.ContentType = "video/mp4";
            reply.Headers.ETag = Client.FixtureMediaETag;
            reply.Headers.ContentRange = FormattableString.Invariant($"bytes {first}-{last}/{sample.Length}");
            await reply.Body.WriteAsync(sample.AsMemory(first, last - first + 1), ctx.RequestAborted);
        });
    }

    internal void ExpectRange(int provider, string target, string token, int first, int last, byte[] sample,
        string kind = "valid", string? location = null, Func<HttpContext, Task>? hold = null)
    {
        _steps.Enqueue(async ctx =>
        {
            var r = ctx.Request;
            string interval = FormattableString.Invariant($"bytes={first}-{last}");
            string identity = "MediaBrowser Client=\"Viora\", Device=\"Native Fixture\", DeviceId=\"viora-loopback\", Version=\"1\"";
            if (provider == 2) identity += $", Token=\"{token}\"";
            if (ctx.Features.Get<IHttpRequestFeature>()?.RawTarget != target || r.Host.Value != $"127.0.0.1:{Port}" ||
                r.Method != "GET" || r.Protocol != "HTTP/1.1" || r.ContentLength is > 0 || r.Headers.ContainsKey("Cookie") ||
                r.Headers[provider == 1 ? "X-Emby-Authorization" : "Authorization"] != identity ||
                r.Headers.ContainsKey(provider == 1 ? "Authorization" : "X-Emby-Authorization") ||
                (provider == 1 ? r.Headers["X-Emby-Token"] != token : r.Headers.ContainsKey("X-Emby-Token")) ||
                r.Headers.Connection != "close" || r.Headers.Range != interval ||
                r.Headers.IfRange != Client.FixtureMediaETag || r.Headers.AcceptEncoding != "identity" ||
                r.Headers.Accept != "video/mp4")
            {
                Interlocked.Increment(ref _unexpected);
                ctx.Response.StatusCode = 400;
                return;
            }
            var response = ctx.Response;
            response.StatusCode = kind switch
            {
                "whole" => 200, "unsatisfiable" => 416, "redirect" => 307, "unauthorized" => 401, _ => 206,
            };
            response.ContentType = kind switch
            {
                "wrong-type" => "audio/mp4", "multipart" => "multipart/byteranges; boundary=fake", _ => "video/mp4",
            };
            if (kind == "redirect") response.Headers.Location = location;
            if (kind != "missing-tag")
                response.Headers.ETag = kind switch
                {
                    "weak-tag" => "W/" + Client.FixtureMediaETag, "changed-tag" => "\"viora-other-v1\"",
                    _ => Client.FixtureMediaETag,
                };
            if (kind == "duplicate-tag") response.Headers.Append("ETag", Client.FixtureMediaETag);
            if (kind == "encoded") response.Headers.ContentEncoding = "gzip";
            long lower = kind == "wrong-first" ? first + 1 : first;
            long upper = kind == "wrong-last" ? last + 1 : last;
            long total = kind == "wrong-total" ? sample.Length + 1 : sample.Length;
            response.Headers.ContentRange = FormattableString.Invariant($"bytes {lower}-{upper}/{total}");
            if (kind == "duplicate-content-range") response.Headers.Append("Content-Range", response.Headers.ContentRange);
            int count = last - first + 1;
            if (kind == "chunked") response.Headers.TransferEncoding = "chunked";
            else response.ContentLength = count + (kind == "long-length" ? 1 : 0);
            if (hold is not null)
            {
                await response.StartAsync();
                await hold(ctx);
            }
            await response.Body.WriteAsync(sample.AsMemory(first, kind == "truncated" ? count - 1 : count));
            if (kind == "long-length") await response.Body.WriteAsync(new byte[1]);
            if (kind == "truncated")
            {
                await response.Body.FlushAsync();
                ctx.Abort(); // declared complete range never arrives
            }
        });
    }
}
