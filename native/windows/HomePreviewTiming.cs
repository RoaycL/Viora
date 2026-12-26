#nullable enable
using System;
using System.Collections.Generic;
using System.Threading;

namespace Viora.WinUI;

// Home's desk-side timing from Flutter v0.17.8 home_page.dart (_hoverTrack, _setBackdrop).
// One owner/UI dispatcher drives this model. Rearm a one-shot timer from TimeUntilNextEvent
// after each input/Pump/completion; start only work returned by Pump. Owner changes create
// a fresh model and deactivate the old one. The caller still owns each decoded artwork.
// Post cancellation/completion back to the dispatcher; do not reenter from token callbacks.
internal sealed class HomePreviewTiming<TTarget, TArtwork>
    where TTarget : class
    where TArtwork : class
{
    private static readonly TimeSpan FocusSettle = TimeSpan.FromMilliseconds(220);
    private static readonly TimeSpan HoverRecovery = TimeSpan.FromMilliseconds(300);
    private static readonly TimeSpan ArtworkDeadline = TimeSpan.FromSeconds(4);

    private readonly TimeProvider _clock;
    private readonly long _epoch;
    private readonly Func<TTarget, bool> _hasArtwork;
    private readonly HashSet<object> _hovered = new(ReferenceEqualityComparer.Instance);
    private TTarget _default;
    private TTarget? _candidate;
    private ArtworkRequest? _request;
    private TimeSpan? _focusDue, _hoverDue, _artworkDue;
    private bool _active = true, _pointerMode;
    private bool _visibleArtworkRetired;

    // Target owns title, fallback, actions and metadata. Render this whole snapshot,
    // never fields from the pending focus target combined with current artwork.
    internal sealed record Presentation(TTarget Target, TArtwork? Artwork, bool ArtworkPending);

    internal sealed class ArtworkRequest
    {
        private readonly CancellationTokenSource _source = new();
        internal ArtworkRequest(TTarget target)
        {
            Target = target;
            Token = _source.Token;
        }

        internal TTarget Target { get; }
        internal CancellationToken Token { get; }

        internal void Retire(bool cancel)
        {
            try { if (cancel) _source.Cancel(); }
            finally { _source.Dispose(); }
        }
    }

    internal HomePreviewTiming(TimeProvider clock, TTarget initial, TArtwork? initialArtwork,
        Func<TTarget, bool> hasArtwork)
    {
        _clock = clock;
        _epoch = clock.GetTimestamp();
        _default = initial;
        _hasArtwork = hasArtwork;
        Visible = new(initial, initialArtwork, false);
    }

    internal Presentation Visible { get; private set; }
    private TimeSpan Now => _clock.GetElapsedTime(_epoch);

    internal TimeSpan? TimeUntilNextEvent
    {
        get
        {
            if (!_active) return null;
            TimeSpan? due = Earlier(Earlier(_focusDue, _hoverDue), _artworkDue);
            if (due is null) return null;
            var remaining = due.Value - Now;
            return remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero;
        }
    }

    // A base carousel change updates the target read by hover recovery, not the
    // presentation now. The host calls Focus for an explicit carousel commit request.
    internal void UpdateDefault(TTarget target) => _default = target;
    internal void SetPointerMode(bool pointer) => _pointerMode = pointer;

    internal void HoverEntered(object region)
    {
        if (!_active) return;
        _hovered.Add(region);
        _hoverDue = null;
    }

    internal void HoverExited(object region)
    {
        if (_active && _hovered.Remove(region) && _hovered.Count == 0)
            _hoverDue = Now + HoverRecovery;
    }

    // A keyboard or hover-driven card focus queues the matching whole target.
    // Region events track recovery separately: moving over blank space isn't
    // a new focus target, and overlapping pointer regions count only once each.
    internal void Focus(TTarget target)
    {
        if (_active) QueueFocus(target, Now);
    }

    // A keyboard move out of the card deck suspends the pointer generation,
    // rather than merely disabling its idle recovery timer. A keyboard card
    // choice transfers directly to that exact target and can reactivate Home.
    internal void KeyboardTakeover(TTarget? target)
    {
        _pointerMode = false;
        _hovered.Clear();
        _hoverDue = null;
        if (target is null)
        {
            SetActive(false);
            return;
        }
        SetActive(true);
        QueueFocus(target, Now);
    }

    internal void SetActive(bool active)
    {
        if (_active == active) return;
        _active = active;
        if (active) return;
        _hovered.Clear();
        _hoverDue = _focusDue = null;
        _candidate = null;
        RetireRequest();
    }

    internal ArtworkRequest? Pump()
    {
        if (!_active) return null;
        var now = Now;
        if (_hoverDue is { } hoverDue && now >= hoverDue)
        {
            _hoverDue = null;
            if (_pointerMode && _hovered.Count == 0)
                QueueFocus(_default, now); // Recovery uses the same 220 ms presentation debounce.
        }
        if (_focusDue is { } focusDue && now >= focusDue)
        {
            var target = _candidate!;
            _candidate = null;
            _focusDue = null;
            if (!_hasArtwork(target))
                Publish(target, null, pending: false);
            else
            {
                _artworkDue = now + ArtworkDeadline;
                return _request = new ArtworkRequest(target);
            }
        }
        if (_artworkDue is { } deadline && now >= deadline)
        {
            _artworkDue = null;
            // Old title and old pixels remain together until this point. At the
            // deadline show the new target's own fallback, not the old image.
            Publish(_request!.Target, null, pending: true);
        }
        return null;
    }

    // False means no publication (displaced focus, old owner, or already completed).
    // Null is a terminal load failure, not a signal to retain another target's image.
    internal bool Complete(ArtworkRequest request, TArtwork? artwork)
    {
        if (!_active || !ReferenceEquals(_request, request)) return false;
        _request = null;
        _artworkDue = null;
        Publish(request.Target, artwork, pending: false);
        request.Retire(cancel: false);
        return true;
    }

    private void QueueFocus(TTarget target, TimeSpan now)
    {
        if (ReferenceEquals(target, _candidate) || ReferenceEquals(target, _request?.Target)) return;
        _candidate = null;
        _focusDue = null;
        RetireRequest();
        // A visible fallback may belong to an earlier request that was
        // retired while another card was still settling. Returning to that
        // card must load again even though its title is already on screen.
        if (ReferenceEquals(target, Visible.Target) && !_visibleArtworkRetired) return;
        _candidate = target;
        _focusDue = now + FocusSettle;
    }

    private void Publish(TTarget target, TArtwork? artwork, bool pending)
    {
        Visible = new(target, artwork, pending);
        _visibleArtworkRetired = false;
    }

    private void RetireRequest()
    {
        var retired = _request;
        _request = null;
        _artworkDue = null;
        if (Visible.ArtworkPending)
        {
            Visible = Visible with { ArtworkPending = false };
            _visibleArtworkRetired = true;
        }
        retired?.Retire(cancel: true);
    }

    private static TimeSpan? Earlier(TimeSpan? a, TimeSpan? b) =>
        a is null ? b : b is null || a.Value <= b.Value ? a : b;
}
