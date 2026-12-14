#!/usr/bin/env dotnet
#:include EmbyPlaybackFixtureClient.cs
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
        using var reply = context.Response;
        // Keep protocol cases independent: a deliberately unread oversized
        // response must not influence which connection serves the next case.
        reply.KeepAlive = false;
        string path = context.Request.Url!.AbsolutePath;
        string json = Valid;
        try
        {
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
        catch (HttpListenerException) { } // Fixture's intentional client cancellation.
        catch (ObjectDisposedException) { } // Shutdown before delay expires.
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _stopping, 1) != 0) return;
        _http.Stop();
        _listen.GetAwaiter().GetResult();
        Task.WhenAll(_active).GetAwaiter().GetResult();
        _http.Close();
    }
}
