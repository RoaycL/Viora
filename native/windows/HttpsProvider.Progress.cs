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
        internal enum ProgressState { Unavailable, ExplicitZero, Positive }

        // An account/item observation, never a seek position or a claim about
        // the writer or the timeline of the selected source.
        internal sealed class ProgressObservation(long? ticks)
        {
            internal long? Ticks { get; } = ticks;
            internal ProgressState State => Ticks switch
            {
                null => ProgressState.Unavailable,
                0 => ProgressState.ExplicitZero,
                _ => ProgressState.Positive,
            };
        }

        private PlaybackReceipt? _progressAttempt;
        private ProgressObservation? _progressObservation;

        internal async Task<ProgressObservation> ObserveProgressAsync(Account account, PlaybackReceipt receipt,
            CancellationToken cancel = default)
        {
            Task<JsonDocument> request;
            lock (_gate)
            {
                RequirePlayback(account, receipt);
                cancel.ThrowIfCancellationRequested();
                if (ReferenceEquals(_progressAttempt, receipt)) throw new Failure(Reason.Stale);
                _progressAttempt = receipt; // At most one GET for this selection, even on failure.
                _progressObservation = null;
                request = RequestAsync(ProgressUri(account, receipt), cancel, _token!);
            }
            using var reply = await ReadAccountReply(request, account, receipt);
            lock (_gate) RequirePlayback(account, receipt);
            cancel.ThrowIfCancellationRequested();
            ProgressObservation observation;
            try { observation = new ProgressObservation(DecodeProgress(reply.RootElement, account, receipt)); }
            catch (InvalidOperationException) { throw new Failure(Reason.InvalidResponse); }
            lock (_gate)
            {
                RequirePlayback(account, receipt);
                cancel.ThrowIfCancellationRequested();
                _progressObservation = observation;
                return observation;
            }
        }

        internal bool OwnsProgress(Account account, PlaybackReceipt receipt, ProgressObservation observation)
        {
            lock (_gate)
                return !_closed && account is not null && receipt is not null && observation is not null &&
                    ReferenceEquals(_current, account) && ReferenceEquals(_playback, receipt) &&
                    ReferenceEquals(_progressAttempt, receipt) && ReferenceEquals(_progressObservation, observation);
        }

        private Uri ProgressUri(Account account, PlaybackReceipt receipt)
        {
            byte[] user = StrictUtf8.GetBytes(account.UserId), item = StrictUtf8.GetBytes(receipt.Selection.Item);
            var bytes = new byte[(2048 + 2 * 256) * 3 + 128];
            int n = ProgressTarget(_provider, _prefix, (uint)_prefix.Length, user, (uint)user.Length,
                item, (uint)item.Length, bytes, (uint)bytes.Length);
            if (n < 1 || n > bytes.Length) throw new Failure(Reason.InvalidEndpoint);
            string target = Encoding.ASCII.GetString(bytes, 0, n);
            if (!Uri.TryCreate(_origin, target, out var uri) || !SameOrigin(_origin, uri) ||
                uri.Fragment.Length != 0 || uri.PathAndQuery != target)
                throw new Failure(Reason.InvalidEndpoint);
            return uri;
        }

        private static long? DecodeProgress(JsonElement root, Account account, PlaybackReceipt receipt)
        {
            var (item, source) = receipt.Selection;
            var row = ProgressFields(root);
            MatchProgressField(row, "Id", item);
            MatchScope(row);
            bool? rowPlayed = ReadPlayed(row);
            if (!row.TryGetValue("UserData", out var data) || data.ValueKind == JsonValueKind.Null)
                return null;
            var fields = ProgressFields(data);
            MatchScope(fields); // UserData.Id is not the item ID.
            bool? played = ReadPlayed(fields);
            if (rowPlayed.HasValue && played.HasValue && rowPlayed != played)
                throw new Failure(Reason.InvalidResponse);
            if (!fields.TryGetValue("PlaybackPositionTicks", out var position) || position.ValueKind == JsonValueKind.Null)
                return null;
            if (position.ValueKind != JsonValueKind.Number || !position.TryGetInt64(out long ticks))
                throw new Failure(Reason.InvalidResponse);
            // Do not let exponent, fractional or negative-zero spellings
            // masquerade as an exact nonnegative integer observation.
            foreach (char c in position.GetRawText())
                if (!char.IsAsciiDigit(c)) throw new Failure(Reason.InvalidResponse);
            if (ticks > 0 && (played == true || rowPlayed == true))
                throw new Failure(Reason.InvalidResponse);
            return ticks;

            void MatchScope(Dictionary<string, JsonElement> obj)
            {
                MatchProgressField(obj, "ServerId", account.ServerId);
                MatchProgressField(obj, "UserId", account.UserId);
                MatchProgressField(obj, "ItemId", item);
                MatchProgressField(obj, "MediaSourceId", source);
            }
        }

        private static Dictionary<string, JsonElement> ProgressFields(JsonElement obj)
        {
            if (obj.ValueKind != JsonValueKind.Object) throw new Failure(Reason.InvalidResponse);
            var fields = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
            foreach (var field in obj.EnumerateObject())
                if (!fields.TryAdd(field.Name, field.Value)) throw new Failure(Reason.InvalidResponse);
            if (fields.ContainsKey("ErrorCode") || fields.ContainsKey("Error")) throw new Failure(Reason.InvalidResponse);
            return fields;
        }

        private static void MatchProgressField(Dictionary<string, JsonElement> fields, string key, string expected)
        {
            if (!fields.TryGetValue(key, out var value)) return;
            try
            {
                if (value.ValueKind == JsonValueKind.String && value.ValueEquals(expected)) return;
            }
            catch (InvalidOperationException) { } // Malformed or unpaired Unicode cannot assert identity.
            throw new Failure(Reason.InvalidResponse);
        }

        private static bool? ReadPlayed(Dictionary<string, JsonElement> fields)
        {
            if (!fields.TryGetValue("Played", out var flag)) return null;
            return flag.ValueKind switch
            {
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                _ => throw new Failure(Reason.InvalidResponse),
            };
        }
    }
}
#endif
