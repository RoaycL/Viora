using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http.Headers;
using System.Net.Http;
using System.Net.Sockets;
using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using System.Threading;
using System;

namespace Viora.WinUI;

// One pinned synthetic representation. No caller-supplied endpoint or credentials.
// Rust decides whether a response may start, append or finish.
internal sealed partial class DownloadRangeLoopback
{
    private const string Tag = DownloadsFixture.StrongTag;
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

    private static HttpClient Client(TcpListener listener) => new(new SocketsHttpHandler
    {
        UseProxy = false, AllowAutoRedirect = false, UseCookies = false, MaxResponseHeadersLength = 8,
    }) { BaseAddress = new Uri($"http://{listener.LocalEndpoint}/") };

    private static async Task<Result> TransferAsync(HttpClient client, Partial? saved, CancellationToken token,
        Action<int>? prefixReceived = null)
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
            || response.Headers.NonValidated.Contains("Transfer-Encoding")
            || raw.TryGetValues("Content-Type", out var types) && (types.Count != 1 ||
                headers.ContentType?.MediaType is not { } type || type.StartsWith("multipart/", StringComparison.OrdinalIgnoreCase))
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
                if (used == Cut && saved == null && strong == Tag) prefixReceived?.Invoke(used);
            }
        }
        catch (OperationCanceledException) when (prefixReceived != null && token.IsCancellationRequested)
        {
            // Still pass the actual count and incomplete EOF to Rust. Only an explicit
            // Pause, never a page cancellation or deadline, may checkpoint this result.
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

    private static async Task ServeAsync(TcpListener listener, Reply reply, Partial? saved, CancellationToken token,
        Task? hold = null)
    {
        using var peer = await listener.AcceptTcpClientAsync(token);
        using var stream = peer.GetStream();
        // Cap the entire request before decoding individual lines on the loopback listener.
        var bytes = new byte[2048];
        int count = 0;
        while (!bytes.AsSpan(0, count).EndsWith("\r\n\r\n"u8))
        {
            Check(count < bytes.Length, "oversize request");
            int n = await stream.ReadAsync(bytes.AsMemory(count), token);
            Check(n > 0, "truncated request");
            count += n;
        }
        using var reader = new StringReader(Encoding.ASCII.GetString(bytes, 0, count));
        Check(reader.ReadLine() == "GET /fixture.mp4 HTTP/1.1", "unexpected request");
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        while (reader.ReadLine() is { Length: > 0 } line)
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
        // Keep the 200 open until the client actually cancels its read, not the
        // server write. The lifetime timeout still bounds an unresponsive client.
        if (hold != null) await hold.WaitAsync(token);
    }

    private static void Check(bool ok, string reason)
    {
        if (!ok) throw new InvalidDataException("Download loopback: " + reason);
    }
}
