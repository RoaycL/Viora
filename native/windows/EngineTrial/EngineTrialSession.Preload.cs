// 播放预加载 (lib/player/preload.dart): the beginning, the index at the end and the place to go on at
// are read and thrown away before a title is started, so the server's disk is awake, its proxies have
// the file and cloud links are made. No WinUI here.
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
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
    private static readonly HttpClient WarmHttp = new(new SocketsHttpHandler { ConnectTimeout = TimeSpan.FromSeconds(10) }) { Timeout = Timeout.InfiniteTimeSpan };
    private readonly ConcurrentDictionary<string, DateTime> _warmed = new();

    /// <summary>Reads a little of <paramref name="o"/>, at most once in five minutes. Fails silently: playing then just starts as usual.</summary>
    public async Task Preload(PlayerSource o, long atMs, CancellationToken cancel = default)
    {
        var options = Options;
        if (!options.Preload || AccountOf(o.ServerId) is not { } account) return;
        var key = $"{o.ServerId}/{o.Item.Id}/{o.Source.Id}";
        var now = DateTime.UtcNow;
        if (_warmed.TryGetValue(key, out var last) && now - last < WarmAgain) return;
        _warmed[key] = now;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        stop.CancelAfter(WarmTimeout);
        try
        {
            var request = ForPlayback(o.ServerId, await account.StreamRequest(o.Source, null));
            await Task.WhenAll(WarmSpots((long)options.WarmMb << 20, o.Source.Size, o.Source.RuntimeMs, atMs).Select(s => Read(request, s.From, s.Count, stop.Token)));
        }
        catch (Exception e) when (e is EngineException or HttpRequestException or IOException or OperationCanceledException or InvalidOperationException or FormatException)
        {
            _warmed.TryRemove(key, out _);
            AppLog.Write($"preload: {e.GetType().Name}");
        }
    }

    /// <summary>40% for the beginning, 40% for the place to go on at (the beginning's too without one), 20% for the end.</summary>
    internal static List<(long From, long Count)> WarmSpots(long bytes, long? size, long? lengthMs, long atMs)
    {
        long part = Math.Max(bytes * 4 / 10, LeastWarm), tail = Math.Max(bytes * 2 / 10, LeastWarm);
        var resume = atMs > WarmResumeMs && lengthMs is > 0;
        var head = resume ? part : part * 2;
        List<(long, long)> spots = [(0, head)];
        if (size is not { } whole || whole <= head * 4) return spots;
        spots.Add((whole - tail, tail));
        if (resume) spots.Add((Math.Clamp((long)(whole * ((double)atMs / lengthMs!.Value)), 0, whole - part), part));
        return spots;
    }

    private static async Task Read(PlaybackRequest request, long from, long count, CancellationToken stop)
    {
        using var message = new HttpRequestMessage(HttpMethod.Get, request.Url);
        foreach (var h in request.Headers) message.Headers.TryAddWithoutValidation(h.Name, h.Value);
        message.Headers.Range = new RangeHeaderValue(from, from + count - 1);
        using var answer = await WarmHttp.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, stop);
        answer.EnsureSuccessStatusCode();
        // A server that ignores ranges sends the whole film: only as much as was asked for is taken.
        await using var body = await answer.Content.ReadAsStreamAsync(stop);
        var buffer = new byte[64 * 1024];
        for (var left = count; left > 0;)
        {
            var got = await body.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, left)), stop);
            if (got == 0) break;
            left -= got;
        }
    }
}
