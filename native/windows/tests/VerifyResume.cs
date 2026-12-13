#!/usr/bin/env dotnet
#:include ../PlaybackProgress.cs
#:include ../LocalBookmark.cs
#:property PublishAot=false
using Viora.WinUI;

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
