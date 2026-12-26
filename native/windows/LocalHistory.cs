using System;
using System.Collections.Generic;
using System.IO;

namespace Viora.WinUI;

// Owned by the shell, not by a player window. Only user-selected paths in memory; no directory scan or disk index.
internal sealed class LocalHistory
{
    private readonly List<Video> _recent = [];
    public IReadOnlyList<Video> Recent => _recent;

    public sealed class Video
    {
        public string FilePath { get; }
        public string Title => Path.GetFileName(FilePath);
        public string Key { get; }

        public Video(string path, ulong size, long modifiedTicks)
        {
            if (!Path.IsPathFullyQualified(path) || string.IsNullOrEmpty(Path.GetFileName(path)))
                throw new InvalidDataException("Incomplete local file path.");
            FilePath = path;
            Key = LocalBookmark.Identity(path, size, modifiedTicks);
        }

        public bool Matches(Video? other) => other is not null && Key == other.Key;
    }

    public bool Remember(Video? video)
    {
        // Debug samples and files without a trustworthy identity never appear.
        if (video is null || (_recent.Count > 0 && video.Matches(_recent[0]))) return false;
        // A deliberate pick of a replacement at the same path supersedes the old entry.
        _recent.RemoveAll(item => item.FilePath == video.FilePath);
        _recent.Insert(0, video);
        if (_recent.Count > 32) _recent.RemoveAt(32);
        return true;
    }
}
