using System;
using System.Runtime.InteropServices;

namespace Viora.WinUI;

internal static class KeyboardPlaybackRate
{
    internal enum KeyAction { Pass, Repeat, Slower, Faster, Reset }
    internal enum Status { Applied, Unchanged, Unsupported, Failed, Stale }
    internal readonly record struct Result(Status Outcome, double? Actual = null);
    private static readonly double[] Ladder = [0.5, 0.75, 1.0, 1.25, 1.5, 2.0, 3.0];

    internal static ReadOnlySpan<double> Steps => Ladder;

    internal static KeyAction Classify(int key, bool repeat, bool modified)
    {
        if (modified) return KeyAction.Pass;
        // Windows US OEM keys: [ = OEM_4, ] = OEM_6, \ = OEM_5.
        var action = key switch
        {
            0xDB => KeyAction.Slower,
            0xDD => KeyAction.Faster,
            0xDC => KeyAction.Reset,
            _ => KeyAction.Pass,
        };
        return repeat && action != KeyAction.Pass ? KeyAction.Repeat : action;
    }

    internal static double Target(double observed, KeyAction action)
    {
        if (!double.IsFinite(observed) || observed <= 0) return double.NaN;
        if (action == KeyAction.Reset) return 1;
        int direction = action switch { KeyAction.Slower => -1, KeyAction.Faster => 1, _ => 0 };
        if (direction == 0) return double.NaN;
        // Flutter uses the next ladder entry at or above rate - 0.001,
        // then applies the requested delta, clamping instead of wrapping.
        int index = Array.FindIndex(Ladder, rate => rate >= observed - 0.001);
        if (index < 0) index = Ladder.Length - 1;
        return Ladder[Math.Clamp(index + direction, 0, Ladder.Length - 1)];
    }

    internal static Result Apply(KeyAction action, Func<bool> current, Func<double> read,
        Func<double, bool> supports, Action<double> write)
    {
        if (!current()) return new(Status.Stale);
        if (action is KeyAction.Pass or KeyAction.Repeat) return new(Status.Unchanged);
        try
        {
            double observed = read();
            if (!current()) return new(Status.Stale);
            double candidate = Target(observed, action);
            if (!double.IsFinite(candidate)) return new(Status.Failed);
            if (candidate == observed) return new(Status.Unchanged, observed);
            bool supported = supports(candidate);
            if (!current()) return new(Status.Stale);
            if (!supported) return new(Status.Unsupported, observed);
            write(candidate);
            if (!current()) return new(Status.Stale);
            double actual = read();
            if (!current()) return new(Status.Stale);
            // Do not cache the requested number or claim that a rejected or
            // clamped value took effect. A subsequent key re-reads the player.
            if (!double.IsFinite(actual) || actual <= 0) return new(Status.Failed);
            return new(Math.Abs(actual - candidate) <= 0.001 ? Status.Applied : Status.Failed, actual);
        }
        catch (Exception error) when (error is ExternalException or InvalidOperationException or
            ArgumentException or NotSupportedException)
        {
            return new(current() ? Status.Failed : Status.Stale);
        }
    }
}
