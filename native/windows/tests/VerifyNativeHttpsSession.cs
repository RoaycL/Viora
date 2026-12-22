#!/usr/bin/env dotnet
#:sdk Microsoft.NET.Sdk.Web
#:include ../NativeHttpsAddress.cs
#:property PublishAot=false
#:property DefineConstants=VIORA_NATIVE_HTTPS_SESSION_TEST
#:property RunWorkingDirectory=$(MSBuildStartupDirectory)
#:include ../NativeHttpsRoute.cs
#:include ../NativeHttpsSession.cs
#:include HttpsFixture.cs
using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Viora.WinUI;
using Reason = Viora.WinUI.NativeHttpsSession.Reason;

if (!OperatingSystem.IsLinux()) throw new InvalidOperationException("Use an isolated Linux OpenSSL process; never install roots.");
if (args is ["--prepare", var output])
{
    Directory.CreateDirectory(Path.Combine(output, "empty"));
    using var ca = Certificates.Create();
    File.WriteAllText(Path.Combine(output, "trust.pem"), ca.ExportCertificatePem());
    File.WriteAllBytes(Path.Combine(output, "issuer.pfx"), ca.Export(X509ContentType.Pkcs12));
    return;
}
if (args.Length != 2) throw new ArgumentException("Pass the owned test CA directory and Rust core.");
string directory = args[0], library = args[1];
if (Environment.GetEnvironmentVariable("SSL_CERT_FILE") != Path.Combine(directory, "trust.pem") ||
    Environment.GetEnvironmentVariable("SSL_CERT_DIR") != Path.Combine(directory, "empty"))
    throw new ArgumentException("Run the test with the disposable process's exact SSL_CERT_FILE and SSL_CERT_DIR.");
var rust = NativeLibrary.Load(Path.GetFullPath(library));
NativeLibrary.SetDllImportResolver(typeof(NativeHttpsSession).Assembly, (name, _, _) =>
    name == "viora_core" ? rust : IntPtr.Zero);
using var trusted = X509CertificateLoader.LoadPkcs12FromFile(Path.Combine(directory, "issuer.pfx"),
    null, X509KeyStorageFlags.EphemeralKeySet);
using var unknown = Certificates.Create();
using var good = Certificates.Create(trusted);
using var badHost = Certificates.Create(trusted, wrongHost: true);
using var badIssuer = Certificates.Create(unknown);
using var expired = Expired(trusted);
await using var server = new Fixture(good);
await using var target = new Fixture(good);
await using var wrongHost = new Fixture(badHost);
await using var wrongIssuer = new Fixture(badIssuer);
await using var wrongTime = new Fixture(expired);
await Task.WhenAll(server.Start(), target.Start(), wrongHost.Start(), wrongIssuer.Start(), wrongTime.Start());

const string username = "fixture user 示例";
char[] password = " fixture-password ".ToCharArray();
const string safeToken = "00000000-synthetic-only-token-aa";
const string nextToken = "00000000-synthetic-only-token-bb";
const string infoEmby = """{"Id":"scope-1","ProductName":"Emby Server"}""";
const string jellyfinServerId = "41111111111141118111111111111111";
const string jellyfinUserId = "42222222222242228222222222222222";
const string jellyfinViewId = "43333333333343338333333333333333";
const string jellyfinNestedParentId = "44444444444444448444444444444444";
const string jellyfinMovieId = "45555555555545558555555555555555";
const string jellyfinSeriesId = "46666666666646668666666666666666";
const string infoJellyfin = """{"Id":"41111111111141118111111111111111","ProductName":"Jellyfin Server"}""";
const string info = "/System/Info/Public";
const string authenticate = "/Users/AuthenticateByName";
string login(string user, string token, string id = "scope-1") =>
    JsonSerializer.Serialize(new { ServerId = id, AccessToken = token, User = new { Id = user, ServerId = id } });
string views(string user, string id = "scope-1", string view = "films") =>
    JsonSerializer.Serialize(new { ServerId = id, UserId = user, TotalRecordCount = 2,
        Items = new[] { new { Id = view, Name = "测试影片", CollectionType = "movies" },
            new { Id = "music", Name = "不支持的试验音乐库", CollectionType = "music" } } });

static string ItemsPath(NativeHttpsProvider provider, string prefix, string user, string view = "films")
{
    const string fields = "ProductionYear,PremiereDate,ProviderIds,Overview,Genres,CommunityRating," +
        "OfficialRating,DateCreated,ChildCount,OriginalTitle,CriticRating,";
    string userFields = provider == NativeHttpsProvider.Emby ? "UserData,UserDataPlayCount,UserDataLastPlayedDate" : "UserData";
    return prefix + "/Users/" + user + "/Items?ParentId=" + view + "&Recursive=true&IncludeItemTypes=Movie,Series" +
        "&StartIndex=0&Limit=100&EnableTotalRecordCount=true&SortBy=DateCreated,SortName&SortOrder=Descending" +
        "&Fields=" + fields + userFields + "&EnableImageTypes=Primary,Backdrop,Thumb,Logo&ImageTypeLimit=1";
}
const string firstPage = """{"ServerId":"scope-1","UserId":"user-a","ParentId":"films","TotalRecordCount":3,"StartIndex":0,"Items":[{"Id":"film-a","Name":"测试电影","Type":"Movie","ParentId":"films"},{"Id":"show-a","Name":"测试剧集","Type":"Series"}]}""";
const string emptyPage = """{"TotalRecordCount":0,"Items":[]}""";

var steps = new ConcurrentQueue<Func<HttpContext, Task>>();
var loginDevices = new ConcurrentDictionary<string, byte>(StringComparer.Ordinal);
var tokenDevices = new ConcurrentDictionary<(NativeHttpsProvider, string), string>();
server.SetFallback(ctx => steps.TryDequeue(out var reply) ? reply(ctx) : Unexpected(ctx));
Task Unexpected(HttpContext ctx) { server.Unexpected(ctx); return Task.CompletedTask; }

void Expect(NativeHttpsProvider provider, string path, string json, string? token = null, bool post = false,
    int status = 200, string? redirect = null, Func<Task>? hold = null)
{
    steps.Enqueue(async ctx =>
    {
        var request = ctx.Request;
        string header = provider == NativeHttpsProvider.Emby ? "X-Emby-Authorization" : "Authorization";
        string expectedIdentity = "^MediaBrowser Client=\"Viora\", Device=\"Windows Native\", DeviceId=\"(?<device>viora-win-preview-[a-f0-9]{32})\", Version=\"1\"";
        if (token is not null && provider == NativeHttpsProvider.Jellyfin) expectedIdentity += $", Token=\"{Regex.Escape(token)}\"";
        var identity = Regex.Match(request.Headers[header].ToString(), expectedIdentity + "$", RegexOptions.CultureInvariant);
        string device = identity.Groups["device"].Value;
        bool valid = ctx.Features.Get<IHttpRequestFeature>()?.RawTarget == path &&
            request.Host.Value == $"127.0.0.1:{server.Port}" && request.Method == (post ? "POST" : "GET") &&
            !request.Headers.ContainsKey("Cookie") && !request.Headers.ContainsKey("Proxy-Authorization") &&
            !request.Headers.ContainsKey(provider == NativeHttpsProvider.Emby ? "Authorization" : "X-Emby-Authorization") &&
            identity.Success &&
            (token is null || (tokenDevices.TryGetValue((provider, token), out string? issuedFor) && issuedFor == device)) &&
            (provider == NativeHttpsProvider.Emby && token is not null
                ? request.Headers["X-Emby-Token"] == token : !request.Headers.ContainsKey("X-Emby-Token"));
        if (post)
        {
            using var body = await JsonDocument.ParseAsync(request.Body);
            valid &= loginDevices.TryAdd(device, 0) && body.RootElement.GetProperty("Username").GetString() == username &&
                body.RootElement.GetProperty("Pw").GetString().AsSpan().SequenceEqual(password);
            if (valid && status == 200)
            {
                using var response = JsonDocument.Parse(json);
                if (response.RootElement.TryGetProperty("AccessToken", out var credential) &&
                    credential.GetString() is { } issued) tokenDevices[(provider, issued)] = device;
            }
        }
        else valid &= request.ContentLength is null or 0;
        if (!valid) { await Unexpected(ctx); return; }
        if (hold is not null) await hold();
        ctx.Response.StatusCode = status;
        ctx.Response.ContentType = "application/json; charset=utf-8";
        ctx.Response.Headers.SetCookie = "must-not-replay=1; Secure; Path=/";
        if (redirect is not null) ctx.Response.Headers.Location = redirect;
        await ctx.Response.WriteAsync(json);
    });
}

foreach (var endpoint in new[]
{
    $"https://localhost:{server.Port}/proxy", "https://example.invalid/proxy",
    server.Origin.Replace("https:", "http:"), $"https://user:pass@127.0.0.1:{server.Port}",
    server.Origin + "//redirect", server.Origin + "/%2f", server.Origin + "/a/%252F/evil",
    server.Origin + "/a/../b", server.Origin + "/path?x=1", server.Origin + "/path#fragment",
    server.Origin + "/a\\b", $"https://127.1:{server.Port}/proxy", $"https://K.local:{server.Port}",
})
    await Reject(() => { using var rejected = new NativeHttpsSession(NativeHttpsProvider.Emby, endpoint); return Task.CompletedTask; }, Reason.Endpoint);

foreach (var fixture in new[] { wrongHost, wrongIssuer, wrongTime })
{
    using var isolated = new NativeHttpsSession(NativeHttpsProvider.Emby, fixture.Origin + "/proxy");
    await Reject(() => isolated.DiscoverAsync(), Reason.Untrusted);
    fixture.Verify(); // no HTTP request passed the TLS verifier
}

foreach (var (provider, raw, prefix, product) in new[]
{
    (NativeHttpsProvider.Emby, "/library/", "/library/emby", infoEmby),
    (NativeHttpsProvider.Emby, "/movie/EMBY/", "/movie/EMBY", infoEmby),
    (NativeHttpsProvider.Jellyfin, "/library/", "/library", infoJellyfin),
})
{
    bool jellyfin = provider == NativeHttpsProvider.Jellyfin;
    string serverId = jellyfin ? jellyfinServerId : "scope-1";
    string userId = jellyfin ? jellyfinUserId : "user-a";
    string viewId = jellyfin ? jellyfinViewId : "films";
    string nestedParentId = jellyfin ? jellyfinNestedParentId : "films";
    string movieId = jellyfin ? jellyfinMovieId : "film-a";
    string seriesId = jellyfin ? jellyfinSeriesId : "show-a";
    string pageJson = jellyfin
        ? $$"""{"UserId":"{{userId}}","ServerId":"{{serverId}}","ParentId":"{{viewId}}","TotalRecordCount":3,"Items":[{"Id":"{{movieId}}","Name":"测试电影","Type":"Movie","ParentId":"{{nestedParentId}}"},{"Id":"{{seriesId}}","Name":"测试剧集","Type":"Series","ParentId":null}]}"""
        : firstPage;
    using var client = new NativeHttpsSession(provider, server.Origin + raw);
    using var other = new NativeHttpsSession(provider, target.Origin + raw);
    Check(client.EffectiveBase == server.Origin + prefix, "Wrong effective proxy base.");
    Expect(provider, prefix + info, product);
    var proof = await client.DiscoverAsync();
    await Reject(() => other.LoginAsync(proof, username, password), Reason.Stale);
    Expect(provider, prefix + authenticate, login(userId, safeToken, serverId), post: true);
    var account = await client.LoginAsync(proof, username, password);
    await Reject(() => client.LoginAsync(proof, username, password), Reason.Stale);
    await Reject(() => other.ViewsAsync(account), Reason.Stale);
    Expect(provider, prefix + $"/Users/{userId}/Views", views(userId, serverId, viewId), safeToken);
    var shelf = (await client.ViewsAsync(account)).Single();
    Check(client.Owns(account, shelf) && !other.Owns(account, shelf) &&
        !client.Owns(account, new(shelf.Id, shelf.Title)), "View ownership followed forged label/ID.");

    string itemsPath = ItemsPath(provider, prefix, userId, viewId);
    await Reject(() => client.FirstItemsAsync(account, new(shelf.Id, shelf.Title)), Reason.Stale);
    await Reject(() => client.FirstItemsAsync(account, new("arbitrary", shelf.Title)), Reason.Stale);
    await Reject(() => other.FirstItemsAsync(account, shelf), Reason.Stale);
    using (var cancelled = new CancellationTokenSource())
    {
        cancelled.Cancel();
        await Reject(() => client.FirstItemsAsync(account, shelf, cancelled.Token), Reason.Cancelled);
    }
    Expect(provider, itemsPath, pageJson, safeToken);
    var page = await client.FirstItemsAsync(account, shelf);
    Check(client.OwnsPage(account, page) && !other.OwnsPage(account, page) && page.Total == 3 && page.HasMore &&
        page.Entries is [{ Title: "测试电影", IsSeries: false }, { Title: "测试剧集", IsSeries: true }],
        "Catalog title, count, or first-page truncation was incorrect.");
    foreach (string malformed in new[]
    {
        """{"Items":[]}""",
        """{"TotalRecordCount":1,"Items":[]}""",
        """{"TotalRecordCount":0,"TotalRecordCount":0,"Items":[]}""",
        """{"TotalRecordCount":0,"StartIndex":1,"Items":[]}""",
        pageJson.Replace(userId, "user-b"),
        pageJson.Replace(serverId, "scope-2"),
        pageJson.Replace($"\"ParentId\":\"{viewId}\",\"Total", "\"ParentId\":\"foreign\",\"Total"),
        pageJson.Replace($"\"ParentId\":\"{nestedParentId}\"}}", "\"ParentId\":false}"),
        pageJson.Replace(seriesId, movieId),
        pageJson.Replace("测试剧集", safeToken),
        pageJson.Replace("Series", "Audio"),
        """{"TotalRecordCount":0,"Items":[],"Oversize":"$FILL$"}""".Replace("$FILL$", new string('x', 256 * 1024)),
    })
    {
        Expect(provider, itemsPath, malformed, safeToken);
        await Reject(() => client.FirstItemsAsync(account, shelf), Reason.InvalidResponse);
        Check(!client.OwnsPage(account, page), "Invalid new selection left a previous item page current.");
    }
    Expect(provider, itemsPath, emptyPage, safeToken);
    var empty = await client.FirstItemsAsync(account, shelf);
    Check(client.OwnsPage(account, empty) && !empty.HasMore && empty.Total == 0 && empty.Entries.Count == 0,
        "Explicit empty page was confused with error.");
    Expect(provider, itemsPath, "{}", safeToken, status: 302, redirect: target.Origin + itemsPath);
    await Reject(() => client.FirstItemsAsync(account, shelf), Reason.Redirect);
    Check(!client.OwnsPage(account, empty), "Redirect republished a previous item page.");
    Expect(provider, prefix + $"/Users/{userId}/Views", views("user-b", serverId, viewId), safeToken);
    await Reject(() => client.ViewsAsync(account), Reason.InvalidResponse);
    Check(!client.Owns(account, shelf), "Invalid replacement republished an old view.");
    client.ForgetSession();
    await Reject(() => client.ViewsAsync(account), Reason.Stale);
}

const NativeHttpsProvider emby = NativeHttpsProvider.Emby;
const string routes = "/proxy/emby";
using (var client = new NativeHttpsSession(emby, server.Origin + "/proxy"))
{
    Expect(emby, routes + info, infoJellyfin);
    await Reject(() => client.DiscoverAsync(), Reason.WrongProvider);
    Expect(emby, routes + info, infoEmby);
    var proof = await client.DiscoverAsync();
    Expect(emby, routes + authenticate, "{}", post: true, status: 307,
        redirect: target.Origin + routes + authenticate);
    await Reject(() => client.LoginAsync(proof, username, password), Reason.Redirect);
    Expect(emby, routes + info, infoEmby);
    proof = await client.DiscoverAsync();
    Expect(emby, routes + authenticate, login("user-a", safeToken, "other-server"), post: true);
    await Reject(() => client.LoginAsync(proof, username, password), Reason.InvalidResponse);
    Expect(emby, routes + info, infoEmby);
    proof = await client.DiscoverAsync();
    Expect(emby, routes + authenticate, """{"User":{"Id":"user-a"},"AccessToken":"synthetic-nonempty"}""", post: true);
    await Reject(() => client.LoginAsync(proof, username, password), Reason.InvalidResponse);

    async Task<NativeHttpsSession.Account> SignIn(string user, string token)
    {
        Expect(emby, routes + info, infoEmby);
        var discovery = await client.DiscoverAsync();
        Expect(emby, routes + authenticate, login(user, token), post: true);
        return await client.LoginAsync(discovery, username, password);
    }
    var prior = await SignIn("user-a", safeToken);
    var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    Expect(emby, routes + "/Users/user-a/Views", "{}", safeToken, status: 401,
        hold: () => { entered.SetResult(); return release.Task; });
    var late = client.ViewsAsync(prior);
    try
    {
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var b = await SignIn("user-b", nextToken);
        var fresh = await SignIn("user-a", nextToken);
        release.SetResult();
        await Reject(() => late, Reason.Stale);
        await Reject(() => client.ViewsAsync(prior), Reason.Stale);
        await Reject(() => client.ViewsAsync(b), Reason.Stale);
        Expect(emby, routes + "/Users/user-a/Views", views("user-a"), nextToken);
        var shelf = (await client.ViewsAsync(fresh)).Single();
        string itemsPath = ItemsPath(emby, routes, "user-a");
        var itemEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var itemRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Expect(emby, itemsPath, "{}", nextToken, status: 401,
            hold: () => { itemEntered.SetResult(); return itemRelease.Task; });
        var retiredItems = client.FirstItemsAsync(fresh, shelf);
        try
        {
            await itemEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Expect(emby, routes + "/Users/user-a/Views", views("user-a"), nextToken);
            var newShelf = (await client.ViewsAsync(fresh)).Single();
            itemRelease.SetResult();
            await Reject(() => retiredItems, Reason.Stale);
            await Reject(() => client.FirstItemsAsync(fresh, shelf), Reason.Stale);
            Expect(emby, itemsPath, firstPage, nextToken);
            Check(client.OwnsPage(fresh, await client.FirstItemsAsync(fresh, newShelf)),
                "Late retired item 401 stopped the replacement view.");
        }
        finally { itemRelease.TrySetResult(); }

        // Complete real TLS and classify the provider denial, then cancel at the
        // exact decision boundary (no timing-dependent CancelAfter/Task.Delay).
        const string viewsPath = routes + "/Users/user-a/Views";
        Expect(emby, viewsPath, views("user-a"), nextToken);
        var liveShelf = (await client.ViewsAsync(fresh)).Single();
        foreach (var (status, itemQuery) in new[] { (401, false), (403, true) })
        {
            using var cancelledRead = new CancellationTokenSource();
            int reached = 0;
            client.BeforeFixtureUnauthorizedDecision = () =>
            {
                ++reached;
                cancelledRead.Cancel();
            };
            Expect(emby, itemQuery ? itemsPath : viewsPath, "{}", nextToken, status: status);
            try
            {
                if (itemQuery)
                    await Reject(() => client.FirstItemsAsync(fresh, liveShelf, cancelledRead.Token), Reason.Cancelled);
                else
                    await Reject(() => client.ViewsAsync(fresh, cancelledRead.Token), Reason.Cancelled);
            }
            finally { client.BeforeFixtureUnauthorizedDecision = null; }
            Check(reached == 1, "TLS denial never reached the cancellation decision.");
            if (itemQuery)
                Check(client.Owns(fresh, liveShelf), "A cancelled item denial cleared the live view.");
            Expect(emby, viewsPath, views("user-a"), nextToken);
            liveShelf = (await client.ViewsAsync(fresh)).Single();
        }

        Expect(emby, viewsPath, "{}", nextToken, status: 401);
        await Reject(() => client.ViewsAsync(fresh), Reason.Unauthorized);
        await Reject(() => client.ViewsAsync(fresh), Reason.Stale);

        var forbidden = await SignIn("user-a", safeToken);
        Expect(emby, viewsPath, views("user-a"), safeToken);
        var forbiddenShelf = (await client.ViewsAsync(forbidden)).Single();
        Expect(emby, itemsPath, "{}", safeToken, status: 403);
        await Reject(() => client.FirstItemsAsync(forbidden, forbiddenShelf), Reason.Unauthorized);
        Check(!client.Owns(forbidden, forbiddenShelf), "A current uncancelled 403 failed to revoke its account.");
        await Reject(() => client.ViewsAsync(forbidden), Reason.Stale);
    }
    finally { release.TrySetResult(); }
}
Array.Clear(password);
Check(steps.IsEmpty, "Expected synthetic requests were skipped.");
server.Verify();
target.Verify(); // Redirect target received zero requests, authenticated or otherwise.
Console.WriteLine("viora_native_provider_cancelled_denial=passed");
Console.WriteLine("viora_native_provider_first_page_loopback=passed default Linux trust, no redirects, scoped Views and first Items, bounded errors and stale 401 teardown");

static X509Certificate2 Expired(X509Certificate2 issuer)
{
    using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    var request = new CertificateRequest("CN=expired loopback fixture", key, HashAlgorithmName.SHA256);
    var san = new SubjectAlternativeNameBuilder();
    san.AddIpAddress(System.Net.IPAddress.Loopback);
    request.CertificateExtensions.Add(san.Build());
    request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new Oid("1.3.6.1.5.5.7.3.1") }, false));
    var now = DateTimeOffset.UtcNow;
    using var signed = request.Create(issuer, now.AddHours(-12), now.AddHours(-1), RandomNumberGenerator.GetBytes(16));
    return signed.CopyWithPrivateKey(key);
}
static void Check(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
}
static async Task Reject(Func<Task> work, Reason reason)
{
    try { await work(); }
    catch (NativeHttpsSession.Failure failure) when (failure.Code == reason && failure.InnerException is null) { return; }
    throw new InvalidOperationException($"Expected typed rejection {reason}.");
}
