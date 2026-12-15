using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Viora.WinUI;

// Native discovery and synthetic sign-in gate. No real credentials or persistence, and only a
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

    [DllImport("viora_core", EntryPoint = "viora_login_target_v1", ExactSpelling = true,
        CallingConvention = CallingConvention.Cdecl)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static extern int LoginTarget(int provider, byte[] prefix, uint prefixLength,
        [Out] byte[] target, uint capacity);

    [DllImport("viora_core", EntryPoint = "viora_views_target_v1", ExactSpelling = true,
        CallingConvention = CallingConvention.Cdecl)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static extern int ViewsTarget(int provider, byte[] prefix, uint prefixLength,
        byte[] user, uint userLength, [Out] byte[] target, uint capacity);

    private enum Operation { Discovery, SignIn, Views }
    internal sealed record LibraryView(string Id, string Name);

    // No UI or caller-supplied credentials yet. Keep the fixture token in-memory only.
    internal sealed class FixtureSession(Uri origin, int provider, string userId, string token)
    {
        internal Uri Origin { get; } = origin;
        internal int Provider { get; } = provider;
        internal string UserId { get; } = userId;
        internal string Token { get; } = token;
    }

    internal enum Result { Identified, InvalidEndpoint, Rejected, WrongProvider, InvalidResponse, TimedOut, Unavailable }

    internal static async Task<Result> ProbeAsync(Uri origin, int provider, TimeSpan deadline, CancellationToken cancel)
    {
        var (result, json) = await RequestAsync(origin, provider, Operation.Discovery, null, deadline, cancel);
        using var reply = json;
        if (reply is null) return result;
        var root = reply.RootElement;
        if (!TryText(root, "ProductName", out var product) || !TryText(root, "Id", out _))
            return Result.InvalidResponse;
        return string.Equals(product, provider == 1 ? "Emby Server" : "Jellyfin Server",
            StringComparison.OrdinalIgnoreCase) ? Result.Identified : Result.WrongProvider;
    }

    internal static async Task<(Result Result, FixtureSession? Session)> SignInFixtureAsync(
        Uri origin, int provider, TimeSpan deadline, CancellationToken cancel)
    {
        var (result, json) = await RequestAsync(origin, provider, Operation.SignIn, null, deadline, cancel);
        using var reply = json;
        if (reply is null) return (result, null);
        var root = reply.RootElement;
        if (!TryText(root, "AccessToken", out var token) || !ValidToken(token) ||
            !TryUnique(root, "User", out var user) || user.ValueKind != JsonValueKind.Object ||
            !TryText(user, "Id", out var userId))
            return (Result.InvalidResponse, null);
        cancel.ThrowIfCancellationRequested();
        return (Result.Identified, new FixtureSession(origin, provider, userId, token));
    }

    private static bool ValidToken(string token)
    {
        foreach (char c in token)
            if (!char.IsAsciiLetterOrDigit(c) && !"-_.~+/=".Contains(c)) return false;
        return true;
    }

    internal static async Task<(Result Result, IReadOnlyList<LibraryView>? Views)> ListFixtureViewsAsync(
        FixtureSession session, TimeSpan deadline, CancellationToken cancel)
    {
        var (result, json) = await RequestAsync(session.Origin, session.Provider,
            Operation.Views, session, deadline, cancel);
        using var reply = json;
        if (reply is null) return (result, null);
        var root = reply.RootElement;
        if (!TryUnique(root, "Items", out var items) || items.ValueKind != JsonValueKind.Array ||
            items.GetArrayLength() > 256)
            return (Result.InvalidResponse, null);
        if (root.TryGetProperty("TotalRecordCount", out _) &&
            (!TryUnique(root, "TotalRecordCount", out var count) || count.ValueKind != JsonValueKind.Number ||
                !count.TryGetInt32(out int total) || total != items.GetArrayLength()))
            return (Result.InvalidResponse, null);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var views = new List<LibraryView>(items.GetArrayLength());
        foreach (var item in items.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object || !TryText(item, "Id", out var id) ||
                !TryText(item, "Name", out var name) || !seen.Add(id))
                return (Result.InvalidResponse, null);
            views.Add(new LibraryView(id, name));
        }
        cancel.ThrowIfCancellationRequested();
        return (Result.Identified, views.AsReadOnly());
    }

    private static bool TryUnique(JsonElement root, string property, out JsonElement value)
    {
        value = default;
        bool found = false;
        foreach (var named in root.EnumerateObject())
        {
            if (!named.NameEquals(property)) continue;
            if (found) return false;
            value = named.Value;
            found = true;
        }
        return found;
    }

    private static bool TryText(JsonElement root, string property, out string text)
    {
        text = string.Empty;
        if (!TryUnique(root, property, out var value) || value.ValueKind != JsonValueKind.String)
            return false;
        string? candidate;
        try { candidate = value.GetString(); }
        catch (InvalidOperationException) { return false; }
        if (string.IsNullOrWhiteSpace(candidate) || candidate.Length > 1024)
            return false;
        foreach (char c in candidate)
            if (char.IsControl(c)) return false;
        text = candidate;
        return true;
    }

    private static async Task<(Result Result, JsonDocument? Json)> RequestAsync(
        Uri origin, int provider, Operation operation, FixtureSession? session,
        TimeSpan deadline, CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        if (!origin.IsAbsoluteUri || origin.Scheme != Uri.UriSchemeHttp || origin.Host != "127.0.0.1" ||
            origin.UserInfo.Length != 0 || origin.Query.Length != 0 || origin.Fragment.Length != 0 ||
            provider is not (1 or 2))
            return (Result.InvalidEndpoint, null);

        string rawPath = origin.AbsolutePath;
        if (rawPath.Contains("%2f", StringComparison.OrdinalIgnoreCase) ||
            rawPath.Contains("%5c", StringComparison.OrdinalIgnoreCase))
            return (Result.InvalidEndpoint, null);
        byte[] prefix = Encoding.UTF8.GetBytes(Uri.UnescapeDataString(rawPath));
        var output = new byte[(2048 + 256) * 3 + 64];
        int length;
        if (operation == Operation.Views)
        {
            if (session is null || session.Token.Length == 0 || !ValidToken(session.Token))
                return (Result.InvalidResponse, null);
            byte[] user = Encoding.UTF8.GetBytes(session.UserId);
            length = ViewsTarget(provider, prefix, (uint)prefix.Length, user, (uint)user.Length,
                output, (uint)output.Length);
        }
        else
        {
            length = operation == Operation.SignIn
                ? LoginTarget(provider, prefix, (uint)prefix.Length, output, (uint)output.Length)
                : Target(provider, prefix, (uint)prefix.Length, output, (uint)output.Length);
        }
        if (length <= 0 || length > output.Length) return (Result.InvalidEndpoint, null);
        var target = new Uri(origin, Encoding.ASCII.GetString(output, 0, length));
        if (target.Scheme != origin.Scheme || target.Host != origin.Host || target.Port != origin.Port)
            return (Result.InvalidEndpoint, null);

        using var request = new HttpRequestMessage(operation == Operation.SignIn ? HttpMethod.Post : HttpMethod.Get, target);
        if (operation == Operation.SignIn)
            request.Content = new StringContent("""{"Username":"fixture-user","Pw":"fixture-password"}""",
                Encoding.UTF8, "application/json");
        string authorization = Identity;
        if (operation == Operation.Views && session is not null)
        {
            if (provider == 1) request.Headers.Add("X-Emby-Token", session.Token);
            else authorization += $", Token=\"{session.Token}\"";
        }
        request.Headers.Add(provider == 1 ? "X-Emby-Authorization" : "Authorization", authorization);
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        budget.CancelAfter(deadline);
        try
        {
            using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, budget.Token);
            if (response.StatusCode != HttpStatusCode.OK) return (Result.Rejected, null);
            if (response.Content.Headers.ContentLength is > MaxResponse) return (Result.InvalidResponse, null);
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
            if (read > MaxResponse) return (Result.InvalidResponse, null);
            var json = JsonDocument.Parse(body.AsMemory(0, read));
            if (json.RootElement.ValueKind != JsonValueKind.Object ||
                json.RootElement.TryGetProperty("ErrorCode", out _))
            {
                json.Dispose();
                return (Result.InvalidResponse, null);
            }
            return (Result.Identified, json);
        }
        catch (OperationCanceledException) when (!cancel.IsCancellationRequested) { return (Result.TimedOut, null); }
        catch (JsonException) { return (Result.InvalidResponse, null); }
        catch (HttpRequestException) { return (Result.Unavailable, null); }
        catch (IOException) { return (Result.Unavailable, null); }
    }
}
