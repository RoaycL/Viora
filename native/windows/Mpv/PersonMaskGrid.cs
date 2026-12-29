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

    internal PersonMaskGrid(ReadOnlySpan<float> person, int generation, long captured)
    {
        Generation = generation;
        CapturedMs = captured;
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
