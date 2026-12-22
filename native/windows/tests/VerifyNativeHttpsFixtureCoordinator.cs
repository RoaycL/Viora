#!/usr/bin/env dotnet
#:include ../NativeHttpsAddress.cs
#:property PublishAot=false
#:include ../NativeHttpsRoute.cs
#:include ../NativeHttpsSession.cs
#:include ../NativeHttpsFixtureCoordinator.cs
using Viora.WinUI;
using Account = Viora.WinUI.NativeHttpsSession.Account;
using Coordinator = Viora.WinUI.NativeHttpsFixtureCoordinator;
using Discovery = Viora.WinUI.NativeHttpsSession.Discovery;
using Failure = Viora.WinUI.NativeHttpsSession.Failure;
using ItemPage = Viora.WinUI.NativeHttpsSession.ItemPage;
using Phase = Viora.WinUI.NativeHttpsFixtureCoordinator.Phase;
using Reason = Viora.WinUI.NativeHttpsSession.Reason;
using View = Viora.WinUI.NativeHttpsSession.View;

await AssertExplicitLoginAndOwnership();
await AssertVerificationFailure();
foreach (var at in new[] { "verify", "login", "views", "items" })
    foreach (bool lateError in new[] { false, true })
        await AssertClose(at, lateError);
Console.WriteLine("viora_native_https_fixture_coordinator=passed");

static async Task AssertExplicitLoginAndOwnership()
{
    var fake = new Fake();
    using var flow = new Coordinator(fake, Fake.ServerId);
    Check(flow.State.Stage == Phase.Ready, "Ready phase absent.");
    await flow.LoginAndReadAsync();
    Check(fake.Requests.Count == 0, "Cold login dispatched.");

    var verify = flow.VerifyAsync();
    await flow.VerifyAsync();
    await flow.LoginAndReadAsync();
    Check(fake.Requests.SequenceEqual(["verify"]), "Pending verify sent duplicate GET or early login.");
    fake.Verified.SetResult(fake.Probe);
    await verify;
    Check(flow.State.Stage == Phase.Verified && flow.State.Rows is null, "Verified alone made rows available.");
    Check(flow.EffectiveBase == fake.EffectiveBase && flow.Provider == NativeHttpsProvider.Emby, "Canonical target changed.");
    Check(fake.Requests.SequenceEqual(["verify"]), "Verify completion auto-logged in.");

    var read = flow.LoginAndReadAsync();
    await flow.LoginAndReadAsync();
    Check(fake.Requests.SequenceEqual(["verify", "login"]), "Repeated activation dispatched additional login or read.");
    fake.LoggedIn.SetResult(fake.SameAccount);
    await fake.ViewsEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));
    fake.Views.SetResult([fake.First, fake.Second]);
    await fake.ItemsEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));
    fake.Items.SetResult(fake.Page(fake.First));
    await read;
    var snapshot = flow.State;
    Check(snapshot.Stage == Phase.Page && snapshot.Rows is [{ Title: "第一条", IsSeries: false }] &&
        snapshot.ViewTitle == fake.First.Title && snapshot.Total == 3 && snapshot.HasMore, "Page projection lost scope or first-page marker.");
    await flow.LoginAndReadAsync();
    Check(fake.Requests.SequenceEqual(["verify", "login", "views", "items"]), "Page retried or advanced automatically.");
    Func<Coordinator.Snapshot?> queuedPaint = flow.SnapshotForRender;
    flow.Dispose();
    Check(queuedPaint() is null && flow.State.Rows is null && fake.DisposeCount == 1, "Queued page paint survived closure.");

    // A plausible same-ID page must never substitute for the selected capability.
    fake = Fake.Ready();
    fake.Views.SetResult([fake.First, fake.Second]);
    fake.Items.SetResult(fake.Page(new View(fake.First.Id, fake.First.Title)));
    using var forgedPage = new Coordinator(fake, Fake.ServerId);
    await forgedPage.VerifyAsync();
    await forgedPage.LoginAndReadAsync();
    Check(forgedPage.State is { Stage: Phase.Failed, Error: Reason.Stale, Rows: null }, "Same-ID forged page published.");

    fake = Fake.Ready();
    fake.Views.SetResult([fake.First]);
    var issuedPage = fake.Page(fake.First);
    var staleReceipt = fake.Page(fake.First, issue: false);
    Check(!ReferenceEquals(staleReceipt, issuedPage) && ReferenceEquals(staleReceipt.View, issuedPage.View) &&
        staleReceipt.Total == issuedPage.Total && staleReceipt.HasMore == issuedPage.HasMore &&
        staleReceipt.Entries.SequenceEqual(issuedPage.Entries) && fake.Owns(fake.SameAccount, fake.First) &&
        fake.OwnsPage(fake.SameAccount, issuedPage) && !fake.OwnsPage(fake.SameAccount, staleReceipt),
        "Stale receipt control must differ only in page ownership.");
    fake.Items.SetResult(staleReceipt);
    using var stalePage = new Coordinator(fake, Fake.ServerId);
    await stalePage.VerifyAsync();
    await stalePage.LoginAndReadAsync();
    Check(stalePage.State is { Stage: Phase.Failed, Error: Reason.Stale, Rows: null } &&
        fake.Requests.SequenceEqual(["verify", "login", "views", "items"]), "Stale same-View page receipt published.");

    fake = Fake.Ready();
    fake.Views.SetResult([new(fake.First.Id, fake.First.Title), fake.Second]);
    using var forgedView = new Coordinator(fake, Fake.ServerId);
    await forgedView.VerifyAsync();
    await forgedView.LoginAndReadAsync();
    Check(forgedView.State is { Stage: Phase.Failed, Error: Reason.Stale, Rows: null } &&
        fake.Requests.SequenceEqual(["verify", "login", "views"]), "Unowned first View fell back to subsequent rows.");

    fake = Fake.Ready();
    fake.Views.SetResult([]);
    using var empty = new Coordinator(fake, Fake.ServerId);
    await empty.VerifyAsync();
    await empty.LoginAndReadAsync();
    Check(empty.State.Stage == Phase.NoView && fake.Requests.SequenceEqual(["verify", "login", "views"]), "Empty Views triggered Items.");
}

static async Task AssertVerificationFailure()
{
    var fake = new Fake();
    fake.Verified.SetResult(new("different fixture"));
    using var wrongId = new Coordinator(fake, Fake.ServerId);
    await wrongId.VerifyAsync();
    await wrongId.LoginAndReadAsync();
    Check(wrongId.State is { Stage: Phase.Failed, Error: Reason.InvalidResponse } && fake.Requests.SequenceEqual(["verify"]), "Mismatched endpoint unlocked login.");

    fake = new();
    fake.Verified.SetException(new Failure(Reason.Untrusted));
    using var wrongTrust = new Coordinator(fake, Fake.ServerId);
    await wrongTrust.VerifyAsync();
    await wrongTrust.LoginAndReadAsync();
    Check(wrongTrust.State is { Stage: Phase.Failed, Error: Reason.Untrusted } && fake.Requests.SequenceEqual(["verify"]), "Trust failure unlocked login.");

    fake = new();
    fake.Verified.SetResult(fake.Probe);
    fake.LoggedIn.SetResult(new("different fixture", "same user"));
    using var wrongAccount = new Coordinator(fake, Fake.ServerId);
    await wrongAccount.VerifyAsync();
    await wrongAccount.LoginAndReadAsync();
    Check(wrongAccount.State is { Stage: Phase.Failed, Error: Reason.InvalidResponse } &&
        fake.Requests.SequenceEqual(["verify", "login"]), "Account from the wrong server dispatched catalog.");
}

static async Task AssertClose(string at, bool lateError)
{
    var former = new Fake();
    // Explicitly closed below. An implicit Dispose would mask a stale-state
    // assertion if a regression resurrects a closed fake's state.
    var oldFlow = new Coordinator(former, Fake.ServerId);
    Task pending = oldFlow.VerifyAsync();
    if (at != "verify")
    {
        former.Verified.SetResult(former.Probe);
        await pending;
        pending = oldFlow.LoginAndReadAsync();
        if (at != "login")
        {
            former.LoggedIn.SetResult(former.SameAccount);
            await former.ViewsEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));
            if (at == "items")
            {
                former.Views.SetResult([former.First, former.Second]);
                await former.ItemsEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));
            }
        }
    }
    string[] oldRequests = [.. former.Requests];
    Func<Coordinator.Snapshot?> queuedPaint = oldFlow.SnapshotForRender;
    oldFlow.Dispose();
    oldFlow.Dispose();
    Check(oldFlow.State.Stage == Phase.Closed && queuedPaint() is null &&
        former.LastCancel.IsCancellationRequested && former.DisposeCount == 1, "Close was not synchronous, permanent and revoking.");

    var next = Fake.Ready(); // All IDs intentionally equal the retired flow's IDs.
    next.Views.SetResult([next.First]);
    next.Items.SetResult(next.Page(next.First));
    using var newFlow = new Coordinator(next, Fake.ServerId);
    await newFlow.VerifyAsync();
    await newFlow.LoginAndReadAsync();
    Check(newFlow.State.Stage == Phase.Page, "Replacement flow failed.");

    if (at == "verify") Finish(former.Verified, former.Probe, lateError);
    else if (at == "login") Finish(former.LoggedIn, former.SameAccount, lateError);
    else if (at == "views") Finish<IReadOnlyList<View>>(former.Views, [former.First], lateError);
    else Finish(former.Items, former.Page(former.First), lateError);
    await pending;
    await oldFlow.VerifyAsync();
    await oldFlow.LoginAndReadAsync();
    Check(oldFlow.State is { Stage: Phase.Closed, Error: null, Rows: null } &&
        queuedPaint() is null && former.Requests.SequenceEqual(oldRequests) &&
        newFlow.State is { Stage: Phase.Page, Rows.Count: 1 } && next.DisposeCount == 0,
        "Late completion painted, requested another step, or revoked the independent same-ID flow.");
    oldFlow.Dispose();
    oldFlow.Dispose();
    Check(former.DisposeCount == 1, "Repeated disposal tore down the transport more than once.");
}

static void Finish<T>(TaskCompletionSource<T> pending, T late, bool error)
{
    if (error) pending.SetException(new Failure(Reason.Unauthorized));
    else pending.SetResult(late);
}

static void Check(bool condition, string label)
{
    if (!condition) throw new InvalidOperationException(label);
}

// No TLS here. Each deferred request intentionally ignores cancellation so close
// must invalidate publication and every next dispatch even if a result arrives.
sealed class Fake : Coordinator.IFixtureSession
{
    public string EffectiveBase => "https://127.0.0.1:40828/fixture/emby";
    public NativeHttpsProvider Provider => NativeHttpsProvider.Emby;
    internal const string ServerId = "fixture-server";
    internal readonly Discovery Probe = new(ServerId);
    internal readonly Account SameAccount = new(ServerId, "user-a");
    internal readonly View First = new("films", "影片"), Second = new("others", "不要回退");
    internal readonly List<string> Requests = [];
    internal CancellationToken LastCancel;
    internal int DisposeCount;
    private ItemPage? _issuedPage;
    internal readonly TaskCompletionSource<Discovery> Verified = Late<Discovery>();
    internal readonly TaskCompletionSource<Account> LoggedIn = Late<Account>();
    internal readonly TaskCompletionSource<IReadOnlyList<View>> Views = Late<IReadOnlyList<View>>();
    internal readonly TaskCompletionSource<ItemPage> Items = Late<ItemPage>();
    internal readonly TaskCompletionSource ViewsEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal readonly TaskCompletionSource ItemsEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static TaskCompletionSource<T> Late<T>() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal static Fake Ready()
    {
        var fake = new Fake();
        fake.Verified.SetResult(fake.Probe);
        fake.LoggedIn.SetResult(fake.SameAccount);
        return fake;
    }

    internal ItemPage Page(View view, bool issue = true)
    {
        var page = new ItemPage(view, [new("第一条", false)], 3, true);
        if (issue) _issuedPage = page;
        return page;
    }
    public bool Owns(Account account, View view) =>
        ReferenceEquals(account, SameAccount) && (ReferenceEquals(view, First) || ReferenceEquals(view, Second));
    public bool OwnsPage(Account account, ItemPage page) =>
        ReferenceEquals(_issuedPage, page) && Owns(account, page.View);

    public Task<Discovery> DiscoverAsync(CancellationToken cancel) => Record("verify", cancel, Verified.Task);
    public Task<Account> LoginFixtureAsync(Discovery proof, CancellationToken cancel) =>
        ReferenceEquals(proof, Probe) ? Record("login", cancel, LoggedIn.Task) : throw new InvalidOperationException("Wrong probe.");
    public Task<IReadOnlyList<View>> ViewsAsync(Account account, CancellationToken cancel)
    {
        if (!ReferenceEquals(account, SameAccount)) throw new InvalidOperationException("Wrong account.");
        var task = Record("views", cancel, Views.Task);
        ViewsEntered.SetResult();
        return task;
    }

    public Task<ItemPage> FirstItemsAsync(Account account, View view, CancellationToken cancel)
    {
        if (!ReferenceEquals(account, SameAccount) || !ReferenceEquals(view, First))
            throw new InvalidOperationException("Wrong selected view.");
        var task = Record("items", cancel, Items.Task);
        ItemsEntered.SetResult();
        return task;
    }

    private Task<T> Record<T>(string step, CancellationToken cancel, Task<T> task)
    {
        if (DisposeCount != 0 || cancel.IsCancellationRequested) throw new InvalidOperationException("Dispatch after cancellation.");
        LastCancel = cancel;
        Requests.Add(step);
        return task;
    }

    public void Dispose() => ++DisposeCount;
}
