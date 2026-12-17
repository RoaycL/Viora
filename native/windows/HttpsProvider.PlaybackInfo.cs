#if DEBUG
using System;
using System.Collections.Generic;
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
        private const int MaxMetadataBytes = 256 * 1024;
        private const int MaxSources = 32;
        private const int MaxStreams = 64;
        private static readonly UTF8Encoding StrictUtf8 = new(false, true);
        private object? _playback;

        // Opaque reference identity. Its only data are validated, inert selection identifiers.
        // Deliberately no URI, transport, authorization, or raw provider JSON on this receipt.
        internal sealed class PlaybackReceipt(string item, string source, string session)
        {
            internal (string Item, string Source) Selection => (item, source);

            internal bool Matches(string selectedItem, string selectedSource, string selectedSession) =>
                item == selectedItem && source == selectedSource && session == selectedSession;
        }

        [DllImport("viora_core", EntryPoint = "viora_playback_metadata_target_v1", ExactSpelling = true,
            CallingConvention = CallingConvention.Cdecl)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
        private static extern int MetadataTarget(int provider, byte[] prefix, uint prefixLength,
            byte[] user, uint userLength, byte[] item, uint itemLength, [Out] byte[] target, uint capacity);

        private Uri PlaybackTargetFor(Account account, string item)
        {
            var bytes = new byte[(2048 + 2 * 256) * 3 + 128];
            byte[] user = StrictUtf8.GetBytes(account.UserId), id = StrictUtf8.GetBytes(item);
            int n = MetadataTarget(_provider, _prefix, (uint)_prefix.Length, user, (uint)user.Length,
                id, (uint)id.Length, bytes, (uint)bytes.Length);
            if (n < 1 || n > bytes.Length ||
                !Uri.TryCreate(_origin, Encoding.ASCII.GetString(bytes, 0, n), out var target) ||
                !SameOrigin(_origin, target) || target.Fragment.Length != 0)
                throw new Failure(Reason.InvalidEndpoint);
            return target;
        }

        internal async Task<PlaybackReceipt> InspectPlaybackAsync(Account account, string item, string source,
            CancellationToken cancel = default)
        {
            object attempt = new();
            Task<JsonDocument> request;
            string token;
            lock (_gate)
            {
                RequireCurrent(account);
                cancel.ThrowIfCancellationRequested();
                _playback = attempt;
                token = _token!; // account identity is installed under this lock with its token
                if (!InertId(item, token) || !InertId(source, token) || !InertId(account.UserId, token))
                    throw new Failure(Reason.InvalidEndpoint);
                request = RequestAsync(PlaybackTargetFor(account, item), cancel, token,
                    JsonSerializer.Serialize(new { account.UserId }));
            }
            using var reply = await ReadAccountReply(request, account, attempt);
            lock (_gate) RequirePlayback(account, attempt);
            cancel.ThrowIfCancellationRequested();
            string session = DecodeMetadata(reply.RootElement, account, item, source, token);
            var receipt = new PlaybackReceipt(item, source, session);
            lock (_gate)
            {
                RequirePlayback(account, attempt);
                cancel.ThrowIfCancellationRequested();
                _playback = receipt;
            }
            return receipt;
        }

        private void RequirePlayback(Account account, object attempt)
        {
            RequireCurrent(account);
            if (attempt is null || !ReferenceEquals(_playback, attempt)) throw new Failure(Reason.Stale);
        }

        internal bool OwnsPlayback(Account account, PlaybackReceipt receipt)
        {
            lock (_gate)
                return !_closed && account is not null && receipt is not null &&
                    ReferenceEquals(_current, account) && ReferenceEquals(_playback, receipt);
        }

        private static bool InertId(string id, string token)
        {
            if (string.IsNullOrWhiteSpace(id) || id.Length > 256 || id.Trim() != id ||
                id is "." or ".." || id.IndexOfAny(['/', '\\', '%', '?', '#']) >= 0 ||
                id.Contains("fixture-password", StringComparison.Ordinal) || id.Contains(token, StringComparison.Ordinal))
                return false;
            foreach (char c in id)
                if (char.IsControl(c)) return false;
            try { return StrictUtf8.GetByteCount(id) <= 256; }
            catch (EncoderFallbackException) { return false; }
        }

        private static void MetadataScope(JsonElement obj, Account account, string item)
        {
            CheckScope(obj, account.ServerId, account.UserId);
            if (obj.TryGetProperty("ItemId", out _) && Text(obj, "ItemId") != item)
                throw new Failure(Reason.InvalidResponse);
        }

        private static string DecodeMetadata(JsonElement root, Account account, string item, string requested, string token)
        {
            MetadataScope(root, account, item);
            string session = Text(root, "PlaySessionId");
            if (!InertId(session, token) || !root.TryGetProperty("MediaSources", out var sources) ||
                sources.ValueKind != JsonValueKind.Array || sources.GetArrayLength() > MaxSources)
                throw new Failure(Reason.InvalidResponse);
            int requestedIndex = -1, index = 0;
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (JsonElement source in sources.EnumerateArray())
            {
                MetadataScope(source, account, item);
                string sourceId = Text(source, "Id");
                if (!InertId(sourceId, token) || !seen.Add(sourceId))
                    throw new Failure(Reason.InvalidResponse);
                if (source.TryGetProperty("MediaStreams", out var list) &&
                    (list.ValueKind != JsonValueKind.Array || list.GetArrayLength() > MaxStreams))
                    throw new Failure(Reason.InvalidResponse);
                if (sourceId == requested) requestedIndex = index;
                index++;
            }

            int selected = ProviderPlaybackInfo.SelectIndex(200, 0, index, requestedIndex);
            if (selected < 0 || selected != requestedIndex)
                throw new Failure(Reason.SourceUnavailable);
            RequireSupported(sources[selected], account, item);
            return session;
        }

        private static void RequireSupported(JsonElement source, Account account, string item)
        {
            static bool Is(JsonElement root, string field, string expected)
            {
                if (!TryText(root, field, out string text) || text.Length != expected.Length) return false;
                foreach (char c in text)
                    if (!char.IsAscii(c)) return false;
                return text.Equals(expected, StringComparison.OrdinalIgnoreCase);
            }
            static bool FalseOrAbsent(JsonElement root, string field) =>
                !root.TryGetProperty(field, out var value) || value.ValueKind == JsonValueKind.False;
            static bool EmptyStringOrMissing(JsonElement root, string field) =>
                !root.TryGetProperty(field, out var value) || value.ValueKind == JsonValueKind.Null ||
                (value.ValueKind == JsonValueKind.String && value.ValueEquals(""));
            static bool NoRequiredHeaders(JsonElement root) =>
                !root.TryGetProperty("RequiredHttpHeaders", out var value) || value.ValueKind == JsonValueKind.Null ||
                (value.ValueKind == JsonValueKind.Object && !value.EnumerateObject().MoveNext());

            if (!Is(source, "Container", "mp4") || !Is(source, "Protocol", "File") ||
                !source.TryGetProperty("SupportsDirectPlay", out var direct) || direct.ValueKind != JsonValueKind.True ||
                !NoRequiredHeaders(source) || !EmptyStringOrMissing(source, "OpenToken") ||
                !EmptyStringOrMissing(source, "LiveStreamId") ||
                !FalseOrAbsent(source, "IsRemote") || !FalseOrAbsent(source, "IsInfiniteStream") ||
                !FalseOrAbsent(source, "IsLive") || !FalseOrAbsent(source, "IsLiveStream") ||
                !FalseOrAbsent(source, "RequiresAuthentication") || !FalseOrAbsent(source, "RequiresOpening") ||
                !FalseOrAbsent(source, "RequiresClosing") || !FalseOrAbsent(source, "RequiresLooping") ||
                !FalseOrAbsent(source, "RequiresProbing") ||
                !source.TryGetProperty("MediaStreams", out var streams))
                throw new Failure(Reason.UnsupportedSource);

            bool video = false, audio = false;
            var seen = new HashSet<int>();
            foreach (JsonElement stream in streams.EnumerateArray())
            {
                MetadataScope(stream, account, item);
                if (stream.TryGetProperty("Index", out var idx) &&
                    (idx.ValueKind != JsonValueKind.Number || !idx.TryGetInt32(out int i) || i < 0 || !seen.Add(i)))
                    throw new Failure(Reason.InvalidResponse);
                switch (Text(stream, "Type"))
                {
                    case "Video" when Is(stream, "Codec", "h264") && FalseOrAbsent(stream, "IsExternal"):
                        video = true;
                        break;
                    case "Audio" when Is(stream, "Codec", "aac") && FalseOrAbsent(stream, "IsExternal"):
                        audio = true;
                        break;
                    case "Subtitle":
                        break; // no subtitle URL or payload is consumed by the metadata pilot
                    default:
                        throw new Failure(Reason.UnsupportedSource);
                }
            }
            if (!video || !audio) throw new Failure(Reason.UnsupportedSource);
        }
    }
}
#endif
