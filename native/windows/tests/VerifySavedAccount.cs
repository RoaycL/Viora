#!/usr/bin/env dotnet
#:sdk Microsoft.NET.Sdk.Web
#:property PublishAot=false
#:property RunWorkingDirectory=$(MSBuildStartupDirectory)
#:include ../NativeSavedAccount.cs
#:include ../ProviderDraftStore.cs
#:include ../ProviderDraftStore.PrimaryLine.cs
#:include ../DraftAddress.cs
#:include HttpsFixture.cs
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Viora.WinUI;
using Reason=Viora.WinUI.NativeSavedAccount.Reason;

if(!OperatingSystem.IsLinux()) throw new InvalidOperationException("Only use the isolated Linux trust harness.");
if(args is ["--prepare",var folder]) {
    Directory.CreateDirectory(Path.Combine(folder,"empty"));
    using var ca=Certificates.Create();
    File.WriteAllText(Path.Combine(folder,"trust.pem"),ca.ExportCertificatePem());
    File.WriteAllBytes(Path.Combine(folder,"issuer.pfx"),ca.Export(X509ContentType.Pkcs12));
    return;
}
if(args.Length!=2 || Environment.GetEnvironmentVariable("SSL_CERT_FILE")!=Path.Combine(args[0],"trust.pem") ||
    Environment.GetEnvironmentVariable("SSL_CERT_DIR")!=Path.Combine(args[0],"empty")) throw new ArgumentException("Expected isolated process trust.");
var root=NativeLibrary.Load(Path.GetFullPath(args[1]));
NativeLibrary.SetDllImportResolver(typeof(NativeSavedAccount).Assembly,(name,_,_)=>name=="viora_core"?root:IntPtr.Zero);
using var caRoot=X509CertificateLoader.LoadPkcs12FromFile(Path.Combine(args[0],"issuer.pfx"),null,X509KeyStorageFlags.EphemeralKeySet);
using var good=Certificates.Create(caRoot); using var expired=Expired(caRoot); using var wrong=Certificates.Create(caRoot,true);
await using var wire=new Fixture(good);await using var redir=new Fixture(good);
await using var oldCert=new Fixture(expired);await using var badHost=new Fixture(wrong);
await Task.WhenAll(wire.Start(),redir.Start(),oldCert.Start(),badHost.Start());
DirectoryInfo tmp=Directory.CreateTempSubdirectory("viora-owned-signin-");
string file=Path.Combine(tmp.FullName,"drafts-v1.bin");
const string pw="  synthetic pass  ",bearer="fixture-transient-token-0123456789";
const string nameA="测试 user A",nameB="user B";
char[] entered=pw.ToCharArray();
try {
    var store=new ProviderDraftStore(file);
    var emby=store.Save(null,DraftProvider.Emby,"owned Emby");var jelly=store.Save(null,DraftProvider.Jellyfin,"owned Jellyfin");
    DraftLine e=new("main",wire.Origin+"/p"),j=new("main",wire.Origin+"/j");
    store.SaveLine(emby,null,e); store.SaveLine(jelly,null,j);
    var files=Directory.GetFiles(tmp.FullName).ToDictionary(p=>p,p=>File.ReadAllBytes(p));
    var calls=new ConcurrentQueue<Func<HttpContext,Task>>();
    int received=0,unexpected=0;
    wire.SetFallback(async c=>{
        Interlocked.Increment(ref received);
        if(!calls.TryDequeue(out var f)){Interlocked.Increment(ref unexpected);return;}
        await f(c);
    });
    string Identity(string id) => JsonSerializer.Serialize(new {ServerId="scope",AccessToken=bearer,User=new {Id=id,ServerId="scope"},SessionInfo=new {UserId=id}});
    void Expect(ProviderDraft d,string name,string body,int status=200,string? location=null,TaskCompletionSource? arrived=null,Task? release=null) {
        calls.Enqueue(async c=>{
            var r=c.Request;bool em=d.Provider==DraftProvider.Emby;
            string header=em?"X-Emby-Authorization":"Authorization";
            using var input=await JsonDocument.ParseAsync(r.Body);
            bool right=c.Features.Get<IHttpRequestFeature>()?.RawTarget==(em?"/p/emby/Users/AuthenticateByName":"/j/Users/AuthenticateByName") &&
                r.Host.Value=="127.0.0.1:"+wire.Port && r.Method=="POST" && r.ContentType=="application/json; charset=utf-8" &&
                input.RootElement.EnumerateObject().Count()==2 && input.RootElement.GetProperty("Username").GetString()==name &&
                input.RootElement.GetProperty("Pw").GetString()==pw &&
                r.Headers[header].ToString().StartsWith("MediaBrowser Client=\"Viora\", Device=\"Windows Native\", DeviceId=\"viora-",StringComparison.Ordinal) &&
                !r.Headers[header].ToString().Contains("Token",StringComparison.OrdinalIgnoreCase) &&
                !new[]{em?"Authorization":"X-Emby-Authorization","X-Emby-Token","Cookie","Proxy-Authorization","traceparent"}.Any(r.Headers.ContainsKey);
            if(!right) {Interlocked.Increment(ref unexpected);c.Response.StatusCode=400;return;}
            arrived?.TrySetResult();if(release is not null)await release.WaitAsync(TimeSpan.FromSeconds(10));
            c.Response.StatusCode=status;c.Response.ContentType="application/json; charset=utf-8";
            c.Response.Headers.SetCookie="ignored=1; Secure";if(location is not null)c.Response.Headers.Location=location;
            await c.Response.WriteAsync(body);
        });
    }
    using var auth=new NativeSavedAccount(store);
    Task<NativeSavedAccount.Handle> Login(ProviderDraft d,DraftLine line,string n,CancellationToken token=default)=>auth.SignInAsync(d,line,n,entered,token);
    Expect(emby,nameA,Identity("user-a"));var a=await Login(emby,e,nameA);
    Check(a.UserId=="user-a" && a.ServerId=="scope" && a.DraftId==emby.Id && a.ToString()=="Signed-in server account" && auth.IsCurrent(a,emby,e),"Emby identity");
    Expect(jelly,nameB,Identity("user-b"));var b=await Login(jelly,j,nameB);
    Check(auth.IsCurrent(b,jelly,j)&&!auth.IsCurrent(a,emby,e)&&a.ClientIdentity!=b.ClientIdentity,"switch invalidates existing handle and device identity");
    auth.Forget();Check(!auth.IsCurrent(b,jelly,j),"local logout");
    foreach(var s in new[]{401,403}) {Expect(emby,nameA,"{}",s);await Reject(()=>Login(emby,e,nameA),Reason.Rejected);}
    Expect(emby,nameA,"{}",302,redir.Origin+"/ignored");await Reject(()=>Login(emby,e,nameA),Reason.Redirect);
    Expect(emby,nameA,"{}");await Reject(()=>Login(emby,e,nameA),Reason.InvalidReply);
    Expect(emby,nameA,JsonSerializer.Serialize(new {ServerId="other",AccessToken=bearer,User=new {Id="a",ServerId="scope"}}));
    await Reject(()=>Login(emby,e,nameA),Reason.InvalidReply);
    Expect(emby,nameA,Identity("user-a"));var prior=await Login(emby,e,nameA);
    {
        var hold=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var arrived=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Expect(emby,nameA,Identity("delayed"),arrived:arrived,release:hold.Task);
        using var c=new CancellationTokenSource();var pending=Login(emby,e,nameA,c.Token);
        await arrived.Task.WaitAsync(TimeSpan.FromSeconds(5));c.Cancel();await Reject(()=>pending,Reason.Cancelled);
        Check(!auth.IsCurrent(prior,emby,e),"cancelled replacement cannot resurrect previous account");hold.TrySetResult();
    }
    {
        var hold=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var arrived=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Expect(emby,nameA,Identity("late-user"),arrived:arrived,release:hold.Task);
        var pending=Login(emby,e,nameA);await arrived.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Expect(jelly,nameB,Identity("new-user"));var fresh=await Login(jelly,j,nameB);
        await Reject(()=>pending,Reason.Changed);hold.TrySetResult();Check(auth.IsCurrent(fresh,jelly,j),"stale completion cannot publish or revoke a newer account");
    }
    {
        var hold=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var arrived=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Expect(emby,nameA,Identity("delayed"),arrived:arrived,release:hold.Task);
        var pending=Login(emby,e,nameA);await arrived.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var changed=e with{Name="changed"};store.SaveLine(emby,e,changed);hold.TrySetResult();await Reject(()=>pending,Reason.Changed);
        await Reject(()=>Login(emby,e,nameA),Reason.Changed);store.SaveLine(emby,changed,e);
    }
    using(var listener=new TcpListener(IPAddress.Loopback,0)) {
        listener.Start();var local=new DraftLine("main",$"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}");
        store.SaveLine(emby,e,local);await Reject(()=>Login(emby,local,nameA),Reason.HttpsRequired);
        Check(!listener.Pending(),"no HTTP socket opened");store.SaveLine(emby,local,e);
    }
    foreach(var bad in new[]{oldCert,badHost}) {
        var badLine=new DraftLine("main",bad.Origin+"/p");store.SaveLine(emby,e,badLine);
        await Reject(()=>Login(emby,badLine,nameA),Reason.Untrusted);store.SaveLine(emby,badLine,e);
    }
    using(var c=new CancellationTokenSource()){c.Cancel();await Reject(()=>Login(emby,e,nameA,c.Token),Reason.Cancelled);}
    Check(calls.IsEmpty&&unexpected==0&&received==12,"no extra dispatches or retries");
    wire.Verify();redir.Verify();oldCert.Verify();badHost.Verify();
    Check(files.Count==Directory.GetFiles(tmp.FullName).Length && files.All(pair=>File.ReadAllBytes(pair.Key).AsSpan().SequenceEqual(pair.Value)),
        "source/index unchanged, no password or token file");
    Console.WriteLine("SAVED_ACCOUNT_CONTRACT_PASS: explicit Rust-planned Emby/Jellyfin POST, synthetic HTTPS only, typed errors, no automatic requests, cancel/switch/logout/changed source, no durable secrets");
} finally {Array.Clear(entered);tmp.Delete(true);}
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
static void Check(bool ok,string label){if(!ok)throw new InvalidOperationException(label);}
static async Task Reject(Func<Task> act,Reason reason){
    try {await act();}
    catch(NativeSavedAccount.Failure ex) when(ex.Code==reason && ex.InnerException is null && ex.Message=="Server sign-in: "+reason+"."){return;}
    throw new InvalidOperationException("Expected "+reason);
}
