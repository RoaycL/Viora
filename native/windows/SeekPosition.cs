using System;

namespace Viora.WinUI;

internal static class SeekPosition
{
    // Only overshooting seeks move back a second; never send a negative target for a short clip.
    public static long TargetMs(long baseMs, long deltaMs, long? durationMs)
    {
        long start = Math.Max(0, baseMs);
        long target = deltaMs > long.MaxValue - start ? long.MaxValue : Math.Max(0, start + deltaMs);
        return durationMs is >= 0 && target > durationMs.Value
            ? Math.Max(0, durationMs.Value - 1_000)
            : target;
    }
}
