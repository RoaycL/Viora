using System;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using static Viora.WinUI.ProviderDiscovery;

namespace Viora.WinUI;

// Transport check only. The Windows provider runs on the CI host; the actual
// Android provider runs inside the disposable TV emulator against the same store.
internal static class ProviderHandoff
{
    internal static async Task RunAsync(byte[] clip, string serial)
    {
        if (Environment.GetEnvironmentVariable("GITHUB_ACTIONS") != "true" ||
            serial is not ("emulator-5580" or "emulator-5582"))
            throw new InvalidOperationException("Handoff requires the disposable TV CI emulator.");

        using var fixture = new ProviderLoopbackFixture(clip, expectedStopTicks: 2_500_000, tvHandoff: true);
        var endpoint = $"emby:{fixture.BaseUri.Port}";
        var deadline = TimeSpan.FromSeconds(5);
        async Task<CatalogItem> SelectAsync(FixtureLogin login) =>
            (await ProviderPreview.LoadAsync(endpoint, default, login)).Single(ProviderPreview.CanPlay);

        var primary = await ProviderPreview.ReadSampleAsync(await SelectAsync(FixtureLogin.Primary), default);
        if (primary.ResumeTicks != 0 || primary.Ticket is not { Session: "visit" } first ||
            (await ProviderPreview.ReportStopAsync(first, 250)).Response != StopResult.Confirmed)
            throw new InvalidOperationException("Windows failed to write the initial 250 ms bookmark.");

        var other = await SelectAsync(FixtureLogin.OtherAccount);
        var account = other.Library.Owner;
        var otherInfo = await ReadFixturePlaybackInfoAsync(account, other, "second", deadline, default);
        if (account.UserId != "fixture-other-id" || otherInfo.Playback is not { Session: "visit-other" } guest ||
            await ReportFixtureStopAsync(account, guest, 375, deadline, default) != StopResult.Confirmed)
            throw new InvalidOperationException("Failed to seed the independent 375 ms bookmark.");

        try { await ProbeTvAsync(serial, fixture.BaseUri.Port); }
        finally { Console.WriteLine($"TV handoff stages: {string.Join(", ", fixture.TvSteps)}"); }
        if (!fixture.TvSteps.SequenceEqual(new[] { "info", "read:2500000", "stop:1750000", "read:1750000", "refused" }))
            throw new InvalidOperationException("TV did not negotiate, read, rewind, verify and reject the foreign account.");

        var fresh = await ProviderPreview.ReadSampleAsync(await SelectAsync(FixtureLogin.ReturningClient), default);
        if (fresh.ResumeTicks != 1_750_000 || fresh.Ticket is not { Session: "visit-return" } reopened ||
            reopened.Library.Owner.UserId != first.Library.Owner.UserId ||
            reopened.Library.Owner.Token == first.Library.Owner.Token)
            throw new InvalidOperationException("A fresh Windows login did not observe the TV rewind.");
        if (await ObserveFixtureProgressAsync(account, guest, deadline, default) != (Result.Identified, 3_750_000L) ||
            fixture.FixtureStopAttempts.Count != 3 || !fixture.Stops.IsEmpty)
            throw new InvalidOperationException("Handoff affected another account or sent an extra stop.");

        Console.WriteLine("VIORA_HANDOFF: Windows 250 ms -> TV 175 ms -> Windows; other account 375 ms unchanged.");
    }

    private static async Task ProbeTvAsync(string serial, int port)
    {
        async Task<string> AdbAsync(string stage, int seconds, params string[] args)
        {
            var start = new ProcessStartInfo("adb")
            {
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true,
                ArgumentList = { "-s", serial },
            };
            foreach (var arg in args) start.ArgumentList.Add(arg);
            using var process = Process.Start(start) ?? throw new InvalidOperationException($"Cannot start adb for {stage}.");
            var output = process.StandardOutput.ReadToEndAsync();
            var errors = process.StandardError.ReadToEndAsync();
            try
            {
                await Task.WhenAll(process.WaitForExitAsync(), output, errors).WaitAsync(TimeSpan.FromSeconds(seconds));
            }
            catch (TimeoutException)
            {
                if (!process.HasExited) process.Kill(entireProcessTree: true);
                throw new TimeoutException($"TV handoff {stage} timed out.");
            }
            if (process.ExitCode != 0)
                throw new InvalidOperationException($"TV handoff {stage} failed (adb exit {process.ExitCode}).");
            return await output;
        }

        if ((await AdbAsync("emulator check", 10, "shell", "getprop", "ro.kernel.qemu")).Trim() != "1")
            throw new InvalidOperationException("Handoff target is not an emulator.");
        var number = port.ToString(CultureInfo.InvariantCulture);
        var socket = $"tcp:{number}";
        await AdbAsync("bind", 10, "reverse", "--no-rebind", socket, socket);
        bool passed = false;
        try
        {
            var output = await AdbAsync("instrumentation", 60, "shell", "am", "instrument", "-w", "-r",
                "-e", "handoffPort", number, "com.viora.nativeplayer.tv.test/com.viora.nativeplayer.tv.NativePlaybackSmoke");
            var lines = output.Split('\n').Select(line => line.TrimEnd('\r')).ToArray();
            if (!lines.Contains("INSTRUMENTATION_RESULT: viora_handoff_tv=passed") ||
                !lines.Contains("INSTRUMENTATION_CODE: -1"))
                throw new InvalidOperationException("TV handoff instrumentation did not pass.");
            passed = true;
        }
        finally
        {
            try { await AdbAsync("unbind", 10, "reverse", "--remove", socket); }
            catch (Exception error) when (!passed)
            {
                // Preserve the instrumentation failure. Cleanup alone must still fail the run.
                Console.Error.WriteLine($"TV handoff unbind also failed ({error.GetType().Name}).");
            }
        }
    }
}
