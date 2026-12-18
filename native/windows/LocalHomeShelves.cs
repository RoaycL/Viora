using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Viora.WinUI;

// Presentation of existing session records only. A history row isn't a
// positive resume position, completion result, or a server media identity.
internal enum LocalHomeShelf { Recent, Added }

internal sealed record LocalHomeClip(LocalHomeShelf Shelf, string Identity, string FilePath, LocalHistory.Video? Replay)
{
    internal string Title => Path.GetFileName(FilePath);
}

internal static class LocalHomeShelves
{
    internal const double LandscapeWidth = 400;
    internal const double LandscapeImage = 225;
    internal const double PosterWidth = 220;
    internal const double PosterImage = 330;
    internal const double FocusBleed = 28;
    internal const double CardGap = 24;
    internal const double CardRadius = 16;
    internal const double Heading = 28;
    internal const double HeadingHeight = 48;
    internal const double CaptionGap = 12;
    internal const double CaptionHeight = 64;

    internal static LocalHomeClip[] Snapshot(LocalHomeShelf kind, LocalHistory history, LocalVideoLibrary library) =>
        kind switch
        {
            LocalHomeShelf.Recent => history.Recent.Select(video => new LocalHomeClip(kind, video.Key, video.FilePath, video)).ToArray(),
            LocalHomeShelf.Added => library.Paths.Reverse().Select(path => new LocalHomeClip(kind, path, path, null)).ToArray(),
            _ => [],
        };

    internal static bool Owns(LocalHomeClip clip, LocalHistory history, LocalVideoLibrary library) =>
        clip.Shelf switch
        {
            LocalHomeShelf.Recent => clip.Replay is { } replay && replay.Key == clip.Identity && replay.FilePath == clip.FilePath &&
                history.Recent.Any(video => video.Matches(replay) && video.FilePath == clip.FilePath),
            LocalHomeShelf.Added => clip.Replay is null && clip.Identity == clip.FilePath &&
                library.Paths.Contains(clip.FilePath, StringComparer.Ordinal),
            _ => false,
        };

    internal static int ArtSeed(string identity, int paletteSize)
    {
        int slot = 0;
        foreach (char c in identity) slot = (slot + c) % paletteSize;
        return slot;
    }

    internal static int RememberedIndex(int keyIndex, int previousIndex, int count) =>
        count <= 0 ? -1 : keyIndex >= 0 && keyIndex < count ? keyIndex : Math.Clamp(previousIndex, 0, count - 1);
}
