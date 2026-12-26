#!/usr/bin/env dotnet
#:include ../PlaybackProgress.cs
#:include ../SeekPosition.cs
#:include ../LocalBookmark.cs
#:include ../LocalHistory.cs
#:property PublishAot=false
using System.Runtime.InteropServices;
using Viora.WinUI;

if (args.Length != 1) throw new ArgumentException("Usage: VerifyResume <native Viora Rust library>");
var core = Path.GetFullPath(args[0]);
NativeLibrary.SetDllImportResolver(typeof(SeekPosition).Assembly, (name, _, _) =>
    name == "viora_core" ? NativeLibrary.Load(core) : IntPtr.Zero);
SeekPosition.CheckAbi();

static void Assert(bool value, string message)
{
    if (!value) throw new InvalidDataException(message);
}

static void Expect<T>(Action action) where T : Exception
{
    try { action(); }
    catch (T) { return; }
    throw new InvalidDataException($"Missing {typeof(T).Name}");
}

var dir = Directory.CreateTempSubdirectory("viora-resume-");
try
{
    const string path = @"C:\Private\sample.mp4";
    var key = LocalBookmark.Identity(path, 1024, 100);
    Assert(key.Length == 64 && key != LocalBookmark.Identity(path, 1025, 100)
        && key != LocalBookmark.Identity(path, 1024, 101)
        && key != LocalBookmark.Identity(@"D:\Private\sample.mp4", 1024, 100), "media scope");
    Expect<InvalidDataException>(() => LocalBookmark.Identity("", 100, 10));
    var original = new LocalBookmark(dir.FullName, key);
    original.Save(15_000);
    var item = Directory.GetFiles(dir.FullName).Single();
    Assert(Path.GetFileName(item) == key + ".ms" && File.ReadAllText(item) == "15000", "raw path persisted");
    var reloaded = new LocalBookmark(dir.FullName, key);
    Assert(reloaded.StoredMs == 15_000, "resume after reopening");

    // No fixture files are opened. Names and metadata model two distinct selections.
    var history = new LocalHistory();
    var a = new LocalHistory.Video(Path.Combine(dir.FullName, "A", "样片.mp4"), 111, 222);
    var b = new LocalHistory.Video(Path.Combine(dir.FullName, "B", "样片.mp4"), 111, 222);
    Assert(a.Title == "样片.mp4" && b.Title == a.Title && !a.Matches(b), "name/path identity");
    Expect<InvalidDataException>(() => new LocalHistory.Video("relative.mp4", 111, 222));
    Expect<InvalidDataException>(() => new LocalHistory.Video(a.FilePath, 0, 222));
    Assert(!history.Remember(null) && history.Recent.Count == 0, "debug sample recorded");
    var canceled = new PlaybackProgress(1_000);
    canceled.Finish();
    Assert(!canceled.Playing() && !canceled.Started, "late Playing after failed open");
    var playing = new PlaybackProgress(0);
    Assert(playing.Playing() && history.Remember(a), "first playback missing");
    Assert(!playing.Playing() && !history.Remember(a), "duplicate Playing or spurious refresh");
    Assert(history.Remember(b) && history.Recent.SequenceEqual([b, a]), "same-name videos merged");
    Assert(history.Remember(a) && history.Recent.SequenceEqual([a, b]), "replay must move to front once");
    var replaced = new LocalHistory.Video(a.FilePath, 112, 222);
    Assert(a.Matches(new LocalHistory.Video(a.FilePath, 111, 222)) && !a.Matches(null) &&
        !a.Matches(replaced) && !a.Matches(new LocalHistory.Video(a.FilePath, 111, 223)), "unsafe replay identity");
    Assert(history.Remember(replaced) && history.Recent.SequenceEqual([replaced, b]), "stale replacement retained");
    for (int i = 0; i < 31; i++)
        history.Remember(new LocalHistory.Video(Path.Combine(dir.FullName, $"{i}.mp4"), 1, 2));
    Assert(history.Recent.Count == 32 && history.Recent[0].Title == "30.mp4" &&
        history.Recent[^1] == replaced && !history.Recent.Contains(b), "history cap or eviction order");
    Assert(new LocalHistory().Recent.Count == 0 && Directory.GetFiles(dir.FullName).Length == 1 &&
        File.ReadAllText(item) == "15000", "history leaked across sessions or mutated the bookmark");
    Console.WriteLine("Local history: first Playing, late callbacks, sample isolation, matching, replay, cap and session scope passed.");

    var neverPlayed = new PlaybackProgress(0);
    neverPlayed.Sample(99_000);
    Assert(neverPlayed.Finish() == null, "failed restart must retain prior record");
    var previous = new PlaybackProgress(reloaded.StoredMs);
    previous.Playing();
    previous.Sample(17_000);
    previous.Sample(0);
    Assert(previous.Finish() == 17_000, "shutdown zero replaced good position");
    previous.Sample(80_000);
    previous.Seek(0);
    Assert(previous.Finish(180_000) == null && previous.PositionMs == 17_000, "late callback");
    var current = new PlaybackProgress(17_000);
    Assert(current.Id != previous.Id, "generation reuse");
    current.Playing();
    current.Seek(0);
    Assert(current.Finish() == 0, "explicit zero ignored");
    var interrupted = new PlaybackProgress(23_000);
    interrupted.Playing();
    interrupted.SeekTargetMs = 61_000;
    interrupted.Sample(61_000);
    Assert(interrupted.Finish() == 23_000, "decoder closed before SeekCompleted saved the requested target");
    interrupted.Seek(60_000);
    Assert(interrupted.PositionMs == 23_000, "late SeekCompleted changed the previous file");
    var rewind = new PlaybackProgress(45_000);
    rewind.Seek(0);
    Assert(rewind.PositionMs == 45_000 && rewind.Playing() && rewind.PositionMs == 0,
        "restart must be deferred until Playing");
    rewind.SeekTargetMs = 12_000;
    rewind.Seek(11_910);
    Assert(rewind.SeekTargetMs is null && rewind.PositionMs == 11_910, "seek stored a request instead of the decoder clock");
    Assert(rewind.Finish(90_000) == 90_000 && rewind.Finish(1) is null, "natural completion reported the wrong position or reported twice");

    reloaded.Save(8_000);
    Expect<IOException>(() => original.Save(45_000));
    Assert(new LocalBookmark(dir.FullName, key).StoredMs == 8_000, "stale window overwrote newer rewind");
    using (File.Open(item + ".lock", FileMode.Create, FileAccess.ReadWrite, FileShare.None))
        Expect<IOException>(() => reloaded.Save(25_000));
    Assert(File.ReadAllText(item) == "8000", "failed write damaged last position");
    reloaded.Save(0);
    Assert(!File.Exists(item) && new LocalBookmark(dir.FullName, key).StoredMs == 0, "clear on restart/end");
    foreach (var bad in new[] { "", "-1", "0", "9999999999999999", new string('1', 1024), "123x", "123\0" })
    {
        File.WriteAllText(item, bad);
        Expect<InvalidDataException>(() => new LocalBookmark(dir.FullName, key));
        Assert(File.ReadAllText(item) == bad, "invalid record mutated");
    }
    Console.WriteLine("Resume passed: scoped file, reopen, aborted restart, zero distinction, late callbacks, stale writer, lock failure, clear, malformed records.");
}
finally { dir.Delete(recursive: true); }
