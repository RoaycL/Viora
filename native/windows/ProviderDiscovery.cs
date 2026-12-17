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
internal static partial class ProviderDiscovery
{
    private const string Identity = "MediaBrowser Client=\"Viora\", Device=\"Native Fixture\", DeviceId=\"viora-loopback\", Version=\"1\"";
    private const int MaxResponse = 32 * 1024;
    // A 100-row Items page includes fields such as Overview in addition to the row identity.
    // Keep the same per-page byte ceiling as the TV preview without widening other operations.
    private const int MaxItemsResponse = 256 * 1024;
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

    [DllImport("viora_core", EntryPoint = "viora_items_target_v1", ExactSpelling = true,
        CallingConvention = CallingConvention.Cdecl)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static extern int ItemsTarget(int provider, byte[] prefix, uint prefixLength,
        byte[] user, uint userLength, byte[] library, uint libraryLength, int offset,
        [Out] byte[] target, uint capacity);

    [DllImport("viora_core", EntryPoint = "viora_catalog_page_v1", ExactSpelling = true,
        CallingConvention = CallingConvention.Cdecl)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static extern int CatalogPage(int status, int offset, int expected, int total, int count);

    [DllImport("viora_core", EntryPoint = "viora_playback_info_target_v1", ExactSpelling = true,
        CallingConvention = CallingConvention.Cdecl)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static extern int PlaybackTarget(int provider, byte[] prefix, uint prefixLength,
        byte[] user, uint userLength, byte[] item, uint itemLength, [Out] byte[] target, uint capacity);

    [DllImport("viora_core", EntryPoint = "viora_fixture_stream_target_v1", ExactSpelling = true,
        CallingConvention = CallingConvention.Cdecl)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static extern int StreamTarget(int provider, byte[] prefix, uint prefixLength,
        byte[] user, uint userLength, byte[] item, uint itemLength, byte[] source, uint sourceLength,
        byte[] session, uint sessionLength, [Out] byte[] target, uint capacity);

    [DllImport("viora_core", EntryPoint = "viora_progress_target_v1", ExactSpelling = true,
        CallingConvention = CallingConvention.Cdecl)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static extern int ProgressTarget(int provider, byte[] prefix, uint prefixLength,
        byte[] user, uint userLength, byte[] item, uint itemLength, [Out] byte[] target, uint capacity);

    [DllImport("viora_core", EntryPoint = "viora_stopped_target_v1", ExactSpelling = true,
        CallingConvention = CallingConvention.Cdecl)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static extern int StoppedTarget(int provider, byte[] prefix, uint prefixLength,
        [Out] byte[] target, uint capacity);

    [DllImport("viora_core", EntryPoint = "viora_report_ticks_v1", ExactSpelling = true,
        CallingConvention = CallingConvention.Cdecl)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static extern long ReportTicks(long positionMs);

    private enum Operation
    {
        Discovery, SignIn, Views, Items, PlaybackInfo, Progress,
#if DEBUG
        ResumeFeed, PlayedFeed, FavoriteFeed,
#endif
    }
    internal sealed class LibraryView(string id, string name, FixtureSession owner, long revision)
    {
        internal string Id { get; } = id;
        internal string Name { get; } = name;
        internal FixtureSession Owner { get; } = owner;
        internal long Revision { get; } = revision;
    }
    internal sealed class CatalogItem(string id, string name, string type, LibraryView library)
    {
        internal string Id { get; } = id;
        internal string Name { get; } = name;
        internal string Type { get; } = type;
        internal LibraryView Library { get; } = library;
    }

    // No UI or caller-supplied credentials yet. Keep the fixture token in-memory only.
    internal sealed class FixtureSession(Uri origin, int provider, string userId, string token)
    {
        internal Uri Origin { get; } = origin;
        internal int Provider { get; } = provider;
        internal string UserId { get; } = userId;
        internal string Token { get; } = token;
        private readonly object _viewsGate = new();
        private long _requestedViews;
        private long _publishedViews;

        internal long BeginViews()
        {
            lock (_viewsGate) return ++_requestedViews;
        }

        internal bool PublishViews(long revision)
        {
            lock (_viewsGate)
            {
                if (_requestedViews != revision) return false;
                _publishedViews = revision;
                return true;
            }
        }

        // One write per provider play session, even if it is resolved into a second ticket.
        private readonly HashSet<string> _reportedStops = new(StringComparer.Ordinal);

        internal StopResult? ReserveFixtureStop(FixturePlayback playback)
        {
            lock (_viewsGate)
            {
                if (!OwnsView(playback.Library)) return StopResult.StaleSelection;
                return _reportedStops.Add(playback.Session!)
                    ? null : StopResult.AlreadyDispatched;
            }
        }

        internal bool OwnsView(LibraryView view)
        {
            lock (_viewsGate)
                return ReferenceEquals(view.Owner, this) && _publishedViews != 0 &&
                    view.Revision == _publishedViews;
        }
    }

    internal enum Result { Identified, InvalidEndpoint, Rejected, WrongProvider, InvalidResponse, TimedOut, Unavailable, StaleSelection }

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

    internal enum FixtureLogin { Primary, ReturningClient, OtherAccount }

    internal static async Task<(Result Result, FixtureSession? Session)> SignInFixtureAsync(
        Uri origin, int provider, TimeSpan deadline, CancellationToken cancel, FixtureLogin login = FixtureLogin.Primary)
    {
        string? fixtureUser = login switch
        {
            FixtureLogin.Primary => "fixture-user",
            FixtureLogin.ReturningClient => "fixture-returning",
            FixtureLogin.OtherAccount => "fixture-other",
            _ => null,
        };
        if (fixtureUser is null) return (Result.InvalidEndpoint, null);
        var (result, json) = await RequestAsync(origin, provider, Operation.SignIn, null, deadline, cancel, fixtureUser);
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

    // Providers may omit scope and offset, but an explicit contradiction cannot describe
    // this page, even if all IDs are distinct and the reported total still adds up.
    private static bool Scoped(JsonElement obj, FixtureSession account) => !obj.TryGetProperty("UserId", out _) ||
        (TryText(obj, "UserId", out var user) && user == account.UserId);

    private static bool PageMatches(JsonElement root, FixtureSession account, int offset) =>
        Scoped(root, account) && (!root.TryGetProperty("StartIndex", out _) ||
            (TryUnique(root, "StartIndex", out var start) && start.ValueKind == JsonValueKind.Number &&
                start.TryGetInt32(out int actual) && actual == offset));

    private static bool CatalogRowMatches(JsonElement row, FixtureSession account)
    {
        if (row.ValueKind != JsonValueKind.Object || !Scoped(row, account)) return false;
        if (!row.TryGetProperty("UserData", out _)) return true;
        if (!TryUnique(row, "UserData", out var data)) return false;
        return data.ValueKind == JsonValueKind.Null || (data.ValueKind == JsonValueKind.Object && Scoped(data, account));
    }

    internal static async Task<(Result Result, IReadOnlyList<LibraryView>? Views)> ListFixtureViewsAsync(
        FixtureSession session, TimeSpan deadline, CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        long revision = session.BeginViews();
        var (result, json) = await RequestAsync(session.Origin, session.Provider,
            Operation.Views, session, deadline, cancel);
        using var reply = json;
        if (reply is null) return (result, null);
        var root = reply.RootElement;
        if (!PageMatches(root, session, 0) || !TryUnique(root, "Items", out var items) ||
            items.ValueKind != JsonValueKind.Array || items.GetArrayLength() > 256)
            return (Result.InvalidResponse, null);
        if (root.TryGetProperty("TotalRecordCount", out _) &&
            (!TryUnique(root, "TotalRecordCount", out var count) || count.ValueKind != JsonValueKind.Number ||
                !count.TryGetInt32(out int total) || total != items.GetArrayLength()))
            return (Result.InvalidResponse, null);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var views = new List<LibraryView>(items.GetArrayLength());
        foreach (var item in items.EnumerateArray())
        {
            if (!CatalogRowMatches(item, session) || !TryText(item, "Id", out var id) ||
                !TryText(item, "Name", out var name) || !seen.Add(id))
                return (Result.InvalidResponse, null);
            views.Add(new LibraryView(id, name, session, revision));
        }
        cancel.ThrowIfCancellationRequested();
        if (!session.PublishViews(revision)) return (Result.StaleSelection, null);
        return (Result.Identified, views.AsReadOnly());
    }

    internal static async Task<(Result Result, IReadOnlyList<CatalogItem>? Items)> ListFixtureItemsAsync(
        FixtureSession session, LibraryView library, TimeSpan deadline, CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        if (!session.OwnsView(library)) return (Result.StaleSelection, null);
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        budget.CancelAfter(deadline);
        var staged = new List<CatalogItem>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        int offset = 0, expected = -1;
        try
        {
            while (true)
            {
                budget.Token.ThrowIfCancellationRequested();
                var (result, json) = await RequestAsync(session.Origin, session.Provider,
                    Operation.Items, session, Timeout.InfiniteTimeSpan, budget.Token, library.Id, offset);
                using var reply = json;
                if (!session.OwnsView(library)) return (Result.StaleSelection, null);
                if (reply is null) return (result, null);

                var root = reply.RootElement;
                if (!PageMatches(root, session, offset) ||
                    !TryUnique(root, "TotalRecordCount", out var count) || count.ValueKind != JsonValueKind.Number ||
                    !count.TryGetInt32(out int total) || !TryUnique(root, "Items", out var items) ||
                    items.ValueKind != JsonValueKind.Array)
                    return (Result.InvalidResponse, null);
                int next = CatalogPage(200, offset, expected, total, items.GetArrayLength());
                if (next < 0) return (Result.InvalidResponse, null);
                foreach (var row in items.EnumerateArray())
                {
                    if (!CatalogRowMatches(row, session) || !TryText(row, "Id", out var id) ||
                        !TryText(row, "Name", out var name) || !TryText(row, "Type", out var type) ||
                        type is not ("Movie" or "Series") || !seen.Add(id))
                        return (Result.InvalidResponse, null);
                    staged.Add(new CatalogItem(id, name, type, library));
                }
                budget.Token.ThrowIfCancellationRequested();
                if (!session.OwnsView(library)) return (Result.StaleSelection, null);
                if (next == 0) return (Result.Identified, staged.AsReadOnly());
                offset = next;
                expected = total;
            }
        }
        catch (OperationCanceledException) when (!cancel.IsCancellationRequested)
        {
            return (Result.TimedOut, null);
        }
    }

#if DEBUG
    [DllImport("viora_core", EntryPoint = "viora_resume_feed_shape_v1", ExactSpelling = true,
        CallingConvention = CallingConvention.Cdecl)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static extern int ResumeFeedShape(int status, int total, int count);

    internal readonly record struct ResumeItem(string Id, string Name, string Type, long PositionMs, long DurationMs);

    internal readonly record struct PlayedItem(string Id, string Name, string? SeriesName, int? Year);

    private static bool HistoryPage(JsonElement root, FixtureSession account, Operation operation, out JsonElement items)
    {
        int total = TryUnique(root, "TotalRecordCount", out var value) && value.ValueKind == JsonValueKind.Number &&
            value.TryGetInt32(out int parsed) ? parsed : -1;
        int count = TryUnique(root, "Items", out items) && items.ValueKind == JsonValueKind.Array
            ? items.GetArrayLength() : -1;
        // The raw count is bounded before deduplication. Neither feed is an exhaustive catalog.
        return PageMatches(root, account, 0) && (operation == Operation.ResumeFeed
            ? ResumeFeedShape(200, total, count) == 0
            : count <= 60 && CatalogPage(200, 0, -1, total, count) >= 0);
    }

    private static bool CollectionRow(JsonElement row, FixtureSession account, HashSet<string> seen,
        out string id, out string name, out string type, out JsonElement data)
    {
        id = name = type = "";
        data = default;
        if (row.ValueKind != JsonValueKind.Object || !Scoped(row, account) || !TryText(row, "Id", out id) ||
            id.Length > 128 || !seen.Add(id) || !TryText(row, "Name", out name) || !TryText(row, "Type", out type) ||
            !TryUnique(row, "UserData", out data) || data.ValueKind != JsonValueKind.Object || !Scoped(data, account))
            return false;
        foreach (char c in id)
            if (!char.IsAsciiLetterOrDigit(c) && c is not ('_' or '-')) return false;
        return true;
    }

    private static bool HistoryRow(JsonElement row, FixtureSession account, HashSet<string> seen,
        out string id, out string name, out string type, out JsonElement data, out bool played)
    {
        played = false;
        if (!CollectionRow(row, account, seen, out id, out name, out type, out data) ||
            type is not ("Movie" or "Episode") || !TryUnique(data, "Played", out var flag) ||
            flag.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) return false;
        played = flag.GetBoolean();
        return true;
    }

    private static readonly string[] MovieProviders = ["Tmdb", "Imdb", "Tvdb"];

    // This is not search grouping: don't merge different movie years or episodes across series.
    private static bool PlayedKey(JsonElement row, string type, string name,
        out string key, out string? series, out int? year)
    {
        key = "";
        series = null;
        year = null;
        if (type == "Episode")
        {
            if (row.TryGetProperty("SeriesName", out _))
            {
                if (!TryUnique(row, "SeriesName", out var label)) return false;
                if (label.ValueKind != JsonValueKind.Null &&
                    !(label.ValueKind == JsonValueKind.String && label.ValueEquals("")) &&
                    !TryText(row, "SeriesName", out series)) return false;
            }
            string? identity = series;
            if (identity is null && !TryText(row, "SeriesId", out identity)) return false;
            key = "ep:" + identity;
            return true;
        }
        if (!TryYear(row, out year)) return false;
        if (row.TryGetProperty("ProviderIds", out _))
        {
            if (!TryUnique(row, "ProviderIds", out var ids) || ids.ValueKind != JsonValueKind.Object) return false;
            foreach (string field in MovieProviders)
            {
                if (!TryAlias(ids, field, out var id)) return false;
                if (id is null) continue;
                key = field + ":" + id;
                return true;
            }
        }
        string normalized = NormalizeTitle(name);
        key = FormattableString.Invariant($"title:{normalized}:{year}");
        return normalized.Length > 0;
    }

    private static bool TryYear(JsonElement row, out int? year)
    {
        year = null;
        if (row.TryGetProperty("ProductionYear", out _))
        {
            if (!TryUnique(row, "ProductionYear", out var value) || value.ValueKind != JsonValueKind.Number ||
                !value.TryGetInt32(out int parsed) || parsed is < 1 or > 9999) return false;
            year = parsed;
        }
        return true;
    }

    private static bool TryAlias(JsonElement ids, string field, out string? alias)
    {
        alias = null;
        string lower = field.ToLowerInvariant();
        bool primary = ids.TryGetProperty(field, out _);
        bool alternate = ids.TryGetProperty(lower, out _);
        if (!primary && !alternate) return true;
        if (primary && alternate || !TryUnique(ids, primary ? field : lower, out var value)) return false;
        if (value.ValueKind == JsonValueKind.String && value.ValueEquals("")) return true;
        if (!TryText(ids, primary ? field : lower, out var id)) return false;
        alias = id;
        return true;
    }

    private static string NormalizeTitle(string name)
    {
        // Synthetic title fallback only. Full traditional/simplified conversion remains outside this pilot.
        var normalized = new StringBuilder();
        foreach (var rune in name.EnumerateRunes())
        {
            Rune half = rune.Value is >= 0xff01 and <= 0xff5e ? new Rune(rune.Value - 0xfee0) : rune;
            if (!Rune.IsWhiteSpace(half) && !Rune.IsPunctuation(half) && !Rune.IsSymbol(half))
                normalized.Append(Rune.ToLowerInvariant(half).ToString());
        }
        return normalized.ToString();
    }

    [DllImport("viora_core", EntryPoint = "viora_favorite_primary_v1", ExactSpelling = true,
        CallingConvention = CallingConvention.Cdecl)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static extern int FavoritePrimary(byte[] rows, uint length, [Out] byte[] primary, uint capacity);

    internal sealed record FavoriteItem(string Id, string Name, string Type, int? Year);

    // Keep the same title fallback as the pilot history plus the year/season labels stripped
    // by title_norm.dart. No Traditional/Simplified conversion in this synthetic preview yet.
    private static string FavoriteTitle(string name)
    {
        var half = new StringBuilder(name.Length);
        foreach (char c in name)
            half.Append(c is >= '\uff01' and <= '\uff5e' ? (char)(c - 0xfee0) : c == '\u3000' ? ' ' : c);
        return NormalizeTitle(System.Text.RegularExpressions.Regex.Replace(half.ToString().ToLowerInvariant(),
            @"[\(\[【]\s*[0-9]{4}\s*[\)\]】]|第\s*[0-9一二三四五六七八九十]+\s*[季部]|\bseason\s*[0-9]+\b", ""));
    }

    private static bool WriteFavorite(BinaryWriter output, FavoriteItem item, JsonElement row)
    {
        bool WriteText(string text)
        {
            int size = Encoding.UTF8.GetByteCount(text);
            if (size > ushort.MaxValue || output.BaseStream.Position + 2 + size > MaxItemsResponse) return false;
            output.Write((ushort)size);
            output.Write(Encoding.UTF8.GetBytes(text));
            return true;
        }

        string normalized = FavoriteTitle(item.Name);
        output.Write((byte)(item.Type == "Movie" ? 1 : 2));
        output.Write((ushort)(item.Year ?? 0));
        if (normalized.Length == 0 || !WriteText(item.Id) || !WriteText(normalized)) return false;
        JsonElement ids = default;
        if (row.TryGetProperty("ProviderIds", out _) &&
            (!TryUnique(row, "ProviderIds", out ids) || ids.ValueKind != JsonValueKind.Object)) return false;
        foreach (string field in MovieProviders)
        {
            string? alias = null;
            if (ids.ValueKind == JsonValueKind.Object && !TryAlias(ids, field, out alias)) return false;
            if (!WriteText(alias?.Trim() ?? "")) return false;
        }
        return true;
    }

    // Favorites are a complete collection, not a first-page feed. One deadline covers every
    // short page. An invalid later page must never turn a partial response into a snapshot.
    internal static async Task<(Result Result, IReadOnlyList<FavoriteItem>? Items)> ListFixtureFavoritesAsync(
        FixtureSession session, TimeSpan deadline, CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        if (session.Provider != 1) return (Result.WrongProvider, null);
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        budget.CancelAfter(deadline);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var staged = new List<FavoriteItem>();
        using var bytes = new MemoryStream();
        using var output = new BinaryWriter(bytes, Encoding.UTF8);
        output.Write((ushort)0);
        int expected = -1;
        try
        {
            for (int page = 0; page < 10; page++)
            {
                int offset = staged.Count;
                var (result, json) = await RequestAsync(session.Origin, session.Provider, Operation.FavoriteFeed,
                    session, Timeout.InfiniteTimeSpan, budget.Token, offset: offset);
                using var reply = json;
                if (reply is null) return (result, null);
                var root = reply.RootElement;
                if (!PageMatches(root, session, offset) ||
                    !TryUnique(root, "TotalRecordCount", out var count) || count.ValueKind != JsonValueKind.Number ||
                    !count.TryGetInt32(out int total) || total > 1000 || !TryUnique(root, "Items", out var items) ||
                    items.ValueKind != JsonValueKind.Array) return (Result.InvalidResponse, null);
                int next = CatalogPage(200, offset, expected, total, items.GetArrayLength());
                if (next < 0) return (Result.InvalidResponse, null);
                foreach (var row in items.EnumerateArray())
                {
                    if (!CollectionRow(row, session, seen, out var id, out var name, out var type, out var data) ||
                        type is not ("Movie" or "Series") || !TryUnique(data, "IsFavorite", out var flag) ||
                        flag.ValueKind != JsonValueKind.True || !TryYear(row, out int? year))
                        return (Result.InvalidResponse, null);
                    var item = new FavoriteItem(id, name, type, year);
                    if (!WriteFavorite(output, item, row)) return (Result.InvalidResponse, null);
                    staged.Add(item);
                }
                budget.Token.ThrowIfCancellationRequested();
                expected = total;
                if (next != 0) continue;
                if (staged.Count == 0) return (Result.Identified, Array.Empty<FavoriteItem>());
                // Rust applies ordered provider aliases, media kind and year rules to ALL pages.
                bytes.Position = 0;
                output.Write((ushort)staged.Count);
                var indices = new byte[2 * staged.Count];
                int groups = FavoritePrimary(bytes.GetBuffer(), (uint)bytes.Length, indices, (uint)indices.Length);
                if (groups <= 0 || groups > staged.Count) return (Result.InvalidResponse, null);
                var primary = new List<FavoriteItem>(groups);
                int previous = -1;
                for (int i = 0; i < groups; i++)
                {
                    int index = indices[i * 2] | indices[i * 2 + 1] << 8;
                    if (index <= previous || index >= staged.Count) return (Result.InvalidResponse, null);
                    primary.Add(staged[index]);
                    previous = index;
                }
                budget.Token.ThrowIfCancellationRequested();
                return (Result.Identified, primary.AsReadOnly());
            }
            return (Result.InvalidResponse, null);
        }
        catch (OperationCanceledException) when (!cancel.IsCancellationRequested)
        {
            return (Result.TimedOut, null);
        }
    }

    internal static async Task<(Result Result, IReadOnlyList<PlayedItem>? Items)> ListFixturePlayedAsync(
        FixtureSession session, TimeSpan deadline, CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        if (session.Provider != 1) return (Result.WrongProvider, null);
        var (result, json) = await RequestAsync(session.Origin, session.Provider,
            Operation.PlayedFeed, session, deadline, cancel);
        using var reply = json;
        if (reply is null) return (result, null);
        if (!HistoryPage(reply.RootElement, session, Operation.PlayedFeed, out var items))
            return (Result.InvalidResponse, null);

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var titles = new HashSet<string>(StringComparer.Ordinal);
        var staged = new List<PlayedItem>(items.GetArrayLength());
        foreach (var row in items.EnumerateArray())
        {
            if (!HistoryRow(row, session, seen, out var id, out var name, out var type, out _, out bool played) ||
                !played || !PlayedKey(row, type, name, out var key, out var series, out var year))
                return (Result.InvalidResponse, null);
            if (titles.Add(key)) staged.Add(new(id, name, series, year));
        }
        cancel.ThrowIfCancellationRequested();
        return (Result.Identified, staged.AsReadOnly());
    }

    // A read-only first page, not a catalog selection. Never request playback tickets for the rows.
    internal static async Task<(Result Result, IReadOnlyList<ResumeItem>? Items)> ListFixtureResumeAsync(
        FixtureSession session, TimeSpan deadline, CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        if (session.Provider != 1) return (Result.WrongProvider, null);
        var (result, json) = await RequestAsync(session.Origin, session.Provider,
            Operation.ResumeFeed, session, deadline, cancel);
        using var reply = json;
        if (reply is null) return (result, null);
        if (!HistoryPage(reply.RootElement, session, Operation.ResumeFeed, out var items))
            return (Result.InvalidResponse, null);
        var staged = new List<ResumeItem>(items.GetArrayLength());
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in items.EnumerateArray())
        {
            if (!HistoryRow(row, session, seen, out var id, out var name, out var type, out var data, out bool played) ||
                !TryUnique(row, "RunTimeTicks", out var runtime) || runtime.ValueKind != JsonValueKind.Number ||
                !runtime.TryGetInt64(out long duration) || duration < TimeSpan.TicksPerMillisecond ||
                !TryUnique(data, "PlaybackPositionTicks", out var ticks) || ticks.ValueKind != JsonValueKind.Number ||
                !ticks.TryGetInt64(out long position) || position < 0 || position > duration)
                return (Result.InvalidResponse, null);
            if (played || position == 0) continue;
            long durationMs = duration / TimeSpan.TicksPerMillisecond;
            long positionMs = SeekPosition.ProviderResumeMs(position, durationMs, true);
            if (positionMs <= 0) return (Result.InvalidResponse, null);
            staged.Add(new(id, name, type, positionMs, durationMs));
        }
        cancel.ThrowIfCancellationRequested();
        return (Result.Identified, staged.AsReadOnly());
    }
#endif

    internal static Task<(Result Result, FixturePlayback? Playback)> ReadFixturePlaybackInfoAsync(
        FixtureSession session, CatalogItem item, string? version, TimeSpan deadline, CancellationToken cancel) =>
        FixturePlayback.ResolveAsync(session, item, version, deadline, cancel);

    internal sealed class FixturePlayback
    {
        private FixturePlayback(LibraryView library, ProviderPlaybackInfo.Playback playback)
        {
            Library = library;
            Item = playback.Item;
            Version = playback.Version;
            Session = playback.Session;
            DurationMs = playback.DurationMs;
        }

        internal LibraryView Library { get; }
        internal string Item { get; }
        internal string Version { get; }
        internal string? Session { get; }
        internal long? DurationMs { get; }

        internal static async Task<(Result Result, FixturePlayback? Playback)> ResolveAsync(
            FixtureSession session, CatalogItem item, string? version, TimeSpan deadline, CancellationToken cancel)
        {
            cancel.ThrowIfCancellationRequested();
            if (!session.OwnsView(item.Library)) return (Result.StaleSelection, null);
            if (item.Type != "Movie") return (Result.InvalidEndpoint, null);
            var (result, json) = await RequestAsync(session.Origin, session.Provider,
                Operation.PlaybackInfo, session, deadline, cancel, item.Id);
            using var reply = json;
            if (!session.OwnsView(item.Library)) return (Result.StaleSelection, null);
            if (reply is null) return (result, null);
            try
            {
                var playback = ProviderPlaybackInfo.Decode(item.Id, version, reply.RootElement);
                cancel.ThrowIfCancellationRequested();
                return session.OwnsView(item.Library)
                    ? (Result.Identified, new FixturePlayback(item.Library, playback)) : (Result.StaleSelection, null);
            }
            catch (ProviderPlaybackInfo.Rejected) { return (Result.InvalidResponse, null); }
            catch (InvalidOperationException) { return (Result.InvalidResponse, null); }
        }
    }

    // An observed value does not prove which playback session last wrote it.
    internal static async Task<(Result Result, long? Ticks)> ObserveFixtureProgressAsync(
        FixtureSession session, FixturePlayback playback, TimeSpan deadline, CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        if (!session.OwnsView(playback.Library)) return (Result.StaleSelection, null);
        var (result, json) = await RequestAsync(session.Origin, session.Provider,
            Operation.Progress, session, deadline, cancel, playback.Item);
        using var reply = json;
        cancel.ThrowIfCancellationRequested();
        if (!session.OwnsView(playback.Library)) return (Result.StaleSelection, null);
        if (reply is null) return (result, null);
        var row = reply.RootElement;
        if (!Scoped(row, session) || !TryText(row, "Id", out var id) || id != playback.Item ||
            !TryUnique(row, "UserData", out var data) || data.ValueKind != JsonValueKind.Object || !Scoped(data, session) ||
            !TryUnique(data, "PlaybackPositionTicks", out var ticks) || ticks.ValueKind != JsonValueKind.Number ||
            !ticks.TryGetInt64(out long value) || value < 0)
            return (Result.InvalidResponse, null);
        return (Result.Identified, value);
    }

    internal enum StopResult { Confirmed, Rejected, Unknown, Invalid, StaleSelection, AlreadyDispatched }

    internal static async Task<StopResult> ReportFixtureStopAsync(FixtureSession session,
        FixturePlayback playback, long positionMs, TimeSpan deadline, CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        if (!session.OwnsView(playback.Library)) return StopResult.StaleSelection;
        long ticks = ReportTicks(positionMs);
        if (ticks < 0 || playback.DurationMs is long duration && positionMs > duration ||
            string.IsNullOrEmpty(playback.Session)) return StopResult.Invalid;

        var origin = session.Origin;
        byte[]? prefix = LoopbackPrefix(origin, session.Provider);
        if (prefix is null || session.Token.Length == 0 || !ValidToken(session.Token))
            return StopResult.Invalid;
        var output = new byte[2048 * 3 + 64];
        int length = StoppedTarget(session.Provider, prefix, (uint)prefix.Length, output, (uint)output.Length);
        if (length <= 0 || length > output.Length) return StopResult.Invalid;
        var target = new Uri(origin, Encoding.ASCII.GetString(output, 0, length));
        if (!SameOrigin(origin, target)) return StopResult.Invalid;

        using var request = new HttpRequestMessage(HttpMethod.Post, target)
        {
            Content = new StringContent(JsonSerializer.Serialize(new
            {
                ItemId = playback.Item, MediaSourceId = playback.Version, PlaySessionId = playback.Session,
                PositionTicks = ticks, CanSeek = true, PlayMethod = "DirectPlay",
            }), Encoding.UTF8, "application/json"),
        };
        AttachApiIdentity(request, session.Provider, session);
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        budget.CancelAfter(deadline);
        cancel.ThrowIfCancellationRequested();
        var reservation = session.ReserveFixtureStop(playback);
        if (reservation is { } blocked) return blocked;
        // Once reserved, failure to receive a response does not permit a second POST.
        try
        {
            using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, budget.Token);
            return (int)response.StatusCode switch
            {
                204 => StopResult.Confirmed,
                400 or 401 or 403 or 404 => StopResult.Rejected,
                _ => StopResult.Unknown,
            };
        }
        catch (OperationCanceledException) { return StopResult.Unknown; }
        catch (HttpRequestException) { return StopResult.Unknown; }
        catch (IOException) { return StopResult.Unknown; }
    }

    // This only verifies the fixture transfer. The installed player does not use this byte buffer.
    internal static async Task<(Result Result, byte[]? Bytes)> ReadFixtureClipAsync(FixtureSession session,
        FixturePlayback playback, (long From, long To)? range, TimeSpan deadline, CancellationToken cancel)
    {
        const int maxClip = 256 * 1024;
        cancel.ThrowIfCancellationRequested();
        if (!session.OwnsView(playback.Library)) return (Result.StaleSelection, null);
        if (range is { } requested && (requested.From < 0 || requested.To < requested.From ||
            requested.To - requested.From >= maxClip))
            return (Result.InvalidEndpoint, null);

        var origin = session.Origin;
        byte[]? prefix = LoopbackPrefix(origin, session.Provider);
        if (prefix is null || session.Token.Length == 0 || !ValidToken(session.Token))
            return (Result.InvalidEndpoint, null);
        byte[] user = Encoding.UTF8.GetBytes(session.UserId);
        byte[] item = Encoding.UTF8.GetBytes(playback.Item);
        byte[] source = Encoding.UTF8.GetBytes(playback.Version);
        if (string.IsNullOrEmpty(playback.Session)) return (Result.InvalidResponse, null);
        byte[] playSession = Encoding.UTF8.GetBytes(playback.Session);
        var output = new byte[(2048 + 3 * 256) * 3 + 256];
        int length = StreamTarget(session.Provider, prefix, (uint)prefix.Length, user, (uint)user.Length,
            item, (uint)item.Length, source, (uint)source.Length, playSession, (uint)playSession.Length,
            output, (uint)output.Length);
        if (length <= 0 || length > output.Length) return (Result.InvalidEndpoint, null);
        var target = new Uri(origin, Encoding.ASCII.GetString(output, 0, length) +
            "&api_key=" + Uri.EscapeDataString(session.Token));
        if (!SameOrigin(origin, target)) return (Result.InvalidEndpoint, null);

        using var request = new HttpRequestMessage(HttpMethod.Get, target);
        if (range is { } r) request.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(r.From, r.To);
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        budget.CancelAfter(deadline);
        try
        {
            using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, budget.Token);
            if (response.StatusCode != (range is null ? HttpStatusCode.OK : HttpStatusCode.PartialContent))
                return (Result.Rejected, null);
            var headers = response.Content.Headers;
            if (!string.Equals(headers.ContentType?.MediaType, "video/mp4", StringComparison.OrdinalIgnoreCase) ||
                headers.ContentEncoding.Count != 0 || headers.ContentLength is not long count ||
                count <= 0 || count > maxClip)
                return (Result.InvalidResponse, null);
            var actual = headers.ContentRange;
            if (range is { } expected)
            {
                if (actual is null || actual.Unit != "bytes" || actual.From != expected.From ||
                    actual.To != expected.To || actual.Length is not long total || total <= expected.To ||
                    count != expected.To - expected.From + 1)
                    return (Result.InvalidResponse, null);
            }
            else if (actual is not null) return (Result.InvalidResponse, null);

            using var stream = await response.Content.ReadAsStreamAsync(budget.Token);
            var bytes = new byte[(int)count];
            await stream.ReadExactlyAsync(bytes.AsMemory(), budget.Token);
            if (await stream.ReadAsync(new byte[1].AsMemory(), budget.Token) != 0)
                return (Result.InvalidResponse, null);
            budget.Token.ThrowIfCancellationRequested();
            return session.OwnsView(playback.Library) ? (Result.Identified, bytes) : (Result.StaleSelection, null);
        }
        catch (OperationCanceledException) when (!cancel.IsCancellationRequested) { return (Result.TimedOut, null); }
        catch (HttpRequestException) { return (Result.Unavailable, null); }
        catch (IOException) { return (Result.Unavailable, null); }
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

    private static bool SameOrigin(Uri origin, Uri target) =>
        target.Scheme == origin.Scheme && target.Host == origin.Host && target.Port == origin.Port &&
        target.UserInfo.Length == 0;

    private static byte[]? LoopbackPrefix(Uri origin, int provider)
    {
        if (!origin.IsAbsoluteUri || origin.Scheme != Uri.UriSchemeHttp || origin.Host != "127.0.0.1" ||
            origin.UserInfo.Length != 0 || origin.Query.Length != 0 || origin.Fragment.Length != 0 ||
            provider is not (1 or 2))
            return null;

        string rawPath = origin.AbsolutePath;
        if (rawPath.Contains("%2f", StringComparison.OrdinalIgnoreCase) ||
            rawPath.Contains("%5c", StringComparison.OrdinalIgnoreCase))
            return null;
        return Encoding.UTF8.GetBytes(Uri.UnescapeDataString(rawPath));
    }

    private static void AttachApiIdentity(HttpRequestMessage request, int provider, FixtureSession? session)
    {
        string identity = Identity;
        if (session is not null)
        {
            if (provider == 1) request.Headers.Add("X-Emby-Token", session.Token);
            else identity += $", Token=\"{session.Token}\"";
        }
        request.Headers.Add(provider == 1 ? "X-Emby-Authorization" : "Authorization", identity);
    }

    private static async Task<(Result Result, JsonDocument? Json)> RequestAsync(
        Uri origin, int provider, Operation operation, FixtureSession? session,
        TimeSpan deadline, CancellationToken cancel, string? library = null, int offset = 0)
    {
        cancel.ThrowIfCancellationRequested();
        byte[]? prefix = LoopbackPrefix(origin, provider);
        if (prefix is null) return (Result.InvalidEndpoint, null);
        var output = new byte[(2048 + 256) * 3 + 64];
        int length;
        bool authenticated = operation is not (Operation.Discovery or Operation.SignIn);
        if (authenticated)
        {
            if (session is null || session.Token.Length == 0 || !ValidToken(session.Token))
                return (Result.InvalidResponse, null);
            byte[] user = Encoding.UTF8.GetBytes(session.UserId);
            if (operation is Operation.Items or Operation.PlaybackInfo or Operation.Progress)
            {
                if (library is null) return (Result.InvalidEndpoint, null);
                byte[] parent = Encoding.UTF8.GetBytes(library);
                length = operation switch
                {
                    Operation.Items => ItemsTarget(provider, prefix, (uint)prefix.Length, user, (uint)user.Length,
                        parent, (uint)parent.Length, offset, output, (uint)output.Length),
                    Operation.Progress => ProgressTarget(provider, prefix, (uint)prefix.Length, user,
                        (uint)user.Length, parent, (uint)parent.Length, output, (uint)output.Length),
                    _ => PlaybackTarget(provider, prefix, (uint)prefix.Length, user, (uint)user.Length,
                        parent, (uint)parent.Length, output, (uint)output.Length),
                };
            }
            else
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
#if DEBUG
        if (operation is Operation.ResumeFeed or Operation.PlayedFeed or Operation.FavoriteFeed)
        {
            // Keep the Rust-validated server prefix and account segment; only replace the fixed leaf.
            if (!target.AbsolutePath.EndsWith("/Views", StringComparison.Ordinal))
                return (Result.InvalidEndpoint, null);
            target = new Uri(target, operation switch
            {
                Operation.FavoriteFeed => FormattableString.Invariant($"Items?Recursive=true&IncludeItemTypes=Movie,Series&Filters=IsFavorite&StartIndex={offset}&Limit=100&SortBy=SortName&SortOrder=Ascending&Fields=UserData,ProviderIds,ProductionYear"),
                Operation.PlayedFeed => "Items?Recursive=true&IncludeItemTypes=Movie,Episode&Filters=IsPlayed&StartIndex=0&Limit=60" +
                    "&SortBy=DatePlayed&SortOrder=Descending&Fields=UserData,ProviderIds,ProductionYear,SeriesName,SeriesId",
                _ => "Items/Resume?Limit=20&MediaTypes=Video&Fields=UserData,UserDataPlayCount,UserDataLastPlayedDate",
            });
        }
#endif
        if (!SameOrigin(origin, target))
            return (Result.InvalidEndpoint, null);

        using var request = new HttpRequestMessage(operation is Operation.SignIn or Operation.PlaybackInfo ? HttpMethod.Post : HttpMethod.Get, target);
        if (operation == Operation.SignIn)
            request.Content = new StringContent(JsonSerializer.Serialize(new { Username = library, Pw = "fixture-password" }),
                Encoding.UTF8, "application/json");
        else if (operation == Operation.PlaybackInfo && session is not null)
            request.Content = new StringContent(JsonSerializer.Serialize(new { session.UserId }),
                Encoding.UTF8, "application/json");
        AttachApiIdentity(request, provider, authenticated ? session : null);
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        budget.CancelAfter(deadline);
        try
        {
            using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, budget.Token);
            if ((int)response.StatusCode is 408 or 429 or >= 500) return (Result.Unavailable, null);
            int maxResponse = operation == Operation.Items ? MaxItemsResponse : MaxResponse;
#if DEBUG
            if (operation is Operation.PlayedFeed or Operation.FavoriteFeed) maxResponse = MaxItemsResponse;
            if ((operation is Operation.ResumeFeed or Operation.PlayedFeed or Operation.FavoriteFeed) &&
                response.StatusCode is not (HttpStatusCode.OK or HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden))
                return (Result.InvalidResponse, null);
#endif
            if (response.StatusCode != HttpStatusCode.OK) return (Result.Rejected, null);
            long? declared = response.Content.Headers.ContentLength;
            if (declared > maxResponse) return (Result.InvalidResponse, null);
            using var stream = await response.Content.ReadAsStreamAsync(budget.Token);
            // Read one past the ceiling for chunked replies; never parse a truncated valid prefix.
            var body = new byte[(int)(declared ?? maxResponse) + 1];
            int read = 0;
            while (read < body.Length)
            {
                int count = await stream.ReadAsync(body.AsMemory(read), budget.Token);
                if (count == 0) break;
                read += count;
            }
            budget.Token.ThrowIfCancellationRequested();
            // JsonDocument decodes strings lazily, so also check bytes in fields we do not project.
            if (read > maxResponse || (declared is long expectedLength && read != expectedLength) ||
                !System.Text.Unicode.Utf8.IsValid(body.AsSpan(0, read)))
                return (Result.InvalidResponse, null);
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
