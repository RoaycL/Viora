using System.Runtime.InteropServices;
using System.Text.Json;
using Viora.WinUI.EngineTrial;
using Level = uniffi.viora_engine.Level;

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
        var sink = new AppLog.Sink();
        sink.Log(Level.Warn, "provider=fnos operation=/item/list page=2 offset=1000 expected=1400 reason=short_page");
        sink.Log(Level.Warn, "provider=fnos operation=/favorite/list page=1 offset=0 expected=-1 reason=invalid_total");
        sink.Log(Level.Warn, "provider=plex stage=page offset=40 expected=48 reason=wrong_offset");
        sink.Log(Level.Warn, "operation=webdav_sync mode=Auto attempt=2 outcome=conflict retry=true");
        sink.Log(Level.Info, "operation=update stage=check errorCode=transport retry=proxy");
        sink.Log(Level.Warn, "operation=update stage=verify reason=size received=100 expected=Some(200)");
        sink.Log(Level.Info, "operation=update stage=http hop=2 status=302");
        sink.Log(Level.Warn, "operation=danmaku_search serverIndex=3 errorCode=transport");
        sink.Log(Level.Warn, "emby Items stage=page offset=0 count=missing reason=malformed_page");
        sink.Log(Level.Debug, "provider=plex stage=page reason=never-log-this");
        sink.Log(Level.Info, "operation=preload stage=handoff outcome=hit copied=65536 url=never-log-this");
        sink.Log(Level.Warn, "provider=plexish stage=page reason=never-log-this");
        sink.Log(Level.Warn, "provider=fnos operation=/private/list reason=never-log-this");
        sink.Log(Level.Warn, "operation=download stage=transfer outcome=error https://example.invalid/never-log-this reason=never-log-this");
        sink.Log(Level.Warn, "operation=webdav_sync mode=never-log-this attempt=never-log-this retry=never-log-this url=https://example.invalid/never-log-this");
        Parallel.For(0, 50, _ => AppLog.Write("operation=test"));
        try { throw new COMException("https://example.invalid/?token=never-log-this", unchecked((int)0x80070490)); }
        catch (COMException e) { AppLog.Fault("Xaml", new InvalidOperationException("never-log-this", e)); }
        // WinRT's throw helper can be the only frame on the exception at first chance.
        var marker = new COMException("never-log-this", unchecked((int)0x80070490));
        void FirstChance(object? _, System.Runtime.ExceptionServices.FirstChanceExceptionEventArgs args)
        {
            if (ReferenceEquals(args.Exception, marker)) AppLog.XamlFailure(marker);
        }
        AppDomain.CurrentDomain.FirstChanceException += FirstChance;
        try { TriggerXamlError(marker); }
        catch (COMException e) when (ReferenceEquals(e, marker)) { AppLog.XamlFailure(marker); }
        finally { AppDomain.CurrentDomain.FirstChanceException -= FirstChance; }
        AppLog.Stop();
        var lines = File.ReadAllLines(Directory.GetFiles(runtime).Single());
        var records = lines.Select(l => JsonSerializer.Deserialize<JsonElement>(l)).ToArray();
        var engine = records.Where(r => r.GetProperty("kind").GetString() == "engine").Select(r => r.GetProperty("data")).ToArray();
        bool Has(params (string Key, string Value)[] fields) => engine.Any(row =>
            fields.All(f => row.TryGetProperty(f.Key, out var v) && v.GetString() == f.Value));
        check(Has(("provider", "fnos"), ("operation", "library_items"), ("page", "2"), ("reason", "short_page")) &&
              Has(("provider", "fnos"), ("operation", "favorites"), ("expected", "-1")) &&
              Has(("provider", "plex"), ("stage", "page"), ("offset", "40"), ("reason", "wrong_offset")) &&
              Has(("provider", "emby"), ("count", "missing")), "engine logs preserve provider-specific pagination failures");
        check(Has(("mode", "Auto"), ("attempt", "2"), ("retry", "true")) && Has(("serverIndex", "3")) &&
              Has(("stage", "check"), ("retry", "proxy")) && Has(("hop", "2"), ("status", "302")) &&
              Has(("received", "100"), ("expected", "200")), "engine logs preserve bounded retry, server and update diagnostics");
        check(Has(("operation", "preload"), ("stage", "handoff"), ("outcome", "hit"), ("copied", "65536")),
            "the engine reports consumed preload bytes separately from attempted reads");
        check(engine.Length == 12 && !AppLog.Text("").Contains("never-log-this") && lines.All(l => !l.Contains("never-log-this")),
            "engine log export and disk reject private details, free text, debug and unknown provider prefixes");
        check(records.Count(r => r.GetProperty("kind").GetString() == "app") == 50 &&
            records.First().GetProperty("kind").GetString() == "start" && records.Last().GetProperty("kind").GetString() == "exit" &&
            lines.Any(l => l.Contains("workingSet") && l.Contains("handles") && l.Contains("managedBytes") && l.Contains("threads")),
            "startup, memory, concurrent writes and exit are complete JSON lines");
        check(lines.Any(l => l.Contains("0x80070490") && l.Contains("AppLogTest") && l.Contains("Library")) &&
              lines.All(l => !l.Contains("never-log-this")), "nested COM failure includes page, HRESULT and stack without raw exception messages");
        var trace = records.Single(r => r.GetProperty("kind").GetString() == "exception" &&
            r.GetProperty("data").GetProperty("source").GetString() == "FirstChance");
        check(trace.GetProperty("data").TryGetProperty("callerStack", out var callers) &&
            callers.GetString()!.Contains(nameof(TriggerXamlError)) && !callers.GetString()!.Contains(".cs:") &&
            trace.GetProperty("page").GetString() == "Library",
            "first chance keeps the active caller without paths and suppresses a burst");
        var sample = records.First(r => r.GetProperty("kind").GetString() == "resources").GetProperty("data");
        check(sample.TryGetProperty("sampleHandleDelta", out var delta) && sample.TryGetProperty("gdiObjects", out var gdi) &&
            sample.TryGetProperty("userObjects", out var user) && (!OperatingSystem.IsWindows() ||
                (delta.ValueKind == JsonValueKind.Number && gdi.GetInt32() >= 0 && user.GetInt32() >= 0)),
            "resource samples distinguish process handles, UI handles and changes during collection");
        AppLog.Start(unrelated); // A file instead of a writable directory.
        AppLog.Write("operation=read_only");
        AppLog.Stop();
        check(AppLog.Text("").Contains("read_only"), "export still works if disk logging fails");
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static void TriggerXamlError(COMException error) => throw error;
}
