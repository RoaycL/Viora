using System.Net;
using System.Text.Json;
using uniffi.viora_engine;
using Viora.WinUI.EngineTrial;

internal static class PlaybackLineTest
{
    public static async Task Run(Action<bool, string> check, Func<(HttpListener Listener, int Port)> listen,
        Func<HttpListener, CancellationToken, Func<HttpListenerContext, Task>, Task> serve)
    {
        using var stop = new CancellationTokenSource();
        var (primary, mainPort) = listen();
        var (backup, otherPort) = listen();
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var fail = false;
        var hold = false;
        var logins = 0;
        async Task Respond(string line, HttpListenerContext context)
        {
            var request = context.Request;
            await request.InputStream.CopyToAsync(Stream.Null);
            var path = request.Url!.AbsolutePath.Replace("/emby/", "/");
            object reply;
            if (path == "/Users/AuthenticateByName")
            {
                Interlocked.Increment(ref logins);
                reply = new { AccessToken = "fixture", User = new { Id = "viewer" } };
            }
            else if (path == "/System/Info/Public") reply = new { Id = "same", ServerName = "Cinema", Version = "4.8.0" };
            else if (path.EndsWith("/Views"))
                reply = new { Items = new[] { new { Id = "lib", Name = "Movies", CollectionType = "movies" } }, TotalRecordCount = 1 };
            else if (path.EndsWith("/Items/movie")) reply = new { Id = "movie", Name = "Example", Type = "Movie" };
            else if (path.EndsWith("/movie/PlaybackInfo"))
            {
                if (line == "other" && Volatile.Read(ref fail)) { context.Response.StatusCode = 503; return; }
                if (line == "other" && Volatile.Read(ref hold))
                {
                    waiting.TrySetResult();
                    await release.Task.WaitAsync(TimeSpan.FromSeconds(10));
                }
                // The requested cut is not first on the backup.
                string[] ids = line == "main" ? ["cut"] : ["trailer", "cut"];
                reply = new { PlaySessionId = line, MediaSources = ids.Select(id => new {
                    Id = id, Container = "mp4", Protocol = "File", SupportsDirectPlay = true, RunTimeTicks = 36_000_000_000L }) };
            }
            else if (path == "/Videos/movie/stream.mp4")
            {
                if (request.QueryString["MediaSourceId"] != "cut" || request.QueryString["PlaySessionId"] != line)
                { context.Response.StatusCode = 400; return; }
                await context.Response.OutputStream.WriteAsync(System.Text.Encoding.UTF8.GetBytes(line));
                return;
            }
            else { context.Response.StatusCode = 404; return; }
            context.Response.ContentType = "application/json";
            await context.Response.OutputStream.WriteAsync(JsonSerializer.SerializeToUtf8Bytes(reply));
        }

        var dir = Directory.CreateTempSubdirectory("viora-lines");
        var file = Path.Combine(dir.FullName, "lines.sqlite");
        var serving = Task.WhenAll(serve(primary, stop.Token, c => Respond("main", c)),
            serve(backup, stop.Token, c => Respond("other", c)));
        try
        {
            using var engine = new EngineTrialSession(file, "0.18.0", "Fixture", new MemoryVault());
            using var http = new HttpClient(new HttpClientHandler { UseProxy = false }) { Timeout = TimeSpan.FromSeconds(5) };
            await engine.SignIn(ServerKind.Emby, $"http://127.0.0.1:{mainPort}", "viewer", "test");
            var server = engine.ServerId!;
            using var store = Store.Open(file);
            var record = store.Server(server)!;
            var main = record.Lines.Single() with { LatencyMs = 10 };
            var other = main with { Id = "other", Url = $"http://127.0.0.1:{otherPort}", LatencyMs = 4 };
            store.SaveServer(record with { ActiveLineId = main.Id, Lines = [main, other] });
            var selected = new ServerItem(server, await engine.Item(server, "movie"));
            using var original = await engine.Versions(selected);
            var playing = await engine.Open(original, "cut", 12_345);
            using (var alternate = await engine.Versions(selected, lineId: other.Id))
            {
                var switched = await engine.Open(alternate, playing.Source.Id, playing.StartMs);
                engine.ActivatePlayback(alternate);
                check(switched.Source.Id == "cut" && switched.StartMs == 12_345 && new Uri(switched.Url).Port == otherPort &&
                    await http.GetStringAsync(switched.Url) == "other", "manual line uses the same cut and position with the backup play session");
                check(engine.ServerId == server && engine.Record(server)?.ActiveLineId == main.Id && logins == 1 &&
                    ReferenceEquals(original.Account, alternate.Account) && !ReferenceEquals(original.Transport, alternate.Transport) &&
                    await http.GetStringAsync(playing.Url) == "main", "temporary transport preserves the default login, line and original stream");
                try { await engine.Open(alternate, "missing"); check(false, "missing cut fell back to trailer"); }
                catch (FormException) { }
                Rank(check, engine, store, record, playing, switched);
            }

            Volatile.Write(ref fail, true);
            try { using var failed = await engine.Versions(selected, lineId: other.Id); check(false, "accepted a failed backup"); }
            catch (EngineException.ServerException) { }
            Volatile.Write(ref fail, false);
            Volatile.Write(ref hold, true);
            var pending = engine.Versions(selected, lineId: other.Id);
            try
            {
                await waiting.Task.WaitAsync(TimeSpan.FromSeconds(5));
                store.SaveServer(record with { ActiveLineId = main.Id, Lines = [main] });
            }
            finally { release.TrySetResult(); }
            try { using var stale = await pending; check(false, "accepted a line removed during PlaybackInfo"); }
            catch (FormException) { }
            try { using var removed = await engine.Versions(selected, lineId: other.Id); check(false, "accepted a removed line"); }
            catch (FormException) { }
            var resumed = await engine.Open(original, playing.Source.Id, playing.StartMs);
            check(resumed.Url == playing.Url && await http.GetStringAsync(resumed.Url) == "main" && logins == 1,
                "a 503, a removed line and a late response leave the original account and stream usable");
        }
        finally
        {
            release.TrySetResult();
            stop.Cancel();
            primary.Stop();
            backup.Stop();
            try { await serving; }
            finally { primary.Close(); backup.Close(); dir.Delete(true); }
        }
    }

    private static void Rank(Action<bool, string> check, EngineTrialSession engine, Store store, ServerRecord record,
        TrialPlayback playing, TrialPlayback switched)
    {
        var active = engine.SourcesHere(playing.Session!).Single();
        static MediaStream Track(StreamKind kind, string language, string? title = null) =>
            new(1, null, kind, null, language, title, false, false, null, null, null, null, null, VideoRange.Sdr, null);
        PlayerSource Copy(string id, int width, long rate, VideoRange range, params MediaStream[] tracks) =>
            active with { Source = active.Source with { Id = id, Bitrate = rate,
                Streams = [Track(StreamKind.Video, "") with { Index = 0, Width = width, Range = range }, .. tracks] } };
        PlayerSource[] versions = [
            Copy("uhd", 3840, 8_000_000, VideoRange.Sdr, Track(StreamKind.Audio, "zh", "中英双语")),
            Copy("hdr", 1920, 6_000_000, VideoRange.Hdr10),
            Copy("zh", 1920, 5_000_000, VideoRange.Sdr, Track(StreamKind.Subtitle, "zh-Hans"), Track(StreamKind.Subtitle, "eng") with { Index = 2 }),
            Copy("dual", 1280, 3_000_000, VideoRange.Sdr, Track(StreamKind.Subtitle, "und", "中英双语")),
            Copy("rate", 1920, 18_000_000, VideoRange.Sdr),
        ];
        foreach (var (order, id) in new[] { (SourceOrder.Quality, "uhd"), (SourceOrder.Hdr, "hdr"), (SourceOrder.Bitrate, "rate"),
            (SourceOrder.Subtitle, "zh"), (SourceOrder.Bilingual, "dual") })
        {
            engine.Options.Order = order;
            check(engine.Ranked(versions, null)[0].Source.Id == id && engine.Ranked(versions.Reverse().ToArray(), null)[0].Source.Id == id,
                $"source preference {order} picks {id} independently of response order");
        }

        var spanish = Copy("spanish", 1920, 9_000_000, VideoRange.Sdr, Track(StreamKind.Subtitle, "es", "English/Spanish Bilingual"));
        var chinese = versions[2];
        var dual = Copy("dual-1080p", 1920, 3_000_000, VideoRange.Sdr, Track(StreamKind.Subtitle, "zh", "中英双语"));
        check(PlayerRules.Preference(spanish.Source, SourceOrder.Bilingual) == 1 &&
            PlayerRules.Rank([spanish, chinese], null, SourceOrder.Subtitle)[0] == chinese,
            "a bilingual English/Spanish track gives no evidence of Chinese");
        foreach (var input in new[] { new[] { chinese, dual }, new[] { dual, chinese } })
        {
            var previous = dual.Source with { Id = "previous" };
            var panel = PlayerRules.Rank(input, null, SourceOrder.Bilingual)[0];
            check(panel == dual && PlayerRules.EpisodeSourceId(previous, input, SourceOrder.Bilingual) == panel.Source.Id &&
                PlayerRules.EpisodeSourceId(previous, input, SourceOrder.Subtitle) == chinese.Source.Id,
                "panel, preload and next use the same version preference regardless of source arrival order");
        }

        var peer = active with { ServerId = "peer" };
        var oldMovie = active.Item with { TmdbId = "731", RuntimeMs = 1_800_000 };
        var gone = active.Source with { Id = "gone", RuntimeMs = 1_800_000 };
        var cut = active with { Source = active.Source with { Id = "long", RuntimeMs = 2_600_000 } };
        var same = active with { Source = active.Source with { Id = "similar", RuntimeMs = 1_810_000 } };
        string? Replace(MediaItem fresh, params PlayerSource[] available) =>
            PlayerRules.Replacement(oldMovie, gone, fresh, available, SourceOrder.Quality);
        check(Replace(oldMovie, cut, same) == "similar" && Replace(oldMovie, cut) is null &&
            Replace(oldMovie with { TmdbId = "123" }, same) is null &&
            Replace(oldMovie with { Id = "other" }, same) is null,
            "a vanished automatic version can only be replaced by a fresh matching item with compatible runtime");
        store.SaveServer(record with { Id = peer.ServerId, Lines = [record.Lines.Single() with { LatencyMs = 180 }] });
        engine.Options.Order = SourceOrder.Speed;
        string Winner() => engine.Ranked([peer, active], null)[0].ServerId;
        engine.SampleLine(switched, null);
        check(Winner() == active.ServerId, "a temporary backup's stall does not penalize the main line");
        engine.SampleLine(playing, null);
        check(Winner() == peer.ServerId && engine.Latency(active.ServerId) == 10, "a recent stall changes speed ranking without falsifying RTT");
        engine.SampleLine(switched, 200);
        check(Winner() == peer.ServerId, "a fast backup startup cannot erase a stall recorded on the main line");
        engine.SampleLine(playing, 300);
        check(Winner() == active.ServerId, "a clean startup recovers from one stall");
        engine.SampleLine(playing, 5200);
        check(Winner() == peer.ServerId, "a slow recent startup can outweigh a lower ping");
    }
}
