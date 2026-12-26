using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Viora.WinUI;

// Session-layer contract for explicit sign-in to one already-saved source.
// The UI must call Forget on source change/logout and Dispose on window close.
// No credentials in the index, sidecar, logs, URI, messages, or public handle.
internal sealed partial class NativeSavedAccount(ProviderDraftStore store) : IDisposable
{
    internal enum Reason { Changed, Cancelled, Timeout, HttpsRequired, InvalidInput, Rejected, Redirect, Untrusted, Unavailable, InvalidReply, MissingCore, PolicyUnavailable, Busy, EndOfList }
    internal sealed class Failure(Reason reason) : Exception($"Server sign-in: {reason}.") { internal Reason Code => reason; }
    internal sealed class Handle(Guid draftId, string serverId, string userId, string clientIdentity)
    {
        // Keep the same logical device for follow-up requests in this session.
        internal string ClientIdentity { get; } = clientIdentity;
        internal Guid DraftId { get; } = draftId;
        internal string ServerId { get; } = serverId;
        internal string UserId { get; } = userId;
        public override string ToString() => "Signed-in server account";
    }
    private const int MaxReply=32*1024;
    private static readonly UTF8Encoding Utf8 = new(false,true);
    private static readonly HttpClient Http = new(new SocketsHttpHandler {
        AllowAutoRedirect=false, UseProxy=false, UseCookies=false, Credentials=null,
        ActivityHeadersPropagator=null, AutomaticDecompression=DecompressionMethods.None,
        MaxResponseHeadersLength=16, MaxResponseDrainSize=0, ConnectTimeout=TimeSpan.FromSeconds(4)
    }) { Timeout=System.Threading.Timeout.InfiniteTimeSpan };
    private readonly object gate=new();
    private CancellationTokenSource? pending;
    private Handle? current;
    private ProviderDraft? owner;
    private DraftLine? source;
    private byte[]? secret;
    private bool disposed;

    internal void Forget() { lock(gate) Clear(); }
    public void Dispose() { lock(gate) { disposed=true; Clear(); } }
    private void Clear()
    {
        CancelListing();
        var old=pending; pending=null;
        if(secret is not null) CryptographicOperations.ZeroMemory(secret);
        secret=null; current=null; owner=null; source=null;
        old?.Cancel(); // The same gate serializes cancellation and source disposal.
    }
    internal bool IsCurrent(Handle account,ProviderDraft draft,DraftLine saved)
    {
        lock(gate) if(disposed || !ReferenceEquals(current,account) || owner!=draft || source!=saved || secret is null) return false;
        bool matches=StillSaved(draft,saved);
        lock(gate) {
            if(disposed || !ReferenceEquals(current,account)) return false;
            if(!matches) { Clear(); return false; }
            return true;
        }
    }
    private bool StillSaved(ProviderDraft draft,DraftLine saved)
    {
        try { return store.ReadLine(draft)==saved; }
        catch(Exception e) when(e is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException) { return false; }
    }

    [DllImport("viora_core",EntryPoint="viora_login_target_v1",ExactSpelling=true,CallingConvention=CallingConvention.Cdecl)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static extern int Target(int provider,byte[] prefix,uint length,[Out]byte[] result,uint capacity);
    [DllImport("viora_core",EntryPoint="viora_views_target_v1",ExactSpelling=true,CallingConvention=CallingConvention.Cdecl)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static extern int ViewsTarget(int provider,byte[] prefix,uint length,byte[] user,uint userLength,[Out]byte[] result,uint capacity);
    private static Uri PlannedTarget(DraftProvider provider,DraftLine saved,string? user=null)
    {
        if(provider is not (DraftProvider.Emby or DraftProvider.Jellyfin)) throw new Failure(Reason.InvalidInput);
        var (origin,prefix)=DraftAddress.Parse(saved.Address);
        if(origin.Scheme!=Uri.UriSchemeHttps) throw new Failure(Reason.HttpsRequired);
        byte[] p=Encoding.ASCII.GetBytes(prefix), output=new byte[8192];
        byte[]? u=user is null?null:Utf8.GetBytes(user);
        int n=u is null?Target((int)provider,p,(uint)p.Length,output,(uint)output.Length):ViewsTarget((int)provider,p,(uint)p.Length,u,(uint)u.Length,output,(uint)output.Length);
        if(n<=0 || n>output.Length) throw new Failure(Reason.InvalidInput);
        string path=Encoding.ASCII.GetString(output,0,n);
        if(!path.StartsWith('/') || path.StartsWith("//",StringComparison.Ordinal) ||
            !Uri.TryCreate(origin,path,out var uri) || uri.Scheme!=origin.Scheme || uri.Authority!=origin.Authority ||
            uri.UserInfo.Length!=0 || uri.Query.Length!=0 || uri.Fragment.Length!=0 || uri.PathAndQuery!=path)
            throw new Failure(Reason.InvalidInput);
        return uri;
    }
    private static byte[] Body(string username,ReadOnlySpan<char> password)
    {
        if(string.IsNullOrWhiteSpace(username) || username.Length>256 || username.Any(char.IsControl) ||
            password.Length>1024 || password.Contains('\0')) throw new Failure(Reason.InvalidInput);
        try { _=Utf8.GetByteCount(username); _=Utf8.GetByteCount(password); }
        catch(EncoderFallbackException) { throw new Failure(Reason.InvalidInput); }
        // Max 6 bytes/UTF-16 code unit, plus the two bounded property names.
        using var buf=new MemoryStream(8*1024);
        try {
            using(var w=new Utf8JsonWriter(buf)) {
                w.WriteStartObject(); w.WriteString("Username",username); w.WriteString("Pw",password); w.WriteEndObject();
            }
            return buf.ToArray();
        } finally { CryptographicOperations.ZeroMemory(buf.GetBuffer()); }
    }
    internal async Task<Handle> SignInAsync(ProviderDraft draft,DraftLine saved,string username,ReadOnlyMemory<char> password,CancellationToken cancel)
    {
        if(cancel.IsCancellationRequested) throw new Failure(Reason.Cancelled);
        CancellationTokenSource attempt;
        lock(gate) {
            if(disposed) throw new Failure(Reason.Changed);
            Clear(); pending=attempt=CancellationTokenSource.CreateLinkedTokenSource(cancel);
        }
        byte[]? credentials=null, reply=null, token=null;
        try {
            var uri=PlannedTarget(draft.Provider,saved);
            credentials=Body(username,password.Span);
            password=default;
            Guid install;
            try { install=await Task.Run(()=>store.InstallIdFor(draft,saved),attempt.Token).ConfigureAwait(false); }
            catch(Exception error) when(error is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException) { throw new Failure(Reason.Changed); }
            string device=DeviceId(install,draft.Provider,uri,username);
            using var deadline=CancellationTokenSource.CreateLinkedTokenSource(attempt.Token);
            deadline.CancelAfter(TimeSpan.FromSeconds(6));
            using var request=new HttpRequestMessage(HttpMethod.Post,uri) {
                Version=HttpVersion.Version11,VersionPolicy=HttpVersionPolicy.RequestVersionExact,
                Content=new ByteArrayContent(credentials)
            };
            request.Headers.ConnectionClose=true; request.Headers.Accept.ParseAdd("application/json");
            request.Content.Headers.ContentType=new("application/json"){CharSet="utf-8"};
            string identity=$"MediaBrowser Client=\"Viora\", Device=\"Windows Native\", DeviceId=\"{device}\", Version=\"1\"";
            request.Headers.Add(draft.Provider==DraftProvider.Emby?"X-Emby-Authorization":"Authorization",identity);
            deadline.Token.ThrowIfCancellationRequested();
            using var res=await Http.SendAsync(request,HttpCompletionOption.ResponseHeadersRead,deadline.Token).ConfigureAwait(false);
            CryptographicOperations.ZeroMemory(credentials);
            deadline.Token.ThrowIfCancellationRequested();
            int status=(int)res.StatusCode;
            if(status is >=300 and <400) throw new Failure(Reason.Redirect);
            if(status is 401 or 403) throw new Failure(Reason.Rejected);
            if(status!=200) throw new Failure(Reason.Unavailable);
            var h=res.Content.Headers;
            if(h.ContentLength is <=0 or >MaxReply || !string.Equals(h.ContentType?.MediaType,"application/json",StringComparison.OrdinalIgnoreCase) ||
                (h.ContentType?.CharSet is string cs && !cs.Trim('"').Equals("utf-8",StringComparison.OrdinalIgnoreCase)) ||
                h.ContentEncoding.Any(x=>!x.Equals("identity",StringComparison.OrdinalIgnoreCase))) throw new Failure(Reason.InvalidReply);
            using var stream=await res.Content.ReadAsStreamAsync(deadline.Token).ConfigureAwait(false);
            reply=new byte[MaxReply+1];
            int count=await stream.ReadAtLeastAsync(reply,reply.Length,false,deadline.Token).ConfigureAwait(false);
            if(count>MaxReply || (h.ContentLength is long declared && count!=declared)) throw new Failure(Reason.InvalidReply);
            var parsed=ReadReply(draft.Id,identity,device,reply.AsMemory(0,count));
            token=parsed.token;
            if(!await Task.Run(()=>StillSaved(draft,saved),deadline.Token).ConfigureAwait(false)) throw new Failure(Reason.Changed);
            lock(gate) {
                deadline.Token.ThrowIfCancellationRequested();
                if(disposed || !ReferenceEquals(pending,attempt)) throw new Failure(Reason.Changed);
                owner=draft; source=saved; secret=token; token=null; return current=parsed.account;
            }
        }
        catch(Failure) when(cancel.IsCancellationRequested) { throw new Failure(Reason.Cancelled); }
        catch(Failure) when(attempt.IsCancellationRequested) { throw new Failure(Reason.Changed); }
        catch(OperationCanceledException) { throw new Failure(cancel.IsCancellationRequested?Reason.Cancelled:attempt.IsCancellationRequested?Reason.Changed:Reason.Timeout); }
        catch(InvalidServerAddress) { throw new Failure(Reason.InvalidInput); }
        catch(Exception e) when(e is DllNotFoundException or BadImageFormatException or EntryPointNotFoundException) { throw new Failure(Reason.MissingCore); }
        catch(HttpRequestException e) when(e.HttpRequestError==HttpRequestError.SecureConnectionError) { throw new Failure(Reason.Untrusted); }
        catch(HttpRequestException) { throw new Failure(Reason.Unavailable); }
        catch(IOException) { throw new Failure(Reason.Unavailable); }
        finally {
            if(credentials is not null) CryptographicOperations.ZeroMemory(credentials);
            if(reply is not null) CryptographicOperations.ZeroMemory(reply);
            if(token is not null) CryptographicOperations.ZeroMemory(token);
            lock(gate) { if(ReferenceEquals(pending,attempt)) pending=null; attempt.Dispose(); }
        }
    }
    // Server-supplied IDs must not accidentally expose a bearer token via a handle.
    private static bool ContainsSecret(string id,ReadOnlySpan<byte> token)
    {
        for(int i=0;i<=id.Length-token.Length;i++) {
            int j=0; while(j<token.Length && id[i+j]==token[j])j++;
            if(j==token.Length)return true;
        }
        return false;
    }
    private static string DeviceId(Guid install,DraftProvider provider,Uri target,string username)
    {
        // Same installed profile and effective service/account, even after renaming/re-adding
        // a draft. Include the canonical port and Rust-selected route: separate reverse-proxy
        // services on one host must not accidentally share an account/device identity.
        string tuple=install.ToString("N")+"\n"+((int)provider).ToString(System.Globalization.CultureInfo.InvariantCulture)+"\n"+
            target.AbsoluteUri+"\n"+(provider==DraftProvider.Jellyfin?username.Trim().ToUpperInvariant():username.Trim().ToLowerInvariant());
        byte[] encoded=Utf8.GetBytes(tuple);
        try { return "viora-"+Convert.ToHexString(SHA256.HashData(encoded)).ToLowerInvariant(); }
        finally { CryptographicOperations.ZeroMemory(encoded); }
    }
    private static bool SafeToken(ReadOnlySpan<byte> value)
    {
        foreach(byte c in value) if(!(char.IsAsciiLetterOrDigit((char)c) || c is (byte)'_' or (byte)'-' or (byte)'.' or (byte)'~')) return false;
        return true;
    }
    private static (Handle account,byte[] token) ReadReply(Guid draftId,string identity,string device,ReadOnlyMemory<byte> bytes)
    {
        byte[]? decoded=null;
        try {
            if(!System.Text.Unicode.Utf8.IsValid(bytes.Span)) throw new Failure(Reason.InvalidReply);
            using var doc=JsonDocument.Parse(bytes,new JsonDocumentOptions{MaxDepth=16,AllowDuplicateProperties=false});
            var root=doc.RootElement;
            string Id(JsonElement obj,string key) {
                if(obj.ValueKind!=JsonValueKind.Object || !obj.TryGetProperty(key,out var val) || val.ValueKind!=JsonValueKind.String ||
                    val.GetString() is not {Length: >0 and <=128} id || !id.All(c=>char.IsAsciiLetterOrDigit(c)||c is '_' or '-'))
                    throw new Failure(Reason.InvalidReply);
                return id;
            }
            if(root.ValueKind!=JsonValueKind.Object || root.TryGetProperty("ErrorCode",out _) || !root.TryGetProperty("User",out var user)) throw new Failure(Reason.InvalidReply);
            string sid=Id(root,"ServerId"), uid=Id(user,"Id");
            void CheckScope(JsonElement obj){
                if(obj.ValueKind!=JsonValueKind.Object || (obj.TryGetProperty("ServerId",out _) && Id(obj,"ServerId")!=sid) ||
                    (obj.TryGetProperty("UserId",out _) && Id(obj,"UserId")!=uid)) throw new Failure(Reason.InvalidReply);
            }
            CheckScope(root); CheckScope(user);
            if(root.TryGetProperty("SessionInfo",out var session) && session.ValueKind!=JsonValueKind.Null) {
                CheckScope(session);
                if(session.TryGetProperty("DeviceId",out var echoed) &&
                    (echoed.ValueKind!=JsonValueKind.String || !echoed.ValueEquals(device))) throw new Failure(Reason.InvalidReply);
            }
            var r=new Utf8JsonReader(bytes.Span,new JsonReaderOptions{MaxDepth=16});
            while(r.Read()) {
                if(r.CurrentDepth!=1 || r.TokenType!=JsonTokenType.PropertyName || !r.ValueTextEquals("AccessToken"u8)) continue;
                if(!r.Read() || r.TokenType!=JsonTokenType.String || r.ValueSpan.Length is <1 or >1536) throw new Failure(Reason.InvalidReply);
                decoded=new byte[r.ValueSpan.Length];
                int n=r.CopyString(decoded);
                if(n is <1 or >256 || !SafeToken(decoded.AsSpan(0,n))) throw new Failure(Reason.InvalidReply);
                var value=decoded.AsSpan(0,n);
                if(ContainsSecret(sid,value) || ContainsSecret(uid,value)) throw new Failure(Reason.InvalidReply);
                return (new Handle(draftId,sid,uid,identity),value.ToArray());
            }
            throw new Failure(Reason.InvalidReply);
        }
        catch(Exception e) when(e is JsonException or InvalidOperationException) { throw new Failure(Reason.InvalidReply); }
        finally { if(decoded is not null) CryptographicOperations.ZeroMemory(decoded); }
    }
}
