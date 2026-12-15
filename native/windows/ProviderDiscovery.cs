using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Viora.WinUI;

// First native discovery gate. No credentials or persistence, and only a
// synthetic loopback origin until the real account and trust flow is ready.
internal static class ProviderDiscovery
{
    private const string Identity = "MediaBrowser Client=\"Viora\", Device=\"Native Fixture\", DeviceId=\"viora-loopback\", Version=\"1\"";
    private const int MaxResponse = 32 * 1024;
    private static readonly HttpClient Http = new(new HttpClientHandler
    {
        AllowAutoRedirect = false,
        UseProxy = false,
        UseCookies = false,
    });

    [DllImport("viora_core", EntryPoint = "viora_public_info_target_v1", ExactSpelling = true,
        CallingConvention = CallingConvention.Cdecl)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static extern int Target(int provider, byte[] prefix, uint prefixLength,
        [Out] byte[] target, uint capacity);

    internal enum Result { Identified, InvalidEndpoint, Rejected, WrongProvider, InvalidResponse, TimedOut, Unavailable }

    internal static async Task<Result> ProbeAsync(Uri origin, int provider, TimeSpan deadline, CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        if (!origin.IsAbsoluteUri || origin.Scheme != Uri.UriSchemeHttp || origin.Host != "127.0.0.1" ||
            origin.UserInfo.Length != 0 || origin.Query.Length != 0 || origin.Fragment.Length != 0 ||
            provider is not (1 or 2))
            return Result.InvalidEndpoint;

        string rawPath = origin.AbsolutePath;
        if (rawPath.Contains("%2f", StringComparison.OrdinalIgnoreCase) ||
            rawPath.Contains("%5c", StringComparison.OrdinalIgnoreCase))
            return Result.InvalidEndpoint;
        byte[] prefix = Encoding.UTF8.GetBytes(Uri.UnescapeDataString(rawPath));
        var output = new byte[2048 * 3 + 64];
        int length = Target(provider, prefix, (uint)prefix.Length, output, (uint)output.Length);
        if (length <= 0 || length > output.Length) return Result.InvalidEndpoint;
        var target = new Uri(origin, Encoding.ASCII.GetString(output, 0, length));
        if (target.Scheme != origin.Scheme || target.Host != origin.Host || target.Port != origin.Port)
            return Result.InvalidEndpoint;

        using var request = new HttpRequestMessage(HttpMethod.Get, target);
        request.Headers.Add(provider == 1 ? "X-Emby-Authorization" : "Authorization", Identity);
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        budget.CancelAfter(deadline);
        try
        {
            using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, budget.Token);
            if (response.StatusCode != HttpStatusCode.OK) return Result.Rejected;
            if (response.Content.Headers.ContentLength is > MaxResponse) return Result.InvalidResponse;
            using var stream = await response.Content.ReadAsStreamAsync(budget.Token);
            var body = new byte[MaxResponse + 1];
            int read = 0;
            while (read < body.Length)
            {
                int count = await stream.ReadAsync(body.AsMemory(read), budget.Token);
                if (count == 0) break;
                read += count;
            }
            budget.Token.ThrowIfCancellationRequested();
            if (read > MaxResponse) return Result.InvalidResponse;
            using var json = JsonDocument.Parse(body.AsMemory(0, read));
            var root = json.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                root.TryGetProperty("ErrorCode", out _) ||
                !root.TryGetProperty("ProductName", out var product) || product.ValueKind != JsonValueKind.String ||
                !root.TryGetProperty("Id", out var id) || id.ValueKind != JsonValueKind.String ||
                string.IsNullOrWhiteSpace(id.GetString()))
                return Result.InvalidResponse;
            return string.Equals(product.GetString(), provider == 1 ? "Emby Server" : "Jellyfin Server",
                StringComparison.OrdinalIgnoreCase) ? Result.Identified : Result.WrongProvider;
        }
        catch (OperationCanceledException) when (!cancel.IsCancellationRequested) { return Result.TimedOut; }
        catch (JsonException) { return Result.InvalidResponse; }
        catch (HttpRequestException) { return Result.Unavailable; }
        catch (IOException) { return Result.Unavailable; }
    }
}
