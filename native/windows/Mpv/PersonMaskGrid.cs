using System;
using System.Numerics;

namespace Viora.WinUI.Mpv;

/// <summary>Immutable occupancy of the presented image. One 64-bit row per three model scanlines.</summary>
internal sealed class PersonMaskGrid
{
    private const int Side = 64;
    private readonly ulong[] _rows = new ulong[Side];
    internal int Generation { get; }
    internal long CapturedMs { get; }
    internal bool Occupied { get; }
    internal long PositionMs { get; }

    // At 2x the media time runs out before the regular 250 ms sample.
    // Allow up to eight samples/second, only while inference is idle.
    internal static bool CaptureDue(long elapsed, long advanced) =>
        elapsed >= 250 || elapsed >= 125 && advanced >= 250;

    internal static int EdgeLanes(int lanes, double height, double lineHeight) =>
        Math.Min(lanes, Math.Max(1, (int)(height * 0.20 / lineHeight)));

    // Age from the GPU capture, not from the completion of model inference.
    // The media clock advances faster than wall time at 2x.
    internal bool Fresh(int generation, long now, long positionMs) =>
        Generation == generation && now - CapturedMs is >= 0 and <= 500 &&
        positionMs - PositionMs is >= -80 and <= 400;

    // Sparse 16x16 green-channel comparison before replacing the previous sample.
    // A large scene change invalidates its mask even before the next inference.
    internal static bool Cut(ReadOnlySpan<byte> previous, ReadOnlySpan<byte> next)
    {
        int changed = 0;
        for (int y = 6; y < 192; y += 12)
            for (int x = 6; x < 192; x += 12)
            {
                int index = (y * 192 + x) * 4 + 1;
                if (Math.Abs(previous[index] - next[index]) > 55 && ++changed >= 96) return true;
            }
        return false;
    }

    internal PersonMaskGrid(ReadOnlySpan<float> person, int generation, long captured, long positionMs = 0)
    {
        Generation = generation;
        CapturedMs = captured;
        PositionMs = positionMs;
        for (int y = 0; y < Side; y++)
        {
            ulong bits = 0;
            for (int x = 0; x < Side; x++)
            {
                int count = 0;
                for (int dy = 0; dy < 3; dy++)
                {
                    int p = (3 * y + dy) * 192 + 3 * x;
                    for (int dx = 0; dx < 3; dx++)
                        if (person[p + dx] > 0.5f) count++;
                }
                if (count >= 3) bits |= 1UL << x;
            }
            if (bits == 0) continue;
            Occupied = true;
            // Small motion margin between samples. Never wrap the left and right edges.
            bits |= (bits << 1) | (bits >> 1);
            if (y > 0) _rows[y - 1] |= bits;
            _rows[y] |= bits;
            if (y + 1 < Side) _rows[y + 1] |= bits;
        }
    }

    internal ulong Blocked(double y, double lineHeight, double height)
    {
        if (height <= 0) return 0;
        int first = Math.Max(0, (int)Math.Floor(y * Side / height));
        int end = Math.Min(Side, (int)Math.Ceiling((y + lineHeight) * Side / height));
        ulong columns = 0;
        for (int row = first; row < end; row++) columns |= _rows[row];
        return columns;
    }

    // A XAML clip is one rectangle. When a long comment straddles several people,
    // retain the longest unobstructed span while its original clock keeps running.
    internal static (double Left, double Width) Clip(ulong blocked, double x, double textWidth, double width)
    {
        if (blocked == 0) return (0, textWidth);
        double offset = 0, length = 0;
        ulong clear = ~blocked;
        while (clear != 0)
        {
            int first = BitOperations.TrailingZeroCount(clear);
            int end = first + BitOperations.TrailingZeroCount(~(clear >> first));
            double left = Math.Max(0, first * width / Side - x);
            double right = Math.Min(textWidth, end * width / Side - x);
            if (right - left > length) (offset, length) = (left, right - left);
            if (end == Side) break;
            clear &= ulong.MaxValue << end;
        }
        return (offset, length);
    }
}
