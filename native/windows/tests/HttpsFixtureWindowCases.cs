using System;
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
        if (launch.Provider != 1 || launch.Port != server.Port || !launch.Smoke ||
            launch.Base != server.Origin + "/fixture" || !accepted.RawData.SequenceEqual(root.RawData))
            throw new InvalidOperationException("Synthetic launch did not bind the assigned endpoint and root.");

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

    internal static async Task Run(Fixture server, X509Certificate2 root, string path, string samplePath)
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
        foreach (int provider in new[] { 1, 2 })
        {
            string prefix = provider == 1 ? "/fixture/emby" : "/fixture";
            string token = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
            HttpsCatalogCases.ExpectWindow(server, provider, prefix, token);
            int ranges = 0;
            server.ServeVerifiedRanges(provider, prefix + "/Videos/film-tv/stream.mp4?Static=true&MediaSourceId=clip-tv",
                token, sample, (_, _) => Interlocked.Increment(ref ranges));
            var start = new ProcessStartInfo(path)
            {
                WorkingDirectory = Path.GetDirectoryName(path)!, UseShellExecute = false,
                RedirectStandardOutput = true, RedirectStandardError = true,
            };
            foreach (string arg in new[] { HttpsFixtureLaunch.Flag, provider == 1 ? "emby" : "jellyfin",
                server.Port.ToString(), Convert.ToBase64String(root.RawData), "smoke" })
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
            if (process.ExitCode != 0 || !string.IsNullOrEmpty(errors) || Volatile.Read(ref ranges) == 0 ||
                output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).Count(row => row == "viora_https_winui_window=passed") != 1)
                throw new InvalidOperationException($"Hosted HTTPS fixture window failed (provider {provider}): {errors}");
            server.Verify(); // Rejects wrong accounts, redirects, requests outside Range, all progress writes.
            Console.WriteLine($"viora_https_winui_window_{(provider == 1 ? "emby" : "jellyfin")}=passed");
        }
    }
}
