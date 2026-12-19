using System;

namespace Viora.WinUI;

// Per-player input state. No decoder or bookmark write until the preview is committed.
internal sealed class KeyboardSeek
{
    public const int QuietMs = 800;
    private long _stepMs = SeekPreference.Default * 1000L;
    private long? _target;
    private long _heldSince, _lastInput;
    private int _direction;

    public void BeginSource(long stepMs)
    {
        Cancel(); // Do not carry preview or hold acceleration into the next source.
        _stepMs = stepMs;
    }

    public long Step(long positionMs, long durationMs, int direction, bool minute, bool repeat, long nowMs)
    {
        if (durationMs <= 0) throw new ArgumentOutOfRangeException(nameof(durationMs));
        if (direction is not (-1 or 1)) throw new ArgumentOutOfRangeException(nameof(direction));

        long delta = minute ? 60_000 : _stepMs;
        if (!minute && repeat && direction == _direction)
        {
            // Flutter _holdDelta: elapsed time, not the OS's key-repeat frequency.
            long held = nowMs - _heldSince;
            long speed = held < 1_500 ? 60 : held < 4_000 ? 240 : 960;
            delta = Math.Clamp(speed * Math.Clamp(nowMs - _lastInput, 0, 250), 1_000, 60_000);
        }
        else _heldSince = nowMs;
        _direction = minute ? 0 : direction;
        _lastInput = nowMs;
        long target = SeekPosition.TargetMs(_target ?? positionMs, direction * delta, durationMs);
        _target = target;
        return target;
    }

    public long Jump(long durationMs, int digit, long nowMs)
    {
        if (durationMs <= 0) throw new ArgumentOutOfRangeException(nameof(durationMs));
        if (digit is < 0 or > 9) throw new ArgumentOutOfRangeException(nameof(digit));
        _direction = 0;
        _lastInput = nowMs;
        // Keep the fractional tenth until the last division; don't overflow on long media.
        long target = durationMs / 10 * digit + durationMs % 10 * digit / 10;
        _target = target;
        return target;
    }

    public void Cancel()
    {
        _target = null;
        _direction = 0;
    }

    // A previous timer notification can already be in the dispatcher queue on the next key.
    public long? TakeDue(long nowMs, out int waitMs)
    {
        waitMs = _target == null ? 0 : QuietMs - (int)Math.Clamp(nowMs - _lastInput, 0, QuietMs);
        if (waitMs > 0) return null;
        long? value = _target;
        Cancel();
        return value;
    }

    public static string Clock(long ms)
    {
        long hours = ms / 3_600_000;
        string mmss = FormattableString.Invariant($"{ms / 60_000 % 60:00}:{ms / 1_000 % 60:00}");
        return hours == 0 ? mmss : FormattableString.Invariant($"{hours}:{mmss}");
    }
}
