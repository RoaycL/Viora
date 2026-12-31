using System.Net;
using System.Text.Json;
using uniffi.viora_engine;
using Viora.WinUI.EngineTrial;

// Exercise the Windows playback session, generated bindings and a real index.
// All metadata, searches, episode lists and versions come from three local peers.
internal static class AggregationTest
{
    private sealed class Fixture
    {
        public readonly TaskCompletionSource WaitingC = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource ReleaseC = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int SearchesB;
        public int ProviderSearchesB;
        public int FailuresC;
        public int CalendarRequests, Marked, Schedules;
        public volatile bool ChangedEpisode, ChangedParent, MatureEpisode, HistoryOnly, DelayEpisode, InvalidSchedule;
        public volatile bool RejectC = true;
        public volatile bool RejectSeries, MissingSeason, ExtraCopy, SameEpisode;
        public volatile TaskCompletionSource? HoldEpisodesB;

        public async Task Respond(string name, HttpListenerContext context)
        {
            var request = context.Request;
            await request.InputStream.CopyToAsync(Stream.Null);
            var path = request.Url!.AbsolutePath.Replace("/emby/", "/");
            if (request.QueryString["Filters"] is "IsPlayed" or "IsFavorite" || path.EndsWith("/Items/Resume") ||
                path.EndsWith("/Episodes") || path.EndsWith("/tv/301/season/1")) Interlocked.Increment(ref CalendarRequests);
            var show = "s" + name;
            var conflict = new { Tmdb = name == "B" ? "101" : "100", Imdb = "tt1234567" };
            if (path == "/limited.mp4")
            {
                context.Response.StatusCode = 429;
                context.Response.Headers["Retry-After"] = "30";
                return;
            }
            if (path == "/video.mp4")
            {
                var video = "VIDEO-BYTES-0123456789"u8.ToArray();
                context.Response.ContentType = "video/mp4";
                context.Response.ContentLength64 = video.Length;
                await context.Response.OutputStream.WriteAsync(video);
                return;
            }
            object reply;
            if (path == "/Users/AuthenticateByName") reply = new { AccessToken = "local", User = new { Id = "u" + name } };
            else if (path == "/System/Info/Public") reply = new { Id = name, ServerName = name, Version = "4.8.0" };
            else if (path.EndsWith("/Views"))
                reply = new { Items = new[] { new { Id = "lib", Name = "Library", CollectionType = "mixed" } }, TotalRecordCount = 1 };
            else if (path.EndsWith("/Items/Resume"))
                reply = new { Items = Array.Empty<object>(), TotalRecordCount = 0 };
            else if (path.EndsWith("/tv/301/season/1"))
            {
                Interlocked.Increment(ref Schedules);
                reply = new { episodes = new[] { new { season_number = InvalidSchedule ? 2 : 1,
                    episode_number = 4, name = "Not in the library", air_date = DelayEpisode ? "2026-02-04" : "2026-01-04" } } };
            }
            else if (request.QueryString["Filters"] == "IsPlayed" && name == "A" && HistoryOnly)
                reply = new { Items = new[] { new { Id = "epA1", Type = "Episode", SeriesName = "ExampleSeries", SeriesId = "sA",
                    Name = "Episode 1", ParentIndexNumber = 1, IndexNumber = 1 } }, TotalRecordCount = 1 };
            else if (request.QueryString["Filters"] == "IsPlayed" ||
                (request.QueryString["Filters"] == "IsFavorite" && (name != "A" || HistoryOnly)))
                reply = new { Items = Array.Empty<object>(), TotalRecordCount = 0 };
            else if (path.EndsWith("/Items/epB2"))
                reply = new { Id = "epB2", Name = "Episode 2", Type = "Episode", IndexNumber = ChangedEpisode ? 3 : 2,
                    ParentIndexNumber = 1, SeriesName = "ExampleSeries", SeriesId = "sB",
                    OfficialRating = MatureEpisode ? "TV-MA" : "TV-PG" };
            else if (path.EndsWith("/Items/epA1"))
                reply = new { Id = "epA1", Name = "Episode 1", Type = "Episode", IndexNumber = 1,
                    ParentIndexNumber = 1, SeriesName = "ExampleSeries", SeriesId = "sA" };
            else if (path.EndsWith("/PlayedItems/epA1")) { context.Response.StatusCode = 400; return; }
            else if (path.EndsWith("/PlayedItems/epB2") && request.HttpMethod == "POST")
            {
                Interlocked.Increment(ref Marked);
                reply = new { };
            }
            else if (path.EndsWith("/Items"))
            {
                // Emby retries /Items/{id} with /Items?Ids= on server failure.
                if (RejectSeries && request.QueryString["Ids"] == "sA") { context.Response.StatusCode = 503; return; }
                var term = request.QueryString["SearchTerm"];
                if (name == "B" && term != null) Interlocked.Increment(ref SearchesB);
                if (name == "B" && request.QueryString["AnyProviderIdEquals"] == "tmdb.999")
                    Interlocked.Increment(ref ProviderSearchesB);
                object[] items = [
                    new { Id = show, Type = "Series", Name = "ExampleSeries", ProductionYear = 2025, ProviderIds = new { Tmdb = "301" } },
                    new { Id = "m" + name, Type = "Movie", Name = "ExampleMovie", ProductionYear = 2018, ProviderIds = new { Tmdb = "580" } },
                    new { Id = "r" + name, Type = "Movie", Name = name == "B" ? "Alternate name" : "QuiteDifferent", ProductionYear = 1997, ProviderIds = new { Tmdb = "999" } },
                    new { Id = "f" + name, Type = "Movie", Name = "FailureFixture", ProductionYear = 2001, ProviderIds = new { Tmdb = "382" } },
                    new { Id = "z" + name, Type = "Movie", Name = "Conflict", ProductionYear = 2010, ProviderIds = conflict },
                ];
                if (name == "B" && ExtraCopy)
                    items = [.. items, new { Id = "brokenB", Type = "Movie", Name = "FailureFixture", ProductionYear = 2001, ProviderIds = new { Tmdb = "382" } }];
                var found = term == null ? items : items.Where(x => JsonSerializer.SerializeToElement(x)
                    .GetProperty("Name").GetString()!.Contains(term, StringComparison.OrdinalIgnoreCase)).ToArray();
                reply = new { Items = found, TotalRecordCount = found.Length };
            }
            else if (path.Contains("/search/")) reply = new { results = Array.Empty<object>(), total_results = 0, total_pages = 0 };
            else if (path.EndsWith("/Items/z" + name))
                reply = new
                {
                    Id = "z" + name, Type = "Movie", Name = "Conflict", ProductionYear = 2010, ProviderIds = conflict,
                    UserData = new { PlaybackPositionTicks = name == "B" ? 6_000_000_000L : 3_000_000_000L, Played = false,
                        LastPlayedDate = name == "B" ? "2026-01-02T13:00:00Z" : "2026-01-01T13:00:00Z" }
                };
            else if (path.EndsWith("/Items/" + show))
            {
                if (RejectSeries && name == "A") { context.Response.StatusCode = 503; return; }
                reply = new { Id = show, Type = "Series", Name = "ExampleSeries", ProductionYear = 2025,
                    ProviderIds = new { Tmdb = ChangedParent ? "999" : "301" } };
            }
            else if (path == $"/Shows/{show}/Episodes")
            {
                if (name == "B" && HoldEpisodesB is { } hold) await hold.Task;
                if (name == "A" && MissingSeason) { context.Response.StatusCode = 503; return; }
                int[] numbers = name == "A" ? [1, 3] : name == "B" ? [MissingSeason || SameEpisode ? 1 : 2] : [];
                reply = new
                {
                    Items = numbers.Select(n => new { Id = "ep" + name + n, Name = "Episode " + n, Type = "Episode",
                        IndexNumber = n, ParentIndexNumber = MissingSeason ? 2 : 1, SeriesName = "ExampleSeries", SeriesId = show }),
                    TotalRecordCount = numbers.Length
                };
            }
            else if (path.EndsWith("/PlaybackInfo"))
            {
                if (path.EndsWith("/brokenB/PlaybackInfo")) { context.Response.StatusCode = 503; return; }
                if (path.EndsWith("/mC/PlaybackInfo"))
                {
                    WaitingC.TrySetResult();
                    await ReleaseC.Task;
                }
                if (RejectC && path.EndsWith("/fC/PlaybackInfo"))
                {
                    context.Response.StatusCode = 503;
                    Interlocked.Increment(ref FailuresC);
                    return;
                }
                reply = new { PlaySessionId = "ps" + name, MediaSources = new[] { new {
                    Id = "v" + name, Container = "mp4", Protocol = "File", SupportsDirectPlay = true, RunTimeTicks = 36_000_000_000L } } };
            }
            else
            {
                context.Response.StatusCode = 404;
                return;
            }
            var data = JsonSerializer.SerializeToUtf8Bytes(reply);
            context.Response.ContentType = "application/json";
            context.Response.ContentLength64 = data.Length;
            await context.Response.OutputStream.WriteAsync(data);
        }
    }

    public static async Task Run(Action<bool, string> check, Func<(HttpListener Listener, int Port)> listen,
        Func<HttpListener, CancellationToken, Func<HttpListenerContext, Task>, Task> serve)
    {
        using var stop = new CancellationTokenSource();
        var dir = Directory.CreateTempSubdirectory("viora-aggregate");
        var file = Path.Combine(dir.FullName, "fixture.sqlite");
        var fixture = new Fixture();
        var servers = new List<HttpListener>();
        var tasks = new List<Task>();
        try
        {
            using var trial = new EngineTrialSession(file, "0.18.0", "Fixture", new MemoryVault());
            var ids = new Dictionary<string, string>();
            foreach (var name in new[] { "C", "B", "A" })
            {
                var (http, port) = listen();
                servers.Add(http);
                tasks.Add(serve(http, stop.Token, context => fixture.Respond(name, context)));
                var url = $"http://127.0.0.1:{port}";
                await trial.SignIn(ServerKind.Emby, url, "user" + name, "test");
                ids[name] = trial.ServerId!;
                if (name == "A") trial.Settings.Tmdb = new TmdbSettings("fixture", false, url);
            }

            var (a, b, c) = (ids["A"], ids["B"], ids["C"]);
            var series = (await trial.Search("ExampleSeries")).Single();
            var copies = await trial.CopiesOf(series, true, "301", null);
            var library = (await Task.WhenAll(copies.Select(t => trial.EpisodesOf(t)))).SelectMany(t => t).ToArray();
            var details = PlayerRules.SeasonEpisodes([], library, 1);
            check(library.Length == 3 && details.Select(e => e.Number).SequenceEqual([1, 2, 3]),
                "details combine three episodes across both libraries without duplicating the home copy");
            var ep = library.Single(i => i.Id == "epA1");
            var otherEpisode = library.Single(i => i.Id == "epB2");
            CalendarTest.Run(check, ep);
            var calendar = await trial.TrackingCalendar(true);
            var episode = calendar.Rows.Single(r => r.Number == 2).Copies.Single();
            check(calendar.Series == 1 && calendar.Rows.Length == 4 && episode.Show.Server == b && fixture.Schedules == 1 &&
                calendar.Rows.Single(r => r.Number == 4).State(new DateOnly(2026, 1, 5)) == "已播未入库",
                "A's favorite includes B's indexed episodes and a single schedule without inventing availability");
            var calls = fixture.CalendarRequests;
            check((await trial.TrackingCalendar(false)).Rows.Length == 4 && calls == fixture.CalendarRequests,
                "calendar reads saved episode sources and dates without a network call");
            fixture.HistoryOnly = fixture.DelayEpisode = true;
            var delayed = await trial.TrackingCalendar(true);
            check(delayed.Rows.Single(r => r.Number == 4).State(new DateOnly(2026, 1, 5)) == "待播" &&
                delayed.Rows.Length == 4 && fixture.Schedules == 2,
                "a history-only series follows an explicit schedule update even before the metadata TTL");
            fixture.InvalidSchedule = true;
            fixture.DelayEpisode = false;
            var rejected = await trial.TrackingCalendar(true);
            check(rejected.Missed > 0 && rejected.Rows.Single(r => r.Number == 4).Air == new DateOnly(2026, 2, 4),
                "a wrong-season reply reports a partial refresh and preserves the confirmed postponement");
            fixture.ChangedEpisode = true;
            check(await trial.MarkCalendar([episode], default) == 0 && fixture.Marked == 0,
                "calendar refuses to mark a reused episode ID after confirmation");
            fixture.ChangedEpisode = false;
            fixture.ChangedParent = true;
            check(await trial.MarkCalendar([episode], default) == 0 && fixture.Marked == 0,
                "rebuilding the library cannot redirect confirmed marks to a different show with identical item IDs");
            fixture.ChangedParent = false;
            var stale = episode with { Show = episode.Show with { Owner = "changed" } };
            var failedCopy = rejected.Rows.Single(r => r.Number == 1).Copies.Single();
            var marked = await trial.MarkCalendar([stale, failedCopy, episode], default);
            var reopened = await trial.TrackingCalendar(false);
            check(marked == 1 && fixture.Marked == 1 && reopened.Rows.Single(r => r.Number == 1).Pending &&
                !reopened.Rows.Single(r => r.Number == 2).Pending,
                "calendar ignores a changed account, keeps failed writes pending and reopens with the confirmed result");
            fixture.HistoryOnly = fixture.InvalidSchedule = false;
            trial.SaveMark(a, ep, new ManualMark(null, 90_000, null));
            check(trial.Mark(b, otherEpisode).IntroEndMs == 90_000, "an indexed series ID shares the season mark across servers");
            trial.SaveMark(b, otherEpisode, new ManualMark());
            check(trial.Mark(a, ep).IsEmpty && trial.MarkCount == 0, "both copies edit the same season mark");
            using var info = await trial.Versions(new ServerItem(a, ep));
            var stream = await trial.Open(info);
            var limited = stream with
            {
                Url = servers.Last().Prefixes.Single() + "limited.mp4",
                Headers = new Dictionary<string, string> { ["X-Fixture"] = "relay" },
            };
            using (var http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) })
            using (var response = await http.GetAsync(await info.TranscodeAddress(limited)))
                check((int)response.StatusCode == 429 && info.RetrySeconds(stream.Url, true) > 0 &&
                    info.RetrySeconds(stream.Url, false) == 0, "a transcoded relay reports its own cooldown without blocking the direct source");
            var queue = await trial.PlaybackQueue(stream);
            check(queue.Items.Select(e => e.Item.Id).SequenceEqual(["epA1", "epB2", "epA3"]) && queue.Next?.Is(b, "epB2") == true,
                "player queues B's missing episode before A's third episode");
            var middle = queue.At(queue.Next!);
            check(middle?.Previous?.Is(a, ep.Id) == true && middle.Next?.Is(a, "epA3") == true &&
                queue.At(queue.Next! with { Owner = "changed" }) is null, "queue navigation keeps item and owner on a server handoff");
            var missingId = queue.Next! with { Item = queue.Next.Item with { TmdbId = null } };
            QueueEpisode Copy(string name) => missingId with
            {
                ServerId = name, Item = missingId.Item with { TmdbId = name },
            };
            var conflictQueue = new EpisodeQueue(queue.Current, [missingId, Copy("100"), Copy("101")], b);
            check(conflictQueue.Next is null && conflictQueue.AfterGap is not null && conflictQueue.Items.Length == 2,
                "an ID-less preferred episode cannot hide conflict between two explicit IDs (shown once)");
            var homeNext = queue.Current with { Item = queue.Current.Item with { Id = "epA2own", EpisodeNumber = 2, TmdbId = "own2" } };
            var foreignNow = queue.Current with { ServerId = "z", Item = queue.Current.Item with { Id = "z1" } };
            var foreignNext = foreignNow with { Item = foreignNow.Item with { Id = "z2", EpisodeNumber = 2, TmdbId = "other2" } };
            var own = new EpisodeQueue(queue.Current, [foreignNext, homeNext, foreignNow], null, incomplete: true);
            check(own.Items.Length == 2 && own.Next == homeNext && own.AfterGap is null,
                "this server's episode wins over a contradicting copy elsewhere: one row per episode, auto-play continues");
            var duplicate = homeNext with { ServerId = "another", Owner = "alternate", Item = homeNext.Item with { Id = "another2" } };
            var disputed = new EpisodeQueue(queue.Current, [duplicate, homeNext,
                foreignNow with { Item = foreignNow.Item with { TmdbId = "different" } },
                queue.Current with { Item = queue.Current.Item with { TmdbId = queue.Current.Item.TmdbId ?? "original" } }], duplicate.ServerId);
            check(disputed.Next == homeNext && disputed.CopiesFor(homeNext).SequenceEqual([homeNext]),
                "a disputed current episode restricts the next slot to its matching local file even with a preferred peer");
            var alternates = new EpisodeQueue(queue.Current, [duplicate, homeNext], duplicate.ServerId);
            check(alternates.Items.Length == 2 && alternates.Next == duplicate &&
                alternates.CopiesFor(duplicate).SequenceEqual([duplicate, homeNext]) && own.CopiesFor(homeNext).SequenceEqual([homeNext]),
                "a missing preferred copy leaves the matching local file available but never a contradictory file");
            check(alternates.IsNext(a, homeNext.Item.Id, _ => true) && !alternates.IsNext(duplicate.ServerId, duplicate.Item.Id, row => row.Owner != duplicate.Owner),
                "a fallback episode can carry subtitle off only while the account-bound copy is valid");
            trial.SetAggregate(b, false);
            var gap = await trial.PlaybackQueue(stream);
            check(gap.Next == null && gap.AfterGap?.Is(a, "epA3") == true, "an excluded library leaves a gap and cannot trigger an automatic jump");
            trial.SetAggregate(b, true);
            var empty = await trial.DiscoverSources(stream);
            check(empty.Options.Length == 0 && empty.Missed.Length == 0, "an absent alternate episode is a successful empty result");
            check(PlayerRules.OncePerTitle(new ServerItem[] { new(a, ep), new(b, ep with { SeriesId = "remake", Year = 2001, Id = "remake1" }) }).Count == 2,
                "homonymous series stay separate in continue watching");

            fixture.MissingSeason = true;
            var incomplete = await trial.PlaybackQueue(stream);
            check(incomplete.Incomplete && incomplete.AfterGap?.Season == 2 && incomplete.Next is null,
                "a failed first-season request cannot turn the next season into the next episode");

            // Downloads omit S1E3. The presence of S2E1 on disk cannot establish a season boundary.
            var downloads = trial.Downloads(Path.Combine(dir.FullName, "downloads"));
            try
            {
                var request = new PlaybackRequest(servers.Last().Prefixes.Single() + "video.mp4", []);
                MediaItem[] selected = [ep, ep with { Id = "epA2", EpisodeNumber = 2, OfficialRating = "TV-MA" },
                    ep with { Id = "epA21", SeasonNumber = 2 }];
                foreach (var item in selected)
                    await downloads.Add(a, queue.Current.Owner, item, stream.Source with { ItemId = item.Id }, request);
                await downloads.Add(b, queue.Next!.Owner, otherEpisode, stream.Source with { ItemId = otherEpisode.Id }, request);
                for (var i = 0; i < 100 && downloads.Entries().Any(d => d.State != DownloadState.Done); i++)
                    await Task.Delay(50);
                TrialPlayback Local(string id) => EngineTrialSession.Offline(
                    downloads.Entries().Single(d => d.Item.Id == id && d.State == DownloadState.Done));
                var localNext = Local("epB2");
                check(await trial.LocalPlayback(new(b, otherEpisode with { EpisodeNumber = 8 }), null, null) is null &&
                    await trial.LocalPlayback(new(b, otherEpisode with { SeriesId = "different" }), null, null) is null &&
                    await trial.LocalPlayback(new(b, otherEpisode with { SeasonNumber = null }), null, null) is { Offline: true } &&
                    await trial.LocalPlayback(new(b, otherEpisode), null, null, localNext.Download) is { Offline: true },
                    "an old download with a reused item ID cannot replace a different episode, while sparse and manual copies still play");
                check(trial.VerifiedNext(queue, stream, localNext) &&
                    !trial.VerifiedNext(queue, stream, EngineTrialSession.Offline(localNext.Download! with { Account = "other" })) &&
                    !trial.VerifiedNext(queue, stream, EngineTrialSession.Offline(localNext.Download! with
                        { Item = localNext.Item with { EpisodeNumber = 3 } })),
                    "subtitle off follows a verified downloaded next episode, never a reused ID or another account");
                var firstLocal = await trial.PlaybackQueue(Local("epA1"));
                var lastLocal = await trial.PlaybackQueue(Local("epA2"));
                check(firstLocal.Incomplete && firstLocal.Next?.Number == 2 &&
                    lastLocal.Incomplete && lastLocal.Next is null && lastLocal.AfterGap?.Season == 2,
                    "offline fallback continues adjacent downloads but cannot infer the last episode of a season");
                fixture.MissingSeason = false;
                var refreshed = await trial.PlaybackQueue(Local("epA1"), previous: firstLocal);
                check(!refreshed.Incomplete && refreshed.AfterGap?.Number == 3,
                    "a local file uses the complete episode list again when the server recovers");
                downloads.RecordProgress(b, "epB2", queue.Next!.Owner, 30_000, false);
                var resume = (await trial.TrackingCalendar(false)).Rows.Single(r => r.Number == 2).Copies.Single(c => c.Show.Server == b);
                check(resume.Item.UserData?.PositionMs == 30_000 && await trial.MarkCalendar([resume], default) == 1 &&
                    (await trial.TrackingCalendar(false)).Rows.SelectMany(r => r.Copies)
                        .Single(c => c.Item.Id == "epB2").Item.UserData?.Played == true &&
                    downloads.Entries().Single(e => e.Item.Id == "epB2").Played,
                    "marking seen supersedes earlier download progress in both the calendar and the local player");
                trial.Settings.EnableParental(12, "1234", false);
                try
                {
                    var kids = await trial.TrackingCalendar(true);
                    var safe = kids.Rows.SelectMany(r => r.Copies).Single(c => c.Item.Id == "epB2");
                    fixture.MatureEpisode = true;
                    check(!(await trial.TrackingCalendar(false)).Rows.SelectMany(r => r.Copies).Any(c => c.Item.Id == "epA2") &&
                        await trial.MarkCalendar([safe], default) == 0 && fixture.Marked == 2,
                        "a restricted download stays hidden and refreshing an episode's rating prevents a stale mark");
                }
                finally { fixture.MatureEpisode = false; trial.Settings.DisableParental("1234"); }
            }
            finally { trial.CloseDownloads(); }
            check((await trial.PlaybackQueue(stream)).Next?.Is(b, "epB2") == true, "the missing season is recoverable");

            // A slow library must not hold back this server's own episodes in 选集.
            fixture.HoldEpisodesB = new(TaskCreationOptions.RunContinuationsAsynchronously);
            var first = new TaskCompletionSource<EpisodeQueue>(TaskCreationOptions.RunContinuationsAsynchronously);
            var slow = trial.PlaybackQueue(stream, early: q => first.TrySetResult(q));
            var shown = await first.Task.WaitAsync(TimeSpan.FromSeconds(5));
            check(!slow.IsCompleted && shown.Incomplete && shown.Next is null &&
                shown.Items.Select(e => e.Item.Id).SequenceEqual(["epA1", "epA3"]),
                "own episodes show before a slow library answers, without a next episode across the gap");
            fixture.HoldEpisodesB.TrySetResult();
            fixture.HoldEpisodesB = null;
            var whole = await slow;
            check(!whole.Incomplete && whole.Next?.Is(b, "epB2") == true, "the slow library's episode joins the queue when it answers");

            var groups = await trial.SearchEverywhere("Conflict");
            check(groups.Count == 2 && groups.Any(g => g.Copies.Length == 2 && g.Copies.All(x => x.Item.TmdbId == "100")),
                "a shared IMDb cannot bridge conflicting TMDB IDs in global search");
            var title = (await trial.Search("Conflict")).Single(t => t.ServerId == a);
            var matches = await trial.CopiesOf(title, false, null, null);
            check(matches.Count == 2 && matches.All(x => x.Item.TmdbId == "100"), "detail agrees with search when provider IDs conflict");
            var va = (await trial.SourcesOf(a, title.Item)).Single();
            var vb = (await trial.SourcesOf(b, await trial.Item(b, "zB"))).Single();
            var vc = (await trial.SourcesOf(c, await trial.Item(c, "zC"))).Single();
            check(vb.Item.UserData?.PositionMs == 600_000 && trial.ResumeAt([va, vb], va) == 0 && trial.ResumeAt([va, vb, vc], va) == 300_000,
                "the later bookmark on the wrong movie cannot replace a matching five-minute resume");

            var movie = (await trial.Search("ExampleMovie")).Single();
            var alias = (await trial.Search("QuiteDifferent")).Single();
            var failed = (await trial.Search("FailureFixture")).Single();
            using var mv = await trial.Versions(movie);
            var playback = await trial.Open(mv);
            var receivedB = new TaskCompletionSource<SourceBatch>(TaskCreationOptions.RunContinuationsAsynchronously);
            var discovering = trial.DiscoverSources(playback, batch =>
            {
                if (batch.Options.Any(o => o.ServerId == b)) receivedB.TrySetResult(batch);
            });
            try
            {
                await Task.WhenAll(fixture.WaitingC.Task, receivedB.Task).WaitAsync(TimeSpan.FromSeconds(5));
                check(!discovering.IsCompleted && (await receivedB.Task).Options.All(o => o.ServerId != c),
                    "B is usable while C is still holding its response");
            }
            finally { fixture.ReleaseC.TrySetResult(); }
            var all = await discovering;
            check(all.Missed.Length == 0 && all.Options.Length == 2 && all.Options.Any(o => o.ServerId == c),
                "C is appended after release without dropping B");
            var active = trial.SourcesHere(mv).Single();
            var peer = all.Options.Single(o => o.ServerId == b);
            trial.Options.Order = SourceOrder.Quality;
            trial.RememberServer(movie.Item with { Id = "old", Year = 1940, TmdbId = "991" }, a);
            check(trial.Ranked([active, peer], b)[0].ServerId == b, "a homonymous remake cannot influence the preferred source");
            trial.RememberServer(movie.Item, a);
            check(trial.Ranked([active, peer], b)[0].ServerId == a, "remembered server still wins for the same title");
            trial.Options.Order = SourceOrder.Server;
            trial.Options.PinnedServer = b;
            check(trial.Ranked([active, peer], a)[0].ServerId == b, "the explicit pin outranks a remembered server");

            using var version = await trial.Versions(alias);
            var aliasPlayback = await trial.Open(version);
            var renamed = await trial.DiscoverSources(aliasPlayback);
            check(renamed.Options.Any(o => o.ServerId == b && o.Item.Name == "Alternate name") &&
                (await trial.CopiesOf(alias, false, "999", null)).Any(x => x.ServerId == b),
                "the player's direct ID lookup finds the translated copy shown on detail");
            trial.SetSearchEnabled(b, false);
            check(!(await trial.SearchEverywhere("Conflict")).SelectMany(g => g.Copies).Any(x => x.ServerId == b)
                && !(await trial.SearchEverywhere("C")).SelectMany(g => g.Copies).Any(x => x.ServerId == b)
                && (await trial.DiscoverSources(playback)).Options.Any(o => o.ServerId == b),
                "excluding B from live and single-letter search preserves playback aggregation");
            trial.SetSearchEnabled(b, true);
            trial.SetAggregate(b, false);
            check((await trial.SearchEverywhere("Conflict")).SelectMany(g => g.Copies).Any(x => x.ServerId == b)
                && !(await trial.DiscoverSources(playback)).Options.Any(o => o.ServerId == b),
                "a searchable library can independently opt out of playback aggregation");
            trial.SetAggregate(b, true);
            await trial.SetIndexed(b, false);
            var before = Volatile.Read(ref fixture.SearchesB);
            check((await trial.DiscoverSources(playback)).Options.Any(o => o.ServerId == b)
                && Volatile.Read(ref fixture.SearchesB) > before && (await trial.CopiesOf(movie, false, "580", null)).Any(x => x.ServerId == b),
                "disabling the local index still allows live search for playback and detail");

            var previousQueries = Volatile.Read(ref fixture.ProviderSearchesB);
            var byId = await trial.DiscoverSources(aliasPlayback);
            check(byId.Options.Any(o => o.ServerId == b && o.Item.Id == "rB") && Volatile.Read(ref fixture.ProviderSearchesB) == previousQueries + 1,
                "a live provider ID query recovers a translated film outside the index");

            using var more = await trial.Versions(failed);
            var recovery = await trial.Open(more);
            var partial = await trial.DiscoverSources(recovery);
            check(Volatile.Read(ref fixture.FailuresC) > 0 && partial.Options.Single().ServerId == b && partial.Missed.SequenceEqual([c]),
                "a 503 is distinguishable from an empty list and does not hide a healthy server");
            fixture.RejectC = false;
            before = Volatile.Read(ref fixture.SearchesB);
            var retry = await trial.DiscoverSources(recovery, retry: partial);
            check(retry.Missed.Length == 0 && retry.Options.Select(o => o.ServerId).ToHashSet().SetEquals([b, c])
                && Volatile.Read(ref fixture.SearchesB) == before, "retry polls only failed servers and keeps earlier versions");

            fixture.ExtraCopy = true;
            var mixed = await trial.DiscoverSources(recovery);
            check(mixed.Missed.SequenceEqual([b]) && mixed.Options.Any(o => o.Item.Id == "fB"),
                "a broken second copy on B cannot discard its working first version");
            fixture.ExtraCopy = false;
            await trial.SetIndexed(a, false);
            fixture.RejectSeries = true;
            var lookup = new SourceSearch(trial, stream);
            await lookup.Completion;
            check(lookup.Current.RetryAll, "an unavailable parent series requires retrying discovery, not just one server");
            fixture.RejectSeries = false;
            fixture.SameEpisode = true;
            var restored = new SourceSearch(trial, stream, lookup.Current);
            await restored.Completion;
            check(!restored.Current.RetryAll && restored.Current.Options.Any(o => o.ServerId == b && o.Item.Id == "epB1"),
                "retry after a parent metadata failure reaches previously unqueried libraries");

            using var store = Store.Open(file);
            var record = store.Server(a)!;
            var chosen = record.Lines.First() with { LatencyMs = null };
            var backup = chosen with { Id = "backup", Name = "backup", Url = "http://127.0.0.1:55999", LatencyMs = 9 };
            store.SaveServer(record with { ActiveLineId = chosen.Id, Lines = [chosen, backup] });
            check(VioraEngineMethods.BestLine(store.Server(a)!)?.Id == chosen.Id && trial.Latency(a) == null,
                "the active line cannot borrow an unused backup's nine-millisecond latency");
        }
        finally
        {
            fixture.ReleaseC.TrySetResult();
            stop.Cancel();
            foreach (var server in servers) server.Stop();
            try { await Task.WhenAll(tasks); }
            finally
            {
                foreach (var server in servers) server.Close();
                dir.Delete(true);
            }
        }
    }
}
