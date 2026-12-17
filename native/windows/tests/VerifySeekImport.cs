#!/usr/bin/env dotnet
#:include ../SeekImportPlan.cs
#:include ../SeekPosition.cs
#:include ../SeekPreference.cs
#:property PublishAot=false
using System.Runtime.InteropServices;
using System.Text;
using Viora.WinUI;

if (args.Length is < 1 or > 2) throw new ArgumentException("Usage: VerifySeekImport <native Rust library> [synthetic plan]");
var core = Path.GetFullPath(args[0]);
NativeLibrary.SetDllImportResolver(typeof(SeekPosition).Assembly,
    (name, _, _) => name == "viora_core" ? NativeLibrary.Load(core) : IntPtr.Zero);
SeekPosition.CheckAbi();

const string valid = """
    {"dryRun":true,"windows":{"seek-step-v1":15,"subtitle-v1":3},
     "android-tv":{"native_seek_step_v1":15,"native_subtitle_v1":3,"native_buffer_mib_v1":256},
     "skipped":{"otherConfigFields":1,"otherPlaybackFields":2}}
    """;
static SeekImportPlan Parse(string text) => SeekImportPlan.Parse(Encoding.UTF8.GetBytes(text));
static void Check(bool condition, string detail)
{
    if (!condition) throw new InvalidOperationException(detail);
}
static void Reject(string candidate)
{
    try { _ = Parse(candidate); }
    catch (InvalidDataException) { return; }
    throw new InvalidOperationException("Invalid plan was accepted.");
}

if (args.Length == 2) Check(SeekImportPlan.Read(args[1]).Seconds == 15, "Synthetic Python planner output rejected");
foreach (int seconds in new[] { 5, 10, 15, 30 })
    Check(Parse(valid.Replace(":15", $":{seconds}", StringComparison.Ordinal)).Seconds == seconds, "Allowed step failed");
Check(Parse(valid.Replace(",\"subtitle-v1\":3", "").Replace(",\"native_subtitle_v1\":3", "")
    .Replace(",\"native_buffer_mib_v1\":256", "")).Seconds == 15, "Missing optional choices rejected");
Check(Parse(valid.PadRight(SeekImportPlan.MaxBytes, ' ')).Seconds == 15, "Maximum-size valid plan rejected");
Reject(valid.PadRight(SeekImportPlan.MaxBytes + 1, ' '));
foreach (var bad in new[]
{
    "{}", "[]", valid + " {}", valid.Replace("\"dryRun\":true", "\"dryRun\":false"),
    valid.Replace("\"dryRun\":true", "\"dryRun\":true,\"dryRun\":true"),
    valid.Replace("\"seek-step-v1\":15", "\"seek-step-v1\":15,\"seek-step-\\u00761\":15"),
    valid.Replace("\"seek-step-v1\":15", "\"seek-step-v1\":10"),
    valid.Replace("\"seek-step-v1\":15", "\"seek-step-v1\":15.0"),
    valid.Replace("\"seek-step-v1\":15", "\"seek-step-v1\":15e0"),
    valid.Replace("\"seek-step-v1\":15", "\"seek-step-v1\":\"15\""),
    valid.Replace("\"seek-step-v1\":15", "\"seek-step-v1\":null"),
    valid.Replace(":15", ":11"), valid.Replace("\"seek-step-v1\":15,", ""),
    valid.Replace("\"otherConfigFields\":1", "\"otherConfigFields\":-0"),
    valid.Replace("\"otherConfigFields\":1", "\"otherConfigFields\":2147483648"),
    valid.Replace("\"otherPlaybackFields\":2", "\"unexpected\":2"),
    valid.Replace("\"native_subtitle_v1\":3", "\"native_subtitle_v1\":2"),
    valid.Replace(",\"native_subtitle_v1\":3", ""),
    valid.Replace("\"native_buffer_mib_v1\":256", "\"native_buffer_mib_v1\":62"),
    valid.Replace("\"native_buffer_mib_v1\":256", "\"unknown\":256"),
    valid.Replace("\"subtitle-v1\":3", "\"subtitle-v1\":{ \"value\":3 }"),
    valid.Replace("\"dryRun\":true", "\"dryRun\":true,\"payload\":{}"),
})
    Reject(bad);
try
{
    SeekImportPlan.Parse(new byte[] { 0xff, 0x00, 0x01 });
    throw new InvalidOperationException("Invalid UTF-8 accepted.");
}
catch (InvalidDataException) { }

var dir = Directory.CreateTempSubdirectory("viora-seek-import-");
try
{
    string path = Path.Combine(dir.FullName, "seek-step-v1");
    string subtitle = Path.Combine(dir.FullName, "subtitle-v1");
    File.WriteAllText(subtitle, "2\n");
    var store = new SeekPreference(path);
    var first = store.PrepareImport();
    Check(first.Readable && first.Seconds == 10 && !first.State.Exists, "Missing native default not distinguished");
    _ = Parse(valid); // A preview is pure until the user confirms.
    Check(!File.Exists(path), "Preview/Cancel wrote to native settings");
    Check(store.ConfirmImport(first, 10) == SeekPreference.ImportResult.Unchanged && !File.Exists(path),
        "No-op materialized the default");
    Check(store.ConfirmImport(first, Parse(valid).Seconds) == SeekPreference.ImportResult.Saved &&
        new SeekPreference(path).Read() == (15, true), "Confirmed native step did not survive reopen");
    Check(store.ConfirmImport(first, 30) == SeekPreference.ImportResult.Stale, "Reused stale snapshot");

    var aba = store.PrepareImport();
    var other = new SeekPreference(Path.Combine(dir.FullName, ".", "seek-step-v1"));
    other.Write(5);
    other.Write(15);
    Check(store.ConfirmImport(aba, 30) == SeekPreference.ImportResult.Stale, "Normal write ABA missed");
    Check(store.Read() == (15, true), "Stale confirmation changed the native value");

    var failure = new SeekPreference(path, () => throw new IOException("Synthetic pre-rename failure."));
    try
    {
        _ = failure.ConfirmImport(failure.PrepareImport(), 30);
        throw new InvalidOperationException("Pre-rename failure reported success.");
    }
    catch (IOException) { }
    Check(new SeekPreference(path).Read() == (15, true) && Directory.GetFiles(dir.FullName, "*.tmp").Length == 0,
        "Pre-rename failure lost the good old setting or left a temp file");

    using var locked = new ManualResetEventSlim();
    using var release = new ManualResetEventSlim();
    var blocking = new SeekPreference(path, () =>
    {
        locked.Set();
        Check(release.Wait(TimeSpan.FromSeconds(4)), "Test did not release concurrent writer");
    });
    var pending = store.PrepareImport();
    var writing = Task.Run(() => blocking.Write(30));
    Task<SeekPreference.ImportResult>? competing = null;
    try
    {
        Check(locked.Wait(TimeSpan.FromSeconds(4)), "Ordinary writer never obtained lock");
        competing = Task.Run(() => other.ConfirmImport(pending, 5));
    }
    finally { release.Set(); }
    await writing;
    Check(await competing! == SeekPreference.ImportResult.Stale && store.Read() == (30, true),
        "Concurrent ordinary writer and import overwrote one another");

    var beforeCorrupt = store.PrepareImport();
    File.WriteAllText(path, "bad");
    Check(store.ConfirmImport(beforeCorrupt, 5) == SeekPreference.ImportResult.Unreadable &&
        File.ReadAllText(path) == "bad", "Import silently repaired a corrupt current setting");
    Check(File.ReadAllText(subtitle) == "2\n", "Seek import wrote the unrelated subtitle choice");
}
finally { dir.Delete(recursive: true); }
Console.WriteLine("Seek import: strict synthetic plan, bounds, cancel/no-op, stale/reuse/ABA, concurrent write, failed replacement and reopen passed.");
