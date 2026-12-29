#if VIORA_ENGINE || VIORA_TRAILER_TEST
using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading;
using System.Threading.Tasks;
using uniffi.viora_engine;
using Viora.WinUI.EngineTrial;

namespace Viora.WinUI;

/// <summary>One signed local trailer, exposed to the Windows decoder as bytes only.</summary>
internal sealed class HomeTrailerStream(HttpsMediaCursorGroup group, string mime, HttpClient client) : IDisposable
{
    // The decoder can request tiny chunks and seek straight to the MP4 index at the end.
    // Read at most one window ahead, with a ceiling even for a broken file that keeps seeking.
    private const int Window = 512 * 1024, MaxRequests = 48;

    internal string Mime => mime;
    internal HttpsMediaCursorGroup.Cursor Cursor() => group.Open();

    public void Dispose()
    {
        try { group.Dispose(); }
        finally { client.Dispose(); }
    }

    public static async Task<HomeTrailerStream> Open(
        PlaybackRequest request, CancellationToken stop)
    {
        var url = new Uri(request.Url, UriKind.Absolute);
        if (url.UserInfo.Length != 0 || url.Scheme != Uri.UriSchemeHttps &&
            !(url.Scheme == Uri.UriSchemeHttp && VioraEngineMethods.IsLanHost(url.Host)))
            throw new InvalidDataException("Unsupported trailer address");
        var proxy = SystemProxy.ForPlayer(url);
        var client = new HttpClient(new SocketsHttpHandler
        {
            AllowAutoRedirect = false, UseCookies = false, MaxResponseDrainSize = 0,
            UseProxy = proxy.Length > 0, Proxy = proxy.Length > 0 ? new WebProxy(proxy) : null,
            ConnectTimeout = TimeSpan.FromSeconds(4),
        });
        var bytes = new byte[Window];
        long start = -1, end = -1, size = 0;
        int requests = 0;
        string? mime = null;
        try
        {
            await Fill(0, stop).ConfigureAwait(false);
            stop.ThrowIfCancellationRequested();
            var group = new HttpsMediaCursorGroup(size, Read, (token, publish) =>
            {
                stop.ThrowIfCancellationRequested();
                publish();
            });
            return new HomeTrailerStream(group, mime!, client);
        }
        catch { client.Dispose(); throw; }

        // HttpsMediaCursorGroup serializes reads from all decoder clones.
        async Task<byte[]> Read(long first, long last, CancellationToken token)
        {
            if (first < start || last > end) await Fill(first, token).ConfigureAwait(false);
            return bytes.AsSpan((int)(first - start), (int)(last - first + 1)).ToArray();
        }

        async Task Fill(long first, CancellationToken token)
        {
            if (++requests > MaxRequests) throw new InvalidDataException("Trailer byte budget exhausted");
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token, stop);
            timeout.CancelAfter(TimeSpan.FromSeconds(6));
            using var message = new HttpRequestMessage(HttpMethod.Get, url);
            foreach (var h in request.Headers) message.Headers.Add(h.Name, h.Value);
            var last = checked(first + Window - 1);
            message.Headers.Range = new RangeHeaderValue(first, size == 0 ? last : Math.Min(size - 1, last));
            using var response = await client.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
            var headers = response.Content.Headers;
            if (response.StatusCode != HttpStatusCode.PartialContent || headers.ContentEncoding.Count > 0 ||
                !headers.NonValidated.TryGetValues("Content-Range", out var raw) || raw.Count != 1 ||
                headers.ContentRange is not { Length: > 0 and var total, To: { } to } range ||
                !range.Unit.Equals("bytes", StringComparison.OrdinalIgnoreCase) || range.From != first ||
                to != Math.Min(last, total - 1) || size > 0 && total != size ||
                headers.ContentLength is long length && length != to - first + 1)
                throw new InvalidDataException("Invalid trailer range");
            var type = headers.ContentType?.MediaType?.ToLowerInvariant();
            mime ??= type switch
            {
                "video/mp4" or "video/x-m4v" => "video/mp4",
                "video/x-matroska" or "video/webm" or "video/quicktime" or "video/mp2t" or
                    "video/x-ms-wmv" or "video/x-msvideo" or "video/mpeg" => type,
                "application/octet-stream" when url.AbsolutePath.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase) => "video/mp4",
                _ => throw new InvalidDataException("Unsupported trailer type"),
            };
            await using var body = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
            start = end = -1; // A cancelled read must not leave a partially replaced window usable.
            await body.ReadExactlyAsync(bytes.AsMemory(0, (int)(to - first + 1)), timeout.Token).ConfigureAwait(false);
            (start, end, size) = (first, to, total);
        }
    }
}
#endif
