#!/usr/bin/env dotnet
#:include ../SeekPosition.cs
#:include ../KeyboardSeek.cs
#:include ../SeekPreference.cs
#:property PublishAot=false
using System.Runtime.InteropServices;
using System.Text.Json;
using Viora.WinUI;

if (args.Length != 2)
    throw new ArgumentException("Usage: VerifySeek <playback-contract.json> <native Viora Rust library>");
var corePath = Path.GetFullPath(args[1]);
NativeLibrary.SetDllImportResolver(typeof(SeekPosition).Assembly, (name, _, _) =>
    name == "viora_core" ? NativeLibrary.Load(corePath) : IntPtr.Zero);
SeekPosition.CheckAbi();
if (SeekPosition.LocalResumeMs(999, 1_000, true) != 999 ||
    SeekPosition.LocalResumeMs(1_000, 1_000, true) != 0 ||
    SeekPosition.LocalResumeMs(999, 1_000, false) != 0)
    throw new InvalidDataException("Rust local resume failed duration/seekability boundaries.");

using var data = JsonDocument.Parse(File.ReadAllBytes(args[0]));
var cases = data.RootElement.GetProperty("cases").GetProperty("seekAndReport");
var input = cases.GetProperty("input");
var expected = cases.GetProperty("expected");
if (input.GetArrayLength() == 0 || input.GetArrayLength() != expected.GetArrayLength())
    throw new InvalidDataException("Missing seek vectors or mismatched results.");

for (var i = 0; i < input.GetArrayLength(); i++)
{
    var row = input[i];
    long target = SeekPosition.TargetMs(row.GetProperty("baseMs").GetInt64(),
        row.GetProperty("deltaMs").GetInt64(), row.GetProperty("durationMs").Deserialize<long?>());
    if (target != expected[i].GetProperty("positionMs").GetInt64())
        throw new InvalidDataException($"Seek vector {i} failed: got {target} ms.");
}
if (SeekPosition.TargetMs(10_000, 10_000, 20_000) != 20_000)
    throw new InvalidDataException("An exact-end seek is not an overshoot.");
if (SeekPosition.TargetMs(long.MaxValue, 10_000, -1) != long.MaxValue ||
    SeekPosition.TargetMs(-1, 10_000, null) != 10_000 ||
    SeekPosition.TargetMs(100, 10_000, 0) != 0 ||
    SeekPosition.TargetMs(100, long.MinValue, 15_000) != 0)
    throw new InvalidDataException("Extreme or unknown target did not remain in range.");
Console.WriteLine($"Seek passed: {input.GetArrayLength()} shared vectors + exact end + 4 extreme targets.");

// Same duration and shortcuts as test/player_page_test.dart, but use a monotonic test clock.
const long film = 1_200_000;
var seek = new KeyboardSeek();
if (seek.Jump(film, 5, 0) != 600_000 ||
    seek.Step(0, film, 1, minute: true, repeat: false, nowMs: 200) != 660_000 ||
    seek.TakeDue(800, out int remaining) != null || remaining != 200 ||
    seek.TakeDue(999, out remaining) != null || remaining != 1 ||
    seek.TakeDue(1_000, out remaining) != 660_000 ||
    seek.TakeDue(1_001, out remaining) != null || remaining != 0)
    throw new InvalidDataException("A stale timer committed early, twice or against the wrong base.");

seek.Step(0, film, 1, false, false, 0);
for (int i = 1; i <= 50; ++i)
{
    long target = seek.Step(0, film, 1, false, true, 100 * i);
    if (i == 14 && target != 94_000 || i == 15 && target != 118_000 ||
        i == 39 && target != 694_000 || i == 40 && target != 754_000)
        throw new InvalidDataException($"Wrong acceleration at {i * 100}ms: {target}.");
    if (seek.TakeDue(i * 100, out _) != null)
        throw new InvalidDataException("Repeat burst reached the decoder.");
}
if (seek.TakeDue(5_800, out _) != film - 1_000)
    throw new InvalidDataException("Long hold did not approach the end safely.");

seek.Step(1_000, film, 1, false, false, 10);
seek.Cancel(); // immediate drag, switch A → B, or close
if (seek.TakeDue(810, out _) != null ||
    seek.Step(15_000, film, -1, false, false, 900) != 5_000 ||
    seek.Jump(film, 0, 950) != 0 || seek.TakeDue(1_750, out _) != 0)
    throw new InvalidDataException("Cancelled source leaked or explicit zero was dropped.");

if (seek.Jump(long.MaxValue, 9, 10) != 8_301_034_833_169_298_226L ||
    seek.Jump(19, 9, 20) != 17 || seek.Step(0, 850, 1, false, false, 30) != 0 ||
    KeyboardSeek.Clock(59_999) != "00:59" || KeyboardSeek.Clock(3_600_000) != "1:00:00" ||
    KeyboardSeek.Clock(90_064_000) != "25:01:04")
    throw new InvalidDataException("Lost precision, negative seek, or 24-hour clock rollover.");
foreach (var bad in new Action[] { () => seek.Jump(0, 1, 40), () => seek.Jump(film, 10, 50),
                                   () => seek.Step(0, film, 0, false, false, 60) })
{
    try { bad(); throw new InvalidDataException("Accepted invalid seek input."); }
    catch (ArgumentOutOfRangeException) { }
}
if (seek.TakeDue(830, out _) != 0)
    throw new InvalidDataException("Rejected input mutated a pending seek.");
Console.WriteLine("Keyboard seek passed: burst coalescing, stale timer, long hold, cancellation, zero, duration extremes and clock.");


var dir = Directory.CreateTempSubdirectory("viora-seek-pref-");
try
{
    var prefPath = Path.Combine(dir.FullName, "seek-step-v1");
    var preference = new SeekPreference(prefPath);
    if (preference.Read() != (10, true)) throw new InvalidDataException("missing setting default");
    var configured = new KeyboardSeek(); // The same playback window throughout.
    configured.BeginSource(SeekPosition.PreferredStepMs(preference.Read().Seconds));
    preference.Write(30);
    if (new SeekPreference(prefPath).Read() != (30, true)) throw new InvalidDataException("setting did not survive reopen");
    if (configured.Step(40_000, film, 1, false, false, 100) != 50_000)
        throw new InvalidDataException("saving while the old title is playing changed its step");
    configured.Cancel(); // Opening the picker cancels pending input even if the selection is dismissed.
    if (configured.TakeDue(900, out _) is not null ||
        configured.Step(40_000, film, 1, false, false, 901) != 50_000)
        throw new InvalidDataException("cancelled open changed the old title or committed its preview");
    configured.BeginSource(SeekPosition.PreferredStepMs(preference.Read().Seconds));
    if (configured.TakeDue(1_701, out _) is not null ||
        configured.Step(40_000, film, 1, false, true, 0) != 70_000 ||
        configured.Step(40_000, film, 1, true, false, 200) != 130_000 ||
        configured.TakeDue(1_000, out _) != 130_000)
        throw new InvalidDataException("new title inherited old preview/hold or ignored saved step");
    try { preference.Write(60); throw new InvalidDataException("unsupported step saved"); }
    catch (ArgumentOutOfRangeException) { }
    if (preference.Read() != (30, true)) throw new InvalidDataException("bad input overwrote the good setting");
    File.WriteAllText(prefPath, "broken");
    if (preference.Read() != (10, false)) throw new InvalidDataException("malformed setting not reported");
    var blocked = new SeekPreference(Path.Combine(prefPath, "not-a-directory"));
    try { blocked.Write(5); throw new InvalidDataException("blocked path reported success"); }
    catch (IOException) { }
}
finally { dir.Delete(recursive: true); }
Console.WriteLine("Seek setting: native limits, reopen, per-source step, picker cancellation, and invalid/write failure checks passed.");
