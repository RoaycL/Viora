using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Viora.WinUI;

sealed class ProviderLoopbackFixture : IDisposable
{
    private const string Valid = """
        {"PlaySessionId":"visit","MediaSources":[{"Id":"first"},{"Id":"second","RunTimeTicks":1200030000}]}
        """;
    private readonly HttpListener _http = new();
    private readonly Task _listen;
    private readonly ConcurrentBag<Task> _active = new();
    private long _positionTicks;
    private int _redirects;
    private int _stopping;
    private readonly byte[] _clip;
    public Uri BaseUri { get; }
    private readonly ConcurrentDictionary<(string Scenario, string User, string Item), long> _fixturePositions = new();
    private readonly ConcurrentDictionary<(string Scenario, string Session), byte> _stoppedSessions = new();
    public ConcurrentQueue<string> TvSteps { get; } = new();
    public ConcurrentQueue<string> FixtureStopAttempts { get; } = new();
    public ConcurrentQueue<(string Scenario, string Offset)> WideCatalogAttempts { get; } = new();
    private int _wideSecondPageFailures;
    public ConcurrentQueue<long> Stops { get; } = new();
    public int Redirects => Volatile.Read(ref _redirects);
    public TaskCompletionSource CatalogPauseEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource HeaderEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource StreamEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource ReleaseStream { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource BodyEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private readonly long _expectedStopTicks;

    private readonly bool _withholdJellyfinStopAck;
    private readonly string? _previewResume;
    public ConcurrentQueue<(int Status, string Json)> ResumeFeedReplies { get; } = new();
    public ConcurrentQueue<(int Status, string Json)> PlayedFeedReplies { get; } = new();
    public ConcurrentQueue<(int Status, string Json, bool Delay)> FavoriteReplies { get; } = new();
    public ConcurrentQueue<int> FavoriteOffsets { get; } = new();
    public TaskCompletionSource FavoriteEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource ReleaseFavorite { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _playedFeedReads;
    private int _loginCount;
    private int _requests;
    public int Requests => Volatile.Read(ref _requests);
    public bool SearchSmoke { get; init; }
    public int PlayedFeedReads => Volatile.Read(ref _playedFeedReads);
    public int LoginCount => Volatile.Read(ref _loginCount);
    public volatile bool ReturnForeignUser = false;
    public volatile bool HideCatalogMovie = false;
    private int _resumeFeedReads;
    private int _playbackInfoReads;
    public int ResumeFeedReads => Volatile.Read(ref _resumeFeedReads);
    public int PlaybackInfoReads => Volatile.Read(ref _playbackInfoReads);
    private int _progressReads;
    public int ProgressReads => Volatile.Read(ref _progressReads);
    public TaskCompletionSource ProgressEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource ReleaseProgress { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public ProviderLoopbackFixture(byte[] clip, long expectedStopTicks = 700_010_000L,
        bool withholdJellyfinStopAck = true, string? previewResume = null, bool tvHandoff = false)
    {
        if (clip.Length <= 1055) throw new ArgumentException("Fixture clip is too short.", nameof(clip));
        _clip = clip;
        _expectedStopTicks = expectedStopTicks;
        _withholdJellyfinStopAck = withholdJellyfinStopAck;
        _previewResume = previewResume;
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        BaseUri = new($"http://127.0.0.1:{((IPEndPoint)probe.LocalEndpoint).Port}/fixture/");
        probe.Stop();
        _http.Prefixes.Add(BaseUri.AbsoluteUri);
        if (tvHandoff)
        {
            _fixturePositions[("valid-emby", "fixture-user-id", "a")] = 0;
            foreach (var prefix in new[] { "/Items/", "/Users/", "/Sessions/" })
                _http.Prefixes.Add(new Uri(BaseUri, prefix).AbsoluteUri);
        }
        _http.Start();
        _listen = ListenAsync();
    }

    private async Task ListenAsync()
    {
        try { while (_http.IsListening) _active.Add(ServeAsync(await _http.GetContextAsync())); }
        catch (HttpListenerException) when (Volatile.Read(ref _stopping) != 0) { }
        catch (ObjectDisposedException) when (Volatile.Read(ref _stopping) != 0) { }
    }

    private bool IsExpectedStopPosition(string session, long ticks) => _previewResume switch
    {
        null when session != "visit" => ticks is >= 0 and <= 1_200_030_000L,
        "saved" or "zero" => ticks is >= 1_500_000 and <= 1_900_000,
        "unavailable" or "out-of-range" => false,
        _ => ticks == _expectedStopTicks,
    };

    private static bool IsEmbyLoginScenario(string scenario) =>
        scenario is "valid-emby" or "items-wide-emby" or "items-wide-wrong-start-emby";

    internal static string WideCatalogTitle(int index) => $"第 {index:D3} 集 · 雪国の記憶 🎬 — São João";

    private async Task ServeWideCatalogAsync(HttpListenerResponse reply, string scenario, string offset)
    {
        const int byteLimit = 256 * 1024;
        WideCatalogAttempts.Enqueue((scenario, offset));
        if (offset is not ("0" or "100"))
        {
            reply.StatusCode = 400;
            return;
        }
        if (offset == "100" && scenario == "items-wide-retry" && Interlocked.Increment(ref _wideSecondPageFailures) == 1)
        {
            reply.StatusCode = 503;
            return;
        }

        int start = offset == "0" ? 0 : 100;
        int count = start == 100 ? 2 : scenario == "items-wide-too-many" ? 101 : 100;
        string overview = string.Concat(Enumerable.Repeat(
            "山海之间的旅人发现一封未寄出的信。雪国の村では、失われた記憶を辿る旅が始まる。", 7));
        byte[] body = JsonSerializer.SerializeToUtf8Bytes(new
        {
            TotalRecordCount = 102,
            StartIndex = scenario == "items-wide-wrong-start-emby" ? 0 : start,
            UserId = start == 100 && scenario == "items-wide-foreign" ? "fixture-other-id" : "fixture-user-id",
            Items = Enumerable.Range(start, count).Select(index => new
            {
                Id = $"media-{index:D3}",
                Name = WideCatalogTitle(index),
                Type = index % 3 == 0 ? "Series" : "Movie",
                UserId = index == 101 && scenario == "items-wide-foreign-row" ? "fixture-other-id" : "fixture-user-id",
                Overview = overview,
                ProductionYear = 2000 + index % 24,
                Genres = new[] { "剧情", "冒険" },
                UserData = new
                {
                    UserId = index == 101 && scenario == "items-wide-foreign-data" ? "fixture-other-id" : "fixture-user-id",
                    Played = false, PlaybackPositionTicks = 0,
                },
            }),
        }, new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });

        if (start == 0 && (body.Length <= 32 * 1024 || body.Length > byteLimit))
            throw new InvalidOperationException("The fixture should require the Items limit, not the ordinary metadata limit.");

        if (start == 100 && scenario == "items-wide-bad-utf8")
        {
            // The host projects only selected fields. A malformed overview must not slip through.
            var marker = "\"Overview\":\""u8;
            int index = body.AsSpan().IndexOf(marker);
            if (index < 0) throw new InvalidOperationException("Missing fixture Overview.");
            body[index + marker.Length] = 0xff;
        }

        if (start == 100 && scenario.Contains("-limit", StringComparison.Ordinal))
        {
            // A valid JSON prefix followed by whitespace: accepting a truncated prefix would be a false success.
            int length = body.Length;
            Array.Resize(ref body, byteLimit + (scenario.Contains("-over-", StringComparison.Ordinal) ? 1 : 0));
            body.AsSpan(length).Fill((byte)' ');
        }

        reply.ContentType = "application/json";
        if (scenario.EndsWith("-chunked", StringComparison.Ordinal)) reply.SendChunked = true;
        else reply.ContentLength64 = body.Length;
        await reply.OutputStream.WriteAsync(body);
    }

    private static bool TryFixtureLogin(string body, out string login)
    {
        login = body switch
        {
            """{"Username":"fixture-user","Pw":"fixture-password"}""" => "fixture-user",
            """{"Username":"fixture-returning","Pw":"fixture-password"}""" => "fixture-returning",
            """{"Username":"fixture-other","Pw":"fixture-password"}""" => "fixture-other",
            _ => "",
        };
        return login.Length > 0;
    }

    // Deduplicate the play session, not the movie: a new session may rewind it.
    private bool CommitStop(string scenario, string user, string session, long ticks)
    {
        if (!_stoppedSessions.TryAdd((scenario, session), 0)) return false;
        _fixturePositions[(scenario, user, "a")] = ticks;
        return true;
    }

    // Only the handoff fixture registers these unprefixed TV routes. Keep Windows
    // request validation separate, but use the exact same account and stop store.
    private async Task ServeTvAsync(HttpListenerRequest request, HttpListenerResponse reply)
    {
        const string scenario = "valid-emby", user = "fixture-user-id", session = "visit-tv";
        if (request.Headers["X-Emby-Token"] != "fixture-tv-token" ||
            request.Headers["Authorization"] != null || request.Headers["X-Emby-Authorization"] != null)
        {
            reply.StatusCode = 401;
            return;
        }

        string json;
        switch (request.HttpMethod, request.RawUrl)
        {
            case ("POST", "/Items/a/PlaybackInfo?UserId=fixture-user-id") when !request.HasEntityBody:
                TvSteps.Enqueue("info");
                json = Valid.Replace("visit", session, StringComparison.Ordinal);
                break;
            case ("GET", "/Users/fixture-user-id/Items/a") when !request.HasEntityBody:
                long position = _fixturePositions[(scenario, user, "a")];
                TvSteps.Enqueue($"read:{position}");
                json = JsonSerializer.Serialize(new { Id = "a", UserData = new { PlaybackPositionTicks = position } });
                break;
            case ("GET", "/Users/fixture-other-id/Items/a") when !request.HasEntityBody:
                TvSteps.Enqueue("refused");
                reply.StatusCode = 403;
                return;
            case ("POST", "/Sessions/Playing/Stopped"):
                FixtureStopAttempts.Enqueue(scenario);
                if (request.ContentLength64 is <= 0 or > 1024 || request.ContentType != "application/json")
                {
                    reply.StatusCode = 400;
                    return;
                }
                using (var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(3)))
                try
                {
                    using var report = await JsonDocument.ParseAsync(request.InputStream, cancellationToken: deadline.Token);
                    var fields = report.RootElement;
                    if (fields.ValueKind != JsonValueKind.Object || fields.EnumerateObject().Count() != 4 ||
                        !fields.TryGetProperty("ItemId", out var item) || !item.ValueEquals("a") ||
                        !fields.TryGetProperty("MediaSourceId", out var version) || !version.ValueEquals("second") ||
                        !fields.TryGetProperty("PlaySessionId", out var play) || !play.ValueEquals(session) ||
                        !fields.TryGetProperty("PositionTicks", out var value) || value.ValueKind != JsonValueKind.Number ||
                        !value.TryGetInt64(out long ticks) || ticks is <= 0 or >= 5_000_000)
                    {
                        reply.StatusCode = 400;
                        return;
                    }
                    TvSteps.Enqueue($"stop:{ticks}");
                    reply.StatusCode = CommitStop(scenario, user, session, ticks) ? 204 : 409;
                }
                catch (JsonException) { reply.StatusCode = 400; }
                catch (InvalidOperationException) { reply.StatusCode = 400; }
                catch (OperationCanceledException) { reply.StatusCode = 408; }
                return;
            default:
                reply.StatusCode = 404;
                return;
        }
        var bytes = Encoding.UTF8.GetBytes(json);
        reply.ContentType = "application/json";
        reply.ContentLength64 = bytes.Length;
        await reply.OutputStream.WriteAsync(bytes);
    }

    private async Task ServeAsync(HttpListenerContext context)
    {
        Interlocked.Increment(ref _requests);
        var reply = context.Response;
        // Keep protocol cases independent: a deliberately unread oversized
        // response must not influence which connection serves the next case.
        reply.KeepAlive = false;
        string path = context.Request.Url!.AbsolutePath;
        string json = Valid;
        try
        {
            if (!path.StartsWith("/fixture/", StringComparison.Ordinal))
            {
                await ServeTvAsync(context.Request, reply);
                return;
            }
            // The interactive shell uses one fixed origin for discovery and subsequent requests.
            string probePrefix = path.StartsWith("/fixture/login/", StringComparison.Ordinal) &&
                path.EndsWith("/System/Info/Public", StringComparison.Ordinal) ? "/fixture/login/" : "/fixture/probe/";
            if (path.StartsWith(probePrefix, StringComparison.Ordinal))
            {
                bool emby = path.EndsWith("/emby/System/Info/Public", StringComparison.Ordinal);
                string tail = emby ? "/emby/System/Info/Public" : "/System/Info/Public";
                if (context.Request.HttpMethod != "GET" || !path.EndsWith(tail, StringComparison.Ordinal) ||
                    path.Length <= probePrefix.Length + tail.Length ||
                    context.Request.Headers["X-Emby-Token"] is not null || context.Request.Url.Query.Length != 0)
                {
                    reply.StatusCode = 400;
                    return;
                }
                string scenario = path[probePrefix.Length..^tail.Length];
                string? identity = context.Request.Headers[emby ? "X-Emby-Authorization" : "Authorization"];
                if (identity is null || !identity.StartsWith("MediaBrowser ", StringComparison.Ordinal) ||
                    identity.Contains("Token=", StringComparison.OrdinalIgnoreCase) ||
                    context.Request.Headers[emby ? "Authorization" : "X-Emby-Authorization"] is not null ||
                    (scenario is "valid-emby" or "redirect") != emby)
                {
                    reply.StatusCode = 400;
                    return;
                }
                if (scenario == "redirect")
                {
                    reply.Redirect(new Uri(BaseUri, "redirect-target").AbsoluteUri);
                    return;
                }
                if (scenario == "slow") await Task.Delay(1200);
                if (scenario is "oversize" or "oversize-chunked")
                {
                    var invalid = new byte[32 * 1024 + 1];
                    if (scenario == "oversize-chunked") reply.SendChunked = true;
                    else reply.ContentLength64 = invalid.Length;
                    await reply.OutputStream.WriteAsync(invalid);
                    return;
                }
                string discovery = scenario switch
                {
                    "valid-emby" or "wrong" => """{"ProductName":"Emby Server","Id":"fake"}""",
                    "invalid" => """{"ProductName":"Jellyfin Server","Id":""}""",
                    _ => """{"ProductName":"Jellyfin Server","Id":"fake"}""",
                };
                byte[] discoveryBytes = Encoding.UTF8.GetBytes(discovery);
                reply.ContentType = "application/json";
                await reply.OutputStream.WriteAsync(discoveryBytes);
                return;
            }

            if (path.StartsWith("/fixture/login/", StringComparison.Ordinal))
            {
                const string prefix = "/fixture/login/";
                const string streamPath = "/Videos/a/stream.mp4";
                if (path.EndsWith(streamPath, StringComparison.Ordinal))
                {
                    bool embyStream = path.EndsWith("/emby" + streamPath, StringComparison.Ordinal);
                    string streamCase = path[prefix.Length..^(streamPath.Length + (embyStream ? 5 : 0))];
                    var q = context.Request.QueryString;
                    var h = context.Request.Headers;
                    bool validStreamIdentity = (q["api_key"], q["PlaySessionId"]) is
                        ("fixture-token", "visit") or ("fixture-return-token", "visit-return");
                    if (context.Request.HttpMethod != "GET" || IsEmbyLoginScenario(streamCase) != embyStream ||
                        q.Count != 5 || q["Static"] != "true" || q["MediaSourceId"] != "second" ||
                        !validStreamIdentity || q["DeviceId"] != "viora-loopback-server" ||
                        h["Authorization"] is not null ||
                        h["X-Emby-Authorization"] is not null || h["X-Emby-Token"] is not null)
                    {
                        reply.StatusCode = 400;
                        return;
                    }
                    if (streamCase == "stream-redirect")
                    {
                        reply.Redirect("/fixture/login/jellyfin/Videos/a/stream.mp4?Static=true&MediaSourceId=second&PlaySessionId=visit&DeviceId=viora-loopback-server&api_key=fixture-token");
                        return;
                    }
                    if (streamCase == "stream-stale")
                    {
                        StreamEntered.TrySetResult();
                        await ReleaseStream.Task.WaitAsync(TimeSpan.FromSeconds(10));
                    }
                    if (streamCase == "stream-slow") await Task.Delay(1200);
                    reply.ContentType = streamCase == "stream-type" ? "text/plain" : "video/mp4";
                    if (h["Range"] is null)
                    {
                        reply.ContentLength64 = _clip.Length;
                        await reply.OutputStream.WriteAsync(_clip);
                    }
                    else if (h["Range"] == "bytes=1024-1055")
                    {
                        reply.StatusCode = 206;
                        string bounds = streamCase == "stream-range" ? "1025-1056" : "1024-1055";
                        reply.AddHeader("Content-Range", $"bytes {bounds}/{_clip.Length}");
                        reply.ContentLength64 = 32;
                        await reply.OutputStream.WriteAsync(_clip.AsMemory(1024, 32));
                    }
                    else reply.StatusCode = 416;
                    return;
                }
                var embyToken = context.Request.Headers["X-Emby-Token"];
                var authorization = context.Request.Headers["Authorization"];
                string? token = embyToken;
                if (token is null && authorization is not null)
                {
                    foreach (string candidate in new[] { "fixture-token", "fixture-return-token", "fixture-other-token" })
                        if (authorization.EndsWith($", Token=\"{candidate}\"", StringComparison.Ordinal)) token = candidate;
                }
                string fixtureUserId = token == "fixture-other-token" ? "fixture-other-id" : "fixture-user-id";
                string viewsPath = $"/Users/{fixtureUserId}/Views";
                string itemsPath = $"/Users/{fixtureUserId}/Items";
                string resumePath = itemsPath + "/Resume";
                bool resumeFeed = path.EndsWith(resumePath, StringComparison.Ordinal);
                if (!resumeFeed && path.EndsWith("/Items/Resume", StringComparison.Ordinal))
                {
                    reply.StatusCode = 403;
                    return;
                }
                const string playbackPath = "/Items/a/PlaybackInfo";
                string progressPath = $"/Users/{fixtureUserId}/Items/a";
                const string stopPath = "/Sessions/Playing/Stopped";
                bool stop = path.EndsWith(stopPath, StringComparison.Ordinal);
                bool progress = path.EndsWith(progressPath, StringComparison.Ordinal);
                bool playback = path.EndsWith(playbackPath, StringComparison.Ordinal);
                bool catalog = path.EndsWith(itemsPath, StringComparison.Ordinal);
                if (stop || progress || playback || catalog || resumeFeed || path.EndsWith(viewsPath, StringComparison.Ordinal))
                {
                    string resource = stop ? stopPath : playback ? playbackPath : catalog ? itemsPath :
                        resumeFeed ? resumePath : progress ? progressPath : viewsPath;
                    bool isEmby = path.EndsWith("/emby" + resource, StringComparison.Ordinal);
                    string viewCase = path[prefix.Length..^(resource.Length + (isEmby ? 5 : 0))];
                    var headers = context.Request.Headers;
                    string? embyAuth = headers["X-Emby-Authorization"];
                    string? jellyfinAuth = headers["Authorization"];
                    bool authorized = isEmby
                        ? embyAuth?.StartsWith("MediaBrowser ", StringComparison.Ordinal) == true &&
                            !embyAuth.Contains("Token=", StringComparison.OrdinalIgnoreCase) &&
                            jellyfinAuth is null && embyToken == token
                        : jellyfinAuth?.StartsWith("MediaBrowser ", StringComparison.Ordinal) == true &&
                            jellyfinAuth.EndsWith($", Token=\"{token}\"", StringComparison.Ordinal) &&
                            embyAuth is null && headers["X-Emby-Token"] is null;
                    if (!authorized || token is not ("fixture-token" or "fixture-return-token" or "fixture-other-token") ||
                        context.Request.HttpMethod != (stop || playback ? "POST" : "GET") ||
                        (!playback && !catalog && !progress && !resumeFeed && context.Request.Url.Query.Length != 0) ||
                        IsEmbyLoginScenario(viewCase) != isEmby)
                    {
                        reply.StatusCode = 400;
                        return;
                    }
                    string playSession = token switch
                    {
                        "fixture-return-token" => "visit-return",
                        "fixture-other-token" => "visit-other",
                        _ => "visit",
                    };
                    if (stop)
                    {
                        FixtureStopAttempts.Enqueue(viewCase);
                        using var report = await JsonDocument.ParseAsync(context.Request.InputStream);
                        var fields = report.RootElement;
                        long position = fields.GetProperty("PositionTicks").GetInt64();
                        if (fields.GetProperty("ItemId").GetString() != "a" ||
                            fields.GetProperty("MediaSourceId").GetString() != "second" ||
                            fields.GetProperty("PlaySessionId").GetString() != playSession ||
                            fields.GetProperty("PlayMethod").GetString() != "DirectPlay" ||
                            !fields.GetProperty("CanSeek").GetBoolean() ||
                            !IsExpectedStopPosition(playSession, position))
                        {
                            reply.StatusCode = 400;
                            return;
                        }
                        if (viewCase == "stop-denied")
                        {
                            reply.StatusCode = 401;
                            return;
                        }
                        if (!CommitStop(viewCase, fixtureUserId, playSession, position))
                        {
                            reply.StatusCode = 409;
                            return;
                        }
                        if (viewCase == "jellyfin" && _withholdJellyfinStopAck) await Task.Delay(1200);
                        reply.StatusCode = 204;
                        return;
                    }
                    if (progress)
                    {
                        string fields = isEmby ? "UserData,UserDataPlayCount,UserDataLastPlayedDate" : "UserData";
                        if (context.Request.QueryString.Count != 1 || context.Request.QueryString["Fields"] != fields)
                        {
                            reply.StatusCode = 400;
                            return;
                        }
                        Interlocked.Increment(ref _progressReads);
                        if (_previewResume == "pause")
                        {
                            ProgressEntered.TrySetResult();
                            await ReleaseProgress.Task;
                        }
                        string body = viewCase switch
                        {
                            _ when _fixturePositions.TryGetValue((viewCase, fixtureUserId, "a"), out var saved) =>
                                JsonSerializer.Serialize(new { Id = "a", UserData = new { PlaybackPositionTicks = saved } }),
                            _ when _previewResume == "out-of-range" => """{"Id":"a","UserData":{"PlaybackPositionTicks":600000000}}""",
                            _ when _previewResume == "saved" => """{"Id":"a","UserData":{"PlaybackPositionTicks":2500000}}""",
                            _ when _previewResume == "zero" => """{"Id":"a","UserData":{"PlaybackPositionTicks":0}}""",
                            _ when _previewResume == "unavailable" => """{"Id":"a","UserData":{}}""",
                            "progress-foreign" => """{"Id":"a","UserId":"guest","UserData":{"PlaybackPositionTicks":0}}""",
                            "progress-foreign-data" => """{"Id":"a","UserData":{"UserId":"guest","PlaybackPositionTicks":0}}""",
                            "progress-missing" => """{"Id":"a","UserData":{}}""",
                            "progress-wrong-item" => """{"Id":"c","UserData":{"PlaybackPositionTicks":0}}""",
                            "progress-duplicate" => """{"Id":"a","UserData":{"PlaybackPositionTicks":0,"PlaybackPositionTicks":1}}""",
                            _ when isEmby && fixtureUserId == "fixture-user-id" => """{"Id":"a","UserData":{"PlaybackPositionTicks":600000000}}""",
                            _ => """{"Id":"a","UserData":{"PlaybackPositionTicks":0}}""",
                        };
                        reply.ContentType = "application/json";
                        await reply.OutputStream.WriteAsync(Encoding.UTF8.GetBytes(body));
                        return;
                    }
                    if (resumeFeed)
                    {
                        if (!isEmby || context.Request.HasEntityBody ||
                            context.Request.Url.Query != "?Limit=20&MediaTypes=Video&Fields=UserData,UserDataPlayCount,UserDataLastPlayedDate")
                        {
                            reply.StatusCode = 400;
                            return;
                        }
                        Interlocked.Increment(ref _resumeFeedReads);
                        if (ResumeFeedReplies.TryDequeue(out var forced))
                        {
                            reply.StatusCode = forced.Status;
                            json = forced.Json;
                        }
                        else if (_fixturePositions.TryGetValue((viewCase, fixtureUserId, "a"), out var saved))
                        {
                            var row = new { Id = "a", Name = "First", Type = "Movie", RunTimeTicks = 1_200_030_000L,
                                UserData = new { Played = false, PlaybackPositionTicks = saved } };
                            json = JsonSerializer.Serialize(new { TotalRecordCount = 1, Items = new[] { row } });
                        }
                        else json = """{"TotalRecordCount":0,"Items":[]}""";
                        reply.ContentType = "application/json";
                        await reply.OutputStream.WriteAsync(Encoding.UTF8.GetBytes(json));
                        return;
                    }
                    if (playback)
                    {
                        Interlocked.Increment(ref _playbackInfoReads);
                        var query = context.Request.QueryString;
                        using var body = await JsonDocument.ParseAsync(context.Request.InputStream);
                        if (query["UserId"] != fixtureUserId || query["IsPlayback"] != "true" ||
                            query["AutoOpenLiveStream"] != "true" ||
                            body.RootElement.GetProperty("UserId").GetString() != fixtureUserId)
                        {
                            reply.StatusCode = 400;
                            return;
                        }
                        if (viewCase == "play-denied") { reply.StatusCode = 401; return; }
                        if (viewCase == "play-slow") await Task.Delay(1200);
                        string info = viewCase == "play-malformed"
                            ? """{"MediaSources":[{"Id":"second"},{"Id":"second"}]}"""
                            : Valid.Replace("visit", playSession, StringComparison.Ordinal);
                        reply.ContentType = "application/json";
                        await reply.OutputStream.WriteAsync(Encoding.UTF8.GetBytes(info));
                        return;
                    }
                    if (catalog && context.Request.QueryString["Filters"] == "IsFavorite")
                    {
                        string? start = context.Request.QueryString["StartIndex"];
                        string query = $"?Recursive=true&IncludeItemTypes=Movie,Series&Filters=IsFavorite&StartIndex={start}" +
                            "&Limit=100&SortBy=SortName&SortOrder=Ascending&Fields=UserData,ProviderIds,ProductionYear";
                        if (!isEmby || context.Request.HasEntityBody || context.Request.Url.Query != query ||
                            !int.TryParse(start, out int offset) || offset < 0 || offset.ToString(System.Globalization.CultureInfo.InvariantCulture) != start)
                        {
                            reply.StatusCode = 400;
                            return;
                        }
                        FavoriteOffsets.Enqueue(offset);
                        if (FavoriteReplies.TryDequeue(out var forced))
                        {
                            reply.StatusCode = forced.Status;
                            json = forced.Json;
                            if (forced.Delay)
                            {
                                FavoriteEntered.TrySetResult();
                                await ReleaseFavorite.Task.WaitAsync(TimeSpan.FromSeconds(5));
                            }
                        }
                        else if (fixtureUserId != "fixture-user-id")
                            json = """{"TotalRecordCount":0,"Items":[]}""";
                        else if (offset == 0)
                            json = """
                                {"TotalRecordCount":3,"StartIndex":0,"Items":[
                                  {"Id":"fav1","Type":"Movie","Name":"First","ProductionYear":2025,
                                   "ProviderIds":{"Tmdb":"42"},"UserData":{"IsFavorite":true}}
                                ]}
                                """;
                        else if (offset == 1)
                            json = """
                                {"TotalRecordCount":3,"StartIndex":1,"Items":[
                                  {"Id":"fav2","Type":"Movie","Name":"First HD","ProviderIds":{"Tmdb":"42"},"UserData":{"IsFavorite":true}},
                                  {"Id":"fav3","Type":"Series","Name":"Series","ProviderIds":{"Tmdb":"42"},"UserData":{"IsFavorite":true}}
                                ]}
                                """;
                        else { reply.StatusCode = 400; return; }
                        reply.ContentType = "application/json";
                        await reply.OutputStream.WriteAsync(Encoding.UTF8.GetBytes(json));
                        return;
                    }
                    if (catalog && context.Request.QueryString["Filters"] is not null)
                    {
                        const string query = "?Recursive=true&IncludeItemTypes=Movie,Episode&Filters=IsPlayed&StartIndex=0" +
                            "&Limit=60&SortBy=DatePlayed&SortOrder=Descending&Fields=UserData,ProviderIds,ProductionYear,SeriesName,SeriesId";
                        if (!isEmby || context.Request.HasEntityBody || context.Request.Url.Query != query)
                        {
                            reply.StatusCode = 400;
                            return;
                        }
                        Interlocked.Increment(ref _playedFeedReads);
                        if (PlayedFeedReplies.TryDequeue(out var forced))
                        {
                            reply.StatusCode = forced.Status;
                            json = forced.Json;
                        }
                        else if (fixtureUserId == "fixture-user-id")
                            json = """
                                {"TotalRecordCount":3,"Items":[
                                  {"Id":"b","Type":"Movie","Name":"Second","ProductionYear":2025,
                                   "ProviderIds":{"Tmdb":"42"},"UserData":{"Played":true,"PlaybackPositionTicks":0}},
                                  {"Id":"ep2","Type":"Episode","Name":"第二集","SeriesName":"剧集","UserData":{"Played":true}},
                                  {"Id":"ep1","Type":"Episode","Name":"第一集","SeriesName":"剧集","UserData":{"Played":true}}
                                ]}
                                """;
                        else json = """{"TotalRecordCount":0,"Items":[]}""";
                        reply.ContentType = "application/json";
                        await reply.OutputStream.WriteAsync(Encoding.UTF8.GetBytes(json));
                        return;
                    }
                    if (catalog)
                    {
                        var query = context.Request.QueryString;
                        string? offset = query["StartIndex"];
                        if (query["ParentId"] != "films" || query["Limit"] != "100" ||
                            query["SortBy"] != "DateCreated,SortName" ||
                            query["IncludeItemTypes"] != "Movie,Series" || offset is null)
                        {
                            reply.StatusCode = 400;
                            return;
                        }
                        if (SearchSmoke && viewCase == "valid-emby")
                        {
                            // Refresh after a successful load fails on page two. Never search page one alone.
                            await ServeWideCatalogAsync(reply, LoginCount == 1 ? "items-wide-emby" : "items-wide-retry", offset);
                            return;
                        }
                        if (viewCase.StartsWith("items-wide", StringComparison.Ordinal))
                        {
                            await ServeWideCatalogAsync(reply, viewCase, offset);
                            return;
                        }
                        if (offset is not ("0" or "1")) { reply.StatusCode = 400; return; }
                        if (viewCase == "items-denied" && offset == "1") { reply.StatusCode = 401; return; }
                        if (viewCase == "items-slow" && offset == "1") await Task.Delay(1200);
                        string catalogJson = (viewCase, offset) switch
                        {
                            (_, "0") when HideCatalogMovie => """{"Items":[],"TotalRecordCount":0}""",
                            ("items-empty", "0") => """{"Items":[],"TotalRecordCount":0}""",
                            (_, "0") => """{"Items":[{"Id":"a","Name":"First","Type":"Movie"}],"TotalRecordCount":3}""",
                            ("items-duplicate", "1") => """{"Items":[{"Id":"a","Name":"Duplicate","Type":"Movie"},{"Id":"c","Name":"Third","Type":"Series"}],"TotalRecordCount":3}""",
                            ("items-duplicate-start", "1") => """{"StartIndex":0,"StartIndex":1,"Items":[{"Id":"b","Name":"Second","Type":"Movie"},{"Id":"c","Name":"Third","Type":"Series"}],"TotalRecordCount":3}""",
                            ("items-changing", "1") => """{"Items":[{"Id":"b","Name":"Second","Type":"Movie"}],"TotalRecordCount":2}""",
                            _ => """{"Items":[{"Id":"b","Name":"Second","Type":"Movie"},{"Id":"c","Name":"Third","Type":"Series"}],"TotalRecordCount":3}""",
                        };
                        reply.ContentType = "application/json";
                        await reply.OutputStream.WriteAsync(Encoding.UTF8.GetBytes(catalogJson));
                        return;
                    }
                    if (viewCase == "views-busy") { reply.StatusCode = 429; return; }
                    if (viewCase == "views-denied") { reply.StatusCode = 401; return; }
                    if (viewCase == "views-redirect") { reply.Redirect(new Uri(BaseUri, "redirect-target").AbsoluteUri); return; }
                    string views = viewCase switch
                    {
                        "views-foreign" => """{"UserId":"guest","Items":[],"TotalRecordCount":0}""",
                        "views-foreign-row" => """{"Items":[{"Id":"films","Name":"Movies"},{"Id":"shows","Name":"Series","UserId":"guest"}]}""",
                        "views-empty" => """{"Items":[],"TotalRecordCount":0}""",
                        "views-duplicate" => """{"Items":[{"Id":"films","Name":"Movies"},{"Id":"films","Name":"Series"}]}""",
                        "views-count" => """{"Items":[{"Id":"films","Name":"Movies"}],"TotalRecordCount":2}""",
                        _ => """{"Items":[{"Id":"films","Name":"Movies"},{"Id":"shows","Name":"剧集"}],"TotalRecordCount":2}""",
                    };
                    reply.ContentType = "application/json";
                    await reply.OutputStream.WriteAsync(Encoding.UTF8.GetBytes(views));
                    return;
                }
                const string suffix = "/Users/AuthenticateByName";
                bool emby = path.EndsWith("/emby" + suffix, StringComparison.Ordinal);
                int tail = suffix.Length + (emby ? 5 : 0);
                if (!path.EndsWith(suffix, StringComparison.Ordinal) || path.Length <= prefix.Length + tail)
                {
                    reply.StatusCode = 400;
                    return;
                }
                string scenario = path[prefix.Length..^tail];
                string? identity = context.Request.Headers[emby ? "X-Emby-Authorization" : "Authorization"];
                using var payload = new StreamReader(context.Request.InputStream, Encoding.UTF8);
                if (context.Request.HttpMethod != "POST" || context.Request.Url.Query.Length != 0 ||
                    IsEmbyLoginScenario(scenario) != emby || identity is null ||
                    !identity.StartsWith("MediaBrowser ", StringComparison.Ordinal) ||
                    identity.Contains("Token=", StringComparison.OrdinalIgnoreCase) ||
                    context.Request.Headers["X-Emby-Token"] is not null ||
                    context.Request.Headers[emby ? "Authorization" : "X-Emby-Authorization"] is not null ||
                    !TryFixtureLogin(await payload.ReadToEndAsync(), out string fixtureLogin))
                {
                    reply.StatusCode = 400;
                    return;
                }
                Interlocked.Increment(ref _loginCount);
                if (scenario == "denied") { reply.StatusCode = 401; return; }
                if (scenario == "redirect") { reply.Redirect(new Uri(BaseUri, "redirect-target").AbsoluteUri); return; }
                if (scenario == "slow") await Task.Delay(1200);
                const string valid = """{"AccessToken":"fixture-token","User":{"Id":"fixture-user-id"}}""";
                string response = scenario switch
                {
                    "business-error" => """{"AccessToken":"fixture-token","User":{"Id":"fixture-user-id"},"ErrorCode":"denied"}""",
                    "missing-user" => """{"AccessToken":"fixture-token"}""",
                    "duplicate-token" => """{"AccessToken":"one","AccessToken":"two","User":{"Id":"fixture-user-id"}}""",
                    "invalid-unicode" => """{"AccessToken":"\ud800","User":{"Id":"fixture-user-id"}}""",
                    "oversize" => valid + new string(' ', 32 * 1024),
                    _ => fixtureLogin switch
                    {
                        "fixture-user" or "fixture-returning" when ReturnForeignUser => """{"AccessToken":"fixture-other-token","User":{"Id":"fixture-other-id"}}""",
                        "fixture-returning" => """{"AccessToken":"fixture-return-token","User":{"Id":"fixture-user-id"}}""",
                        "fixture-other" => """{"AccessToken":"fixture-other-token","User":{"Id":"fixture-other-id"}}""",
                        _ => valid,
                    },
                };
                reply.ContentType = "application/json";
                await reply.OutputStream.WriteAsync(Encoding.UTF8.GetBytes(response));
                return;
            }

            if (path.EndsWith("/redirect-target"))
            {
                Interlocked.Increment(ref _redirects);
                reply.StatusCode = 400;
                return;
            }
            if (context.Request.HttpMethod == "GET" && path.StartsWith("/fixture/Users/", StringComparison.Ordinal) &&
                path.Contains("/Items/", StringComparison.Ordinal))
            {
                const string prefix = "/fixture/Users/viewer/Items/";
                if (!path.StartsWith(prefix, StringComparison.Ordinal) ||
                    context.Request.Headers["X-Emby-Token"] != "synthetic")
                {
                    reply.StatusCode = 401;
                    return;
                }
                string response = path[prefix.Length..] switch
                {
                    "movie" => JsonSerializer.Serialize(new { Id = "movie", UserData = new { PlaybackPositionTicks = Interlocked.Read(ref _positionTicks) } }),
                    "zero" => """{"Id":"zero","UserData":{"PlaybackPositionTicks":0}}""",
                    "wrong-id" => """{"Id":"another-item","UserData":{"PlaybackPositionTicks":42}}""",
                    "malformed" => """{"Id":"malformed","UserData":{"PlaybackPositionTicks":"NaN"}}""",
                    _ => "",
                };
                if (response.Length == 0) { reply.StatusCode = 404; return; }
                var payload = Encoding.UTF8.GetBytes(response);
                reply.ContentType = "application/json";
                reply.ContentLength64 = payload.Length;
                await reply.OutputStream.WriteAsync(payload);
                return;
            }

            if (context.Request.HttpMethod == "GET" && path == "/fixture/Videos/movie/stream.mp4")
            {
                if (context.Request.Headers["X-Emby-Token"] != "synthetic")
                {
                    reply.StatusCode = 401;
                    reply.ContentLength64 = 0;
                    return;
                }
                if (context.Request.QueryString["MediaSourceId"] != "second" ||
                    context.Request.QueryString["PlaySessionId"] != "visit" ||
                    context.Request.QueryString["Static"] != "true")
                {
                    reply.StatusCode = 404;
                    reply.ContentLength64 = 0;
                    return;
                }
                reply.ContentType = "video/mp4";
                reply.AddHeader("Accept-Ranges", "bytes");
                switch (context.Request.Headers["Range"])
                {
                    case null:
                        reply.ContentLength64 = _clip.Length;
                        await reply.OutputStream.WriteAsync(_clip);
                        return;
                    case "bytes=1024-1055":
                        reply.StatusCode = 206;
                        reply.AddHeader("Content-Range", $"bytes 1024-1055/{_clip.Length}");
                        reply.ContentLength64 = 32;
                        await reply.OutputStream.WriteAsync(_clip.AsMemory(1024, 32));
                        return;
                    default:
                        reply.StatusCode = 416;
                        reply.AddHeader("Content-Range", $"bytes */{_clip.Length}");
                        reply.ContentLength64 = 0;
                        return;
                }
            }
            if (context.Request.HttpMethod == "GET" && path == "/fixture/Users/viewer/Items")
            {
                var query = context.Request.QueryString;
                if (context.Request.Headers["X-Emby-Token"] != "synthetic")
                { reply.StatusCode = 401; return; }
                if (query["Limit"] != "100" || query["EnableTotalRecordCount"] != "true" ||
                    query["IncludeItemTypes"] != "Movie,Series")
                { reply.StatusCode = 400; return; }
                const string first = """{"TotalRecordCount":3,"Items":[{"Id":"m1","Name":"One","Type":"Movie"},{"Id":"s2","Name":"Two","Type":"Series"}]}""";
                const string last = """{"TotalRecordCount":3,"Items":[{"Id":"m3","Name":"Three","Type":"Movie"}]}""";
                var scenario = query["ParentId"];
                switch (query["StartIndex"])
                {
                    case "0":
                        json = scenario == "empty" ? """{"TotalRecordCount":0,"Items":[]}""" : first;
                        break;
                    case "2":
                        if (scenario == "auth") { reply.StatusCode = 401; return; }
                        if (scenario is "slow" or "cancel")
                        {
                            if (scenario == "cancel") CatalogPauseEntered.TrySetResult();
                            await Task.Delay(900);
                            reply.StatusCode = 503;
                            return;
                        }
                        json = scenario switch
                        {
                            "duplicate" => last.Replace("m3", "m1", StringComparison.Ordinal),
                            "changed" => last.Replace("Count\":3", "Count\":4", StringComparison.Ordinal),
                            "short" => """{"TotalRecordCount":3,"Items":[]}""",
                            "missing-total" => """{"Items":[]}""",
                            "missing-items" => """{"TotalRecordCount":3}""",
                            "overshoot" => first,
                            "server-error" => """{"ErrorCode":"BackendError"}""",
                            _ => last
                        };
                        break;
                    default: reply.StatusCode = 400; return;
                }
                var page = Encoding.UTF8.GetBytes(json);
                reply.ContentType = "application/json";
                reply.ContentLength64 = page.Length;
                await reply.OutputStream.WriteAsync(page);
                return;
            }
            if (context.Request.HttpMethod != "POST" || context.Request.Headers["X-Emby-Token"] != "synthetic")
            {
                reply.StatusCode = 401;
                return;
            }
            if (path.EndsWith("/Stopped"))
            {
                using var report = await JsonDocument.ParseAsync(context.Request.InputStream);
                var body = report.RootElement;
                if (body.GetProperty("ItemId").GetString() != "movie" ||
                    body.GetProperty("MediaSourceId").GetString() != "second" ||
                    body.GetProperty("PlaySessionId").GetString() != "visit")
                {
                    reply.StatusCode = 400;
                    return;
                }
                long ticks = body.GetProperty("PositionTicks").GetInt64();
                Interlocked.Exchange(ref _positionTicks, ticks);
                Stops.Enqueue(ticks);
                if (ticks == 4_560_000) await Task.Delay(900);
                reply.StatusCode = 204;
                return;
            }

            if (!path.EndsWith("/PlaybackInfo") || context.Request.QueryString["UserId"] != "viewer")
            {
                reply.StatusCode = 400;
                return;
            }
            using var requestBody = await JsonDocument.ParseAsync(context.Request.InputStream);
            if (!requestBody.RootElement.TryGetProperty("UserId", out var user) || user.GetString() != "viewer")
            {
                reply.StatusCode = 400;
                return;
            }
            switch (path.Split('/')[3])
            {
                case "auth":
                    reply.StatusCode = 401;
                    reply.AddHeader("WWW-Authenticate", "Bearer realm=fixture");
                    reply.ContentLength64 = 0;
                    return;
                case "redirect":
                    reply.StatusCode = 307;
                    reply.RedirectLocation = new Uri(BaseUri, "redirect-target").AbsoluteUri;
                    return;
                case "cancel-mid-header":
                    HeaderEntered.TrySetResult();
                    await Task.Delay(600);
                    break;
                case "cancel-mid-body":
                    reply.ContentType = "application/json";
                    reply.SendChunked = true;
                    await reply.OutputStream.WriteAsync(Encoding.UTF8.GetBytes("{"));
                    await reply.OutputStream.FlushAsync();
                    BodyEntered.TrySetResult();
                    await Task.Delay(600);
                    json = "\"MediaSources\":[]}";
                    break;
                case "slow": await Task.Delay(600); break;
                case "missing-list": json = "{}"; break;
                case "empty": json = """{"MediaSources":[]}"""; break;
                case "duplicate": json = """{"MediaSources":[{"Id":"dup"},{"Id":"dup"}]}"""; break;
                case "business-error": json = """{"ErrorCode":"NoCompatibleStream"}"""; break;
                case "oversized": json = new string(' ', 256 * 1024 + 1); break;
            }
            byte[] bytes = Encoding.UTF8.GetBytes(json);
            if (!reply.SendChunked) reply.ContentLength64 = bytes.Length;
            await reply.OutputStream.WriteAsync(bytes);
        }
        catch (HttpListenerException) { reply.Abort(); } // Fixture's intentional client cancellation.
        catch (ObjectDisposedException) { } // Shutdown before delay expires.
        finally
        {
            // Cancellation can surface when a chunked response is closed,
            // not just while its body is written (notably on Windows).
            try { reply.Close(); }
            catch (HttpListenerException) { }
            catch (ObjectDisposedException) { }
            catch (InvalidOperationException error) { throw new InvalidOperationException("Fixture response close: " + path, error); }
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _stopping, 1) != 0) return;
        try { Task.WhenAll(_active).WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult(); }
        finally
        {
            _http.Stop();
            _listen.GetAwaiter().GetResult();
            _http.Close();
        }
    }
}
