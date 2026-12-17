#!/usr/bin/env dotnet
#:sdk Microsoft.NET.Sdk.Web
#:property PublishAot=false
#:property RunWorkingDirectory=$(MSBuildStartupDirectory)
#:include ../ProviderDiscovery.cs
#:include ../ProviderPlaybackInfo.cs
#:include ../SeekPosition.cs
#:include ../HttpsProvider.cs
#:include ../HttpsProvider.PlaybackInfo.cs
#:include ../HttpsProvider.Range.cs
#:include HttpsRangeCases.cs
#:include HttpsPlaybackCases.cs
using System.Collections.Concurrent;
using System.Net;
using Microsoft.AspNetCore.Http.Features;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Client = Viora.WinUI.ProviderDiscovery.HttpsProvider;
using Reason = Viora.WinUI.ProviderDiscovery.HttpsProvider.Reason;

if (args.Length is not (1 or 2) || Path.GetFileName(args[0]) != (OperatingSystem.IsWindows() ? "viora_core.dll" : "libviora_core.so"))
    throw new ArgumentException("Pass the platform Rust library path and optionally the frozen synthetic Range fixture.");
var native = NativeLibrary.Load(Path.GetFullPath(args[0]));
NativeLibrary.SetDllImportResolver(typeof(Client).Assembly, (name, _, _) =>
    name == "viora_core" ? native : IntPtr.Zero);

using var issuer = Certificates.Create();
using var root = X509CertificateLoader.LoadCertificate(issuer.RawData);
using var leaf = Certificates.Create(issuer);
using var badLeaf = Certificates.Create(issuer, wrongHost: true);
using var unknown = Certificates.Create();
await using var server = new Fixture(leaf);
await using var alternate = new Fixture(leaf);
await using var wrongHost = new Fixture(badLeaf);
await Task.WhenAll(server.Start(), alternate.Start(), wrongHost.Start());
const string publicPath = "/System/Info/Public";
const string loginPath = "/Users/AuthenticateByName";
const string viewsPath = "/Users/a%20b/Views";
const string serverId = "synthetic-server";
const string emby = """{"ProductName":"Emby Server","Id":"synthetic-server"}""";
const string jellyfin = """{"ProductName":"Jellyfin Server","Id":"synthetic-server"}""";
const string views = """{"UserId":"a b","Items":[{"Id":"one","Name":"影片"}],"TotalRecordCount":1}""";
string token = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
string login = JsonSerializer.Serialize(new { AccessToken = token, User = new { Id = "a b" }, ServerId = serverId });

static void Check(bool ok)
{
    if (!ok) throw new InvalidOperationException("Synthetic HTTPS contract failed.");
}

async Task Reject(Func<Task> call, Reason reason)
{
    try { await call(); }
    catch (Client.Failure ex) when (ex.Code == reason)
    {
        Check(ex.InnerException is null && !ex.ToString().Contains(token) && !ex.ToString().Contains("fixture-password"));
        return;
    }
    throw new InvalidOperationException($"Expected rejection: {reason}");
}

// Canonical authority only. No DNS, normalization of traversal, encoded separators or credential URL.
foreach (string endpoint in new[]
{
    server.Origin.Replace("https:", "http:"), server.Origin.Replace("127.0.0.1", "localhost"),
    server.Origin.Replace("127.0.0.1", "user@127.0.0.1"), alternate.Origin, server.Origin + "?x",
    server.Origin + "/entry/../lib", server.Origin + "/entry/%2e%2e/lib", server.Origin + "/%2f",
    server.Origin + "/%5C", server.Origin + "/%252f", server.Origin + "//other", server.Origin + "/entry#f",
})
{
    await Reject(() =>
    {
        using var invalid = new Client(endpoint, 1, server.Port, root);
        return Task.CompletedTask;
    }, Reason.InvalidEndpoint);
}
using (var untrusted = new Client(server.Origin, 1, server.Port, unknown))
    await Reject(() => untrusted.DiscoverAsync(), Reason.Untrusted);
using (var wrong = new Client(wrongHost.Origin, 1, wrongHost.Port, root))
    await Reject(() => wrong.DiscoverAsync(), Reason.Untrusted);
wrongHost.Verify();
server.Verify();

foreach (var (provider, path, prefix) in new[]
{
    (1, "/proxy/%E8%A7%86%E9%A2%91/", "/proxy/%E8%A7%86%E9%A2%91/emby"),
    (1, "/proxy/EmBy/", "/proxy/EmBy"), (2, "", ""), (2, "/proxy/my%20tv/", "/proxy/my%20tv"),
})
{
    using var client = new Client(server.Origin + path, provider, server.Port, root);
    using var other = new Client(alternate.Origin + path, provider, alternate.Port, root);
    server.Expect(provider, prefix + publicPath, provider == 1 ? emby : jellyfin);
    var probe = await client.DiscoverAsync();
    Check(probe.ServerId == serverId);
    await Reject(() => other.LoginAsync(probe), Reason.Stale);
    server.Expect(provider, prefix + loginPath, provider == 1 ? login : login.Replace(",\"ServerId\":\"synthetic-server\"", ""));
    var account = await client.LoginAsync(probe);
    Check(account.ServerId == serverId && account.UserId == "a b" && !account.ToString()!.Contains(token));
    await Reject(() => client.LoginAsync(probe), Reason.Stale);
    await Reject(() => other.ViewsAsync(account), Reason.Stale);
    server.Expect(provider, prefix + viewsPath, views, token, chunked: true);
    Check(await client.ViewsAsync(account) is [("one", "影片")]);
    server.Expect(provider, prefix + publicPath, provider == 1 ? jellyfin : emby);
    await Reject(() => client.DiscoverAsync(), Reason.WrongProvider);
    await Reject(() => client.ViewsAsync(account), Reason.Stale);
    server.Verify();
    alternate.Verify();
}

using var api = new Client(server.Origin, 2, server.Port, root);
string redirect = alternate.Origin + "/must-not-follow";
server.Expect(2, publicPath, jellyfin);
var earlier = await api.DiscoverAsync();
server.Expect(2, publicPath, jellyfin, status: 307, location: redirect);
await Reject(() => api.DiscoverAsync(), Reason.Redirect);
await Reject(() => api.LoginAsync(earlier), Reason.Stale);
server.Expect(2, publicPath, jellyfin.Replace("}", ",\"Id\":\"other\"}"));
await Reject(() => api.DiscoverAsync(), Reason.InvalidResponse);
server.Expect(2, publicPath, "", raw: [.. Encoding.UTF8.GetBytes(jellyfin[..^1] + ",\"unused\":\""), 0xff, 34, 125]);
await Reject(() => api.DiscoverAsync(), Reason.InvalidResponse);
foreach (bool chunked in new[] { true, false })
{
    server.Expect(2, publicPath, jellyfin.PadRight(32769), chunked: chunked);
    await Reject(() => api.DiscoverAsync(), Reason.InvalidResponse);
}
server.Expect(2, publicPath, jellyfin, status: 503);
await Reject(() => api.DiscoverAsync(), Reason.Unavailable);
server.Verify();

foreach (var (body, status, reason) in new[]
{
    (login, 307, Reason.Redirect), (login, 401, Reason.Unauthorized),
    (login.Replace(serverId, "other"), 200, Reason.InvalidResponse),
    (login.Replace("a b", ".."), 200, Reason.InvalidResponse),
    (login.Replace("a b", token), 200, Reason.InvalidResponse),
    (login.Replace("a b", "a b\",\"Name\":\"other"), 200, Reason.InvalidResponse),
    (login.Replace("a b", "a b\",\"Id\":\"other"), 200, Reason.InvalidResponse),
    (login.Replace(token, token + "\",\"AccessToken\":\"other"), 200, Reason.InvalidResponse),
    (login.Replace(token, "x\\r\\n"), 200, Reason.InvalidResponse),
    (login.Replace(token, "\\ud800"), 200, Reason.InvalidResponse),
    (login[..^1] + ""","SessionInfo":{"UserId":"other"}}""", 200, Reason.InvalidResponse),
    (login[..^1] + ""","ErrorCode":"failure"}""", 200, Reason.InvalidResponse),
    (login.PadRight(32769), 200, Reason.InvalidResponse),
})
{
    server.Expect(2, publicPath, jellyfin);
    var probe = await api.DiscoverAsync();
    server.Expect(2, loginPath, body, status: status, location: status == 307 ? redirect : null);
    await Reject(() => api.LoginAsync(probe), reason);
    await Reject(() => api.LoginAsync(probe), Reason.Stale);
    server.Verify();
}

// Exactly one POST for competing callers. An older response must not publish over replacement discovery.
server.Expect(2, publicPath, jellyfin);
var old = await api.DiscoverAsync();
var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
server.Expect(2, loginPath, login, hold: ctx =>
{
    started.SetResult();
    return resume.Task.WaitAsync(ctx.RequestAborted);
});
Task<Client.Account> pending = api.LoginAsync(old);
await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
await Reject(() => api.LoginAsync(old), Reason.Stale);
server.Expect(2, publicPath, jellyfin);
var fresh = await api.DiscoverAsync();
resume.SetResult();
await Reject(() => pending, Reason.Stale);
server.Expect(2, loginPath, login);
var signedIn = await api.LoginAsync(fresh);
server.Expect(2, viewsPath, views, token, 307, redirect);
await Reject(() => api.ViewsAsync(signedIn), Reason.Redirect);
server.Expect(2, viewsPath, views.Replace("a b", "other"), token);
await Reject(() => api.ViewsAsync(signedIn), Reason.InvalidResponse);
server.Expect(2, viewsPath, views.Replace("影片", "影片\",\"ServerId\":\"other"), token);
await Reject(() => api.ViewsAsync(signedIn), Reason.InvalidResponse);
server.Expect(2, viewsPath, views.Replace("影片", "影片\",\"UserData\":{\"UserId\":\"other\"},\"Type\":\"T"), token);
await Reject(() => api.ViewsAsync(signedIn), Reason.InvalidResponse);
server.Expect(2, viewsPath, views, token);
Check(await api.ViewsAsync(signedIn) is [("one", "影片")]);
server.Expect(2, viewsPath, views, token, status: 401);
await Reject(() => api.ViewsAsync(signedIn), Reason.Unauthorized);
await Reject(() => api.ViewsAsync(signedIn), Reason.Stale);

// A canceled attempt is also consumed, and cancellation is not misreported as a timeout.
server.Expect(2, publicPath, jellyfin);
var canceled = await api.DiscoverAsync();
using (var cancellation = new CancellationTokenSource())
{
    cancellation.Cancel();
    try { await api.LoginAsync(canceled, cancellation.Token); Check(false); }
    catch (OperationCanceledException ex) when (ex.CancellationToken == cancellation.Token) { }
    await Reject(() => api.LoginAsync(canceled), Reason.Stale);
}

// A body stall after headers must respect the same deadline as the request, even on login.
server.Expect(2, publicPath, jellyfin);
var timeoutProbe = await api.DiscoverAsync();
server.Expect(2, loginPath, login, hold: ctx => Task.Delay(Timeout.Infinite, ctx.RequestAborted));
await Reject(() => api.LoginAsync(timeoutProbe), Reason.TimedOut);
await Reject(() => api.LoginAsync(timeoutProbe), Reason.Stale);
api.Dispose();
await Reject(() => api.DiscoverAsync(), Reason.Stale);
server.Verify();
alternate.Verify();
Console.WriteLine("viora_https_login=passed");
await HttpsPlaybackCases.Run(server, alternate, root, login, token);
if (args.Length == 2) await HttpsRangeCases.Run(server, alternate, root, login, token, args[1]);

static class Certificates
{
    // Nothing is installed or trusted globally. Windows Schannel needs a temporary
    // user key container for the server leaf (not PersistKeySet); disposal removes it.
    internal static X509Certificate2 Create(X509Certificate2? issuer = null, bool wrongHost = false)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var csr = new CertificateRequest($"CN=Viora-{Guid.NewGuid():N}", key, HashAlgorithmName.SHA256);
        csr.CertificateExtensions.Add(new X509BasicConstraintsExtension(issuer is null, false, 0, true));
        csr.CertificateExtensions.Add(new X509KeyUsageExtension(issuer is null
            ? X509KeyUsageFlags.KeyCertSign : X509KeyUsageFlags.DigitalSignature, true));
        var now = DateTimeOffset.UtcNow;
        if (issuer is null) return csr.CreateSelfSigned(now.AddDays(-1), now.AddDays(1));
        var san = new SubjectAlternativeNameBuilder();
        san.AddIpAddress(wrongHost ? IPAddress.Parse("127.0.0.2") : IPAddress.Loopback);
        csr.CertificateExtensions.Add(san.Build());
        csr.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
            new OidCollection { new Oid("1.3.6.1.5.5.7.3.1") }, false));
        using var cert = csr.Create(issuer, now.AddMinutes(-5), now.AddHours(1), RandomNumberGenerator.GetBytes(16));
        using var leaf = cert.CopyWithPrivateKey(key);
        return X509CertificateLoader.LoadPkcs12(leaf.Export(X509ContentType.Pkcs12), null,
            OperatingSystem.IsWindows() ? X509KeyStorageFlags.UserKeySet : X509KeyStorageFlags.EphemeralKeySet);
    }
}

sealed partial class Fixture : IAsyncDisposable
{
    private readonly WebApplication _app;
    private readonly ConcurrentQueue<Func<HttpContext, Task>> _steps = new();
    private int _unexpected;
    internal string Origin => _app.Urls.Single();
    internal int Port => new Uri(Origin).Port;

    internal Fixture(X509Certificate2 leaf)
    {
        var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions());
        builder.WebHost.UseKestrel(k => k.Listen(IPAddress.Loopback, 0, c => c.UseHttps(leaf)));
        _app = builder.Build();
        _app.Run(async ctx =>
        {
            if (!_steps.TryDequeue(out var step))
            {
                Interlocked.Increment(ref _unexpected);
                ctx.Response.StatusCode = 400;
                return;
            }
            await step(ctx);
        });
    }

    internal Task Start() => _app.StartAsync();

    internal void Expect(int provider, string path, string body, string? token = null, int status = 200,
        string? location = null, bool chunked = false, byte[]? raw = null, Func<HttpContext, Task>? hold = null,
        string? postBody = null)
    {
        _steps.Enqueue(async ctx =>
        {
            var r = ctx.Request;
            if (path.EndsWith("/AuthenticateByName", StringComparison.Ordinal))
                postBody = """{"Username":"fixture-user","Pw":"fixture-password"}""";
            bool post = postBody is not null;
            string identity = "MediaBrowser Client=\"Viora\", Device=\"Native Fixture\", DeviceId=\"viora-loopback\", Version=\"1\"";
            if (provider == 2 && token is not null) identity += $", Token=\"{token}\"";
            if (ctx.Features.Get<IHttpRequestFeature>()?.RawTarget != path || r.Host.Value != $"127.0.0.1:{Port}" ||
                r.Method != (post ? "POST" : "GET") || r.Headers.ContainsKey("Cookie") ||
                r.Headers[provider == 1 ? "X-Emby-Authorization" : "Authorization"] != identity ||
                r.Headers.ContainsKey(provider == 1 ? "Authorization" : "X-Emby-Authorization") ||
                (provider == 1 && token is not null ? r.Headers["X-Emby-Token"] != token : r.Headers.ContainsKey("X-Emby-Token")) ||
                (post ? await new StreamReader(r.Body).ReadToEndAsync() != postBody
                      : r.ContentLength is > 0))
            {
                Interlocked.Increment(ref _unexpected);
                ctx.Response.StatusCode = 400;
                return;
            }
            ctx.Response.StatusCode = status;
            ctx.Response.ContentType = "application/json; charset=utf-8";
            ctx.Response.Headers.SetCookie = "must-not-replay=1; Secure; Path=/";
            if (location is not null) ctx.Response.Headers.Location = location;
            var bytes = raw ?? Encoding.UTF8.GetBytes(body);
            if (!chunked) ctx.Response.ContentLength = bytes.Length;
            if (hold is not null)
            {
                await ctx.Response.StartAsync();
                await hold(ctx);
            }
            await ctx.Response.Body.WriteAsync(bytes);
        });
    }

    internal void Verify()
    {
        if (!_steps.IsEmpty || Volatile.Read(ref _unexpected) != 0)
            throw new InvalidOperationException("Incorrect HTTPS route, headers, body or dispatch count.");
    }

    public async ValueTask DisposeAsync()
    {
        await _app.StopAsync(TimeSpan.FromSeconds(2));
        await _app.DisposeAsync();
    }
}
