using Microsoft.AspNetCore.Http;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Viora.WinUI;
using Client = Viora.WinUI.ProviderDiscovery.HttpsProvider;

internal static class HttpsFixtureWindowCases
{
    private const string User = "fixture-user-tv";
    private const string Server = "fixture-server-tv";

    internal static void LaunchContract(Fixture server, X509Certificate2 root)
    {
        string pem = Convert.ToBase64String(root.RawData);
        string[] request = ["test.exe", HttpsFixtureLaunch.Flag, "emby", server.Port.ToString(), pem, "smoke"];
        if (HttpsFixtureLaunch.Requested(["normal.exe"]) ||
            HttpsFixtureLaunch.Requested(["normal.exe", "--other", HttpsFixtureLaunch.Flag]) ||
            !HttpsFixtureLaunch.Requested(request))
            throw new InvalidOperationException("Normal startup could enter the synthetic window.");
        var launch = HttpsFixtureLaunch.Parse(request);
        using var accepted = launch.LoadRoot();
        if (launch.Provider != 1 || launch.Port != server.Port || !launch.Smoke || launch.InShell ||
            launch.Base != server.Origin + "/fixture" || !accepted.RawData.SequenceEqual(root.RawData))
            throw new InvalidOperationException("Synthetic launch did not bind the assigned endpoint and root.");

        foreach (var (mode, inShell, smoke) in new[]
                 { ("browse", false, false), ("shell-smoke", true, true), ("shell-home-smoke", true, true),
                   ("shell-home-play-keyboard-smoke", true, true), ("shell-home-play-mouse-smoke", true, true),
                   ("shell-home-play-lifecycle-smoke", true, true), ("resume-continue", false, true) })
        {
            var selected = (string[])request.Clone();
            selected[5] = mode;
            var parsed = HttpsFixtureLaunch.Parse(selected);
            if (parsed.InShell != inShell || parsed.Smoke != smoke || parsed.Base != launch.Base ||
                parsed.HomeSmoke != (mode.StartsWith("shell-home-", StringComparison.Ordinal)) ||
                parsed.HomePlaySmoke != (mode.StartsWith("shell-home-play-", StringComparison.Ordinal)) ||
                parsed.HomePlayByMouse != (mode == "shell-home-play-mouse-smoke") ||
                parsed.HomePlayLifecycleSmoke != (mode == "shell-home-play-lifecycle-smoke") ||
                (parsed.ResumeCase is not null) != (mode == "resume-continue"))
                throw new InvalidOperationException("A synthetic mode changed its host, route or resume contract.");
        }

        void Reject(int index, string replacement, bool parseOnly = true)
        {
            var changed = (string[])request.Clone();
            changed[index] = replacement;
            try
            {
                var parsed = HttpsFixtureLaunch.Parse(changed);
                if (!parseOnly) parsed.LoadRoot().Dispose();
            }
            catch (Exception e) when (e is InvalidOperationException or FormatException or CryptographicException) { return; }
            throw new InvalidOperationException("Invalid fixture launch was accepted.");
        }
        Reject(2, "https://not-a-fixture.invalid");
        Reject(3, "80");
        Reject(3, "+10000");
        Reject(3, "65536");
        Reject(4, "not-a-path.cer");
        Reject(4, new string('0', 128), parseOnly: false);
        Reject(5, "production");
        Console.WriteLine("viora_https_winui_launch_contract=passed");
    }

    internal static void ResumeContract()
    {
        bool current = true;
        var run = new HttpsFixtureResume(62_500_000, false, () => current);
        if (run.Choose(8000, true) != 6250 || run.Choose(8000, false) >= 0 ||
            run.Choose(6250, true) >= 0 || run.Choose(-1, false) >= 0 || run.Accept(6250, 6250))
            throw new InvalidOperationException("A resume was allowed without the known and seekable fixture timeline.");
        run.Latch(6250);
        current = false;
        if (run.Accept(6250, 6250)) throw new InvalidOperationException("A stale fixture seek was accepted.");
        current = true;
        if (run.Accept(6250, 167) || !run.Accept(6250, 6250) || run.Accept(6250, 6250) ||
            new HttpsFixtureResume(null, false, () => true).Choose(8000, true) >= 0 ||
            new HttpsFixtureResume(9999, false, () => true).Choose(8000, true) >= 0 ||
            new HttpsFixtureResume(0, false, () => true).Choose(-1, false) != 0 ||
            new HttpsFixtureResume(null, true, () => true).Choose(-1, false) != 0)
            throw new InvalidOperationException("Fixture Continue, zero and From Start are not distinguished.");
        Console.WriteLine("viora_https_resume_choice_contract=passed");
    }

    internal static async Task Run(Fixture server, X509Certificate2 root, string path, string samplePath, bool verifyResume = false)
    {
        if (!OperatingSystem.IsWindows() || !Environment.UserInteractive ||
            Process.GetCurrentProcess().SessionId <= 0 || !Path.IsPathFullyQualified(path) ||
            Path.GetFileName(path) != "Viora.Native.Windows.exe" || !File.Exists(path))
            throw new InvalidOperationException("Run only for the hosted interactive Debug Viora window.");
        using (var pe = new PEReader(File.OpenRead(Path.ChangeExtension(path, ".dll"))))
        {
            var metadata = pe.GetMetadataReader();
            if (!metadata.MethodDefinitions.Any(id => metadata.StringComparer.Equals(metadata.GetMethodDefinition(id).Name,
                "RunHttpsFixtureWindow")))
                throw new InvalidOperationException("Synthetic window unavailable in this build.");
        }
        if (!verifyResume) await VerifyRetiredArtwork401Async(server, root);
        byte[] sample = HttpsRangeCases.Sample(samplePath);
        (int Provider, string Mode, bool Relogin)[] cases = verifyResume
            ? [(1, "resume-continue", false), (2, "resume-continue", false), (1, "resume-start", false),
               (2, "resume-zero", false), (1, "resume-unavailable", false),
               (2, "resume-out-of-range", false), (1, "resume-denied", false)]
            : [(1, "shell-smoke", false), (1, "shell-smoke", true), (2, "smoke", false),
                (2, "shell-home-smoke", false), (2, "shell-home-play-keyboard-smoke", false),
                (2, "shell-home-play-mouse-smoke", false), (2, "shell-home-play-lifecycle-smoke", false)];
        foreach (var (provider, mode, relogin) in cases)
        {
            string prefix = provider == 1 ? "/fixture/emby" : "/fixture";
            string token = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
            if (relogin)
            {
                ExpectCurrentArtworkDenial(server, prefix, token);
                token = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
            }
            bool homeLifecycle = mode == "shell-home-play-lifecycle-smoke";
            bool homePlay = mode is "shell-home-play-keyboard-smoke" or "shell-home-play-mouse-smoke" || homeLifecycle;
            bool homeMouse = mode == "shell-home-play-mouse-smoke";
            bool homePointer = mode == "shell-home-smoke";
            bool homeOnly = homePointer || homePlay;
            var pointerAbort = homePointer ? new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously) : null;
            var metadataAbort = homeLifecycle ? new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously) : null;
            var mediaTarget = prefix + "/Videos/film-tv/stream.mp4?Static=true&MediaSourceId=clip-tv";
            async Task HoldRetiredMetadata(HttpContext ctx)
            {
                try { await Task.Delay(TimeSpan.FromSeconds(5), ctx.RequestAborted); }
                catch (OperationCanceledException) when (ctx.RequestAborted.IsCancellationRequested)
                {
                    metadataAbort?.TrySetResult(true);
                    throw;
                }
            }
            HttpsCatalogCases.ExpectWindow(server, provider, prefix, token, artwork: mode == "shell-smoke", homeOnly: homeOnly,
                onRetiredHomePointer: pointerAbort is not null ? () => pointerAbort.TrySetResult(true) : null,
                homeDetailPlay: homePlay, holdHomeMetadata: homeLifecycle ? HoldRetiredMetadata : null);
            if (homeLifecycle)
            {
                // First confirmation stops at the held metadata. The second
                // reaches only an exact lease probe before synthetic activation
                // failure. Only the retry reaches the verified decoder fallback.
                HttpsCatalogCases.ExpectFixturePlaybackInfo(server, provider, prefix, token);
                server.ExpectRange(provider, mediaTarget, token, 0, 0, sample, ifRange: null);
                HttpsCatalogCases.ExpectFixturePlaybackInfo(server, provider, prefix, token);
            }
            if (verifyResume && mode != "resume-start")
            {
                var (status, body) = mode switch
                {
                    "resume-continue" => (200, """{"Id":"film-tv","UserData":{"MediaSourceId":"clip-tv","PlaybackPositionTicks":62500000}}"""),
                    "resume-zero" => (200, """{"Id":"film-tv","UserData":{"PlaybackPositionTicks":0}}"""),
                    "resume-out-of-range" => (200, """{"Id":"film-tv","UserData":{"PlaybackPositionTicks":90000000}}"""),
                    "resume-denied" => (401, ""),
                    _ => (200, """{"Id":"film-tv","UserData":null}"""),
                };
                string fields = provider == 1 ? "UserData,UserDataPlayCount,UserDataLastPlayedDate" : "UserData";
                server.Expect(provider, prefix + $"/Users/{User}/Items/film-tv?Fields={fields}", body, token, status: status);
            }
            bool noMedia = (homeOnly && !homePlay) || mode is "resume-unavailable" or "resume-denied";
            int ranges = 0;
            if (!noMedia) server.ServeVerifiedRanges(provider, mediaTarget,
                token, sample, (_, _) => Interlocked.Increment(ref ranges));
            var start = new ProcessStartInfo(path)
            {
                WorkingDirectory = Path.GetDirectoryName(path)!, UseShellExecute = false,
                RedirectStandardOutput = true, RedirectStandardError = true,
            };
            foreach (string arg in new[] { HttpsFixtureLaunch.Flag, provider == 1 ? "emby" : "jellyfin",
                server.Port.ToString(), Convert.ToBase64String(root.RawData), mode })
                start.ArgumentList.Add(arg);
            using var process = Process.Start(start) ?? throw new InvalidOperationException("Cannot start the hosted fixture UI.");
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(homePlay ? 60 : 40));
                await process.WaitForExitAsync(timeout.Token);
            }
            finally
            {
                if (!process.HasExited) process.Kill(entireProcessTree: true);
                server.SetFallback(null);
            }
            string output = await stdout;
            string errors = await stderr;
            string marker = verifyResume ? "viora_https_winui_resume=passed" : "viora_https_winui_window=passed";
            string[] markers = output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
            if (process.ExitCode != 0 || !string.IsNullOrEmpty(errors) ||
                (noMedia ? Volatile.Read(ref ranges) != 0 : Volatile.Read(ref ranges) == 0) ||
                markers.Count(row => row == marker) != 1 ||
                markers.Count(row => row == "viora_https_winui_artwork_relogin=passed") != (relogin ? 1 : 0) ||
                markers.Count(row => row == "viora_winui_home_artwork_focus=passed") != (mode == "shell-smoke" ? 1 : 0) ||
                markers.Count(row => row == "viora_https_winui_artwork_loaded=passed") != (mode == "shell-smoke" ? 1 : 0) ||
                markers.Count(row => row == "viora_https_winui_home_handoff=passed") != (homeOnly ? 1 : 0) ||
                markers.Count(row => row == "viora_https_winui_home_backdrop=passed") != (homeOnly ? 1 : 0) ||
                markers.Count(row => row == "viora_https_winui_home_legacy_copy=passed") != (homeOnly ? 1 : 0) ||
                markers.Count(row => row == "viora_https_winui_home_detail_wallpaper=passed") != (homeOnly ? 1 : 0) ||
                markers.Count(row => row == "viora_https_winui_home_detail_play=passed") != (homePlay ? 1 : 0) ||
                markers.Count(row => row == "viora_https_winui_home_detail_play_keyboard=passed") != (homePlay && !homeMouse && !homeLifecycle ? 1 : 0) ||
                markers.Count(row => row == "viora_https_winui_home_detail_play_mouse=passed") != (homeMouse ? 1 : 0) ||
                markers.Count(row => row == "viora_https_winui_home_detail_play_lifecycle=passed") != (homeLifecycle ? 1 : 0) ||
                markers.Count(row => row == "viora_https_winui_home_pointer=passed") != (homePointer ? 1 : 0) ||
                markers.Count(row => row == "viora_https_winui_home_pointer_ownership=passed") != (homePointer ? 1 : 0) ||
                markers.Count(row => row == "viora_https_winui_home_vertical_reveal=passed") != (homePointer ? 1 : 0) ||
                markers.Count(row => row == "viora_https_winui_shell_library=passed") != ((mode == "shell-smoke" || homeOnly) ? 1 : 0))
            {
                var allowedStages = new HashSet<string>(StringComparer.Ordinal)
                {
                    "viora_home_probe=mounting", "viora_home_probe=cards-loaded", "viora_home_probe=second-focused",
                    "viora_home_probe=late-art-assigned", "viora_home_probe=green-pixels", "viora_home_probe=first-refocused",
                    "viora_home_probe=blue-pixels", "viora_home_probe=unmounting",
                };
                string trace = string.Join(", ", markers.Where(allowedStages.Contains));
                int proof = markers.Count(row => row == marker);
                int home = markers.Count(row => row == "viora_winui_home_artwork_focus=passed");
                int art = markers.Count(row => row == "viora_https_winui_artwork_loaded=passed");
                int shell = markers.Count(row => row == "viora_https_winui_shell_library=passed");
                throw new InvalidOperationException($"Hosted HTTPS fixture window failed (provider {provider}, {mode}, " +
                    $"relogin={relogin}, exit=0x{unchecked((uint)process.ExitCode):X8}, proof={proof}, " +
                    $"home={home}, art={art}, shell={shell}, " +
                    $"ranges={Volatile.Read(ref ranges)}, stages=[{trace}]): {errors}");
            }
            if (pointerAbort is not null)
                await pointerAbort.Task.WaitAsync(TimeSpan.FromSeconds(2));
            if (metadataAbort is not null)
                await metadataAbort.Task.WaitAsync(TimeSpan.FromSeconds(2));
            server.Verify(); // Rejects wrong accounts, redirects, requests outside Range, all progress writes.
            if (relogin)
            {
                // Existing smoke consumers still expect exactly one ordinary
                // marker for each provider, plus independent Home and relogin proofs.
                Console.WriteLine("viora_https_winui_current_artwork_401=passed");
                continue;
            }
            string name = provider == 1 ? "emby" : "jellyfin";
            if (homePlay)
            {
                Console.WriteLine($"viora_https_winui_home_detail_play_{(homeLifecycle ? "lifecycle" : homeMouse ? "mouse" : "keyboard")}_{name}=passed");
                if (homeMouse) Console.WriteLine($"viora_https_winui_home_detail_play_{name}=passed");
                continue;
            }
            if (homeOnly)
            {
                Console.WriteLine($"viora_https_winui_home_legacy_copy_{name}=passed");
                Console.WriteLine($"viora_https_winui_home_detail_wallpaper_{name}=passed");
                Console.WriteLine($"viora_https_winui_home_pointer_{name}=passed");
                Console.WriteLine($"viora_https_winui_home_pointer_ownership_{name}=passed");
                Console.WriteLine($"viora_https_winui_home_vertical_reveal_{name}=passed");
            }
            Console.WriteLine(homeOnly ? $"viora_https_winui_home_handoff_{name}=passed" : verifyResume
                ? $"viora_https_winui_{mode.Replace('-', '_')}_{name}=passed" : $"viora_https_winui_window_{name}=passed");
        }
    }

    private const int Emby = 1;
    private const string ArtPath = "/Items/film-tv/Images/Backdrop/0?MaxWidth=1920&MaxHeight=1080&Format=Jpg";

    // Hold a real fixture 401 while the same still-authorized account
    // replaces its catalog generation. The previous request is not cancelled
    // by the caller; the transport must discard the actual late reply.
    private static async Task VerifyRetiredArtwork401Async(Fixture server, X509Certificate2 root)
    {
        const string prefix = "/fixture/emby";
        string token = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
        ExpectFirstCatalog(server, prefix, token);
        using var client = new Client(server.Origin + "/fixture", Emby, server.Port, root);
        var probe = await client.DiscoverAsync();
        var account = await client.LoginAsync(probe);
        var view = (await client.ListCatalogViewsAsync(account)).Single();
        var old = (await client.ListCatalogItemsAsync(account, view))[2];

        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        server.Expect(Emby, prefix + ArtPath, "", token, status: 401, beforeReply: async _ =>
        {
            entered.TrySetResult();
            await release.Task;
        });
        var delayed = client.ReadHomeArtworkAsync(account, old, Client.HomeArtworkRole.Backdrop);
        Client.CatalogEntry fresh;
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
            ExpectCatalogRows(server, prefix, token);
            fresh = (await client.ListCatalogItemsAsync(account, view))[2];
        }
        finally { release.TrySetResult(); }

        try
        {
            await delayed;
            throw new InvalidOperationException("A retired artwork 401 was treated as success.");
        }
        catch (Client.Failure ex) when (ex.Code == Client.Reason.Stale) { }
        if (client.OwnsCatalogEntry(account, old) || !client.OwnsCatalogEntry(account, fresh))
            throw new InvalidOperationException("A retired artwork 401 invalidated the new catalog.");

        server.Expect(Emby, prefix + ArtPath, "", token, status: 404);
        if (await client.ReadHomeArtworkAsync(account, fresh, Client.HomeArtworkRole.Backdrop) is not null)
            throw new InvalidOperationException("An absent current image returned content.");
        server.Verify();
        Console.WriteLine("viora_https_winui_retired_artwork_401=passed");
    }

    // The old account gets exactly one current artwork 401. A retry, metadata
    // request, or byte range is unexpected until explicit re-verification and login.
    private static void ExpectCurrentArtworkDenial(Fixture server, string prefix, string token)
    {
        ExpectFirstCatalog(server, prefix, token);
        server.Expect(Emby, prefix + ArtPath, "", token, status: 401);
    }

    private static void ExpectFirstCatalog(Fixture server, string prefix, string token)
    {
        server.Expect(Emby, prefix + "/System/Info/Public",
            JsonSerializer.Serialize(new { Id = Server, ProductName = "Emby Server" }));
        server.Expect(Emby, prefix + "/Users/AuthenticateByName",
            JsonSerializer.Serialize(new { ServerId = Server, User = new { Id = User }, AccessToken = token }));
        server.Expect(Emby, prefix + $"/Users/{User}/Views",
            """
            {"UserId":"fixture-user-tv","ServerId":"fixture-server-tv","StartIndex":0,"TotalRecordCount":1,
             "Items":[{"Id":"films","Name":"测试电影"}]}
            """, token);
        ExpectCatalogRows(server, prefix, token);
    }

    private static void ExpectCatalogRows(Fixture server, string prefix, string token) =>
        server.Expect(Emby, prefix + $"/Users/{User}/Items?ParentId=films&Recursive=true&IncludeItemTypes=Movie,Series" +
            "&StartIndex=0&Limit=100&EnableTotalRecordCount=true&SortBy=DateCreated,SortName&SortOrder=Descending" +
            "&Fields=ProductionYear,PremiereDate,ProviderIds,Overview,Genres,CommunityRating,OfficialRating,DateCreated," +
            "ChildCount,OriginalTitle,CriticRating,UserData,UserDataPlayCount,UserDataLastPlayedDate" +
            "&EnableImageTypes=Primary,Backdrop,Thumb,Logo&ImageTypeLimit=1",
            """
            {"UserId":"fixture-user-tv","ServerId":"fixture-server-tv","ParentId":"films",
             "StartIndex":0,"TotalRecordCount":3,"Items":[
              {"Id":"film-decoy-a","Name":"夜航","Type":"Movie"},
              {"Id":"film-decoy-b","Name":"星图","Type":"Movie"},
              {"Id":"film-tv","Name":"夜航","Type":"Movie","ParentId":"films","BackdropImageTags":["owned-wide"]}]}
            """, token);
}
