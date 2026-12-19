#!/usr/bin/env dotnet
#:include ../KeyboardPlaybackRate.cs
#:property PublishAot=false
using Viora.WinUI;
using Action = Viora.WinUI.KeyboardPlaybackRate.KeyAction;
using RateStatus = Viora.WinUI.KeyboardPlaybackRate.Status;

static void Check(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
}

var ladder = new[] { .5, .75, 1.0, 1.25, 1.5, 2, 3 };
for (int i = 0; i < ladder.Length; i++)
{
    Check(KeyboardPlaybackRate.Target(ladder[i], Action.Faster) == ladder[Math.Min(i + 1, ladder.Length - 1)], "Up step or high clamp.");
    Check(KeyboardPlaybackRate.Target(ladder[i], Action.Slower) == ladder[Math.Max(i - 1, 0)], "Down step or low clamp.");
    Check(KeyboardPlaybackRate.Target(ladder[i], Action.Reset) == 1, "Reset.");
}
Check(KeyboardPlaybackRate.Target(1.2, Action.Faster) == 1.5 &&
    KeyboardPlaybackRate.Target(1.2, Action.Slower) == 1.0, "Flutter ceiling behavior for non-ladder value.");
Check(KeyboardPlaybackRate.Target(1.2505, Action.Faster) == 1.5 &&
    KeyboardPlaybackRate.Target(1.252, Action.Faster) == 2 &&
    double.IsNaN(KeyboardPlaybackRate.Target(double.NaN, Action.Faster)),
    "Flutter epsilon boundary or invalid backend rate.");

foreach (var (vk, command) in new[] { (0xDB, Action.Slower), (0xDD, Action.Faster), (0xDC, Action.Reset) })
{
    Check(KeyboardPlaybackRate.Classify(vk, false, false) == command, "Native key mapping.");
    Check(KeyboardPlaybackRate.Classify(vk, true, false) == Action.Repeat &&
        KeyboardPlaybackRate.Classify(vk, false, true) == Action.Pass &&
        KeyboardPlaybackRate.Classify(vk, true, true) == Action.Pass, "Held key/modifier policy.");
}
Check(KeyboardPlaybackRate.Classify(0x25, false, false) == Action.Pass, "Existing arrow seek was intercepted.");

double currentRate = 1;
int reads = 0, negotiated = 0, setters = 0;
bool currentSource = true;
double Read() { reads++; return currentRate; }
bool Supported(double rate) { negotiated++; return rate is >= .5 and <= 2; }
void Write(double rate) { setters++; currentRate = rate; }
KeyboardPlaybackRate.Result Apply(Action action) =>
    KeyboardPlaybackRate.Apply(action, () => currentSource, Read, Supported, Write);

Check(Apply(Action.Repeat).Outcome == RateStatus.Unchanged &&
    Apply(Action.Pass).Outcome == RateStatus.Unchanged && reads == 0 && negotiated == 0 && setters == 0,
    "Held or unrelated input reached the backend.");
Check(Apply(Action.Faster) == new KeyboardPlaybackRate.Result(RateStatus.Applied, 1.25) &&
    currentRate == 1.25 && reads == 2 && negotiated == 1 && setters == 1, "No backend rate/readback evidence.");
currentRate = 2; // Simulates independent negotiated transport state.
Check(Apply(Action.Faster) == new KeyboardPlaybackRate.Result(RateStatus.Unsupported, 2) &&
    currentRate == 2 && setters == 1, "Unsupported 3x was written, skipped or claimed.");
Check(Apply(Action.Slower) == new KeyboardPlaybackRate.Result(RateStatus.Applied, 1.5) &&
    Apply(Action.Reset) == new KeyboardPlaybackRate.Result(RateStatus.Applied, 1), "Next command did not use live rate.");
int oldWrites = setters;
Check(Apply(Action.Reset) == new KeyboardPlaybackRate.Result(RateStatus.Unchanged, 1) && setters == oldWrites,
    "Unchanged reset attempted a new write.");

var failed = KeyboardPlaybackRate.Apply(Action.Faster, () => true, Read, Supported,
    _ => throw new NotSupportedException("Synthetic race between support and write."));
Check(failed.Outcome == RateStatus.Failed && currentRate == 1 && setters == oldWrites,
    "Failed setter produced an optimistic success.");
var clamped = KeyboardPlaybackRate.Apply(Action.Faster, () => true, Read, Supported, _ => Write(1.1));
Check(clamped == new KeyboardPlaybackRate.Result(RateStatus.Failed, 1.1),
    "Different backend readback was incorrectly reported as requested 1.25x.");
currentRate = 1; // New player starts with its own default.
Check(Apply(Action.Faster) == new KeyboardPlaybackRate.Result(RateStatus.Applied, 1.25),
    "Old requested state survived a new source.");

oldWrites = setters;
var stale = KeyboardPlaybackRate.Apply(Action.Faster, () => currentSource, Read,
    _ => { currentSource = false; return true; }, Write);
Check(stale.Outcome == RateStatus.Stale && setters == oldWrites, "A source lost during negotiation received a write.");
currentSource = true;
int oldReads = reads;
stale = KeyboardPlaybackRate.Apply(Action.Faster, () => currentSource, Read, Supported,
    _ => { currentSource = false; });
Check(stale.Outcome == RateStatus.Stale && reads == oldReads + 1,
    "A source replaced during the setter produced a stale readback or notification.");
Console.WriteLine("Windows local playback-rate keyboard model: Flutter ladder, caps, modifiers/repeats, negotiation, failure and source ownership passed.");
