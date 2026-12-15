#!/usr/bin/env dotnet
#:include EmbyPlaybackFixtureClient.cs
#:include ../ProviderDiscovery.cs
#:include ../ProviderPlaybackInfo.cs
#:property PublishAot=false
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Viora.WinUI;
using Client = Viora.WinUI.EmbyPlaybackFixtureClient;

if (args.Length != 2) throw new ArgumentException("Pass the paths to the platform Rust core and synthetic MP4.");
string library = Path.GetFullPath(args[0]);
NativeLibrary.SetDllImportResolver(typeof(Client).Assembly, (name, _, _) =>
    name == "viora_core" ? NativeLibrary.Load(library) : IntPtr.Zero);

var clip = File.ReadAllBytes(args[1]);
Check(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(clip)).Equals(
    "16b7614123344644d1f37a71d4b3f3333ae9d950d508c99599e6459ecfaabf54",
    StringComparison.OrdinalIgnoreCase), "Unexpected test clip");
using var server = new Fixture(clip);
using var client = new Client(server.BaseUri, "synthetic", TimeSpan.FromSeconds(5));
using var shortDeadline = new Client(server.BaseUri, "synthetic", TimeSpan.FromMilliseconds(250));

using var discoveryCancel = new CancellationTokenSource();
var timeout = TimeSpan.FromSeconds(5);
Uri ProbeOrigin(string scenario) => new(server.BaseUri, $"probe/{scenario}/");
async Task CheckProbe(string scenario, int provider, ProviderDiscovery.Result expected, TimeSpan? budget = null) =>
    Check(await ProviderDiscovery.ProbeAsync(ProbeOrigin(scenario), provider, budget ?? timeout, default) == expected,
        $"Discovery {scenario} did not report {expected}");
await CheckProbe("valid-emby", 1, ProviderDiscovery.Result.Identified);
await CheckProbe("jellyfin", 2, ProviderDiscovery.Result.Identified);
await CheckProbe("wrong", 2, ProviderDiscovery.Result.WrongProvider);
await CheckProbe("invalid", 2, ProviderDiscovery.Result.InvalidResponse);
await CheckProbe("oversize", 2, ProviderDiscovery.Result.InvalidResponse);
await CheckProbe("oversize-chunked", 2, ProviderDiscovery.Result.InvalidResponse);
await CheckProbe("redirect", 1, ProviderDiscovery.Result.Rejected);
Check(server.Redirects == 0, "discovery followed redirect");
await CheckProbe("slow", 2, ProviderDiscovery.Result.TimedOut, TimeSpan.FromMilliseconds(250));
Check(await ProviderDiscovery.ProbeAsync(new Uri("https://example.invalid/"), 1, timeout, default)
    == ProviderDiscovery.Result.InvalidEndpoint, "discovery allowed a non-loopback origin");
Check(await ProviderDiscovery.ProbeAsync(new Uri(server.BaseUri, "probe/a%2Fb/"), 2, timeout, default)
    == ProviderDiscovery.Result.InvalidEndpoint, "discovery allowed an encoded path separator");
discoveryCancel.Cancel();
try
{
    await ProviderDiscovery.ProbeAsync(ProbeOrigin("valid-emby"), 1, timeout, discoveryCancel.Token);
    throw new InvalidOperationException("Discovery ignored caller cancellation.");
}
catch (OperationCanceledException) when (discoveryCancel.IsCancellationRequested) { }
Console.WriteLine("Provider discovery: Rust targets and tokenless HTTP passed for both fixtures; timeout, redirect and invalid responses rejected.");


Uri LoginOrigin(string scenario) => new(server.BaseUri, $"login/{scenario}/");
foreach (var (provider, scenario) in new[] { (1, "valid-emby"), (2, "jellyfin") })
{
    var uri = LoginOrigin(scenario);
    var (result, session) = await ProviderDiscovery.SignInFixtureAsync(uri, provider, timeout, default);
    Check(result == ProviderDiscovery.Result.Identified && session is not null &&
        session.Origin == uri && session.Provider == provider &&
        session.UserId == "fixture-user-id" && session.Token == "fixture-token", $"fixture login {scenario} lost account scope ({result})");
}
foreach (var (scenario, result) in new[]
{
    ("denied", ProviderDiscovery.Result.Rejected),
    ("redirect", ProviderDiscovery.Result.Rejected),
    ("business-error", ProviderDiscovery.Result.InvalidResponse),
    ("missing-user", ProviderDiscovery.Result.InvalidResponse),
    ("duplicate-token", ProviderDiscovery.Result.InvalidResponse),
    ("invalid-unicode", ProviderDiscovery.Result.InvalidResponse),
    ("oversize", ProviderDiscovery.Result.InvalidResponse),
    ("slow", ProviderDiscovery.Result.TimedOut),
})
{
    var got = await ProviderDiscovery.SignInFixtureAsync(LoginOrigin(scenario), 2,
        scenario == "slow" ? TimeSpan.FromMilliseconds(250) : timeout, default);
    Check(got.Result == result && got.Session is null, $"login {scenario} did not fail closed as {result}");
}
var foreign = await ProviderDiscovery.SignInFixtureAsync(new Uri("https://example.invalid/"), 2, timeout, default);
Check(foreign.Result == ProviderDiscovery.Result.InvalidEndpoint && foreign.Session is null && server.Redirects == 0,
    "login followed a redirect or allowed a nonfixture origin");
try
{
    await ProviderDiscovery.SignInFixtureAsync(LoginOrigin("jellyfin"), 2, timeout, discoveryCancel.Token);
    throw new InvalidOperationException("Sign-in ignored caller cancellation.");
}
catch (OperationCanceledException) when (discoveryCancel.IsCancellationRequested) { }
Console.WriteLine("Provider sign-in: real loopback POST passed for both fixtures; invalid sessions never published.");

foreach (var (provider, scenario, result) in new[]
{
    (1, "valid-emby", ProviderDiscovery.Result.Identified),
    (2, "jellyfin", ProviderDiscovery.Result.Identified),
    (2, "views-empty", ProviderDiscovery.Result.Identified),
    (2, "views-duplicate", ProviderDiscovery.Result.InvalidResponse),
    (2, "views-count", ProviderDiscovery.Result.InvalidResponse),
    (2, "views-denied", ProviderDiscovery.Result.Rejected),
    (2, "views-redirect", ProviderDiscovery.Result.Rejected),
})
{
    var login = await ProviderDiscovery.SignInFixtureAsync(LoginOrigin(scenario), provider, timeout, default);
    var session = login.Session ?? throw new InvalidOperationException("Views fixture sign-in failed.");
    var got = await ProviderDiscovery.ListFixtureViewsAsync(session, timeout, default);
    Check(got.Result == result, $"Views {scenario} returned {got.Result} instead of {result}");
    if (result != ProviderDiscovery.Result.Identified)
        Check(got.Views is null, "Failure silently became empty or partial views");
    else if (scenario == "views-empty")
        Check(got.Views?.Count == 0, "Confirmed empty views could not be distinguished");
    else
        Check(got.Views?.Count == 2 && got.Views[0].Id == "films" && got.Views[1].Name == "剧集",
            "Authenticated media libraries were not returned in server order");
}
Check(server.Redirects == 0, "Views followed a redirect with identity");
Console.WriteLine("Provider views: login-to-library for both fixtures; empty, invalid and denied remain distinct.");

foreach (var (provider, scenario, result) in new[]
{
    (1, "valid-emby", ProviderDiscovery.Result.Identified),
    (2, "jellyfin", ProviderDiscovery.Result.Identified),
    (2, "items-empty", ProviderDiscovery.Result.Identified),
    (2, "items-changing", ProviderDiscovery.Result.InvalidResponse),
    (2, "items-duplicate", ProviderDiscovery.Result.InvalidResponse),
    (2, "items-denied", ProviderDiscovery.Result.Rejected),
    (2, "items-slow", ProviderDiscovery.Result.TimedOut),
    (2, "play-denied", ProviderDiscovery.Result.Identified),
    (2, "play-malformed", ProviderDiscovery.Result.Identified),
    (2, "play-slow", ProviderDiscovery.Result.Identified),
    (2, "stream-type", ProviderDiscovery.Result.Identified),
    (2, "stream-range", ProviderDiscovery.Result.Identified),
    (2, "stream-redirect", ProviderDiscovery.Result.Identified),
    (2, "stream-slow", ProviderDiscovery.Result.Identified),
    (2, "stream-stale", ProviderDiscovery.Result.Identified),
})
{
    var login = await ProviderDiscovery.SignInFixtureAsync(LoginOrigin(scenario), provider, timeout, default);
    var session = login.Session ?? throw new InvalidOperationException("Catalog fixture sign-in failed.");
    var views = await ProviderDiscovery.ListFixtureViewsAsync(session, timeout, default);
    var view = views.Views?[0] ?? throw new InvalidOperationException("Catalog fixture views failed.");
    var listing = await ProviderDiscovery.ListFixtureItemsAsync(session, view,
        scenario == "items-slow" ? TimeSpan.FromMilliseconds(400) : timeout, default);
    Check(listing.Result == result, $"Catalog {scenario} returned {listing.Result} instead of {result}");
    if (result != ProviderDiscovery.Result.Identified)
        Check(listing.Items is null, "Failed catalog exposed partial rows");
    else if (scenario == "items-empty")
        Check(listing.Items?.Count == 0, "Verified empty catalog was lost");
    else
        Check(listing.Items?.Count == 3 && listing.Items[0].Id == "a" && listing.Items[2].Id == "c",
            "Catalog short pages were not counted correctly");
    if (listing.Items is { Count: > 0 } rows)
    {
        var wanted = scenario switch
        {
            "play-denied" => ProviderDiscovery.Result.Rejected,
            "play-malformed" => ProviderDiscovery.Result.InvalidResponse,
            "play-slow" => ProviderDiscovery.Result.TimedOut,
            _ => ProviderDiscovery.Result.Identified,
        };
        var info = await ProviderDiscovery.ReadFixturePlaybackInfoAsync(session, rows[0], "second",
            scenario == "play-slow" ? TimeSpan.FromMilliseconds(400) : timeout, default);
        Check(info.Result == wanted, $"PlaybackInfo {scenario} was {info.Result}, expected {wanted}");
        if (wanted == ProviderDiscovery.Result.Identified)
            Check(info.Playback is { Item: "a", Version: "second", Session: "visit", DurationMs: 120_003 },
                "PlaybackInfo selected the wrong native source");
        else
            Check(info.Playback is null, "Failed PlaybackInfo published a source");
        if (info.Playback is { } ticket)
        {
            var expected = scenario switch
            {
                "stream-type" or "stream-range" => ProviderDiscovery.Result.InvalidResponse,
                "stream-redirect" => ProviderDiscovery.Result.Rejected,
                "stream-slow" => ProviderDiscovery.Result.TimedOut,
                _ => ProviderDiscovery.Result.Identified,
            };
            if (scenario == "stream-stale")
            {
                var pending = ProviderDiscovery.ReadFixtureClipAsync(session, ticket, null, timeout, default);
                try
                {
                    await server.StreamEntered.Task.WaitAsync(timeout);
                    Check((await ProviderDiscovery.ListFixtureViewsAsync(session, timeout, default)).Result ==
                        ProviderDiscovery.Result.Identified, "Could not supersede blocked stream");
                }
                finally { server.ReleaseStream.TrySetResult(); }
                Check(await pending is (ProviderDiscovery.Result.StaleSelection, null),
                    "A superseded in-flight stream published bytes");
                continue;
            }
            var transfer = await ProviderDiscovery.ReadFixtureClipAsync(session, ticket,
                scenario == "stream-range" ? (1024, 1055) : null,
                scenario == "stream-slow" ? TimeSpan.FromMilliseconds(400) : timeout, default);
            Check(transfer.Result == expected, $"Fixture transfer {scenario}: {transfer.Result}, expected {expected}");
            if (expected == ProviderDiscovery.Result.Identified)
                Check(transfer.Bytes?.SequenceEqual(clip) == true, "Fixture transfer returned wrong bytes");
            else
                Check(transfer.Bytes is null, "Failed transfer published bytes");
            if (scenario is "valid-emby" or "jellyfin")
            {
                var partial = await ProviderDiscovery.ReadFixtureClipAsync(session, ticket, (1024, 1055), timeout, default);
                Check(partial.Result == ProviderDiscovery.Result.Identified &&
                    partial.Bytes?.SequenceEqual(clip[1024..1056]) == true, "Fixture transfer returned wrong range");
                var foreignStreamLogin = await ProviderDiscovery.SignInFixtureAsync(LoginOrigin(scenario), provider, timeout, default);
                Check((await ProviderDiscovery.ReadFixtureClipAsync(foreignStreamLogin.Session!, ticket, null, timeout, default))
                    is (ProviderDiscovery.Result.StaleSelection, null), "Foreign login got fixture bytes");
                await ProviderDiscovery.ListFixtureViewsAsync(session, timeout, default);
                Check((await ProviderDiscovery.ReadFixtureClipAsync(session, ticket, null, timeout, default))
                    is (ProviderDiscovery.Result.StaleSelection, null), "Superseded view got fixture bytes");
            }
        }

        if (scenario == "jellyfin")
        {
            var secondLogin = await ProviderDiscovery.SignInFixtureAsync(LoginOrigin(scenario), provider, timeout, default);
            Check((await ProviderDiscovery.ReadFixturePlaybackInfoAsync(secondLogin.Session!, rows[0], null, timeout, default)).Result
                == ProviderDiscovery.Result.StaleSelection, "PlaybackInfo leaked through another login");
            Check((await ProviderDiscovery.ReadFixturePlaybackInfoAsync(session, rows[0], "not-a-version", timeout, default)).Playback
                is null, "Missing version silently fell back");
        }
    }
    if (scenario == "jellyfin")
    {
        var second = await ProviderDiscovery.SignInFixtureAsync(LoginOrigin(scenario), provider, timeout, default);
        Check((await ProviderDiscovery.ListFixtureItemsAsync(second.Session!, view, timeout, default)).Result
            == ProviderDiscovery.Result.StaleSelection, "Different login accepted the view");
        await ProviderDiscovery.ListFixtureViewsAsync(session, timeout, default);
        Check((await ProviderDiscovery.ListFixtureItemsAsync(session, view, timeout, default)).Result
            == ProviderDiscovery.Result.StaleSelection, "Superseded view accepted");
    }
}
Console.WriteLine("Provider catalog: both authenticated fixtures verified short pages, empty, duplication, changed totals, denial, deadline and stale scope.");

Console.WriteLine("Provider PlaybackInfo: both fixtures used scoped POST and exact source selection; failure never published a source.");

Console.WriteLine("Provider fixture stream: verified full and ranged selected bytes, rejected stale scope, redirects, bad headers and deadline.");

var play = await client.ResolveAsync("movie", "viewer", "second", default);
Check(play.Version == "second" && play.Session == "visit" && play.DurationMs == 120_003, "exact version/ticks");
Check((await client.FetchFixtureClipAsync(play, null)).SequenceEqual(clip), "selected clip bytes");
Check((await client.FetchFixtureClipAsync(play, (1024, 1055))).SequenceEqual(clip[1024..1056]), "selected clip byte range");
try { await client.FetchFixtureClipAsync(play with { Version = "first" }, null); throw new Exception("Accepted the wrong stream"); }
catch (InvalidDataException) { }

await Reject(-11, () => client.ResolveAsync("movie", "viewer", "missing", default));
await Reject(-9, () => client.ResolveAsync("missing-list", "viewer", null, default));
await Reject(-9, () => client.ResolveAsync("duplicate", "viewer", null, default));
await Reject(-9, () => client.ResolveAsync("oversized", "viewer", null, default));
await Reject(-10, () => client.ResolveAsync("empty", "viewer", null, default));
await Reject(-5, () => client.ResolveAsync("auth", "viewer", null, default));
await Reject(-8, () => client.ResolveAsync("business-error", "viewer", null, default));
await Reject(-9, () => client.ResolveAsync("redirect", "viewer", null, default));
Check(server.Redirects == 0, "followed redirect with synthetic authorization");
await Reject(-3, () => client.ResolveAsync("movie", "viewer", null, new CancellationToken(true)));
await Reject(-3, async () =>
{
    using var cancel = new CancellationTokenSource();
    var pending = client.ResolveAsync("cancel-mid-body", "viewer", null, cancel.Token);
    await server.BodyEntered.Task.WaitAsync(TimeSpan.FromSeconds(4));
    cancel.Cancel();
    return await pending;
});
await Reject(-3, async () =>
{
    using var cancel = new CancellationTokenSource();
    var pending = client.ResolveAsync("cancel-mid-header", "viewer", null, cancel.Token);
    await server.HeaderEntered.Task.WaitAsync(TimeSpan.FromSeconds(4));
    cancel.Cancel();
    return await pending;
});
await Reject(-2, () => shortDeadline.ResolveAsync("slow", "viewer", null, default));
Check(await client.StopAsync(play, 321, default) == Client.StopOutcome.Confirmed, "confirmed stop");
Check(server.Stops.TryDequeue(out long recorded) && recorded == 3_210_000, "wrong Emby tick unit");
Check(await shortDeadline.StopAsync(play, 456, default) == Client.StopOutcome.Unknown, "incorrectly confirmed lost reply");
Check(server.Stops.TryDequeue(out recorded) && recorded == 4_560_000, "server did not record lost reply");
Check(await client.ObservePositionTicksAsync(play.Item, "viewer", default) == recorded,
    "read-back did not find the position despite the lost stop acknowledgement");
Check(await client.ObservePositionTicksAsync(play.Item, "other", default) is null, "read from wrong user");
Check(await client.ObservePositionTicksAsync("wrong-id", "viewer", default) is null, "accepted progress for a different item");
Check(await client.ObservePositionTicksAsync("malformed", "viewer", default) is null, "accepted malformed progress");
Check(await client.ObservePositionTicksAsync("zero", "viewer", default) == 0, "explicit zero became indistinguishable from unavailable");
Check(server.Stops.IsEmpty, "reading progress sent another stop write");
Console.WriteLine("Resume observation: recovered after lost stop acknowledgment without retry.");

try { await client.StopAsync(play, long.MaxValue, default); throw new Exception("Accepted overflowing progress"); }
catch (ArgumentOutOfRangeException) { }
Check(server.Stops.IsEmpty, "auto-retried or dispatched unrepresentable progress");
var shelf = await client.ReadCatalogAsync("viewer", "ok", default);
Check(shelf.Select(x => x.Id).SequenceEqual(new[] { "m1", "s2", "m3" }), "wrong offset or order");
Check(shelf[1].Type == "Series", "wrong row type");
foreach (var (scenario, code) in new (string, int)[] {
    ("duplicate", -9), ("changed", -9), ("short", -9), ("missing-total", -9),
    ("missing-items", -9), ("overshoot", -9), ("auth", -5), ("server-error", -8),
    ("slow", -2), ("cancel", -3)
})
{
    var previous = shelf;
    using var catalogCancel = new CancellationTokenSource();
    try
    {
        var pending = (scenario == "slow" ? shortDeadline : client)
            .ReadCatalogAsync("viewer", scenario, catalogCancel.Token);
        if (scenario == "cancel")
        {
            await server.CatalogPauseEntered.Task.WaitAsync(TimeSpan.FromSeconds(4));
            catalogCancel.Cancel();
        }
        shelf = await pending;
    }
    catch (Client.Rejected ex) when (ex.Code == code)
    {
        Check(ReferenceEquals(previous, shelf), "partial rows replaced prior catalog");
        continue;
    }
    throw new InvalidOperationException($"Catalog failure not rejected: {scenario}");
}
Check((await client.ReadCatalogAsync("viewer", "empty", default)).Count == 0, "explicit empty rejected");
Console.WriteLine("Catalog loopback: correct short-page offsets and 10 failures rejected without replacing earlier rows.");

Console.WriteLine("Emby/Jellyfin loopback passed: selected version, MP4 bytes/range, 13 negative paths, tick conversion and lost stop acknowledgement.");

static void Check(bool ok, string name)
{
    if (!ok) throw new InvalidOperationException(name);
}
static async Task Reject(int code, Func<Task<Client.Playback>> run)
{
    try { await run(); }
    catch (Client.Rejected rejected) when (rejected.Code == code) { return; }
    throw new InvalidOperationException($"Expected Rust decision {code}.");
}

sealed class Fixture : IDisposable
{
    private const string Valid = """
        {"PlaySessionId":"visit","MediaSources":[{"Id":"first"},{"Id":"second","RunTimeTicks":1200030000}]}
        """;
    private readonly HttpListener _http = new();
    private readonly Task _listen;
    private readonly ConcurrentBag<Task> _active = new();
    private long _positionTicks;
    private int _redirects;
    private int _stopping;
    private readonly byte[] _clip;
    public Uri BaseUri { get; }
    public ConcurrentQueue<long> Stops { get; } = new();
    public int Redirects => Volatile.Read(ref _redirects);
    public TaskCompletionSource CatalogPauseEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource HeaderEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource StreamEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource ReleaseStream { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource BodyEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Fixture(byte[] clip)
    {
        if (clip.Length <= 1055) throw new ArgumentException("Fixture clip is too short.", nameof(clip));
        _clip = clip;
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        BaseUri = new($"http://127.0.0.1:{((IPEndPoint)probe.LocalEndpoint).Port}/fixture/");
        probe.Stop();
        _http.Prefixes.Add(BaseUri.AbsoluteUri);
        _http.Start();
        _listen = ListenAsync();
    }

    private async Task ListenAsync()
    {
        try { while (_http.IsListening) _active.Add(ServeAsync(await _http.GetContextAsync())); }
        catch (HttpListenerException) when (Volatile.Read(ref _stopping) != 0) { }
        catch (ObjectDisposedException) when (Volatile.Read(ref _stopping) != 0) { }
    }

    private async Task ServeAsync(HttpListenerContext context)
    {
        var reply = context.Response;
        // Keep protocol cases independent: a deliberately unread oversized
        // response must not influence which connection serves the next case.
        reply.KeepAlive = false;
        string path = context.Request.Url!.AbsolutePath;
        string json = Valid;
        try
        {
            if (path.StartsWith("/fixture/probe/", StringComparison.Ordinal))
            {
                bool emby = path.EndsWith("/emby/System/Info/Public", StringComparison.Ordinal);
                string tail = emby ? "/emby/System/Info/Public" : "/System/Info/Public";
                if (context.Request.HttpMethod != "GET" || !path.EndsWith(tail, StringComparison.Ordinal) ||
                    path.Length <= "/fixture/probe/".Length + tail.Length ||
                    context.Request.Headers["X-Emby-Token"] is not null || context.Request.Url.Query.Length != 0)
                {
                    reply.StatusCode = 400;
                    return;
                }
                string scenario = path["/fixture/probe/".Length..^tail.Length];
                string? identity = context.Request.Headers[emby ? "X-Emby-Authorization" : "Authorization"];
                if (identity is null || !identity.StartsWith("MediaBrowser ", StringComparison.Ordinal) ||
                    identity.Contains("Token=", StringComparison.OrdinalIgnoreCase) ||
                    context.Request.Headers[emby ? "Authorization" : "X-Emby-Authorization"] is not null ||
                    (scenario is "valid-emby" or "redirect") != emby)
                {
                    reply.StatusCode = 400;
                    return;
                }
                if (scenario == "redirect")
                {
                    reply.Redirect(new Uri(BaseUri, "redirect-target").AbsoluteUri);
                    return;
                }
                if (scenario == "slow") await Task.Delay(1200);
                if (scenario is "oversize" or "oversize-chunked")
                {
                    var invalid = new byte[32 * 1024 + 1];
                    if (scenario == "oversize-chunked") reply.SendChunked = true;
                    else reply.ContentLength64 = invalid.Length;
                    await reply.OutputStream.WriteAsync(invalid);
                    return;
                }
                string discovery = scenario switch
                {
                    "valid-emby" or "wrong" => """{"ProductName":"Emby Server","Id":"fake"}""",
                    "invalid" => """{"ProductName":"Jellyfin Server","Id":""}""",
                    _ => """{"ProductName":"Jellyfin Server","Id":"fake"}""",
                };
                byte[] discoveryBytes = Encoding.UTF8.GetBytes(discovery);
                reply.ContentType = "application/json";
                await reply.OutputStream.WriteAsync(discoveryBytes);
                return;
            }

            if (path.StartsWith("/fixture/login/", StringComparison.Ordinal))
            {
                const string prefix = "/fixture/login/";
                const string streamPath = "/Videos/a/stream.mp4";
                if (path.EndsWith(streamPath, StringComparison.Ordinal))
                {
                    bool embyStream = path.EndsWith("/emby" + streamPath, StringComparison.Ordinal);
                    string streamCase = path[prefix.Length..^(streamPath.Length + (embyStream ? 5 : 0))];
                    var q = context.Request.QueryString;
                    var h = context.Request.Headers;
                    if (context.Request.HttpMethod != "GET" || (streamCase == "valid-emby") != embyStream ||
                        q.Count != 5 || q["Static"] != "true" || q["MediaSourceId"] != "second" ||
                        q["PlaySessionId"] != "visit" || q["DeviceId"] != "viora-loopback-server" ||
                        q["api_key"] != "fixture-token" || h["Authorization"] is not null ||
                        h["X-Emby-Authorization"] is not null || h["X-Emby-Token"] is not null)
                    {
                        reply.StatusCode = 400;
                        return;
                    }
                    if (streamCase == "stream-redirect")
                    {
                        reply.Redirect("/fixture/login/jellyfin/Videos/a/stream.mp4?Static=true&MediaSourceId=second&PlaySessionId=visit&DeviceId=viora-loopback-server&api_key=fixture-token");
                        return;
                    }
                    if (streamCase == "stream-stale")
                    {
                        StreamEntered.TrySetResult();
                        await ReleaseStream.Task.WaitAsync(TimeSpan.FromSeconds(10));
                    }
                    if (streamCase == "stream-slow") await Task.Delay(1200);
                    reply.ContentType = streamCase == "stream-type" ? "text/plain" : "video/mp4";
                    if (h["Range"] is null)
                    {
                        reply.ContentLength64 = _clip.Length;
                        await reply.OutputStream.WriteAsync(_clip);
                    }
                    else if (h["Range"] == "bytes=1024-1055")
                    {
                        reply.StatusCode = 206;
                        string bounds = streamCase == "stream-range" ? "1025-1056" : "1024-1055";
                        reply.AddHeader("Content-Range", $"bytes {bounds}/{_clip.Length}");
                        reply.ContentLength64 = 32;
                        await reply.OutputStream.WriteAsync(_clip.AsMemory(1024, 32));
                    }
                    else reply.StatusCode = 416;
                    return;
                }
                const string viewsPath = "/Users/fixture-user-id/Views";
                const string itemsPath = "/Users/fixture-user-id/Items";
                const string playbackPath = "/Items/a/PlaybackInfo";
                bool playback = path.EndsWith(playbackPath, StringComparison.Ordinal);
                bool catalog = path.EndsWith(itemsPath, StringComparison.Ordinal);
                if (playback || catalog || path.EndsWith(viewsPath, StringComparison.Ordinal))
                {
                    string resource = playback ? playbackPath : catalog ? itemsPath : viewsPath;
                    bool isEmby = path.EndsWith("/emby" + resource, StringComparison.Ordinal);
                    string viewCase = path[prefix.Length..^(resource.Length + (isEmby ? 5 : 0))];
                    var headers = context.Request.Headers;
                    string? embyAuth = headers["X-Emby-Authorization"];
                    string? jellyfinAuth = headers["Authorization"];
                    bool authorized = isEmby
                        ? embyAuth?.StartsWith("MediaBrowser ", StringComparison.Ordinal) == true &&
                            !embyAuth.Contains("Token=", StringComparison.OrdinalIgnoreCase) &&
                            jellyfinAuth is null && headers["X-Emby-Token"] == "fixture-token"
                        : jellyfinAuth?.StartsWith("MediaBrowser ", StringComparison.Ordinal) == true &&
                            jellyfinAuth.EndsWith(", Token=\"fixture-token\"", StringComparison.Ordinal) &&
                            embyAuth is null && headers["X-Emby-Token"] is null;
                    if (!authorized || context.Request.HttpMethod != (playback ? "POST" : "GET") ||
                        (!playback && !catalog && context.Request.Url.Query.Length != 0) ||
                        (viewCase == "valid-emby") != isEmby)
                    {
                        reply.StatusCode = 400;
                        return;
                    }
                    if (playback)
                    {
                        var query = context.Request.QueryString;
                        using var body = await JsonDocument.ParseAsync(context.Request.InputStream);
                        if (query["UserId"] != "fixture-user-id" || query["IsPlayback"] != "true" ||
                            query["AutoOpenLiveStream"] != "true" ||
                            body.RootElement.GetProperty("UserId").GetString() != "fixture-user-id")
                        {
                            reply.StatusCode = 400;
                            return;
                        }
                        if (viewCase == "play-denied") { reply.StatusCode = 401; return; }
                        if (viewCase == "play-slow") await Task.Delay(1200);
                        string info = viewCase == "play-malformed"
                            ? """{"MediaSources":[{"Id":"second"},{"Id":"second"}]}""" : Valid;
                        reply.ContentType = "application/json";
                        await reply.OutputStream.WriteAsync(Encoding.UTF8.GetBytes(info));
                        return;
                    }
                    if (catalog)
                    {
                        var query = context.Request.QueryString;
                        string? offset = query["StartIndex"];
                        if (query["ParentId"] != "films" || query["Limit"] != "100" ||
                            query["SortBy"] != "DateCreated,SortName" ||
                            query["IncludeItemTypes"] != "Movie,Series" || offset is not ("0" or "1"))
                        {
                            reply.StatusCode = 400;
                            return;
                        }
                        if (viewCase == "items-denied" && offset == "1") { reply.StatusCode = 401; return; }
                        if (viewCase == "items-slow" && offset == "1") await Task.Delay(1200);
                        string catalogJson = (viewCase, offset) switch
                        {
                            ("items-empty", "0") => """{"Items":[],"TotalRecordCount":0}""",
                            (_, "0") => """{"Items":[{"Id":"a","Name":"First","Type":"Movie"}],"TotalRecordCount":3}""",
                            ("items-duplicate", "1") => """{"Items":[{"Id":"a","Name":"Duplicate","Type":"Movie"},{"Id":"c","Name":"Third","Type":"Series"}],"TotalRecordCount":3}""",
                            ("items-changing", "1") => """{"Items":[{"Id":"b","Name":"Second","Type":"Movie"}],"TotalRecordCount":2}""",
                            _ => """{"Items":[{"Id":"b","Name":"Second","Type":"Movie"},{"Id":"c","Name":"Third","Type":"Series"}],"TotalRecordCount":3}""",
                        };
                        reply.ContentType = "application/json";
                        await reply.OutputStream.WriteAsync(Encoding.UTF8.GetBytes(catalogJson));
                        return;
                    }
                    if (viewCase == "views-denied") { reply.StatusCode = 401; return; }
                    if (viewCase == "views-redirect") { reply.Redirect(new Uri(BaseUri, "redirect-target").AbsoluteUri); return; }
                    string views = viewCase switch
                    {
                        "views-empty" => """{"Items":[],"TotalRecordCount":0}""",
                        "views-duplicate" => """{"Items":[{"Id":"films","Name":"Movies"},{"Id":"films","Name":"Series"}]}""",
                        "views-count" => """{"Items":[{"Id":"films","Name":"Movies"}],"TotalRecordCount":2}""",
                        _ => """{"Items":[{"Id":"films","Name":"Movies"},{"Id":"shows","Name":"剧集"}],"TotalRecordCount":2}""",
                    };
                    reply.ContentType = "application/json";
                    await reply.OutputStream.WriteAsync(Encoding.UTF8.GetBytes(views));
                    return;
                }
                const string suffix = "/Users/AuthenticateByName";
                bool emby = path.EndsWith("/emby" + suffix, StringComparison.Ordinal);
                int tail = suffix.Length + (emby ? 5 : 0);
                if (!path.EndsWith(suffix, StringComparison.Ordinal) || path.Length <= prefix.Length + tail)
                {
                    reply.StatusCode = 400;
                    return;
                }
                string scenario = path[prefix.Length..^tail];
                string? identity = context.Request.Headers[emby ? "X-Emby-Authorization" : "Authorization"];
                using var payload = new StreamReader(context.Request.InputStream, Encoding.UTF8);
                if (context.Request.HttpMethod != "POST" || context.Request.Url.Query.Length != 0 ||
                    (scenario == "valid-emby") != emby || identity is null ||
                    !identity.StartsWith("MediaBrowser ", StringComparison.Ordinal) ||
                    identity.Contains("Token=", StringComparison.OrdinalIgnoreCase) ||
                    context.Request.Headers["X-Emby-Token"] is not null ||
                    context.Request.Headers[emby ? "Authorization" : "X-Emby-Authorization"] is not null ||
                    await payload.ReadToEndAsync() != """{"Username":"fixture-user","Pw":"fixture-password"}""")
                {
                    reply.StatusCode = 400;
                    return;
                }
                if (scenario == "denied") { reply.StatusCode = 401; return; }
                if (scenario == "redirect") { reply.Redirect(new Uri(BaseUri, "redirect-target").AbsoluteUri); return; }
                if (scenario == "slow") await Task.Delay(1200);
                const string valid = """{"AccessToken":"fixture-token","User":{"Id":"fixture-user-id"}}""";
                string response = scenario switch
                {
                    "business-error" => """{"AccessToken":"fixture-token","User":{"Id":"fixture-user-id"},"ErrorCode":"denied"}""",
                    "missing-user" => """{"AccessToken":"fixture-token"}""",
                    "duplicate-token" => """{"AccessToken":"one","AccessToken":"two","User":{"Id":"fixture-user-id"}}""",
                    "invalid-unicode" => """{"AccessToken":"\ud800","User":{"Id":"fixture-user-id"}}""",
                    "oversize" => valid + new string(' ', 32 * 1024),
                    _ => valid,
                };
                reply.ContentType = "application/json";
                await reply.OutputStream.WriteAsync(Encoding.UTF8.GetBytes(response));
                return;
            }

            if (path.EndsWith("/redirect-target"))
            {
                Interlocked.Increment(ref _redirects);
                reply.StatusCode = 400;
                return;
            }
            if (context.Request.HttpMethod == "GET" && path.StartsWith("/fixture/Users/", StringComparison.Ordinal) &&
                path.Contains("/Items/", StringComparison.Ordinal))
            {
                const string prefix = "/fixture/Users/viewer/Items/";
                if (!path.StartsWith(prefix, StringComparison.Ordinal) ||
                    context.Request.Headers["X-Emby-Token"] != "synthetic")
                {
                    reply.StatusCode = 401;
                    return;
                }
                string response = path[prefix.Length..] switch
                {
                    "movie" => JsonSerializer.Serialize(new { Id = "movie", UserData = new { PlaybackPositionTicks = Interlocked.Read(ref _positionTicks) } }),
                    "zero" => """{"Id":"zero","UserData":{"PlaybackPositionTicks":0}}""",
                    "wrong-id" => """{"Id":"another-item","UserData":{"PlaybackPositionTicks":42}}""",
                    "malformed" => """{"Id":"malformed","UserData":{"PlaybackPositionTicks":"NaN"}}""",
                    _ => "",
                };
                if (response.Length == 0) { reply.StatusCode = 404; return; }
                var payload = Encoding.UTF8.GetBytes(response);
                reply.ContentType = "application/json";
                reply.ContentLength64 = payload.Length;
                await reply.OutputStream.WriteAsync(payload);
                return;
            }

            if (context.Request.HttpMethod == "GET" && path == "/fixture/Videos/movie/stream.mp4")
            {
                if (context.Request.Headers["X-Emby-Token"] != "synthetic")
                {
                    reply.StatusCode = 401;
                    reply.ContentLength64 = 0;
                    return;
                }
                if (context.Request.QueryString["MediaSourceId"] != "second" ||
                    context.Request.QueryString["PlaySessionId"] != "visit" ||
                    context.Request.QueryString["Static"] != "true")
                {
                    reply.StatusCode = 404;
                    reply.ContentLength64 = 0;
                    return;
                }
                reply.ContentType = "video/mp4";
                reply.AddHeader("Accept-Ranges", "bytes");
                switch (context.Request.Headers["Range"])
                {
                    case null:
                        reply.ContentLength64 = _clip.Length;
                        await reply.OutputStream.WriteAsync(_clip);
                        return;
                    case "bytes=1024-1055":
                        reply.StatusCode = 206;
                        reply.AddHeader("Content-Range", $"bytes 1024-1055/{_clip.Length}");
                        reply.ContentLength64 = 32;
                        await reply.OutputStream.WriteAsync(_clip.AsMemory(1024, 32));
                        return;
                    default:
                        reply.StatusCode = 416;
                        reply.AddHeader("Content-Range", $"bytes */{_clip.Length}");
                        reply.ContentLength64 = 0;
                        return;
                }
            }
            if (context.Request.HttpMethod == "GET" && path == "/fixture/Users/viewer/Items")
            {
                var query = context.Request.QueryString;
                if (context.Request.Headers["X-Emby-Token"] != "synthetic")
                { reply.StatusCode = 401; return; }
                if (query["Limit"] != "100" || query["EnableTotalRecordCount"] != "true" ||
                    query["IncludeItemTypes"] != "Movie,Series")
                { reply.StatusCode = 400; return; }
                const string first = """{"TotalRecordCount":3,"Items":[{"Id":"m1","Name":"One","Type":"Movie"},{"Id":"s2","Name":"Two","Type":"Series"}]}""";
                const string last = """{"TotalRecordCount":3,"Items":[{"Id":"m3","Name":"Three","Type":"Movie"}]}""";
                var scenario = query["ParentId"];
                switch (query["StartIndex"])
                {
                    case "0":
                        json = scenario == "empty" ? """{"TotalRecordCount":0,"Items":[]}""" : first;
                        break;
                    case "2":
                        if (scenario == "auth") { reply.StatusCode = 401; return; }
                        if (scenario is "slow" or "cancel")
                        {
                            if (scenario == "cancel") CatalogPauseEntered.TrySetResult();
                            await Task.Delay(900);
                            reply.StatusCode = 503;
                            return;
                        }
                        json = scenario switch
                        {
                            "duplicate" => last.Replace("m3", "m1", StringComparison.Ordinal),
                            "changed" => last.Replace("Count\":3", "Count\":4", StringComparison.Ordinal),
                            "short" => """{"TotalRecordCount":3,"Items":[]}""",
                            "missing-total" => """{"Items":[]}""",
                            "missing-items" => """{"TotalRecordCount":3}""",
                            "overshoot" => first,
                            "server-error" => """{"ErrorCode":"BackendError"}""",
                            _ => last
                        };
                        break;
                    default: reply.StatusCode = 400; return;
                }
                var page = Encoding.UTF8.GetBytes(json);
                reply.ContentType = "application/json";
                reply.ContentLength64 = page.Length;
                await reply.OutputStream.WriteAsync(page);
                return;
            }
            if (context.Request.HttpMethod != "POST" || context.Request.Headers["X-Emby-Token"] != "synthetic")
            {
                reply.StatusCode = 401;
                return;
            }
            if (path.EndsWith("/Stopped"))
            {
                using var report = await JsonDocument.ParseAsync(context.Request.InputStream);
                var body = report.RootElement;
                if (body.GetProperty("ItemId").GetString() != "movie" ||
                    body.GetProperty("MediaSourceId").GetString() != "second" ||
                    body.GetProperty("PlaySessionId").GetString() != "visit")
                {
                    reply.StatusCode = 400;
                    return;
                }
                long ticks = body.GetProperty("PositionTicks").GetInt64();
                Interlocked.Exchange(ref _positionTicks, ticks);
                Stops.Enqueue(ticks);
                if (ticks == 4_560_000) await Task.Delay(900);
                reply.StatusCode = 204;
                return;
            }

            if (!path.EndsWith("/PlaybackInfo") || context.Request.QueryString["UserId"] != "viewer")
            {
                reply.StatusCode = 400;
                return;
            }
            using var requestBody = await JsonDocument.ParseAsync(context.Request.InputStream);
            if (!requestBody.RootElement.TryGetProperty("UserId", out var user) || user.GetString() != "viewer")
            {
                reply.StatusCode = 400;
                return;
            }
            switch (path.Split('/')[3])
            {
                case "auth":
                    reply.StatusCode = 401;
                    reply.AddHeader("WWW-Authenticate", "Bearer realm=fixture");
                    reply.ContentLength64 = 0;
                    return;
                case "redirect":
                    reply.StatusCode = 307;
                    reply.RedirectLocation = new Uri(BaseUri, "redirect-target").AbsoluteUri;
                    return;
                case "cancel-mid-header":
                    HeaderEntered.TrySetResult();
                    await Task.Delay(600);
                    break;
                case "cancel-mid-body":
                    reply.ContentType = "application/json";
                    reply.SendChunked = true;
                    await reply.OutputStream.WriteAsync(Encoding.UTF8.GetBytes("{"));
                    await reply.OutputStream.FlushAsync();
                    BodyEntered.TrySetResult();
                    await Task.Delay(600);
                    json = "\"MediaSources\":[]}";
                    break;
                case "slow": await Task.Delay(600); break;
                case "missing-list": json = "{}"; break;
                case "empty": json = """{"MediaSources":[]}"""; break;
                case "duplicate": json = """{"MediaSources":[{"Id":"dup"},{"Id":"dup"}]}"""; break;
                case "business-error": json = """{"ErrorCode":"NoCompatibleStream"}"""; break;
                case "oversized": json = new string(' ', 256 * 1024 + 1); break;
            }
            byte[] bytes = Encoding.UTF8.GetBytes(json);
            if (!reply.SendChunked) reply.ContentLength64 = bytes.Length;
            await reply.OutputStream.WriteAsync(bytes);
        }
        catch (HttpListenerException) { reply.Abort(); } // Fixture's intentional client cancellation.
        catch (ObjectDisposedException) { } // Shutdown before delay expires.
        finally
        {
            // Cancellation can surface when a chunked response is closed,
            // not just while its body is written (notably on Windows).
            try { reply.Close(); }
            catch (HttpListenerException) { }
            catch (ObjectDisposedException) { }
            catch (InvalidOperationException error) { throw new InvalidOperationException("Fixture response close: " + path, error); }
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _stopping, 1) != 0) return;
        try { Task.WhenAll(_active).WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult(); }
        finally
        {
            _http.Stop();
            _listen.GetAwaiter().GetResult();
            _http.Close();
        }
    }
}
