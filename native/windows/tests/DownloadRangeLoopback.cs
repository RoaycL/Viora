using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;

namespace Viora.WinUI;

// A single synthetic source and account, in memory only. The offline window smoke
// stays server-free. Rust decides whether a response may start, append or finish.
internal static class DownloadRangeLoopback
{
    private const string Tag = "\"viora-v1\"";
    private const int Total = CatalogPreview.FixtureClipLength;
    private sealed record Reply(int Status, byte[] Body, int Length, string? Range = null,
        string? ETag = Tag, string? ExtraHeader = null);
    private sealed record Partial(byte[] Bytes, string ETag);
    private sealed record Result(int Plan, int? Finish = null, Partial? Saved = null, byte[]? Verified = null);

    [DllImport("viora_core", EntryPoint = "viora_range_status_v1", ExactSpelling = true,
        CallingConvention = CallingConvention.Cdecl)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static extern int Status(int status, long partial, long total, long start, long end,
        long rangeTotal, long length, int strongMatch, long received, int complete);

    internal static async Task VerifyAsync(byte[] clip)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var client = new HttpClient(new SocketsHttpHandler
        {
            UseProxy = false, AllowAutoRedirect = false, UseCookies = false,
        }) { BaseAddress = new Uri($"http://{listener.LocalEndpoint}/") };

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

    private static async Task<Result> TransferAsync(HttpClient client, Partial? saved, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "fixture.mp4");
        request.Headers.AcceptEncoding.Add(new StringWithQualityHeaderValue("identity"));
        if (saved != null)
        {
            request.Headers.Range = new RangeHeaderValue(saved.Bytes.Length, null);
            request.Headers.IfRange = new RangeConditionHeaderValue(new EntityTagHeaderValue(saved.ETag));
        }
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
        var headers = response.Content.Headers;
        var raw = headers.NonValidated;
        var strong = response.Headers.NonValidated.TryGetValues("ETag", out var tags) && tags.Count == 1
            && response.Headers.ETag is { IsWeak: false, Tag: not "*" } etag ? etag.Tag : null;
        // A duplicate or unparseable range is not an absent one. Only pass a known
        // length to the scalar ABI for a single identity-encoded representation.
        var range = headers.ContentRange;
        bool invalid = !raw.TryGetValues("Content-Length", out var lengths) || lengths.Count != 1
            || headers.ContentType?.MediaType?.StartsWith("multipart/", StringComparison.OrdinalIgnoreCase) == true
            || raw.TryGetValues("Content-Encoding", out var encodings) &&
                (encodings.Count != 1 || !encodings.Single().Equals("identity", StringComparison.OrdinalIgnoreCase))
            || raw.TryGetValues("Content-Range", out var values) &&
                (values.Count != 1 || range == null || !range.Unit.Equals("bytes", StringComparison.OrdinalIgnoreCase));
        long length = invalid ? -1 : headers.ContentLength ?? -1;
        int Decide(long received, bool complete) => Status((int)response.StatusCode,
            saved?.Bytes.Length ?? 0, Total, range?.From ?? -1,
            range?.To ?? -1, range?.Length ?? -1, length,
            saved != null && saved.ETag == strong ? 1 : 0, received, complete ? 1 : 0);

        int plan = Decide(-1, false);
        if (plan < 0) return new Result(plan, Saved: saved);
        Check(plan is 1 or 2, "unexpected preflight decision");
        var candidate = new byte[Total + 1]; // also detect an overrun without unbounded buffering
        int offset = plan == 2 ? saved!.Bytes.Length : 0;
        if (plan == 2) saved!.Bytes.CopyTo(candidate, 0);
        using var body = await response.Content.ReadAsStreamAsync(token);
        int used = offset;
        bool eof = false;
        try
        {
            while (used < candidate.Length)
            {
                int count = await body.ReadAsync(candidate.AsMemory(used), token);
                if (count == 0) { eof = true; break; }
                used += count;
            }
        }
        catch (HttpIOException e) when (e.HttpRequestError == HttpRequestError.ResponseEnded)
        {
            // An advertised length followed by an early FIN is not a successful EOF.
        }
        int finish = Decide(used - offset, eof);
        if (finish == 3)
        {
            var bytes = candidate[..used];
            if (CatalogPreview.IsFixtureClip(bytes)) return new Result(plan, finish, Verified: bytes);
        }
        if (saved == null && !eof && strong != null && used is > 0 and < Total)
            saved = new Partial(candidate[..used], strong);
        return new Result(plan, finish, saved);
    }

    private static async Task ServeAsync(TcpListener listener, Reply reply, Partial? saved, CancellationToken token)
    {
        using var peer = await listener.AcceptTcpClientAsync(token);
        using var stream = peer.GetStream();
        using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
        Check(await reader.ReadLineAsync(token) == "GET /fixture.mp4 HTTP/1.1", "unexpected request");
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        while (await reader.ReadLineAsync(token) is { Length: > 0 } line)
        {
            int colon = line.IndexOf(':');
            Check(colon > 0 && headers.Count < 32, "bad request header");
            headers.Add(line[..colon], line[(colon + 1)..].Trim());
        }
        Check(headers.GetValueOrDefault("Accept-Encoding") == "identity", "expected identity encoding");
        Check(headers.GetValueOrDefault("Range") == (saved == null ? null : $"bytes={saved.Bytes.Length}-")
            && headers.GetValueOrDefault("If-Range") == saved?.ETag, "wrong Range or If-Range on wire");
        var head = $"HTTP/1.1 {reply.Status} Fixture\r\nConnection: close\r\nContent-Length: {reply.Length}\r\n";
        if (reply.ETag != null) head += $"ETag: {reply.ETag}\r\n";
        if (reply.Range != null) head += $"Content-Range: {reply.Range}\r\n";
        if (reply.ExtraHeader != null) head += reply.ExtraHeader + "\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(head + "\r\n"), token);
        await stream.WriteAsync(reply.Body, token);
    }

    private static void Check(bool ok, string reason)
    {
        if (!ok) throw new InvalidDataException("Download loopback: " + reason);
    }
}
