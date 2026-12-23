using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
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
    // No production policy loader exists yet. Do not infer permission from an empty
    // native or legacy profile. Restricted profiles need both provider and local filters.
    internal enum TitlePolicy { Unknown, Restricted, VerifiedUnrestricted }
    internal sealed record PolicyLease(Handle Account,LibraryEntry Library,TitlePolicy State,CancellationToken Changed)
    {
        internal bool Allows => State==TitlePolicy.VerifiedUnrestricted && Changed.CanBeCanceled && !Changed.IsCancellationRequested;
    }
    // Capture while binding the actionable row, never when a delayed callback resumes.
    internal sealed class ItemIntent(ViewVisit visit,LibraryEntry library,object generation)
    {
        internal ViewVisit Visit {get;}=visit;
        internal LibraryEntry Library {get;}=library;
        internal object Generation {get;}=generation;
    }
    internal sealed class ItemBrowse(ViewVisit visit,LibraryEntry library,PolicyLease policy)
    {
        internal ViewVisit Visit {get;}=visit;
        internal Handle Account=>Visit.Account;
        internal LibraryEntry Library {get;}=library;
        internal PolicyLease Policy {get;}=policy;
    }
    internal sealed class ItemRow(string id,string title,string kind)
    {
        internal string Id {get;}=id;
        internal string Title {get;}=title;
        internal string Kind {get;}=kind;
        public override string ToString()=>"Authenticated catalog item";
    }
    internal sealed record ItemPage(int Start,int Total,bool HasMore,IReadOnlyList<ItemRow> Rows)
    { public override string ToString()=>"Authenticated catalog page"; }
    // Keep identity, not payload, for earlier pages. Rust bounds the complete session to
    // 100,000 IDs, each at most 256 UTF-8 bytes. Only the current page owns actionable rows.
    private object itemGeneration=new(); // not nullable: even start→end→start cannot resurrect an intent
    private ItemBrowse? browse;
    private CancellationTokenSource? itemRead;
    private int offset, observedTotal;
    private HashSet<string>? seenIds;
    private HashSet<ItemRow>? visibleItems;
    private void RetireItems()
    {
        itemGeneration=new();var old=itemRead;itemRead=null;browse=null;seenIds=null;visibleItems=null;old?.Cancel();
    }
    internal ItemIntent CaptureItems(ViewVisit visit,LibraryEntry library)
    {
        lock(gate) {
            if(!Owns(visit,library))throw new Failure(Reason.Changed);
            return new(visit,library,itemGeneration);
        }
    }
    internal ItemBrowse BeginItems(ItemIntent intent,PolicyLease? policy)
    {
        lock(gate) {
            var visit=intent.Visit;var library=intent.Library;
            if(!ReferenceEquals(intent.Generation,itemGeneration) || !Owns(visit,library))
                throw new Failure(Reason.Changed);
            if(policy?.Allows!=true || !ReferenceEquals(policy.Account,visit.Account) || !ReferenceEquals(policy.Library,library))
                throw new Failure(Reason.PolicyUnavailable);
            // No cancellation, offset reset, or publication change until every precondition passed.
            RetireItems();offset=0;observedTotal=-1;seenIds=new(StringComparer.Ordinal);
            return browse=new(visit,library,policy);
        }
    }
    internal bool Owns(ItemBrowse selection,ItemRow item)
    {
        lock(gate)return ReferenceEquals(browse,selection) && selection.Policy.Allows &&
            Owns(selection.Visit,selection.Library) && visibleItems?.Contains(item)==true;
    }
    internal void EndItems(ItemBrowse selection)
    { lock(gate)if(ReferenceEquals(browse,selection))RetireItems(); }

    [DllImport("viora_core",EntryPoint="viora_items_target_v1",ExactSpelling=true,CallingConvention=CallingConvention.Cdecl)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static extern int ItemTarget(int provider,byte[] prefix,uint prefixLength,byte[] user,uint userLength,
        byte[] library,uint libraryLength,int start,[Out]byte[] buffer,uint capacity);
    [DllImport("viora_core",EntryPoint="viora_catalog_page_v1",ExactSpelling=true,CallingConvention=CallingConvention.Cdecl)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static extern int NextPage(int status,int start,int expected,int total,int count);

    private static Uri ItemUri(DraftProvider provider,DraftLine saved,ItemBrowse b,int start)
    {
        var (origin,prefix)=DraftAddress.Parse(saved.Address);
        if(origin.Scheme!=Uri.UriSchemeHttps)throw new Failure(Reason.HttpsRequired);
        byte[] p=Encoding.ASCII.GetBytes(prefix), user=Utf8.GetBytes(b.Account.UserId), id=Utf8.GetBytes(b.Library.Id), output=new byte[8192];
        int n=ItemTarget((int)provider,p,(uint)p.Length,user,(uint)user.Length,id,(uint)id.Length,start,output,(uint)output.Length);
        if(n<=0 || n>output.Length)throw new Failure(Reason.InvalidInput);
        string raw=Encoding.ASCII.GetString(output,0,n);
        if(!raw.StartsWith('/') || raw.StartsWith("//",StringComparison.Ordinal) || !Uri.TryCreate(origin,raw,out var uri) ||
            uri.Scheme!=origin.Scheme || uri.Authority!=origin.Authority || uri.UserInfo.Length!=0 || uri.Fragment.Length!=0 ||
            uri.Query.Length==0 || uri.PathAndQuery!=raw)throw new Failure(Reason.InvalidInput);
        return uri;
    }
    internal async Task<ItemPage> ReadNextItemsAsync(ItemBrowse selection,CancellationToken cancel)
    {
        CancellationTokenSource read;
        ProviderDraft draft;DraftLine line;byte[] token;int start,expected;
        void Current(){
            if(cancel.IsCancellationRequested)throw new Failure(Reason.Cancelled);
            if(!ReferenceEquals(browse,selection) || !Owns(selection.Visit,selection.Library))throw new Failure(Reason.Changed);
            if(!selection.Policy.Allows)throw new Failure(Reason.PolicyUnavailable);
        }
        lock(gate) {
            Current();
            if(itemRead is not null)throw new Failure(Reason.Busy);
            if(offset<0)throw new Failure(Reason.EndOfList);
            draft=owner!;line=source!;start=offset;expected=observedTotal;
            token=(byte[])secret!.Clone();
            itemRead=read=CancellationTokenSource.CreateLinkedTokenSource(cancel,selection.Policy.Changed);
        }
        bool success=false;
        async Task Saved(CancellationToken stop){
            bool ok=await Task.Run(()=>StillSaved(draft,line),stop).ConfigureAwait(false);
            lock(gate){Current();if(!ok){Clear();throw new Failure(Reason.Changed);}}
        }
        try {
            using var deadline=CancellationTokenSource.CreateLinkedTokenSource(read.Token);
            deadline.CancelAfter(TimeSpan.FromSeconds(6));
            await Saved(deadline.Token).ConfigureAwait(false);
            var target=ItemUri(draft.Provider,line,selection,start);
            var page=await ReadBounded(selection.Account,draft.Provider,token,target,1024*1024,
                bytes=>DecodePage(bytes,selection,start,expected,token),async ()=>{
                    await Saved(deadline.Token).ConfigureAwait(false);
                    lock(gate){Current();itemRead=null;Clear();}
                },deadline.Token).ConfigureAwait(false);
            await Saved(deadline.Token).ConfigureAwait(false);
            lock(gate){
                Current();deadline.Token.ThrowIfCancellationRequested();
                if(page.Rows.Any(row=>!seenIds!.Add(row.Id)))throw new Failure(Reason.InvalidReply);
                observedTotal=page.Total;offset=page.HasMore?checked(start+page.Rows.Count):-1;
                visibleItems=new(page.Rows);success=true;return page;
            }
        }
        catch(Failure) when(cancel.IsCancellationRequested){throw new Failure(Reason.Cancelled);}
        catch(Failure) when(!selection.Policy.Allows){throw new Failure(Reason.PolicyUnavailable);}
        catch(Failure) when(read.IsCancellationRequested){throw new Failure(Reason.Changed);}
        catch(OperationCanceledException){throw new Failure(cancel.IsCancellationRequested?Reason.Cancelled:
            !selection.Policy.Allows?Reason.PolicyUnavailable:read.IsCancellationRequested?Reason.Changed:Reason.Timeout);}
        catch(InvalidServerAddress){throw new Failure(Reason.InvalidInput);}
        catch(Exception ex) when(ex is DllNotFoundException or BadImageFormatException or EntryPointNotFoundException){throw new Failure(Reason.MissingCore);}
        catch(HttpRequestException ex) when(ex.HttpRequestError==HttpRequestError.SecureConnectionError){throw new Failure(Reason.Untrusted);}
        catch(HttpRequestException){throw new Failure(Reason.Unavailable);}
        catch(IOException){throw new Failure(Reason.Unavailable);}
        finally {
            CryptographicOperations.ZeroMemory(token);
            lock(gate){
                if(ReferenceEquals(itemRead,read)){itemRead=null;if(!success)RetireItems();}
                read.Dispose();
            }
        }
    }
    private static ItemPage DecodePage(ReadOnlyMemory<byte> bytes,ItemBrowse b,int start,int expected,byte[] token)
    {
        try {
            if(!System.Text.Unicode.Utf8.IsValid(bytes.Span))throw new Failure(Reason.InvalidReply);
            using var doc=JsonDocument.Parse(bytes,new JsonDocumentOptions{MaxDepth=24,AllowDuplicateProperties=false});
            var root=doc.RootElement;
            void Echo(JsonElement o,string key,string exact){
                if(o.TryGetProperty(key,out var v) && (v.ValueKind!=JsonValueKind.String || !v.ValueEquals(exact)))throw new Failure(Reason.InvalidReply);
            }
            void Scope(JsonElement o){
                if(o.ValueKind!=JsonValueKind.Object)throw new Failure(Reason.InvalidReply);
                Echo(o,"ServerId",b.Account.ServerId);Echo(o,"UserId",b.Account.UserId);Echo(o,"LibraryId",b.Library.Id);
            }
            int Number(string key){
                if(!root.TryGetProperty(key,out var x)||!x.TryGetInt32(out int n))throw new Failure(Reason.InvalidReply);return n;
            }
            string Field(JsonElement o,string key,int max){
                if(!o.TryGetProperty(key,out var value) || value.ValueKind!=JsonValueKind.String || value.GetString() is not {Length:>0} s ||
                    s.Length>max || Utf8.GetByteCount(s)>max || s.Any(char.IsControl) || string.IsNullOrWhiteSpace(s) || ContainsSecret(s,token))
                    throw new Failure(Reason.InvalidReply);return s;
            }
            Scope(root);Echo(root,"ParentId",b.Library.Id);
            if(root.TryGetProperty("ErrorCode",out _) || Number("StartIndex")!=start || !root.TryGetProperty("Items",out var items) ||
                items.ValueKind!=JsonValueKind.Array)throw new Failure(Reason.InvalidReply);
            int total=Number("TotalRecordCount"),count=items.GetArrayLength(),next=NextPage(200,start,expected,total,count);
            if(next<0 || next!=0 && next!=start+count)throw new Failure(Reason.InvalidReply);
            var rows=new List<ItemRow>(count);
            foreach(var row in items.EnumerateArray()){
                Scope(row);
                string id=Field(row,"Id",256),kind=Field(row,"Type",16);
                if(id.Trim()!=id || kind is not ("Movie" or "Series"))throw new Failure(Reason.InvalidReply);
                Echo(row,"ItemId",id);
                // Recursive query: a row's direct ParentId may be a real subfolder,
                // not the selected library. Don't confuse that with a response-level ParentId.
                if(row.TryGetProperty("UserData",out var data) && data.ValueKind!=JsonValueKind.Null){Scope(data);Echo(data,"ItemId",id);}
                rows.Add(new(id,Field(row,"Name",1024),kind));
            }
            return new(start,total,next>0,rows.AsReadOnly());
        }catch(Exception e) when(e is JsonException or InvalidOperationException or EncoderFallbackException){throw new Failure(Reason.InvalidReply);}
    }
}
