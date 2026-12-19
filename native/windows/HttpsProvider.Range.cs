#if DEBUG
using System;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Viora.WinUI;

internal static partial class ProviderDiscovery
{
    internal sealed partial class HttpsProvider
    {
        private const int MaxChunkBytes = 64 * 1024;
        private bool _rangeInFlight;
        private PlaybackReceipt? _probed;
        private MediaScope? _media;

        internal sealed class MediaLease(long size)
        {
            internal long Size { get; } = size;
        }

        private sealed class MediaScope(Account account, PlaybackReceipt receipt, long size, string etag)
        {
            internal Account Owner { get; } = account;
            internal PlaybackReceipt Receipt { get; } = receipt;
            internal MediaLease Lease { get; } = new(size);
            internal string Tag { get; } = etag;
            internal byte[] WireTag { get; } = Encoding.ASCII.GetBytes(etag);
        }

        private readonly record struct RangeReply(long Total, string Tag, byte[] Bytes);

        [DllImport("viora_core", EntryPoint = "viora_direct_mp4_path_v1", ExactSpelling = true,
            CallingConvention = CallingConvention.Cdecl)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
        private static extern int DirectMp4Path(int provider, byte[] prefix, uint prefixLength,
            byte[] item, uint itemLength, [Out] byte[] target, uint capacity);

        [DllImport("viora_core", EntryPoint = "viora_verified_media_range_status_v1", ExactSpelling = true,
            CallingConvention = CallingConvention.Cdecl)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
        private static extern int VerifiedMediaRangeStatus(int status, long wantFirst, long wantLast, long expectedTotal,
            long gotFirst, long gotLast, long gotTotal, long contentLength, byte[]? expectedTag, uint expectedTagLength,
            byte[] gotTag, uint gotTagLength, long received, int cleanEof);

        private Uri DirectMediaTarget(PlaybackReceipt receipt)
        {
            var (item, source) = receipt.Selection;
            var bytes = new byte[(2048 + 256) * 3 + 64];
            byte[] itemBytes = StrictUtf8.GetBytes(item);
            int n = DirectMp4Path(_provider, _prefix, (uint)_prefix.Length,
                itemBytes, (uint)itemBytes.Length, bytes, (uint)bytes.Length);
            if (n < 1 || n > bytes.Length) throw new Failure(Reason.InvalidEndpoint);
            string path = Encoding.ASCII.GetString(bytes, 0, n);
            string requestTarget = path + "?Static=true&MediaSourceId=" + Uri.EscapeDataString(source);
            if (!Uri.TryCreate(_origin, requestTarget, out var target) || !SameOrigin(_origin, target) ||
                target.Fragment.Length != 0 || target.PathAndQuery != requestTarget)
                throw new Failure(Reason.InvalidEndpoint);
            return target;
        }

        internal async Task<MediaLease> OpenMediaLeaseAsync(Account account, PlaybackReceipt receipt,
            CancellationToken cancel = default)
        {
            Task<RangeReply> pending;
            lock (_gate)
            {
                RequirePlayback(account, receipt);
                cancel.ThrowIfCancellationRequested();
                if (ReferenceEquals(_probed, receipt)) throw new Failure(Reason.Stale);
                if (_rangeInFlight) throw new Failure(Reason.Busy);
                var target = DirectMediaTarget(receipt);
                _probed = receipt; // One attempted probe per metadata generation, even on failure.
                _media = null;
                _rangeInFlight = true;
                pending = ReceiveRangeAsync(target, 0, 0, _token!, expected: null, cancel);
            }
            try
            {
                var reply = await ReadAccountReply(pending, account, receipt);
                // Probe evidence is one verified byte at EOF, never media handed to the decoder.
                lock (_gate)
                {
                    RequirePlayback(account, receipt);
                    cancel.ThrowIfCancellationRequested();
                    var scope = new MediaScope(account, receipt, reply.Total, reply.Tag);
                    _media = scope;
                    return scope.Lease;
                }
            }
            finally { lock (_gate) _rangeInFlight = false; }
        }

        private MediaScope CurrentMedia(Account account, MediaLease lease)
        {
            RequireCurrent(account);
            if (_media is not { } scope || !ReferenceEquals(scope.Lease, lease))
                throw new Failure(Reason.Stale);
            RequirePlayback(account, scope.Receipt);
            return scope;
        }

        // Debug, one explicitly requested chunk. No retry, fallback or temporary file.
        internal async Task<byte[]> ReadMediaRangeAsync(Account account, MediaLease lease, long first, long last,
            CancellationToken cancel = default)
        {
            Task<RangeReply> pending;
            MediaScope scope;
            lock (_gate)
            {
                scope = CurrentMedia(account, lease);
                cancel.ThrowIfCancellationRequested();
                if (first < 0 || last < first || last >= lease.Size || last - first >= MaxChunkBytes)
                    throw new Failure(Reason.InvalidEndpoint);
                if (_rangeInFlight) throw new Failure(Reason.Busy);
                var target = DirectMediaTarget(scope.Receipt);
                _rangeInFlight = true;
                pending = ReceiveRangeAsync(target, first, last, _token!, scope, cancel);
            }
            try
            {
                var reply = await ReadAccountReply(pending, account, scope.Receipt);
                lock (_gate)
                {
                    CurrentMedia(account, lease);
                    cancel.ThrowIfCancellationRequested();
                    return reply.Bytes;
                }
            }
            catch (Failure)
            {
                // A failed dispatched response retires exactly this representation.
                // Native caller cancellation (e.g. a seek) throws OCE instead and
                // leaves the prior pin in place; it never publishes response data.
                RetireMediaLease(account, lease);
                throw;
            }
            finally { lock (_gate) _rangeInFlight = false; }
        }

        internal void RetireMediaLease(Account account, MediaLease lease)
        {
            lock (_gate)
                if (_media is { } scope && ReferenceEquals(account, scope.Owner) && ReferenceEquals(scope.Lease, lease))
                    _media = null;
        }

        internal void PublishMediaBytes(Account account, MediaLease lease, CancellationToken cancel, Action publish)
        {
            lock (_gate)
            {
                CurrentMedia(account, lease);
                cancel.ThrowIfCancellationRequested();
                publish();
            }
        }

        private async Task<RangeReply> ReceiveRangeAsync(Uri target, long first, long last, string token,
            MediaScope? expected, CancellationToken cancel)
        {
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancel);
            budget.CancelAfter(TimeSpan.FromSeconds(5));
            using var request = NewRequest(HttpMethod.Get, target, token);
            request.Version = HttpVersion.Version11;
            request.VersionPolicy = HttpVersionPolicy.RequestVersionExact;
            request.Headers.Range = new RangeHeaderValue(first, last);
            // Forward exactly the tag the Rust probe accepted, not a normalized
            // validator, date, or caller-supplied header. Probe has no If-Range.
            if (expected is not null && !request.Headers.TryAddWithoutValidation("If-Range", expected.Tag))
                throw new Failure(Reason.InvalidResponse);
            request.Headers.AcceptEncoding.ParseAdd("identity");
            request.Headers.Accept.ParseAdd("video/mp4");

            try
            {
                using var reply = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, budget.Token);
                int status = (int)reply.StatusCode;
                if (status is 401 or 403) throw new Failure(Reason.Unauthorized);
                if (status is >= 300 and < 400) throw new Failure(Reason.Redirect);
                if (status is 408 or 429 or >= 500) throw new Failure(Reason.Unavailable);
                if (status != 206 || reply.Headers.NonValidated.Contains("Transfer-Encoding") ||
                    !string.Equals(Single(reply.Content.Headers, "Content-Type"), "video/mp4", StringComparison.OrdinalIgnoreCase))
                    throw new Failure(Reason.InvalidResponse);

                string? encoding = Single(reply.Content.Headers, "Content-Encoding", optional: true);
                if (encoding is not null && !encoding.Equals("identity", StringComparison.OrdinalIgnoreCase))
                    throw new Failure(Reason.InvalidResponse);
                if (!ContentRangeHeaderValue.TryParse(Single(reply.Content.Headers, "Content-Range"), out var range) ||
                    !range.Unit.Equals("bytes", StringComparison.OrdinalIgnoreCase) ||
                    range.From is not long gotFirst || range.To is not long gotLast || range.Length is not long gotTotal ||
                    !long.TryParse(Single(reply.Content.Headers, "Content-Length"), NumberStyles.None,
                        CultureInfo.InvariantCulture, out long length))
                    throw new Failure(Reason.InvalidResponse);
                string tag = Single(reply.Headers, "ETag")!;
                if (tag.Length is < 2 or > 256) throw new Failure(Reason.InvalidResponse);
                foreach (char c in tag)
                    if (!char.IsAscii(c)) throw new Failure(Reason.InvalidResponse);
                byte[] gotTag = Encoding.ASCII.GetBytes(tag);
                byte[]? expectedTag = expected?.WireTag;
                int Verdict(long received, int eof) => VerifiedMediaRangeStatus(status, first, last, expected?.Lease.Size ?? 0,
                    gotFirst, gotLast, gotTotal, length, expectedTag, (uint)(expectedTag?.Length ?? 0),
                    gotTag, (uint)gotTag.Length, received, eof);
                if (Verdict(-1, 0) != 1) throw new Failure(Reason.InvalidResponse);

                using var body = await reply.Content.ReadAsStreamAsync(budget.Token);
                int count = checked((int)length); // Rust bounded this exact entity to ≤64 KiB.
                var bytes = new byte[count];
                int read = await body.ReadAtLeastAsync(bytes, count, false, budget.Token);
                // EOF is the end of the verified HTTP entity, not the socket.
                bool eof = read == count && await body.ReadAsync(new byte[1], budget.Token) == 0;
                budget.Token.ThrowIfCancellationRequested();
                if (Verdict(read, eof ? 1 : 0) != 2) throw new Failure(Reason.InvalidResponse);
                return new RangeReply(gotTotal, tag, bytes);
            }
            catch (OperationCanceledException)
            {
                cancel.ThrowIfCancellationRequested();
                lock (_gate) throw new Failure(_closed ? Reason.Stale : Reason.TimedOut);
            }
            catch (HttpRequestException ex)
            {
                cancel.ThrowIfCancellationRequested();
                throw new Failure(ex.HttpRequestError switch
                {
                    HttpRequestError.SecureConnectionError => Reason.Untrusted,
                    HttpRequestError.InvalidResponse => Reason.InvalidResponse,
                    _ => Reason.Unavailable,
                });
            }
            catch (IOException)
            {
                cancel.ThrowIfCancellationRequested();
                throw new Failure(Reason.InvalidResponse);
            }
        }

        private static string? Single(HttpHeaders headers, string field, bool optional = false)
        {
            if (headers.NonValidated.TryGetValues(field, out var values) && values.Count == 1)
                foreach (string value in values) return value;
            if (optional && !headers.NonValidated.Contains(field)) return null;
            throw new Failure(Reason.InvalidResponse);
        }
    }
}
#endif
