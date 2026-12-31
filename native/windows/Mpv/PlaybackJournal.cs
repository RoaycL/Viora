using System;
using System.Collections.Generic;

namespace Viora.WinUI.Mpv;

// Keep the clipboard format closed: no titles, URLs, account IDs, track names,
// subtitle text, exception messages or raw player logs can enter these events.
internal enum PlayStep
{
    Open, Source, Switch, Retry, Decode, FirstFrame, Buffer, Seek, Audio, Subtitle,
    Display, Interpolation, Hdr, Rtx, Scaling, ToneMap, Mask, Danmaku, Stop
}

internal enum PlayResult
{
    Start, Ready, Local, Direct, Transcode, Software, Hardware, Unknown, Waiting, Selected,
    Confirmed, Rejected, Timeout, Failed, Incompatible, Unavailable, KeptOriginal, Restoring,
    Recovered, Fallback, Done, On, Off, Limited, Changed
}

internal sealed class PlaybackJournal(Action<string> write)
{
    private const int Capacity = 48;
    private readonly Queue<string> _recent = new(Capacity);
    private readonly long _start = Environment.TickCount64;
    internal string Id { get; } = Guid.NewGuid().ToString("N")[..12];
    internal int Attempt { get; private set; }

    internal void Record(PlayStep step, PlayResult result, long? elapsed = null, int? code = null)
    {
        if (step == PlayStep.Switch && result == PlayResult.Start) Attempt++;
        var line = $"t={Environment.TickCount64 - _start}ms attempt={Attempt} stage={step} outcome={result}";
        if (elapsed.HasValue) line += $" elapsedMs={Math.Max(0, elapsed.Value)}";
        if (code.HasValue) line += $" code={code}";
        if (_recent.Count == Capacity) _recent.Dequeue();
        _recent.Enqueue(line);
        write($"operation=playback playbackId={Id} {line}");
    }

    internal string Summary() => $"Viora playbackId={Id}{Environment.NewLine}" + string.Join(Environment.NewLine, _recent);
}
