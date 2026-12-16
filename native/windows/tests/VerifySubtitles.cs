#!/usr/bin/env dotnet
#:include ../SubtitlePreference.cs
#:include ../SeekPreference.cs
#:include ../SeekPosition.cs
#:property PublishAot=false
using System.Diagnostics;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Runtime.InteropServices;
using System.Text;
using Viora.WinUI;

if (args.Length != 1 && args is not [_, "--window", _])
    throw new ArgumentException("Pass the Rust shared library and optionally --window <absolute Debug exe>.");
var library = Path.GetFullPath(args[0]);
NativeLibrary.SetDllImportResolver(typeof(SubtitlePreference).Assembly, (name, _, _) =>
    name == "viora_core" ? NativeLibrary.Load(library) : IntPtr.Zero);
SeekPosition.CheckAbi();

static void Check(bool value, string what)
{
    if (!value) throw new InvalidOperationException("Subtitle check failed: " + what);
}

var root = Directory.CreateTempSubdirectory("viora-subtitle-test-");
try
{
    var store = new SubtitlePreference(root.FullName);
    var seek = new SeekPreference(Path.Combine(root.FullName, "seek-step-v1"));
    seek.Write(30);
    Check(store.Read() == (SubtitleChoice.Auto, true), "missing must mean follow source");
    foreach (var choice in Enum.GetValues<SubtitleChoice>())
    {
        store.Write(choice);
        Check(new SubtitlePreference(root.FullName).Read() == (choice, true), "saved preference lost on reopen");
    }
    try { store.Write((SubtitleChoice)5); throw new Exception("Unsupported preference written."); }
    catch (ArgumentOutOfRangeException) { }
    Check(store.Read() == (SubtitleChoice.Off, true) && seek.Read() == (30, true), "corrupt or overlapping settings");
    var path = Path.Combine(root.FullName, "subtitle-v1");
    foreach (string invalid in new[] { "", "5", "-1", "2.0", "2\n\n\n3", "X", "4\0" })
    {
        File.WriteAllText(path, invalid);
        Check(store.Read() == (SubtitleChoice.Auto, false), "corrupt preference must not disable captions");
    }
    var blocked = new SubtitlePreference(path);
    try { blocked.Write(SubtitleChoice.English); throw new Exception("Failed write reported success."); }
    catch (IOException) { }
}
finally { root.Delete(recursive: true); }

var tracks = new (string Language, string Title, bool External)[]
{
    ("chi","中英双语",false), ("en","English",true), ("en_GB","",false),
    ("zh-HK","",false), ("chi","简体中文",true), ("en","English",false),
};
Check(SubtitlePicker.Pick(SubtitleChoice.Auto, tracks) == null &&
      SubtitlePicker.Pick(SubtitleChoice.Off, tracks) == null, "auto/off decision");
Check(SubtitlePicker.Pick(SubtitleChoice.English, tracks) == 2, "first matching embedded wins equal score");
Check(SubtitlePicker.Pick(SubtitleChoice.ZhHans, tracks) == 4, "explicit simplified beats generic embedded");
Check(SubtitlePicker.Pick(SubtitleChoice.ZhHant, tracks) == 3, "Hong Kong language alias");
Check(SubtitlePicker.Pick(SubtitleChoice.ZhHant, tracks[..3]) == null, "no match changed platform default");
foreach (var invalid in new[]
{
    Enumerable.Repeat(("en", "", false), 129).ToArray(),
    Enumerable.Repeat((new string('a', 256), new string('b', 256), false), 128).ToArray(),
    new[] { ("en", "English", false), ("zh", new string('中', 86), true) },
})
{
    try { SubtitlePicker.Pick(SubtitleChoice.English, invalid); throw new Exception("Oversized snapshot accepted."); }
    catch (InvalidDataException) { }
}
try { SubtitlePicker.Pick(SubtitleChoice.ZhHans, [("zh", "\uD800", false)]); throw new Exception("Broken surrogate accepted."); }
catch (EncoderFallbackException) { }
Console.WriteLine("Windows subtitles: persisted choices, corrupt data, UTF-8 metadata, native ranking and bounds passed.");

if (args.Length == 3)
{
    string app = args[2];
    if (!OperatingSystem.IsWindows() || !Path.IsPathFullyQualified(app) ||
        Path.GetFileName(app) != "Viora.Native.Windows.exe" || !File.Exists(app))
        throw new ArgumentException("Expected an absolute path to the Windows Debug executable.");
    using (var pe = new PEReader(File.OpenRead(Path.ChangeExtension(app, ".dll"))))
    {
        var metadata = pe.GetMetadataReader();
        Check(metadata.MethodDefinitions.Any(id =>
            metadata.StringComparer.Equals(metadata.GetMethodDefinition(id).Name, "RunSubtitleSmoke")),
            "isolated Debug subtitle harness not present");
    }
    var start = new ProcessStartInfo(app)
    {
        UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true,
        WorkingDirectory = Path.GetDirectoryName(app)!,
    };
    start.Environment["VIORA_DEBUG_SUBTITLE_SMOKE"] = "1";
    foreach (var name in new[] { "VIORA_DEBUG_PROVIDER", "VIORA_DEBUG_CATALOG", "VIORA_DEBUG_DOWNLOADS_SMOKE",
                                 "VIORA_DEBUG_CATALOG_SMOKE", "VIORA_DEBUG_EXPECTED_RESUME" })
        start.Environment.Remove(name);
    using var child = Process.Start(start) ?? throw new InvalidOperationException("WinUI process failed to start.");
    var stdout = child.StandardOutput.ReadToEndAsync();
    var stderr = child.StandardError.ReadToEndAsync();
    try { await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(40)); }
    catch (TimeoutException)
    {
        if (!child.HasExited) child.Kill();
        throw new TimeoutException("WinUI subtitle process timed out.");
    }
    const string marker = "VIORA_WINUI_SUBTITLES: preference restored, native selection and cue verified, manual track preserved.";
    var output = await stdout;
    var errors = await stderr;
    Check(child.ExitCode == 0 && output.Split('\n', StringSplitOptions.TrimEntries).Count(s => s == marker) == 1,
        $"WinUI subtitle harness exited {child.ExitCode}: {errors}\n{output}");
    Console.WriteLine(marker);
}
