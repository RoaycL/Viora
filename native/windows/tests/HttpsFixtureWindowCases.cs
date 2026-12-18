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
                   ("resume-continue", false, true) })
        {
            var selected = (string[])request.Clone();
            selected[5] = mode;
            var parsed = HttpsFixtureLaunch.Parse(selected);
            if (parsed.InShell != inShell || parsed.Smoke != smoke || parsed.Base != launch.Base ||
                parsed.HomeSmoke != (mode == "shell-home-smoke") ||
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
        byte[] sample = HttpsRangeCases.Sample(samplePath);
        (int Provider, string Mode)[] cases = verifyResume
            ? [(1, "resume-continue"), (2, "resume-continue"), (1, "resume-start"), (2, "resume-zero"),
               (1, "resume-unavailable"), (2, "resume-out-of-range"), (1, "resume-denied")]
            : [(1, "shell-smoke"), (2, "smoke"), (2, "shell-home-smoke")];
        foreach (var (provider, mode) in cases)
        {
            string prefix = provider == 1 ? "/fixture/emby" : "/fixture";
            string token = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
            bool homeOnly = mode == "shell-home-smoke";
            HttpsCatalogCases.ExpectWindow(server, provider, prefix, token, artwork: mode == "shell-smoke", homeOnly: homeOnly);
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
            bool noMedia = homeOnly || mode is "resume-unavailable" or "resume-denied";
            int ranges = 0;
            if (!noMedia) server.ServeVerifiedRanges(provider, prefix + "/Videos/film-tv/stream.mp4?Static=true&MediaSourceId=clip-tv",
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
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(40));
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
                markers.Count(row => row == "viora_winui_home_artwork_focus=passed") != (mode == "shell-smoke" ? 1 : 0) ||
                markers.Count(row => row == "viora_https_winui_artwork_loaded=passed") != (mode == "shell-smoke" ? 1 : 0) ||
                markers.Count(row => row == "viora_https_winui_home_handoff=passed") != (homeOnly ? 1 : 0) ||
                markers.Count(row => row == "viora_https_winui_home_backdrop=passed") != (homeOnly ? 1 : 0) ||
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
                    $"exit=0x{unchecked((uint)process.ExitCode):X8}, proof={proof}, home={home}, art={art}, shell={shell}, " +
                    $"ranges={Volatile.Read(ref ranges)}, stages=[{trace}]): {errors}");
            }
            server.Verify(); // Rejects wrong accounts, redirects, requests outside Range, all progress writes.
            string name = provider == 1 ? "emby" : "jellyfin";
            Console.WriteLine(homeOnly ? $"viora_https_winui_home_handoff_{name}=passed" : verifyResume
                ? $"viora_https_winui_{mode.Replace('-', '_')}_{name}=passed" : $"viora_https_winui_window_{name}=passed");
        }
    }
}
