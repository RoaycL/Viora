#if DEBUG
using System;
using System.Collections.Generic;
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

        internal sealed class CatalogEntry(CatalogView view, string id, string label, string kind)
        {
            internal CatalogView View { get; } = view;
            internal string Id { get; } = id;
            internal string Label { get; } = label;
            internal string Kind { get; } = kind;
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
                        rows.Add(new CatalogEntry(view, id, label, kind));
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
                if (account.ServerId != "fixture-server-tv" || account.UserId != "fixture-user-tv" || item.View.Id != "films" ||
                    item.Id != "film-tv" || item.Kind != "Movie")
                    throw new Failure(Reason.UnsupportedSource);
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
