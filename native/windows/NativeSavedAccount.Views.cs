using System;
using System.Collections.Generic;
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

internal sealed partial class NativeSavedAccount
{
    internal sealed class LibraryEntry(string id,string name,string? kind)
    {
        // Opaque service identity, not a display title or reusable global library ID.
        internal string Id { get; } = id;
        internal string Name { get; } = name;
        internal string? Kind { get; } = kind;
        public override string ToString() => "Authenticated library entry";
    }
    private const int MaxViewsBytes=256*1024, MaxViews=100;
    // An authenticated account may outlive several separate browser dialogs.
    internal sealed class ViewVisit(Handle account,ProviderDraft draft,DraftLine line)
    {
        internal Handle Account {get;}=account;
        internal ProviderDraft Draft {get;}=draft;
        internal DraftLine Line {get;}=line;
    }
    private ViewVisit? view;
    private CancellationTokenSource? listing;
    private HashSet<LibraryEntry>? published;
    private void CancelListing() // full account retirement or exact visit close
    {
        view=null;CancelViewRead();
    }
    private void CancelViewRead() // a refresh keeps the same visit, but not its old rows
    {
        RetireItems();
        var old=listing;listing=null;published=null;old?.Cancel();
    }
    internal ViewVisit OpenViews(Handle account,ProviderDraft draft,DraftLine line)
    {
        lock(gate) {
            if(disposed || !ReferenceEquals(current,account) || owner!=draft || source!=line || secret is null)
                throw new Failure(Reason.Changed);
            if(view is not null)throw new Failure(Reason.Busy);
            return view=new(account,draft,line);
        }
    }
    internal void LeaveViews(ViewVisit visit)
    {
        lock(gate)if(ReferenceEquals(view,visit))CancelListing();
    }
    internal bool Owns(ViewVisit visit,LibraryEntry entry)
    {
        lock(gate)return !disposed && ReferenceEquals(view,visit) && ReferenceEquals(visit.Account,current) &&
            published?.Contains(entry)==true;
    }
    internal async Task<IReadOnlyList<LibraryEntry>> ViewsAsync(ViewVisit visit,CancellationToken cancel)
    {
        var account=visit.Account;var draft=visit.Draft;var saved=visit.Line;
        CancellationTokenSource query;
        byte[] token;
        lock(gate) {
            if(cancel.IsCancellationRequested)throw new Failure(Reason.Cancelled);
            if(disposed || !ReferenceEquals(view,visit) || !ReferenceEquals(account,current) || owner!=draft || source!=saved || secret is null) throw new Failure(Reason.Changed);
            CancelViewRead();
            listing=query=CancellationTokenSource.CreateLinkedTokenSource(cancel);
            token=(byte[])secret.Clone();
        }
        void RequireCurrent()
        {
            if(cancel.IsCancellationRequested)throw new Failure(Reason.Cancelled);
            if(disposed || !ReferenceEquals(view,visit) || !ReferenceEquals(account,current) || !ReferenceEquals(listing,query) || query.IsCancellationRequested)throw new Failure(Reason.Changed);
        }
        async Task CheckSaved(CancellationToken stop)
        {
            bool matches=await Task.Run(()=>StillSaved(draft,saved),stop).ConfigureAwait(false);
            lock(gate){RequireCurrent();if(!matches){Clear();throw new Failure(Reason.Changed);}}
        }
        try {
            using var deadline=CancellationTokenSource.CreateLinkedTokenSource(query.Token);
            deadline.CancelAfter(TimeSpan.FromSeconds(6));
            await CheckSaved(deadline.Token).ConfigureAwait(false);
            var target=PlannedTarget(draft.Provider,saved,account.UserId);
            var rows=await ReadBounded(account,draft.Provider,token,target,MaxViewsBytes,
                bytes=>ReadViews(bytes,account,token),async ()=>{
                    await CheckSaved(deadline.Token).ConfigureAwait(false);
                    lock(gate){RequireCurrent();listing=null;Clear();}
                },deadline.Token).ConfigureAwait(false);
            await CheckSaved(deadline.Token).ConfigureAwait(false);
            lock(gate){deadline.Token.ThrowIfCancellationRequested();RequireCurrent();published=new(rows);return rows.AsReadOnly();}
        }
        catch(Failure) when(cancel.IsCancellationRequested){throw new Failure(Reason.Cancelled);}
        catch(Failure) when(query.IsCancellationRequested){throw new Failure(Reason.Changed);}
        catch(OperationCanceledException){throw new Failure(cancel.IsCancellationRequested?Reason.Cancelled:query.IsCancellationRequested?Reason.Changed:Reason.Timeout);}
        catch(InvalidServerAddress){throw new Failure(Reason.InvalidInput);}
        catch(Exception e) when(e is DllNotFoundException or BadImageFormatException or EntryPointNotFoundException){throw new Failure(Reason.MissingCore);}
        catch(HttpRequestException e) when(e.HttpRequestError==HttpRequestError.SecureConnectionError){throw new Failure(Reason.Untrusted);}
        catch(HttpRequestException){throw new Failure(Reason.Unavailable);}
        catch(IOException){throw new Failure(Reason.Unavailable);}
        finally {
            CryptographicOperations.ZeroMemory(token);
            lock(gate){if(ReferenceEquals(listing,query))listing=null;query.Dispose();}
        }
    }

    // One bounded authenticated GET; all status handling stays outside JSON parsing.
    // The caller alone may retire its still-current generation after an auth denial.
    private static async Task<T> ReadBounded<T>(Handle account,DraftProvider provider,byte[] token,Uri target,int maxBytes,
        Func<ReadOnlyMemory<byte>,T> decode,Func<Task> denied,CancellationToken deadline)
    {
        byte[]? body=null;
        try {
            using var req=new HttpRequestMessage(HttpMethod.Get,target){Version=HttpVersion.Version11,VersionPolicy=HttpVersionPolicy.RequestVersionExact};
            req.Headers.ConnectionClose=true;req.Headers.Accept.ParseAdd("application/json");
            // HttpClient requires header strings. These request-scoped values are not persisted,
            // returned in row handles, or included in logs/errors.
            var bearer=Encoding.ASCII.GetString(token);
            if(provider==DraftProvider.Emby){
                req.Headers.Add("X-Emby-Authorization",account.ClientIdentity);req.Headers.Add("X-Emby-Token",bearer);
            }else req.Headers.Add("Authorization",account.ClientIdentity+", Token=\""+bearer+"\"");
            deadline.ThrowIfCancellationRequested();
            using var res=await Http.SendAsync(req,HttpCompletionOption.ResponseHeadersRead,deadline).ConfigureAwait(false);
            deadline.ThrowIfCancellationRequested();
            int status=(int)res.StatusCode;
            if(status is 401 or 403){await denied().ConfigureAwait(false);throw new Failure(Reason.Rejected);}
            if(status is >=300 and <=399)throw new Failure(Reason.Redirect);
            if(status!=200)throw new Failure(Reason.Unavailable);
            var h=res.Content.Headers;
            if((h.ContentLength is long length && (length<=0 || length>maxBytes)) || !string.Equals(h.ContentType?.MediaType,"application/json",StringComparison.OrdinalIgnoreCase) ||
                (h.ContentType?.CharSet is string cs && !cs.Trim('"').Equals("utf-8",StringComparison.OrdinalIgnoreCase)) ||
                h.ContentEncoding.Any(x=>!x.Equals("identity",StringComparison.OrdinalIgnoreCase)))throw new Failure(Reason.InvalidReply);
            using var stream=await res.Content.ReadAsStreamAsync(deadline).ConfigureAwait(false);
            body=new byte[maxBytes+1];int read=await stream.ReadAtLeastAsync(body,body.Length,false,deadline).ConfigureAwait(false);
            if(read>maxBytes || (h.ContentLength is long declared && read!=declared))throw new Failure(Reason.InvalidReply);
            return decode(body.AsMemory(0,read));
        } finally { if(body is not null)CryptographicOperations.ZeroMemory(body); }
    }

    private static List<LibraryEntry> ReadViews(ReadOnlyMemory<byte> bytes,Handle account,byte[] token)
    {
        try {
            if(!System.Text.Unicode.Utf8.IsValid(bytes.Span))throw new Failure(Reason.InvalidReply);
            using var doc=JsonDocument.Parse(bytes,new JsonDocumentOptions{MaxDepth=16,AllowDuplicateProperties=false});
            var root=doc.RootElement;
            void Scope(JsonElement obj)
            {
                if(obj.ValueKind!=JsonValueKind.Object ||
                    (obj.TryGetProperty("ServerId",out var s) && (s.ValueKind!=JsonValueKind.String || !s.ValueEquals(account.ServerId))) ||
                    (obj.TryGetProperty("UserId",out var u) && (u.ValueKind!=JsonValueKind.String || !u.ValueEquals(account.UserId))))throw new Failure(Reason.InvalidReply);
            }
            Scope(root);
            if(root.TryGetProperty("ErrorCode",out _) || !root.TryGetProperty("Items",out var items) || items.ValueKind!=JsonValueKind.Array)throw new Failure(Reason.InvalidReply);
            int count=items.GetArrayLength();
            if(count>MaxViews || (root.TryGetProperty("TotalRecordCount",out var total)&&(!total.TryGetInt32(out var n)||n!=count)) ||
                (root.TryGetProperty("StartIndex",out var offset)&&(!offset.TryGetInt32(out var start)||start!=0)))throw new Failure(Reason.InvalidReply);
            var ids=new HashSet<string>(StringComparer.Ordinal);var result=new List<LibraryEntry>(count);
            string Field(JsonElement row,string key,int cap)
            {
                if(!row.TryGetProperty(key,out var val)||val.ValueKind!=JsonValueKind.String||val.GetString() is not {Length:>0} text||
                    text.Length>cap||Utf8.GetByteCount(text)>cap||text.Any(char.IsControl)||string.IsNullOrWhiteSpace(text)||ContainsSecret(text,token))throw new Failure(Reason.InvalidReply);
                return text;
            }
            foreach(var row in items.EnumerateArray()){
                Scope(row);
                if(row.TryGetProperty("UserData",out var data)&&data.ValueKind!=JsonValueKind.Null)Scope(data);
                string id=Field(row,"Id",256);
                if(id.Trim()!=id || !ids.Add(id))throw new Failure(Reason.InvalidReply);
                string? kind=row.TryGetProperty("CollectionType",out var k)&&k.ValueKind!=JsonValueKind.Null?Field(row,"CollectionType",64):null;
                if(kind is not (null or "movies" or "tvshows" or "mixed" or "homevideos" or "boxsets"))continue;
                result.Add(new(id,Field(row,"Name",1024),kind));
            }
            return result;
        }catch(Exception e) when(e is JsonException or InvalidOperationException or EncoderFallbackException){throw new Failure(Reason.InvalidReply);}
    }
}
