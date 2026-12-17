using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Viora.WinUI;

// Unwired, loopback-only transport experiment, not a GUI feature. Authentication
// can create a fixture server session. Forgetting the account is local only.
internal sealed class NativeHttpsSession : IDisposable
{
    internal enum Reason { Endpoint, Credentials, WrongProvider, InvalidResponse, Untrusted, Redirect,
        Unauthorized, Unavailable, Timeout, Cancelled, Stale }
    internal sealed class Failure(Reason code) : Exception($"Native HTTPS session: {code}.")
    {
        internal Reason Code { get; } = code;
    }

    internal sealed class Discovery(string serverId)
    {
        internal string ServerId { get; } = serverId;
    }
    internal sealed class Account(string serverId, string userId)
    {
        internal string ServerId { get; } = serverId;
        internal string UserId { get; } = userId;
    }
    internal sealed class View(string id, string title)
    {
        internal string Id { get; } = id;
        internal string Title { get; } = title;
    }
    internal sealed record CatalogTitle(string Title, bool IsSeries);
    internal sealed class ItemPage(View view, IReadOnlyList<CatalogTitle> entries, int total, bool hasMore)
    {
        internal View View { get; } = view;
        internal IReadOnlyList<CatalogTitle> Entries { get; } = entries;
        internal int Total { get; } = total;
        internal bool HasMore { get; } = hasMore;
    }

    private sealed class Epoch
    {
        private readonly CancellationTokenSource _stop = new();
        internal CancellationToken Lifetime => _stop.Token; // access only under the session gate
        // A fresh preview namespace per epoch prevents a retried/cancelled login
        // from replacing another login's token on servers that key by DeviceId.
        internal string Identity { get; } =
            $"MediaBrowser Client=\"Viora\", Device=\"Windows Native\", DeviceId=\"viora-win-preview-{Guid.NewGuid():N}\", Version=\"1\"";
        internal Discovery? Probe;
        internal Account? Account;
        internal string? Token;
        internal object? ViewAttempt;
        internal HashSet<View>? Views;
        internal object? ItemsAttempt;
        internal ItemPage? Items;

        internal void ClearItems() { ItemsAttempt = null; Items = null; }

        internal void Clear()
        {
            Probe = null; Account = null; Token = null;
            ViewAttempt = null; Views = null;
            ClearItems();
        }

        // Exactly one transition retires each object, outside the gate.
        internal void End() { try { _stop.Cancel(); } finally { _stop.Dispose(); } }
    }

    private sealed class Payload(JsonDocument document, byte[] ownedBytes) : IDisposable
    {
        internal JsonElement Root => document.RootElement;
        public void Dispose() { document.Dispose(); CryptographicOperations.ZeroMemory(ownedBytes); }
    }

    private const int JsonBytes = 32 * 1024;
    private const int CatalogBytes = 256 * 1024;
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private readonly NativeHttpsRoute _route;
    private readonly HttpClient _http;
    private readonly object _gate = new();
    private Epoch _epoch = new();
    private bool _disposed;
#if VIORA_NATIVE_HTTPS_SESSION_TEST
    // File-based TLS verifier only. Not defined by the Windows project, even in the opt-in Debug build.
    internal Action? BeforeFixtureUnauthorizedDecision { get; set; }
#endif

    internal NativeHttpsSession(NativeHttpsProvider provider, string enteredAddress)
    {
        _route = new(provider, enteredAddress);
        if (!_route.IsFixtureLoopback) throw new Failure(Reason.Endpoint);
        _http = new(new SocketsHttpHandler
        {
            // Deliberately no certificate callback, alternate root, or TLS policy override.
            AllowAutoRedirect = false,
            UseProxy = false,
            UseCookies = false,
            Credentials = null,
            AutomaticDecompression = DecompressionMethods.None,
            ConnectTimeout = TimeSpan.FromSeconds(5),
            MaxResponseHeadersLength = 16,
            MaxResponseDrainSize = 0,
        }) { Timeout = Timeout.InfiniteTimeSpan };
    }

    // May be displayed locally before the user authorizes POST, never logged.
    internal string EffectiveBase => _route.EffectiveBase;
    internal NativeHttpsProvider Provider => _route.Provider;

    internal async Task<Discovery> DiscoverAsync(CancellationToken cancel = default)
    {
        Epoch old, epoch;
        Task<Payload> pending;
        lock (_gate)
        {
            if (_disposed) throw new Failure(Reason.Stale);
            CheckCancel(cancel);
            old = Rotate();
            epoch = _epoch;
            pending = Get(_route.PublicInfo, null, epoch, cancel, JsonBytes);
        }
        old.End();
        using var reply = await pending.ConfigureAwait(false);
        string product = Text(reply.Root, "ProductName");
        if (!product.Equals(_route.Provider == NativeHttpsProvider.Emby ? "Emby Server" : "Jellyfin Server",
            StringComparison.OrdinalIgnoreCase)) throw new Failure(Reason.WrongProvider);
        var probe = new Discovery(Id(reply.Root, "Id"));
        lock (_gate)
        {
            Require(epoch, cancel);
            return epoch.Probe = probe;
        }
    }

    internal Task<Account> LoginAsync(Discovery probe, string username, ReadOnlyMemory<char> password,
        CancellationToken cancel = default)
    {
        CheckCancel(cancel);
        return Login(probe, Credentials(username, password.Span), cancel);
    }

    private async Task<Account> Login(Discovery probe, byte[] credentials, CancellationToken cancel)
    {
        try
        {
            Epoch old, epoch;
            Task<Payload> pending;
            lock (_gate)
            {
                if (_disposed || probe is null || !ReferenceEquals(_epoch.Probe, probe))
                    throw new Failure(Reason.Stale);
                CheckCancel(cancel);
                old = Rotate(); // a probe is single-use; no old account header survives
                epoch = _epoch;
                pending = ExchangeAsync(HttpMethod.Post, _route.Login, null, credentials, epoch.Identity, epoch.Lifetime, cancel, JsonBytes);
            }
            old.End();
            using var reply = await pending.ConfigureAwait(false);
            // The standard authentication response includes the server ID. Never
            // assume a missing ID proves that login reached the discovered server.
            if (Id(reply.Root, "ServerId") != probe.ServerId) throw new Failure(Reason.InvalidResponse);
            var user = Object(reply.Root, "User");
            string token = Text(reply.Root, "AccessToken"), userId = Id(user, "Id");
            if (!IsToken(token) || userId.Contains(token, StringComparison.Ordinal) ||
                probe.ServerId.Contains(token, StringComparison.Ordinal)) throw new Failure(Reason.InvalidResponse);
            var account = new Account(probe.ServerId, userId);
            CheckScope(reply.Root, account);
            CheckScope(user, account);
            if (reply.Root.TryGetProperty("SessionInfo", out var session) && session.ValueKind != JsonValueKind.Null)
                CheckScope(session, account);
            lock (_gate)
            {
                Require(epoch, cancel);
                epoch.Token = token;
                return epoch.Account = account;
            }
        }
        finally { CryptographicOperations.ZeroMemory(credentials); }
    }

    internal async Task<IReadOnlyList<View>> ViewsAsync(Account account, CancellationToken cancel = default)
    {
        var mark = new object();
        Epoch epoch;
        string activeToken;
        Task<Payload> pending;
        lock (_gate)
        {
            epoch = Current(account, cancel);
            activeToken = epoch.Token!;
            epoch.ViewAttempt = mark;
            epoch.Views = null;
            epoch.ClearItems();
            pending = Get(_route.Views(account.UserId), activeToken, epoch, cancel, CatalogBytes);
        }
        using var reply = await ReadScoped(pending, epoch, mark, cancel).ConfigureAwait(false);
        lock (_gate)
            if (!ReferenceEquals(epoch, Current(account, cancel)) || !ReferenceEquals(mark, epoch.ViewAttempt))
                throw new Failure(Reason.Stale);
        CheckScope(reply.Root, account);
        var list = Array(reply.Root, "Items");
        int length = list.GetArrayLength();
        if (length > 100 || Number(reply.Root, "TotalRecordCount") != length ||
            (reply.Root.TryGetProperty("StartIndex", out _) && Number(reply.Root, "StartIndex") != 0))
            throw new Failure(Reason.InvalidResponse);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var rows = new List<View>(length);
        foreach (var row in list.EnumerateArray())
        {
            CheckScope(row, account);
            string id = Id(row, "Id"), title = Text(row, "Name");
            if (id.Contains(activeToken, StringComparison.Ordinal) ||
                title.Contains(activeToken, StringComparison.Ordinal) || !seen.Add(id))
                throw new Failure(Reason.InvalidResponse);
            if (!row.TryGetProperty("CollectionType", out var collection) || collection.ValueKind == JsonValueKind.Null ||
                Text(row, "CollectionType") is "movies" or "tvshows" or "mixed" or "homevideos" or "boxsets")
                rows.Add(new(id, title));
        }
        lock (_gate)
        {
            if (!ReferenceEquals(epoch, Current(account, cancel)) || !ReferenceEquals(mark, epoch.ViewAttempt))
                throw new Failure(Reason.Stale);
            epoch.Views = new(rows);
        }
        return rows.AsReadOnly();
    }

    internal bool Owns(Account account, View view)
    {
        lock (_gate)
            return !_disposed && account is not null && ReferenceEquals(account, _epoch.Account) &&
                view is not null && _epoch.Views?.Contains(view) == true;
    }

    // One validated first page only. The caller must show that the result is a
    // preview when HasMore is true; this does not refresh any saved catalog.
    internal async Task<ItemPage> FirstItemsAsync(Account account, View view, CancellationToken cancel = default)
    {
        var mark = new object();
        Epoch epoch;
        string activeToken;
        Task<Payload> pending;
        lock (_gate)
        {
            epoch = Current(account, cancel);
            if (view is null || epoch.Views?.Contains(view) != true) throw new Failure(Reason.Stale);
            activeToken = epoch.Token!;
            epoch.ItemsAttempt = mark;
            epoch.Items = null;
            pending = Get(_route.FirstItems(account.UserId, view.Id), activeToken, epoch, cancel, CatalogBytes);
        }

        using var reply = await ReadScoped(pending, epoch, mark, cancel, itemQuery: true).ConfigureAwait(false);
        lock (_gate) RequireCurrentItemQuery(account, view, epoch, mark, cancel);
        CheckItemScope(reply.Root, account, view);
        int total = Number(reply.Root, "TotalRecordCount");
        var list = Array(reply.Root, "Items");
        int length = list.GetArrayLength();
        if (reply.Root.TryGetProperty("StartIndex", out _) && Number(reply.Root, "StartIndex") != 0)
            throw new Failure(Reason.InvalidResponse);
        int next = CatalogPage(200, 0, -1, total, length);
        if (next < 0) throw new Failure(Reason.InvalidResponse);
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var rows = new List<CatalogTitle>(length);
        foreach (var row in list.EnumerateArray())
        {
            CheckScope(row, account);
            // The request is Recursive=true. A row may name its actual nested
            // parent, not the selected View asserted by the response envelope.
            if (row.TryGetProperty("ParentId", out var parent) && parent.ValueKind != JsonValueKind.Null)
                _ = Id(row, "ParentId");
            if (row.TryGetProperty("UserData", out var data) && data.ValueKind != JsonValueKind.Null)
                CheckScope(data, account);
            string id = Id(row, "Id"), title = Text(row, "Name"), type = Text(row, "Type");
            if (id.Contains(activeToken, StringComparison.Ordinal) ||
                title.Contains(activeToken, StringComparison.Ordinal) || !ids.Add(id) ||
                type is not ("Movie" or "Series") ||
                (row.TryGetProperty("ItemId", out _) && Id(row, "ItemId") != id))
                throw new Failure(Reason.InvalidResponse);
            rows.Add(new(title, type == "Series"));
        }

        var page = new ItemPage(view, rows.AsReadOnly(), total, next > 0);
        lock (_gate)
        {
            RequireCurrentItemQuery(account, view, epoch, mark, cancel);
            return epoch.Items = page;
        }
    }

    private void RequireCurrentItemQuery(Account account, View view, Epoch epoch, object mark, CancellationToken cancel)
    {
        if (!ReferenceEquals(epoch, Current(account, cancel)) || !ReferenceEquals(mark, epoch.ItemsAttempt) ||
            epoch.Views?.Contains(view) != true) throw new Failure(Reason.Stale);
    }

    internal bool OwnsPage(Account account, ItemPage page)
    {
        lock (_gate)
            return !_disposed && account is not null && ReferenceEquals(account, _epoch.Account) &&
                page is not null && ReferenceEquals(page, _epoch.Items) && _epoch.Views?.Contains(page.View) == true;
    }

    [DllImport("viora_core", EntryPoint = "viora_catalog_page_v1", ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static extern int CatalogPage(int status, int offset, int expectedTotal, int reportedTotal, int count);

    private static void CheckItemScope(JsonElement row, Account account, View view)
    {
        CheckScope(row, account);
        if (row.TryGetProperty("ParentId", out _) && Id(row, "ParentId") != view.Id)
            throw new Failure(Reason.InvalidResponse);
    }

    internal void ForgetSession()
    {
        Epoch old;
        lock (_gate)
        {
            if (_disposed) return;
            old = Rotate();
        }
        old.End();
    }

    public void Dispose()
    {
        Epoch old;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            old = _epoch;
            old.Clear();
        }
        try { old.End(); } finally { _http.Dispose(); }
    }

    private Epoch Rotate() // caller holds _gate
    {
        var old = _epoch;
        old.Clear();
        _epoch = new();
        return old;
    }

    private Epoch Current(Account account, CancellationToken cancel)
    {
        Require(_epoch, cancel);
        if (account is null || !ReferenceEquals(account, _epoch.Account) || _epoch.Token is null)
            throw new Failure(Reason.Stale);
        return _epoch;
    }

    private void Require(Epoch epoch, CancellationToken cancel)
    {
        if (_disposed || !ReferenceEquals(epoch, _epoch)) throw new Failure(Reason.Stale);
        CheckCancel(cancel);
    }

    private static void CheckCancel(CancellationToken cancel)
    {
        if (cancel.IsCancellationRequested) throw new Failure(Reason.Cancelled);
    }

    private async Task<Payload> ReadScoped(Task<Payload> pending, Epoch epoch, object mark,
        CancellationToken cancel, bool itemQuery = false)
    {
        try { return await pending.ConfigureAwait(false); }
        catch (Failure failure) when (failure.Code == Reason.Unauthorized)
        {
#if VIORA_NATIVE_HTTPS_SESSION_TEST
            BeforeFixtureUnauthorizedDecision?.Invoke();
#endif
            Epoch rejected;
            lock (_gate)
            {
                // Old views, item selection, or account cannot revoke a fresh attempt.
                if (_disposed || !ReferenceEquals(epoch, _epoch) ||
                    !ReferenceEquals(mark, itemQuery ? epoch.ItemsAttempt : epoch.ViewAttempt))
                    throw new Failure(Reason.Stale);
                // Cancellation observed before this decision cannot turn a local
                // abandon into a revocation of the still-current account.
                CheckCancel(cancel);
                rejected = Rotate();
            }
            rejected.End();
            throw;
        }
    }

    private Task<Payload> Get(Uri target, string? token, Epoch epoch, CancellationToken cancel, int limit) =>
        ExchangeAsync(HttpMethod.Get, target, token, null, epoch.Identity, epoch.Lifetime, cancel, limit);

    // No application retries; one dispatch per authorization/lookup. HTTP/1.1
    // with connection-close avoids replay due to a stale pooled connection.
    private async Task<Payload> ExchangeAsync(HttpMethod method, Uri target, string? token, byte[]? body,
        string identity, CancellationToken lifetime, CancellationToken cancel, int limit)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(lifetime, cancel);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        using var request = new HttpRequestMessage(method, target)
        {
            Version = HttpVersion.Version11, VersionPolicy = HttpVersionPolicy.RequestVersionExact,
        };
        request.Headers.ConnectionClose = true;
        request.Headers.Accept.Add(new("application/json"));
        request.Headers.AcceptEncoding.ParseAdd("identity");
        if (_route.Provider == NativeHttpsProvider.Emby)
        {
            request.Headers.Add("X-Emby-Authorization", identity);
            if (token is not null) request.Headers.Add("X-Emby-Token", token);
        }
        else request.Headers.Add("Authorization", token is null ? identity : $"{identity}, Token=\"{token}\"");
        if (body is not null)
        {
            request.Content = new ByteArrayContent(body);
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json") { CharSet = "utf-8" };
        }
        byte[]? bytes = null;
        try
        {
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token)
                .ConfigureAwait(false);
            timeout.Token.ThrowIfCancellationRequested();
            int status = (int)response.StatusCode;
            if (status is >= 300 and < 400) throw new Failure(Reason.Redirect);
            if (status is 401 or 403) throw new Failure(Reason.Unauthorized);
            if (status is 408 or 429 or >= 500) throw new Failure(Reason.Unavailable);
            var headers = response.Content.Headers;
            if (status != 200 || headers.ContentLength is <= 0 || headers.ContentLength > limit ||
                !string.Equals(headers.ContentType?.MediaType, "application/json", StringComparison.OrdinalIgnoreCase) ||
                (headers.ContentType?.CharSet is string charset && !charset.Trim('"').Equals("utf-8", StringComparison.OrdinalIgnoreCase)) ||
                headers.ContentEncoding.Any(value => !value.Equals("identity", StringComparison.OrdinalIgnoreCase)))
                throw new Failure(Reason.InvalidResponse);
            using var stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
            bytes = new byte[limit + 1];
            int count = await stream.ReadAtLeastAsync(bytes, bytes.Length, false, timeout.Token).ConfigureAwait(false);
            timeout.Token.ThrowIfCancellationRequested();
            if (count > limit || (headers.ContentLength is long length && length != count) ||
                !System.Text.Unicode.Utf8.IsValid(bytes.AsSpan(0, count))) throw new Failure(Reason.InvalidResponse);
            var doc = JsonDocument.Parse(bytes.AsMemory(0, count), new JsonDocumentOptions
            { MaxDepth = 24, AllowDuplicateProperties = false });
            if (doc.RootElement.ValueKind != JsonValueKind.Object || doc.RootElement.TryGetProperty("ErrorCode", out _))
            { doc.Dispose(); throw new Failure(Reason.InvalidResponse); }
            var payload = new Payload(doc, bytes);
            bytes = null;
            return payload;
        }
        catch (OperationCanceledException)
        {
            throw new Failure(lifetime.IsCancellationRequested ? Reason.Stale :
                cancel.IsCancellationRequested ? Reason.Cancelled : Reason.Timeout);
        }
        catch (HttpRequestException error) when (error.HttpRequestError == HttpRequestError.SecureConnectionError)
        { throw new Failure(Reason.Untrusted); }
        catch (HttpRequestException) { throw new Failure(Reason.Unavailable); }
        catch (IOException) { throw new Failure(Reason.Unavailable); }
        catch (JsonException) { throw new Failure(Reason.InvalidResponse); }
        finally { if (bytes is not null) CryptographicOperations.ZeroMemory(bytes); }
    }

    private static byte[] Credentials(string username, ReadOnlySpan<char> password)
    {
        if (string.IsNullOrWhiteSpace(username) || username.Length > 256 || username.Any(char.IsControl) ||
            password.Length > 1024 || password.Contains('\0')) throw new Failure(Reason.Credentials);
        try { _ = Utf8.GetByteCount(username); _ = Utf8.GetByteCount(password); }
        catch (EncoderFallbackException) { throw new Failure(Reason.Credentials); }
        using var buffer = new MemoryStream(8192);
        try
        {
            using (var writer = new Utf8JsonWriter(buffer))
            {
                writer.WriteStartObject(); writer.WriteString("Username", username);
                writer.WriteString("Pw", password); writer.WriteEndObject();
            }
            return buffer.ToArray();
        }
        finally { CryptographicOperations.ZeroMemory(buffer.GetBuffer()); }
    }

    private static void CheckScope(JsonElement node, Account account)
    {
        if (node.ValueKind != JsonValueKind.Object ||
            (node.TryGetProperty("ServerId", out _) && Id(node, "ServerId") != account.ServerId) ||
            (node.TryGetProperty("UserId", out _) && Id(node, "UserId") != account.UserId))
            throw new Failure(Reason.InvalidResponse);
    }

    private static string Id(JsonElement node, string name)
    {
        string value = Text(node, name);
        return value.Length <= 128 && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-')
            ? value : throw new Failure(Reason.InvalidResponse);
    }
    private static bool IsToken(string value) =>
        value.Length <= 256 && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.' or '~');
    private static string Text(JsonElement node, string name)
    {
        if (node.ValueKind != JsonValueKind.Object || !node.TryGetProperty(name, out var field) ||
            field.ValueKind != JsonValueKind.String) throw new Failure(Reason.InvalidResponse);
        string? value;
        try { value = field.GetString(); }
        catch (InvalidOperationException) { throw new Failure(Reason.InvalidResponse); }
        if (value is not { Length: > 0 and <= 512 } || string.IsNullOrWhiteSpace(value) || value.Any(char.IsControl))
            throw new Failure(Reason.InvalidResponse);
        return value;
    }
    private static JsonElement Object(JsonElement node, string name) => Member(node, name, JsonValueKind.Object);
    private static JsonElement Array(JsonElement node, string name) => Member(node, name, JsonValueKind.Array);
    private static JsonElement Member(JsonElement node, string name, JsonValueKind kind) =>
        node.TryGetProperty(name, out var value) && value.ValueKind == kind ? value : throw new Failure(Reason.InvalidResponse);
    private static int Number(JsonElement node, string name) =>
        node.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out int n)
            ? n : throw new Failure(Reason.InvalidResponse);

}
