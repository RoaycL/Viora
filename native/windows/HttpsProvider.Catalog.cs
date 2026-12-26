#if DEBUG
using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Viora.WinUI;

internal static partial class ProviderDiscovery
{
    internal sealed partial class HttpsProvider
    {
        private const int MaxCatalogPages = 20;
        private const int MaxCatalogRows = 1000;
        private const int MaxCatalogViews = 100;
        private const int MaxCatalogPageBytes = 256 * 1024;
        private const int MaxStagedCatalogBytes = 256 * 1024;
        private sealed class CatalogBudget
        {
            private int _remaining = 2 * 1024 * 1024;
            internal int NextLimit => Math.Min(MaxCatalogPageBytes, _remaining);
            internal void Receive(int n) => _remaining -= n;
        }

        // Rows are immutable handles, not editable settings or request URIs. Only
        // objects in the currently published batch are allowed to drive a request.
        internal sealed class CatalogView(string id, string label)
        {
            internal string Id { get; } = id;
            internal string Label { get; } = label;
        }

        internal sealed class CatalogEntry(CatalogView view, string id, string label, string kind,
            bool hasPoster = false, bool hasBackdrop = false)
        {
            internal CatalogView View { get; } = view;
            internal string Id { get; } = id;
            internal string Label { get; } = label;
            internal string Kind { get; } = kind;
            internal bool HasPoster { get; } = hasPoster;
            internal bool HasBackdrop { get; } = hasBackdrop;
        }

        internal sealed class CatalogVersion(CatalogEntry item)
        {
            internal CatalogEntry Item { get; } = item;
            internal string Label => "标准 · 测试版本";
        }

        private CatalogVersion? _catalogVersion;
        private object? _catalogViews;
        private object? _catalogItems;

        private void ClearCatalog()
        {
            _latestArtwork = null;
            _waitingArtwork?.TrySetResult(false);
            _waitingArtwork = null;
            _catalogViews = null;
            _catalogItems = null;
            _catalogVersion = null;
        }

        private void RequireCatalog(Account account, object attempt, bool views = false)
        {
            RequireCurrent(account);
            if (!ReferenceEquals(views ? _catalogViews : _catalogItems, attempt))
                throw new Failure(Reason.Stale);
        }

        private void RequireView(Account account, CatalogView view)
        {
            RequireCurrent(account);
            if (_catalogViews is not HashSet<CatalogView> views || !views.Contains(view))
                throw new Failure(Reason.Stale);
        }

        internal bool OwnsCatalogEntry(Account account, CatalogEntry entry)
        {
            lock (_gate)
                return !_closed && account is not null && ReferenceEquals(_current, account) &&
                    _catalogItems is HashSet<CatalogEntry> items && items.Contains(entry);
        }

        internal async Task<IReadOnlyList<CatalogView>> ListCatalogViewsAsync(Account account, CancellationToken cancel = default)
        {
            object attempt = new();
            Task<JsonDocument> pending;
            string token;
            void Current() => RequireCatalog(account, attempt, views: true);
            lock (_gate)
            {
                RequireCurrent(account);
                cancel.ThrowIfCancellationRequested();
                _catalogViews = attempt;
                _catalogItems = null;
                _catalogVersion = null;
                _playback = null;
                token = _token!;
                pending = RequestAsync(account.Views, cancel, token, catalogBudget: new CatalogBudget());
            }
            using var reply = await ReadAccountReply(pending, account, require: Current);
            lock (_gate) Current();
            var root = reply.RootElement;
            CheckScope(root, account.ServerId, account.UserId);
            if (!root.TryGetProperty("Items", out var array) || array.ValueKind != JsonValueKind.Array ||
                array.GetArrayLength() > MaxCatalogViews || !RequiredInt(root, "StartIndex", out int offset) || offset != 0 ||
                !RequiredInt(root, "TotalRecordCount", out int total) || total != array.GetArrayLength())
                throw new Failure(Reason.InvalidResponse);
            var rows = new List<CatalogView>(total);
            var ids = new HashSet<string>(StringComparer.Ordinal);
            foreach (var row in array.EnumerateArray())
            {
                CheckScope(row, account.ServerId, account.UserId);
                string id = Text(row, "Id");
                if (!InertId(id, token) || !ids.Add(id)) throw new Failure(Reason.InvalidResponse);
                rows.Add(new CatalogView(id, CatalogLabel(row, token)));
            }
            lock (_gate)
            {
                Current();
                cancel.ThrowIfCancellationRequested();
                _catalogViews = new HashSet<CatalogView>(rows);
                return rows.AsReadOnly();
            }
        }

        internal async Task<IReadOnlyList<CatalogEntry>> ListCatalogItemsAsync(Account account, CatalogView view,
            CancellationToken cancel = default)
        {
            object attempt = new();
            void Current() => RequireCatalog(account, attempt);
            lock (_gate)
            {
                RequireView(account, view);
                cancel.ThrowIfCancellationRequested();
                _catalogItems = attempt;
                _catalogVersion = null;
                _playback = null;
            }

            using var time = CancellationTokenSource.CreateLinkedTokenSource(cancel);
            time.CancelAfter(TimeSpan.FromSeconds(5));
            var bytes = new CatalogBudget();
            var rows = new List<CatalogEntry>();
            var ids = new HashSet<string>(StringComparer.Ordinal);
            int offset = 0, expectedTotal = -1, stagedBytes = 0;
            try
            {
                for (int page = 0; page < MaxCatalogPages; page++)
                {
                    Task<JsonDocument> pending;
                    string token;
                    lock (_gate)
                    {
                        Current();
                        time.Token.ThrowIfCancellationRequested();
                        if (bytes.NextLimit == 0) throw new Failure(Reason.InvalidResponse);
                        token = _token!;
                        pending = RequestAsync(CatalogTarget(account, view, offset), time.Token, token, catalogBudget: bytes);
                    }
                    using var reply = await ReadAccountReply(pending, account, require: Current);
                    lock (_gate) Current();
                    var root = reply.RootElement;
                    RequireCatalogScope(root, account, view);
                    if (!RequiredInt(root, "StartIndex", out int actual) || actual != offset ||
                        !RequiredInt(root, "TotalRecordCount", out int total) || total > MaxCatalogRows ||
                        !root.TryGetProperty("Items", out var array) || array.ValueKind != JsonValueKind.Array)
                        throw new Failure(Reason.InvalidResponse);
                    int next = CatalogPage(200, offset, expectedTotal, total, array.GetArrayLength());
                    if (next < 0 || (next != 0 && next <= offset)) throw new Failure(Reason.InvalidResponse);
                    foreach (var row in array.EnumerateArray())
                    {
                        RequireCatalogScope(row, account, view);
                        if (row.TryGetProperty("UserData", out var userData) && userData.ValueKind != JsonValueKind.Null)
                            RequireCatalogScope(userData, account, view);
                        string id = Text(row, "Id"), kind = Text(row, "Type");
                        if (!InertId(id, token) || !ids.Add(id) || kind is not ("Movie" or "Series"))
                            throw new Failure(Reason.InvalidResponse);
                        string label = CatalogLabel(row, token);
                        stagedBytes += 6 + ModifiedUtfBytes(id) + ModifiedUtfBytes(label) + kind.Length;
                        if (stagedBytes > MaxStagedCatalogBytes) throw new Failure(Reason.InvalidResponse);
                        if (row.TryGetProperty("ItemId", out _) && Text(row, "ItemId") != id)
                            throw new Failure(Reason.InvalidResponse);
                        bool poster = row.TryGetProperty("ImageTags", out var tags) && tags.ValueKind == JsonValueKind.Object &&
                            tags.TryGetProperty("Primary", out var primary) && IsPresentImageTag(primary);
                        bool backdrop = row.TryGetProperty("BackdropImageTags", out var backdrops) &&
                            backdrops.ValueKind == JsonValueKind.Array && backdrops.GetArrayLength() > 0 &&
                            IsPresentImageTag(backdrops[0]);
                        rows.Add(new CatalogEntry(view, id, label, kind, poster, backdrop));
                    }
                    if (next == 0)
                    {
                        lock (_gate)
                        {
                            Current();
                            time.Token.ThrowIfCancellationRequested();
                            _catalogItems = new HashSet<CatalogEntry>(rows);
                            return rows.AsReadOnly();
                        }
                    }
                    offset = next;
                    expectedTotal = total;
                }
                throw new Failure(Reason.InvalidResponse);
            }
            catch (OperationCanceledException)
            {
                cancel.ThrowIfCancellationRequested();
                lock (_gate) Current();
                throw new Failure(Reason.TimedOut);
            }
        }

        private static bool IsPresentImageTag(JsonElement tag) =>
            tag.ValueKind == JsonValueKind.String && tag.GetString() is { Length: > 0 and <= 256 } value &&
            !string.IsNullOrWhiteSpace(value);

        internal enum HomeArtworkRole { Poster = 1, Backdrop = 2 }
        private const int MaxArtworkBytes = 2 * 1024 * 1024;
        // This lane is for selected artwork, not parallel list prefetch. Allow
        // one bounded HTTPS operation and at most one pending replacement.
        private bool _artworkInFlight;
        private TaskCompletionSource<bool>? _latestArtwork;
        private TaskCompletionSource<bool>? _waitingArtwork;

        [DllImport("viora_core", EntryPoint = "viora_home_artwork_target_v1", ExactSpelling = true,
            CallingConvention = CallingConvention.Cdecl)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
        private static extern int HomeArtworkPath(int provider, byte[] prefix, uint prefixLength,
            byte[] user, uint userLength, byte[] item, uint itemLength, int role, [Out] byte[] target, uint capacity);

        private Uri HomeArtworkTarget(Account account, CatalogEntry entry, HomeArtworkRole role)
        {
            var bytes = new byte[(2048 + 256) * 3 + 128];
            byte[] user = StrictUtf8.GetBytes(account.UserId), item = StrictUtf8.GetBytes(entry.Id);
            int n = HomeArtworkPath(_provider, _prefix, (uint)_prefix.Length, user, (uint)user.Length,
                item, (uint)item.Length, (int)role, bytes, (uint)bytes.Length);
            if (n < 1 || n > bytes.Length) throw new Failure(Reason.InvalidEndpoint);
            string path = Encoding.ASCII.GetString(bytes, 0, n);
            if (!Uri.TryCreate(_origin, path, out var target) || !SameOrigin(_origin, target) ||
                target.Fragment.Length != 0 || target.PathAndQuery != path)
                throw new Failure(Reason.InvalidEndpoint);
            return target;
        }

        // Compressed bytes only. The UI must verify dimensions before decoding
        // and recheck that this exact catalog entry is current before publication.
        internal async Task<byte[]?> ReadHomeArtworkAsync(Account account, CatalogEntry entry, HomeArtworkRole role,
            CancellationToken cancel = default)
        {
            var turn = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            object scope;
            void Current()
            {
                RequireCatalog(account, scope);
                cancel.ThrowIfCancellationRequested();
                if (!ReferenceEquals(_latestArtwork, turn)) throw new Failure(Reason.Stale);
            }
            lock (_gate)
            {
                RequireCurrent(account);
                if (_catalogItems is not HashSet<CatalogEntry> items || !items.Contains(entry))
                    throw new Failure(Reason.Stale);
                scope = items;
                cancel.ThrowIfCancellationRequested();
                bool advertised = role switch
                {
                    HomeArtworkRole.Poster => entry.HasPoster,
                    HomeArtworkRole.Backdrop => entry.HasBackdrop,
                    _ => throw new ArgumentOutOfRangeException(nameof(role)),
                };
                _latestArtwork = turn;
                _waitingArtwork?.TrySetResult(false);
                _waitingArtwork = null;
                if (!advertised) return null;
                if (_artworkInFlight) _waitingArtwork = turn;
                else
                {
                    _artworkInFlight = true;
                    turn.SetResult(true);
                }
            }

            // Cancellation and permit transfer compete on the same task. If
            // cancellation wins, the active owner never passes it a permit.
            using var registration = cancel.Register(() => turn.TrySetCanceled(cancel));
            if (!await turn.Task) throw new Failure(Reason.Stale);
            try
            {
                Task<byte[]?> pending;
                lock (_gate)
                {
                    Current();
                    var target = HomeArtworkTarget(account, entry, role);
                    pending = ReceiveHomeArtworkAsync(target, _token!, cancel);
                }
                var image = await ReadAccountReply(pending, account, require: Current);
                lock (_gate)
                {
                    Current();
                    return image;
                }
            }
            finally
            {
                lock (_gate)
                {
                    var next = _waitingArtwork;
                    _waitingArtwork = null;
                    _artworkInFlight = next?.TrySetResult(true) == true;
                }
            }
        }

        private async Task<byte[]?> ReceiveHomeArtworkAsync(Uri target, string token, CancellationToken cancel)
        {
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancel);
            budget.CancelAfter(TimeSpan.FromSeconds(5));
            using var request = NewRequest(HttpMethod.Get, target, token);
            request.Headers.Accept.ParseAdd("image/jpeg");
            try
            {
                using var reply = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, budget.Token);
                int status = (int)reply.StatusCode;
                if (status == 404) return null;
                if (status is 401 or 403) throw new Failure(Reason.Unauthorized);
                if (status is >= 300 and < 400) throw new Failure(Reason.Redirect);
                if (status is 408 or 429 or >= 500) throw new Failure(Reason.Unavailable);
                var headers = reply.Content.Headers;
                if (status != 200 || headers.ContentEncoding.Count != 0 ||
                    headers.ContentLength is < 4 or > MaxArtworkBytes ||
                    !string.Equals(headers.ContentType?.MediaType, "image/jpeg", StringComparison.OrdinalIgnoreCase))
                    throw new Failure(Reason.InvalidResponse);
                using var stream = await reply.Content.ReadAsStreamAsync(budget.Token);
                var bytes = new byte[headers.ContentLength is long known ? (int)known + 1 : MaxArtworkBytes + 1];
                int n = await stream.ReadAtLeastAsync(bytes, bytes.Length, false, budget.Token);
                budget.Token.ThrowIfCancellationRequested();
                if (n is < 4 or > MaxArtworkBytes || (headers.ContentLength is long declared && n != declared) ||
                    bytes[0] != 0xFF || bytes[1] != 0xD8 || bytes[n - 2] != 0xFF || bytes[n - 1] != 0xD9)
                    throw new Failure(Reason.InvalidResponse);
                Array.Resize(ref bytes, n);
                return bytes;
            }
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

        // Read-only affordance check. Seeing the button must not change the
        // current version/receipt, let alone fetch playback metadata.
        internal bool CanOfferCatalogVersion(Account account, CatalogEntry item)
        {
            lock (_gate)
                return !_closed && account is not null && ReferenceEquals(_current, account) &&
                    _catalogItems is HashSet<CatalogEntry> items && items.Contains(item) &&
                    IsFixtureVersion(account, item);
        }

        private static bool IsFixtureVersion(Account account, CatalogEntry item) =>
            account.ServerId == "fixture-server-tv" && account.UserId == "fixture-user-tv" && item.View.Id == "films" &&
            item.Id == "film-tv" && item.Kind == "Movie";

        // The known fixture version is offered locally. Only an explicit
        // choice of this exact current handle can request playback metadata.
        internal CatalogVersion OfferCatalogVersion(Account account, CatalogEntry item)
        {
            lock (_gate)
            {
                RequireCurrent(account);
                if (_catalogItems is not HashSet<CatalogEntry> items || !items.Contains(item))
                    throw new Failure(Reason.Stale);
                _catalogVersion = null;
                _playback = null;
                if (!IsFixtureVersion(account, item)) throw new Failure(Reason.UnsupportedSource);
                return _catalogVersion = new CatalogVersion(item);
            }
        }

        internal Task<PlaybackReceipt> OpenCatalogPlaybackAsync(Account account, CatalogVersion version, CancellationToken cancel = default)
        {
            lock (_gate)
            {
                RequireCurrent(account);
                if (version is null || !ReferenceEquals(_catalogVersion, version)) throw new Failure(Reason.Stale);
                return InspectPlaybackAsync(account, version.Item.Id, "clip-tv", cancel);
            }
        }

        internal void DismissCatalogVersion(Account account, CatalogVersion version)
        {
            lock (_gate)
            {
                if (!ReferenceEquals(_current, account) || !ReferenceEquals(_catalogVersion, version)) return;
                _catalogVersion = null;
                _playback = null;
            }
        }

        private Uri CatalogTarget(Account account, CatalogView view, int offset)
        {
            byte[] result = new byte[(2048 + 2 * 256) * 3 + 768];
            byte[] user = StrictUtf8.GetBytes(account.UserId), id = StrictUtf8.GetBytes(view.Id);
            int n = ItemsTarget(_provider, _prefix, (uint)_prefix.Length, user, (uint)user.Length,
                id, (uint)id.Length, offset, result, (uint)result.Length);
            if (n < 1 || n > result.Length) throw new Failure(Reason.InvalidEndpoint);
            string raw = Encoding.ASCII.GetString(result, 0, n);
            if (!Uri.TryCreate(_origin, raw, out var target) || !SameOrigin(_origin, target) ||
                target.Fragment.Length != 0 || target.PathAndQuery != raw)
                throw new Failure(Reason.InvalidEndpoint);
            return target;
        }

        private static bool RequiredInt(JsonElement obj, string key, out int result)
        {
            result = 0;
            return obj.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.Number &&
                value.TryGetInt32(out result);
        }

        private static void RequireCatalogScope(JsonElement obj, Account account, CatalogView view)
        {
            CheckScope(obj, account.ServerId, account.UserId);
            if (obj.TryGetProperty("ParentId", out _) && Text(obj, "ParentId") != view.Id)
                throw new Failure(Reason.InvalidResponse);
        }

        // Match the TV catalog row-size accounting (three 2-byte lengths
        // plus DataOutputStream.writeUTF's per-UTF-16-unit byte lengths).
        private static int ModifiedUtfBytes(string value)
        {
            int size = 0;
            foreach (char c in value) size += c is > '\0' and <= '\x7F' ? 1 : c <= '\x7FF' ? 2 : 3;
            return size;
        }

        private static string CatalogLabel(JsonElement obj, string token)
        {
            string label = Text(obj, "Name");
            if (label.Contains(token, StringComparison.Ordinal) || label.Contains("fixture-password", StringComparison.Ordinal))
                throw new Failure(Reason.InvalidResponse);
            return label;
        }
    }
}
#endif
