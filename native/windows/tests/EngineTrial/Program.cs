using System.Net;
using System.Text.Json;
using uniffi.viora_engine;
using Viora.WinUI.EngineTrial;

static void Check(bool ok, string what)
{
    if (!ok) throw new Exception("FAILED: " + what);
    Console.WriteLine("ok - " + what);
}

// A port that is free right now; HttpListener can't pick one itself.
static (HttpListener Listener, int Port) Listen()
{
    for (var tries = 0; ; tries++)
    {
        var port = Random.Shared.Next(20000, 60000);
        var listener = new HttpListener();
        listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        try { listener.Start(); return (listener, port); }
        catch (HttpListenerException) when (tries < 20) { listener.Close(); }
    }
}

static async Task Serve(HttpListener http, CancellationToken shutdown, Func<HttpListenerContext, Task> respond)
{
    const int ErrorOperationAborted = 995;
    while (!shutdown.IsCancellationRequested && http.IsListening)
    {
        HttpListenerContext ctx;
        try { ctx = await http.GetContextAsync(); }
        // On Windows Stop can abort the pending accept before IsListening changes.
        catch (HttpListenerException e) when (shutdown.IsCancellationRequested &&
            (e.ErrorCode == ErrorOperationAborted || !http.IsListening)) { break; }
        catch (ObjectDisposedException) when (shutdown.IsCancellationRequested) { break; }

        var request = $"{ctx.Request.HttpMethod} {ctx.Request.Url?.AbsolutePath}";
        try
        {
            await respond(ctx);
            ctx.Response.Close();
        }
        catch (Exception e) when (e is HttpListenerException or IOException or System.Net.Sockets.SocketException or ObjectDisposedException)
        {
            // A failed /Resume cancels its sibling /Items request. A disconnect
            // during the response write or final flush ends only this request.
            Console.Error.WriteLine($"Loopback {request} disconnected ({e.GetType().Name}): {e.Message}");
            ctx.Response.Abort();
        }
        catch (Exception e)
        {
            http.Stop();
            throw new InvalidOperationException($"Loopback handler failed for {request}", e);
        }
    }
}

await AggregationTest.Run(Check, Listen, Serve);
await PlaybackLineTest.Run(Check, Listen, Serve);
await DanmakuTest.Run(Check);
await SubtitleTranslationTest.Run(Check);
SubtitleSessionTest.Run(Check);
await DetailMarksTest.Run(Check);
PlaybackControlTest.Run(Check);
await PlaybackControlTest.Screenshots(Check);
PlayerDiagnosticsTest.Run(Check);
await PreloadTest.Offline(Check);
if (args is ["--preload-offline"]) return;

var (listener, port) = Listen();
using var _1 = listener;
var address = $"http://127.0.0.1:{port}";
var seen = new List<string>();
var delayedViews = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
var finishViews = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
var holdViews = false;
var failViews = false;
var offlineFirst = false;
var offlineSecond = false;
var indexStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
var releaseIndex = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
var incrementalRequests = 0;
var resumeStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
var releaseResume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
var holdResume = false;
var searchStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
var releaseSearch = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
var holdSearch = false;
var failSearch = false;
var includeLiveHit = false;
var startReceived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
var releaseStart = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
var holdStart = false;
var rejectStop = false;
var stops = new System.Collections.Concurrent.ConcurrentQueue<long>();
var preload = new PreloadTest();
var trailer = new TrailerTest();
var fetched = false; // the first server downloaded a subtitle
var offlineMetadata = false;
string? cloud = null;
using var shutdown = new CancellationTokenSource();
var firstServer = Serve(listener, shutdown.Token,
    async ctx =>
    {
        var path = ctx.Request.Url!.AbsolutePath;
        var token = ctx.Request.Headers["X-Emby-Token"] ?? ctx.Request.QueryString["api_key"] ?? "";
        lock (seen) seen.Add($"{ctx.Request.HttpMethod} {path}");
        using var reader = new StreamReader(ctx.Request.InputStream);
        var body = await reader.ReadToEndAsync();
        object? reply = null;
        var status = 200;
        if (path == "/dtok/api/v2/match")
            reply = new { isMatched = true, matches = new[] { new { episodeId = 77, animeId = 7, animeTitle = "Movie", episodeTitle = "电影" } } };
        else if (path == "/dtok/api/v2/comment/77")
            reply = new { comments = new[] { new { p = "1.5,1,16777215", m = "开场" } } };
        else if (path == "/emby/Items/m1/PlaybackInfo" && Volatile.Read(ref offlineMetadata)) status = 400;
        else if (path == "/search/multi") reply = new { results = Array.Empty<object>() };
        else if (path == "/dav/Viora/" && ctx.Request.HttpMethod == "MKCOL") status = 201;
        else if (path == "/dav/Viora/config.json" && ctx.Request.HttpMethod == "PUT") { cloud = body; status = 201; }
        else if (path == "/dav/Viora/config.json" && ctx.Request.HttpMethod == "GET")
        {
            if (cloud is null) status = 404;
            else
            {
                var bytes = System.Text.Encoding.UTF8.GetBytes(cloud);
                ctx.Response.ContentType = "application/json";
                await ctx.Response.OutputStream.WriteAsync(bytes);
            }
        }
        else if (path == "/emby/Users/AuthenticateByName")
        {
            var pw = JsonDocument.Parse(body).RootElement.GetProperty("Pw").GetString();
            if (pw == "secret-pw") reply = new { AccessToken = "tok-1", User = new { Id = "u1" } };
            else status = 401;
        }
        else if (path is "/latest.json" or "/latest-new.json")
        {
            var sha = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData("SETUP"u8.ToArray())).ToLowerInvariant();
            var version = path == "/latest.json" ? "0.2.0" : "0.3.0";
            reply = new { version, notes = "fixes", assets = new { windows = new { url = address + "/viora-setup.exe", sha256 = sha } } };
        }
        else if (path == "/viora-setup.exe")
        {
            var bytes = "SETUP"u8.ToArray();
            ctx.Response.ContentLength64 = bytes.Length;
            await ctx.Response.OutputStream.WriteAsync(bytes);
        }
        else if (path is "/emby/Items/m1/Images/Primary" or "/emby/Items/m1/Images/Backdrop/0")
        {
            var bytes = new byte[] { 0xFF, 0xD8, 0xFF, 0xE0, 1, 2, 3 };
            ctx.Response.ContentType = "image/jpeg";
            ctx.Response.ContentLength64 = bytes.Length;
            await ctx.Response.OutputStream.WriteAsync(bytes);
        }
        else if (path == "/emby/System/Info/Public" && Volatile.Read(ref offlineFirst)) status = 503;
        else if (path == "/emby/System/Info/Public") reply = new { ServerName = "loopback", Version = "4.8.0", Id = "srv" };
        else if (path.StartsWith("/emby/Videos/warm/stream") && token == "tok-1")
        {
            await preload.Respond(ctx);
            return;
        }
        else if (path.StartsWith("/emby/Videos/m1/src/Subtitles/3/"))
        {
            var bytes = "Dialogue: 0,0:00:00.00,0:00:02.00,Default,,0,0,0,,Hello"u8.ToArray();
            ctx.Response.ContentLength64 = bytes.Length;
            await ctx.Response.OutputStream.WriteAsync(bytes);
        }
        else if (path == "/emby/Items/batch-offline/PlaybackInfo") status = 503;
        else if (path.StartsWith("/emby/Items/batch-") && path.EndsWith("/PlaybackInfo"))
            reply = new { PlaySessionId = "batch", MediaSources = new[] { new
            {
                Id = "batch-source", Container = "mp4", Protocol = "File", SupportsDirectPlay = true,
                Size = path.Contains("huge") ? long.MaxValue : 1L
            } } };
        else if (path.StartsWith("/emby/Videos/m1/stream"))
        {
            if (token != "tok-1") status = 401;
            else
            {
                var bytes = System.Text.Encoding.UTF8.GetBytes("VIDEO-BYTES-0123456789");
                ctx.Response.ContentType = "video/mp4";
                ctx.Response.ContentLength64 = bytes.Length;
                await ctx.Response.OutputStream.WriteAsync(bytes);
            }
        }
        else if (token != "tok-1") status = 401;
        else if (path == "/emby/Users/u1/Items/m1/LocalTrailers") reply = trailer.Discover();
        else if (path == "/emby/Videos/trailer/stream.mp4")
        {
            await trailer.Respond(ctx);
            return;
        }
        else if (path == "/emby/Users/u1/Views")
        {
            if (Volatile.Read(ref holdViews))
            {
                delayedViews.TrySetResult();
                await finishViews.Task.WaitAsync(TimeSpan.FromSeconds(10));
            }
            if (Volatile.Read(ref failViews)) status = 503;
            else reply = new { Items = new[] { new { Id = "lib", Name = "电影", CollectionType = "movies" } }, TotalRecordCount = 1 };
        }
        else if (path == "/emby/Users/u1/Items/Latest")
            reply = new[] { new { Id = "m1", Name = "Movie", Type = "Movie", ProductionYear = 2020, ImageTags = new { Primary = "t1" },
                BackdropImageTags = new[] { "b1" }, Overview = "A film." } };
        else if (path == "/emby/Users/u1/Items/Resume")
        {
            if (Volatile.Read(ref holdResume))
            {
                resumeStarted.TrySetResult();
                await releaseResume.Task.WaitAsync(TimeSpan.FromSeconds(10));
            }
            reply = new { Items = new[] { new { Id = "m1", Name = "Movie", Type = "Movie", ProductionYear = 2020, ImageTags = new { Primary = "t1" },
                BackdropImageTags = new[] { "b1" }, UserData = new { PlaybackPositionTicks = 600_000_000L, Played = false } } }, TotalRecordCount = 1 };
        }
        else if (path == "/emby/Users/u1/Items" && ctx.Request.QueryString["SearchTerm"] is not null)
        {
            if (Volatile.Read(ref holdSearch))
            {
                searchStarted.TrySetResult();
                await releaseSearch.Task.WaitAsync(TimeSpan.FromSeconds(10));
            }
            if (Volatile.Read(ref failSearch)) status = 503;
            else if (Volatile.Read(ref includeLiveHit))
                reply = new { Items = new[] { new { Id = "a2", Name = "Earth From Space", Type = "Movie" } }, TotalRecordCount = 1 };
            else reply = new { Items = Array.Empty<object>(), TotalRecordCount = 0 };
        }
        else if (path == "/emby/Users/u1/Items")
        {
            if (ctx.Request.QueryString["MinDateLastSaved"] is not null)
            {
                Interlocked.Increment(ref incrementalRequests);
                indexStarted.TrySetResult();
                await releaseIndex.Task.WaitAsync(TimeSpan.FromSeconds(10));
            }
            reply = new
            {
                Items = new object[]
                {
                    new { Id = "m1", Name = "Movie", Type = "Movie", ProductionYear = 2020, ProviderIds = new { Tmdb = "399" }, ImageTags = new { Primary = "t1" },
                          BackdropImageTags = new[] { "b1" }, UserData = new { PlaybackPositionTicks = 600_000_000L, Played = false } },
                },
                TotalRecordCount = 1,
            };
        }
        else if (path == "/emby/Items/m1/PlaybackInfo")
            reply = new { PlaySessionId = "ps", MediaSources = new[] { new { Id = "src", Container = "mp4", Protocol = "File", SupportsDirectPlay = true,
                MediaStreams = new object[]
                {
                    new { Type = "Subtitle", Index = 2, Codec = "srt", IsExternal = true, Language = "chi", IsDefault = true },
                    new { Type = "Subtitle", Index = 3, Codec = "ass", IsExternal = true, Language = "eng", IsDefault = false },
                }.Concat(fetched ? [new { Type = "Subtitle", Index = 4, Codec = "srt", IsExternal = true, Language = "chi", IsDefault = false }] : []).ToArray() } } };
        else if (path == "/emby/Users/u1/Items/m1" && ctx.Request.QueryString["Fields"] == "Chapters")
            reply = new { Id = "m1", Chapters = new object[] { new { Name = "Start", StartPositionTicks = 0L }, new { Name = "Second", StartPositionTicks = 600_000_000L } } };
        else if (path == "/emby/Items/m1/RemoteSearch/Subtitles/chi")
            reply = new[] { new { Id = "srt/7", Name = "Movie.zh", ProviderName = "Open Subtitles", Format = "srt", DownloadCount = 12 } };
        else if (path == "/emby/Items/m1/RemoteSearch/Subtitles/eng") status = 403;
        else if (path.StartsWith("/emby/Items/m1/RemoteSearch/Subtitles/")) { fetched = true; status = 204; }
        else if (path == "/emby/Users/u1/Items/m1")
            reply = new { Id = "m1", Name = "Movie", Type = "Movie", UserData = new { PlaybackPositionTicks = 600_000_000L, Played = false } };
        else if (path.StartsWith("/emby/Sessions/Playing"))
        {
            if (path == "/emby/Sessions/Playing" && Volatile.Read(ref holdStart))
            {
                startReceived.TrySetResult();
                await releaseStart.Task.WaitAsync(TimeSpan.FromSeconds(10));
            }
            status = 204;
            if (path.EndsWith("/Stopped"))
            {
                stops.Enqueue(JsonDocument.Parse(body).RootElement.GetProperty("PositionTicks").GetInt64() / 10_000);
                if (Volatile.Read(ref rejectStop)) status = 503;
            }
        }
        else if (path is "/emby/Users/u1/FavoriteItems/m1" or "/emby/Users/u1/PlayedItems/m1") reply = new { };
        else status = 404;
        ctx.Response.StatusCode = status;
        if (reply is not null)
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(reply);
            ctx.Response.ContentType = "application/json";
            await ctx.Response.OutputStream.WriteAsync(bytes);
        }
    });

// A second Emby with a title the first server doesn't have.
var (listener2, port2) = Listen();
using var _2 = listener2;
var address2 = $"http://127.0.0.1:{port2}";
var secondRequests = 0;
var failSideViews = false;
var sideHistoryName = "Planet Earth";
var secondServer = Serve(listener2, shutdown.Token,
    async ctx =>
    {
        Interlocked.Increment(ref secondRequests);
        var path = ctx.Request.Url!.AbsolutePath;
        var token = ctx.Request.Headers["X-Emby-Token"] ?? "";
        using var reader = new StreamReader(ctx.Request.InputStream);
        var body = await reader.ReadToEndAsync();
        object? reply = null;
        var status = 200;
        if (path == "/emby/Users/AuthenticateByName")
        {
            if (JsonDocument.Parse(body).RootElement.GetProperty("Pw").GetString() == "other-pw")
                reply = new { AccessToken = "tok-2", User = new { Id = "u2" } };
            else status = 401;
        }
        else if (path == "/emby/System/Info/Public")
        {
            if (Volatile.Read(ref offlineSecond)) status = 503;
            else reply = new { ServerName = "second", Version = "4.8.0", Id = "srv2" };
        }
        else if (token != "tok-2") status = 401;
        else if (path == "/emby/Items/b1/PlaybackInfo")
            reply = new { PlaySessionId = "side", MediaSources = new[] { new { Id = "side-file", Container = "mp4", Protocol = "File", SupportsDirectPlay = true } } };
        else if (path == "/emby/Users/u2/Views" && Volatile.Read(ref failSideViews)) status = 503;
        else if (path == "/emby/Users/u2/Views")
            reply = new { Items = new[] { new { Id = "libB", Name = "纪录片", CollectionType = "movies" } }, TotalRecordCount = 1 };
        else if (path == "/emby/Users/u2/Items/Resume" && Volatile.Read(ref holdResume))
            reply = new { Items = new[] { new { Id = "b1", Name = Volatile.Read(ref sideHistoryName), Type = "Movie", ProductionYear = 2006,
                UserData = new { PlaybackPositionTicks = 600_000_000L, Played = false } } }, TotalRecordCount = 1 };
        else if (path == "/emby/Users/u2/Items" && ctx.Request.QueryString["SearchTerm"] is { } term)
            reply = new { Items = "Planet Earth".Contains(term, StringComparison.OrdinalIgnoreCase)
                ? new object[] { new { Id = "b1", Name = "Planet Earth", Type = "Movie", ProductionYear = 2006 } } : [], TotalRecordCount = 1 };
        else if (path == "/emby/Users/u2/Items")
            reply = new { Items = new object[] { new { Id = "b1", Name = "Planet Earth", Type = "Movie", ProductionYear = 2006 } }, TotalRecordCount = 1 };
        else status = 404;
        ctx.Response.StatusCode = status;
        if (reply is not null)
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(reply);
            ctx.Response.ContentType = "application/json";
            await ctx.Response.OutputStream.WriteAsync(bytes);
        }
    });

var dir = Directory.CreateTempSubdirectory("viora-win-trial");
var db = Path.Combine(dir.FullName, "engine.sqlite");
var vault = new MemoryVault();
try
{
    await PosterCacheTest.Run(Check, dir.FullName);
    AppLogTest.Run(Check, dir.FullName);
    var logDir = Path.Combine(dir.FullName, "runtime-logs");
    AppLog.Start(logDir);
    using (var maintenance = new EngineTrialSession(Path.Combine(dir.FullName, "compact.sqlite"), "0.2.0", "CI", new MemoryVault()))
    {
        maintenance.SetLocalText("unchanged", "keep");
        var sizes = await maintenance.CompactIndex();
        Check(sizes.Before > 0 && sizes.After > 0 && maintenance.LocalText("unchanged") == "keep",
            "explicit database compaction returns on-disk sizes and preserves settings");
    }
    // Reopen an indexed single-server home. Hold the saved-session probe until
    // both rows are waiting. An incremental sync does not request /Views.
    var homeDb = Path.Combine(dir.FullName, "home.sqlite");
    var homeVault = new MemoryVault();
    using (var seed = new EngineTrialSession(homeDb, "0.2.0", "CI", homeVault))
    {
        await seed.SignIn(ServerKind.Emby, address, "alice", "secret-pw");
        await seed.RecentlyAdded();
    }
    using (var home = new EngineTrialSession(homeDb, "0.2.0", "CI", homeVault))
    {
        var logged = File.ReadAllText(Directory.GetFiles(logDir, "*.log").Single());
        Check(logged.Contains("sync_index") && logged.Contains("elapsedMs") && logged.Contains("writtenRows") &&
            logged.Contains("deletedRows") && logged.Contains("sync_begin") && logged.Contains("sync_end") &&
            !logged.Contains("secret-pw") && !logged.Contains("tok-1") && !logged.Contains(address),
            "engine sync metadata survives on disk without the login or server URL");
        var samples = logged.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => JsonSerializer.Deserialize<JsonElement>(line))
            .Where(e => e.GetProperty("kind").GetString() == "resources").Select(e => e.GetProperty("data")).ToArray();
        Check(samples.Any(d => d.GetProperty("stage").GetString() == "sync_begin" && d.GetProperty("activeSyncs").GetInt32() >= 1)
            && samples.Any(d => d.GetProperty("stage").GetString() == "sync_end" && d.GetProperty("activeSyncs").GetInt32() == 0
                && d.GetProperty("sqlite") is { ValueKind: JsonValueKind.Object } mem
                && mem.GetProperty("cacheBytes").GetInt64() > 0 && mem.GetProperty("usedBytes").GetInt64() > 0
                && mem.GetProperty("peakBytes").GetInt64() >= mem.GetProperty("usedBytes").GetInt64()),
            "sync start and completion record active work, global SQLite and connection memory on disk");
        home.Settings.Tmdb = new TmdbSettings("loopback-key", false, address);
        lock (seen) seen.Clear();
        IReadOnlyList<AggregatedTitle>? shown = null;
        var cold = await home.SearchEverywhere(" m ", rows => shown = rows);
        Check(ReferenceEquals(shown, cold) && cold is [{ Copies: [{ Item.Id: "m1" }] }] && home.ServerId is null,
            "one letter uses the saved owner's index before login and reuses its single publication");
        await home.SearchEverywhere("e\u0301");
        lock (seen) Check(seen.Count == 0, "one text element never probes a session, refreshes an index or calls TMDB");
        var coldId = home.Servers().Single().Id;
        home.ShowHomeRow("recent", false);
        Check(!home.HomeRowVisible("recent") && home.HomeRowVisible("resume"), "hiding the index row keeps resume enabled");
        home.ShowHomeRow("recent", true);
        Volatile.Write(ref offlineFirst, true);
        await home.Probe(coldId);
        lock (seen) seen.Clear();
        var localMovie = await home.SearchEverywhere("movi");
        var none = await home.SearchEverywhere("unknown");
        var homeReady = home.HomeReady();
        string[] stale = [];
        long? previous = null;
        Check((await home.RecentlyAdded(homeReady: homeReady, status: (ids, at) => (stale, previous) = (ids, at))) is [{ Item.Id: "m1" }] &&
            stale.SequenceEqual([coldId]) && previous is > 0 &&
            (await home.ContinueWatching(homeReady: homeReady)).Count == 0, "offline home uses its local index without waking the server");
        lock (seen) Check(home.ServerId is null && localMovie is [{ Copies: [{ Item.Id: "m1" }] }] && none.Count == 0 &&
            home.SearchMissed.Count == 1 && !seen.Any(r => r.Contains("/emby/")),
            "offline primary keeps local results and missed notice without cold restore, sync or live search");
        Volatile.Write(ref offlineFirst, false);
        await home.Probe(coldId);
        Check(!home.Offline(coldId), "successful manual probe clears offline state");
        Volatile.Write(ref holdViews, true);
        var oldProbe = home.Probe(coldId);
        await delayedViews.Task.WaitAsync(TimeSpan.FromSeconds(5));
        using (var editor = Store.Open(homeDb))
        {
            var current = editor.Server(coldId)!;
            editor.SaveServer(current with { Lines = [current.Lines[0] with { Name = "edited", LatencyMs = 12345 }] });
        }
        finishViews.TrySetResult();
        Check((await oldProbe)?.Lines is [{ Name: "edited", LatencyMs: 12345 }],
            "late probe cannot overwrite a line edited while the session check was pending");
        delayedViews = new(TaskCreationOptions.RunContinuationsAsynchronously);
        finishViews = new(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (seen) seen.Clear();
        var ready = home.Ready();
        var watching = home.ContinueWatching(homeReady: ready);
        await delayedViews.Task.WaitAsync(TimeSpan.FromSeconds(10));
        IReadOnlyList<ServerItem>? earlyArrival = null;
        var latest = home.RecentlyAdded(rows => earlyArrival = rows, ready);
        Check(!ready.IsCompleted && earlyArrival is [{ Item.Id: "m1" }], "local arrivals appear while /Views is blocked");
        var card = earlyArrival![0];
        var picture = home.Picture(card.ServerId, card.Item, 320);
        var detail = home.Item(card.ServerId, card.Item.Id);
        IReadOnlyList<ServerItem>? earlyCopies = null;
        var copies = home.CopiesOf(null, false, "399", null, rows => earlyCopies = rows);
        var sources = home.SourcesOf(card.ServerId, card.Item);
        Check(earlyCopies is [{ Item.Id: "m1" }] && !copies.IsCompleted && !sources.IsCompleted,
            "a local detail match appears before login and playback options join the same restore");
        IReadOnlyList<AggregatedTitle>? earlyMatch = null;
        var search = home.SearchEverywhere("movie", rows => earlyMatch = rows);
        Check(!search.IsCompleted && earlyMatch is [{ Copies: [{ Item.Id: "m1" }] }],
            "multi-letter search shows the saved account's local result before restore");
        Volatile.Write(ref holdViews, false);
        finishViews.TrySetResult();
        await indexStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var repeated = home.RecentlyAdded();
        releaseIndex.TrySetResult();
        await Task.WhenAll(watching, latest, picture, detail, search, repeated, copies, sources);
        Check(sources.Result is [{ Source.Id: "src" }] && copies.Result is [{ Item.Id: "m1" }],
            "selecting a card during restore does not permanently lose its versions");
        Check(Volatile.Read(ref incrementalRequests) == 1, "overlapping search and home rows make a single incremental request");
        Check(watching.Result.Count == 1 && latest.Result.Count == 1, "both home rows survive delayed session restore");
        Check(picture.Result is not null && detail.Result.Id == "m1" && ReferenceEquals(earlyMatch, search.Result),
            "a card shown before login opens on the original account and unchanged results are reused");
        lock (seen) Check(seen.Count(r => r == "GET /emby/Users/u1/Views") == 1,
            "both home rows, picture, detail and search share one in-flight restore");
        lock (seen) Check(seen.Contains("GET /search/multi"), "a signed-in search still checks aliases");
        await Task.WhenAll(home.RecentlyAdded(), home.SearchEverywhere("movie"));
        Check(Volatile.Read(ref incrementalRequests) == 1, "automatic refreshes after publication must reuse the completed sync");
        await home.SyncAgain(coldId, full: false);
        Check(Volatile.Read(ref incrementalRequests) == 2, "a manual incremental refresh still reads the server after that sync");
        delayedViews = new(TaskCreationOptions.RunContinuationsAsynchronously);
        finishViews = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    using (var home = new EngineTrialSession(homeDb, "0.2.0", "CI", homeVault))
    {
        IReadOnlyList<AggregatedTitle>? beforeFailure = null;
        Volatile.Write(ref failViews, true);
        try
        {
            var offline = await home.SearchEverywhere("movie", rows => beforeFailure = rows);
            Check(offline is [{ Copies: [{ Item.Id: "m1" }] }] && ReferenceEquals(offline, beforeFailure) && home.SearchMissed.Count == 1,
                "a temporary restore failure preserves valid local matches and reports the missing server");
        }
        finally { Volatile.Write(ref failViews, false); }
        var key = "session." + home.Servers().Single().Id;
        var scope = home.HomeScope;
        home.RememberSearch("before-switch");
        var owner = home.Servers().Single().Id;
        var wall = home.WallKey(owner, "movies");
        var bookmark = new WallPlace(3, "film", 50_000, 12.5);
        home.SaveWall(wall, bookmark);
        Check(home.ReadWall(wall) == bookmark && home.ReadWall(home.WallKey(owner, "other")) == new WallPlace(),
            "read the original sort and anchor only in the same library");
        var invalid = home.WallKey(owner, "bad");
        home.SetLocalText(invalid, """{"Sort":1,"Item":"bad","Start":-1}""");
        Check(home.ReadWall(invalid) == new WallPlace(1), "an invalid page offset cannot be sent to a library");
        homeVault.Put(key, JsonSerializer.Serialize(new { userId = "different", token = "another-session" }));
        Check(home.RecentSearches().Count == 0, "search history never appears after a saved account is replaced");
        Check(home.ReadWall(home.WallKey(owner, "movies")) == new WallPlace(), "switching users does not restore another account's library anchor");
        lock (seen) seen.Clear();
        try { await home.RetryFailedSearch(home.SearchRetryTurn!.Value); Check(false, "an old search cannot run as a new account"); }
        catch (FormException e) { Check(e.Message.Contains("账号"), "retry rejects a changed saved account before any network request"); }
        Check(home.HomeScope != scope && (await home.SearchEverywhere("m")).Count == 0 &&
            (await home.RecentlyAdded(homeReady: Task.FromResult(false))).Count == 0,
            "a replacement user inherits neither the home nor local search results");
        lock (seen) Check(seen.Count == 0, "a missing index never triggers remote fallback for one letter");
        home.ForgetCurrent();
        try { await home.SearchEverywhere("signed-out"); Check(false, "a signed-out search must ask for login"); }
        catch (FormException e) { Check(e.Message.Contains("登录"), "a signed-out search asks for login"); }
        lock (seen) Check(seen.Count == 0, "a signed-out search never sends the query to TMDB");
    }

    using (var trial = new EngineTrialSession(db, "0.2.0", "CI", vault))
    {
        try { await trial.SignIn(ServerKind.Emby, address, "alice", "nope"); Check(false, "wrong password"); }
        catch (EngineException.AuthRejected e) { Check(EngineTrialSession.Describe(e) == "用户名或密码不对", "wrong password says so"); }
        var pageError = EngineTrialSession.Describe(new EngineException.InvalidResponse(
            "emby.library_items: emby Items stage=page offset=0 total=500001 count=1000 limit=1000 max=500000 reason=total_exceeds_limit"));
        Check(pageError.Contains("同步上限") && !pageError.Contains("stage="), "large library advice replaces internal pagination diagnostics");
        Check(trial.ServerId is null, "failed sign-in keeps no account");
        var libs = await trial.SignIn(ServerKind.Emby, address + "/", " alice ", "secret-pw");
        Check(libs.Length == 1 && libs[0].Name == "电影", "sign in lists libraries");
        var items = await trial.Items("lib");
        Check(items.Length == 1 && EngineTrialSession.Caption(items[0]) == "Movie (2020)", "library items");
        await trailer.Run(trial, Check);
        var posterDir = Path.Combine(dir.FullName, "posters");
        var posters = new PosterCache(posterDir, trial.Picture);
        var poster = await posters.File(trial.ServerId!, items[0], 320);
        Check(poster is not null && File.ReadAllBytes(poster)[0] == 0xFF && Path.GetFileName(poster) is { Length: 40 } name && name.All(char.IsAsciiHexDigit),
            "poster downloaded to the disk cache, named without its URL");
        lock (seen) seen.Clear();
        Check(await posters.File(trial.ServerId!, items[0], 320) == poster, "a cached poster needs no request");
        lock (seen) Check(!seen.Any(x => x.Contains("/Images/")), "no second poster request");
        Check(await posters.File(trial.ServerId!, items[0] with { PrimaryImageTag = null }, 320) is null, "no poster tag: nothing to load");
        Check(await posters.File("another-server", items[0], 320) is null,
            "a matching episode ID and tag on an unavailable server cannot reuse the first server's poster");
        var early = 0;
        var watching = await trial.ContinueWatching(p => early = p.Count);
        Check(watching.Count == 1 && early == 0 && watching.All(o => o.ServerId == trial.ServerId), "home: 继续观看 knows its server; one server has no partial answer");
        var arrivals = await trial.RecentlyAdded();
        Check(arrivals.Count == 1 && arrivals[0].ServerId == trial.ServerId, "home: 最近入库 from the local index");
        Check(trial.HomeScope == trial.HomeScope, "home: what was kept fits while nothing changes");
        var heroItem = arrivals[0].Item;
        Check(heroItem is { Id: "m1", BackdropImageTag: "b1" }, "newest arrival carries its backdrop");
        var titled = heroItem! with { LogoImageTag = "l1", PremiereMs = 86_400_000, Year = 2020 };
        Check(await trial.Logo(trial.ServerId!, heroItem, 640) is null && (await trial.Logo(trial.ServerId!, titled, 640))?.Url.Contains("/Images/Logo?tag=l1") == true, "a title's own picture");
        Check(PlayerRules.Released(titled) == 86_400_000 && PlayerRules.Released(titled with { PremiereMs = null }) == 1_577_836_800_000 && PlayerRules.Released(titled with { PremiereMs = null, Year = null }) == long.MinValue, "the day it came out, else the year's first");
        var backdrop = await posters.File(trial.ServerId!, heroItem, 1920, backdrop: true);
        lock (seen) Check(backdrop is not null && seen.Any(x => x.EndsWith("/Items/m1/Images/Backdrop/0")),
            "backdrop fetched from the server, cached by identity");
        Check(Path.GetFileName(backdrop!) != Path.GetFileName(poster) && !backdrop!.Contains("tag="), "backdrop file is its own, no URL in the name");
        var selected = new ServerItem(trial.ServerId!, items[0]);
        int InfoRequests() { lock (seen) return seen.Count(r => r.EndsWith("/Items/m1/PlaybackInfo")); }
        var beforeInfo = InfoRequests();
        await trial.SourcesOf(selected.ServerId, selected.Item);
        using var info = await trial.Versions(selected);
        Check(info.InfoCacheHit && InfoRequests() == beforeInfo + 1, "detail and play share one PlaybackInfo request");
        using (var retry = await trial.Versions(selected))
            Check(!retry.InfoCacheHit && InfoRequests() == beforeInfo + 2, "reopening asks for fresh PlaybackInfo");
        await trial.NextSources(selected.ServerId, selected.Item, 30_000);
        trial.Options.Preload = false;
        using (var disabled = await trial.Versions(selected, nextEpisode: true))
            Check(!disabled.InfoCacheHit && InfoRequests() == beforeInfo + 4, "disabling preload bypasses a prepared episode");
        trial.Options.Preload = true;
        try { await trial.Open(info, "removed"); Check(false, "an explicit version is never silently replaced"); }
        catch (FormException e) { Check(e.Message.Contains("版本"), "a removed version requires a new choice"); }
        var playback = await trial.Open(info, info.Sources[0].Id);
        Check(playback.StartMs == 60_000 && playback.Url.Contains("/emby/Videos/m1/stream.mp4?") && playback.Url.Contains("PlaySessionId=ps"),
            "stream opens at the saved position");
        Check(playback.Subtitles is [{ IsDefault: true, Language: "chi" } sub] && sub.Url.Contains("/Subtitles/2/"),
            "the server's SRT subtitle comes along, ASS is left to the online search");
        Check(await info.Address(playback.Subtitles![0].Url, playback.Subtitles[0].Headers) == playback.Subtitles[0].Url, "a subtitle with its token in the URL is not relayed");
        var supplied = playback.Source.Streams.Single(track => track.Index == 2);
        var video = supplied with { Kind = StreamKind.Video, Width = 3840, Range = VideoRange.Hdr10, Codec = "hevc" };
        var previousSource = playback.Source with { Streams = [video] };
        var sdrSource = previousSource with { Id = "preferred-by-server", Streams = [video with { Range = VideoRange.Sdr }] };
        var matching = previousSource with { Id = "same-quality" };
        var currentVersion = trial.SourcesHere(info)[0];
        string? Inherit(MediaSource other) => PlayerRules.EpisodeSourceId(previousSource,
            [currentVersion with { Source = sdrSource }, currentVersion with { Source = other }], SourceOrder.Quality);
        Check(Inherit(matching) == matching.Id && Inherit(playback.Source) is null,
            "preload and next episode agree on the previous dynamic range or use the server default");
        var mixed = await info.Account.SubtitleRequests(playback.Source with { Streams =
            [supplied, supplied with { Kind = StreamKind.Audio }, supplied with { IsExternal = false }, supplied with { Index = 51 }] });
        Check(mixed is [not null, null, null, not null] && mixed[0]!.Url.Contains("/Subtitles/2/") &&
            mixed[3]!.Url.Contains("/Subtitles/51/"), "missing and non-subtitle records cannot shift the subtitle URLs");
        Check(vault.Get("pw." + trial.ServerId) == "secret-pw", "password in the vault");
        var (detailTitle, detailLines) = await trial.Detail(items[0]);
        Check(detailTitle == "Movie (2020)" && detailLines.Count >= 1 && detailLines[0].StartsWith("2020"), "detail shows the server's facts");
        await trial.SetFavorite(items[0], true);
        await trial.SetPlayed(items[0], false);
        lock (seen) Check(seen.Contains("POST /emby/Users/u1/FavoriteItems/m1") && seen.Contains("DELETE /emby/Users/u1/PlayedItems/m1"),
            "favorite and watched go to the server");

        var probed = await trial.ProbeServerLines();
        Check(probed is { Lines: [{ LatencyMs: not null }] }, "the line is measured");
        trial.ChooseLine(probed!.Value.Lines[0].Id);
        Check((await trial.ProbeServerLines())!.Value.Record.ActiveLineId == probed.Value.Lines[0].Id, "the picked line is kept");
        trial.ChooseLine(null);

        var downloads = Path.Combine(dir.FullName, "downloads");
        File.WriteAllText(downloads, "occupied");
        try { trial.DownloadsShown(downloads); Check(false, "a file cannot serve as a download directory"); }
        catch (EngineException.Storage) { Check(true, "a blocked download directory reports a storage error"); }
        File.Delete(downloads);
        Directory.CreateDirectory(downloads);
        var choice = trial.SourcesHere(info).Single();
        await preload.Run(trial, choice, Check);
        var reordered = choice with { Source = choice.Source with { Streams = choice.Source.Streams.Reverse().ToArray() } };
        uint At(int id) => (uint)Array.FindIndex(reordered.Source.Streams, s => s.Index == id);
        var beforeComments = trial.Settings.Danmaku;
        trial.Settings.Danmaku = new DanmakuSettings(false, [], false);
        await trial.ToggleDownload(reordered, downloads, new DownloadSelection(At(2), At(3), true));
        var started = trial.DownloadOf(choice, downloads)!;
        DownloadEntry? done = null;
        for (var i = 0; i < 100 && done is null; i++)
        {
            await Task.Delay(100);
            done = trial.Downloads(downloads).Entries().FirstOrDefault(e => e.Id == started.Id && e.State == DownloadState.Done &&
                e.Attachments.All(a => a.State != AttachmentState.Pending));
        }
        Check(done is not null && File.ReadAllText(done.Path) == "VIDEO-BYTES-0123456789", "download finishes");
        SeasonDownloadTest.Run(choice, done!, Check);
        await SeasonDownloadTest.Queue(trial, choice, done!, downloads, Check);
        var staleRead = started with { State = DownloadState.Downloading, ProgressSeq = 7, Received = 15 };
        var resetPulse = new DownloadPulse(started.Id, started.AddedMs, 9, 4, 22);
        var resetRead = resetPulse.Merge(staleRead);
        Check(resetRead is { ProgressSeq: 9, Received: 4 } &&
            ReferenceEquals((resetPulse with { Sequence = 8, Received = 20 }).Merge(resetRead), resetRead),
            "a newer restart beats a slow list read and a delayed pre-restart callback even with fewer bytes");
        Check(ReferenceEquals(resetPulse.Merge(done!), done) &&
            ReferenceEquals((resetPulse with { AddedMs = started.AddedMs - 1 }).Merge(staleRead), staleRead) &&
            !trial.Downloads(downloads).RemoveIfCurrent(started.Id, started.AddedMs, DownloadState.Downloading),
            "a stale progress or cancel cannot modify a completed or re-created job");
        Check(await trial.ToggleDownload(choice, downloads) == DownloadAction.OpenDownloads && trial.DownloadOf(choice, downloads)?.Id == done!.Id,
            "pressing a completed download opens Downloads without restarting or replacing the task");
        var selectedDownload = new ServerItem(choice.ServerId, choice.Item);
        var primaryFailure = done!.Attachments.Single(a => a.Role == AttachmentRole.Primary);
        trial.Settings.Danmaku = new DanmakuSettings(false, [address + "/dtok/"], false);
        Volatile.Write(ref offlineMetadata, true);
        try { await trial.SaveAttachments(done!, downloads); }
        finally { Volatile.Write(ref offlineMetadata, false); }
        for (var i = 0; i < 100 && trial.DownloadOf(choice, downloads)!.Attachments.Any(a => a.State == AttachmentState.Pending); i++)
            await Task.Delay(50);
        trial.Settings.Danmaku = new DanmakuSettings(false, [], false);
        var offline = (await trial.LocalPlayback(selectedDownload, choice.Source.Id, null))!;
        Check(EngineTrialSession.HasComments(offline) && offline.Download!.Attachments.Contains(primaryFailure),
            "a media outage cannot block retrying independent comments or overwrite the failed subtitle");
        int commentRequests;
        lock (seen) commentRequests = seen.Count;
        Check(await trial.Danmaku(offline) is null && (await trial.InitialDanmaku(offline,
            VioraEngineMethods.DanmakuTarget(offline.ServerId, offline.Item)))?.Track?.Comments.Single().Text == "开场",
            "saved comments stay off at startup but can be opened manually without a configured provider");
        lock (seen) Check(commentRequests == seen.Count, "manual offline comments never contact the media or comments service");
        trial.Settings.Danmaku = beforeComments;
        Check(await trial.LocalPlayback(selectedDownload, "wrong-version", null) is null, "a different version stays online");
        Check(offline.Offline && offline.Url.StartsWith("file:"), "downloaded copy plays from disk");
        Check(offline.Subtitles is [{ IsDefault: false, Url: var sidecar }] &&
            File.ReadAllText(new Uri(sidecar).LocalPath).Contains("Hello") &&
            done!.Attachments.Any(a => a.Role == AttachmentRole.Primary && a.State == AttachmentState.Failed),
            "a failed primary does not promote, drop or replace the only surviving secondary subtitle");
        trial.Settings.EnableParental(12, "1234", blockUnrated: true);
        try
        {
            Check(trial.DownloadsShown(downloads).Count == 0, "a restricted movie on an ordinary server is hidden from downloads");
            try { using var blocked = trial.BeginPlayback(offline); Check(false, "a stale offline tile must not start a restricted movie"); }
            catch (FormException e) { Check(e.Message.Contains("家长模式"), "recheck parental controls on an already drawn download"); }
        }
        finally { trial.Settings.DisableParental("1234"); }
        Check(trial.DownloadsShown(downloads).Single().Id == done!.Id, "turning off kids mode restores the same download");
        int before; lock (seen) before = seen.Count;
        using var disk = trial.BeginPlayback(offline);
        await disk.Sample(0, false);
        await disk.Sample(24_000, true);
        await disk.Stop(null, false); // The new seek target was never confirmed.
        await disk.Sample(99_000, false);
        var savedCopy = trial.DownloadOf(choice, downloads)!;
        Check(EngineTrialSession.Offline(savedCopy).StartMs == 24_000, "offline resume ignores an unconfirmed seek and late callbacks");
        using var again = trial.BeginPlayback(EngineTrialSession.Offline(savedCopy));
        await again.Stop(30_000, true);
        Check(trial.DownloadOf(choice, downloads) is { Played: true, PositionMs: 0 }, "offline completion clears the resume point");
        lock (seen)
        {
            Check(seen.Skip(before).Count(x => x == "POST /emby/Sessions/Playing/Stopped") == 2 &&
                stops.First() == 24_000, "downloaded viewings also report both stops");
            seen.Clear();
            stops.Clear();
        }
        Check(EngineTrialSession.DownloadCaption(done!).EndsWith("已下载"), "download caption");
        try { await trial.ResumeAnywhere(done! with { Account = "other-user" }, downloads); Check(false, "cross-account resume"); }
        catch (FormException e) { Check(e.Message.Contains("账号"), "a stale download row cannot resume with another user's sign-in"); }
        Check(trial.Downloads(downloads).RemoveIfCurrent(done!.Id, done.AddedMs, done.State), "confirmed file deletion");
        trial.CloseDownloads(); // the process-wide downloader holds the database open (Windows locks it)

#if VIORA_RELEASE
        Check(trial.HasUpdateSource && trial.UpdateManifest == "", "official packages default to the repository release feed");
#else
        Check(!trial.HasUpdateSource, "a preview without a custom source cannot take an official installer");
        try { await trial.CheckUpdate(); Check(false, "update needs an address"); }
        catch (InvalidOperationException) { Check(true, "no update address: nothing is checked"); }
#endif
        trial.UpdateManifest = address + "/latest.json";
        Check(await trial.CheckUpdate() is null, "update: same version is up to date");
        trial.UpdateManifest = address + "/latest-new.json";
        var update = await trial.CheckUpdate();
        Check(update is { Label: var label } && label.Contains("0.3.0"), "update: newer installer found");
        var updateDir = Path.Combine(dir.FullName, "update");
        (long Received, long? Total) progress = default;
        var setup = await trial.DownloadUpdate(update!, updateDir, (received, total) => progress = (received, total));
        Check(progress == (5L, 5L), "even a sub-150ms update reports the final bytes and HTTP content length");
        Check(File.ReadAllText(setup) == "SETUP", "installer downloaded and its SHA-256 checked");
        foreach (var (badPackage, message) in new[]
        {
            (update! with { Sha256 = new string('0', 64) }, "安装包校验失败"),
            (update! with { Size = 4 }, "安装包大小"),
            (update! with { Size = 6 }, "安装包大小"),
        })
        {
            try
            {
                await trial.DownloadUpdate(badPackage, updateDir, (_, _) => { });
                Check(false, "a corrupted package cannot proceed to installation");
            }
            catch (EngineException.InvalidResponse e)
            {
                Check(EngineTrialSession.Describe(e).Contains(message) && File.ReadAllText(setup) == "SETUP",
                    $"update: explain failed verification (size={badPackage.Size}) and preserve the verified installer");
            }
        }

        Check(await info.Address(playback.Url, playback.Headers) == playback.Url, "a URL with its token plays as is");
        var withHeader = playback with { Url = address + "/emby/Videos/m1/stream.mp4", Headers = new Dictionary<string, string> { ["X-Emby-Token"] = "tok-1" } };
        using var old = await trial.Versions(new ServerItem(trial.ServerId!, items[0]));
        await old.Address(withHeader.Url, withHeader.Headers);
        var relayed = await info.Address(withHeader.Url, withHeader.Headers);
        var closing = Enumerable.Range(0, 8).Select(async _ =>
        {
            try { await old.Address(withHeader.Url, withHeader.Headers); }
            catch (ObjectDisposedException) { } // Cancellation can win or lose the race to register.
        }).ToArray();
        old.Dispose();
        await Task.WhenAll(closing);
        try { await trial.Open(old); Check(false, "a closed picker cannot issue any stream request"); }
        catch (ObjectDisposedException) { Check(true, "a cancelled playback cannot reopen"); }
        try { await old.Address(withHeader.Url, withHeader.Headers); Check(false, "closed streams cannot open a new relay"); }
        catch (ObjectDisposedException) { Check(true, "a delayed transcode cannot revive a closed stream"); }
        Check(relayed.StartsWith("http://127.0.0.1:") && !relayed.Contains("tok-1"), "a stream with headers goes through the loopback relay");
        using (var http = new HttpClient())
            Check(await http.GetStringAsync(relayed) == "VIDEO-BYTES-0123456789", "closing the old stream keeps the new relay alive with its header");

        // The server's own subtitle plugin, chapters and timeline pictures.
        var plugin = (await trial.FindSubtitles(playback, SubtitleLanguage.Chinese)).Found.FirstOrDefault();
        Check(plugin?.Label == "Movie.zh · 服务器 · Open Subtitles · SRT · 12 次下载", "the server's plugin finds subtitles: " + plugin?.Label);
        var fetchedUrl = await plugin!.Fetch(dir.FullName);
        Check(fetchedUrl?.Contains("/Subtitles/4/") == true, "a subtitle the server fetched plays from the server");
        Check((await trial.FindSubtitles(playback, SubtitleLanguage.English)).Denied, "an account that may not search says so");
        Check((await trial.ChaptersOf(playback)) is [_, { Name: "Second", StartMs: 60_000 }], "the server's chapters");
        Check(await trial.PreviewsOf(playback) is null, "no timeline pictures is no error");

        using var recording = trial.BeginPlayback(playback);
        Volatile.Write(ref holdStart, true);
        var start = recording.Sample(playback.StartMs, false);
        await startReceived.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var pause = recording.Sample(72_000, true);
        var stop = recording.Stop(75_000, false);
        try
        {
            using var observer = Store.Open(db);
            Check(observer.PendingReports() is [{ PositionMs: 75_000 }] && !start.IsCompleted,
                "stop is on disk before a blocked start can return");
        }
        finally
        {
            Volatile.Write(ref holdStart, false);
            releaseStart.TrySetResult();
        }
        await Task.WhenAll(start, pause, stop).WaitAsync(TimeSpan.FromSeconds(10));
        await recording.Stop(99_999, false);
        Check(stops.SequenceEqual([75_000L]), "closing twice emits one stop with the actual position");
        lock (seen) Check(seen.Where(x => x.StartsWith("POST /emby/Sessions/Playing")).SequenceEqual([
            "POST /emby/Sessions/Playing", "POST /emby/Sessions/Playing/Progress", "POST /emby/Sessions/Playing/Stopped"]),
            "a delayed start cannot overtake pause or stop");

        trial.Settings.Danmaku = new DanmakuSettings(true, ["https://danmu.example.com/secret-token/ ", "", "https://danmu.example.com/secret-token"], false);
        Check(trial.Settings.Danmaku is { Enabled: true, UseBuiltin: false, Servers: [var only] } && only.Contains("secret-token"),
            "danmaku servers kept once, in the vault");
        Check(vault.Get("danmaku.servers")?.StartsWith("[") == true, "danmaku servers saved as the sync's JSON array");
        Check(!trial.Settings.Read(SettingsSection.Danmaku).ToJsonString().Contains("secret-token"), "no danmaku token in the database");
        var originalSources = trial.Settings.Danmaku;
        var pair = originalSources.EditSource(1, "https://second.example.com/token");
        trial.Settings.Danmaku = pair.SetActive(0, false).SetActive(1, false);
        Check(!trial.DanmakuReady && trial.Settings.Danmaku.Servers.Length == 2,
            "all custom sources can be off while the vault retains their addresses");
        trial.Settings.Danmaku = trial.Settings.Danmaku.EditSource(0, "");
        Check(!trial.DanmakuReady && trial.Settings.Danmaku.DisabledServers.SequenceEqual([0]),
            "deleting the first source shifts the second toggle without enabling it");
        trial.Settings.Danmaku = trial.Settings.Danmaku.SetActive(0, true);
        Check(trial.DanmakuReady && trial.Settings.Danmaku.ActiveServers.SequenceEqual([pair.Servers[1]]),
            "re-enabling the remaining source uses the same address");
        trial.Settings.Danmaku = originalSources;

        var stable = Path.Combine(dir.FullName, "shared_preferences.json");
        var oldConfig = JsonSerializer.Serialize(new
        {
            servers = new[] { new { id = "old1", type = "jellyfin", name = "家里", lines = new[] { new { id = "l1", name = "内网", url = "http://10.0.0.9:8096" } }, username = "bob", password = "old-pw" } },
            tmdb = new { apiKey = "old-tmdb" },
        });
        File.WriteAllText(stable, JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["flutter.viora.config.v1"] = oldConfig, ["flutter.viora.window.pinnedServers"] = new[] { "gone", "old1" },
            ["flutter.update.manifestUrl"] = address + "/obsolete.json",
        }));
        var imported = trial.ImportStableOnce(stable)!;
        Check(imported.Contains("服务器 1 台") && vault.Get("pw.old1") == "old-pw" && vault.Get("tmdb.apiKey") == "old-tmdb",
            "stable app's servers and plain-text secrets come over: " + imported);
        Check(!imported.Contains("old-pw"), "the summary names no secret");
        Check(trial.UpdateManifest == address + "/latest-new.json", "import does not override this PC's current update source");
        Check(trial.PinnedServers().Select(s => s.Id).SequenceEqual(["old1"]), "the stable app's rail servers come along, those it no longer has don't");
        Check(trial.ImportStableOnce(stable) is null, "nothing comes over a second time by itself");
        var first = trial.ServerId!;
        trial.Pin(first, true);
        Check(trial.PinnedServers().Select(s => s.Id).SequenceEqual(["old1", first]), "rail servers keep the order they were put there");
        trial.Pin("old1", false);
        Check(trial.PinnedServers() is [var pinned] && pinned.Id == first, "a server comes off the rail");
        trial.Pin(first, false);
        trial.Settings.Danmaku = new DanmakuSettings(false, [], false);
        Check(await trial.Danmaku(playback) is null, "danmaku off: nothing is looked up");
    }
    var stored = File.ReadAllBytes(db);
    Check(!System.Text.Encoding.UTF8.GetString(stored).Contains("secret-pw") && !System.Text.Encoding.UTF8.GetString(stored).Contains("tok-1"),
        "no password or token in the engine store");

    lock (seen) seen.Clear();
    using (var trial = new EngineTrialSession(db, "0.2.0", "CI", vault))
    {
        Check(trial.LastServer() == new SavedServer(ServerKind.Emby, address, "alice"), "form remembers the server");
        var libs = await trial.Resume();
        Check(libs?.Length == 1, "restart resumes");
        lock (seen) Check(!seen.Contains("POST /emby/Users/AuthenticateByName"), "resume sends no password");
        var id = trial.ServerId!;
        vault.Put("session." + id, "{\"userId\":\"u1\",\"token\":\"expired\"}");
    }
    lock (seen) seen.Clear();
    using (var trial = new EngineTrialSession(db, "0.2.0", "CI", vault))
    {
        Check((await trial.Resume())?.Length == 1, "expired session falls back to the password");
        lock (seen) Check(seen.Contains("POST /emby/Users/AuthenticateByName"), "password sign-in after expiry");
        vault.Put("session." + trial.ServerId, """{"userId":[],"token":"do-not-log"}""");
        trial.SignOut();
        Check(await trial.Resume() is { Length: 1 } && AppLog.Text("").Contains("stage=readSession") &&
            !AppLog.Text("").Contains("do-not-log"), "a malformed saved session recovers without logging its contents");
        trial.ForgetCurrent();
        Check(await trial.Resume() is null, "forgotten: nothing to resume");
    }

    // Search covers every saved server; a title on another one switches over to open it.
    // The first start beside the stable app, whose passwords are in its sealed credential store.
    var besides = Path.Combine(dir.FullName, "besides.json");
    File.WriteAllText(besides, JsonSerializer.Serialize(new Dictionary<string, object>
    {
        ["flutter.viora.config.v1"] = JsonSerializer.Serialize(new
        {
            servers = new object[]
            {
                new { id = "a", type = "emby", name = "A", username = "u", userId = "ua", password = "", lines = new[] { new { id = "l", name = "", url = address } } },
                new { id = "b", type = "plex", name = "B", username = "", userId = "ub", password = "", lines = Array.Empty<object>() },
                new { id = "c", type = "emby", name = "C", username = "u", password = "", lines = Array.Empty<object>() },
            },
        }),
        ["flutter.segments.settings.v1"] = "{\"providers\":[{\"id\":\"introdb\",\"base_url\":\"\",\"enabled\":true}],\"defaults_version\":2}",
        ["flutter.update.manifestUrl"] = address + "/latest.json",
        ["flutter.update.autoCheck"] = false,
        ["flutter.update.useProxy"] = true,
        ["flutter.update.includePrerelease"] = true,
    }));
    var held = new Dictionary<string, string>
    {
        ["viora.server.a.password"] = "sealed-pw", ["viora.server.a.token"] = "sealed-tok", ["viora.server.b.token"] = "plex-tok", ["segments.key.introdb"] = "intro-key",
    };
    var newVault = new MemoryVault();
    var nativeOnly = Path.Combine(dir.FullName, "native-only.sqlite");
    using (var beta = new EngineTrialSession(nativeOnly, "0.17.9-beta3", "CI", new MemoryVault()))
        beta.UpdateManifest = address + "/native.json";
    using (var stableApp = new EngineTrialSession(nativeOnly, "0.17.9", "CI", new MemoryVault(), besides))
        Check(stableApp.MigrationNotice is null && stableApp.Servers().Length == 0 &&
            stableApp.UpdateManifest == address + "/native.json",
            "native beta to stable ignores leftover Flutter data even without an old import marker");
    var retryDb = Path.Combine(dir.FullName, "retry.sqlite");
    var retryPrefs = Path.Combine(dir.FullName, "retry.json");
    File.WriteAllText(retryPrefs, "{");
    using (var broken = new EngineTrialSession(retryDb, "0.17.9-beta4", "CI", new MemoryVault(), retryPrefs))
        Check(broken.MigrationNotice?.Contains("失败") == true, "the first migration reports malformed legacy data");
    File.Copy(besides, retryPrefs, true);
    using (var retried = new EngineTrialSession(retryDb, "0.17.9-beta4", "CI", new MemoryVault(), retryPrefs))
    {
        Check(retried.Servers().Length == 3, "an interrupted first migration can finish on restart");
        retried.RemoveServer("a");
    }
    using (var upgraded = new EngineTrialSession(retryDb, "0.17.9", "CI", new MemoryVault(), retryPrefs))
        Check(upgraded.MigrationNotice is null && upgraded.Record("a") is null && upgraded.Servers().Length == 2,
            "after migration, a stable upgrade cannot resurrect a deleted server");
    var interruptedDb = Path.Combine(dir.FullName, "vault-retry.sqlite");
    var interruptedVault = new InterruptedVault();
    using (var partial = new EngineTrialSession(interruptedDb, "0.18", "CI", interruptedVault))
        Check(partial.ImportStableOnce(besides, held)?.Contains("失败") == true && partial.Record("a") != null,
            "a silent vault write failure leaves the first migration pending after SQLite commits");
    interruptedVault.Put("pw.a", "new-local-value");
    using (var retry = new EngineTrialSession(interruptedDb, "0.18", "CI", interruptedVault))
    {
        retry.ImportStableOnce(besides, held);
        using var confirmed = Store.Open(interruptedDb);
        Check(confirmed.Setting("stable.imported") == "1" && retry.Servers().Length == 3 &&
            interruptedVault.Get("pw.a") == "new-local-value" && interruptedVault.Get("session.a")?.Contains("sealed-tok") == true,
            "restart retries missing vault entries and keeps newer local values");
        Check(retry.ImportStableOnce(besides, held) is null, "the recovered migration finishes exactly once");
    }
    var firstDb = Path.Combine(dir.FullName, "initial-native.sqlite");
    var firstPrefs = Path.Combine(dir.FullName, "initial-native.json");
    File.WriteAllText(firstPrefs, JsonSerializer.Serialize(new Dictionary<string, string>
    {
        ["flutter.viora.config.v1"] = JsonSerializer.Serialize(new
        {
            deviceId = "previous-device", parental = new { enabled = true, maxAge = 12,
                pinHash = VioraEngineMethods.ParentalHashPin("1234", "previous-device") },
        }),
    }));
    using (var migrated = new EngineTrialSession(firstDb, "0.17.9-beta4", "CI", new MemoryVault(), firstPrefs))
        Check(migrated.Settings.Parental().Enabled && migrated.Settings.DisableParental("1234"),
            "the Flutter PIN remains valid on the first native screen");
    using (var fresh = new EngineTrialSession(Path.Combine(dir.FullName, "besides.sqlite"), "0.2.0", "CI", newVault))
    {
        var incomplete = Path.Combine(dir.FullName, "incomplete.json");
        File.WriteAllText(incomplete, "{");
        Check(fresh.ImportStableOnce(incomplete, held)?.Contains("失败") == true, "a truncated settings file is reported and leaves migration retryable");
        var said = fresh.ImportStableOnce(besides, held);
        Check(fresh.UpdateManifest == address + "/latest.json" && !fresh.Local("auto_update", true) &&
              fresh.UpdateBeta && fresh.UpdateProxied, "migration retains the update URL, privacy choice, proxy and beta opt-in");
        Check(newVault.Get("pw.a") == "sealed-pw" && newVault.Get("segments.introdb") == "intro-key", "passwords and keys come out of the stable app's vault");
        Check(newVault.Get("session.a")?.Contains("sealed-tok") == true && newVault.Get("session.b")?.Contains("plex-tok") == true, "sign-ins come along");
        Check(said?.Contains("服务器 3 台") == true && said.Contains("1 台服务器的密码没能读出来") && !said.Contains("sealed"), "only a server with neither asks again: " + said);
        Check(fresh.LastServer()?.Address == address, "the app opens on an imported server");
        Check(fresh.ImportStableOnce(besides, held) is null, "it happens once");
    }
    if (OperatingSystem.IsWindows())
    {
        var sealedFile = Path.Combine(dir.FullName, StableVault.FileName);
        File.WriteAllBytes(sealedFile, StableVault.Seal(JsonSerializer.SerializeToUtf8Bytes(held))!);
        Check(!System.Text.Encoding.UTF8.GetString(File.ReadAllBytes(sealedFile)).Contains("sealed-pw"), "DPAPI sealed the file");
        Check(StableVault.Read(sealedFile).OrderBy(e => e.Key).SequenceEqual(held.OrderBy(e => e.Key)), "the stable app's sealed file opens for the same user");
        File.WriteAllBytes(sealedFile, [1, 2, 3]);
        Check(StableVault.Read(sealedFile).Count == 0, "a file that can't be opened is no error");
    }
    using (var trial = new EngineTrialSession(Path.Combine(dir.FullName, "multi.sqlite"), "0.2.0", "CI", new MemoryVault()))
    {
        await trial.SignIn(ServerKind.Emby, address2, "bob", "other-pw");
        var second = trial.ServerId!;
        await trial.SignIn(ServerKind.Emby, address, "alice", "secret-pw");
        var first = trial.ServerId!;
        var found = await trial.Search("planet");
        Check(found is [{ Item.Id: "b1" }] && found[0].ServerId == second && trial.SearchMissed.Count == 0,
            "search finds a title on the other saved server");
        Check((await trial.Search("movie")) is [{ Item.Id: "m1" } own] && own.ServerId == first && found[0].ServerId == second, "the current server's titles need no switch");
        await trial.Search("planet");
        var movie = (await trial.Items("lib")).Single();
        using var versions = await trial.Versions(new ServerItem(first, movie));
        var stream = await trial.Open(versions);
        var selection = trial.SourcesHere(versions).Single();
        using var recorder = trial.BeginPlayback(stream);
        using var stale = await trial.Versions(new ServerItem(first, movie));
        using var replaced = trial.BeginPlayback(await trial.Open(stale));
        using var side = await trial.Versions(found.Single(), allowSide: true);
        var sideStream = await trial.Open(side);
        var secondOwner = trial.SourcesHere(side).Single().Owner;
        using var candidate = trial.BeginPlayback(sideStream);
        Check(trial.ServerId == first && trial.LastServer()?.Address == address && sideStream.Url.StartsWith(address2) &&
            sideStream.Source.Id == "side-file" && !recorder.Closed, "a prepared side stream uses its own account and leaves playback and the selected server alone");
        candidate.Dispose();
        try { trial.ActivatePlayback(side); Check(false, "a cancelled switch must never commit"); }
        catch (ObjectDisposedException) { Check(trial.ServerId == first && !recorder.Closed, "cancelled switch cannot take the active login or recorder"); }
        using var pending = await trial.Versions(new ServerItem(first, movie));
        Check((await trial.SwitchTo(second)) is [{ Name: "纪录片" }] && trial.ServerId == second, "opening it makes that server current");
        try { trial.ActivatePlayback(pending); Check(false, "a late decoder callback must not restore the previous server"); }
        catch (FormException) { Check(trial.ServerId == second, "late decoder completion cannot undo a server change"); }
        try { await trial.Open(versions); Check(false, "stale version picker"); }
        catch (FormException e) { Check(e.Message.Contains("账号"), "a previous server's version dialog cannot open on the current account"); }
        lock (seen) seen.Clear();
        await recorder.Stop(75_000, false);
        lock (seen) Check(seen.Count(s => s == "POST /emby/Sessions/Playing/Stopped") == 1, "a delayed stop goes to the server that opened the stream");
        Check(trial.LastPlayedOf(new ServerItem(first, movie)) > 0 && trial.LastPlayedOf(new ServerItem(second, movie)) == 0,
            "local playback time belongs to the same account as the stop");
        var completed = new UserData(0, true, false, DateTimeOffset.UtcNow.AddMinutes(1).ToUnixTimeMilliseconds());
        var newer = selection with { ServerId = second, Owner = secondOwner, Item = movie with { Id = "b1", UserData = completed } };
        Check(trial.ResumeAt([selection, newer with { Owner = selection.Owner }], selection) == 75_000,
            "a late completion belonging to a replaced account cannot clear the current viewing");
        Check(trial.ResumeAt([selection, selection, newer], selection) == 0,
            "newer completion on another server supersedes an older local position, even with duplicate versions");
        var longCut = selection with { Source = selection.Source with { RuntimeMs = 240_000 } };
        var shortCut = selection with { Source = selection.Source with { Id = "short", RuntimeMs = 120_000 } };
        var finishedLongCut = newer with { Item = newer.Item with { RuntimeMs = 240_000 } };
        Check(trial.ResumeAt([longCut, shortCut, finishedLongCut], shortCut) == 75_000 &&
            trial.ResumeAt([shortCut, longCut, finishedLongCut], longCut) == 0,
            "a completion only clears the matching cut, using the selected file and falling back to item duration");
        var multiDir = Path.Combine(dir.FullName, "multi-downloads");
        Directory.CreateDirectory(multiDir);
        await trial.ToggleDownload(selection, multiDir);
        Check(trial.DownloadsShown(multiDir).Single().Account == VioraEngineMethods.AccountScope(first, ServerKind.Emby, "alice", "u1"),
            "a download on the other server is visible to its owner");
        trial.CloseDownloads();
        Check((await trial.Search("movie")) is [{ Item.Id: "m1" } back] && back.ServerId == first, "the first server's index is kept");
        using (var accepted = await trial.Versions(new ServerItem(first, movie), allowSide: true))
        {
            trial.ActivatePlayback(accepted);
            Check(trial.ServerId == first && trial.LastServer()?.Address == address, "only a confirmed candidate promotes its account");
            await trial.SwitchTo(second);
        }
        await trial.SignInAgain(first);
        var warnings = new List<string>();
        trial.PlaybackWarning += warnings.Add;
        var posted = stops.Count;
        await replaced.Stop(90_000, false);
        Check(warnings.Count == 1 && stops.Count == posted, "a replacement sign-in cannot inherit an old stream's stop");

        Volatile.Write(ref holdViews, true);
        var switching = trial.SwitchTo(first);
        try
        {
            await delayedViews.Task.WaitAsync(TimeSpan.FromSeconds(10));
            trial.SignOut();
        }
        finally
        {
            Volatile.Write(ref holdViews, false);
            finishViews.TrySetResult();
        }
        try { await switching; Check(false, "a switch after sign-out must fail"); }
        catch (Exception e) when (e is FormException or ObjectDisposedException)
        {
            Check(trial.ServerId is null, "a late library reply cannot sign the previous user back in");
        }
    }

    var recoveryDb = Path.Combine(dir.FullName, "recovery.sqlite");
    var recoveryVault = new MemoryVault();
    stops.Clear();
    using (var trial = new EngineTrialSession(recoveryDb, "0.2.0", "CI", recoveryVault))
    {
        await trial.SignIn(ServerKind.Emby, address, "alice", "secret-pw");
        var movie = (await trial.Items("lib")).Single();
        using var versions = await trial.Versions(new ServerItem(trial.ServerId!, movie));
        await trial.ContinueWatching();
        using var interrupted = trial.BeginPlayback(await trial.Open(versions));
        await interrupted.Sample(61_000, false);
        await interrupted.Sample(62_345, false);
        // No Stop. Model an interrupted player with the final network update still throttled.
    }
    using (var trial = new EngineTrialSession(recoveryDb, "0.2.0", "CI", recoveryVault))
    {
        var failed = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        trial.PlaybackWarning += text => failed.TrySetResult(text);
        Volatile.Write(ref rejectStop, true);
        try
        {
            Check(await trial.Resume() is { Length: 1 }, "a replay failure cannot block sign-in");
            Check((await failed.Task.WaitAsync(TimeSpan.FromSeconds(10))).Contains("同步") && stops.SequenceEqual([62_345L]),
                "a rejected recovery report remains visible with the last recorded position");
            var movie = (await trial.Items("lib")).Single();
            using var versions = await trial.Versions(new ServerItem(trial.ServerId!, movie));
            var choice = trial.SourcesHere(versions).Single();
            Check((await trial.Open(versions)).StartMs == 62_345 && trial.ResumeAt([choice], choice) == 62_345,
                "the detail page and stream both resume from the interrupted playback");
            long? shownAt = null;
            var resumed = await trial.ContinueWatching(rows => shownAt ??= rows.Single().Item.UserData?.PositionMs);
            Check(shownAt == 62_345 && resumed is [{ Item.UserData.PositionMs: 62_345 }] &&
                (await trial.HistoryEverywhere()).Resume is [{ Item.UserData.PositionMs: 62_345 }],
                "both the first home snapshot and the refreshed history show the unsent bookmark instead of the stale server position");
            Check((await trial.Open(versions, atMs: 0)).StartMs == 0 && (await trial.Open(versions, atMs: 17_000)).StartMs == 17_000,
                "restart and explicit seek override recovered progress");
            var warned = false;
            trial.PlaybackWarning += text => warned |= text.Contains("未确认");
            using var recording = trial.BeginPlayback(await trial.Open(versions));
            await recording.Stop(66_789, false);
            Check(warned, "an unconfirmed stop is visible");
        }
        finally { Volatile.Write(ref rejectStop, false); }
    }
    using (var trial = new EngineTrialSession(recoveryDb, "0.2.0", "CI", recoveryVault))
    {
        await trial.Resume();
        using var observer = Store.Open(recoveryDb);
        for (int i = 0; i < 100 && observer.PendingReports().Length > 0; i++) await Task.Delay(50);
        Check(observer.PendingReports().Length == 0 && stops.SequenceEqual([62_345L, 66_789L, 66_789L]),
            "only the newest unconfirmed stop is replayed and acknowledged after restart");
    }

    // 资源库 and the pages over every server.
    var twoVault = new MemoryVault();
    using (var trial = new EngineTrialSession(Path.Combine(dir.FullName, "servers.sqlite"), "0.2.0", "CI", twoVault))
    {
        trial.Settings.Tmdb = new TmdbSettings("loopback-key", false, address);
        async Task Refused(ServerDraft draft, string why)
        {
            try { await trial.SaveServer(draft); Check(false, why); }
            catch (FormException e) { Check(EngineTrialSession.Describe(e) == e.Message && trial.Servers().Length == 0, why + ": " + e.Message); }
        }
        var blank = trial.Draft(null);
        await Refused(blank, "a form without an address is not saved");
        await Refused(blank with { Lines = [("A", address), ("B", address + "/")], Username = "alice", Password = "secret-pw" },
            "the same canonical line cannot occupy two slots");
        await Refused(blank with { Lines = [("", "127.0.0.1:1")], Username = "alice" }, "an address nobody answers is not saved");
        await Refused(blank with { Lines = [("", "emby.example.com")], Username = "alice", Proxied = true }, "a proxied line needs the proxy's address");
        try { await trial.SaveServer(blank with { Lines = [("", $"127.0.0.1:{port}")], Username = "alice", Password = "nope" }); Check(false, "wrong password in the form"); }
        catch (EngineException.AuthRejected) { Check(trial.Servers().Length == 0, "a wrong password saves nothing"); }

        Check(ServerDraft.Split([("家", "内网 | 10.0.0.2:8096\nhttps://a.example.com; b.example.com"), ("备用", " c.example.com ")])
            .SequenceEqual([("内网", "10.0.0.2:8096"), ("", "https://a.example.com"), ("", "b.example.com"), ("备用", "c.example.com")]), "pasted lines come apart");
        Check(ServerDraft.SchemeIn("https://a.example.com") == true && ServerDraft.SchemeIn("内网 | http://nas") == false && ServerDraft.SchemeIn("a.example.com") is null, "a pasted protocol sets the switch");
        var a = await trial.SaveServer(blank with { Lines = [("内网", $"127.0.0.1:{port}"), ("", "127.0.0.1:1")], Username = "alice", Password = "secret-pw" });
        Check(a is { Name: "loopback", Lines: [{ Name: "内网", LatencyMs: not null }, { Name: "线路 2", LatencyMs: null }] } && trial.ServerId == a.Id, "the form saves, names the server and signs in");
        try { await trial.UseLine(a.Id, "removed"); Check(false, "selected a stale line"); }
        catch (FormException) { Check(trial.Record(a.Id)?.ActiveLineId is null, "stale selection cannot disable automatic line selection"); }
        var b = await trial.SaveServer(blank with { Name = "第二台", Lines = [("", $"http://127.0.0.1:{port2}/")], Username = "bob", Password = "other-pw", Adult = true });
        Check(trial.ServerId == a.Id && (await trial.LibrariesOf(b.Id)) is [{ Name: "纪录片" }], "a second server opens beside the current one");
        var originalScope = trial.HomeScope;
        lock (seen) seen.Clear();
        var edited = await trial.SaveServer(trial.Draft(a.Id) with { Name = "客厅" });
        Check(trial.HomeScope != originalScope, "renaming a server invalidates its home labels");
        lock (seen) Check(edited.Name == "客厅" && edited.Id == a.Id && edited.Lines[0].Id == a.Lines[0].Id && !seen.Contains("POST /emby/Users/AuthenticateByName"), "an edit keeps the server, its lines and the sign-in");

        trial.Move(a.Id, 1);
        Check(trial.Servers().Select(s => s.Id).SequenceEqual([b.Id, a.Id]), "a card moves back");
        trial.MoveTo(a.Id, b.Id);
        Check(trial.Servers().Select(s => s.Id).SequenceEqual([a.Id, b.Id]), "a card dropped on another takes its place");
        await trial.SyncAgain(a.Id);
        Check(await trial.Probe(a.Id) is { MovieCount: 1, SeriesCount: 0 } && !trial.Offline(a.Id), "speed test and counts");
        await trial.UseLine(a.Id, a.Lines[0].Id);
        Check(trial.Record(a.Id)?.ActiveLineId == a.Lines[0].Id && (await trial.LibrariesOf(a.Id)).Length == 1, "a picked line is used at once");
        await trial.SignInAgain(b.Id);

        var parts = 0;
        var fastResume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Volatile.Write(ref holdResume, true);
        var history = trial.HistoryEverywhere((rows, _) =>
        {
            parts++;
            if (rows is [{ Item.Id: "b1" } entry] && entry.ServerId == b.Id) fastResume.TrySetResult();
        });
        try
        {
            await Task.WhenAll(resumeStarted.Task, fastResume.Task).WaitAsync(TimeSpan.FromSeconds(5));
            Check(!history.IsCompleted, "the second server's history reaches the page before the first server answers");
        }
        finally
        {
            Volatile.Write(ref holdResume, false);
            releaseResume.TrySetResult();
        }
        var complete = await history;
        Check(parts == 1 && complete.Resume.Select(r => r.ServerId).SequenceEqual([a.Id, b.Id]) && complete.Missed.Count == 0,
            "history publishes the useful partial once, then resolves equal timestamps in server order");
        parts = 0;
        IReadOnlyList<ServerItem>? initial = null;
        var (resume, played, missed) = await trial.HistoryEverywhere((rows, _) => { initial ??= rows; parts++; });
        Check(initial is [{ Item.Id: "m1" }, { Item.Id: "b1" }] && parts == 1 &&
            resume is [{ Item.Id: "m1" }, { Item.Id: "b1" }] && played.Count == 0 && missed is ["第二台"],
            "history publishes its snapshot once, retains the failed server's row and names it");
        using (var prefs = Store.Open(Path.Combine(dir.FullName, "servers.sqlite")))
        {
            prefs.SetSetting("search.recent", """["legacy"]""");
            Check(trial.RecentSearches().Count == 0, "do not expose unowned legacy history in the current search scope");
            prefs.SetSetting(trial.RecentKey, """[null,"  ","one"]""");
        }
        Check(trial.RecentSearches().SequenceEqual(["one"]), "ignore null and blank search chips while preserving valid searches");
        Check(PlayerRules.Ago(long.MaxValue, DateTimeOffset.Now) == "" && PlayerRules.TimeOf(long.MinValue) is null,
            "invalid server timestamps do not prevent opening library, history or details");
        trial.RememberSearch("two"); trial.RememberSearch("ONE");
        Check(trial.RecentSearches().SequenceEqual(["ONE", "two"]), "recent searches, each once");
        trial.ForgetSearches("two");
        trial.SetSearchEnabled(b.Id, false);
        Check(trial.RecentSearches().Count == 0, "search history does not follow a hidden library");
        trial.RememberSearch("other scope");
        trial.ForgetSearches();
        trial.SetSearchEnabled(b.Id, true);
        Check(trial.RecentSearches().SequenceEqual(["ONE"]), "delete one recent entry and clear only the other scope");
        trial.Settings.EnableParental(12, "1234", false);
        try { Check(trial.RecentSearches().Count == 0, "kids mode has separate search history"); }
        finally { trial.Settings.DisableParental("1234"); }
        var found = await trial.SearchEverywhere("planet");
        Check(found is [{ Copies: [var copy] }] && copy.ServerId == b.Id, "search names the server of each copy");
        Check(trial.ServerId == a.Id && await trial.CopiesOf(found[0].Copies[0], false, null, null) is [var homeCopy]
            && homeCopy.ServerId == b.Id, "a card with no provider ids keeps its own server when another one is current");
        var earlySearch = 0;
        lock (seen) seen.Clear();
        var beforeSecond = Volatile.Read(ref secondRequests);
        var warm = await trial.SearchEverywhere("p", _ => earlySearch++);
        Check(earlySearch == 1 && warm.Any(t => t.Copies.Any(c => c.ServerId == b.Id)),
            "warm local search publishes exactly once");
        lock (seen) Check(seen.Count == 0 && beforeSecond == Volatile.Read(ref secondRequests),
            "warm one-letter search makes zero requests on either server");
        Volatile.Write(ref offlineSecond, true);
        await trial.Probe(b.Id);
        beforeSecond = Volatile.Read(ref secondRequests);
        var localPlanet = await trial.SearchEverywhere("planet");
        Check(trial.Offline(b.Id) && localPlanet.Any(t => t.Copies.Any(c => c.ServerId == b.Id))
            && trial.SearchMissed.Contains(EngineTrialSession.NameOf(b)) && beforeSecond == Volatile.Read(ref secondRequests),
            "offline secondary keeps indexed copies but receives no search requests");
        Volatile.Write(ref offlineSecond, false);
        lock (seen) seen.Clear();
        var recovered = await trial.RetryFailedSearch(trial.SearchRetryTurn!.Value);
        lock (seen) Check(ReferenceEquals(recovered, localPlanet) && recovered is [{ Copies: [{ Item.Id: "b1" }] }]
            && !trial.Offline(b.Id) && trial.SearchRetryTurn is null
            && seen.Count == 0 && Volatile.Read(ref secondRequests) == beforeSecond + 1,
            "manual retry bypasses a failed probe once, clears its cooldown and deduplicates the local copy without querying other servers or TMDB");
        // 失联服务器: a side server that stopped answering is skipped by Home until a background check finds it.
        Volatile.Write(ref offlineSecond, true);
        await trial.Probe(b.Id);
        beforeSecond = Volatile.Read(ref secondRequests);
        await trial.HistoryEverywhere();
        Check(trial.Offline(b.Id) && beforeSecond == Volatile.Read(ref secondRequests),
            "home skips an unreachable side server without a request");
        await trial.RecheckNow();
        Check(trial.Offline(b.Id) && beforeSecond == Volatile.Read(ref secondRequests), "the next check waits for its interval");
        Volatile.Write(ref offlineSecond, false);
        trial.RecheckOffline();
        for (var wait = 0; trial.Offline(b.Id) && wait < 200; wait++) await Task.Delay(50);
        Check(!trial.Offline(b.Id) && Volatile.Read(ref secondRequests) > beforeSecond,
            "coming back to the app checks again and the server is back");
        var indexedScope = trial.HomeScope;
        await trial.SetIndexed(b.Id, false);
        Check(indexedScope != trial.HomeScope && (await trial.SearchEverywhere("p")).Count == 0,
            "disabled indexes leave both home and single-letter results");
        Check(trial.SearchCoverage.Contains("关闭索引") && trial.SearchSupplementTurn.HasValue && trial.SearchRetryTurn is null,
            "single-letter search distinguishes an omitted index from a failed live search");
        lock (seen) seen.Clear();
        beforeSecond = Volatile.Read(ref secondRequests);
        var extra = await trial.RetryFailedSearch(trial.SearchSupplementTurn!.Value);
        lock (seen) Check(extra.Any(t => t.Copies.Any(c => c.ServerId == b.Id)) && seen.Count == 0 &&
            beforeSecond + 1 == Volatile.Read(ref secondRequests) && trial.SearchRetryTurn is null,
            "explicit one-letter completion queries only the unindexed server, without TMDB or a refresh");
        // A display name is not an identity. B has no index, so its match must
        // survive repeated failures of A without another successful request.
        using (var names = Store.Open(Path.Combine(dir.FullName, "servers.sqlite")))
        {
            var original = names.Server(b.Id)!;
            names.SaveServer(original with { Name = "客厅" });
            try
            {
                Volatile.Write(ref failSearch, true);
                var partialHits = await trial.SearchEverywhere("earth");
                Check(partialHits is [{ Copies: [{ Item.Id: "b1" }] }] && trial.SearchMissed is ["客厅"],
                    "same-named servers have distinct search failure identities");
                var failedTurn = trial.SearchRetryTurn!.Value;
                beforeSecond = Volatile.Read(ref secondRequests);
                lock (seen) seen.Clear();
                var again = await trial.RetryFailedSearch(failedTurn);
                Check(ReferenceEquals(again, partialHits) && again is [{ Copies: [{ Item.Id: "b1" }] }] && trial.SearchMissed is ["客厅"],
                    "a second failure preserves the successful live-only result");
                var nextTurn = trial.SearchRetryTurn!.Value;
                try { await trial.RetryFailedSearch(failedTurn); Check(false, "a stale button cannot consume the new retry"); }
                catch (FormException) { Check(trial.SearchRetryTurn == nextTurn, "retry is single-use and bound to the original search"); }
                Volatile.Write(ref failSearch, false);
                Volatile.Write(ref includeLiveHit, true);
                var merged = await trial.RetryFailedSearch(nextTurn);
                lock (seen) Check(merged.SelectMany(t => t.Copies).Select(c => c.Item.Id).Order().SequenceEqual(["a2", "b1"])
                    && trial.SearchMissed.Count == 0 && beforeSecond == Volatile.Read(ref secondRequests)
                    && seen is ["GET /emby/Users/u1/Items", "GET /emby/Users/u1/Items"],
                    "retry requests only the failed ID and merges the recovered server with existing live results");
                Volatile.Write(ref failSearch, true);
                await trial.SearchEverywhere("earth");
                Volatile.Write(ref holdSearch, true);
                var pendingRetry = trial.RetryFailedSearch(trial.SearchRetryTurn!.Value);
                await searchStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
                await trial.SearchEverywhere("m");
                releaseSearch.TrySetResult();
                Check((await pendingRetry).Count == 0 && trial.SearchRetryTurn is null && trial.SearchMissed.Count == 0,
                    "a late retry cannot publish old hits or a failure over a newer one-letter local search");
            }
            finally
            {
                Volatile.Write(ref holdSearch, false);
                releaseSearch.TrySetResult();
                Volatile.Write(ref includeLiveHit, false);
                Volatile.Write(ref failSearch, false);
                names.SaveServer(original);
            }
        }
        searchStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        releaseSearch = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var fastSearch = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        IReadOnlyList<AggregatedTitle>? firstHit = null;
        var published = 0;
        Volatile.Write(ref holdSearch, true);
        var searching = trial.SearchEverywhere("earth", rows =>
        {
            published++;
            firstHit = rows;
            if (rows is [{ Copies: [{ Item.Id: "b1" }] }]) fastSearch.TrySetResult();
        });
        try
        {
            await Task.WhenAll(searchStarted.Task, fastSearch.Task).WaitAsync(TimeSpan.FromSeconds(5));
            Check(!searching.IsCompleted, "an unindexed server's live hit appears before a slower server finishes");
        }
        finally
        {
            Volatile.Write(ref holdSearch, false);
            releaseSearch.TrySetResult();
        }
        var finalHits = await searching;
        Check(published == 1 && ReferenceEquals(firstHit, finalHits) && finalHits is [{ Copies: [{ Item.Id: "b1" }] }],
            "empty replies never republish or replace the previous search hits");
        searchStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        releaseSearch = new(TaskCreationOptions.RunContinuationsAsynchronously);
        fastSearch = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Volatile.Write(ref holdSearch, true);
        var outdated = trial.SearchEverywhere("earth", rows => { if (rows.Count > 0) fastSearch.TrySetResult(); });
        try
        {
            await Task.WhenAll(searchStarted.Task, fastSearch.Task).WaitAsync(TimeSpan.FromSeconds(5));
            await trial.SignInAgain(b.Id);
            await trial.SearchEverywhere("m");
        }
        finally
        {
            Volatile.Write(ref holdSearch, false);
            releaseSearch.TrySetResult();
        }
        Check((await outdated).Count == 0 && trial.SearchMissed.Count == 0,
            "a replaced login loses its live reply and an older search cannot overwrite a newer search's status");

        // No open accounts or local index for b. First try live search only,
        // then enable indexing to exercise the first home sync too.
        async Task ColdSide(bool fail)
        {
            trial.SignOut();
            // The cached b1 alone must not satisfy the live side-server test.
            var freshName = fail ? "Planet Earth II" : "Planet Earth III";
            Volatile.Write(ref sideHistoryName, freshName);
            delayedViews = new(TaskCreationOptions.RunContinuationsAsynchronously);
            finishViews = new(TaskCreationOptions.RunContinuationsAsynchronously);
            var historyShown = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var searchShown = new TaskCompletionSource<ServerItem>(TaskCreationOptions.RunContinuationsAsynchronously);
            var arrivalShown = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (seen) seen.Clear();
            Volatile.Write(ref holdViews, true);
            Volatile.Write(ref holdResume, true);
            Volatile.Write(ref failViews, fail);
            try
            {
                var reading = trial.HistoryEverywhere((rows, _) =>
                {
                    if (rows is [{ Item.Id: "m1" }, { Item.Id: "b1" } row] && row.ServerId == b.Id && row.Item.Name == freshName)
                        historyShown.TrySetResult();
                });
                var finding = trial.SearchEverywhere("earth", rows =>
                {
                    if (rows is [{ Copies: [{ Item.Id: "b1" } row] }] && row.ServerId == b.Id) searchShown.TrySetResult(row);
                });
                var latest = trial.RecentlyAdded(rows =>
                {
                    if (rows.Any(o => o.ServerId == b.Id)) arrivalShown.TrySetResult();
                });
                try
                {
                    await Task.WhenAll(delayedViews.Task, historyShown.Task, searchShown.Task,
                        fail ? Task.CompletedTask : arrivalShown.Task).WaitAsync(TimeSpan.FromSeconds(5));
                }
                catch (TimeoutException e)
                {
                    using var saved = Store.Open(Path.Combine(dir.FullName, "servers.sqlite"));
                    throw new TimeoutException($"Cold restore (503={fail}), primary probe={delayedViews.Task.IsCompleted}, " +
                        $"history={historyShown.Task.IsCompleted}, search={searchShown.Task.IsCompleted}, " +
                        $"arrivals={arrivalShown.Task.IsCompleted}, side index={saved.IndexCount(b.Id)}", e);
                }
                Check(trial.ServerId is null && !reading.IsCompleted && !finding.IsCompleted,
                    "cold history and live search both reach the page while primary restore is blocked");
                using (var sideOnly = await trial.Versions(await searchShown.Task, allowSide: true))
                {
                    var playable = await trial.Open(sideOnly);
                    Check(playable.Source.Id == "side-file" && trial.ServerId is null,
                        "a reachable side stream can open while the primary is still signing in");
                }
                finishViews.TrySetResult();
                var read = await reading;
                var hits = await finding;
                var homeServers = (await latest).Select(o => o.ServerId).ToHashSet();
                Check(homeServers.Contains(a.Id) && homeServers.Contains(b.Id) == !fail,
                    fail ? "a primary outage keeps local home entries without the disabled index"
                         : "a newly indexed side appears on home before primary restore finishes");
                Check(hits is [{ Copies: [{ Item.Id: "b1" }] }] &&
                    read.Resume is [{ Item.Id: "m1" }, { Item.Id: "b1" } side] && side.ServerId == b.Id && side.Item.Name == freshName &&
                    (fail ? read.Missed is ["客厅"] && trial.SearchMissed is ["客厅"] && trial.ServerId is null
                          : read.Missed.Count == 0 && trial.SearchMissed.Count == 0 && trial.ServerId == a.Id && read.Resume.Count == 2),
                    fail ? "a primary 503 keeps the side's results and identifies the unavailable server"
                         : "completing primary restore does not sign the new side account out");
                lock (seen) Check(seen.Count(r => r == "GET /emby/Users/u1/Views") == 1 &&
                    !seen.Contains("POST /emby/Users/AuthenticateByName"), "one shared cold probe without password replay");
            }
            finally
            {
                Volatile.Write(ref holdViews, false);
                Volatile.Write(ref holdResume, false);
                Volatile.Write(ref failViews, false);
                finishViews.TrySetResult();
            }
        }
        await ColdSide(fail: true);
        using (var saved = Store.Open(Path.Combine(dir.FullName, "servers.sqlite")))
            saved.SaveServer(saved.Server(b.Id)! with { IndexEnabled = true });
        await ColdSide(fail: false);
        await trial.SetIndexed(b.Id, true);
        var arrivals = await trial.RecentlyAdded();
        Check(arrivals.Select(o => o.ServerId).ToHashSet().SetEquals([a.Id, b.Id]), "最近入库 comes from every server");
        IReadOnlyList<string> staleHistory = [];
        Check(await trial.ContinueWatching(missed: ids => staleHistory = ids) is [{ Item.Id: "m1" } going, { Item.Id: "b1", Item.Name: "Planet Earth III" } cached]
            && staleHistory.SequenceEqual([b.Id]) && going.ServerId == a.Id && cached.ServerId == b.Id,
            "继续观看 retains the latest history snapshot and identifies the failed side server");
        lock (seen) seen.Clear();
        Volatile.Write(ref holdResume, true);
        try
        {
            var resumedRows = await trial.ContinueWatching(missed: ids => staleHistory = ids, retry: staleHistory.ToHashSet());
            Check(staleHistory.Count == 0 && resumedRows.Select(i => i.ServerId).ToHashSet().SetEquals([a.Id, b.Id]),
                "retry merges successful and recovered history without dropping the healthy account");
            string[] staleIndex = [b.Id];
            var refreshed = await trial.RecentlyAdded(status: (ids, _) => staleIndex = ids, retry: staleIndex.ToHashSet());
            Check(staleIndex.Length == 0 && refreshed.Select(i => i.ServerId).ToHashSet().SetEquals([a.Id, b.Id]),
                "retry clears the index warning independently of history");
            lock (seen) Check(!seen.Any(r => r.Contains("/emby/Users/u1/")), "retrying the failed side never wakes the healthy primary");
            foreach (var retryHistory in new[] { true, false })
            {
                trial.SignOut();
                Volatile.Write(ref failSideViews, true);
                try { await trial.ContinueWatching(missed: ids => staleHistory = ids, retry: new HashSet<string> { b.Id }); }
                finally { Volatile.Write(ref failSideViews, false); }
                Check(staleHistory.SequenceEqual([b.Id]), "a cold side restore failure leaves a manual retry");
                beforeSecond = Volatile.Read(ref secondRequests);
                lock (seen) seen.Clear();
                if (retryHistory)
                    await trial.ContinueWatching(missed: ids => staleHistory = ids, retry: staleHistory.ToHashSet());
                else
                    await trial.RecentlyAdded(status: (ids, _) => staleHistory = ids, retry: staleHistory.ToHashSet());
                lock (seen) Check(staleHistory.Count == 0 && Volatile.Read(ref secondRequests) > beforeSecond && seen.Count == 0,
                    $"manual {(retryHistory ? "history" : "index")} retry reaches only the recovered side during automatic backoff");
            }
            await trial.Ready();
        }
        finally { Volatile.Write(ref holdResume, false); }
        var scope = trial.HomeScope;
        await trial.SwitchTo(b.Id);
        trial.SignOut();
        beforeSecond = Volatile.Read(ref secondRequests);
        trial.Settings.EnableParental(12, "1234", false);
        Check(trial.HomeScope != scope && (await trial.RecentlyAdded()).All(o => o.ServerId == a.Id), "kids mode: nothing kept from before, nothing from the R18 server");
        Check(trial.VisibleServers().Select(s => s.Id).SequenceEqual([a.Id]) && (await trial.SearchEverywhere("planet")).Count == 0, "kids mode hides an R18 server and its titles");
        Check(trial.ServerId == a.Id && beforeSecond == Volatile.Read(ref secondRequests),
            "a hidden last server receives no login, index or live requests");
        trial.Settings.DisableParental("1234");
        Check(await trial.SearchEverywhere("p") is [{ Copies: [{ Item.Id: "b1" }] }],
            "a temporarily hidden account retains its bound index");
        var savedLogin = twoVault.Get("session." + b.Id);
        twoVault.Put("session." + b.Id, null);
        Check((await trial.SearchEverywhere("p")).Count == 0, "a synced user id without a session cannot expose its index");
        twoVault.Put("session." + b.Id, savedLogin);

        Check((await trial.Avatar(a.Id, 160))?.Url.Contains("/Images/Primary?maxWidth=160") == true, "the account's picture has an address");
        trial.Pin(a.Id, true);
        trial.RemoveServer(a.Id);
        Check(trial.PinnedServers().Length == 0, "a removed server leaves the rail");
        Check(trial.Servers() is [var left] && left.Id == b.Id && twoVault.Get("pw." + a.Id) is null && twoVault.Get("session." + a.Id) is null && trial.LastServer()?.Username == "bob",
            "a removed server leaves nothing behind");
        Check((await trial.SearchEverywhere("planet")).Count == 1, "the server that is left signs in by itself");
    }

    {
        var snapshots = new SnapshotTest();
        var (http, snapshotPort) = Listen();
        using var server = http;
        using var stop = new CancellationTokenSource();
        var serving = Serve(http, stop.Token, snapshots.Respond);
        try { await snapshots.Run(Check, dir.FullName, $"http://127.0.0.1:{snapshotPort}"); }
        finally { stop.Cancel(); http.Stop(); await serving; }
    }

    // Two accept loops let the newer login finish before the earlier one.
    {
        var (http, loginPort) = Listen();
        using var server = http;
        using var stop = new CancellationTokenSource();
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int logins = 0;
        async Task Reply(HttpListenerContext ctx)
        {
            var path = ctx.Request.Url!.AbsolutePath;
            var line = path.StartsWith("/a/") ? "a" : "b";
            object data;
            if (path.EndsWith("/AuthenticateByName"))
            {
                using var login = await JsonDocument.ParseAsync(ctx.Request.InputStream);
                var number = Interlocked.Increment(ref logins);
                if (number == 2) await WaitForRelease();
                data = new { AccessToken = $"token-{number}", User = new { Id = "u" } };
            }
            else if (path.EndsWith("/Views"))
            {
                if (line == "a") await WaitForRelease();
                data = new { Items = new[] { new { Id = line, Name = ctx.Request.Headers["X-Emby-Token"], CollectionType = "movies" } } };
            }
            else data = new { ServerName = "Routes", Version = "4.8.0", Id = "srv" };
            ctx.Response.ContentType = "application/json";
            await ctx.Response.OutputStream.WriteAsync(JsonSerializer.SerializeToUtf8Bytes(data));
        }
        Task WaitForRelease()
        {
            waiting.TrySetResult();
            return release.Task.WaitAsync(TimeSpan.FromSeconds(10));
        }
        var serving = Task.WhenAll(Serve(http, stop.Token, Reply), Serve(http, stop.Token, Reply));
        try
        {
            var credentials = new MemoryVault();
            using var session = new EngineTrialSession(Path.Combine(dir.FullName, "routes.sqlite"), "0.2.0", "CI", credentials);
            var url = $"http://127.0.0.1:{loginPort}";
            var record = await session.SaveServer(session.Draft(null) with {
                Name = "Routes", Username = "viewer", Password = "pw", Lines = [("A", url + "/a"), ("B", url + "/b")] });
            session.ChooseLine(record.Lines[0].Id);
            session.SignOut();
            var restoring = session.HomeReady();
            await waiting.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await session.UseLine(record.Id, record.Lines[1].Id);
            Check(await session.Ready().WaitAsync(TimeSpan.FromSeconds(5)), "the selected line opens before the previous line answers");
            release.TrySetResult();
            await restoring;
            Check((await session.LibrariesOf(record.Id)) is [{ Id: "b" }], "a cold restore cannot undo the selected line");

            waiting = new(TaskCreationOptions.RunContinuationsAsynchronously);
            release = new(TaskCreationOptions.RunContinuationsAsynchronously);
            var earlier = session.SignInAgain(record.Id);
            await waiting.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await session.SignInAgain(record.Id).WaitAsync(TimeSpan.FromSeconds(5));
            release.TrySetResult();
            try { await earlier; Check(false, "superseded login reported success"); } catch (FormException) { }
            Check(credentials.Get("session." + record.Id)?.Contains("token-3") == true &&
                (await session.LibrariesOf(record.Id)) is [{ Name: "token-3" }],
                "a late login cannot overwrite the newer token on disk or in memory");
        }
        finally { release.TrySetResult(); stop.Cancel(); http.Stop(); await serving; }
    }

    // 局域网: one device sends its servers to another that has 接收配置 open.
    using (var sender = new EngineTrialSession(Path.Combine(dir.FullName, "lan-a.sqlite"), "0.2.0", "A", new MemoryVault()))
    using (var box = new EngineTrialSession(Path.Combine(dir.FullName, "lan-b.sqlite"), "0.2.0", "B", new MemoryVault()))
    {
        await sender.SignIn(ServerKind.Emby, address2, "bob", "other-pw");
        var imported = new List<string>();
        var receiver = await box.LanReceive(() => { }, m => { lock (imported) imported.Add(m); }, [0]);
        try
        {
            var where = $"127.0.0.1:{receiver.Port()}";
            var wrong = receiver.Code() == "1111" ? "2222" : "1111";
            try { await sender.LanSend(where, wrong); Check(false, "wrong LAN code"); }
            catch (EngineException e) { Check(EngineTrialSession.LanMessage(e) == "配对码不对，请看电视屏幕上的 4 位数字", "a wrong pairing code is refused in words"); }
            Check(await sender.LanSend(where, receiver.Code()) == "新增服务器 1 台", "LAN send: the other device merges the server");
            lock (imported) Check(imported is [var only] && only.StartsWith("来自Windows · A"), "the receiver is told who sent it");
            Check(box.SavedServers() is [{ Saved.Username: "bob", Password: "other-pw" }], "the server arrives with its password");
        }
        finally { receiver.Stop(); }
    }

    // Settings live in the engine, keys in the vault; kids mode filters lists.
    var vaultA = new MemoryVault();
    var dav = new WebDavConfig($"{address}/dav", "Viora/config.json", "", "", "口令");
    using (var a = new EngineTrialSession(Path.Combine(dir.FullName, "a.sqlite"), "0.2.0", "A", vaultA))
    {
        var o = a.Options;
        (o.BufferMb, o.SeekSeconds, o.Order, o.Subtitle, o.Convert, o.DanmakuCount) = (512, 30, SourceOrder.Speed, SubtitleDefault.ZhHans, DanmakuConvert.T2s, 0);
        o.SaveBlockWords("剧透,前方高能", "解说");
        a.Player.Skips = new SkipModes(SkipMode.Button, SkipMode.Off, SkipMode.Button, false);
        Check(a.Options is { BufferMb: 512, SeekSeconds: 30, Order: SourceOrder.Speed, Subtitle: SubtitleDefault.ZhHans, Convert: DanmakuConvert.T2s, DanmakuCount: 0, BlockedCount: 3 }, "playback and danmaku choices are kept");
        Check(a.Settings.Read(SettingsSection.Playback)["subtitlePreference"]!.GetValue<string>() == "zhHans" && a.Settings.Read(SettingsSection.Danmaku)["convert"]!.GetValue<string>() == "t2s", "by the stable app's names");
        Check(a.Player.Skips == new SkipModes(SkipMode.Button, SkipMode.Off, SkipMode.Button, false), "a chosen 显示按钮 stays");
        var order = a.Settings.Ratings();
        a.Settings.SaveRatings([order[2] with { ApiKey = "m-key", Enabled = true }, order[0], order[1] with { Enabled = false }]);
        Check(a.Settings.Ratings()[0] is { Id: "mdblist", Configured: true } && a.Settings.RatingsConfig().Providers[0].Enabled && !a.Settings.RatingsConfig().Providers[2].Enabled, "评分 order, key and switch");
        a.Settings.SaveRatings(order);
        Check(EngineTrialSession.ProxyAddress("emby.a.com/proxy") == "https://emby.a.com/proxy/", "a proxy address is completed");
        (long, string?, string?, bool)[] tracks = [(1, "English", "eng", false), (2, "繁體中文 CHT", "chi", false), (3, null, "chi", false), (4, "简体", "chi", true)];
        Check(SubtitlePick.Pick(tracks, SubtitleDefault.ZhHans) == (true, 4) && SubtitlePick.Pick(tracks, SubtitleDefault.ZhHant) == (true, 2)
            && SubtitlePick.Pick(tracks, SubtitleDefault.En) == (true, 1) && SubtitlePick.Pick(tracks, SubtitleDefault.Off) == (true, null)
            && SubtitlePick.Pick(tracks[..1], SubtitleDefault.ZhHans) == (false, null), "默认字幕 picks the fitting track");
        Check(a.Restore(a.Backup()).Length > 0, "a backup goes back in");
        try { a.Restore("{}"); Check(false, "a file that is no backup is refused"); } catch (FormException) { }
        a.SetLocal("tray", false);
        Check(!a.Local("tray", true), "this PC's own switches");
        Check(SystemProxy.Parse(true, "http=127.0.0.1:7890;https=127.0.0.1:7891", "*.lan;<local>") is { Address: "127.0.0.1:7891", Bypass: ["*.lan", "<local>"] }
            && SystemProxy.Parse(true, "http://10.0.0.2:8080/", null) is { Address: "10.0.0.2:8080" } && SystemProxy.Parse(false, "a:1", "") is null, "Windows' proxy setting");
        Check(SystemProxy.Direct("*.lan", "nas.lan") && SystemProxy.Direct("<local>", "nas") && !SystemProxy.Direct("*.lan", "lan.example"), "addresses Windows leaves out");
        var film = new MediaItem("m", "Film", null, ItemKind.Movie, null, [], null, null, null, null, null, null, null, null, null, null, null, null, null, null, null, null, null);
        film = film with { TmdbId = "7800", Year = 2018 };
        PlayerSource Copy(string server, int width, long bitrate) => new(server, server, ServerKind.Emby, film,
            new MediaSource("s", "m", "mkv", null, null, bitrate, null, false, null,
                [new MediaStream(0, null, StreamKind.Video, null, null, null, true, false, width, null, null, null, null, VideoRange.Sdr, null)]));
        PlayerSource[] copies = [Copy("near", 1920, 5), Copy("far", 3840, 9), Copy("mid", 3840, 20)];
        var mirror = copies[0] with { ServerId = "other" };
        var nextItem = copies[0] with { Item = film with { Id = "next" } };
        Check(new[] { copies[0], mirror, nextItem }.Select(o => o.VersionKey).Distinct().Count() == 3
            && copies[0].VersionKey == (copies[0] with { ServerName = "Renamed" }).VersionKey,
            "detail actions follow the selected server and item even when source IDs and labels match");
        ServerItem[] films = [new("other", nextItem.Item), new("near", film), new("near", nextItem.Item)];
        Check(nextItem.LibraryCopy(films) == films[2] && mirror.LibraryCopy(films) == films[0],
            "媒体库详情 opens the selected movie on its server and keeps a same-server fallback");
        var episodeVersion = nextItem with { Item = film with { Id = "ep", Kind = ItemKind.Episode, SeriesId = "series-b" } };
        ServerItem[] shows = [new("near", film with { Kind = ItemKind.Series, Id = "series-a" }),
            new("near", film with { Kind = ItemKind.Series, Id = "series-b" })];
        Check(episodeVersion.LibraryCopy(shows) == shows[1], "媒体库详情 opens the chosen episode's own series");
        int? Late(string server) => server switch { "near" => 20, "mid" => 60, _ => 400 };
        string First(SourceOrder order, string? home = null, string? pinned = null, string? used = null) => PlayerRules.Rank(copies, home, order, pinned, used, Late)[0].ServerId;
        Check(First(SourceOrder.Quality) == "mid" && First(SourceOrder.Quality, home: "near") == "near" && First(SourceOrder.Speed, home: "far") == "mid"
            && First(SourceOrder.Server, pinned: "near") == "near" && First(SourceOrder.Speed, used: "far") == "far", "资源排序");
        // native/fixtures/playback-contract-v1.json: A~B and B~C, but A is much faster than C.
        PlayerSource[] options = [Copy("A", 1280, 1_800_000), Copy("B", 1920, 4_200_000), Copy("C", 3840, 9_000_000)];
        int? Delay(string id) => id switch { "A" => 30, "B" => 110, _ => 190 };
        foreach (var permutation in new[] { "012", "021", "102", "120", "201", "210" })
        {
            var arrival = permutation.Select(c => options[c - '0']).ToArray();
            string Ranked(SourceOrder policy, string? pinned = null, string? used = null) =>
                string.Concat(PlayerRules.Rank(arrival, null, policy, pinned, used, Delay).Select(o => o.ServerId));
            Check(Ranked(SourceOrder.Speed) == "BAC" && Ranked(SourceOrder.Quality) == "CBA" &&
                Ranked(SourceOrder.Server, "A", "B") == "ABC", $"source order is stable for arrival {permutation}");
        }
        var same = Copy("a", 3840, 1);
        var second = same with { ServerId = "b" };
        var slow = Copy("slow", 1280, 1);
        Check(PlayerRules.Rank([second, slow, same, second], null, SourceOrder.Speed,
            latency: id => id switch { "slow" => int.MaxValue, "b" => int.MinValue, _ => null })
            .SequenceEqual([slow, same, second]), "unknown or invalid delays rank after all measured lines with stable identity ties");
        a.RememberServer(film, "far");
        Check(a.Ranked(copies, "near")[0].ServerId == "far", "the server a title was last watched on comes first");
        var translated = copies[0] with { Item = film with { Name = "Another localized title" } };
        Check(a.Ranked([translated, copies[1]], "near")[0].ServerId == "far" &&
            a.Ranked([copies[1], translated], "near")[0].ServerId == "far", "translated titles use the same remembered server in either arrival order");
        Check(VioraEngineMethods.QrMatrix("http://192.168.1.2:8090/").Size >= 21, "a QR code");
        a.Settings.Tmdb = new TmdbSettings(" tmdb-key ", true);
        a.Settings.SaveRatings(new Dictionary<string, string> { ["omdb"] = "https://www.omdbapi.com/?apikey=abcd1234" }, false);
        Check(vaultA.Get("tmdb.apiKey") == "tmdb-key" && vaultA.Get("ratings.omdb") == "abcd1234", "keys in the vault, normalized");
        var seg = a.Settings.Segments();
        Check(seg.Sources.Select(p => p.Id).SequenceEqual(["theintrodb", "introdb", "publicmetadb"]), "片头片尾: the stable app's default order");
        a.Settings.ProxyBase = "https://proxy.example";
        a.Settings.SaveSegments(seg with
        {
            Sources = [seg.Sources[2] with { Enabled = true, ApiKey = " pmdb-key " }, seg.Sources[0], seg.Sources[1] with { Enabled = false }],
            ChapterNames = false, UseProxy = true,
        });
        var lookup = a.Settings.SegmentLookup();
        Check(vaultA.Get("segments.publicmetadb") == "pmdb-key" && lookup.Providers[0] is { Id: "publicmetadb", Enabled: true, ApiKey: "pmdb-key" }
            && lookup.Providers[0].BaseUrl.StartsWith("https://proxy.example/https/publicmetadb.com") && !lookup.Providers[2].Enabled && !lookup.ChapterNames,
            "片头片尾: order, switches, key in the vault, through the proxy");
        a.Settings.ProxyBase = "";
        await a.SignIn(ServerKind.Emby, address, "alice", "secret-pw");
        try
        {
            a.Settings.EnableParental(12, "1234", blockUnrated: true);
            Check((await a.Items("lib")).Length == 0, "kids mode hides unrated titles");
            Check(!a.Settings.DisableParental("0000") && a.Settings.DisableParental("1234"), "kids mode needs the PIN to leave");
            Check((await a.Items("lib")).Length == 1, "titles back after kids mode");
        }
        finally { a.Settings.DisableParental("1234"); }
        Check((await a.Sync(dav)).Action == SyncAction.Created, "first WebDAV sync uploads");
    }
    Check(cloud is not null && !cloud.Contains("tmdb-key") && !cloud.Contains("secret-pw"), "cloud file is encrypted");
    var vaultB = new MemoryVault();
    using (var b = new EngineTrialSession(Path.Combine(dir.FullName, "b.sqlite"), "0.2.0", "B", vaultB))
    {
        var outcome = await b.Sync(dav);
        Check(outcome.Action == SyncAction.Merged, "second device merges");
        Check(b.Settings.Tmdb == new TmdbSettings("tmdb-key", true), "TMDB key and switch arrive");
        Check(b.LastServer() is null && vaultB.Keys().Any(k => k.StartsWith("pw.") && vaultB.Get(k) == "secret-pw"), "server password arrives in the vault");
        Check((await b.Sync(dav)).Action == SyncAction.Unchanged, "nothing left to sync");
    }
    // Hold the first dispatcher callback. The Rust future must be able to
    // finish the network read and SQLite commit before the UI pumps it.
    var uiDb = Path.Combine(dir.FullName, "ui-sync.sqlite");
    using (var trial = new EngineTrialSession(uiDb, "0.2.0", "CI", new MemoryVault()))
    {
        await trial.SignIn(ServerKind.Emby, address, "alice", "secret-pw");
        var id = trial.ServerId!;
        using var observer = Store.Open(uiDb);
        var dispatcher = new PausedDispatcher();
        var previous = SynchronizationContext.Current;
        Task sync;
        delayedViews = new(TaskCreationOptions.RunContinuationsAsynchronously);
        finishViews = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Volatile.Write(ref holdViews, true);
        SynchronizationContext.SetSynchronizationContext(dispatcher);
        try { sync = trial.SyncAgain(id); }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previous);
            Volatile.Write(ref holdViews, false);
            finishViews.TrySetResult();
        }
        var dispatch = await dispatcher.Pending.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var committed = observer.IndexSyncedAt(id) is not null && observer.IndexCount(id) > 0;
        dispatch();
        await sync.WaitAsync(TimeSpan.FromSeconds(10));
        Check(committed, "index fetch and commit finish without a WinUI dispatcher tick");
    }
    // Two snapshots can already be in Rust. Removing the account must
    // invalidate both tickets and keep the waiting third one out of FFI.
    var raceDb = Path.Combine(dir.FullName, "remove-during-sync.sqlite");
    using (var trial = new EngineTrialSession(raceDb, "0.2.0", "CI", new MemoryVault()))
    {
        await trial.SignIn(ServerKind.Emby, address, "alice", "secret-pw");
        var id = trial.ServerId!;
        delayedViews = new(TaskCreationOptions.RunContinuationsAsynchronously);
        finishViews = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Volatile.Write(ref holdViews, true);
        lock (seen) seen.Clear();
        var first = trial.SyncAgain(id);
        await delayedViews.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var second = trial.SyncAgain(id);
        var queued = trial.SyncAgain(id);
        trial.RemoveServer(id);
        Volatile.Write(ref holdViews, false);
        finishViews.TrySetResult();
        foreach (var run in new[] { first, second, queued })
        {
            try { await run.WaitAsync(TimeSpan.FromSeconds(10)); Check(false, "removed account accepted a late sync"); }
            catch (Exception e) when (e is EngineException or FormException) { }
        }
        using var reopened = Store.Open(raceDb);
        lock (seen) Check(seen.Count(r => r == "GET /emby/Users/u1/Views") <= 2 && reopened.IndexCount(id) == 0 &&
            reopened.IndexSyncedAt(id) is null, "removed library cannot be reintroduced by concurrent or queued rebuilds");
    }
    foreach (var file in dir.EnumerateFiles())
    {
        var text = System.Text.Encoding.UTF8.GetString(File.ReadAllBytes(file.FullName));
        Check(!text.Contains("tmdb-key") && !text.Contains("abcd1234") && !text.Contains("pmdb-key"), $"no key in {file.Name}");
    }
    PlayerRulesTest.Run(Check);
    using (var p = new EngineTrialSession(Path.Combine(dir.FullName, "p.sqlite"), "0.2.0", "P", new MemoryVault()))
        PlayerRulesTest.Preferences(p, Check);
}
finally
{
    AppLog.Stop();
    shutdown.Cancel();
    listener.Stop();
    listener2.Stop();
    await Task.WhenAll(firstServer, secondServer);
    try { dir.Delete(true); } catch (IOException) { }
}
Console.WriteLine("Windows engine trial test passed");

internal sealed class PausedDispatcher : SynchronizationContext
{
    internal readonly TaskCompletionSource<Action> Pending = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public override void Post(SendOrPostCallback callback, object? state)
    {
        if (!Pending.TrySetResult(() => callback(state))) base.Post(callback, state);
    }
}

internal sealed class InterruptedVault : ISecretVault
{
    private readonly MemoryVault saved = new();
    private bool dropped;
    public string? Get(string key) => saved.Get(key);
    public IReadOnlyCollection<string> Keys() => saved.Keys();
    public void Put(string key, string? value)
    {
        if (!dropped && key == "session.a") { dropped = true; return; }
        saved.Put(key, value);
    }
}
