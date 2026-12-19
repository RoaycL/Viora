#!/usr/bin/env dotnet
#:include ../HomePreviewTiming.cs
#:property PublishAot=false
#nullable enable
using System;
using Viora.WinUI;
using Model = Viora.WinUI.HomePreviewTiming<Card, string>;

static void Check(bool valid, string stage)
{
    if (!valid) throw new InvalidOperationException(stage);
}

static TimeSpan Ms(int value) => TimeSpan.FromMilliseconds(value);

static (VirtualClock Clock, Model Model, Card Base) Start(string? image = null)
{
    var clock = new VirtualClock();
    var home = new Card("默认", false);
    return (clock, new Model(clock, home, image, item => item.HasArtwork), home);
}

static Model.ArtworkRequest Next(Model model) =>
    model.Pump() ?? throw new InvalidOperationException("expected exactly one current image request");

static void FastFocusAndAtomicReady()
{
    var (clock, model, home) = Start("default art");
    var first = new Card("夜航", true);
    var second = new Card("夜航", true);
    model.Focus(first);
    Check(model.TimeUntilNextEvent == Ms(220), "focus debounce");
    clock.Advance(219);
    Check(model.Pump() is null && ReferenceEquals(model.Visible.Target, home), "no request at 219 ms");
    model.Focus(second);
    clock.Advance(100);
    model.Focus(second); // duplicate focus notifications must not extend the wait
    clock.Advance(119);
    Check(model.Pump() is null && model.TimeUntilNextEvent == Ms(1), "no request before second deadline");
    clock.Advance(1);
    var request = Next(model);
    Check(first == second && ReferenceEquals(request.Target, second), "same title is not artwork identity");
    Check(ReferenceEquals(model.Visible.Target, home) && model.Visible.Artwork == "default art", "hold old title and art");
    Check(model.Complete(request, "second art"), "commit admitted artwork");
    Check(ReferenceEquals(model.Visible.Target, second) && model.Visible.Artwork == "second art" &&
        !model.Visible.ArtworkPending, "title and pixels commit together");
    Check(!model.Complete(request, "duplicate"), "no duplicate completion");
}

static void SupersededRequestAndFailure()
{
    var (clock, model, home) = Start("default art");
    var first = new Card("夜航", true);
    var second = new Card("夜航", true);
    model.Focus(first);
    clock.Advance(220);
    var obsolete = Next(model);
    model.Focus(second);
    Check(obsolete.Token.IsCancellationRequested, "new focus cancels work already started");
    Check(!model.Complete(obsolete, "wrong art") && ReferenceEquals(model.Visible.Target, home),
        "a superseded image cannot update old or current title");
    clock.Advance(220);
    var current = Next(model);
    Check(ReferenceEquals(current.Target, second), "last target still obtains request after cancellation");
    Check(model.Complete(current, null) && ReferenceEquals(model.Visible.Target, second) &&
        model.Visible.Artwork is null && !model.Visible.ArtworkPending, "image failure uses current fallback, never old art");
}

static void HoverRecoveryAndKeyboardTakeover()
{
    var (clock, model, _) = Start("default art");
    var highlighted = new Card("一次预览", false);
    var alternativeBase = new Card("新默认", false);
    object left = new(), right = new();
    model.SetPointerMode(true);
    model.HoverEntered(left);
    model.HoverEntered(left);
    model.HoverEntered(right);
    model.Focus(highlighted);
    clock.Advance(220);
    Check(model.Pump() is null && ReferenceEquals(model.Visible.Target, highlighted), "no image case commits at 220");
    model.HoverExited(left);
    Check(model.TimeUntilNextEvent is null, "overlapping region does not start recovery");
    model.HoverExited(right);
    clock.Advance(299);
    Check(model.Pump() is null && model.TimeUntilNextEvent == Ms(1), "must stay off all cards 300 ms");
    model.HoverEntered(left);
    clock.Advance(301);
    Check(model.Pump() is null && ReferenceEquals(model.Visible.Target, highlighted) &&
        model.TimeUntilNextEvent is null, "hover reentry cancels recovery");
    model.HoverExited(left);
    model.SetPointerMode(false);
    clock.Advance(300);
    Check(model.Pump() is null && model.TimeUntilNextEvent is null &&
        ReferenceEquals(model.Visible.Target, highlighted), "keyboard mode suppresses hover recovery");
    model.SetPointerMode(true);
    model.HoverEntered(left);
    model.HoverExited(left);
    model.UpdateDefault(alternativeBase);
    clock.Advance(300);
    Check(model.Pump() is null && ReferenceEquals(model.Visible.Target, highlighted) &&
        model.TimeUntilNextEvent == Ms(220), "hover recovery enters same debounce");
    clock.Advance(219);
    Check(model.Pump() is null && ReferenceEquals(model.Visible.Target, highlighted), "nothing changes at hover+519 ms");
    clock.Advance(1);
    Check(model.Pump() is null && ReferenceEquals(model.Visible.Target, alternativeBase),
        "latest default returns at hover+520 ms without a download");
}

static void ArtworkDeadlineAndLateCurrent()
{
    var (clock, model, home) = Start("old pixels");
    var target = new Card("慢图", true);
    model.Focus(target);
    clock.Advance(220);
    var request = Next(model);
    clock.Advance(3999);
    Check(model.Pump() is null && ReferenceEquals(model.Visible.Target, home) && model.Visible.Artwork == "old pixels",
        "slow provider leaves old pair visible through 3999 ms");
    clock.Advance(1);
    Check(model.Pump() is null && ReferenceEquals(model.Visible.Target, target) &&
        model.Visible.Artwork is null && model.Visible.ArtworkPending &&
        !request.Token.IsCancellationRequested && model.TimeUntilNextEvent is null,
        "deadline shows the matching fallback, allowing a current late arrival");
    Check(model.Complete(request, "late pixels") && ReferenceEquals(model.Visible.Target, target) &&
        model.Visible.Artwork == "late pixels" && !model.Visible.ArtworkPending,
        "late completion can only enrich the same target");
}

static void PageExitAndOwnerChange()
{
    var (clock, model, _) = Start();
    var target = new Card("共同标题", true);
    model.SetPointerMode(true);
    object hover = new();
    model.HoverEntered(hover);
    model.HoverExited(hover);
    model.Focus(target);
    clock.Advance(220);
    var work = Next(model);
    model.SetActive(false);
    Check(work.Token.IsCancellationRequested && model.TimeUntilNextEvent is null, "Home exit cancels fetch and timers");
    clock.Advance(5000);
    Check(model.Pump() is null && !model.Complete(work, "retired artwork"), "hidden Home cannot publish late result");
    var (_, fresh, freshBase) = Start();
    Check(!fresh.Complete(work, "art from previous scope") && ReferenceEquals(fresh.Visible.Target, freshBase),
        "an earlier owner cannot publish to another surface even for the same title");
    model.SetActive(true);
    Check(model.Pump() is null && !model.Complete(work, "expired artwork"),
        "reentering must not resurrect retired timers or requests");
}

static void LateImageAfterDeadlineIsRetiredOnFocus()
{
    var (clock, model, _) = Start();
    var old = new Card("同名", true);
    var next = new Card("同名", false);
    model.Focus(old);
    clock.Advance(220);
    var request = Next(model);
    clock.Advance(4000);
    model.Pump();
    Check(model.Visible.ArtworkPending, "old target has entered timed-out fallback");
    model.Focus(next);
    Check(request.Token.IsCancellationRequested && !model.Complete(request, "late wrong pixels") &&
        ReferenceEquals(model.Visible.Target, old) && model.Visible.Artwork is null,
        "timeout does not allow an old result to race the new focus");
    clock.Advance(220);
    model.Pump();
    Check(ReferenceEquals(model.Visible.Target, next) && model.Visible.Artwork is null, "new fallback stayed in scope");
}

static void ReturnToTimedOutTargetBeforeReplacementSettles()
{
    var (clock, model, _) = Start();
    var a = new Card("同名", true);
    var b = new Card("同名", true);
    model.Focus(a);
    clock.Advance(220);
    var obsolete = Next(model);
    clock.Advance(4000);
    Check(model.Pump() is null && ReferenceEquals(model.Visible.Target, a) &&
        model.Visible.Artwork is null && model.Visible.ArtworkPending, "A falls back while its artwork is pending");

    model.Focus(b);
    Check(obsolete.Token.IsCancellationRequested && !model.Visible.ArtworkPending,
        "B cancels A's outstanding work");
    clock.Advance(100);
    model.Focus(a);
    Check(model.TimeUntilNextEvent == Ms(220) && !model.Complete(obsolete, "wrong A art"),
        "return to visible A requests a fresh lookup, not the obsolete token");
    clock.Advance(219);
    Check(model.Pump() is null && ReferenceEquals(model.Visible.Target, a) &&
        model.Visible.Artwork is null, "B must not dispatch and A must not dispatch early");

    clock.Advance(1);
    var current = Next(model);
    Check(ReferenceEquals(current.Target, a) && !ReferenceEquals(current, obsolete) &&
        !current.Token.IsCancellationRequested && !model.Complete(obsolete, "wrong A art"),
        "only the returned card dispatches, with a fresh request");
    Check(model.Complete(current, "fresh A art") && model.Visible.Artwork == "fresh A art" &&
        ReferenceEquals(model.Visible.Target, a), "only fresh A artwork can publish");
    model.Focus(a);
    Check(model.TimeUntilNextEvent is null, "already painted A does not restart the lookup");
}

static void KeyboardOutsideCardsBeforeDispatch()
{
    var (clock, model, home) = Start("complete default image");
    var hovered = new Card("同名", true);
    var keyboard = new Card("同名", true);
    var region = new object();
    model.SetPointerMode(true);
    model.HoverEntered(region);
    model.Focus(hovered);
    clock.Advance(219);
    model.KeyboardTakeover(null);
    clock.Advance(1000);
    model.Focus(hovered); // a delayed programmatic notice cannot reactivate the suspended model
    Check(model.Pump() is null && model.TimeUntilNextEvent is null &&
        ReferenceEquals(model.Visible.Target, home) && model.Visible.Artwork == "complete default image",
        "outside-card keyboard takeover must retire a queued hover without requesting or changing the snapshot");

    model.KeyboardTakeover(keyboard);
    clock.Advance(219);
    Check(model.Pump() is null, "a real keyboard card still gets the full settle interval");
    clock.Advance(1);
    var work = Next(model);
    Check(ReferenceEquals(work.Target, keyboard) && model.Complete(work, "keyboard image"),
        "a legitimate same-title keyboard target can reactivate and publish");
}

static void KeyboardOutsideCardsDuringFetch()
{
    var (clock, model, home) = Start("complete default image");
    var hovered = new Card("共同标题", true);
    var alias = new Card("共同标题", true);
    var region = new object();
    model.SetPointerMode(true);
    model.HoverEntered(region);
    model.Focus(hovered);
    clock.Advance(220);
    var old = Next(model);
    model.HoverExited(region); // also leave a pending idle recovery
    model.KeyboardTakeover(null);
    Check(old.Token.IsCancellationRequested && model.TimeUntilNextEvent is null &&
        !model.Complete(old, "late pixels") && ReferenceEquals(model.Visible.Target, home) &&
        model.Visible.Artwork == "complete default image", "outside-card keyboard takeover cancels an active pointer ticket");
    clock.Advance(5500);
    Check(model.Pump() is null && !model.Complete(old, "late pixels"),
        "no retired network or recovery result can paint after its deadlines");

    model.SetActive(true);
    model.SetPointerMode(true);
    model.HoverEntered(region);
    model.Focus(alias);
    clock.Advance(220);
    var work = Next(model);
    Check(ReferenceEquals(work.Target, alias) && !work.Token.IsCancellationRequested &&
        !model.Complete(old, "late pixels") && model.Complete(work, "fresh pointer image"),
        "a new owned pointer move can reactivate only its exact new ticket");
}

FastFocusAndAtomicReady();
SupersededRequestAndFailure();
HoverRecoveryAndKeyboardTakeover();
ArtworkDeadlineAndLateCurrent();
PageExitAndOwnerChange();
LateImageAfterDeadlineIsRetiredOnFocus();
ReturnToTimedOutTargetBeforeReplacementSettles();
KeyboardOutsideCardsBeforeDispatch();
KeyboardOutsideCardsDuringFetch();
Console.WriteLine("Viora Home preview timing: nine virtual-clock cases passed.");

internal sealed record Card(string Title, bool HasArtwork);
internal sealed class VirtualClock : TimeProvider
{
    private long _ticks;
    public override long TimestampFrequency => TimeSpan.TicksPerSecond;
    public override long GetTimestamp() => _ticks;
    public override DateTimeOffset GetUtcNow() => throw new InvalidOperationException("use monotonic time");
    internal void Advance(int milliseconds) => _ticks += TimeSpan.FromMilliseconds(milliseconds).Ticks;
}
