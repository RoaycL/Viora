#!/usr/bin/env dotnet
#:include ../NativePublicProbe.cs
#:include ../ProviderDraftStore.cs
#:include ../ProviderDraftStore.PrimaryLine.cs
#:include ../DraftAddress.cs
#:include OwnedPublicInfoWire.cs
#:property PublishAot=false
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Viora.WinUI;
using O = Viora.WinUI.NativePublicProbe.Outcome;

if(args.Length != 1) throw new ArgumentException("Supply the exact Rust library.");
string core = Path.GetFullPath(args[0]);
NativeLibrary.SetDllImportResolver(typeof(NativePublicProbe).Assembly,(name,_,_) => name=="viora_core" ? NativeLibrary.Load(core) : IntPtr.Zero);
var root = Directory.CreateTempSubdirectory("viora-public-info-");
try
{
    using var wire = new OwnedPublicInfoWire();
    var store = new ProviderDraftStore(Path.Combine(root.FullName,"drafts.bin"));
    var emby = store.Save(null, DraftProvider.Emby, "Owned Emby");
    var jelly = store.Save(null, DraftProvider.Jellyfin, "Owned Jellyfin");
    var local = $"http://127.0.0.1:{wire.Port}";
    store.SaveLine(emby,null,new("主线路",local+"/demo"));
    store.SaveLine(jelly,null,new("主线路",$"http://localhost:{wire.Port}/jelly"));
    var embyLine=store.ReadLine(emby)!;var jellyLine=store.ReadLine(jelly)!;
    // A metadata read that throws InvalidOperationException must stay local to the parser.
    // Invalidate a borrowed JsonElement without constructing a hostile service response.
    var view = System.Text.Json.JsonDocument.Parse("{}");
    var borrowed = view.RootElement; view.Dispose();
    Check(NativePublicProbe.ReadIdentity(emby.Provider, borrowed)==O.Unrecognized,"unreadable metadata");
    int expected=0;
    foreach(var (mode, result) in new[]{("ok",O.Identified),("denied",O.AnonymousDenied),("forbidden",O.AnonymousDenied),
        ("redirect",O.Redirect),("bad",O.Unrecognized),("invalid-name",O.Unrecognized),("escaped-name",O.Identified),("foreign",O.WrongProvider),("duplicate",O.Unrecognized),
        ("oversized",O.Unrecognized),("unavailable",O.Unavailable),("slow",O.Timeout)})
    {
        wire.Mode=mode;
        Check(await NativePublicProbe.CheckAsync(emby.Provider,embyLine,default)==result,mode);
        Check(wire.Requests==++expected && wire.Unexpected==0 && wire.Redirects==0,mode+" sole anonymous path");
    }
    wire.Mode="ok";
    Check(await NativePublicProbe.CheckAsync(jelly.Provider,jellyLine,default)==O.Identified,"Jellyfin without Emby suffix, localhost direct");
    expected++;
    using(var cancel = new CancellationTokenSource())
    {
        wire.Mode="slow";
        var checking=NativePublicProbe.CheckAsync(emby.Provider,embyLine,cancel.Token);
        for(int i=0;i<100 && wire.Requests==expected;i++)await Task.Delay(10);
        Check(wire.Requests==++expected,"owned request actually pending");
        cancel.Cancel();
        Check(await checking==O.Cancelled,"explicit cancellation distinct from deadline");
        Check(await NativePublicProbe.CheckAsync(emby.Provider,embyLine,cancel.Token)==O.Cancelled,"pre-cancel no I/O");
    }
    Check(await NativePublicProbe.CheckAsync(DraftProvider.Plex,embyLine,default)==O.BadRoute,"unsupported provider rejected");
    Check(await NativePublicProbe.CheckAsync(emby.Provider,new("主线路","http://example.invalid/demo"),default)==O.BadRoute,"public cleartext rejected before network");
    Check(wire.Requests==expected && wire.Unexpected==0 && wire.Redirects==0,"GET only; no credentials, cookie, telemetry or redirect follow");
    using(var unused=new TcpListener(IPAddress.Loopback,0))
    {
        unused.Start();int port=((IPEndPoint)unused.LocalEndpoint).Port;unused.Stop();
        Check(await NativePublicProbe.CheckAsync(emby.Provider,new("主线路",$"http://127.0.0.1:{port}"),default)==O.Unavailable,"owned closed listener");
    }
    // No trusted-store modification or validation override. A self-signed server
    // with a matching SAN must still fail ordinary system TLS verification.
    using var key=ECDsa.Create();
    var request=new CertificateRequest("CN=Viora owned test",key,HashAlgorithmName.SHA256);
    var san=new SubjectAlternativeNameBuilder();san.AddIpAddress(IPAddress.Loopback);request.CertificateExtensions.Add(san.Build());
    using var certificate=request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5),DateTimeOffset.UtcNow.AddHours(1));
    using var server=new TcpListener(IPAddress.Loopback,0);server.Start();
    int tlsPort=((IPEndPoint)server.LocalEndpoint).Port;
    using var bound=new CancellationTokenSource(TimeSpan.FromSeconds(10));
    var serve=Task.Run(async () => {
        using var socket=await server.AcceptTcpClientAsync(bound.Token);
        using var ssl=new SslStream(socket.GetStream(),false);
        try {
            await ssl.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate=certificate },bound.Token);
            byte[] b=new byte[1];
            Check(await ssl.ReadAsync(b,bound.Token)==0,"untrusted TLS must not send HTTP");
        } catch(IOException){}catch(AuthenticationException){}
    });
    Check(await NativePublicProbe.CheckAsync(emby.Provider,new("主线路",$"https://127.0.0.1:{tlsPort}"),bound.Token)==O.TlsFailed,"untrusted owned TLS rejected");
    await serve;
    Console.WriteLine("ANONYMOUS_WIRE_PASS: saved Emby+Jellyfin, exact scoped GET, no credentials/cookies, no redirects, status/JSON/limits, cancellation/deadline, untrusted TLS and closed loopback");
}
finally { root.Delete(true); }
static void Check(bool ok,string label) { if(!ok)throw new InvalidOperationException(label); }
