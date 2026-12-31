using System;
using System.Threading;

namespace Viora.WinUI.Mpv;

// UI-thread state. Preview time is never a playback checkpoint. A seek reply
// can arrive after another jump, a stream handoff, or the next file.
internal sealed class PlaybackSeek
{
    public const int PreviewMs = 800;
    public double? Preview { get; private set; }
    private long _due;
    private ulong _sequence, _active;
    private long _issued;
    // The mpv event thread snapshots this before queuing a restart to the UI.
    public ulong Ticket => Volatile.Read(ref _active);
    public bool Waiting => Ticket != 0;

    public void Schedule(double seconds, long now)
    {
        Preview = seconds;
        _due = now + PreviewMs;
    }

    public void CancelPreview() => Preview = null;

    public long Remaining(long now) => Math.Max(1, _due - now);

    public double? TakePreview(long now)
    {
        if (now < _due) return null;
        var target = Preview;
        CancelPreview();
        return target;
    }

    public bool Submit(double seconds, long now, Func<double, ulong, bool> send)
    {
        CancelPreview();
        if (!double.IsFinite(seconds)) return false;
        var previous = Ticket;
        var ticket = ++_sequence;
        Volatile.Write(ref _active, ticket);
        var sent = false;
        try
        {
            sent = send(seconds, ticket);
            if (sent) _issued = now;
            return sent;
        }
        finally
        {
            if (!sent) Volatile.Write(ref _active, previous);
        }
    }

    public bool Finish(ulong ticket)
    {
        if (ticket == 0 || ticket != Ticket) return false;
        Reset();
        return true;
    }

    public void Reset() => Volatile.Write(ref _active, 0);

    // Ignored commands need not produce a restart. Only the player's real
    // clock can resume reporting, even when the target was never reached.
    public bool NeedsClockCheck(long now) => Waiting && now - _issued >= 3000;
}
