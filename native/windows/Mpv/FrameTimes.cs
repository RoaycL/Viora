using System;

namespace Viora.WinUI.Mpv;

// One render-thread writer. Fixed half-ms bins for the last reporting window.
// Keep the exact maximum even if a stall is longer than the histogram.
internal sealed class FrameTimes
{
    private readonly int[] _bins = new int[501];
    private int _count;
    private long _dropped;
    private double _max;

    internal void Add(double milliseconds)
    {
        if (!double.IsFinite(milliseconds) || milliseconds < 0) return;
        _bins[(int)Math.Min(Math.Ceiling(milliseconds * 2), _bins.Length - 1)]++;
        _max = Math.Max(_max, milliseconds);
        _count++;
    }

    internal readonly record struct Sample(int Count, double P95, double P99, double Maximum, long? Dropped)
    {
        internal string Describe() => $"{P95:0.#} / {P99:0.#} / {Maximum:0.#} ms · {Count} 帧" +
            (Dropped is { } n ? $" · 丢 {n} 帧" : "");
    }

    private double Percentile(int percent)
    {
        var rank = (_count * percent + 99) / 100;
        for (var i = 0; i < _bins.Length - 1; i++)
            if ((rank -= _bins[i]) <= 0) return Math.Min(i / 2d, _max);
        return _max;
    }

    internal Sample Finish(long dropped)
    {
        var sample = new Sample(_count, Percentile(95), Percentile(99), _max,
            dropped < 0 ? null : _dropped < 0 || dropped < _dropped ? dropped : dropped - _dropped);
        Reset(dropped);
        return sample;
    }

    internal void Reset(long dropped)
    {
        Array.Clear(_bins);
        _count = 0;
        _max = 0;
        _dropped = dropped;
    }
}
