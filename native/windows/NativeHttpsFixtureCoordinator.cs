using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Account = Viora.WinUI.NativeHttpsSession.Account;
using Discovery = Viora.WinUI.NativeHttpsSession.Discovery;
using Failure = Viora.WinUI.NativeHttpsSession.Failure;
using ItemPage = Viora.WinUI.NativeHttpsSession.ItemPage;
using Reason = Viora.WinUI.NativeHttpsSession.Reason;
using Row = Viora.WinUI.NativeHttpsSession.CatalogTitle;
using View = Viora.WinUI.NativeHttpsSession.View;

namespace Viora.WinUI;

// An owned test host supplies its resolved session and expected fixture ID. The
// window has no address entry, credential entry, trust override, or app launcher.
internal sealed class NativeHttpsFixtureCoordinator : IDisposable
{
    internal enum Phase { Ready, Verifying, Verified, Loading, Page, NoView, Failed, Closed }
    internal readonly record struct Snapshot(Phase Stage, Reason? Error = null, string? ViewTitle = null,
        IReadOnlyList<Row>? Rows = null, int Total = 0, bool HasMore = false);

    internal interface IFixtureSession : IDisposable
    {
        string EffectiveBase { get; }
        NativeHttpsProvider Provider { get; }
        Task<Discovery> DiscoverAsync(CancellationToken cancel);
        Task<Account> LoginFixtureAsync(Discovery probe, CancellationToken cancel);
        Task<IReadOnlyList<View>> ViewsAsync(Account account, CancellationToken cancel);
        Task<ItemPage> FirstItemsAsync(Account account, View view, CancellationToken cancel);
        bool Owns(Account account, View view);
        bool OwnsPage(Account account, ItemPage page);
    }

    private sealed class LoopbackSession(NativeHttpsSession session) : IFixtureSession
    {
        public string EffectiveBase => session.EffectiveBase;
        public NativeHttpsProvider Provider => session.Provider;

        public Task<Discovery> DiscoverAsync(CancellationToken cancel) => session.DiscoverAsync(cancel);
        public async Task<Account> LoginFixtureAsync(Discovery probe, CancellationToken cancel)
        {
            // Same fixed non-secret values as the repository's owned TLS server.
            char[] dummyPassword = " fixture-password ".ToCharArray();
            try { return await session.LoginAsync(probe, "fixture user 示例", dummyPassword, cancel).ConfigureAwait(false); }
            finally { Array.Clear(dummyPassword); }
        }

        public Task<IReadOnlyList<View>> ViewsAsync(Account account, CancellationToken cancel) =>
            session.ViewsAsync(account, cancel);
        public Task<ItemPage> FirstItemsAsync(Account account, View view, CancellationToken cancel) =>
            session.FirstItemsAsync(account, view, cancel);
        public bool Owns(Account account, View view) => session.Owns(account, view);
        public bool OwnsPage(Account account, ItemPage page) => session.OwnsPage(account, page);
        public void Dispose() => session.Dispose();
    }

    private readonly object _gate = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly IFixtureSession _session;
    private readonly string _expectedServerId;
    private Snapshot _state = new(Phase.Ready);
    private Discovery? _verified;
    internal string EffectiveBase { get; }
    internal NativeHttpsProvider Provider { get; }

    internal NativeHttpsFixtureCoordinator(NativeHttpsSession ownedSession, string expectedFixtureServerId)
        : this(new LoopbackSession(ownedSession), expectedFixtureServerId) { }

    internal NativeHttpsFixtureCoordinator(IFixtureSession ownedSession, string expectedFixtureServerId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(expectedFixtureServerId);
        _session = ownedSession;
        _expectedServerId = expectedFixtureServerId;
        EffectiveBase = ownedSession.EffectiveBase;
        Provider = ownedSession.Provider;
    }

    internal Snapshot State { get { lock (_gate) return _state; } }
    // UI work queued before Close resolves this at dispatch, not a saved page.
    internal Snapshot? SnapshotForRender()
    {
        lock (_gate) return _state.Stage == Phase.Closed ? null : _state;
    }

    internal async Task VerifyAsync()
    {
        try
        {
            Task<Discovery> request;
            lock (_gate)
            {
                if (_state.Stage is not (Phase.Ready or Phase.Failed)) return;
                _state = new(Phase.Verifying);
                request = _session.DiscoverAsync(_stop.Token);
            }
            var proof = await request.ConfigureAwait(false);
            lock (_gate)
            {
                if (_state.Stage != Phase.Verifying) return;
                if (!string.Equals(proof.ServerId, _expectedServerId, StringComparison.Ordinal))
                    throw new Failure(Reason.InvalidResponse);
                _verified = proof;
                _state = new(Phase.Verified);
            }
        }
        catch (Failure ex) { SetFailure(Phase.Verifying, ex.Code); }
        catch (OperationCanceledException) { SetFailure(Phase.Verifying, Reason.Cancelled); }
    }

    internal async Task LoginAndReadAsync()
    {
        try
        {
            Task<Account> login;
            lock (_gate)
            {
                if (_state.Stage != Phase.Verified || _verified is not { } oneUse) return;
                _verified = null; // Never auto-retry or reuse a cancelled/failed probe.
                _state = new(Phase.Loading);
                login = _session.LoginFixtureAsync(oneUse, _stop.Token);
            }
            var account = await login.ConfigureAwait(false);

            Task<IReadOnlyList<View>> pendingViews;
            lock (_gate)
            {
                if (_state.Stage != Phase.Loading) return;
                if (!string.Equals(account.ServerId, _expectedServerId, StringComparison.Ordinal))
                    throw new Failure(Reason.InvalidResponse);
                pendingViews = _session.ViewsAsync(account, _stop.Token);
            }
            var views = await pendingViews.ConfigureAwait(false);

            Task<ItemPage> pendingPage;
            View view;
            lock (_gate)
            {
                if (_state.Stage != Phase.Loading) return;
                if (views.Count == 0) { _state = new(Phase.NoView); return; }
                view = views[0];
                if (!_session.Owns(account, view)) throw new Failure(Reason.Stale);
                pendingPage = _session.FirstItemsAsync(account, view, _stop.Token);
            }
            var page = await pendingPage.ConfigureAwait(false);
            lock (_gate)
            {
                if (_state.Stage != Phase.Loading) return;
                if (!ReferenceEquals(page.View, view) || !_session.Owns(account, view) || !_session.OwnsPage(account, page))
                    throw new Failure(Reason.Stale);
                _state = new(Phase.Page, ViewTitle: view.Title, Rows: page.Entries, Total: page.Total, HasMore: page.HasMore);
            }
        }
        catch (Failure ex) { SetFailure(Phase.Loading, ex.Code); }
        catch (OperationCanceledException) { SetFailure(Phase.Loading, Reason.Cancelled); }
    }

    private void SetFailure(Phase pending, Reason reason)
    {
        lock (_gate)
            if (_state.Stage == pending) _state = new(Phase.Failed, Error: reason);
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_state.Stage == Phase.Closed) return;
            _verified = null;
            _state = new(Phase.Closed);
        }
        try { _stop.Cancel(); }
        finally
        {
            _stop.Dispose();
            _session.Dispose(); // Retires token/handles locally, never calls logout.
        }
    }
}
