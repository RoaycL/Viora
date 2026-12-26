using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;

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
    private X509Certificate2 _leaf;
    private readonly ConcurrentQueue<Func<HttpContext, Task>> _steps = new();
    private int _unexpected;
    private int _noDispatch;
    private Func<HttpContext, Task>? _fallback;

    internal void SetFallback(Func<HttpContext, Task>? fallback) => Volatile.Write(ref _fallback, fallback);
    internal void Unexpected(HttpContext ctx)
    {
        Interlocked.Increment(ref _unexpected);
        ctx.Response.StatusCode = 400;
    }
    internal string Origin => _app.Urls.Single();
    internal int Port => new Uri(Origin).Port;

    internal void SetCertificate(X509Certificate2 leaf) => Volatile.Write(ref _leaf, leaf);

    internal Fixture(X509Certificate2 leaf)
    {
        _leaf = leaf;
        var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions());
        builder.WebHost.UseKestrel(k =>
        {
            // The known-header fast path may give the selector an empty name.
            // Preserve the synthetic obs-text byte instead of emitting '?'.
            k.ResponseHeaderEncodingSelector = static _ => Encoding.Latin1;
            k.Listen(IPAddress.Loopback, 0, c => c.UseHttps(tls =>
                tls.ServerCertificateSelector = (_, _) => Volatile.Read(ref _leaf)));
        });
        _app = builder.Build();
        _app.Run(async ctx =>
        {
            if (!_steps.TryDequeue(out var step))
            {
                var fallback = Volatile.Read(ref _fallback);
                if (fallback is null)
                {
                    Interlocked.Increment(ref _noDispatch);
                    Unexpected(ctx);
                }
                else await fallback(ctx);
                return;
            }
            await step(ctx);
        });
    }

    internal Task Start() => _app.StartAsync();

    internal void Expect(int provider, string path, string body, string? token = null, int status = 200,
        string? location = null, bool chunked = false, byte[]? raw = null, Func<HttpContext, Task>? hold = null,
        string? postBody = null, Func<HttpContext, Task>? beforeReply = null,
        string contentType = "application/json; charset=utf-8")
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
                Unexpected(ctx);
                return;
            }
            if (beforeReply is not null) await beforeReply(ctx);
            ctx.Response.StatusCode = status;
            ctx.Response.ContentType = contentType;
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
        int pending = _steps.Count, rejected = Volatile.Read(ref _unexpected), noDispatch = Volatile.Read(ref _noDispatch);
        if (pending != 0 || rejected != 0)
            throw new InvalidOperationException($"Incorrect HTTPS fixture exchange: pending={pending}, rejected={rejected}, withoutHandler={noDispatch}.");
    }

    public async ValueTask DisposeAsync()
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        await _app.StopAsync(stop.Token);
        await _app.DisposeAsync();
    }
}
