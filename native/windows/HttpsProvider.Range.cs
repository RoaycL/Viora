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
        internal const int FixtureMediaSize = 847742;
        internal const string FixtureMediaETag = "\"viora-media-v1\"";
        private const int MaxChunkBytes = 64 * 1024;
        private bool _rangeInFlight;

        [DllImport("viora_core", EntryPoint = "viora_direct_mp4_path_v1", ExactSpelling = true,
            CallingConvention = CallingConvention.Cdecl)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
        private static extern int DirectMp4Path(int provider, byte[] prefix, uint prefixLength,
            byte[] item, uint itemLength, [Out] byte[] target, uint capacity);

        [DllImport("viora_core", EntryPoint = "viora_media_range_status_v1", ExactSpelling = true,
            CallingConvention = CallingConvention.Cdecl)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
        private static extern int MediaRangeStatus(int status, long wantFirst, long wantLast, long expectedTotal,
            long gotFirst, long gotLast, long gotTotal, long contentLength, int strongMatch, long received, int cleanEof);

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

        // Debug, one explicitly requested chunk. No stream, retry, fallback or temporary file.
        internal async Task<byte[]> ReadMediaRangeAsync(Account account, PlaybackReceipt receipt, long first, long last,
            CancellationToken cancel = default)
        {
            Task<byte[]> pending;
            lock (_gate)
            {
                RequirePlayback(account, receipt);
                cancel.ThrowIfCancellationRequested();
                if (first < 0 || last < first || last >= FixtureMediaSize || last - first >= MaxChunkBytes)
                    throw new Failure(Reason.InvalidEndpoint);
                if (_rangeInFlight) throw new Failure(Reason.Busy);
                var target = DirectMediaTarget(receipt);
                _rangeInFlight = true;
                pending = ReceiveRangeAsync(target, first, last, _token!, cancel);
            }
            try
            {
                byte[] bytes = await ReadAccountReply(pending, account, receipt);
                lock (_gate)
                {
                    RequirePlayback(account, receipt);
                    cancel.ThrowIfCancellationRequested();
                    return bytes;
                }
            }
            finally
            {
                lock (_gate) _rangeInFlight = false;
            }
        }

        // Recheck authorization while the decoder-facing buffer is published, not
        // only when its last network read finished.
        internal void PublishMediaBytes(Account account, PlaybackReceipt receipt, CancellationToken cancel, Action publish)
        {
            lock (_gate)
            {
                RequirePlayback(account, receipt);
                cancel.ThrowIfCancellationRequested();
                publish();
            }
        }

        private async Task<byte[]> ReceiveRangeAsync(Uri target, long first, long last, string token, CancellationToken cancel)
        {
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancel);
            budget.CancelAfter(TimeSpan.FromSeconds(5));
            using var request = NewRequest(HttpMethod.Get, target, token);
            request.Version = HttpVersion.Version11;
            request.VersionPolicy = HttpVersionPolicy.RequestVersionExact;
            request.Headers.Range = new RangeHeaderValue(first, last);
            request.Headers.IfRange = new RangeConditionHeaderValue(new EntityTagHeaderValue(FixtureMediaETag));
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
                int strongMatch = Single(reply.Headers, "ETag") == FixtureMediaETag ? 1 : 0;
                int Verdict(long received, int eof) => MediaRangeStatus(status, first, last, FixtureMediaSize,
                    gotFirst, gotLast, gotTotal, length, strongMatch, received, eof);
                if (Verdict(-1, 0) != 1) throw new Failure(Reason.InvalidResponse);

                using var body = await reply.Content.ReadAsStreamAsync(budget.Token);
                int count = (int)(last - first + 1);
                var bytes = new byte[count];
                int read = await body.ReadAtLeastAsync(bytes, count, false, budget.Token);
                // Check EOF of the response entity, not the raw TLS socket. No framing fallback
                // or reused socket can expose bytes beyond its verified Content-Length.
                bool eof = read == count && await body.ReadAsync(new byte[1], budget.Token) == 0;
                budget.Token.ThrowIfCancellationRequested();
                if (Verdict(read, eof ? 1 : 0) != 2) throw new Failure(Reason.InvalidResponse);
                return bytes;
            }
            catch (OperationCanceledException)
            {
                cancel.ThrowIfCancellationRequested();
                lock (_gate) throw new Failure(_closed ? Reason.Stale : Reason.TimedOut);
            }
            catch (HttpRequestException ex) when (ex.HttpRequestError == HttpRequestError.SecureConnectionError)
            { throw new Failure(Reason.Untrusted); }
            catch (HttpRequestException ex) when (ex.HttpRequestError == HttpRequestError.InvalidResponse)
            { throw new Failure(Reason.InvalidResponse); }
            catch (HttpRequestException) { throw new Failure(Reason.Unavailable); }
            catch (IOException) { throw new Failure(Reason.InvalidResponse); }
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
