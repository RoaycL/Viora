#!/usr/bin/env dotnet
#:include ../CatalogPreview.cs
#:include ../DownloadsFixture.cs
#:include ../DownloadRangeLoopback.cs
#:include ../DownloadsTask.cs
#:include DownloadRangeLoopback.cs
#:property PublishAot=false
using System.Diagnostics;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Runtime.InteropServices;
using Viora.WinUI;
using Result = Viora.WinUI.DownloadsFixture.Outcome;

if (args.Length != 2 && args is not [_, _, "--window", _])
    throw new ArgumentException("Pass the Rust core and synthetic MP4 paths, optionally --window <absolute Debug exe>.");
string library = Path.GetFullPath(args[0]);
NativeLibrary.SetDllImportResolver(typeof(DownloadsFixture).Assembly, (name, _, _) =>
    name == "viora_core" ? NativeLibrary.Load(library) : IntPtr.Zero);
var clip = File.ReadAllBytes(args[1]);
Check(CatalogPreview.IsFixtureClip(clip), "Expected the exact synthetic clip.");
if (args.Length == 2)
{
    await DownloadRangeLoopback.VerifyAsync(clip);
    await DownloadRangeLoopback.VerifyControlsAsync(clip);
    await DownloadRangeLoopback.VerifyRestartAsync(clip);
}

var temp = Directory.CreateTempSubdirectory("viora-winui-downloads-contract-");
string index = Path.Combine(temp.FullName, DownloadsFixture.IndexFile);
string media = Path.Combine(temp.FullName, DownloadsFixture.MediaFile);
string part = media + ".part";
string complete = DownloadsFixture.CompletedIndex;
try
{
    Expect(Result.IndexMissing);
    File.WriteAllText(index, "");
    Expect(Result.InvalidIndex);
    File.WriteAllText(index, new string('x', 1025));
    Expect(Result.InvalidIndex);
    File.WriteAllBytes(index, [0xC3, 0x28]);
    Expect(Result.InvalidIndex);
    File.WriteAllText(index, DownloadsFixture.EmptyIndex);
    Expect(Result.Empty);
    File.WriteAllText(index, complete + "\n../../outside.mp4");
    Expect(Result.InvalidIndex);

    File.WriteAllText(index, complete);
    Expect(Result.FileMissing);
    Directory.CreateDirectory(media);
    try { Expect(Result.Unavailable); }
    finally { Directory.Delete(media); }
    File.WriteAllBytes(part, clip);
    Expect(Result.Uncommitted);
    File.Move(part, media);
    File.WriteAllBytes(part, clip);
    Expect(Result.Uncommitted); // ambiguous commit while a part still exists
    File.Delete(part);

    File.WriteAllBytes(media, clip[..^1]);
    Expect(Result.InvalidSize);
    var wrong = (byte[])clip.Clone();
    wrong[^1] ^= 1;
    File.WriteAllBytes(media, wrong);
    Expect(Result.Unverified);
    File.WriteAllBytes(media, clip);
    foreach (var (original, substitute) in new[]
    {
        ("synthetic-emby", "other-server"),
        ("fixture-user-id", "other-account"),
        ("\na\n", "\nother-item\n"),
        ("\nsecond\n", "\nfirst\n"),
    })
    {
        File.WriteAllText(index, complete.Replace(original, substitute, StringComparison.Ordinal));
        Expect(Result.WrongCopy);
    }

    var metadata = complete.Split('\n');
    metadata[^1] = "-1";
    File.WriteAllText(index, string.Join('\n', metadata));
    Expect(Result.Unverified);
    metadata = complete.Split('\n');
    metadata[^3] = "1";
    File.WriteAllText(index, string.Join('\n', metadata));
    Expect(Result.Uncommitted);

    File.WriteAllText(index, complete);
    var snapshot = DownloadsFixture.Read(temp.FullName);
    Check(snapshot is { Result: Result.Ready, Clip: { } bytes } && bytes.SequenceEqual(clip),
        "Verified local clip was not passed byte-for-byte.");
    File.Delete(media);
    Expect(Result.FileMissing);  // a stale Ready snapshot cannot authorize a new read
    if (OperatingSystem.IsLinux()) // Windows runner may not have the symbolic-link privilege
    {
        File.WriteAllBytes(part + ".target", clip);
        try
        {
            File.CreateSymbolicLink(media, part + ".target");
            Expect(Result.Unavailable); // even a symlink to the exact clip must not be opened
        }
        finally { File.Delete(part + ".target"); }
    }
}
finally
{
    File.Delete(index);
    File.Delete(media);
    File.Delete(part);
    temp.Delete();
}
Console.WriteLine("Windows offline fixture contract passed: exact clip, stale/missing, malformed, partial and wrong identity.");

if (args.Length == 4)
{
    string app = args[3];
    if (!OperatingSystem.IsWindows() || !Path.IsPathFullyQualified(app) ||
        Path.GetFileName(app) != "Viora.Native.Windows.exe" || !File.Exists(app))
        throw new ArgumentException("Supply an absolute path to the WinUI Debug executable, on Windows.");
    // Never start a Release or stale application, which would use its normal user profile.
    using (var pe = new PEReader(File.OpenRead(Path.ChangeExtension(app, ".dll"))))
    {
        var metadata = pe.GetMetadataReader();
        foreach (var method in new[] { "RunDownloadsSmoke", "VerifyDownloadButtonsAsync" })
            Check(metadata.MethodDefinitions.Any(id =>
                metadata.StringComparer.Equals(metadata.GetMethodDefinition(id).Name, method)),
                "This app lacks the isolated Downloads smoke entry point: " + method);
    }
    var start = new ProcessStartInfo(app)
    {
        UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true,
        WorkingDirectory = Path.GetDirectoryName(app)!,
    };
    start.Environment["VIORA_DEBUG_CATALOG"] = "1";
    start.Environment["VIORA_DEBUG_DOWNLOADS_SMOKE"] = "1";
    start.Environment.Remove("VIORA_DEBUG_CATALOG_SMOKE");
    start.Environment.Remove("VIORA_DEBUG_PROVIDER");
    start.Environment.Remove("VIORA_DEBUG_EXPECTED_RESUME");
    async Task Launch(string marker, params string[] arguments)
    {
        start.ArgumentList.Clear();
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        using var child = Process.Start(start) ?? throw new InvalidOperationException("WinUI process did not launch.");
        var output = child.StandardOutput.ReadToEndAsync();
        var errors = child.StandardError.ReadToEndAsync();
        try { await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(40)); }
        catch (TimeoutException)
        {
            if (!child.HasExited) child.Kill();
            throw new TimeoutException("WinUI Downloads did not exit. Interactive desktop/runtime may be unavailable.");
        }
        var lines = (await output).Split('\n', StringSplitOptions.TrimEntries);
        var detail = await errors;
        Check(child.ExitCode == 0 && lines.Count(line => line == marker) == 1,
            $"WinUI Downloads failed (exit {child.ExitCode}): {detail}\n{string.Join('\n', lines)}");
        Console.WriteLine(marker);
    }

    await Launch(DownloadsFixture.WindowMarker);
    await Launch(DownloadRangeLoopback.WindowMarker, "--viora-download-transfer");
    using var scope = new DownloadRangeLoopback.RestartScope();
    var id = scope.Id.ToString("N");
    await Launch(DownloadRangeLoopback.PauseMarker, "--viora-download-pause", id);
    Check(DownloadsFixture.Read(scope.Root, DownloadsFixture.PausedIndex(DownloadRangeLoopback.Cut, scope.Id)).Result
        == Result.Paused && File.ReadAllBytes(Path.Combine(scope.Root, DownloadsFixture.MediaFile + ".part"))
            .SequenceEqual(clip[..DownloadRangeLoopback.Cut]), "Checkpoint missing after app exit.");
    await Launch(DownloadRangeLoopback.RestartMarker, "--viora-download-restore", id);
    Check(DownloadsFixture.Read(scope.Root).Clip?.SequenceEqual(clip) == true, "Restart did not persist exact sample.");
}

void Expect(Result expected)
{
    var snapshot = DownloadsFixture.Read(temp.FullName);
    Check(snapshot.Result == expected && snapshot.Clip is null,
        $"Expected {expected} with no bytes, got {snapshot.Result} (clip: {snapshot.Clip is not null}).");
}

static void Check(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
}
