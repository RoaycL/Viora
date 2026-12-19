#!/usr/bin/env dotnet
#:include ../LocalVideoLibrary.cs
using Viora.WinUI;

static void Check(bool condition, string what)
{
    if (!condition) throw new InvalidOperationException(what);
}

var shelf = new LocalVideoLibrary();
string root = Path.GetTempPath();
Check(shelf.Add(null) == AddVideo.Invalid && shelf.Add("some.mp4") == AddVideo.Invalid, "bad path admitted");
Check(shelf.Add(Path.Combine(root, "clip.mp4.exe")) == AddVideo.Invalid, "false extension admitted");
string path = Path.Combine(root, "01.MP4");
Check(shelf.Add(path) == AddVideo.Added, "valid selected video rejected");
Check(shelf.Add(path) == AddVideo.Duplicate && shelf.Paths.Count == 1, "duplicate changed shelf");
for (int i = 2; i <= 32; i++)
    Check(shelf.Add(Path.Combine(root, $"{i:D2}.mkv")) == AddVideo.Added, "capacity too low");
Check(shelf.Add(Path.Combine(root, "33.mkv")) == AddVideo.Full, "capacity too high");
Check(shelf.Paths.Count == 32 && shelf.Paths[0] == path, "order or contents changed");
Check(new LocalVideoLibrary().Paths.Count == 0, "shelf must be session-only");
Console.WriteLine("Local library: selection validation, deduplication, order, cap and session isolation passed.");
