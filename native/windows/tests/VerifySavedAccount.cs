#!/usr/bin/env dotnet
#:sdk Microsoft.NET.Sdk.Web
#:property PublishAot=false
#:property RunWorkingDirectory=$(MSBuildStartupDirectory)
#:include ../NativeSavedAccount.cs
#:include ../NativeSavedAccount.Views.cs
#:include ../NativeSavedAccount.Items.cs
#:include ../DraftLibraryExit.cs
#:include ../ProviderDraftStore.cs
#:include ../ProviderDraftStore.PrimaryLine.cs
#:include ../DraftAddress.cs
#:include ../ProviderDraftStore.InstallId.cs
#:include HttpsFixture.cs
#:include RestrictedFixtureCursor.cs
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
if((args.Length!=2 && !(args.Length==4 && args[2]=="--child")) || Environment.GetEnvironmentVariable("SSL_CERT_FILE")!=Path.Combine(args[0],"trust.pem") ||
    Environment.GetEnvironmentVariable("SSL_CERT_DIR")!=Path.Combine(args[0],"empty")) throw new ArgumentException("Expected isolated process trust.");
var root=NativeLibrary.Load(Path.GetFullPath(args[1]));
NativeLibrary.SetDllImportResolver(typeof(NativeSavedAccount).Assembly,(name,_,_)=>name=="viora_core"?root:IntPtr.Zero);
if(args.Length==4) {
    var copy=new ProviderDraftStore(args[3]);var d=copy.Read().Single(row=>row.Provider==DraftProvider.Emby);
    var saved=copy.ReadLine(d)!;
    if(!Uri.TryCreate(saved.Address,UriKind.Absolute,out var destination) || destination.Scheme!="https" || destination.Host!="127.0.0.1")throw new InvalidOperationException("Owned loopback only.");
    using var childAuth=new NativeSavedAccount(copy);
    var h=await childAuth.SignInAsync(d,saved,"测试 user A","  synthetic pass  ".ToCharArray(),default);
    if(!childAuth.IsCurrent(h,d,saved))throw new InvalidOperationException("Restart state.");
    return;
}
using var caRoot=X509CertificateLoader.LoadPkcs12FromFile(Path.Combine(args[0],"issuer.pfx"),null,X509KeyStorageFlags.EphemeralKeySet);
using var good=Certificates.Create(caRoot); using var expired=Expired(caRoot); using var wrong=Certificates.Create(caRoot,true);
await using var wire=new Fixture(good);await using var redir=new Fixture(good);await using var otherPort=new Fixture(good);
await using var oldCert=new Fixture(expired);await using var badHost=new Fixture(wrong);
await Task.WhenAll(wire.Start(),redir.Start(),otherPort.Start(),oldCert.Start(),badHost.Start());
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
    int received=0,unexpected=0,planned=0; string observedDevice="";
    async Task Serve(HttpContext c) {
        Interlocked.Increment(ref received);
        if(!calls.TryDequeue(out var f)){Interlocked.Increment(ref unexpected);return;}
        await f(c);
    }
    wire.SetFallback(Serve);otherPort.SetFallback(Serve);
    string Identity(string id) => JsonSerializer.Serialize(new {ServerId="scope",AccessToken=bearer,User=new {Id=id,ServerId="scope"},SessionInfo=new {UserId=id}});
    void Expect(ProviderDraft d,string name,string body,int status=200,string? location=null,TaskCompletionSource? arrived=null,Task? release=null,string? path=null,bool echo=false,int? port=null) {
        planned++;
        calls.Enqueue(async c=>{
            var r=c.Request;bool em=d.Provider==DraftProvider.Emby;
            string header=em?"X-Emby-Authorization":"Authorization";
            using var input=await JsonDocument.ParseAsync(r.Body);
            bool right=c.Features.Get<IHttpRequestFeature>()?.RawTarget==(path??(em?"/p/emby/Users/AuthenticateByName":"/j/Users/AuthenticateByName")) &&
                r.Host.Value=="127.0.0.1:"+(port??wire.Port) && r.Method=="POST" && r.ContentType=="application/json; charset=utf-8" &&
                input.RootElement.EnumerateObject().Count()==2 && input.RootElement.GetProperty("Username").GetString()==name &&
                input.RootElement.GetProperty("Pw").GetString()==pw &&
                r.Headers[header].ToString().StartsWith("MediaBrowser Client=\"Viora\", Device=\"Windows Native\", DeviceId=\"viora-",StringComparison.Ordinal) &&
                !r.Headers[header].ToString().Contains("Token",StringComparison.OrdinalIgnoreCase) &&
                !new[]{em?"Authorization":"X-Emby-Authorization","X-Emby-Token","Cookie","Proxy-Authorization","traceparent"}.Any(r.Headers.ContainsKey);
            if(!right) {Interlocked.Increment(ref unexpected);c.Response.StatusCode=400;return;}
            var prefix="DeviceId=\"";var idh=r.Headers[header].ToString();int start=idh.IndexOf(prefix,StringComparison.Ordinal)+prefix.Length;
            var device=idh[start..idh.IndexOf('"',start)];observedDevice=device;
            if(echo)body=JsonSerializer.Serialize(new {ServerId="scope",AccessToken=bearer,User=new {Id="user-a"},SessionInfo=new {DeviceId=device}});
            arrived?.TrySetResult();if(release is not null)await release.WaitAsync(TimeSpan.FromSeconds(10));
            c.Response.StatusCode=status;c.Response.ContentType="application/json; charset=utf-8";
            c.Response.Headers.SetCookie="ignored=1; Secure";if(location is not null)c.Response.Headers.Location=location;
            await c.Response.WriteAsync(body);
        });
    }
    using var auth=new NativeSavedAccount(store);
    Task<NativeSavedAccount.Handle> Login(ProviderDraft d,DraftLine line,string n,CancellationToken token=default)=>auth.SignInAsync(d,line,n,entered,token);
    Expect(emby,nameA,Identity("user-a"),echo:true);var a=await Login(emby,e,nameA);
    string deviceA=observedDevice;
    Check(a.UserId=="user-a" && a.ServerId=="scope" && a.DraftId==emby.Id && a.ToString()=="Signed-in server account" && auth.IsCurrent(a,emby,e),"Emby identity");
    Expect(emby,nameB,Identity("user-b"));await Login(emby,e,nameB);Check(observedDevice!=deviceA,"distinct accounts same source");
    Expect(emby,"  "+nameA.ToUpperInvariant()+"  ",Identity("user-a"));await Login(emby,e,"  "+nameA.ToUpperInvariant()+"  ");
    Check(observedDevice==deviceA,"trim/case-compatible identity; send actual input unchanged");
    {
        var exe=Environment.ProcessPath ?? throw new InvalidOperationException("Missing owned current executable");
        var info=new System.Diagnostics.ProcessStartInfo(exe){UseShellExecute=false};
        if(Path.GetFileNameWithoutExtension(exe)=="dotnet") info.ArgumentList.Add(typeof(NativeSavedAccount).Assembly.Location);
        foreach(var arg in new[]{args[0],args[1],"--child",file})info.ArgumentList.Add(arg);
        Expect(emby,nameA,Identity("user-a"));using var child=System.Diagnostics.Process.Start(info)!;
        await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));
        Check(child.ExitCode==0 && observedDevice==deviceA,"same identity after new process");
    }
    var portLine=e with{Address=otherPort.Origin+"/p"};store.SaveLine(emby,e,portLine);
    Expect(emby,nameA,Identity("user-a"),port:otherPort.Port);await Login(emby,portLine,nameA);Check(observedDevice!=deviceA,"separate port");
    store.SaveLine(emby,portLine,e);
    var another=store.Save(null,DraftProvider.Emby,"re-added alias");store.SaveLine(another,null,e);
    Expect(another,nameA,Identity("user-a"));await Login(another,e,nameA);Check(observedDevice==deviceA,"same endpoint after draft re-add");
    store.Remove(another,e);
    var diff=e with{Address=wire.Origin+"/other"};store.SaveLine(emby,e,diff);
    Expect(emby,nameA,Identity("user-a"),path:"/other/emby/Users/AuthenticateByName");await Login(emby,diff,nameA);Check(observedDevice!=deviceA,"different service prefix");
    store.SaveLine(emby,diff,e);
    var sameJ=j with{Address=e.Address};store.SaveLine(jelly,j,sameJ);
    Expect(jelly,nameA,Identity("user-a"),path:"/p/Users/AuthenticateByName");await Login(jelly,sameJ,nameA);Check(observedDevice!=deviceA,"different provider same source");
    store.SaveLine(jelly,sameJ,j);
    Expect(jelly,"ΟΣ",Identity("user-sigma"),echo:true);await Login(jelly,j,"ΟΣ");string sigma=observedDevice;
    Expect(jelly," ος ",Identity("user-sigma"));await Login(jelly,j," ος ");Check(observedDevice==sigma,"Jellyfin canonical final sigma");
    Expect(jelly,"οσ",Identity("user-sigma"));await Login(jelly,j,"οσ");Check(observedDevice==sigma,"Jellyfin canonical nonfinal sigma");
    Expect(jelly,"οτ",Identity("different"));await Login(jelly,j,"οτ");Check(observedDevice!=sigma,"different Jellyfin Unicode identity");
    Expect(jelly,nameB,Identity("user-b"));var b=await Login(jelly,j,nameB);
    Check(auth.IsCurrent(b,jelly,j)&&!auth.IsCurrent(a,emby,e)&&a.ClientIdentity!=b.ClientIdentity,"switch invalidates existing handle and device identity");
    auth.Forget();Check(!auth.IsCurrent(b,jelly,j),"local logout");
    foreach(var s in new[]{401,403}) {Expect(emby,nameA,"{}",s);await Reject(()=>Login(emby,e,nameA),Reason.Rejected);}
    Expect(emby,nameA,"{}",302,redir.Origin+"/ignored");await Reject(()=>Login(emby,e,nameA),Reason.Redirect);
    Expect(emby,nameA,"{}");await Reject(()=>Login(emby,e,nameA),Reason.InvalidReply);
    Expect(emby,nameA,JsonSerializer.Serialize(new {ServerId="scope",AccessToken=bearer,User=new{Id="user-a"},SessionInfo=new{DeviceId="different-device"}}));
    await Reject(()=>Login(emby,e,nameA),Reason.InvalidReply);
    Expect(emby,nameA,new string('x',32769));await Reject(()=>Login(emby,e,nameA),Reason.InvalidReply);
    {
        var hold=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Expect(emby,nameA,Identity("delayed"),release:hold.Task);
        try {await Reject(()=>Login(emby,e,nameA),Reason.Timeout);}finally{hold.TrySetResult();}
    }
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
    // Authenticated reads: assert bearer, device and Rust-planned target on the wire, never print them.
    void ExpectViews(ProviderDraft d,NativeSavedAccount.Handle who,string body,int status=200,string? location=null,
        TaskCompletionSource? arrived=null,Task? release=null,string? itemRoute=null) {
        planned++;calls.Enqueue(async ctx=>{
            var h=ctx.Request.Headers;bool em=d.Provider==DraftProvider.Emby;
            string route=itemRoute??((em?"/p/emby":"/j")+"/Users/"+who.UserId+"/Views");
            bool exact=ctx.Features.Get<IHttpRequestFeature>()?.RawTarget==route && ctx.Request.Method=="GET" && ctx.Request.Host.Value=="127.0.0.1:"+wire.Port &&
                (em ? (h["X-Emby-Authorization"].ToString()==who.ClientIdentity && h["X-Emby-Token"].ToString()==bearer && !h.ContainsKey("Authorization")):
                h["Authorization"].ToString()==who.ClientIdentity+", Token=\""+bearer+"\"" && !h.ContainsKey("X-Emby-Token") && !h.ContainsKey("X-Emby-Authorization")) &&
                !new[]{"Cookie","Proxy-Authorization","traceparent","Content-Length"}.Any(h.ContainsKey);
            if(!exact){Interlocked.Increment(ref unexpected);ctx.Response.StatusCode=400;return;}
            arrived?.TrySetResult();if(release is not null)await release.WaitAsync(TimeSpan.FromSeconds(12));
            ctx.Response.StatusCode=status;ctx.Response.ContentType="application/json";if(location is not null)ctx.Response.Headers.Location=location;
            await ctx.Response.WriteAsync(body);
        });
    }
    string shelves=JsonSerializer.Serialize(new {ServerId="scope",UserId="user-a",StartIndex=0,TotalRecordCount=4,
        Items=new[]{new{Id="影视 A",Name="same title",CollectionType="movies"},new{Id="b",Name="same title",CollectionType="tvshows"},
            new{Id="c",Name="hidden",CollectionType="music"},new{Id="d",Name="混合",CollectionType="mixed"}}});
    Expect(emby,nameA,Identity("user-a"));var signed=await Login(emby,e,nameA);
    var signedView=auth.OpenViews(signed,emby,e);
    Task<IReadOnlyList<NativeSavedAccount.LibraryEntry>> List(CancellationToken ct=default)=>auth.ViewsAsync(signedView,ct);
    ExpectViews(emby,signed,shelves);var decoded=await List();
    Check(decoded.Count==3 && decoded[0].Id=="影视 A" && decoded[1].Id=="b" && decoded[0].Name==decoded[1].Name &&
        decoded[2].Kind=="mixed" && auth.Owns(signedView,decoded[0]),"ordered filtered opaque same-title views");
    ExpectViews(emby,signed,"{\"Items\":[]}");Check((await List()).Count==0 && !auth.Owns(signedView,decoded[0]),"empty uncounted page invalidates old rows");
    foreach(var badReply in new[]{shelves.Replace("user-a","other-user"),shelves.Replace("scope","other-server"),
        "{\"Items\":[{\"Id\":\"a\",\"Name\":\"one\"},{\"Id\":\"a\",\"Name\":\"two\"}]}",
        "{\"StartIndex\":2,\"Items\":[]}", "{\"TotalRecordCount\":1,\"Items\":[]}",
        JsonSerializer.Serialize(new{Items=Enumerable.Range(0,101).Select(i=>new {Id=i.ToString(),Name="over"}).ToArray()}),
        new string('x',256*1024+1),JsonSerializer.Serialize(new{Items=new[]{new{Id="one",Name=bearer}}})}) {
        ExpectViews(emby,signed,badReply);await Reject(()=>List(),Reason.InvalidReply);
        Check(auth.IsCurrent(signed,emby,e),"malformed listing does not revoke valid session");
    }
    ExpectViews(emby,signed,"{}",302,redir.Origin+"/ignored");await Reject(()=>List(),Reason.Redirect);
    {
        var hold=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var arrived=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        ExpectViews(emby,signed,"{}",401,arrived:arrived,release:hold.Task);using var cancelListing=new CancellationTokenSource();
        var wait=List(cancelListing.Token);await arrived.Task.WaitAsync(TimeSpan.FromSeconds(5));cancelListing.Cancel();
        await Reject(()=>wait,Reason.Cancelled);hold.TrySetResult();Check(auth.IsCurrent(signed,emby,e) && DraftLibraryExit.Inspect(auth,signed,emby,e) is null,"cancelled denial keeps Browse and cannot publish terminal feedback");
    }
    {
        var hold=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var arrived=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        ExpectViews(emby,signed,shelves,arrived:arrived,release:hold.Task);var old=List();await arrived.Task.WaitAsync(TimeSpan.FromSeconds(5));
        ExpectViews(emby,signed,shelves);var fresh=await List();await Reject(()=>old,Reason.Changed);hold.TrySetResult();
        Check(auth.Owns(signedView,fresh[0]),"superseded query cannot republish");
        var closedVisit=signedView;
        auth.LeaveViews(closedVisit);Check(!auth.Owns(closedVisit,fresh[0]) && auth.IsCurrent(signed,emby,e),"close listing revokes rows only");
        signedView=auth.OpenViews(signed,emby,e); // Same account, draft, saved line and issuer; different browser.
        var viewArrived=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        ExpectViews(emby,signed,shelves,arrived:viewArrived,release:release.Task);
        var currentRead=List();
        try {
            await viewArrived.Task.WaitAsync(TimeSpan.FromSeconds(5));
            auth.LeaveViews(closedVisit); // Old dialog's finally after its earlier Closing.
            await Reject(()=>auth.ViewsAsync(closedVisit,default),Reason.Changed);
            await Reject(()=>Task.Run(()=>auth.OpenViews(signed,emby,e)),Reason.Busy);
        } finally {release.TrySetResult();}
        var validRows=await currentRead;
        auth.LeaveViews(closedVisit);
        Check(auth.Owns(signedView,validRows[0]) && !auth.Owns(closedVisit,validRows[0]) &&
            auth.IsCurrent(signed,emby,e),"old same-account close cannot cancel live request or unpublish newer rows");
    }
    {
        var hold=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var arrived=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        ExpectViews(emby,signed,"{}",403,arrived:arrived,release:hold.Task);var old=List();await arrived.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Expect(jelly,nameB,Identity("user-b"));var fresh=await Login(jelly,j,nameB);
        await Reject(()=>old,Reason.Changed);hold.TrySetResult();Check(auth.IsCurrent(fresh,jelly,j),"late old account denial cannot revoke new account");
        ExpectViews(jelly,fresh,"{\"Items\":[{\"Id\":\"j\",\"Name\":\"library\",\"CollectionType\":null}]}");
        var jellyView=auth.OpenViews(fresh,jelly,j);
        var page=await auth.ViewsAsync(jellyView,default);Check(page.Count==1 && auth.Owns(jellyView,page[0]),"Jellyfin GET with bound issuer identity");
        ExpectViews(jelly,fresh,"{}",401);await Reject(()=>auth.ViewsAsync(jellyView,default),Reason.Rejected);
        Check(!auth.IsCurrent(fresh,jelly,j)&&!auth.Owns(jellyView,page[0]),"current denial revokes rows and account");
        var rejected=DraftLibraryExit.Inspect(auth,fresh,jelly,j,Reason.Rejected);
        Check(rejected is not null && rejected.DraftId==jelly.Id && jelly.Id!=emby.Id && rejected.OwnsPresentation(fresh) &&
            !rejected.OwnsPresentation(signed) && !rejected.OwnsPresentation(null) && rejected.Feedback=="服务器已拒绝本次会话，请重新登录。",
            "terminal read returns the exact second source and a signed-out explanation");
        var missed=DraftLibraryExit.Inspect(auth,fresh,jelly,j);
        Check(missed is not null && missed.OwnsPresentation(fresh) && missed.DraftId==jelly.Id &&
            missed.Feedback=="本页登录已结束。请重新打开服务器，核对线路后登录。","close before error presentation reconciles same retired sign-in");
        Expect(jelly,nameB,Identity("user-b"));var again=await Login(jelly,j,nameB);
        Check(!rejected!.OwnsPresentation(again) && !missed!.OwnsPresentation(again) &&
            DraftLibraryExit.Inspect(auth,fresh,jelly,j)?.OwnsPresentation(again)==false &&
            DraftLibraryExit.Inspect(auth,again,jelly,j) is null && auth.IsCurrent(again,jelly,j),
            "sign in again to identical draft and user: stale presentation cannot revoke newer sign-in");
        var againView=auth.OpenViews(again,jelly,j);
        ExpectViews(jelly,again,"{}",403);await Reject(()=>auth.ViewsAsync(againView,default),Reason.Rejected);
        Check(DraftLibraryExit.Inspect(auth,again,jelly,j,Reason.Rejected)?.DraftId==jelly.Id,"current 403 returns original row too");
    }
    Expect(emby,nameA,Identity("user-a"));signed=await Login(emby,e,nameA);signedView=auth.OpenViews(signed,emby,e);
    {
        var hold=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        ExpectViews(emby,signed,shelves,release:hold.Task);
        try{await Reject(()=>List(),Reason.Timeout);}finally{hold.TrySetResult();}
        Check(auth.IsCurrent(signed,emby,e) && DraftLibraryExit.Inspect(auth,signed,emby,e,Reason.Timeout) is null,"listing timeout is not account expiry");
    }
    {
        var hold=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var arrived=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        ExpectViews(emby,signed,shelves,arrived:arrived,release:hold.Task);var pending=List();await arrived.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var moved=e with{Name="edited while reading"};store.SaveLine(emby,e,moved);hold.TrySetResult();
        await Reject(()=>pending,Reason.Changed);store.SaveLine(emby,moved,e);Check(!auth.IsCurrent(signed,emby,e),"changed route reply not published");
    }
    Expect(emby,nameA,Identity("user-a"));signed=await Login(emby,e,nameA);signedView=auth.OpenViews(signed,emby,e);
    var renamed=e with{Name="changed during selection"};store.SaveLine(emby,e,renamed);
    await Reject(()=>List(),Reason.Changed);store.SaveLine(emby,renamed,e);
    Check(!auth.IsCurrent(signed,emby,e),"stale saved source rejected before dispatch");
    // This restricted-profile milestone has no production caller until an authoritative
    // native parental adapter can issue (and revoke) the matching policy lease.
    string ItemPath(ProviderDraft d,NativeSavedAccount.Handle h,string shelf,int start)=>
        (d.Provider==DraftProvider.Emby?"/p/emby":"/j")+"/Users/"+h.UserId+"/Items?ParentId="+Uri.EscapeDataString(shelf)+
        "&Recursive=true&IncludeItemTypes=Movie,Series&StartIndex="+start+"&Limit=100&EnableTotalRecordCount=true&SortBy=DateCreated,SortName&SortOrder=Descending"+
        "&Fields=ProductionYear,PremiereDate,ProviderIds,Overview,Genres,CommunityRating,OfficialRating,DateCreated,ChildCount,OriginalTitle,CriticRating,UserData"+
        (d.Provider==DraftProvider.Emby?",UserDataPlayCount,UserDataLastPlayedDate":"")+"&EnableImageTypes=Primary,Backdrop,Thumb,Logo&ImageTypeLimit=1";
    foreach(var (draft,line,name) in new[]{(emby,e,nameA),(jelly,j,nameB)}) {
        string libId="影视 &A";
        Expect(draft,name,Identity("query-user"));var who=await Login(draft,line,name);
        ExpectViews(draft,who,JsonSerializer.Serialize(new { Items=new[]{new{Id=libId,Name="same library",CollectionType="movies"},
            new{Id="alt",Name="same library",CollectionType="movies"}}}));
        var itemView=auth.OpenViews(who,draft,line);
        var list=await auth.ViewsAsync(itemView,default);var shelf=list[0];using var policy=new CancellationTokenSource();
        // Explicit synthetic restriction inputs never grant access to the normal Windows UI.
        {
            string RPage(int at,int rawTotal,params (string Id,string? Rate)[] values)=>
                JsonSerializer.Serialize(new {StartIndex=at,TotalRecordCount=rawTotal,ServerId=who.ServerId,UserId=who.UserId,ParentId=libId,
                    Items=values.Select(v=>new {Id=v.Id,Name="Same staged label",Type="Movie",OfficialRating=v.Rate}).ToArray()});
            NativeSavedAccount.RestrictedFixtureCursor R(int age,int block,CancellationToken? token=null)=>
                new(auth,itemView,shelf,age,block,token??policy.Token);
            void Reply(int at,string limit,string sampleBody,TaskCompletionSource? observation=null,Task? releaseFixture=null,int code=200)=>
                ExpectViews(draft,who,sampleBody,code,arrived:observation,release:releaseFixture,itemRoute:ItemPath(draft,who,libId,at)+"&MaxOfficialRating="+limit);
            int before=received;
            await Reject(()=>R(0,1).Read(),Reason.PolicyUnavailable);await Reject(()=>R(7,2).Read(),Reason.PolicyUnavailable);
            await Reject(()=>R(12,1,default(CancellationToken)).Read(),Reason.PolicyUnavailable);
            Check(received==before,"unknown policy inputs made no requests");
            foreach(var (age,cap) in new[]{(7,"G"),(12,"PG"),(16,"PG-13")}){
                var r=R(age,1);Reply(0,cap,RPage(0,5,("hidden","R"),("missing",null)));
                Check((await r.Read()).Length==0 && r.RawNext==2,"empty visible page advances by RAW two");
                Reply(2,cap,RPage(2,5,("allowedG","G"),("atPG","pg"),("at13","US-PG-13")));
                var expectedIds=age==7?new[]{"allowedG"}:age==12?new[]{"allowedG","atPG"}:new[]{"allowedG","atPG","at13"};
                Check((await r.Read()).SequenceEqual(expectedIds) && r.RawNext==-1,"provider ignored cap: check exact local mask and order");
                await Reject(()=>r.Read(),Reason.EndOfList);
            }
            foreach(var block in new[]{0,1}){
                var r=R(12,block);
                Reply(0,"PG",RPage(0,17,("a","nR"),("b",null),("c","  "),("d","uNrAtEd"),("e","NOT RATED"),
                    ("adult","tV-mA-L"),("described","R RESTRICTED"),("unknown","未识别"),("wide","ＮＲ"),("region","XX-G"),
                    ("known","uS-g"),("over","dE-16"),("usdesc","US-TV-MA-L"),("f","NOTRATED"),("jpm","JP-M"),("gbm","GB-M"),("fsk","de-FSK-6")));
                Check((await r.Read()).SequenceEqual(block==0?new[]{"a","b","c","d","e","known","f","fsk"}:new[]{"known","fsk"}) &&
                    r.RawNext==-1,"distinguish explicit unrated from unknown, decorated adult, or confusable on both policies");
                var oldest=R(16,block);Reply(0,"PG-13",RPage(0,6,("m","M"),("local","JP-M"),("gb","GB-M"),("badregion","XX-M"),("exempt","E"),("approved","APPROVED")));
                Check((await oldest.Read()).Length==0 && oldest.RawNext==-1,"ambiguous regional M cannot become admitted at age 16");
                string firstGood=RPage(0,2,("first","G"),("second",null));
                foreach(var badProperty in new[]{firstGood.Replace(",\"OfficialRating\":null",""),
                        firstGood.Replace("\"OfficialRating\":null","\"offical_rating\":null"),
                        firstGood.Replace("\"OfficialRating\":null","\"officialrating\":null"),
                        firstGood.Replace("\"OfficialRating\":null","\"OfficialRating\":{}"),
                        firstGood.Replace("\"OfficialRating\":null","\"OfficialRating\":null,\"OfficialRating\":null")}) {
                    Check(badProperty!=firstGood,"synthetic field mutation must change response");
                    r=R(12,block);Reply(0,"PG",badProperty);await Reject(()=>r.Read(),Reason.InvalidReply);
                    Check(r.RawNext==0,"missing, ambiguous, nonexact or wrong form cannot commit a partial page");
                }
                foreach(var badRating in new[]{"PG-13 / R","TV-MA 2","Ｇ７","FSK-1","FSK-07+","DE-FSK-2","FSK-00+"}){
                    r=R(12,block);Reply(0,"PG",RPage(0,2,("before","G"),("malformed",badRating)));
                    await Reject(()=>r.Read(),Reason.InvalidReply);Check(r.RawNext==0,"malformed after safe row commits nothing");
                }
            }
            {var r=R(12,1);Reply(0,"PG",RPage(0,2,("again","R")));Check((await r.Read()).Length==0 && r.RawNext==1,"keep hidden raw identity");
             Reply(1,"PG",RPage(1,2,("again","G")));await Reject(()=>r.Read(),Reason.InvalidReply);
             Check(r.RawNext==1,"reject cross-page raw duplicate before advancing");await Reject(()=>r.Read(),Reason.Changed);}
            foreach(var bad in new[] {
                RPage(0,2,("x","R"),("x","G")),RPage(1,1,("x","G")),RPage(0,0,("x","G")),
                RPage(0,1,("x","mixed2of18")),RPage(0,1,("x","G")).Replace("\"OfficialRating\":\"G\"","\"OfficialRating\":7"),
                RPage(0,1,("x","G")).Replace("\"OfficialRating\":\"G\"","\"OfficialRating\":\"G\",\"OfficialRating\":\"R\""),
                RPage(0,1,("x","G")).Replace("OfficialRating","officialRating")}) {
                var r=R(12,0);Reply(0,"PG",bad);await Reject(()=>r.Read(),Reason.InvalidReply);Check(r.RawNext==0,"no partial cursor on rejected page");
            }
            {var r=R(12,1);Reply(0,"PG",RPage(0,2,("x","G")));await r.Read();
             Reply(1,"PG",RPage(1,3,("y","G")));await Reject(()=>r.Read(),Reason.InvalidReply);}
            using var revoked=new CancellationTokenSource();
            {var r=R(12,1,revoked.Token);var reached=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
             var release=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
             Reply(0,"PG",RPage(0,1,("late","G")),reached,release.Task);
             var work=r.Read();try{await reached.Task.WaitAsync(TimeSpan.FromSeconds(5));revoked.Cancel();
                 await Reject(()=>work,Reason.PolicyUnavailable);}finally{release.TrySetResult();}
             Check(r.RawNext==0,"no publication on restricted revocation");}
        }
        var lease=new NativeSavedAccount.PolicyLease(who,shelf,NativeSavedAccount.TitlePolicy.VerifiedUnrestricted,policy.Token);
        NativeSavedAccount.ItemBrowse Begin()=>auth.BeginItems(auth.CaptureItems(itemView,shelf),lease);
        Task Denied(NativeSavedAccount.PolicyLease? other)=>Task.Run(()=>auth.BeginItems(auth.CaptureItems(itemView,shelf),other));
        foreach(var mode in new[]{NativeSavedAccount.TitlePolicy.Unknown,NativeSavedAccount.TitlePolicy.Restricted})await Reject(()=>Denied(lease with{State=mode}),Reason.PolicyUnavailable);
        await Reject(()=>Denied(null),Reason.PolicyUnavailable);await Reject(()=>Denied(lease with {Library=list[1]}),Reason.PolicyUnavailable);
        await Reject(()=>Denied(lease with{Changed=default}),Reason.PolicyUnavailable);
        var staleIntent=auth.CaptureItems(itemView,shelf);
        var cursor=Begin();
        Task<NativeSavedAccount.ItemPage> More(CancellationToken ct=default)=>auth.ReadNextItemsAsync(cursor,ct);
        void ServeItems(int start,string json,int code=200,TaskCompletionSource? seen=null,Task? wait=null)=>
            ExpectViews(draft,who,json,code,arrived:seen,release:wait,itemRoute:ItemPath(draft,who,libId,start));
        string Page(int start,int total,params string[] ids)=>JsonSerializer.Serialize(new{StartIndex=start,TotalRecordCount=total,
            ServerId=who.ServerId,UserId=who.UserId,ParentId=libId,Items=ids.Select((id,i)=>new{Id=id,ItemId=id,Type=i==0?"Movie":"Series",Name="同名影视",
                ParentId="real nested directory",UserData=new {UserId=who.UserId,ItemId=id}}).ToArray()});
        // First rejection validates generation; second checks invalid authority for the
        // current generation. Neither may cancel this real, already-received owned GET.
        var itemArrived=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var itemRelease=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        ServeItems(0,Page(0,3,"一","二"),seen:itemArrived,wait:itemRelease.Task);
        var inProgress=More();
        try {
            await itemArrived.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await Reject(()=>Task.Run(()=>auth.BeginItems(staleIntent,lease)),Reason.Changed);
            var applicable=auth.CaptureItems(itemView,shelf);
            await Reject(()=>Task.Run(()=>auth.BeginItems(applicable,lease with {Library=list[1]})),Reason.PolicyUnavailable);
            using var revokedSelection=new CancellationTokenSource();revokedSelection.Cancel();
            await Reject(()=>Task.Run(()=>auth.BeginItems(applicable,lease with {Changed=revokedSelection.Token})),Reason.PolicyUnavailable);
        } finally {itemRelease.TrySetResult();}
        var first=await inProgress;Check(first is {Start:0,Total:3,HasMore:true} && first.Rows.Count==2 && first.Rows[0].Id=="一" && first.Rows[1].Id=="二" &&
            first.Rows[0].Title==first.Rows[1].Title && first.Rows[1].Kind=="Series" && auth.Owns(cursor,first.Rows[0]),"short page, same labels, exact identities");
        await Reject(()=>Task.Run(()=>auth.BeginItems(staleIntent,lease)),Reason.Changed);
        Check(auth.Owns(cursor,first.Rows[0]),"stale selection cannot clear an already-visible current row");
        ServeItems(2,Page(2,3,"三"));var next=await More();
        Check(next is {Start:2,Total:3,HasMore:false} && next.Rows.Single().Id=="三" && auth.Owns(cursor,next.Rows[0]) && !auth.Owns(cursor,first.Rows[0]),"proper next index and ownership");
        await Reject(()=>More(),Reason.EndOfList);
        var beforeEnd=auth.CaptureItems(itemView,shelf);auth.EndItems(cursor);await Reject(()=>More(),Reason.Changed);
        await Reject(()=>Task.Run(()=>auth.BeginItems(beforeEnd,lease)),Reason.Changed);
        await Reject(()=>Task.Run(()=>auth.BeginItems(staleIntent,lease)),Reason.Changed); // Includes no-current ABA.
        cursor=Begin();ServeItems(0,Page(0,0));Check(!(await More()).HasMore,"verified empty");
        foreach(var body in new[]{Page(1,2,"x"),Page(0,2),Page(0,0,"x"),Page(0,100001,"x"),Page(0,2,"x","x"),
            Page(0,1,"x").Replace("query-user","other-user"),Page(0,1,"x").Replace("scope","other-server"),Page(0,1,"x").Replace("\"ItemId\":\"x\"","\"ItemId\":\"wrong\""),
            Page(0,1,"x").Replace("\"ParentId\":","\"Unused\":" ).Replace("\"ServerId\":","\"ParentId\":\"wrong\",\"ServerId\":"),
            Page(0,1,"x").Replace("\"Movie\"","\"Episode\""),"{\"Items\":[]}",new string('x',1024*1024+1)}) {
            cursor=Begin();ServeItems(0,body);await Reject(()=>More(),Reason.InvalidReply);
            await Reject(()=>More(),Reason.Changed);Check(auth.IsCurrent(who,draft,line),"bad page is not sign-out");
        }
        foreach(var second in new[]{Page(1,2,"x"),Page(1,3,"other")}) {
            cursor=Begin();ServeItems(0,Page(0,2,"x"));var prev=await More();
            ServeItems(1,second);await Reject(()=>More(),Reason.InvalidReply);
            Check(!auth.Owns(cursor,prev.Rows[0]),"cross-page duplicate or changing total must not be a success");
        }
        cursor=Begin();var arrived=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var hold=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);ServeItems(0,Page(0,1,"x"),seen:arrived,wait:hold.Task);
        var running=More();await arrived.Task.WaitAsync(TimeSpan.FromSeconds(5));await Reject(()=>More(),Reason.Busy);
        policy.Cancel();await Reject(()=>running,Reason.PolicyUnavailable);hold.TrySetResult();
        Check(auth.IsCurrent(who,draft,line),"policy revoked without logging out");await Reject(()=>Denied(lease),Reason.PolicyUnavailable);
        using var again=new CancellationTokenSource();lease=lease with{Changed=again.Token};cursor=Begin();
        arrived=new(TaskCreationOptions.RunContinuationsAsynchronously);hold=new(TaskCreationOptions.RunContinuationsAsynchronously);
        ServeItems(0,"{}",401,seen:arrived,wait:hold.Task);var obsolete=More();await arrived.Task.WaitAsync(TimeSpan.FromSeconds(5));
        auth.EndItems(cursor);cursor=Begin();await Reject(()=>obsolete,Reason.Changed);hold.TrySetResult();
        ServeItems(0,Page(0,1,"new"));var visible=await More();Check(auth.Owns(cursor,visible.Rows.Single()),"old denial cannot revoke new browse");
        // Explicit cancel never publishes a late answer; refreshing the shelf invalidates its entries.
        cursor=Begin();arrived=new(TaskCreationOptions.RunContinuationsAsynchronously);hold=new(TaskCreationOptions.RunContinuationsAsynchronously);
        using(var stop=new CancellationTokenSource()){
            ServeItems(0,Page(0,1,"late"),seen:arrived,wait:hold.Task);
            var inFlight=More(stop.Token);await arrived.Task.WaitAsync(TimeSpan.FromSeconds(5));stop.Cancel();
            await Reject(()=>inFlight,Reason.Cancelled);hold.TrySetResult();Check(auth.IsCurrent(who,draft,line),"cancel retains account");
        }
        cursor=Begin();ServeItems(0,"{}",401);await Reject(()=>More(),Reason.Rejected);Check(!auth.IsCurrent(who,draft,line),"current denied page clears account");
    }
    Expect(emby,nameA,Identity("midflight"));var oldWho=await Login(emby,e,nameA);
    var lastVisit=auth.OpenViews(oldWho,emby,e);
    ExpectViews(emby,oldWho,"{\"Items\":[{\"Id\":\"lib\",\"Name\":\"L\"}]}");var lib=(await auth.ViewsAsync(lastVisit,default)).Single();
    using(var changed=new CancellationTokenSource()){
        var selected=auth.BeginItems(auth.CaptureItems(lastVisit,lib),new(oldWho,lib,NativeSavedAccount.TitlePolicy.VerifiedUnrestricted,changed.Token));
        var arrived=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);var hold=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        ExpectViews(emby,oldWho,"{\"StartIndex\":0,\"TotalRecordCount\":0,\"Items\":[]}",arrived:arrived,release:hold.Task,itemRoute:ItemPath(emby,oldWho,"lib",0));
        var reading=auth.ReadNextItemsAsync(selected,default);await arrived.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var move=e with{Name="changed during owned item read"};store.SaveLine(emby,e,move);hold.TrySetResult();
        await Reject(()=>reading,Reason.Changed);Check(!auth.IsCurrent(oldWho,emby,e),"changed source cannot publish even a valid empty page");store.SaveLine(emby,move,e);
    }
    Expect(emby,nameA,Identity("before-switch"));oldWho=await Login(emby,e,nameA);
    lastVisit=auth.OpenViews(oldWho,emby,e);
    ExpectViews(emby,oldWho,"{\"Items\":[{\"Id\":\"lib\",\"Name\":\"L\"}]}");lib=(await auth.ViewsAsync(lastVisit,default)).Single();
    using(var rev=new CancellationTokenSource()){
        var currentPolicy=new NativeSavedAccount.PolicyLease(oldWho,lib,NativeSavedAccount.TitlePolicy.VerifiedUnrestricted,rev.Token);
        var selected=auth.BeginItems(auth.CaptureItems(lastVisit,lib),currentPolicy);
        ExpectViews(emby,oldWho,"{\"Items\":[{\"Id\":\"lib\",\"Name\":\"L\"}]}");var replacement=(await auth.ViewsAsync(lastVisit,default)).Single();
        await Reject(()=>auth.ReadNextItemsAsync(selected,default),Reason.Changed);
        await Reject(()=>Task.Run(()=>auth.BeginItems(auth.CaptureItems(lastVisit,replacement),currentPolicy)),Reason.PolicyUnavailable);
        selected=auth.BeginItems(auth.CaptureItems(lastVisit,replacement),currentPolicy with{Library=replacement});
        var arrived=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);var hold=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        ExpectViews(emby,oldWho,"{}",403,arrived:arrived,release:hold.Task,itemRoute:ItemPath(emby,oldWho,"lib",0));
        var oldRead=auth.ReadNextItemsAsync(selected,default);await arrived.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Expect(jelly,nameB,Identity("replacement"));var newAccount=await Login(jelly,j,nameB);
        await Reject(()=>oldRead,Reason.Changed);hold.TrySetResult();Check(auth.IsCurrent(newAccount,jelly,j),"retired source denial cannot revoke new account");
    }
    // Only a bounded, opaque non-secret install ID may have been added.
    string idFile=file+".client-id";
    var install=File.ReadAllBytes(idFile);
    Check(install.Length==20&&install.AsSpan(0,4).SequenceEqual("VSI1"u8)&&new Guid(install.AsSpan(4))!=Guid.Empty,"opaque install metadata");
    File.WriteAllText(idFile,"damaged-owned-id");
    await Reject(()=>Login(emby,e,nameA),Reason.Changed);
    Check(File.ReadAllText(idFile)=="damaged-owned-id","do not regenerate damaged identity or send credentials");
    File.WriteAllBytes(idFile,install);
    Check(calls.IsEmpty&&unexpected==0&&received==planned,"no extra dispatches or retries");
    wire.Verify();otherPort.Verify();redir.Verify();oldCert.Verify();badHost.Verify();
    Check(files.Count+1==Directory.GetFiles(tmp.FullName).Length && files.All(pair=>File.ReadAllBytes(pair.Key).AsSpan().SequenceEqual(pair.Value)),
        "source/index unchanged, no password or token file");
    Console.WriteLine("RESTRICTED_RAW_PAGE_PASS: two owned TLS providers, caps G/PG/PG-13, raw offsets, local masks, hidden duplicate rejection, explicit unrated versus unknown, and revocation; no product authority");
    Console.WriteLine("VISIT_OWNERSHIP_PASS: late same-account close and stale or denied item selection preserve the newer owned read");
    Console.WriteLine("VIEWS_TERMINAL_RETURN_PASS: 401/403 exact second source, close-before-reconcile, canceled and timed-out reads, same-source relogin generation");
    Console.WriteLine("SAVED_ACCOUNT_CONTRACT_PASS: explicit Rust-planned Emby/Jellyfin POST, synthetic HTTPS only, typed errors, no automatic requests, cancel/switch/logout/changed source, stable scoped Unicode device identity, authenticated filtered libraries and explicitly policy-scoped item pages, no durable secrets");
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
