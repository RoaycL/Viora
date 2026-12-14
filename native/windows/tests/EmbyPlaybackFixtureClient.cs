using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Json;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Viora.WinUI;

// First transport slice. Loopback only until both hosts share account,
// trust/proxy settings, and user-facing configuration. No real tokens in tests.
internal sealed class EmbyPlaybackFixtureClient(Uri baseUri, string token, TimeSpan deadline) : IDisposable
{
    internal readonly record struct CatalogItem(string Id, string Title, string Type);
    internal readonly record struct Playback(string Item, string Version, string? Session, long? DurationMs);
    internal sealed class Rejected(int code) : Exception($"Emby request rejected (core code {code}).")
    {
        public int Code { get; } = code;
    }
    internal enum StopOutcome { Confirmed, Rejected, Unknown }
    private const int MaxResponse = 256 * 1024;
    private const string Core = "viora_core";
    private readonly Uri _baseUri = CheckEndpoint(baseUri);
    private readonly HttpClient _http = new(new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false });

    [DllImport(Core, EntryPoint = "viora_emby_select_v1", ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static extern int SelectIndex(int status, int providerFailure, int count, int requestedIndex);

    [DllImport(Core, EntryPoint = "viora_report_ticks_v1", ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static extern long ReportTicks(long positionMs);

    [DllImport(Core, EntryPoint = "viora_catalog_page_v1", ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static extern int CatalogPage(int status, int offset, int expected, int total, int count);

    public async Task<IReadOnlyList<CatalogItem>> ReadCatalogAsync(string user, string folder, CancellationToken cancel)
    {
        CheckId(user); CheckId(folder);
        const int pageLimit = 100;
        var staged = new List<CatalogItem>();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        int offset = 0, expected = -1;
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        budget.CancelAfter(deadline);
        static Rejected Fail(int code) => new(CatalogPage(code, 0, -1, -1, -1));
        try
        {
            for (int page = 0; page < 1000; page++)
            {
                budget.Token.ThrowIfCancellationRequested();
                string query = FormattableString.Invariant($"Users/{Uri.EscapeDataString(user)}/Items?ParentId={Uri.EscapeDataString(folder)}&Recursive=true&IncludeItemTypes=Movie,Series&SortBy=SortName&SortOrder=Ascending&StartIndex={offset}&Limit={pageLimit}&EnableTotalRecordCount=true");
                using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(_baseUri, query));
                request.Headers.Add("X-Emby-Token", token);
                using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, budget.Token);
                int status = (int)response.StatusCode;
                if (status != 200) throw Fail(status);
                using var json = await ReadAsync(response, budget.Token);
                var body = json.RootElement;
                if (body.ValueKind != JsonValueKind.Object) throw Fail(200);
                if (body.TryGetProperty("ErrorCode", out var error) &&
                    error.ValueKind != JsonValueKind.Null &&
                    (error.ValueKind != JsonValueKind.String || !string.IsNullOrEmpty(error.GetString())))
                    throw Fail(500);
                if (!body.TryGetProperty("Items", out var items) || items.ValueKind != JsonValueKind.Array ||
                    !body.TryGetProperty("TotalRecordCount", out var length) ||
                    length.ValueKind != JsonValueKind.Number || !length.TryGetInt32(out int total))
                    throw Fail(200);
                int next = CatalogPage(200, offset, expected, total, items.GetArrayLength());
                if (next < 0) throw new Rejected(next);
                foreach (var row in items.EnumerateArray())
                {
                    string? id = Field(row, "Id"), title = Field(row, "Name"), type = Field(row, "Type");
                    if (string.IsNullOrWhiteSpace(id) || id.Length > 256 || !ids.Add(id) ||
                        string.IsNullOrWhiteSpace(title) || title.Length > 4096 || type is not ("Movie" or "Series"))
                        throw Fail(200);
                    staged.Add(new(id, title, type));
                }
                budget.Token.ThrowIfCancellationRequested();
                if (next == 0) return staged.AsReadOnly();
                (offset, expected) = (next, total);
            }
            throw Fail(200);
        }
        catch (OperationCanceledException) { throw Fail(cancel.IsCancellationRequested ? -2 : -1); }
        catch (HttpRequestException) { throw Fail(-3); }
        catch (JsonException) { throw Fail(200); }
        catch (IOException) { throw Fail(-3); }

        static string? Field(JsonElement body, string key) =>
            body.ValueKind == JsonValueKind.Object && body.TryGetProperty(key, out var field) &&
            field.ValueKind == JsonValueKind.String ? field.GetString() : null;
    }

    public async Task<Playback> ResolveAsync(string item, string user, string? requested, CancellationToken cancel)
    {
        CheckId(item); CheckId(user);
        if (requested is not null) CheckId(requested);
        if (cancel.IsCancellationRequested) throw new Rejected(SelectIndex(-2, 0, -1, -2));
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        budget.CancelAfter(deadline);
        using var request = Request($"Items/{Uri.EscapeDataString(item)}/PlaybackInfo" +
            $"?UserId={Uri.EscapeDataString(user)}&IsPlayback=true", new { UserId = user });
        try
        {
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, budget.Token);
            int status = (int)response.StatusCode;
            if (status != 200) throw new Rejected(SelectIndex(status, 0, -1, -2));
            using var body = await ReadAsync(response, budget.Token);
            budget.Token.ThrowIfCancellationRequested();
            return Decode(item, requested, body.RootElement);
        }
        catch (OperationCanceledException)
        {
            throw new Rejected(SelectIndex(cancel.IsCancellationRequested ? -2 : -1, 0, -1, -2));
        }
        catch (HttpRequestException) { throw Interruption(); }
        catch (JsonException) { throw new Rejected(SelectIndex(200, 0, -1, -2)); }
        catch (IOException) { throw Interruption(); }

        Rejected Interruption() => new(SelectIndex(
            cancel.IsCancellationRequested ? -2 : budget.IsCancellationRequested ? -1 : -3, 0, -1, -2));
    }

    public async Task<byte[]> FetchFixtureClipAsync(Playback playback, (long From, long To)? range)
    {
        CheckId(playback.Item);
        CheckId(playback.Version);
        if (playback.Session is null) throw new ArgumentException("Fixture stream requires a session.");
        CheckId(playback.Session);
        var url = new Uri(_baseUri, $"Videos/{Uri.EscapeDataString(playback.Item)}/stream.mp4" +
            $"?Static=true&MediaSourceId={Uri.EscapeDataString(playback.Version)}" +
            $"&PlaySessionId={Uri.EscapeDataString(playback.Session)}");
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Add("X-Emby-Token", token);
        if (range is { } bytes)
            request.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(bytes.From, bytes.To);
        using var budget = new CancellationTokenSource(deadline);
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, budget.Token);
        if ((int)response.StatusCode != (range is null ? 200 : 206))
            throw new InvalidDataException($"Unexpected fixture stream status: {(int)response.StatusCode}.");
        if (response.Content.Headers.ContentType?.MediaType != "video/mp4" ||
            response.Content.Headers.ContentLength is not (> 0 and <= MaxResponse))
            throw new InvalidDataException("Invalid fixture video length or type.");
        if (range is { } expected &&
            (response.Content.Headers.ContentRange?.From != expected.From ||
             response.Content.Headers.ContentRange?.To != expected.To))
            throw new InvalidDataException("Server returned an incorrect media byte range.");
        return await response.Content.ReadAsByteArrayAsync(budget.Token);
    }

    // A timeout after POST dispatch is "unknown", not "was never saved".
    // The caller must reconcile the server position before retrying.
    public async Task<StopOutcome> StopAsync(Playback playback, long positionMs, CancellationToken cancel)
    {
        CheckId(playback.Item); CheckId(playback.Version);
        long ticks = ReportTicks(positionMs);
        if (ticks < 0) throw new ArgumentOutOfRangeException(nameof(positionMs));
        cancel.ThrowIfCancellationRequested();
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        budget.CancelAfter(deadline);
        using var request = Request("Sessions/Playing/Stopped", new
        {
            ItemId = playback.Item, MediaSourceId = playback.Version, PlaySessionId = playback.Session,
            PositionTicks = ticks, CanSeek = true, PlayMethod = "DirectPlay",
        });
        try
        {
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, budget.Token);
            if (response.IsSuccessStatusCode) return StopOutcome.Confirmed;
            return (int)response.StatusCode is 400 or 401 or 403 or 404 ? StopOutcome.Rejected : StopOutcome.Unknown;
        }
        catch (OperationCanceledException) { return StopOutcome.Unknown; }
        catch (HttpRequestException) { return StopOutcome.Unknown; }
    }

    // Read-only observation. A match does not prove which session wrote it.
    public async Task<long?> ObservePositionTicksAsync(string item, string user, CancellationToken cancel)
    {
        CheckId(item); CheckId(user);
        cancel.ThrowIfCancellationRequested();
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        budget.CancelAfter(deadline);
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(_baseUri,
            $"Users/{Uri.EscapeDataString(user)}/Items/{Uri.EscapeDataString(item)}"));
        request.Headers.Add("X-Emby-Token", token);
        try
        {
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, budget.Token);
            if (response.StatusCode != System.Net.HttpStatusCode.OK) return null;
            using var json = await ReadAsync(response, budget.Token);
            budget.Token.ThrowIfCancellationRequested();
            var row = json.RootElement;
            if (row.ValueKind != JsonValueKind.Object ||
                !row.TryGetProperty("Id", out var identity) || identity.ValueKind != JsonValueKind.String ||
                !string.Equals(identity.GetString(), item, StringComparison.Ordinal) ||
                !row.TryGetProperty("UserData", out var data) || data.ValueKind != JsonValueKind.Object ||
                !data.TryGetProperty("PlaybackPositionTicks", out var position) || position.ValueKind != JsonValueKind.Number ||
                !position.TryGetInt64(out long result) || result < 0) return null;
            return result;
        }
        catch (OperationCanceledException) when (!cancel.IsCancellationRequested) { return null; }
        catch (Exception error) when (error is HttpRequestException or JsonException or IOException) { return null; }
    }


    private static Playback Decode(string item, string? requested, JsonElement body)
    {
        Rejected Invalid() => new(SelectIndex(200, 0, -1, -2));
        if (body.ValueKind != JsonValueKind.Object) throw Invalid();
        if (body.TryGetProperty("ErrorCode", out var error) &&
            error.ValueKind != JsonValueKind.Null &&
            (error.ValueKind != JsonValueKind.String || !string.IsNullOrEmpty(error.GetString())))
            throw new Rejected(SelectIndex(200, 1, -1, -2));
        if (!body.TryGetProperty("MediaSources", out var rows) || rows.ValueKind != JsonValueKind.Array)
            throw Invalid();
        string? session = null;
        if (body.TryGetProperty("PlaySessionId", out var sid) && sid.ValueKind != JsonValueKind.Null)
        {
            if (sid.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(sid.GetString())) throw Invalid();
            session = sid.GetString();
        }

        var versions = new List<(string Id, long? Ticks)>(rows.GetArrayLength());
        var seen = new HashSet<string>(StringComparer.Ordinal);
        int requestedIndex = requested is null ? -2 : -1;
        foreach (var row in rows.EnumerateArray())
        {
            if (row.ValueKind != JsonValueKind.Object || !row.TryGetProperty("Id", out var id) ||
                id.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(id.GetString()) ||
                !seen.Add(id.GetString()!)) throw Invalid();
            long? time = null;
            if (row.TryGetProperty("RunTimeTicks", out var duration) && duration.ValueKind != JsonValueKind.Null)
            {
                if (duration.ValueKind != JsonValueKind.Number || !duration.TryGetInt64(out long ticks) || ticks < 0)
                    throw Invalid();
                time = ticks;
            }
            if (StringComparer.Ordinal.Equals(id.GetString(), requested)) requestedIndex = versions.Count;
            versions.Add((id.GetString()!, time));
        }
        int index = SelectIndex(200, 0, versions.Count, requestedIndex);
        if (index < 0) throw new Rejected(index);
        var version = versions[index];
        return new(item, version.Id, session, version.Ticks / 10_000);
    }

    private HttpRequestMessage Request(string path, object body)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, new Uri(_baseUri, path))
        { Content = JsonContent.Create(body, options: JsonSerializerOptions.Default) };
        request.Headers.Add("X-Emby-Token", token);
        return request;
    }

    private static Uri CheckEndpoint(Uri uri) =>
        uri.IsAbsoluteUri && uri.IsLoopback && uri.Scheme == Uri.UriSchemeHttp &&
        string.IsNullOrEmpty(uri.UserInfo) && string.IsNullOrEmpty(uri.Query) &&
        string.IsNullOrEmpty(uri.Fragment) && uri.AbsolutePath.EndsWith("/", StringComparison.Ordinal)
            ? uri : throw new ArgumentException("The fixture requires a loopback HTTP base URL ending in '/'.", nameof(uri));

    private static void CheckId(string id)
    {
        if (string.IsNullOrWhiteSpace(id) || id.Length > 256 || id.Any(c => char.IsControl(c) || c is '/' or '\\' or '?' or '#') || id is "." or "..")
            throw new ArgumentException("Invalid fixture identifier.");
    }

    private static async Task<JsonDocument> ReadAsync(HttpResponseMessage response, CancellationToken cancel)
    {
        if (response.Content.Headers.ContentLength > MaxResponse) throw new JsonException();
        using var input = await response.Content.ReadAsStreamAsync(cancel);
        using var output = new MemoryStream();
        var buffer = new byte[8192];
        for (int count; (count = await input.ReadAsync(buffer, cancel)) > 0;)
        {
            if (output.Length + count > MaxResponse) throw new JsonException();
            output.Write(buffer, 0, count);
        }
        return JsonDocument.Parse(output.GetBuffer().AsMemory(0, (int)output.Length));
    }

    public void Dispose() => _http.Dispose();
}
