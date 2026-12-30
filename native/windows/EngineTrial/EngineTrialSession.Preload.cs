// 播放预加载 (lib/player/preload.dart): the beginning, the index at the end and the place to go on at
// are read and thrown away before a title is started, so the server's disk is awake, its proxies have
// the file and cloud links are made. No WinUI here.
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading;
using System.Threading.Tasks;
using uniffi.viora_engine;

namespace Viora.WinUI.EngineTrial;

internal sealed partial class EngineTrialSession
{
    private const long LeastWarm = 256 * 1024, WarmResumeMs = 30_000;
    private static readonly TimeSpan WarmAgain = TimeSpan.FromMinutes(5), WarmTimeout = TimeSpan.FromSeconds(60);
    private static readonly HttpClient WarmHttp = new(new SocketsHttpHandler
    {
        ConnectTimeout = TimeSpan.FromSeconds(10),
        MaxResponseDrainSize = 0, // Never read more of a 200 reply just to reuse its connection.
    }) { Timeout = Timeout.InfiniteTimeSpan };
    private readonly ConcurrentDictionary<string, DateTime> _warmed = new();

    // Only the next episode can consume this response. In particular, a
    // retry of the current file must always ask for new playback information.
    private sealed record NextInfo(ServerAccount Owner, string Item, long At, Task<PlaybackInfo> Request);
    private NextInfo? _nextInfo;

    private Task<PlaybackInfo>? NextRequest(ServerAccount account, string item, long needMs = 0)
    {
        if (_nextInfo is not { } info || !ReferenceEquals(account, info.Owner) || info.Item != item) return null;
        if (!info.Request.IsCompleted) return info.Request;
        return info.Request.IsCompletedSuccessfully && info.Request.Result.Sources.Length > 0 &&
            Environment.TickCount64 - info.At < 180_000 - needMs ? info.Request : null;
    }

    public async Task<PlayerSource[]> NextSources(string server, MediaItem episode, long needMs)
    {
        if (!Options.Preload || AccountOf(server) is not { } account) return [];
        if (await LocalCopy(server, episode.Id, null) is not null) return [];
        var request = NextRequest(account, episode.Id, needMs);
        if (request is null)
        {
            request = account.PlaybackInfo(episode.Id, true);
            _nextInfo = new NextInfo(account, episode.Id, Environment.TickCount64, request);
        }
        var info = await request;
        if (!ReferenceEquals(account, AccountOf(server))) return [];
        return info.Sources.Select(s => new PlayerSource(server, ServerName(server), KindOf(server), episode, s)).ToArray();
    }

    /// <summary>Reads a little of <paramref name="o"/>, at most once in five minutes. Fails silently: playing then just starts as usual.</summary>
    public async Task Preload(PlayerSource o, long atMs, CancellationToken cancel = default)
    {
        if (cancel.IsCancellationRequested) return;
        var options = Options;
        if (!options.Preload || AccountOf(o.ServerId) is not { } account) return;
        if (await LocalCopy(o.ServerId, o.Item.Id, o.Source.Id) is not null || cancel.IsCancellationRequested) return;
        var key = o.VersionKey;
        var now = DateTime.UtcNow;
        foreach (var pair in _warmed)
            if (now - pair.Value >= WarmAgain) _warmed.TryRemove(pair);
        if (!_warmed.TryAdd(key, now)) return;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        stop.CancelAfter(WarmTimeout);
        try
        {
            var stream = await account.StreamRequest(o.Source, null).WaitAsync(stop.Token);
            stop.Token.ThrowIfCancellationRequested();
            if (!ReferenceEquals(account, AccountOf(o.ServerId))) throw new OperationCanceledException();
            var request = ForPlayback(o.ServerId, stream);
            var spots = WarmSpots((long)options.WarmMb << 20, o.Source.Size, o.Source.RuntimeMs, atMs);
            await ReadWarmSpots(request, spots, o.Source.Size, stop.Token).ConfigureAwait(false);
        }
        catch (Exception e) when (e is EngineException or HttpRequestException or IOException or OperationCanceledException or InvalidOperationException or FormatException)
        {
            _warmed.TryRemove(new KeyValuePair<string, DateTime>(key, now));
            if (!cancel.IsCancellationRequested)
                AppLog.Write($"operation=preload outcome=failed errorCode={e.GetType().Name}");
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

    private static async Task ReadWarmSpots(PlaybackRequest request, List<(long From, long Count)> spots, long? size, CancellationToken stop)
    {
        var buffer = new byte[64 * 1024];
        // Read the head first. A server ignoring Range would otherwise stream the beginning
        // three times. One request at a time also leaves bandwidth for the playing title.
        foreach (var (from, count) in spots)
        {
            stop.ThrowIfCancellationRequested();
            using var message = new HttpRequestMessage(HttpMethod.Get, request.Url);
            foreach (var h in request.Headers) message.Headers.TryAddWithoutValidation(h.Name, h.Value);
            var end = from + count - 1;
            message.Headers.Range = new RangeHeaderValue(from, end);
            using var answer = await WarmHttp.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, stop).ConfigureAwait(false);
            answer.EnsureSuccessStatusCode();
            var headers = answer.Content.Headers;
            var headOnly = answer.StatusCode == HttpStatusCode.OK && from == 0;
            var left = headOnly ? Math.Min(headers.ContentLength ?? count, count) : PartialLength(answer, from, count, size);
            if (left == 0 || headOnly && size is > 0 && left < count) throw new EndOfStreamException();

            await using var body = await answer.Content.ReadAsStreamAsync(stop).ConfigureAwait(false);
            while (left > 0)
            {
                var got = await body.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, left)), stop).ConfigureAwait(false);
                if (got == 0)
                {
                    if (headOnly && (size is null or <= 0) && headers.ContentLength is null && left < count) break;
                    throw new EndOfStreamException();
                }
                left -= got;
            }
            if (headOnly)
            {
                if (spots.Count > 1) AppLog.Write("operation=preload outcome=headOnly reason=rangeIgnored");
                return;
            }
        }
    }
}
