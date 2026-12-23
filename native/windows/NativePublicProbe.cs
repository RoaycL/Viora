using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Viora.WinUI;

// User-invoked anonymous metadata lookup, not login, library access or durable connectivity.
internal static class NativePublicProbe
{
    internal enum Outcome { Identified, AnonymousDenied, Redirect, WrongProvider, Unrecognized, Unavailable, TlsFailed, Timeout, Cancelled, BadRoute, MissingCore }
    private const int MaxBody = 32 * 1024;
    private static readonly HttpClient Http = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false, UseProxy = false, UseCookies = false, Credentials = null,
        ActivityHeadersPropagator = null,
        AutomaticDecompression = DecompressionMethods.None, MaxResponseHeadersLength = 16,
        MaxResponseDrainSize = 0, ConnectTimeout = TimeSpan.FromSeconds(4),
        PooledConnectionLifetime = TimeSpan.FromMinutes(2),
        // Ordinary system trust/hostname validation, with no certificate callback.
    }) { Timeout = System.Threading.Timeout.InfiniteTimeSpan };

    [DllImport("viora_core", EntryPoint = "viora_public_info_target_v1", ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static extern int Target(int provider, byte[] prefix, uint length, [Out] byte[] output, uint cap);

    internal static async Task<Outcome> CheckAsync(DraftProvider provider, DraftLine line, CancellationToken cancel)
    {
        if (cancel.IsCancellationRequested) return Outcome.Cancelled;
        if (provider is not (DraftProvider.Emby or DraftProvider.Jellyfin)) return Outcome.BadRoute;
        try
        {
            // Parse the raw saved value before Uri canonicalization. Never consume a
            // URL, identity header, proxy or credentials supplied by the response.
            var (origin, prefix) = DraftAddress.Parse(line.Address);
            var scope = origin;
            if (origin.Scheme == "http" && origin.IdnHost == "localhost")
                scope = new UriBuilder(origin) { Host = "127.0.0.1" }.Uri;
            byte[] prefixBytes = Encoding.ASCII.GetBytes(prefix), output = new byte[8192];
            int n = Target((int)provider, prefixBytes, (uint)prefixBytes.Length, output, (uint)output.Length);
            if (n <= 0 || n > output.Length) return Outcome.BadRoute;
            var path = Encoding.ASCII.GetString(output, 0, n);
            if (!path.StartsWith('/') || path.StartsWith("//", StringComparison.Ordinal) ||
                !Uri.TryCreate(scope, path, out var uri) || uri.Scheme != scope.Scheme ||
                uri.IdnHost != scope.IdnHost || uri.Port != scope.Port || uri.PathAndQuery != path ||
                uri.Query.Length != 0 || uri.UserInfo.Length != 0 || uri.Fragment.Length != 0)
                return Outcome.BadRoute;

            using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancel);
            stop.CancelAfter(TimeSpan.FromSeconds(6)); // includes headers and complete body
            using var req = new HttpRequestMessage(HttpMethod.Get, uri);
            if (scope != origin) req.Headers.Host = origin.Authority; // Dial numeric loopback, preserve explicitly entered localhost.
            req.Headers.Accept.ParseAdd("application/json");
            using var res = await Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, stop.Token).ConfigureAwait(false);
            int status = (int)res.StatusCode;
            if (status is >= 300 and <= 399) return Outcome.Redirect;
            if (status is 401 or 403) return Outcome.AnonymousDenied;
            if (status != 200) return Outcome.Unavailable;
            long? declared = res.Content.Headers.ContentLength;
            if (declared > MaxBody || res.Content.Headers.ContentEncoding.Count != 0) return Outcome.Unrecognized;
            byte[] bytes = new byte[(int)(declared ?? MaxBody) + 1];
            using var stream = await res.Content.ReadAsStreamAsync(stop.Token).ConfigureAwait(false);
            int read = 0;
            while (read < bytes.Length)
            {
                int count = await stream.ReadAsync(bytes.AsMemory(read), stop.Token).ConfigureAwait(false);
                if (count == 0) break;
                read += count;
            }
            stop.Token.ThrowIfCancellationRequested();
            if (read > MaxBody || (declared is long expected && expected != read) ||
                !System.Text.Unicode.Utf8.IsValid(bytes.AsSpan(0, read))) return Outcome.Unrecognized;
            try
            {
                using var doc = JsonDocument.Parse(bytes.AsMemory(0, read), new JsonDocumentOptions { MaxDepth = 16 });
                return ReadIdentity(provider, doc.RootElement);
            }
            catch (JsonException) { return Outcome.Unrecognized; }
        }
        catch (InvalidServerAddress) { return Outcome.BadRoute; }
        catch (Exception e) when (e is DllNotFoundException or BadImageFormatException or EntryPointNotFoundException) { return Outcome.MissingCore; }
        catch (OperationCanceledException) { return cancel.IsCancellationRequested ? Outcome.Cancelled : Outcome.Timeout; }
        catch (HttpRequestException e) when (e.HttpRequestError == HttpRequestError.SecureConnectionError) { return Outcome.TlsFailed; }
        catch (HttpRequestException) { return Outcome.Unavailable; }
        catch (IOException) { return Outcome.Unavailable; }
    }

    // JsonDocument can defer decoding both names and string values until read.
    // Keep malformed metadata separate from request, transport and cancellation errors.
    internal static Outcome ReadIdentity(DraftProvider provider, JsonElement root)
    {
        try
        {
            if (root.ValueKind != JsonValueKind.Object) return Outcome.Unrecognized;
            string? product = null, id = null;
            foreach (var prop in root.EnumerateObject())
            {
                switch (prop.Name)
                {
                    case "ProductName":
                        if (product is not null || prop.Value.ValueKind != JsonValueKind.String) return Outcome.Unrecognized;
                        product = prop.Value.GetString();
                        break;
                    case "Id":
                        if (id is not null || prop.Value.ValueKind != JsonValueKind.String) return Outcome.Unrecognized;
                        id = prop.Value.GetString();
                        break;
                }
            }
            if (string.IsNullOrWhiteSpace(id) || id.Length > 128 ||
                !id.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-') ||
                string.IsNullOrWhiteSpace(product) || product.Length > 128)
                return Outcome.Unrecognized;
            return product.Equals(provider == DraftProvider.Emby ? "Emby Server" : "Jellyfin Server",
                StringComparison.OrdinalIgnoreCase) ? Outcome.Identified : Outcome.WrongProvider;
        }
        catch (InvalidOperationException) { return Outcome.Unrecognized; }
    }
}
