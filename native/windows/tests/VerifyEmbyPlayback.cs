#!/usr/bin/env dotnet
#:include EmbyPlaybackFixtureClient.cs
#:include ProviderLoopbackFixture.cs
#:include ProviderHandoff.cs
#:include ../ProviderDiscovery.cs
#:include ../SeekPosition.cs
#:include ../ProviderPreview.cs
#:include ../CatalogPreview.cs
#:include ../ProviderPlaybackInfo.cs
#:property PublishAot=false
using System.Net;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Runtime.InteropServices;
using Viora.WinUI;
using Client = Viora.WinUI.EmbyPlaybackFixtureClient;

bool serve = args is [_, _, "--serve"] or [_, _, "--serve", "saved" or "zero" or "unavailable" or "out-of-range"];
bool windowSmoke = args is [_, _, "--window", _];
bool handoff = args is [_, _, "--handoff", "emulator-5580" or "emulator-5582"];
if (args.Length != 2 && !serve && !windowSmoke && !handoff)
    throw new ArgumentException("Pass the Rust core and synthetic MP4 paths; optionally --serve [saved|zero|unavailable|out-of-range] or --window <absolute Debug exe> or --handoff <emulator-5580|emulator-5582> (CI only).");
string library = Path.GetFullPath(args[0]);
NativeLibrary.SetDllImportResolver(typeof(Client).Assembly, (name, _, _) =>
    name == "viora_core" ? NativeLibrary.Load(library) : IntPtr.Zero);

var clip = File.ReadAllBytes(args[1]);
Check(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(clip)).Equals(
    "16b7614123344644d1f37a71d4b3f3333ae9d950d508c99599e6459ecfaabf54",
    StringComparison.OrdinalIgnoreCase), "Unexpected test clip");
if (handoff)
{
    await ProviderHandoff.RunAsync(clip, args[3]);
    return;
}
if (windowSmoke)
{
    string app = args[3];
    if (!Path.IsPathFullyQualified(app) || Path.GetFileName(app) != "Viora.Native.Windows.exe" || !File.Exists(app))
        throw new ArgumentException("Supply the absolute path to the unpacked Debug Viora app.");
    // A Release (or stale Debug) build would ignore the smoke flag and open the normal user profile.
    using (var assembly = new PEReader(File.OpenRead(Path.ChangeExtension(app, ".dll"))))
    {
        var metadata = assembly.GetMetadataReader();
        if (!metadata.MethodDefinitions.Any(id =>
                metadata.StringComparer.Equals(metadata.GetMethodDefinition(id).Name, "RunCatalogSmoke")))
            throw new ArgumentException("This app lacks the catalog smoke entry point. Build the current Debug project first.");
    }
    foreach (string resumeCase in new[] { "saved", "zero", "unavailable", "out-of-range" })
    {
        using var resumeFixture = new ProviderLoopbackFixture(clip, previewResume: resumeCase);
        foreach (string provider in new[] { "emby", "jellyfin" })
        {
            using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(app)
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                WorkingDirectory = Path.GetDirectoryName(app)!,
                Environment =
                {
                    ["VIORA_DEBUG_CATALOG"] = "1",
                    ["VIORA_DEBUG_PROVIDER"] = $"{provider}:{resumeFixture.BaseUri.Port}",
                    ["VIORA_DEBUG_CATALOG_SMOKE"] = "1",
                    ["VIORA_DEBUG_EXPECTED_RESUME"] = resumeCase,
                },
            }) ?? throw new InvalidOperationException("WinUI process did not launch.");
            var output = process.StandardOutput.ReadToEndAsync();
            var errors = process.StandardError.ReadToEndAsync();
            try { await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(40)); }
            catch (TimeoutException)
            {
                if (!process.HasExited) process.Kill();
                throw new TimeoutException($"WinUI {provider}/{resumeCase} app did not exit after smoke. Interactive desktop/runtime may be unavailable.");
            }
            string result = await output;
            string detail = await errors;
            Console.WriteLine($"WinUI {provider}/{resumeCase} [exit={process.ExitCode}]: {result.Trim()}");
            if (process.ExitCode != 0 || !result.Contains($"VIORA_WINUI_RESUME: {resumeCase} (", StringComparison.Ordinal) ||
                !result.Contains("VIORA_WINUI_STOP: ", StringComparison.Ordinal) ||
                (resumeCase == "saved" && !result.Contains("VIORA_WINUI_WINDOW_KEYS: ", StringComparison.Ordinal)) ||
                ((resumeCase is "saved" or "zero") != result.Contains("VIORA_WINUI_REOPEN: ", StringComparison.Ordinal)) ||
                ((resumeCase == "saved" && provider == "emby") != result.Contains("VIORA_WINUI_HISTORY: ", StringComparison.Ordinal)) ||
                result.Split('\n').Count(line => line.TrimEnd('\r') ==
                    "VIORA_WINUI_FAVORITES_DETAIL: exact movie and series, native dismissal and original card focus verified.") !=
                    (resumeCase == "saved" && provider == "emby" ? 1 : 0) ||
                !result.Split('\n').Any(line =>
                    line.TrimEnd('\r') == "VIORA_WINUI_SMOKE: catalog rows, player HWND, decoded frame, and return focus verified."))
                throw new InvalidOperationException($"WinUI {provider}/{resumeCase} window smoke failed.\n{detail}");
        }
        bool valid = resumeCase is "saved" or "zero";
        Check(resumeFixture.ProgressReads == (valid ? 5 : 2) &&
            resumeFixture.ResumeFeedReads == (resumeCase == "saved" ? 2 : 0) &&
            resumeFixture.PlayedFeedReads == (resumeCase == "saved" ? 1 : 0) &&
            (resumeCase == "saved" ? resumeFixture.FavoriteOffsets.SequenceEqual([0, 1]) :
                resumeFixture.FavoriteOffsets.IsEmpty) &&
            resumeFixture.FixtureStopAttempts.Count == (valid ? 2 : 0) && resumeFixture.Stops.IsEmpty,
            $"WinUI {resumeCase} smoke had unexpected progress or stop attempts.");
    }
    return;
}
using var server = new ProviderLoopbackFixture(clip, previewResume: serve && args.Length == 4 ? args[3] : null);
if (serve)
{
    Console.WriteLine($"Debug shell: VIORA_DEBUG_CATALOG=1 and VIORA_DEBUG_PROVIDER=emby:{server.BaseUri.Port} or jellyfin:{server.BaseUri.Port}. Press Enter to stop.");
    Console.ReadLine();
    Console.WriteLine($"Fixture progress reads={server.ProgressReads}; stop attempts={server.FixtureStopAttempts.Count + server.Stops.Count}");
    return;
}

foreach (string provider in new[] { "emby", "jellyfin" })
{
    var rows = await ProviderPreview.LoadAsync($"{provider}:{server.BaseUri.Port}", default);
    Check(rows.Select(item => item.Id).SequenceEqual(new[] { "a", "b", "c" }) &&
        rows.Where(ProviderPreview.CanPlay).Single() == rows[0], "Debug shell did not bind its playable movie");
    var sample = await ProviderPreview.ReadSampleAsync(rows[0], default);
    Check(sample.Bytes.SequenceEqual(clip) && sample.ResumeTicks == (provider == "emby" ? 600_000_000L : 0),
        "Debug shell received wrong media or associated progress");
    await ProviderDiscovery.ListFixtureViewsAsync(rows[0].Library.Owner, TimeSpan.FromSeconds(5), default);
    try
    {
        await ProviderPreview.ReadSampleAsync(rows[0], default);
        throw new InvalidOperationException("Debug shell accepted an expired catalog row");
    }
    catch (InvalidDataException) { }
}
Check(ProviderPreview.StopPosition(0, 500, 0, true) == 0 &&
    ProviderPreview.StopPosition(0, 500, 250, true) is null &&
    ProviderPreview.StopPosition(1_660_000, 500, 250, true) == 166 &&
    ProviderPreview.StopPosition(-1, 500, 0, true) is null &&
    ProviderPreview.StopPosition(5_000_000, 500, 0, true) is null &&
    ProviderPreview.StopPosition(0, 500, 0, false) is null,
    "Close sampling must preserve a confirmed zero and rewinds, not teardown zero or invalid positions.");
foreach (string invalid in new[] { "http://example.invalid/", "emby:0", "emby:65536", "jellyfin:80", "jellyfin:1234/other", "plex:8080" })
{
    try
    {
        await ProviderPreview.LoadAsync(invalid, default);
        throw new InvalidOperationException("Debug shell accepted an invalid endpoint");
    }
    catch (InvalidDataException) { }
}
using (var corrupt = new ProviderLoopbackFixture(new byte[clip.Length]))
{
    var rows = await ProviderPreview.LoadAsync($"emby:{corrupt.BaseUri.Port}", default);
    try
    {
        await ProviderPreview.ReadSampleAsync(rows[0], default);
        throw new InvalidOperationException("Debug shell passed a substituted clip to the player");
    }
    catch (InvalidDataException) { }
}
foreach (string resumeCase in new[] { "saved", "zero", "unavailable" })
{
    using var resumeFixture = new ProviderLoopbackFixture(clip, previewResume: resumeCase);
    foreach (string provider in new[] { "emby", "jellyfin" })
    {
        var rows = await ProviderPreview.LoadAsync($"{provider}:{resumeFixture.BaseUri.Port}", default);
        var sample = await ProviderPreview.ReadSampleAsync(rows.Single(ProviderPreview.CanPlay), default);
        long expected = resumeCase switch { "saved" => 2_500_000, "zero" => 0, _ => -1 };
        Check(sample.Bytes.SequenceEqual(clip) && sample.ResumeTicks == expected,
            $"Debug shell {provider}/{resumeCase} did not distinguish observed progress from unavailable.");
    }
    Check(resumeFixture.ProgressReads == 2 && resumeFixture.FixtureStopAttempts.IsEmpty && resumeFixture.Stops.IsEmpty,
        $"Debug shell {resumeCase} verification must only read progress.");
}
using (var history = new ProviderLoopbackFixture(clip, previewResume: "saved"))
{
    string endpoint = $"emby:{history.BaseUri.Port}";
    var rows = await ProviderPreview.LoadAsync(endpoint, default);
    var initial = await ProviderPreview.ReadSampleAsync(rows.Single(ProviderPreview.CanPlay), default);
    Check(initial.ResumeTicks == 2_500_000 &&
        (await ProviderPreview.ReportStopAsync(initial.Ticket!, 167)).Response == ProviderDiscovery.StopResult.Confirmed,
        "History fixture did not record the rewind.");

    var feeds = await ProviderPreview.LoadHistoryAsync(endpoint, default);
    var entry = feeds.Resume.Items!.Single();
    Check(feeds.Played.Items is [{ Id: "b", Year: 2025 }, { Id: "ep2", SeriesName: "剧集" }] &&
        history.LoginCount == 2 && history.PlayedFeedReads == 1 &&
        entry.PositionMs == 167 && ProviderPreview.CanResume(entry) &&
        history.ResumeFeedReads == 1 && history.PlaybackInfoReads == 1 && history.ProgressReads == 1,
        "Opening History must only read the saved entry, without additional media requests.");

    history.ReturnForeignUser = true;
    try
    {
        await ProviderPreview.ReadResumeSampleAsync(endpoint, entry, default);
        throw new InvalidOperationException("History accepted a different user on re-login.");
    }
    catch (UnauthorizedAccessException) { }
    history.ReturnForeignUser = false;
    Check(history.ResumeFeedReads == 1 && history.PlayedFeedReads == 1, "History tried to read a foreign feed.");

    history.ResumeFeedReplies.Enqueue((200, """{"TotalRecordCount":0,"Items":[]}"""));
    try
    {
        await ProviderPreview.ReadResumeSampleAsync(endpoint, entry, default);
        throw new InvalidOperationException("A removed history entry still played.");
    }
    catch (InvalidDataException) { }
    history.HideCatalogMovie = true;
    try
    {
        await ProviderPreview.ReadResumeSampleAsync(endpoint, entry, default);
        throw new InvalidOperationException("The resume feed bypassed the current catalog.");
    }
    catch (InvalidDataException) { }
    history.HideCatalogMovie = false;
    Check(history.PlaybackInfoReads == 1, "An invalid history selection issued a playback ticket.");

    var reopened = await ProviderPreview.ReadResumeSampleAsync(endpoint, entry with { PositionMs = 250 }, default);
    Check(reopened.ResumeTicks == 1_670_000 && reopened.Bytes.SequenceEqual(clip) &&
        reopened.Ticket is { Version: "second", Session: "visit-return" } &&
        history.PlaybackInfoReads == 2 && history.ProgressReads == 2 && history.FixtureStopAttempts.Count == 1,
        "History reused a stale bookmark, account, ticket or stop.");
    Console.WriteLine("Windows preview History: reauthenticated and resolved the 167 ms rewind; foreign user, removed row and missing catalog movie rejected.");
}
using (var recent = new ProviderLoopbackFixture(clip))
{
    string endpoint = $"emby:{recent.BaseUri.Port}";
    const string resume = """
        {"TotalRecordCount":1,"Items":[{"Id":"a","Type":"Movie","Name":"First","RunTimeTicks":5000000,
            "UserData":{"Played":false,"PlaybackPositionTicks":1250000}}]}
        """;
    async Task<ProviderPreview.History> ReadHistory(string body, int status = 200, int resumeStatus = 200)
    {
        int logins = recent.LoginCount;
        recent.ResumeFeedReplies.Enqueue((resumeStatus, resume));
        recent.PlayedFeedReplies.Enqueue((status, body));
        var history = await ProviderPreview.LoadHistoryAsync(endpoint, default);
        Check(recent.LoginCount == logins + 1 && recent.ResumeFeedReads == recent.LoginCount &&
            recent.PlayedFeedReads == recent.LoginCount, "History needs one login and one read per section.");
        return history;
    }

    const string page = """
        {"TotalRecordCount":11,"Items":[
            {"Id":"a","Type":"Movie","Name":"First","ProviderIds":{"Tmdb":"1","Imdb":"2"},"UserData":{"Played":true,"PlaybackPositionTicks":0}},
            {"Id":"b","Type":"Movie","Name":"Copy","ProviderIds":{"tmdb":"1","Imdb":"3"},"UserData":{"Played":true}},
            {"Id":"c","Type":"Movie","Name":"First","ProviderIds":{"Tmdb":"","imdb":"2","Tvdb":"4"},"UserData":{"Played":true}},
            {"Id":"d","Type":"Movie","Name":"Copy","ProviderIds":{"Imdb":"2"},"UserData":{"Played":true}},
            {"Id":"e","Type":"Movie","Name":"Original","ProviderIds":{"tvdb":"4"},"UserData":{"Played":true}},
            {"Id":"f","Type":"Movie","Name":"Copy","ProviderIds":{"Tvdb":"4"},"UserData":{"Played":true}},
            {"Id":"g","Type":"Movie","Name":"第 Ａ 集！","ProductionYear":2025,"UserData":{"Played":true}},
            {"Id":"h","Type":"Movie","Name":"第a集","ProductionYear":2025,"UserData":{"Played":true}},
            {"Id":"i","Type":"Movie","Name":"第a集","ProductionYear":2024,"UserData":{"Played":true}},
            {"Id":"ep2","Type":"Episode","Name":"B","SeriesId":"s1","SeriesName":"","UserData":{"Played":true}},
            {"Id":"ep1","Type":"Episode","Name":"A","SeriesId":"s1","UserData":{"Played":true}}
        ]}
        """;
    var both = await ReadHistory(page);
    Check(both.Resume.Items is [{ Id: "a", PositionMs: 125 }] &&
        both.Played.Items is [{ Id: "a" }, { Id: "c" }, { Id: "e" }, { Id: "g" }, { Id: "i" }, { Id: "ep2" }],
        "History combined feeds or changed provider precedence, exact year or series order.");
    const string empty = """{"TotalRecordCount":0,"Items":[]}""";
    Check((await ReadHistory(empty)).Played.Items is { Count: 0 }, "Confirmed empty was lost.");
    var playedDown = await ReadHistory(empty, 503);
    var resumeDown = await ReadHistory(page, resumeStatus: 503);
    Check(playedDown.Resume.Items is [{ Id: "a" }] && playedDown.Played is (ProviderDiscovery.Result.Unavailable, null) &&
        resumeDown.Resume is (ProviderDiscovery.Result.Unavailable, null) && resumeDown.Played.Items?.Count == 6,
        "Failure in one section changed the other section or looked empty.");

    static string Many(int count) => System.Text.Json.JsonSerializer.Serialize(new
    {
        TotalRecordCount = 80,
        Items = Enumerable.Range(0, count).Select(n => new { Id = $"film-{n}", Type = "Movie", Name = $"Film {n}",
            UserData = new { Played = true, PlaybackPositionTicks = 0 } }),
    });
    string limit = Many(60).PadRight(256 * 1024);
    Check((await ReadHistory(limit)).Played.Items is { Count: 60 }, "Lost exact row or byte limit.");
    foreach (string invalid in new[]
    {
        Many(61), limit + " ", """{"TotalRecordCount":1,"Items":[]}""",
        """{"TotalRecordCount":0,"UserId":"fixture-other-id","Items":[]}""",
        page.Replace("\"Played\":true", "\"Played\":false"),
        page.Replace("\"Played\":true", "\"NoFlag\":true"),
        page.Replace("\"Played\":true", "\"UserId\":\"fixture-other-id\",\"Played\":true"),
        page.Replace("\"Id\":\"b\"", "\"Id\":\"a\""),
        page.Replace("\"SeriesId\"", "\"Invalid\""),
        page.Replace("\"ProductionYear\":2025", "\"ProductionYear\":1.5"),
        page.Replace("\"Tmdb\":\"1\"", "\"Tmdb\":\"1\",\"tmdb\":\"2\""),
    })
    {
        var invalidSection = await ReadHistory(invalid);
        Check(invalidSection.Played is (ProviderDiscovery.Result.InvalidResponse, null) &&
            invalidSection.Resume.Items is [{ Id: "a" }], "Incomplete played section leaked partial rows.");
    }
    try
    {
        await ReadHistory(empty, 401);
        throw new InvalidOperationException("History ignored expired authentication.");
    }
    catch (UnauthorizedAccessException) { }
    recent.ReturnForeignUser = true;
    int reads = recent.PlayedFeedReads;
    try
    {
        await ProviderPreview.LoadHistoryAsync(endpoint, default);
        throw new InvalidOperationException("History accepted a different login identity.");
    }
    catch (UnauthorizedAccessException) { }
    Check(recent.PlayedFeedReads == reads && recent.ResumeFeedReads == reads &&
        recent.PlaybackInfoReads == 0 && recent.ProgressReads == 0 && recent.FixtureStopAttempts.IsEmpty,
        "Rendering history issued playback requests, a foreign read or a write.");
    Console.WriteLine("Windows History: Resume first, Recently Played deduped, partial failure preserved, no extra playback requests.");
}
using (var favorites = new ProviderLoopbackFixture(clip))
{
    string endpoint = $"emby:{favorites.BaseUri.Port}";
    static string Favorite(int i) =>
        $$$"""{"Id":"v{{{i}}}","Name":"Title {{{i}}}","Type":"Movie","UserData":{"IsFavorite":true}}""";
    static string PageOf(int total, params string[] rows) =>
        $$"""{"TotalRecordCount":{{total}},"Items":[{{string.Join(",", rows)}}]}""";
    async Task CheckFailure(ProviderDiscovery.Result reason)
    {
        var failed = await ProviderPreview.LoadFavoritesAsync(endpoint, default);
        Check(failed.Result == reason && failed.Items is null && favorites.FavoriteReplies.IsEmpty,
            "Invalid Favorites exposed an incomplete collection or lost the failure reason.");
    }

    var favoriteShelf = await ProviderPreview.LoadFavoritesAsync(endpoint, default);
    Check(favoriteShelf.Items is [{ Id: "fav1", Year: 2025 }, { Id: "fav3", Type: "Series" }] &&
        favorites.FavoriteOffsets.SequenceEqual([0, 1]) && favorites.LoginCount == 1,
        "Short pages must group copies across offsets without dropping the same-ID series.");

    const string aliases = """
        {"TotalRecordCount":7,"Items":[
          {"Id":"a","Type":"Movie","Name":"Film","ProviderIds":{"Tmdb":"1","Imdb":"aa"},"UserData":{"IsFavorite":true}},
          {"Id":"b","Type":"Movie","Name":"Film","ProviderIds":{"Tmdb":"2","Imdb":"aa"},"UserData":{"IsFavorite":true}},
          {"Id":"c","Type":"Movie","Name":"Copy","ProviderIds":{"imdb":"aa"},"UserData":{"IsFavorite":true}},
          {"Id":"d","Type":"Series","Name":"Ｔest 第一季","ProductionYear":2025,"UserData":{"IsFavorite":true}},
          {"Id":"e","Type":"Series","Name":"Test (2024)","ProductionYear":2024,"UserData":{"IsFavorite":true}},
          {"Id":"f","Type":"Series","Name":"Test season 2","ProductionYear":2030,"UserData":{"IsFavorite":true}},
          {"Id":"g","Type":"Series","Name":"Test","UserData":{"IsFavorite":true}}
        ]}
        """;
    favorites.FavoriteReplies.Enqueue((200, aliases, false));
    Check((await ProviderPreview.LoadFavoritesAsync(endpoint, default)).Items is
        [{ Id: "a" }, { Id: "b" }, { Id: "d" }, { Id: "f" }], "Favorite alias precedence or year fallback drifted.");

    string first = PageOf(2, Favorite(1));
    string last = PageOf(2, Favorite(2));
    foreach (string malformed in new[] {
        first, PageOf(2), PageOf(3, Favorite(2)), last.Replace("\"Items\":", "\"StartIndex\":0,\"Items\":"),
        last.Replace("\"IsFavorite\":true", "\"IsFavorite\":false"),
        last.Replace("\"IsFavorite\":true", "\"IsFavorite\":true,\"IsFavorite\":true"),
        last.Replace("\"IsFavorite\"", "\"Played\""), last.Replace("\"Movie\"", "\"Episode\""),
        last.Replace("\"UserData\":{", "\"UserData\":{\"UserId\":\"other\","),
        last.Replace("\"Items\":", "\"UserId\":\"guest\",\"Items\":"),
        last.Replace("\"Type\":", "\"UserId\":\"guest\",\"Type\":"),
        last.PadRight(256 * 1024 + 1),
    })
    {
        favorites.FavoriteReplies.Enqueue((200, first, false));
        favorites.FavoriteReplies.Enqueue((200, malformed, false));
        await CheckFailure(ProviderDiscovery.Result.InvalidResponse);
    }

    favorites.FavoriteReplies.Enqueue((200, first, false));
    favorites.FavoriteReplies.Enqueue((503, "", false));
    await CheckFailure(ProviderDiscovery.Result.Unavailable);
    favorites.FavoriteReplies.Enqueue((200, PageOf(0), false));
    Check((await ProviderPreview.LoadFavoritesAsync(endpoint, default)).Items is { Count: 0 } &&
        favorites.FavoriteOffsets.TakeLast(3).SequenceEqual([0, 1, 0]), "No clean restart after page two failed.");

    favorites.FavoriteReplies.Enqueue((200, PageOf(101, Enumerable.Range(0, 101).Select(Favorite).ToArray()), false));
    await CheckFailure(ProviderDiscovery.Result.InvalidResponse);
    for (int i = 0; i < 10; i++)
        favorites.FavoriteReplies.Enqueue((200, PageOf(11, Favorite(i)), false));
    await CheckFailure(ProviderDiscovery.Result.InvalidResponse);
    for (int i = 0; i < 10; i++)
        favorites.FavoriteReplies.Enqueue((200, PageOf(1000, Enumerable.Range(i * 100, 100)
            .Select(Favorite).ToArray()).PadRight(256 * 1024), false));
    Check((await ProviderPreview.LoadFavoritesAsync(endpoint, default)).Items is { Count: 1000 } all &&
        all[^1].Id == "v999", "Favorites truncated or grouped pages independently at the exact limits.");
    favorites.FavoriteReplies.Enqueue((200, PageOf(1001, Favorite(0)), false));
    await CheckFailure(ProviderDiscovery.Result.InvalidResponse);

    // Three modest HTTP pages can still exceed the single compact Rust grouping limit.
    for (int i = 0; i < 3; i++)
        favorites.FavoriteReplies.Enqueue((200, PageOf(300, Enumerable.Range(i * 100, 100)
            .Select(n => Favorite(n).Replace("Title", new string('x', 900))).ToArray()), false));
    await CheckFailure(ProviderDiscovery.Result.InvalidResponse);

    // A cancelled old generation must not fill a newer, genuinely empty page.
    using var cancel = new CancellationTokenSource();
    favorites.FavoriteReplies.Enqueue((200, first, false));
    favorites.FavoriteReplies.Enqueue((200, last, true));
    var pending = ProviderPreview.LoadFavoritesAsync(endpoint, cancel.Token);
    try
    {
        await favorites.FavoriteEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cancel.Cancel();
        favorites.FavoriteReplies.Enqueue((200, PageOf(0), false));
        Check((await ProviderPreview.LoadFavoritesAsync(endpoint, default)).Items is { Count: 0 },
            "Reopening Favorites was blocked by the old generation.");
        await pending;
        throw new InvalidOperationException("Cancelled Favorites published stale rows.");
    }
    catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
    finally { favorites.ReleaseFavorite.TrySetResult(); }

    int previousReads = favorites.FavoriteOffsets.Count;
    favorites.ReturnForeignUser = true;
    try
    {
        await ProviderPreview.LoadFavoritesAsync(endpoint, default);
        throw new InvalidOperationException("Foreign login was trusted by Favorites.");
    }
    catch (UnauthorizedAccessException) { }
    Check(favorites.FavoriteOffsets.Count == previousReads && favorites.PlaybackInfoReads == 0 &&
        favorites.ResumeFeedReads == 0 && favorites.PlayedFeedReads == 0 && favorites.ProgressReads == 0 &&
        favorites.FixtureStopAttempts.IsEmpty, "Favorites accessed foreign data or triggered playback traffic.");
    Console.WriteLine("Windows Favorites: scoped complete pages, Rust grouping, cancellation and read-only access verified.");
}
using (var changing = new ProviderLoopbackFixture(clip, previewResume: "pause"))
{
    var rows = await ProviderPreview.LoadAsync($"jellyfin:{changing.BaseUri.Port}", default);
    var pendingSample = ProviderPreview.ReadSampleAsync(rows.Single(ProviderPreview.CanPlay), default);
    try
    {
        await changing.ProgressEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var refreshed = await ProviderDiscovery.ListFixtureViewsAsync(rows[0].Library.Owner, TimeSpan.FromSeconds(5), default);
        Check(refreshed.Result == ProviderDiscovery.Result.Identified, "Failed to supersede provider ticket during resume read.");
    }
    finally { changing.ReleaseProgress.TrySetResult(); }
    try
    {
        await pendingSample;
        throw new InvalidOperationException("Debug shell allowed playback after the resume request lost its account scope.");
    }
    catch (InvalidDataException error) when (error.Message == "测试片库已更新，请重新选择影片。") { }
}
Console.WriteLine("Debug shell provider bridge: matched source and progress, rejected corrupt bytes and expired rows, including a scope change during progress read.");
using var client = new Client(server.BaseUri, "synthetic", TimeSpan.FromSeconds(5));
using var shortDeadline = new Client(server.BaseUri, "synthetic", TimeSpan.FromMilliseconds(250));

using var discoveryCancel = new CancellationTokenSource();
var timeout = TimeSpan.FromSeconds(5);
Uri ProbeOrigin(string scenario) => new(server.BaseUri, $"probe/{scenario}/");
async Task CheckProbe(string scenario, int provider, ProviderDiscovery.Result expected, TimeSpan? budget = null) =>
    Check(await ProviderDiscovery.ProbeAsync(ProbeOrigin(scenario), provider, budget ?? timeout, default) == expected,
        $"Discovery {scenario} did not report {expected}");
await CheckProbe("valid-emby", 1, ProviderDiscovery.Result.Identified);
await CheckProbe("jellyfin", 2, ProviderDiscovery.Result.Identified);
await CheckProbe("wrong", 2, ProviderDiscovery.Result.WrongProvider);
await CheckProbe("invalid", 2, ProviderDiscovery.Result.InvalidResponse);
await CheckProbe("oversize", 2, ProviderDiscovery.Result.InvalidResponse);
await CheckProbe("oversize-chunked", 2, ProviderDiscovery.Result.InvalidResponse);
await CheckProbe("redirect", 1, ProviderDiscovery.Result.Rejected);
Check(server.Redirects == 0, "discovery followed redirect");
await CheckProbe("slow", 2, ProviderDiscovery.Result.TimedOut, TimeSpan.FromMilliseconds(250));
Check(await ProviderDiscovery.ProbeAsync(new Uri("https://example.invalid/"), 1, timeout, default)
    == ProviderDiscovery.Result.InvalidEndpoint, "discovery allowed a non-loopback origin");
Check(await ProviderDiscovery.ProbeAsync(new Uri(server.BaseUri, "probe/a%2Fb/"), 2, timeout, default)
    == ProviderDiscovery.Result.InvalidEndpoint, "discovery allowed an encoded path separator");
discoveryCancel.Cancel();
try
{
    await ProviderDiscovery.ProbeAsync(ProbeOrigin("valid-emby"), 1, timeout, discoveryCancel.Token);
    throw new InvalidOperationException("Discovery ignored caller cancellation.");
}
catch (OperationCanceledException) when (discoveryCancel.IsCancellationRequested) { }
Console.WriteLine("Provider discovery: Rust targets and tokenless HTTP passed for both fixtures; timeout, redirect and invalid responses rejected.");


Uri LoginOrigin(string scenario) => new(server.BaseUri, $"login/{scenario}/");
foreach (var (provider, scenario) in new[] { (1, "valid-emby"), (2, "jellyfin") })
{
    var uri = LoginOrigin(scenario);
    var (result, session) = await ProviderDiscovery.SignInFixtureAsync(uri, provider, timeout, default);
    Check(result == ProviderDiscovery.Result.Identified && session is not null &&
        session.Origin == uri && session.Provider == provider &&
        session.UserId == "fixture-user-id" && session.Token == "fixture-token", $"fixture login {scenario} lost account scope ({result})");
}
foreach (var (scenario, result) in new[]
{
    ("denied", ProviderDiscovery.Result.Rejected),
    ("redirect", ProviderDiscovery.Result.Rejected),
    ("business-error", ProviderDiscovery.Result.InvalidResponse),
    ("missing-user", ProviderDiscovery.Result.InvalidResponse),
    ("duplicate-token", ProviderDiscovery.Result.InvalidResponse),
    ("invalid-unicode", ProviderDiscovery.Result.InvalidResponse),
    ("oversize", ProviderDiscovery.Result.InvalidResponse),
    ("slow", ProviderDiscovery.Result.TimedOut),
})
{
    var got = await ProviderDiscovery.SignInFixtureAsync(LoginOrigin(scenario), 2,
        scenario == "slow" ? TimeSpan.FromMilliseconds(250) : timeout, default);
    Check(got.Result == result && got.Session is null, $"login {scenario} did not fail closed as {result}");
}
var foreign = await ProviderDiscovery.SignInFixtureAsync(new Uri("https://example.invalid/"), 2, timeout, default);
Check(foreign.Result == ProviderDiscovery.Result.InvalidEndpoint && foreign.Session is null && server.Redirects == 0,
    "login followed a redirect or allowed a nonfixture origin");
try
{
    await ProviderDiscovery.SignInFixtureAsync(LoginOrigin("jellyfin"), 2, timeout, discoveryCancel.Token);
    throw new InvalidOperationException("Sign-in ignored caller cancellation.");
}
catch (OperationCanceledException) when (discoveryCancel.IsCancellationRequested) { }
Console.WriteLine("Provider sign-in: real loopback POST passed for both fixtures; invalid sessions never published.");

async Task<IReadOnlyList<ProviderDiscovery.ResumeItem>?> FeedAsync(ProviderDiscovery.FixtureSession session,
    ProviderDiscovery.Result expected = ProviderDiscovery.Result.Identified)
{
    var before = (server.PlaybackInfoReads, server.ProgressReads, server.FixtureStopAttempts.Count);
    int reads = server.ResumeFeedReads;
    var feed = await ProviderDiscovery.ListFixtureResumeAsync(session, timeout, default);
    Check(feed.Result == expected && (feed.Items != null) == (expected == ProviderDiscovery.Result.Identified),
        $"Resume feed returned {feed.Result} instead of {expected} or published partial rows");
    Check((server.PlaybackInfoReads, server.ProgressReads, server.FixtureStopAttempts.Count) == before,
        "Resume list must not open playback tickets, poll per-row progress or write stops");
    if (expected == ProviderDiscovery.Result.Identified)
        Check(server.ResumeFeedReads == reads + 1, "Resume feed must make exactly one authenticated read");
    return feed.Items;
}

{
    var login = await ProviderDiscovery.SignInFixtureAsync(LoginOrigin("valid-emby"), 1, timeout, default);
    var account = login.Session ?? throw new InvalidOperationException("Resume feed login failed.");
    Check(await FeedAsync(account) is { Count: 0 }, "Confirmed empty feed was not preserved");
    await FeedAsync(new(account.Origin, 1, "fixture-other-id", account.Token), ProviderDiscovery.Result.Rejected);
    await FeedAsync(new(account.Origin, 1, "../untrusted", account.Token), ProviderDiscovery.Result.InvalidEndpoint);
    await FeedAsync(new(new Uri("https://example.invalid/"), 1, account.UserId, account.Token), ProviderDiscovery.Result.InvalidEndpoint);
    await FeedAsync(new(account.Origin, 2, account.UserId, account.Token), ProviderDiscovery.Result.WrongProvider);
    try
    {
        await ProviderDiscovery.ListFixtureResumeAsync(account, timeout, discoveryCancel.Token);
        throw new InvalidOperationException("Resume feed ignored caller cancellation.");
    }
    catch (OperationCanceledException) when (discoveryCancel.IsCancellationRequested) { }

    static string Row(int n, long ticks = 2_500_000, bool played = false) =>
        System.Text.Json.JsonSerializer.Serialize(new { Id = $"item-{n}", Name = $"第 {n} 集", Type = "Episode",
            RunTimeTicks = 5_000_000, UserData = new { Played = played, PlaybackPositionTicks = ticks } });
    static string Page(int total, params string[] rows) =>
        $$"""{"TotalRecordCount":{{total}},"Items":[{{string.Join(",", rows)}}]}""";

    server.ResumeFeedReplies.Enqueue((200, Page(21, Enumerable.Range(1, 20).Select(i => Row(i)).ToArray())));
    var full = await FeedAsync(account);
    Check(full is { Count: 20 } && full[19] is { Id: "item-20", Name: "第 20 集", PositionMs: 250, DurationMs: 500 },
        "Bounded first page lost order, Unicode or tick precision");
    server.ResumeFeedReplies.Enqueue((200, Page(3, Row(1, 0), Row(2, 5_000_000, true), Row(3, 1_259_999))));
    Check(await FeedAsync(account) is [{ Id: "item-3", PositionMs: 125 }], "Played or zero rows leaked into resume feed");

    foreach (var malformed in new[]
    {
        """{"Items":[]}""", """{"TotalRecordCount":0}""", Page(1), Page(0, Row(1)),
        Page(21, Enumerable.Range(1, 21).Select(i => Row(i)).ToArray()),
        Page(2, Row(1), Row(1)), Page(2, Row(1), "{}"),
        Page(1, Row(1).Replace("item-1", "../bad")), Page(1, Row(1).Replace("Episode", "Series")),
        Page(1, Row(1).Replace("Played", "Ignored")), Page(1, Row(1).Replace("RunTimeTicks", "Missing")),
        Page(1, Row(1).Replace("Name", "Missing")), Page(1, Row(1).Replace("item-1", new string('a', 129))),
        Page(1, Row(1).Replace("\"Played\"", "\"UserId\":\"fixture-other-id\",\"Played\"")),
        """{"TotalRecordCount":0,"Items":[],"UserId":"fixture-other-id"}""",
        """{"TotalRecordCount":0,"Items":[],"StartIndex":1}""",
        Page(1, Row(1).Replace("2500000", "null")), Page(1, Row(1).Replace("2500000", "1,\"PlaybackPositionTicks\":2500000")),
        Page(1, Row(1, -1)), Page(1, Row(1, 9_999)), Page(1, Row(1, 5_000_000)), Page(1, Row(1, long.MaxValue)),
        Page(0) + new string(' ', 32 * 1024),
    })
    {
        server.ResumeFeedReplies.Enqueue((200, malformed));
        await FeedAsync(account, ProviderDiscovery.Result.InvalidResponse);
    }
    server.ResumeFeedReplies.Enqueue((503, Page(0)));
    await FeedAsync(account, ProviderDiscovery.Result.Unavailable);
    Check(server.ResumeFeedReplies.IsEmpty, "Injected failures were not read");
}

foreach (var (provider, scenario, result) in new[]
{
    (1, "valid-emby", ProviderDiscovery.Result.Identified),
    (2, "jellyfin", ProviderDiscovery.Result.Identified),
    (2, "views-empty", ProviderDiscovery.Result.Identified),
    (2, "views-duplicate", ProviderDiscovery.Result.InvalidResponse),
    (2, "views-count", ProviderDiscovery.Result.InvalidResponse),
    (2, "views-foreign", ProviderDiscovery.Result.InvalidResponse),
    (2, "views-foreign-row", ProviderDiscovery.Result.InvalidResponse),
    (2, "views-busy", ProviderDiscovery.Result.Unavailable),
    (2, "views-denied", ProviderDiscovery.Result.Rejected),
    (2, "views-redirect", ProviderDiscovery.Result.Rejected),
})
{
    var login = await ProviderDiscovery.SignInFixtureAsync(LoginOrigin(scenario), provider, timeout, default);
    var session = login.Session ?? throw new InvalidOperationException("Views fixture sign-in failed.");
    var got = await ProviderDiscovery.ListFixtureViewsAsync(session, timeout, default);
    Check(got.Result == result, $"Views {scenario} returned {got.Result} instead of {result}");
    if (result != ProviderDiscovery.Result.Identified)
        Check(got.Views is null, "Failure silently became empty or partial views");
    else if (scenario == "views-empty")
        Check(got.Views?.Count == 0, "Confirmed empty views could not be distinguished");
    else
        Check(got.Views?.Count == 2 && got.Views[0].Id == "films" && got.Views[1].Name == "剧集",
            "Authenticated media libraries were not returned in server order");
}
Check(server.Redirects == 0, "Views followed a redirect with identity");
Console.WriteLine("Provider views: login-to-library for both fixtures; empty, invalid and denied remain distinct.");

foreach (var (provider, scenario, expected, retry) in new[]
{
    (1, "items-wide-emby", ProviderDiscovery.Result.Identified, false),
    (2, "items-wide", ProviderDiscovery.Result.Identified, false),
    (2, "items-wide-limit", ProviderDiscovery.Result.Identified, false),
    (2, "items-wide-limit-chunked", ProviderDiscovery.Result.Identified, false),
    (2, "items-wide-over-limit", ProviderDiscovery.Result.InvalidResponse, false),
    (2, "items-wide-over-limit-chunked", ProviderDiscovery.Result.InvalidResponse, false),
    (2, "items-wide-too-many", ProviderDiscovery.Result.InvalidResponse, false),
    (1, "items-wide-wrong-start-emby", ProviderDiscovery.Result.InvalidResponse, false),
    (2, "items-wide-foreign", ProviderDiscovery.Result.InvalidResponse, false),
    (2, "items-wide-foreign-row", ProviderDiscovery.Result.InvalidResponse, false),
    (2, "items-wide-foreign-data", ProviderDiscovery.Result.InvalidResponse, false),
    (2, "items-wide-bad-utf8", ProviderDiscovery.Result.InvalidResponse, false),
    (2, "items-wide-retry", ProviderDiscovery.Result.Unavailable, true),
})
{
    var login = await ProviderDiscovery.SignInFixtureAsync(LoginOrigin(scenario), provider, timeout, default);
    var account = login.Session ?? throw new InvalidOperationException($"Wide catalog login {scenario}: {login.Result}");
    var views = await ProviderDiscovery.ListFixtureViewsAsync(account, timeout, default);
    var films = views.Views?.Single(view => view.Id == "films") ??
        throw new InvalidOperationException($"Wide catalog lost its library: {views.Result}");

    var got = await ProviderDiscovery.ListFixtureItemsAsync(account, films, timeout, default);
    Check(got.Result == expected, $"Wide catalog {scenario}: {got.Result} instead of {expected}");
    if (expected == ProviderDiscovery.Result.Identified) CheckWideRows(got.Items, scenario);
    else Check(got.Items is null, $"Failed wide catalog exposed staged rows for {scenario}");
    if (retry)
    {
        got = await ProviderDiscovery.ListFixtureItemsAsync(account, films, timeout, default);
        Check(got.Result == ProviderDiscovery.Result.Identified, $"Wide catalog did not recover after second-page failure: {got.Result}");
        CheckWideRows(got.Items, scenario);
    }

    string[] requested = server.WideCatalogAttempts.Where(attempt => attempt.Scenario == scenario)
        .Select(attempt => attempt.Offset).ToArray();
    string[] offsets = retry ? ["0", "100", "0", "100"] :
        scenario == "items-wide-too-many" ? ["0"] : ["0", "100"];
    Check(requested.SequenceEqual(offsets), $"Wide catalog requested wrong offsets for {scenario}");
}
Console.WriteLine("Windows catalog: 100-row Unicode pages for both providers; exact and excess byte bounds in framed/chunked bodies; 101-row rejection; failed second page stays unpublished and restarts from offset zero.");

static void CheckWideRows(IReadOnlyList<ProviderDiscovery.CatalogItem>? items, string scenario)
{
    Check(items?.Count == 102 && Enumerable.Range(0, 102).All(i =>
        items[i].Id == $"media-{i:D3}" && items[i].Name == ProviderLoopbackFixture.WideCatalogTitle(i)),
        $"Wide catalog lost rows, ordering, or UTF-8 names for {scenario}");
}

foreach (var (provider, scenario, result) in new[]
{
    (1, "valid-emby", ProviderDiscovery.Result.Identified),
    (2, "jellyfin", ProviderDiscovery.Result.Identified),
    (2, "items-empty", ProviderDiscovery.Result.Identified),
    (2, "items-changing", ProviderDiscovery.Result.InvalidResponse),
    (2, "items-duplicate", ProviderDiscovery.Result.InvalidResponse),
    (2, "items-duplicate-start", ProviderDiscovery.Result.InvalidResponse),
    (2, "items-denied", ProviderDiscovery.Result.Rejected),
    (2, "items-slow", ProviderDiscovery.Result.TimedOut),
    (2, "play-denied", ProviderDiscovery.Result.Identified),
    (2, "play-malformed", ProviderDiscovery.Result.Identified),
    (2, "play-slow", ProviderDiscovery.Result.Identified),
    (2, "stream-type", ProviderDiscovery.Result.Identified),
    (2, "stream-range", ProviderDiscovery.Result.Identified),
    (2, "stream-redirect", ProviderDiscovery.Result.Identified),
    (2, "stream-slow", ProviderDiscovery.Result.Identified),
    (2, "stream-stale", ProviderDiscovery.Result.Identified),
    (2, "stop-denied", ProviderDiscovery.Result.Identified),
    (2, "progress-foreign", ProviderDiscovery.Result.Identified),
    (2, "progress-foreign-data", ProviderDiscovery.Result.Identified),
    (2, "progress-missing", ProviderDiscovery.Result.Identified),
    (2, "progress-wrong-item", ProviderDiscovery.Result.Identified),
    (2, "progress-duplicate", ProviderDiscovery.Result.Identified),
})
{
    var login = await ProviderDiscovery.SignInFixtureAsync(LoginOrigin(scenario), provider, timeout, default);
    var session = login.Session ?? throw new InvalidOperationException("Catalog fixture sign-in failed.");
    var views = await ProviderDiscovery.ListFixtureViewsAsync(session, timeout, default);
    var view = views.Views?[0] ?? throw new InvalidOperationException("Catalog fixture views failed.");
    var listing = await ProviderDiscovery.ListFixtureItemsAsync(session, view,
        scenario == "items-slow" ? TimeSpan.FromMilliseconds(400) : timeout, default);
    Check(listing.Result == result, $"Catalog {scenario} returned {listing.Result} instead of {result}");
    if (result != ProviderDiscovery.Result.Identified)
        Check(listing.Items is null, "Failed catalog exposed partial rows");
    else if (scenario == "items-empty")
        Check(listing.Items?.Count == 0, "Verified empty catalog was lost");
    else
        Check(listing.Items?.Count == 3 && listing.Items[0].Id == "a" && listing.Items[2].Id == "c",
            "Catalog short pages were not counted correctly");
    if (listing.Items is { Count: > 0 } rows)
    {
        var wanted = scenario switch
        {
            "play-denied" => ProviderDiscovery.Result.Rejected,
            "play-malformed" => ProviderDiscovery.Result.InvalidResponse,
            "play-slow" => ProviderDiscovery.Result.TimedOut,
            _ => ProviderDiscovery.Result.Identified,
        };
        var info = await ProviderDiscovery.ReadFixturePlaybackInfoAsync(session, rows[0], "second",
            scenario == "play-slow" ? TimeSpan.FromMilliseconds(400) : timeout, default);
        Check(info.Result == wanted, $"PlaybackInfo {scenario} was {info.Result}, expected {wanted}");
        if (wanted == ProviderDiscovery.Result.Identified)
            Check(info.Playback is { Item: "a", Version: "second", Session: "visit", DurationMs: 120_003 },
                "PlaybackInfo selected the wrong native source");
        else
            Check(info.Playback is null, "Failed PlaybackInfo published a source");
        if (info.Playback is { } ticket)
        {
            var observed = await ProviderDiscovery.ObserveFixtureProgressAsync(session, ticket, timeout, default);
            if (scenario.StartsWith("progress-", StringComparison.Ordinal))
                Check(observed is (ProviderDiscovery.Result.InvalidResponse, null),
                    $"Invalid progress became a position: {scenario}");
            else
                Check(observed == (ProviderDiscovery.Result.Identified, provider == 1 ? 600_000_000L : 0L),
                    $"Expected exact progress ticks for {scenario}");
            var expected = scenario switch
            {
                "stream-type" or "stream-range" => ProviderDiscovery.Result.InvalidResponse,
                "stream-redirect" => ProviderDiscovery.Result.Rejected,
                "stream-slow" => ProviderDiscovery.Result.TimedOut,
                _ => ProviderDiscovery.Result.Identified,
            };
            if (scenario == "stream-stale")
            {
                var pending = ProviderDiscovery.ReadFixtureClipAsync(session, ticket, null, timeout, default);
                try
                {
                    await server.StreamEntered.Task.WaitAsync(timeout);
                    Check((await ProviderDiscovery.ListFixtureViewsAsync(session, timeout, default)).Result ==
                        ProviderDiscovery.Result.Identified, "Could not supersede blocked stream");
                }
                finally { server.ReleaseStream.TrySetResult(); }
                Check(await pending is (ProviderDiscovery.Result.StaleSelection, null),
                    "A superseded in-flight stream published bytes");
                continue;
            }
            var transfer = await ProviderDiscovery.ReadFixtureClipAsync(session, ticket,
                scenario == "stream-range" ? (1024, 1055) : null,
                scenario == "stream-slow" ? TimeSpan.FromMilliseconds(400) : timeout, default);
            Check(transfer.Result == expected, $"Fixture transfer {scenario}: {transfer.Result}, expected {expected}");
            if (expected == ProviderDiscovery.Result.Identified)
                Check(transfer.Bytes?.SequenceEqual(clip) == true, "Fixture transfer returned wrong bytes");
            else
                Check(transfer.Bytes is null, "Failed transfer published bytes");
            if (scenario is "valid-emby" or "jellyfin" or "stop-denied")
            {
                Check(await ProviderDiscovery.ReportFixtureStopAsync(session, ticket, -1, timeout, default)
                    == ProviderDiscovery.StopResult.Invalid, "Invalid stop should not consume the ticket");
                var expectedStop = scenario switch
                {
                    "jellyfin" => ProviderDiscovery.StopResult.Unknown,
                    "stop-denied" => ProviderDiscovery.StopResult.Rejected,
                    _ => ProviderDiscovery.StopResult.Confirmed,
                };
                var stop = await ProviderDiscovery.ReportFixtureStopAsync(session, ticket, 70_001,
                    scenario == "jellyfin" ? TimeSpan.FromMilliseconds(450) : timeout, default);
                Check(stop == expectedStop, $"{scenario} stop: expected {expectedStop}, got {stop}");
                var readback = await ProviderDiscovery.ObserveFixtureProgressAsync(session, ticket, timeout, default);
                Check(readback == (ProviderDiscovery.Result.Identified, scenario == "stop-denied" ? 0L : 700_010_000L),
                    $"{scenario} readback must reflect exactly the accepted server position");
                if (scenario == "valid-emby")
                    Check(await FeedAsync(session) is [{ Id: "a", Name: "First", PositionMs: 70_001 }],
                        "Resume feed did not reflect the recorded stop");
                var reissued = await ProviderDiscovery.ReadFixturePlaybackInfoAsync(session, rows[0], "second", timeout, default);
                Check(reissued.Playback is { } && await ProviderDiscovery.ReportFixtureStopAsync(
                    session, reissued.Playback, 70_001, timeout, default) == ProviderDiscovery.StopResult.AlreadyDispatched,
                    "A reissued ticket caused a second stop write");
                Check(server.FixtureStopAttempts.Count(name => name == scenario) == 1, "Unexpected stop count");
            }
            if (scenario is "valid-emby" or "jellyfin")
            {
                async Task<ProviderDiscovery.FixturePlayback> OpenIndependentAsync(ProviderDiscovery.FixtureLogin loginKind,
                    string expectedUser, string playSession, long expectedTicks)
                {
                    var freshLogin = await ProviderDiscovery.SignInFixtureAsync(LoginOrigin(scenario), provider,
                        timeout, default, loginKind);
                    var fresh = freshLogin.Session ?? throw new InvalidOperationException($"Independent sign-in: {freshLogin.Result}");
                    Check(fresh.UserId == expectedUser && fresh.Token != session.Token,
                        "Fresh fixture identity did not have the required account or a distinct session token");
                    var freshViews = await ProviderDiscovery.ListFixtureViewsAsync(fresh, timeout, default);
                    var films = freshViews.Views?.SingleOrDefault(row => row.Id == "films")
                        ?? throw new InvalidOperationException($"Independent views: {freshViews.Result}");
                    var freshCatalog = await ProviderDiscovery.ListFixtureItemsAsync(fresh, films, timeout, default);
                    var sameMovie = freshCatalog.Items?.SingleOrDefault(row => row.Id == "a")
                        ?? throw new InvalidOperationException($"Independent catalog: {freshCatalog.Result}");
                    var freshInfo = await ProviderDiscovery.ReadFixturePlaybackInfoAsync(fresh, sameMovie,
                        "second", timeout, default);
                    var freshTicket = freshInfo.Playback
                        ?? throw new InvalidOperationException($"Independent playback info: {freshInfo.Result}");
                    Check(freshTicket.Session == playSession && freshTicket.Version == "second",
                        "Expected new server playback session for the same version");
                    Check(await ProviderDiscovery.ObserveFixtureProgressAsync(fresh, freshTicket, timeout, default)
                        == (ProviderDiscovery.Result.Identified, expectedTicks),
                        $"{scenario} independent {loginKind} did not read its own progress");
                    Check(await ProviderDiscovery.ObserveFixtureProgressAsync(fresh, ticket, timeout, default)
                        is (ProviderDiscovery.Result.StaleSelection, null), "Independent login reused old ticket");
                    Check(await ProviderDiscovery.ReportFixtureStopAsync(fresh, ticket, 70_001, timeout, default)
                        == ProviderDiscovery.StopResult.StaleSelection, $"{scenario} {loginKind} accepted a foreign stop ticket");
                    return freshTicket;
                }

                var returning = await OpenIndependentAsync(ProviderDiscovery.FixtureLogin.ReturningClient,
                    session.UserId, "visit-return", 700_010_000L);
                var other = await OpenIndependentAsync(ProviderDiscovery.FixtureLogin.OtherAccount,
                    "fixture-other-id", "visit-other", 0L);
                Check(server.FixtureStopAttempts.Count(name => name == scenario) == 1,
                    "Independent readback or foreign stop validation sent an unexpected write");

                // Two accounts stop the same movie/version concurrently; only the returning client's
                // deliberate rewind should reach the original login. A duplicate must not reach the wire.
                if (scenario == "valid-emby")
                    Check(await FeedAsync(returning.Library.Owner) is [{ PositionMs: 70_001 }] &&
                        await FeedAsync(other.Library.Owner) is { Count: 0 }, "Re-login mixed account feeds");
                var rewind = ProviderDiscovery.ReportFixtureStopAsync(returning.Library.Owner, returning, 42_123, timeout, default);
                var separate = ProviderDiscovery.ReportFixtureStopAsync(other.Library.Owner, other, 17_999, timeout, default);
                Check(await ProviderDiscovery.ReportFixtureStopAsync(returning.Library.Owner, returning, 42_123, timeout, default)
                    == ProviderDiscovery.StopResult.AlreadyDispatched, $"{scenario} duplicate stop not suppressed");
                var results = await Task.WhenAll(rewind, separate);
                Check(results.All(result => result == ProviderDiscovery.StopResult.Confirmed) &&
                    server.FixtureStopAttempts.Count(name => name == scenario) == 3,
                    $"{scenario} expected one accepted write per play session; got {string.Join(", ", results)}");
                Check(await ProviderDiscovery.ObserveFixtureProgressAsync(session, ticket, timeout, default)
                    == (ProviderDiscovery.Result.Identified, 421_230_000L),
                    $"{scenario} original client did not receive the returning client's rewind");
                Check(await ProviderDiscovery.ObserveFixtureProgressAsync(other.Library.Owner, other, timeout, default)
                    == (ProviderDiscovery.Result.Identified, 179_990_000L),
                    $"{scenario} concurrent stop leaked across accounts");
                if (scenario == "valid-emby")
                {
                    Check(await FeedAsync(session) is [{ PositionMs: 42_123 }] &&
                        await FeedAsync(other.Library.Owner) is [{ PositionMs: 17_999 }], "Rewind mixed account feeds");
                    Console.WriteLine("Emby continue watching: bounded read-only feed, invalid/empty, stop, rewind and account isolation passed.");
                }
                var partial = await ProviderDiscovery.ReadFixtureClipAsync(session, ticket, (1024, 1055), timeout, default);
                Check(partial.Result == ProviderDiscovery.Result.Identified &&
                    partial.Bytes?.SequenceEqual(clip[1024..1056]) == true, "Fixture transfer returned wrong range");
                var foreignStreamLogin = await ProviderDiscovery.SignInFixtureAsync(LoginOrigin(scenario), provider, timeout, default);
                Check((await ProviderDiscovery.ReadFixtureClipAsync(foreignStreamLogin.Session!, ticket, null, timeout, default))
                    is (ProviderDiscovery.Result.StaleSelection, null), "Foreign login got fixture bytes");
                Check(await ProviderDiscovery.ObserveFixtureProgressAsync(foreignStreamLogin.Session!, ticket, timeout, default)
                    is (ProviderDiscovery.Result.StaleSelection, null), "Foreign login read progress");
                await ProviderDiscovery.ListFixtureViewsAsync(session, timeout, default);
                Check((await ProviderDiscovery.ReadFixtureClipAsync(session, ticket, null, timeout, default))
                    is (ProviderDiscovery.Result.StaleSelection, null), "Superseded view got fixture bytes");
            }
        }

        if (scenario == "jellyfin")
        {
            var secondLogin = await ProviderDiscovery.SignInFixtureAsync(LoginOrigin(scenario), provider, timeout, default);
            Check((await ProviderDiscovery.ReadFixturePlaybackInfoAsync(secondLogin.Session!, rows[0], null, timeout, default)).Result
                == ProviderDiscovery.Result.StaleSelection, "PlaybackInfo leaked through another login");
            Check((await ProviderDiscovery.ReadFixturePlaybackInfoAsync(session, rows[0], "not-a-version", timeout, default)).Playback
                is null, "Missing version silently fell back");
        }
    }
    if (scenario == "jellyfin")
    {
        var second = await ProviderDiscovery.SignInFixtureAsync(LoginOrigin(scenario), provider, timeout, default);
        Check((await ProviderDiscovery.ListFixtureItemsAsync(second.Session!, view, timeout, default)).Result
            == ProviderDiscovery.Result.StaleSelection, "Different login accepted the view");
        await ProviderDiscovery.ListFixtureViewsAsync(session, timeout, default);
        Check((await ProviderDiscovery.ListFixtureItemsAsync(session, view, timeout, default)).Result
            == ProviderDiscovery.Result.StaleSelection, "Superseded view accepted");
    }
}
Console.WriteLine("Provider catalog: both authenticated fixtures verified short pages, empty, duplication, changed totals, denial, deadline and stale scope.");

Console.WriteLine("Provider PlaybackInfo: both fixtures used scoped POST and exact source selection; failure never published a source.");

Console.WriteLine("Provider independent logins: fresh token and playback ticket read saved position; concurrent stops preserved the same-account rewind and separate account progress.");
Console.WriteLine("Provider scoped stop: confirmed, rejected and lost acknowledgement reconciled by readback; no duplicate POST.");
Console.WriteLine("Provider progress: both fixtures read exact account/item ticks; zero distinct from invalid data.");
Console.WriteLine("Provider fixture stream: verified full and ranged selected bytes, rejected stale scope, redirects, bad headers and deadline.");

var play = await client.ResolveAsync("movie", "viewer", "second", default);
Check(play.Version == "second" && play.Session == "visit" && play.DurationMs == 120_003, "exact version/ticks");
Check((await client.FetchFixtureClipAsync(play, null)).SequenceEqual(clip), "selected clip bytes");
Check((await client.FetchFixtureClipAsync(play, (1024, 1055))).SequenceEqual(clip[1024..1056]), "selected clip byte range");
try { await client.FetchFixtureClipAsync(play with { Version = "first" }, null); throw new Exception("Accepted the wrong stream"); }
catch (InvalidDataException) { }

await Reject(-11, () => client.ResolveAsync("movie", "viewer", "missing", default));
await Reject(-9, () => client.ResolveAsync("missing-list", "viewer", null, default));
await Reject(-9, () => client.ResolveAsync("duplicate", "viewer", null, default));
await Reject(-9, () => client.ResolveAsync("oversized", "viewer", null, default));
await Reject(-10, () => client.ResolveAsync("empty", "viewer", null, default));
await Reject(-5, () => client.ResolveAsync("auth", "viewer", null, default));
await Reject(-8, () => client.ResolveAsync("business-error", "viewer", null, default));
await Reject(-9, () => client.ResolveAsync("redirect", "viewer", null, default));
Check(server.Redirects == 0, "followed redirect with synthetic authorization");
await Reject(-3, () => client.ResolveAsync("movie", "viewer", null, new CancellationToken(true)));
await Reject(-3, async () =>
{
    using var cancel = new CancellationTokenSource();
    var pending = client.ResolveAsync("cancel-mid-body", "viewer", null, cancel.Token);
    await server.BodyEntered.Task.WaitAsync(TimeSpan.FromSeconds(4));
    cancel.Cancel();
    return await pending;
});
await Reject(-3, async () =>
{
    using var cancel = new CancellationTokenSource();
    var pending = client.ResolveAsync("cancel-mid-header", "viewer", null, cancel.Token);
    await server.HeaderEntered.Task.WaitAsync(TimeSpan.FromSeconds(4));
    cancel.Cancel();
    return await pending;
});
await Reject(-2, () => shortDeadline.ResolveAsync("slow", "viewer", null, default));
Check(await client.StopAsync(play, 321, default) == Client.StopOutcome.Confirmed, "confirmed stop");
Check(server.Stops.TryDequeue(out long recorded) && recorded == 3_210_000, "wrong Emby tick unit");
Check(await shortDeadline.StopAsync(play, 456, default) == Client.StopOutcome.Unknown, "incorrectly confirmed lost reply");
Check(server.Stops.TryDequeue(out recorded) && recorded == 4_560_000, "server did not record lost reply");
Check(await client.ObservePositionTicksAsync(play.Item, "viewer", default) == recorded,
    "read-back did not find the position despite the lost stop acknowledgement");
Check(await client.ObservePositionTicksAsync(play.Item, "other", default) is null, "read from wrong user");
Check(await client.ObservePositionTicksAsync("wrong-id", "viewer", default) is null, "accepted progress for a different item");
Check(await client.ObservePositionTicksAsync("malformed", "viewer", default) is null, "accepted malformed progress");
Check(await client.ObservePositionTicksAsync("zero", "viewer", default) == 0, "explicit zero became indistinguishable from unavailable");
Check(server.Stops.IsEmpty, "reading progress sent another stop write");
Console.WriteLine("Resume observation: recovered after lost stop acknowledgment without retry.");

try { await client.StopAsync(play, long.MaxValue, default); throw new Exception("Accepted overflowing progress"); }
catch (ArgumentOutOfRangeException) { }
Check(server.Stops.IsEmpty, "auto-retried or dispatched unrepresentable progress");
var shelf = await client.ReadCatalogAsync("viewer", "ok", default);
Check(shelf.Select(x => x.Id).SequenceEqual(new[] { "m1", "s2", "m3" }), "wrong offset or order");
Check(shelf[1].Type == "Series", "wrong row type");
foreach (var (scenario, code) in new (string, int)[] {
    ("duplicate", -9), ("changed", -9), ("short", -9), ("missing-total", -9),
    ("missing-items", -9), ("overshoot", -9), ("auth", -5), ("server-error", -8),
    ("slow", -2), ("cancel", -3)
})
{
    var previous = shelf;
    using var catalogCancel = new CancellationTokenSource();
    try
    {
        var pending = (scenario == "slow" ? shortDeadline : client)
            .ReadCatalogAsync("viewer", scenario, catalogCancel.Token);
        if (scenario == "cancel")
        {
            await server.CatalogPauseEntered.Task.WaitAsync(TimeSpan.FromSeconds(4));
            catalogCancel.Cancel();
        }
        shelf = await pending;
    }
    catch (Client.Rejected ex) when (ex.Code == code)
    {
        Check(ReferenceEquals(previous, shelf), "partial rows replaced prior catalog");
        continue;
    }
    throw new InvalidOperationException($"Catalog failure not rejected: {scenario}");
}
Check((await client.ReadCatalogAsync("viewer", "empty", default)).Count == 0, "explicit empty rejected");
Console.WriteLine("Catalog loopback: correct short-page offsets and 10 failures rejected without replacing earlier rows.");

Console.WriteLine("Emby/Jellyfin loopback passed: selected version, MP4 bytes/range, 13 negative paths, tick conversion and lost stop acknowledgement.");

static void Check(bool ok, string name)
{
    if (!ok) throw new InvalidOperationException(name);
}
static async Task Reject(int code, Func<Task<Client.Playback>> run)
{
    try { await run(); }
    catch (Client.Rejected rejected) when (rejected.Code == code) { return; }
    throw new InvalidOperationException($"Expected Rust decision {code}.");
}
