using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using uniffi.viora_engine;

namespace Viora.WinUI.EngineTrial;

internal enum PreloadResult { Warmed, Busy, Local, Disabled, Failed, Cancelled, Metadata }

// Per viewing. A failed attempt is never a warm hit. Avoid a request on
// every player tick when an episode has disappeared or a server is down.
internal sealed class EpisodeWarmup
{
    private int _failures;
    private long _retryAt;
    public bool Warmed { get; private set; }
    public bool Local { get; private set; }
    public bool Due(long now) => !Local && !Warmed && _failures < 3 && now >= _retryAt;

    public void Finish(PreloadResult result, long now)
    {
        switch (result)
        {
            case PreloadResult.Warmed: Warmed = true; break;
            case PreloadResult.Local: Local = true; break;
            case PreloadResult.Failed: _retryAt = now + (++_failures == 1 ? 5_000 : 15_000); break;
            case PreloadResult.Busy:
            case PreloadResult.Cancelled: _retryAt = now + 5_000; break;
        }
    }
}

// This is valid only for the exact PlaybackInfo request which prepared it.
internal sealed record PreparedHead(string Source, PlaybackRequest Request, StreamPrefix Data, long At)
{
    public StreamPrefix? Match(TrialPlayback playback, long now)
    {
        if (playback.Source.Id != Source || playback.Source.Size != Data.Size || playback.Url != Request.Url ||
            Request.Headers.Length != playback.Headers.Count ||
            Request.Headers.Any(h => !playback.Headers.TryGetValue(h.Name, out var value) || value != h.Value)) return null;
        return Data with { FreshMs = (uint)Math.Max(0, Data.FreshMs - (now - At)) };
    }
}

internal sealed partial class EngineTrialSession
{
    private const long LeastWarm = 256 * 1024, WarmResumeMs = 30_000;
    private static readonly TimeSpan WarmAgain = TimeSpan.FromMinutes(5), WarmTimeout = TimeSpan.FromSeconds(60);
    private static readonly HttpClient WarmHttp = new(new SocketsHttpHandler
    {
        ConnectTimeout = TimeSpan.FromSeconds(10),
        MaxResponseDrainSize = 0, // Never read more of a 200 reply just to reuse its connection.
    }) { Timeout = Timeout.InfiniteTimeSpan };
    // A pending read must not be mistaken for a successful one by a second caller.
    private readonly ConditionalWeakTable<ServerAccount, ConcurrentDictionary<string, long>> _warmed = new();

    private readonly PlaybackInfoCache _playbackInfo = new(
        static () => Environment.TickCount64, static (owner, item) => owner.PlaybackInfo(item, true));

    // Ordered by request time, not completion or last use. Lookups and takes
    // also prune failed requests, including those that finished since the last lookup.
    internal sealed class PlaybackInfoCache(Func<long> clock, Func<ServerAccount, string, Task<PlaybackInfo>> fetch)
    {
        private const long LifetimeMs = 180_000;
        private sealed record Entry(ServerAccount Owner, string Item, long At, Task<PlaybackInfo> Request)
        {
            public bool Next { get; set; }
            public PreparedHead? Head { get; set; }
        }
        private readonly List<Entry> _entries = [];

        private Entry? Find(ServerAccount owner, string item, long now)
        {
            _entries.RemoveAll(e => now - e.At >= LifetimeMs || e.Request.IsCompleted &&
                (!e.Request.IsCompletedSuccessfully || e.Request.Result.Sources.Length == 0));
            return _entries.Find(e => ReferenceEquals(e.Owner, owner) && e.Item == item);
        }

        // NextSources needs enough lifetime left to reach the episode boundary.
        public Task<PlaybackInfo> Request(ServerAccount owner, string item, long? needMs = null)
        {
            lock (_entries)
            {
                var now = clock();
                var entry = Find(owner, item, now);
                // Join an outstanding request even if the episode check now asks for more headroom.
                if (entry is null || entry.Request.IsCompleted && now - entry.At >= LifetimeMs - (needMs ?? 0))
                {
                    if (entry is not null) _entries.Remove(entry);
                    if (_entries.Count >= 64) _entries.RemoveAt(0);
                    entry = new Entry(owner, item, now, fetch(owner, item));
                    _entries.Add(entry);
                }
                if (needMs.HasValue) entry.Next = true;
                return entry.Request;
            }
        }

        // Keep at most one small prefix. A late completion cannot resurrect
        // expired, cleared, replaced or already-consumed playback information.
        public bool Attach(ServerAccount owner, string item, PlaybackInfo info, PreparedHead head)
        {
            lock (_entries)
            {
                var entry = Find(owner, item, clock());
                if (entry is not { Next: true, Request.IsCompletedSuccessfully: true } ||
                    !ReferenceEquals(entry.Request.Result, info)) return false;
                foreach (var other in _entries) other.Head = null;
                entry.Head = head;
                return true;
            }
        }

        // Consume even a pending lookup once: a retry of the current file
        // must always ask for new playback information.
        public Task<PlaybackInfo>? Take(ServerAccount owner, string item, bool nextEpisode = false) =>
            Take(owner, item, nextEpisode, out _);

        public Task<PlaybackInfo>? Take(ServerAccount owner, string item, bool nextEpisode, out PreparedHead? head)
        {
            lock (_entries)
            {
                var entry = Find(owner, item, clock());
                head = nextEpisode ? entry?.Head : null;
                if (entry is not null) _entries.Remove(entry);
                if (nextEpisode) _entries.RemoveAll(e => e.Next);
                return entry?.Request;
            }
        }

        public void Clear(ServerAccount? owner = null)
        {
            lock (_entries) _entries.RemoveAll(e => owner is null || ReferenceEquals(owner, e.Owner));
        }
    }

    public async Task<PreloadResult> NextSources(string server, MediaItem episode, long needMs, bool warm = false, CancellationToken cancel = default, MediaSource? previous = null)
    {
        if (!Options.Preload || AccountOf(server) is not { } account) return PreloadResult.Disabled;
        if (await LocalCopy(server, episode.Id, null) is not null) return PreloadResult.Local;
        if (cancel.IsCancellationRequested || !ReferenceEquals(account, AccountOf(server))) return PreloadResult.Cancelled;
        var info = await _playbackInfo.Request(account, episode.Id, needMs).WaitAsync(cancel);
        if (cancel.IsCancellationRequested || !ReferenceEquals(account, AccountOf(server))) return PreloadResult.Cancelled;
        if (info.Sources.Length == 0)
        {
            AppLog.Write("operation=preload stage=info outcome=failed reason=noSources");
            return PreloadResult.Failed;
        }
        if (!warm) return PreloadResult.Metadata;
        var name = ServerName(server);
        var kind = KindOf(server);
        var sources = info.Sources.Select(s => new PlayerSource(server, name, kind, episode, s)).ToArray();
        var selected = SelectSource(info, PlayerRules.EpisodeSourceId(previous, sources, Options.Order));
        var first = sources.First(s => ReferenceEquals(s.Source, selected));
        return await Preload(first, ResumeAt(sources, first), cancel, info);
    }

    /// <summary>Warm the upstream once. Only the predicted next episode may keep a verified file prefix.</summary>
    public async Task<PreloadResult> Preload(PlayerSource o, long atMs, CancellationToken cancel = default, PlaybackInfo? next = null)
    {
        if (cancel.IsCancellationRequested) return PreloadResult.Cancelled;
        var options = Options;
        if (!options.Preload || AccountOf(o.ServerId) is not { } account) return PreloadResult.Disabled;
        if (await LocalCopy(o.ServerId, o.Item.Id, o.Source.Id) is not null) return PreloadResult.Local;
        if (cancel.IsCancellationRequested || !ReferenceEquals(account, AccountOf(o.ServerId))) return PreloadResult.Cancelled;
        var warmed = _warmed.GetOrCreateValue(account);
        var key = o.VersionKey;
        var now = Environment.TickCount64;
        foreach (var pair in warmed)
            if (pair.Value != long.MaxValue && now - pair.Value >= WarmAgain.TotalMilliseconds) warmed.TryRemove(pair);
        if (!warmed.TryAdd(key, long.MaxValue))
            return warmed.TryGetValue(key, out var at) && at != long.MaxValue ? PreloadResult.Warmed : PreloadResult.Busy;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        stop.CancelAfter(WarmTimeout);
        try
        {
            var stream = await account.StreamRequest(o.Source, next?.PlaySessionId).WaitAsync(stop.Token);
            stop.Token.ThrowIfCancellationRequested();
            if (!ReferenceEquals(account, AccountOf(o.ServerId))) return PreloadResult.Cancelled;
            var request = ForPlayback(o.ServerId, stream);
            var spots = WarmSpots((long)options.WarmMb << 20, o.Source.Size, o.Source.RuntimeMs, atMs);
            var head = await ReadWarmSpots(WarmHttp, request, spots, o.Source.Size, stop.Token, next is not null);
            stop.Token.ThrowIfCancellationRequested();
            if (!ReferenceEquals(account, AccountOf(o.ServerId)) || !Options.Preload) return PreloadResult.Cancelled;
            var attached = next is not null && head is not null &&
                _playbackInfo.Attach(account, o.Item.Id, next, new(o.Source.Id, request, head, now));
            warmed[key] = Environment.TickCount64;
            AppLog.Write($"operation=preload stage=read outcome=warmed elapsedMs={Environment.TickCount64 - now} prefixBytes={(attached ? head!.Bytes.Length : 0)}");
            return PreloadResult.Warmed;
        }
        catch (Exception e) when (e is EngineException or HttpRequestException or IOException or OperationCanceledException or InvalidOperationException or FormatException)
        {
            if (cancel.IsCancellationRequested) return PreloadResult.Cancelled;
            AppLog.Write($"operation=preload stage=read outcome=failed elapsedMs={Environment.TickCount64 - now} errorCode={e.GetType().Name}");
            return PreloadResult.Failed;
        }
        finally
        {
            warmed.TryRemove(new KeyValuePair<string, long>(key, long.MaxValue));
        }
    }

    /// <summary>40% for the beginning, 40% for the place to go on at (the beginning's too without one), 20% for the end.</summary>
    internal static List<(long From, long Count)> WarmSpots(long bytes, long? size, long? lengthMs, long atMs)
    {
        long part = Math.Max(bytes * 4 / 10, LeastWarm), tail = Math.Max(bytes * 2 / 10, LeastWarm);
        var resume = atMs > WarmResumeMs && lengthMs is > 0 && atMs < lengthMs;
        var head = resume ? part : part * 2;
        List<(long, long)> spots = [(0, size is > 0 ? Math.Min(size.Value, head) : head)];
        if (size is not { } whole || whole <= head * 4) return spots;
        spots.Add((whole - tail, tail));
        if (resume) spots.Add((Math.Min((long)((Int128)whole * atMs / lengthMs!.Value), whole - part), part));
        return spots;
    }

    private static long PartialLength(HttpResponseMessage response, long from, long count, long? size)
    {
        var headers = response.Content.Headers;
        if (response.StatusCode != HttpStatusCode.PartialContent ||
            !headers.NonValidated.TryGetValues("Content-Range", out var raw) || raw.Count != 1 ||
            headers.ContentRange is not { } range || !range.Unit.Equals("bytes", StringComparison.OrdinalIgnoreCase) ||
            range.From != from || size is > 0 && range.Length is long total && total != size)
            throw new HttpRequestException("Invalid preload range");
        // An unknown-size clip may end before the requested last byte.
        var expected = range.Length is long whole ? Math.Min(count, whole - from) : count;
        if (expected <= 0 || range.To != from + expected - 1 || headers.ContentLength is long bytes && bytes != expected)
            throw new HttpRequestException("Invalid preload length");
        return expected;
    }

    internal static async Task<StreamPrefix?> ReadWarmSpots(HttpClient http, PlaybackRequest request, List<(long From, long Count)> spots, long? size, CancellationToken stop, bool keepHead = false)
    {
        StreamPrefix? head = null;
        // A server ignoring Range would otherwise stream the beginning three times.
        if (!await Read(spots[0]).ConfigureAwait(false))
        {
            if (spots.Count > 1) AppLog.Write("operation=preload outcome=headOnly reason=rangeIgnored");
            return null;
        }
        if (spots.Count > 1) await Task.WhenAll(spots.Skip(1).Select(Read)).ConfigureAwait(false);

        return head;

        async Task<bool> Read((long From, long Count) spot)
        {
            stop.ThrowIfCancellationRequested();
            var (from, count) = spot;
            using var message = new HttpRequestMessage(HttpMethod.Get, request.Url);
            var requestedUri = message.RequestUri;
            foreach (var h in request.Headers) message.Headers.TryAddWithoutValidation(h.Name, h.Value);
            var end = from + count - 1;
            message.Headers.Range = new RangeHeaderValue(from, end);
            using var answer = await http.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, stop).ConfigureAwait(false);
            answer.EnsureSuccessStatusCode();
            var headers = answer.Content.Headers;
            var headOnly = answer.StatusCode == HttpStatusCode.OK && from == 0;
            var left = headOnly ? Math.Min(headers.ContentLength ?? count, count) : PartialLength(answer, from, count, size);
            if (left == 0 || headOnly && size is > 0 && left < count) throw new EndOfStreamException();

            if (keepHead && from == 0 && !headOnly && size is > 0 && headers.ContentRange?.Length == size &&
                answer.RequestMessage?.RequestUri == requestedUri && headers.ContentEncoding.Count == 0 &&
                headers.ContentType?.MediaType is { } type && type.StartsWith("video/", StringComparison.OrdinalIgnoreCase) &&
                answer.Headers.ETag is { IsWeak: false, Tag.Length: > 2 } tag && answer.Headers.CacheControl?.NoStore != true)
            {
                // Only explicit freshness allows the relay to answer a small probe without revalidating.
                double fresh = 0;
                if (answer.Headers.CacheControl is { NoCache: false, MaxAge: { } age } && answer.Headers.Date is { } date)
                    fresh = age.TotalMilliseconds - Math.Max((DateTimeOffset.UtcNow - date).TotalMilliseconds, answer.Headers.Age?.TotalMilliseconds ?? 0);
                var cap = Math.Min(left, 1 << 20);
                if (cap < size) head = new(new byte[cap], size.Value, tag.Tag, type, (uint)Math.Clamp(fresh, 0, int.MaxValue));
            }
            await using var body = await answer.Content.ReadAsStreamAsync(stop).ConfigureAwait(false);
            var buffer = new byte[64 * 1024];
            var offset = 0;
            while (left > 0)
            {
                var got = await body.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, left)), stop).ConfigureAwait(false);
                if (got == 0)
                {
                    if (headOnly && (size is null or <= 0) && headers.ContentLength is null && left < count) break;
                    throw new EndOfStreamException();
                }
                if (from == 0 && head is not null && offset < head.Bytes.Length)
                {
                    var take = Math.Min(got, head.Bytes.Length - offset);
                    buffer.AsSpan(0, take).CopyTo(head.Bytes.AsSpan(offset));
                    offset += take;
                }
                left -= got;
            }
            return !headOnly;
        }
    }
}
