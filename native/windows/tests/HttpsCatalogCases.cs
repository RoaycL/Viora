using Microsoft.AspNetCore.Http;
using System;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Client = Viora.WinUI.ProviderDiscovery.HttpsProvider;
using Reason = Viora.WinUI.ProviderDiscovery.HttpsProvider.Reason;

internal static class HttpsCatalogCases
{
    private const string MainUser = "fixture-user-tv";
    private const string Server = "fixture-server-tv";
    private const string Parent = "films";
    private const string OrdinaryView = """{"Id":"films","Name":"测试电影"}""";
    private const string First = """
        {"Id":"film-decoy-a","Name":"夜航","Type":"Movie"},
        {"Id":"film-decoy-b","Name":"星图","Type":"Movie","BackdropImageTags":["second-wide"]}
        """;
    private const string Last = """{"Id":"film-tv","Name":"夜航","Type":"Movie","ParentId":"films","ImageTags":{"Primary":"owned-poster"},"BackdropImageTags":["owned-wide"]}""";

    private static string ViewReply(string views = OrdinaryView, int total = 1, string user = MainUser) =>
        $$"""{"UserId":"{{user}}","ServerId":"{{Server}}","StartIndex":0,"TotalRecordCount":{{total}},"Items":[{{views}}]}""";

    private static string Page(int offset, int total, string rows, string user = MainUser) =>
        $$"""{"UserId":"{{user}}","ServerId":"{{Server}}","ParentId":"{{Parent}}","StartIndex":{{offset}},"TotalRecordCount":{{total}},"Items":[{{rows}}]}""";

    // Assert the planner's exact wire contract, including stable fields and no auth query.
    private static string Items(int provider, string prefix, int offset, string user = MainUser) =>
        prefix + $"/Users/{user}/Items?ParentId=films&Recursive=true&IncludeItemTypes=Movie,Series" +
        $"&StartIndex={offset}&Limit=100&EnableTotalRecordCount=true&SortBy=DateCreated,SortName&SortOrder=Descending" +
        "&Fields=ProductionYear,PremiereDate,ProviderIds,Overview,Genres,CommunityRating," +
        "OfficialRating,DateCreated,ChildCount,OriginalTitle,CriticRating,UserData" +
        (provider == 1 ? ",UserDataPlayCount,UserDataLastPlayedDate" : "") +
        "&EnableImageTypes=Primary,Backdrop,Thumb,Logo&ImageTypeLimit=1";

    internal static void ExpectWindow(Fixture server, int provider, string prefix, string token, bool artwork = false, bool homeOnly = false, Action? onRetiredHomePointer = null,
        bool homeDetailPlay = false, Func<HttpContext, Task>? holdHomeMetadata = null)
    {
        string product = provider == 1 ? "Emby Server" : "Jellyfin Server";
        server.Expect(provider, prefix + "/System/Info/Public", JsonSerializer.Serialize(new { Id = Server, ProductName = product }));
        server.Expect(provider, prefix + "/Users/AuthenticateByName",
            JsonSerializer.Serialize(new { ServerId = Server, User = new { Id = MainUser }, AccessToken = token }));
        server.Expect(provider, prefix + $"/Users/{MainUser}/Views", ViewReply(), token);
        server.Expect(provider, Items(provider, prefix, 0), Page(0, 3, First), token);
        server.Expect(provider, Items(provider, prefix, 2), Page(2, 3, Last), token);
        if (artwork || homeOnly)
        {
            // Generated 32x18, flat blue and teal halves; no real catalog or borrowed art.
            byte[] owned = Convert.FromBase64String(
                "/9j/4AAQSkZJRgABAQAAAQABAAD/2wBDAAUDBAQEAwUEBAQFBQUGBwwIBwcHBw8LCwkMEQ8SEhEPERETFhwXExQaFRERGCEYGh0d" +
                "Hx8fExciJCIeJBweHx7/2wBDAQUFBQcGBw4ICA4eFBEUHh4eHh4eHh4eHh4eHh4eHh4eHh4eHh4eHh4eHh4eHh4eHh4eHh4eHh4e" +
                "Hh4eHh4eHh7/wAARCAASACADASIAAhEBAxEB/8QAHwAAAQUBAQEBAQEAAAAAAAAAAAECAwQFBgcICQoL/8QAtRAAAgEDAwIEAwUF" +
                "BAQAAAF9AQIDAAQRBRIhMUEGE1FhByJxFDKBkaEII0KxwRVS0fAkM2JyggkKFhcYGRolJicoKSo0NTY3ODk6Q0RFRkdISUpTVFVW" +
                "V1hZWmNkZWZnaGlqc3R1dnd4eXqDhIWGh4iJipKTlJWWl5iZmqKjpKWmp6ipqrKztLW2t7i5usLDxMXGx8jJytLT1NXW19jZ2uHi" +
                "4+Tl5ufo6erx8vP09fb3+Pn6/8QAHwEAAwEBAQEBAQEBAQAAAAAAAAECAwQFBgcICQoL/8QAtREAAgECBAQDBAcFBAQAAQJ3AAEC" +
                "AxEEBSExBhJBUQdhcRMiMoEIFEKRobHBCSMzUvAVYnLRChYkNOEl8RcYGRomJygpKjU2Nzg5OkNERUZHSElKU1RVVldYWVpjZGVm" +
                "Z2hpanN0dXZ3eHl6goOEhYaHiImKkpOUlZaXmJmaoqOkpaanqKmqsrO0tba3uLm6wsPExcbHyMnK0tPU1dbX2Nna4uPk5ebn6Onq" +
                "8vP09fb3+Pn6/9oADAMBAAIRAxEAPwDzWiiiv1U/Oj0eiiivyo+UPOKKKK/VT6s9Hooor8qPlD//2Q==");
            string backdrop = prefix + "/Items/film-tv/Images/Backdrop/0?MaxWidth=1920&MaxHeight=1080&Format=Jpg";
            server.Expect(provider, backdrop, "", token, raw: owned, contentType: "image/jpeg");
            if (homeOnly && !homeDetailPlay)
            {
                server.Expect(provider, backdrop, "", token, raw: owned, contentType: "image/jpeg");
                if (onRetiredHomePointer is not null)
                    server.Expect(provider, backdrop, "", token, raw: owned, contentType: "image/jpeg", hold: async ctx =>
                    {
                        try { await Task.Delay(TimeSpan.FromSeconds(3), ctx.RequestAborted); }
                        catch (OperationCanceledException) when (ctx.RequestAborted.IsCancellationRequested)
                        {
                            onRetiredHomePointer();
                        }
                    });
            }
        }
        // Read-only Home still allows neither metadata nor Range. Each
        // explicit play case expects one metadata request, then the Range
        // fallback can handle that player's lifetime. The route queue is FIFO.
        if (!homeOnly || homeDetailPlay) ExpectFixturePlaybackInfo(server, provider, prefix, token, holdHomeMetadata);
    }

    internal static void ExpectFixturePlaybackInfo(Fixture server, int provider, string prefix, string token,
        Func<HttpContext, Task>? hold = null)
    {
        server.Expect(provider, prefix + "/Items/film-tv/PlaybackInfo?UserId=fixture-user-tv&IsPlayback=false&AutoOpenLiveStream=false",
            """
            {"PlaySessionId":"fixture-session-tv","ItemId":"film-tv","MediaSources":[
              {"Id":"clip-other","Container":"mp4","Protocol":"Http","SupportsDirectPlay":false},
              {"Id":"clip-tv","Container":"mp4","Protocol":"File","SupportsDirectPlay":true,
               "MediaStreams":[{"Type":"Video","Codec":"h264"},{"Type":"Audio","Codec":"aac"}]}]}
            """, token, hold: hold, postBody: """{"UserId":"fixture-user-tv"}""");
    }

    internal static async Task Run(Fixture server, Fixture alternate, X509Certificate2 root)
    {
        string token = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
        string secondaryToken = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
        async Task Reject(Func<Task> call, Reason reason)
        {
            try { await call(); }
            catch (Client.Failure ex) when (ex.Code == reason)
            {
                Check(ex.InnerException is null && !ex.ToString().Contains(token) && !ex.ToString().Contains(secondaryToken));
                return;
            }
            throw new InvalidOperationException($"Expected catalog rejection: {reason}");
        }

        async Task<Client.Account> Login(Client client, int provider, string prefix, string user = MainUser)
        {
            string product = provider == 1 ? "Emby Server" : "Jellyfin Server";
            server.Expect(provider, prefix + "/System/Info/Public", JsonSerializer.Serialize(new { Id = Server, ProductName = product }));
            var probe = await client.DiscoverAsync();
            var body = new { ServerId = Server, User = new { Id = user, Name = "fixture-user" }, AccessToken = user == MainUser ? token : secondaryToken };
            server.Expect(provider, prefix + "/Users/AuthenticateByName", JsonSerializer.Serialize(body));
            return await client.LoginAsync(probe);
        }

        async Task<Client.CatalogView> Show(Client client, Client.Account account, int provider, string prefix)
        {
            server.Expect(provider, prefix + $"/Users/{account.UserId}/Views", ViewReply(user: account.UserId), account.UserId == MainUser ? token : secondaryToken);
            return (await client.ListCatalogViewsAsync(account)).Single();
        }

        foreach (int provider in new[] { 1, 2 })
        {
            string prefix = provider == 1 ? "/fixture/emby" : "/fixture";
            using var client = new Client(server.Origin + "/fixture", provider, server.Port, root);
            using var other = new Client(alternate.Origin + "/fixture", provider, alternate.Port, root);
            var account = await Login(client, provider, prefix);
            var view = await Show(client, account, provider, prefix);
            Check(view.Label == "测试电影");
            await Reject(() => other.ListCatalogItemsAsync(account, view), Reason.Stale);
            await Reject(() => client.ListCatalogItemsAsync(account, new Client.CatalogView("films", view.Label)), Reason.Stale);
            server.Expect(provider, Items(provider, prefix, 0), Page(0, 3, First), token);
            server.Expect(provider, Items(provider, prefix, 2), Page(2, 3, Last), token, chunked: true);
            var rows = await client.ListCatalogItemsAsync(account, view);
            Check(rows.Count == 3 && rows[0].Label == "夜航" && rows[2].Label == "夜航");
            Check(rows.All(row => client.OwnsCatalogEntry(account, row)));
            server.Verify(); // no PlaybackInfo/Range was issued by browse
            alternate.Verify();

            var poster = Client.HomeArtworkRole.Poster;
            var backdrop = Client.HomeArtworkRole.Backdrop;
            Check(await client.ReadHomeArtworkAsync(account, rows[0], poster) is null);
            await Reject(() => other.ReadHomeArtworkAsync(account, rows[2], poster), Reason.Stale);
            string posterPath = prefix + "/Items/film-tv/Images/Primary?MaxWidth=660&MaxHeight=990&Format=Jpg";
            string backdropPath = prefix + "/Items/film-tv/Images/Backdrop/0?MaxWidth=1920&MaxHeight=1080&Format=Jpg";
            // Envelope bytes exercise transport only, not a decoded image.
            byte[] jpegEnvelope = [0xFF, 0xD8, 0x01, 0xFF, 0xD9];
            server.Expect(provider, posterPath, "", token, raw: jpegEnvelope, contentType: "image/jpeg");
            Check((await client.ReadHomeArtworkAsync(account, rows[2], poster))?.SequenceEqual(jpegEnvelope) == true);
            server.Expect(provider, backdropPath, "", token, status: 404);
            Check(await client.ReadHomeArtworkAsync(account, rows[2], backdrop) is null);
            server.Expect(provider, posterPath, "", token, raw: jpegEnvelope);
            await Reject(() => client.ReadHomeArtworkAsync(account, rows[2], poster), Reason.InvalidResponse);
            server.Expect(provider, posterPath, "", token, status: 302, location: alternate.Origin + "/never");
            await Reject(() => client.ReadHomeArtworkAsync(account, rows[2], poster), Reason.Redirect);
            server.Expect(provider, posterPath, "", token, raw: new byte[2 * 1024 * 1024 + 1], contentType: "image/jpeg",
                chunked: true);
            await Reject(() => client.ReadHomeArtworkAsync(account, rows[2], poster), Reason.InvalidResponse);
            server.Verify();
            alternate.Verify();

            // Hold the active 401 across changes of selection. Superseded and
            // cancelled waiters must never reach the server; a late 401 must
            // not retire the same authenticated account now serving newer art.
            var seen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            server.Expect(provider, posterPath, "", token, status: 401, beforeReply: async _ =>
            {
                seen.TrySetResult();
                await release.Task.WaitAsync(TimeSpan.FromSeconds(4));
            });
            var obsolete = client.ReadHomeArtworkAsync(account, rows[2], poster);
            try
            {
                await seen.Task.WaitAsync(TimeSpan.FromSeconds(2));
                using var stop = new CancellationTokenSource();
                var cancelled = client.ReadHomeArtworkAsync(account, rows[2], backdrop, stop.Token);
                stop.Cancel();
                try
                {
                    await cancelled.WaitAsync(TimeSpan.FromSeconds(1));
                    throw new InvalidOperationException("Cancelled artwork waiter returned a result.");
                }
                catch (OperationCanceledException ex) when (ex.CancellationToken == stop.Token) { }

                var superseded = client.ReadHomeArtworkAsync(account, rows[2], backdrop);
                var last = client.ReadHomeArtworkAsync(account, rows[1], backdrop);
                await Reject(() => superseded.WaitAsync(TimeSpan.FromSeconds(1)), Reason.Stale);
                Check(!last.IsCompleted);
                string lastPath = backdropPath.Replace("film-tv", "film-decoy-b");
                server.Expect(provider, lastPath, "", token, raw: jpegEnvelope, contentType: "image/jpeg");
                release.SetResult();
                await Reject(() => obsolete, Reason.Stale);
                Check((await last)?.SequenceEqual(jpegEnvelope) == true);
                server.Verify();
                alternate.Verify();
            }
            finally { release.TrySetResult(); }

            // Optional fixture-only exact sample admission. Browse completed above;
            // only this explicit typed call issues metadata, never a media request.
            const string metadataPath = "/Items/film-tv/PlaybackInfo?UserId=fixture-user-tv&IsPlayback=false&AutoOpenLiveStream=false";
            const string mediaSource = """
                {"Id":"clip-tv","Container":"mp4","Protocol":"File","SupportsDirectPlay":true,
                 "MediaStreams":[{"Type":"Video","Codec":"h264"},{"Type":"Audio","Codec":"aac"}]}
                """;
            string firstChoice = mediaSource.Replace("clip-tv", "clip-other");
            string Metadata(string sources) =>
                $$"""{"PlaySessionId":"fixture-session-tv","ItemId":"film-tv","UserId":"fixture-user-tv","MediaSources":[{{sources}}]}""";
            await Reject(() => Task.FromResult(client.OfferCatalogVersion(account, rows[0])), Reason.UnsupportedSource);
            await Reject(() => Task.FromResult(client.OfferCatalogVersion(account,
                new Client.CatalogEntry(view, "film-tv", "夜航", "Movie"))), Reason.Stale);
            var version = client.OfferCatalogVersion(account, rows[2]);
            Check(client.CanOfferCatalogVersion(account, rows[2]) &&
                !client.CanOfferCatalogVersion(account, rows[0]) &&
                !client.CanOfferCatalogVersion(account, rows[1]) &&
                !client.CanOfferCatalogVersion(account, new Client.CatalogEntry(view, "film-tv", "夜航", "Movie")));
            server.Verify(); // Neither availability nor offering is a network operation.
            await Reject(() => client.OpenCatalogPlaybackAsync(account, new Client.CatalogVersion(rows[2])), Reason.Stale);
            server.Expect(provider, prefix + metadataPath, Metadata(firstChoice), token, postBody: """{"UserId":"fixture-user-tv"}""");
            await Reject(() => client.OpenCatalogPlaybackAsync(account, version), Reason.SourceUnavailable);
            server.Expect(provider, prefix + metadataPath, Metadata(firstChoice + "," + mediaSource), token,
                postBody: """{"UserId":"fixture-user-tv"}""");
            var playback = await client.OpenCatalogPlaybackAsync(account, version);
            Check(playback.Matches("film-tv", "clip-tv", "fixture-session-tv") &&
                client.CanOfferCatalogVersion(account, rows[2]) && !client.CanOfferCatalogVersion(account, rows[0]) &&
                client.OwnsPlayback(account, playback));
            client.DismissCatalogVersion(account, version);
            Check(!client.OwnsPlayback(account, playback));
            var newer = await Show(client, account, provider, prefix);
            Check(!ReferenceEquals(view, newer) && !client.OwnsPlayback(account, playback) &&
                !client.CanOfferCatalogVersion(account, rows[2]));
            await Reject(() => client.ListCatalogItemsAsync(account, view), Reason.Stale);
            await Reject(() => client.OpenCatalogPlaybackAsync(account, version), Reason.Stale);
            server.Verify();
            alternate.Verify();
        }

        using var api = new Client(server.Origin + "/fixture", 2, server.Port, root);
        const string p = "/fixture";
        var active = await Login(api, 2, p);
        var library = await Show(api, active, 2, p);
        server.Expect(2, Items(2, p, 0), Page(0, 1, Last), token);
        var previous = (await api.ListCatalogItemsAsync(active, library)).Single();
        foreach (string body in new[]
        {
            Page(0, 3, Last), // repeated StartIndex
            Page(2, 4, Last), // changing total
            Page(2, 3, Last.Replace("film-tv", "film-decoy-a")), // repeated item
            Page(2, 3, Last, "other"), // changed account scope
            Page(2, 3, Last.Replace(Parent, "other")),
            Page(2, 3, Last.Replace("夜航", token)),
            Page(2, 3, Last.Replace("\"Type\":\"Movie\"", "\"Type\":\"Movie\",\"Type\":\"Series\"")),
            Page(2, 3, Last.Replace("\"Type\":\"Movie\"", "\"Type\":\"Movie\",\"UserData\":{\"UserId\":\"other\"}")),
            Page(2, 3, ""), // zero-row later page
            Page(2, 3, Last).Replace("\"StartIndex\":2,", ""), // missing explicit offset
        })
        {
            server.Expect(2, Items(2, p, 0), Page(0, 3, First), token);
            server.Expect(2, Items(2, p, 2), body, token);
            await Reject(() => api.ListCatalogItemsAsync(active, library), Reason.InvalidResponse);
            Check(!api.OwnsCatalogEntry(active, previous));
            server.Verify(); // rejected without re-fetching, fallback, or publication
        }
        server.Expect(2, Items(2, p, 0), Page(0, 3, First), token);
        server.Expect(2, Items(2, p, 2), Page(2, 3, Last), token, status: 503);
        await Reject(() => api.ListCatalogItemsAsync(active, library), Reason.Unavailable);
        server.Expect(2, Items(2, p, 0), Page(0, 1, Last).PadRight(256 * 1024 + 1), token, chunked: true);
        await Reject(() => api.ListCatalogItemsAsync(active, library), Reason.InvalidResponse);
        server.Expect(2, Items(2, p, 0), Page(0, 1001, Last), token);
        await Reject(() => api.ListCatalogItemsAsync(active, library), Reason.InvalidResponse);
        server.Expect(2, Items(2, p, 0), Page(0, 101,
            string.Join(',', Enumerable.Range(0, 101).Select(i => Last.Replace("film-tv", $"item-{i}")))), token);
        await Reject(() => api.ListCatalogItemsAsync(active, library), Reason.InvalidResponse);
        // Total byte and short-page budgets are independent of Rust's per-page
        // row cap. There is no 9th request after eight exact 256 KiB pages.
        for (int i = 0; i < 8; i++)
            server.Expect(2, Items(2, p, i), Page(i, 9, Last.Replace("film-tv", $"item-{i}").Replace("夜航", "label")).PadRight(256 * 1024),
                token, chunked: i % 2 == 0);
        await Reject(() => api.ListCatalogItemsAsync(active, library), Reason.InvalidResponse);
        for (int i = 0; i < 20; i++)
            server.Expect(2, Items(2, p, i), Page(i, 21, Last.Replace("film-tv", $"item-{i}")), token);
        await Reject(() => api.ListCatalogItemsAsync(active, library), Reason.InvalidResponse);
        server.Verify();

        // TV's modified-UTF logical row accounting: 256 * (6 length bytes +
        // 6 id + 1001 ASCII title + 6 surrogate pair + 5 type) == 256 KiB.
        foreach (bool oneExtra in new[] { false, true })
        {
            string title = new string('a', 1001) + "🎬";
            for (int offset = 0; offset < 256; offset += 100)
            {
                string rows = string.Join(',', Enumerable.Range(offset, Math.Min(100, 256 - offset)).Select(i =>
                    JsonSerializer.Serialize(new { Id = $"id{i:D4}", Name = oneExtra && i == 255 ? title + "b" : title, Type = "Movie" })));
                server.Expect(2, Items(2, p, offset), Page(offset, 256, rows), token);
            }
            if (oneExtra) await Reject(() => api.ListCatalogItemsAsync(active, library), Reason.InvalidResponse);
            else Check((await api.ListCatalogItemsAsync(active, library)).Count == 256);
            server.Verify();
        }

        server.Expect(2, Items(2, p, 0), Page(0, 0, ""), token);
        Check((await api.ListCatalogItemsAsync(active, library)).Count == 0);
        server.Verify();

        async Task<(Task Task, TaskCompletionSource Release)> Hold(CancellationToken cancel = default)
        {
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            server.Expect(2, Items(2, p, 0), Page(0, 3, First), token, hold: ctx =>
            {
                started.SetResult();
                return release.Task.WaitAsync(ctx.RequestAborted);
            });
            var work = api.ListCatalogItemsAsync(active, library, cancel);
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            return (work, release);
        }

        using (var cancel = new CancellationTokenSource())
        {
            var stopped = await Hold(cancel.Token);
            cancel.Cancel();
            try { await stopped.Task; Check(false); }
            catch (OperationCanceledException ex) when (ex.CancellationToken == cancel.Token) { }
            stopped.Release.TrySetResult();
            Check(!api.OwnsCatalogEntry(active, previous));
            server.Verify();
        }

        var older = await Hold();
        server.Expect(2, Items(2, p, 0), Page(0, 1, Last), token);
        var fresh = (await api.ListCatalogItemsAsync(active, library)).Single();
        older.Release.SetResult();
        await Reject(() => older.Task, Reason.Stale);
        Check(api.OwnsCatalogEntry(active, fresh));
        server.Verify();

        var stalePage = await Hold();
        var second = await Login(api, 2, p, "fixture-other");
        var secondLibrary = await Show(api, second, 2, p);
        stalePage.Release.SetResult();
        await Reject(() => stalePage.Task, Reason.Stale);
        await Reject(() => api.ListCatalogItemsAsync(second, library), Reason.Stale);
        server.Expect(2, Items(2, p, 0, "fixture-other"), Page(0, 1, Last, "fixture-other"), secondaryToken);
        var otherRow = (await api.ListCatalogItemsAsync(second, secondLibrary)).Single();
        await Reject(() => Task.FromResult(api.OfferCatalogVersion(second, otherRow)), Reason.UnsupportedSource);
        await Reject(() => Task.FromResult(api.OfferCatalogVersion(second, previous)), Reason.Stale);

        server.Expect(2, p + "/Users/fixture-other/Views", ViewReply(user: "wrong"), secondaryToken);
        await Reject(() => api.ListCatalogViewsAsync(second), Reason.InvalidResponse);
        Check(!api.OwnsCatalogEntry(second, otherRow));
        await Reject(() => api.ListCatalogItemsAsync(second, secondLibrary), Reason.Stale);
        server.Verify();
        alternate.Verify();
        Console.WriteLine("viora_https_catalog=passed");
    }

    private static void Check(bool ok)
    {
        if (!ok) throw new InvalidOperationException("Synthetic HTTPS catalog contract failed.");
    }
}
