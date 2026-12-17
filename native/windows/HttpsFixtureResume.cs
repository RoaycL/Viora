#if DEBUG
using System;
using System.Threading;
using System.Threading.Tasks;

namespace Viora.WinUI;

// Test-owned controls. The underlying GET is an account/item observation, not
// source or timeline proof. Only the frozen synthetic host uses this policy.
internal sealed class HttpsFixtureResume(long? observedTicks, bool fromStart, Func<bool> owns)
{
    internal const int SampleBytes = 847742;
    internal const int TargetToleranceMs = 125;
    internal readonly record struct Evidence(int SeekRequests, long ActualMs, long? PlayingFrameMs, long DurationMs);
    internal TaskCompletionSource<Evidence> Observed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private long _requested;
    private int _seeks;
    private long _durationMs;
    private bool _ready;
    internal bool Ready => Volatile.Read(ref _ready);
    internal long Pending => Volatile.Read(ref _requested);
    internal bool Owns() => owns();

    internal long Choose(long actualDurationMs, bool canSeek)
    {
        _durationMs = actualDurationMs;
        if (!Owns()) return -1;
        if (fromStart) return 0;
        // Confirm the designated 8s fixture timeline after MediaOpened. Do not
        // extend ambiguous item progress to arbitrary durations/versions.
        if (observedTicks is > 0 && actualDurationMs is (< 7900 or > 8100)) return -1;
        return SeekPosition.ProviderResumeMs(observedTicks ?? -1, actualDurationMs, canSeek);
    }

    internal void Latch(long targetMs)
    {
        if (targetMs <= 0 || _seeks != 0 || Ready)
            throw new InvalidOperationException("The synthetic resume can seek only once.");
        _seeks = 1;
        Volatile.Write(ref _requested, targetMs);
    }

    internal bool Accept(long requestAtCallback, long actualMs)
    {
        if (!Owns() || requestAtCallback <= 0 || requestAtCallback != Pending ||
            actualMs < 0 || Math.Abs(actualMs - requestAtCallback) > TargetToleranceMs)
            return false;
        Volatile.Write(ref _requested, 0);
        return true;
    }

    internal void ReadyToPlay() => Volatile.Write(ref _ready, true);

    internal void Report(long actualMs, long? frameMs) =>
        Observed.TrySetResult(new Evidence(_seeks, actualMs, frameMs, _durationMs));
}
#endif
