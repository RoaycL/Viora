using System;

namespace Viora.WinUI;

// One token per open, even when reopening the same file. Only the UI dispatcher mutates it.
internal sealed class PlaybackProgress(long startMs)
{
    public Guid Id { get; } = Guid.NewGuid();
    public bool Started { get; private set; }
    public bool Closed { get; private set; }
    public long PositionMs { get; private set; } = Math.Max(0, startMs);

    // Only the first Playing transition may publish a history entry or reset a bookmark.
    public bool Playing()
    {
        if (Started || Closed) return false;
        Started = true;
        return true;
    }

    public void Sample(long positionMs)
    {
        // Windows can report zero during shutdown. Only a deliberate seek can reset progress.
        if (Started && !Closed && positionMs > 0) PositionMs = positionMs;
    }

    public void Seek(long positionMs)
    {
        if (Started && !Closed && positionMs >= 0) PositionMs = positionMs;
    }

    public long? Finish(long? endedAtMs = null)
    {
        if (Closed) return null;
        Closed = true;
        if (!Started) return null;
        if (endedAtMs is > 0) PositionMs = endedAtMs.Value;
        return PositionMs;
    }
}
