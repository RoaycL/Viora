using System.Diagnostics;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;

internal static class DebugPlayerSmoke
{
    internal static async Task Run(string app, string method, string flag, string marker, int? catalogPort = null,
        string flagValue = "1")
    {
        if (!OperatingSystem.IsWindows() || !Path.IsPathFullyQualified(app) ||
            Path.GetFileName(app) != "Viora.Native.Windows.exe" || !File.Exists(app))
            throw new ArgumentException("Expected an absolute path to the Windows Debug executable.");
        using (var pe = new PEReader(File.OpenRead(Path.ChangeExtension(app, ".dll"))))
        {
            var metadata = pe.GetMetadataReader();
            if (!metadata.MethodDefinitions.Any(id =>
                metadata.StringComparer.Equals(metadata.GetMethodDefinition(id).Name, method)))
                throw new InvalidOperationException($"Missing isolated Debug harness: {method}.");
        }
        var start = new ProcessStartInfo(app)
        {
            UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true,
            WorkingDirectory = Path.GetDirectoryName(app)!,
        };
        foreach (var name in new[] { "VIORA_DEBUG_PROVIDER", "VIORA_DEBUG_CATALOG", "VIORA_DEBUG_DOWNLOADS_SMOKE",
                                     "VIORA_DEBUG_CATALOG_SMOKE", "VIORA_DEBUG_EXPECTED_RESUME",
                                     "VIORA_DEBUG_SUBTITLE_SMOKE", "VIORA_DEBUG_AUDIO_SMOKE", "VIORA_DEBUG_SEARCH_SMOKE",
                                     "VIORA_DEBUG_RATE_SMOKE" })
            start.Environment.Remove(name);
        if (catalogPort is { } port)
        {
            start.Environment["VIORA_DEBUG_PROVIDER"] = $"emby:{port}";
            start.Environment["VIORA_DEBUG_CATALOG"] = "1";
        }
        start.Environment[flag] = flagValue;
        using var child = Process.Start(start) ?? throw new InvalidOperationException("WinUI process failed to start.");
        var stdout = child.StandardOutput.ReadToEndAsync();
        var stderr = child.StandardError.ReadToEndAsync();
        try { await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(40)); }
        catch (TimeoutException)
        {
            if (!child.HasExited) child.Kill();
            throw new TimeoutException($"WinUI {method} process timed out.");
        }
        var output = await stdout;
        var errors = await stderr;
        var lines = output.Split('\n', StringSplitOptions.TrimEntries);
        if (child.ExitCode != 0 || lines.Count(s => s == marker) != 1)
            throw new InvalidOperationException($"WinUI {method} exited {child.ExitCode}: {errors}\n{output}");
        foreach (var line in lines.Where(s => s.StartsWith("VIORA_WINUI_TRACK: ", StringComparison.Ordinal)))
            Console.WriteLine(line);
        Console.WriteLine(marker);
    }
}
