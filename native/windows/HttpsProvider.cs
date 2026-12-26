#if DEBUG
using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Viora.WinUI;

internal static partial class ProviderDiscovery
{
    // A separate HTTPS pilot, not a new mode of the cleartext preview. Only an assigned
    // loopback listener and an ephemeral fixture CA are accepted; there is no account input.
    internal sealed partial class HttpsProvider : IDisposable
    {
        internal enum Reason
        {
            InvalidEndpoint, InvalidResponse, WrongProvider, Unauthorized, Untrusted,
            Redirect, TimedOut, Unavailable, Stale, SourceUnavailable, UnsupportedSource, Busy,
        }

        internal sealed class Failure(Reason reason) : Exception($"HTTPS provider: {reason}")
        {
            internal Reason Code { get; } = reason;
        }

        internal sealed class Probe(string serverId)
        {
            internal string ServerId { get; } = serverId;
        }

        internal sealed class Account(string serverId, string userId, Uri views)
        {
            internal string ServerId { get; } = serverId;
            internal string UserId { get; } = userId;
            internal Uri Views { get; } = views;
        }

        private readonly Uri _origin;
        private readonly int _provider;
        private readonly byte[] _prefix;
        private readonly Uri _public;
        private readonly Uri _login;
        private readonly HttpClient _http;
        private readonly object _gate = new();
        private object? _current;
        private string? _token;
        private bool _closed;

        internal HttpsProvider(string address, int provider, int assignedPort, X509Certificate2 fixtureRoot)
        {
            string authority = FormattableString.Invariant($"https://127.0.0.1:{assignedPort}");
            if (provider is not (1 or 2) || assignedPort is < 1024 or > 65535 ||
                string.IsNullOrEmpty(address) || address.Length > authority.Length + 6144 ||
                !(address == authority || address.StartsWith(authority + "/", StringComparison.Ordinal)))
                throw new Failure(Reason.InvalidEndpoint);

            // Validate the original spelling before Uri gets a chance to erase dot segments.
            string path = address[authority.Length..];
            if (path.Contains("%2f", StringComparison.OrdinalIgnoreCase) || path.Contains("//"))
                throw new Failure(Reason.InvalidEndpoint);
            _origin = new Uri(authority);
            _provider = provider;
            try { _prefix = new UTF8Encoding(false, true).GetBytes(Uri.UnescapeDataString(path)); }
            catch (EncoderFallbackException) { throw new Failure(Reason.InvalidEndpoint); }
            _public = Plan(Operation.Discovery);
            _login = Plan(Operation.SignIn);

            var trust = new X509ChainPolicy
            {
                TrustMode = X509ChainTrustMode.CustomRootTrust,
                CustomTrustStore = { fixtureRoot },
                ApplicationPolicy = { new Oid("1.3.6.1.5.5.7.3.1") }, // TLS server
                DisableCertificateDownloads = true,
                RevocationMode = X509RevocationMode.NoCheck, // in-process test CA has no revocation endpoint
            };
            _http = new HttpClient(new SocketsHttpHandler
            {
                AllowAutoRedirect = false, UseCookies = false, UseProxy = false,
                MaxResponseHeadersLength = 16, MaxResponseDrainSize = 0,
                // Preserve each ETag byte for strict ASCII validation; never
                // turn an obs-text octet into a printable replacement.
                ResponseHeaderEncodingSelector = static (name, _) =>
                    name.Equals("ETag", StringComparison.OrdinalIgnoreCase) ? Encoding.Latin1 : null,
                SslOptions = { CertificateChainPolicy = trust, AllowTlsResume = false },
            }) { Timeout = Timeout.InfiniteTimeSpan };
        }

        private Uri Plan(Operation operation, string? userId = null)
        {
            var bytes = new byte[(2048 + 256) * 3 + 64];
            uint cap = (uint)bytes.Length, size = (uint)_prefix.Length;
            byte[] user = Encoding.UTF8.GetBytes(userId ?? "");
            int n = operation switch
            {
                Operation.Discovery => Target(_provider, _prefix, size, bytes, cap),
                Operation.SignIn => LoginTarget(_provider, _prefix, size, bytes, cap),
                Operation.Views => ViewsTarget(_provider, _prefix, size, user, (uint)user.Length, bytes, cap),
                _ => -1,
            };
            if (n < 1 || n > bytes.Length ||
                !Uri.TryCreate(_origin, Encoding.ASCII.GetString(bytes, 0, n), out var target) ||
                !SameOrigin(_origin, target) || target.Query.Length != 0 || target.Fragment.Length != 0)
                throw new Failure(userId is null ? Reason.InvalidEndpoint : Reason.InvalidResponse);
            return target;
        }

        // Reference identity is the generation. Starting a discovery invalidates everything
        // earlier, even if discovery fails. Consume the probe before dispatch, not after await.
        private void RequireCurrent(object? handle)
        {
            if (_closed || handle is null || !ReferenceEquals(_current, handle))
                throw new Failure(Reason.Stale);
        }

        internal async Task<Probe> DiscoverAsync(CancellationToken cancel = default)
        {
            object attempt = new();
            Task<JsonDocument> request;
            lock (_gate)
            {
                if (_closed) throw new Failure(Reason.Stale);
                _current = attempt;
                _token = null;
                _playback = null;
                ClearCatalog();
                request = RequestAsync(_public, cancel);
            }
            using var reply = await request;
            var root = reply.RootElement;
            string product = Text(root, "ProductName");
            if (!product.Equals(_provider == 1 ? "Emby Server" : "Jellyfin Server", StringComparison.OrdinalIgnoreCase))
                throw new Failure(Reason.WrongProvider);
            var probe = new Probe(Id(root));
            lock (_gate)
            {
                RequireCurrent(attempt);
                cancel.ThrowIfCancellationRequested();
                _current = probe;
            }
            return probe;
        }

        internal async Task<Account> LoginAsync(Probe probe, CancellationToken cancel = default)
        {
            object attempt = new();
            Task<JsonDocument> request;
            lock (_gate)
            {
                RequireCurrent(probe);
                _current = attempt;
                request = RequestAsync(_login, cancel);
            }
            using var reply = await request;
            var root = reply.RootElement;
            string token = Text(root, "AccessToken");
            if (!ValidToken(token) || !root.TryGetProperty("User", out var user) || user.ValueKind != JsonValueKind.Object)
                throw new Failure(Reason.InvalidResponse);
            string id = Id(user);
            if (!InertId(id, token) ||
                (user.TryGetProperty("Name", out _) && Text(user, "Name") != "fixture-user"))
                throw new Failure(Reason.InvalidResponse);
            CheckScope(root, probe.ServerId, id);
            CheckScope(user, probe.ServerId, id);
            if (root.TryGetProperty("SessionInfo", out var session)) CheckScope(session, probe.ServerId, id);
            var account = new Account(probe.ServerId, id, Plan(Operation.Views, id));
            lock (_gate)
            {
                RequireCurrent(attempt);
                cancel.ThrowIfCancellationRequested();
                _current = account;
                _token = token;
            }
            return account;
        }

        internal async Task<(string Id, string Name)[]> ViewsAsync(Account account, CancellationToken cancel = default)
        {
            Task<JsonDocument> request;
            lock (_gate)
            {
                RequireCurrent(account);
                request = RequestAsync(account.Views, cancel, _token);
            }
            using var reply = await ReadAccountReply(request, account);
            var root = reply.RootElement;
            CheckScope(root, account.ServerId, account.UserId);
            if (!root.TryGetProperty("Items", out var rows) || rows.ValueKind != JsonValueKind.Array ||
                rows.GetArrayLength() > 256 || !Matches(root, "StartIndex", 0) ||
                !Matches(root, "TotalRecordCount", rows.GetArrayLength()))
                throw new Failure(Reason.InvalidResponse);
            var result = new (string, string)[rows.GetArrayLength()];
            var seen = new HashSet<string>(StringComparer.Ordinal);
            int i = 0;
            foreach (var row in rows.EnumerateArray())
            {
                CheckScope(row, account.ServerId, account.UserId);
                if (row.TryGetProperty("UserData", out var data) && data.ValueKind != JsonValueKind.Null)
                    CheckScope(data, account.ServerId, account.UserId);
                string id = Id(row);
                if (!seen.Add(id)) throw new Failure(Reason.InvalidResponse);
                result[i++] = (id, Text(row, "Name"));
            }
            lock (_gate)
            {
                RequireCurrent(account);
                cancel.ThrowIfCancellationRequested();
                return result;
            }
        }

        private async Task<T> ReadAccountReply<T>(Task<T> request, Account account,
            object? playbackAttempt = null, Action? require = null)
        {
            try { return await request; }
            catch (Failure ex)
            {
                // A late rejection of an old account must not sign out a newer one.
                lock (_gate)
                {
                    if (playbackAttempt is not null) RequirePlayback(account, playbackAttempt);
                    require?.Invoke();
                    if (ex.Code == Reason.Unauthorized && ReferenceEquals(account, _current))
                    {
                        _current = null;
                        _token = null;
                        _playback = null;
                        ClearCatalog();
                    }
                }
                throw;
            }
        }

        private static bool Matches(JsonElement root, string key, int expected) =>
            !root.TryGetProperty(key, out var n) ||
            (n.ValueKind == JsonValueKind.Number && n.TryGetInt32(out int value) && value == expected);

        private static string Text(JsonElement obj, string key) =>
            TryText(obj, key, out string text) ? text : throw new Failure(Reason.InvalidResponse);

        private static string Id(JsonElement obj)
        {
            string id = Text(obj, "Id");
            if (id.Trim() != id || Encoding.UTF8.GetByteCount(id) > 256)
                throw new Failure(Reason.InvalidResponse);
            return id;
        }

        private static void CheckScope(JsonElement obj, string server, string user)
        {
            if (obj.ValueKind != JsonValueKind.Object ||
                (obj.TryGetProperty("ServerId", out _) && Text(obj, "ServerId") != server) ||
                (obj.TryGetProperty("UserId", out _) && Text(obj, "UserId") != user))
                throw new Failure(Reason.InvalidResponse);
        }

        private HttpRequestMessage NewRequest(HttpMethod method, Uri target, string? token)
        {
            var request = new HttpRequestMessage(method, target);
            request.Headers.ConnectionClose = true;
            string identity = Identity;
            if (token is not null)
            {
                if (_provider == 1) request.Headers.Add("X-Emby-Token", token);
                else identity += $", Token=\"{token}\"";
            }
            request.Headers.Add(_provider == 1 ? "X-Emby-Authorization" : "Authorization", identity);
            return request;
        }

        private async Task<JsonDocument> RequestAsync(Uri target, CancellationToken cancel, string? token = null,
            string? metadataBody = null, CatalogBudget? catalogBudget = null)
        {
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancel);
            budget.CancelAfter(TimeSpan.FromSeconds(5));
            bool metadata = metadataBody is not null;
            int maxResponse = metadata ? MaxMetadataBytes : catalogBudget?.NextLimit ?? MaxResponse;
            using var request = NewRequest(metadata || target == _login ? HttpMethod.Post : HttpMethod.Get, target, token);
            if (metadata || target == _login)
                request.Content = new StringContent(metadataBody ?? """{"Username":"fixture-user","Pw":"fixture-password"}""",
                    Encoding.UTF8, "application/json");
            try
            {
                using var reply = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, budget.Token);
                int status = (int)reply.StatusCode;
                if (status is 401 or 403) throw new Failure(Reason.Unauthorized);
                if (status is >= 300 and < 400) throw new Failure(Reason.Redirect);
                if (status is 408 or 429 or >= 500) throw new Failure(Reason.Unavailable);
                var headers = reply.Content.Headers;
                if (reply.StatusCode != HttpStatusCode.OK || headers.ContentLength > maxResponse ||
                    !string.Equals(headers.ContentType?.MediaType, "application/json", StringComparison.OrdinalIgnoreCase) ||
                    (headers.ContentType?.CharSet is string charset &&
                        !charset.Trim('"').Equals("utf-8", StringComparison.OrdinalIgnoreCase)))
                    throw new Failure(Reason.InvalidResponse);
                using var stream = await reply.Content.ReadAsStreamAsync(budget.Token);
                var bytes = new byte[maxResponse + 1];
                int n = await stream.ReadAtLeastAsync(bytes, bytes.Length, false, budget.Token);
                budget.Token.ThrowIfCancellationRequested();
                if (n > maxResponse || (headers.ContentLength is long expected && expected != n) ||
                    !System.Text.Unicode.Utf8.IsValid(bytes.AsSpan(0, n)))
                    throw new Failure(Reason.InvalidResponse);
                var json = JsonDocument.Parse(bytes.AsMemory(0, n), new JsonDocumentOptions
                {
                    MaxDepth = metadata ? 32 : 16, AllowDuplicateProperties = false,
                });
                if (json.RootElement.ValueKind == JsonValueKind.Object && !json.RootElement.TryGetProperty("ErrorCode", out _))
                {
                    catalogBudget?.Receive(n);
                    return json;
                }
                json.Dispose();
                throw new Failure(Reason.InvalidResponse);
            }
            catch (JsonException) { throw new Failure(Reason.InvalidResponse); }
            catch (OperationCanceledException)
            {
                cancel.ThrowIfCancellationRequested();
                lock (_gate) throw new Failure(_closed ? Reason.Stale : Reason.TimedOut);
            }
            catch (HttpRequestException ex) when (ex.HttpRequestError == HttpRequestError.SecureConnectionError)
            { throw new Failure(Reason.Untrusted); }
            catch (HttpRequestException) { throw new Failure(Reason.Unavailable); }
            catch (IOException) { throw new Failure(Reason.Unavailable); }
        }

        public void Dispose()
        {
            lock (_gate)
            {
                _closed = true;
                _current = null;
                _token = null;
                _playback = null;
                ClearCatalog();
            }
            _http.Dispose();
        }
    }
}
#endif
