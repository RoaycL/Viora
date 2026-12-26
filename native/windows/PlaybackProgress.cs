using System;

namespace Viora.WinUI;

// One token per open, even when reopening the same file. Only the UI dispatcher mutates it.
internal sealed class PlaybackProgress(long startMs)
{
    private enum Signal { Playing, Sample, Seek, Stop = 4 }
    private int _phase;
    public Guid Id { get; } = Guid.NewGuid();
    public bool Started => _phase == 1;
    public bool Closed => _phase == 4;
    public long PositionMs { get; private set; } = Math.Max(0, startMs);
    // A second key press can build on the request. Only SeekCompleted may commit it.
    public long? SeekTargetMs { get; set; }

    private void Step(Signal signal, long ms)
    {
        const int phaseMask = 7, store = 8, clear = 16;
        int next = SeekPosition.BookmarkStep(_phase, (int)signal, ms);
        if (next < 0) throw new InvalidOperationException($"Invalid bookmark phase={_phase} event={signal}.");
        _phase = next & phaseMask;
        if ((next & store) != 0) PositionMs = ms;
        if ((next & clear) != 0) PositionMs = 0;
    }

    // Only the first Playing transition may publish a history entry or reset a bookmark.
    public bool Playing()
    {
        bool first = !Started;
        Step(Signal.Playing, 0);
        return first && Started;
    }

    public void Sample(long positionMs)
    {
        if (SeekTargetMs is null) Step(Signal.Sample, positionMs);
    }

    public void Seek(long positionMs)
    {
        SeekTargetMs = null;
        Step(Signal.Seek, positionMs);
    }

    public long? Finish(long? endedAtMs = null)
    {
        bool played = Started;
        Step(Signal.Stop, endedAtMs ?? -1);
        return played ? PositionMs : null;
    }
}
