using System.Runtime.InteropServices;
using System.Text.Json;
using Viora.WinUI.EngineTrial;

internal static class AppLogTest
{
    public static void Run(Action<bool, string> check, string dir)
    {
        var folder = Path.Combine(dir, "roll");
        var day = DateTime.UtcNow.Date;
        new RollingLog(folder, 10).Append(day, "123456");
        new RollingLog(folder, 10).Append(day, "abcdef");
        var writer = new RollingLog(folder, 10);
        writer.Append(day.AddDays(1), "ok");
        check(Directory.GetFiles(folder).Length == 3, "daily and size log rollover survives restarting");
        var unrelated = Path.Combine(folder, "viora-notalogg-001.log");
        File.WriteAllText(unrelated, "keep");
        for (var i = 2; i <= 10; i++) writer.Append(day.AddDays(i), "abc");
        check(Directory.GetFiles(folder).Length == 6 && File.Exists(unrelated), "retention keeps five app logs and leaves unrelated files alone");

        var runtime = Path.Combine(dir, "diagnostics");
        AppLog.Start(runtime);
        AppLog.Page("Library");
        Parallel.For(0, 50, _ => AppLog.Write("operation=test"));
        try { throw new COMException("https://example.invalid/?token=never-log-this", unchecked((int)0x80070490)); }
        catch (COMException e) { AppLog.Fault("Xaml", new InvalidOperationException("never-log-this", e)); }
        AppLog.Stop();
        var lines = File.ReadAllLines(Directory.GetFiles(runtime).Single());
        var records = lines.Select(l => JsonSerializer.Deserialize<JsonElement>(l)).ToArray();
        check(records.Count(r => r.GetProperty("kind").GetString() == "app") == 50 &&
            records.First().GetProperty("kind").GetString() == "start" && records.Last().GetProperty("kind").GetString() == "exit" &&
            lines.Any(l => l.Contains("workingSet") && l.Contains("handles") && l.Contains("managedBytes") && l.Contains("threads")),
            "startup, memory, concurrent writes and exit are complete JSON lines");
        check(lines.Any(l => l.Contains("0x80070490") && l.Contains("AppLogTest") && l.Contains("Library")) &&
              lines.All(l => !l.Contains("never-log-this")), "nested COM failure includes page, HRESULT and stack without raw exception messages");
        AppLog.Start(unrelated); // A file instead of a writable directory.
        AppLog.Write("operation=read_only");
        AppLog.Stop();
        check(AppLog.Text("").Contains("read_only"), "export still works if disk logging fails");
    }
}
