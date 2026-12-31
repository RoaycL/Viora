using System;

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
    public bool Waiting => _active != 0;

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
        var ticket = ++_sequence;
        if (!double.IsFinite(seconds) || !send(seconds, ticket)) return false;
        _active = ticket;
        _issued = now;
        return true;
    }

    public bool Reject(ulong ticket)
    {
        if (ticket == 0 || ticket != _active) return false;
        Restarted();
        return true;
    }

    public void Restarted() => _active = 0;

    // Ignored commands need not produce a restart. Only the player's real
    // clock can resume reporting, even when the target was never reached.
    public bool NeedsClockCheck(long now) => Waiting && now - _issued >= 3000;
}
