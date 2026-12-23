// Synthetic acceptance adapter ONLY. Viora.Native.Windows.csproj excludes tests/**.
// This object grants no permission and has no production caller. It exercises the exact
// exported C ABI, authenticated loopback HTTP stack and raw-page bookkeeping together.
using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;

namespace Viora.WinUI;

internal sealed partial class NativeSavedAccount
{
    internal sealed class RestrictedFixtureCursor(NativeSavedAccount host, ViewVisit visit, LibraryEntry library,
        int age, int block, CancellationToken revoked)
    {
        private int start, total = -1;
        private bool retired, busy;
        private readonly HashSet<string> seen = new(StringComparer.Ordinal);
        internal int RawNext => start;

        [DllImport("viora_core", EntryPoint="viora_restricted_items_target_v1", ExactSpelling=true, CallingConvention=CallingConvention.Cdecl)]
        private static extern int Target(uint version,int provider,byte[] prefix,uint plen,byte[] user,uint ulen,
            byte[] lib,uint llen,int offset,int age,[Out]byte[] target,uint capacity);
        [DllImport("viora_core", EntryPoint="viora_restricted_page_v1", ExactSpelling=true, CallingConvention=CallingConvention.Cdecl)]
        private static extern int Filter(uint version,int age,int block,int start,int expected,int total,int count,
            byte[] packed,uint bytes,[Out]byte[] record,uint capacity);
        private void CheckScope() {
            if(age is not (7 or 12 or 16) || block is not (0 or 1) || !revoked.CanBeCanceled || revoked.IsCancellationRequested)
                throw new Failure(Reason.PolicyUnavailable);
            if(retired || !host.Owns(visit,library))throw new Failure(Reason.Changed);
        }
        internal async Task<string[]> Read()
        {
            // Only the exact already-saved synthetic loopback login may be used by this fixture.
            var (origin,prefix)=DraftAddress.Parse(visit.Line.Address);
            if(origin.Scheme!="https" || origin.Host!="127.0.0.1")throw new Failure(Reason.InvalidInput);
            byte[] token;int offset,expected;
            lock(host.gate) {
                CheckScope();if(busy)throw new Failure(Reason.Busy);if(start<0)throw new Failure(Reason.EndOfList);
                if(!host.StillSaved(visit.Draft,visit.Line))throw new Failure(Reason.Changed);
                token=(byte[])host.secret!.Clone();offset=start;expected=total;busy=true;
            }
            var keep=false;
            try {
                byte[] p=System.Text.Encoding.ASCII.GetBytes(prefix),user=Utf8.GetBytes(visit.Account.UserId),id=Utf8.GetBytes(library.Id),buf=new byte[8192];
                int n=Target(1,(int)visit.Draft.Provider,p,(uint)p.Length,user,(uint)user.Length,id,(uint)id.Length,offset,age,buf,(uint)buf.Length);
                if(n<=0 || n>buf.Length)throw new Failure(Reason.InvalidInput);
                var raw=System.Text.Encoding.ASCII.GetString(buf,0,n);
                if(!raw.StartsWith('/') || raw.StartsWith("//") || !Uri.TryCreate(origin,raw,out var target) ||
                    target.Authority!=origin.Authority || target.Scheme!=origin.Scheme || target.PathAndQuery!=raw || target.UserInfo!="" || target.Fragment!="")
                    throw new Failure(Reason.InvalidInput);
                using var budget=CancellationTokenSource.CreateLinkedTokenSource(revoked);
                budget.CancelAfter(TimeSpan.FromSeconds(6));
                Task<(int Reported,int Next,List<string> All,List<string> Allowed)> fetch;
                lock(host.gate) {
                    CheckScope();
                    fetch=ReadBounded(visit.Account,visit.Draft.Provider,token,target,1024*1024,
                        b=>Stage(b,offset,expected),()=>Task.CompletedTask,budget.Token);
                }
                var result=await fetch.ConfigureAwait(false);
                lock(host.gate) {
                    CheckScope();budget.Token.ThrowIfCancellationRequested();
                    if(!host.StillSaved(visit.Draft,visit.Line))throw new Failure(Reason.Changed);
                    if(result.All.Any(seen.Contains))throw new Failure(Reason.InvalidReply);
                    foreach(var entry in result.All)seen.Add(entry);
                    total=result.Reported;start=result.Next;keep=true;
                    return result.Allowed.ToArray();
                }
            } catch(OperationCanceledException){throw new Failure(revoked.IsCancellationRequested?Reason.PolicyUnavailable:Reason.Timeout);}
            finally {
                CryptographicOperations.ZeroMemory(token);
                lock(host.gate){busy=false;if(!keep)retired=true;}
            }
        }
        private (int Reported,int Next,List<string> All,List<string> Allowed) Stage(ReadOnlyMemory<byte> data,int offset,int expected)
        {
            try {
                if(!System.Text.Unicode.Utf8.IsValid(data.Span))throw new Failure(Reason.InvalidReply);
                using var doc=JsonDocument.Parse(data,new JsonDocumentOptions{MaxDepth=24,AllowDuplicateProperties=false});
                var root=doc.RootElement;
                if(root.GetProperty("StartIndex").GetInt32()!=offset || root.GetProperty("ParentId").GetString()!=library.Id ||
                    root.GetProperty("UserId").GetString()!=visit.Account.UserId || root.GetProperty("ServerId").GetString()!=visit.Account.ServerId)
                    throw new Failure(Reason.InvalidReply);
                int reported=root.GetProperty("TotalRecordCount").GetInt32();var items=root.GetProperty("Items");int count=items.GetArrayLength();
                if(count>100)throw new Failure(Reason.InvalidReply);
                var all=new List<string>(count);var distinct=new HashSet<string>(StringComparer.Ordinal);using var ratings=new MemoryStream();
                foreach(var item in items.EnumerateArray()){
                    var id=item.GetProperty("Id").GetString();
                    if(string.IsNullOrWhiteSpace(id)||id.Trim()!=id||Utf8.GetByteCount(id)>256||id.Any(char.IsControl)||!distinct.Add(id) ||
                        item.GetProperty("Type").GetString() is not ("Movie" or "Series"))throw new Failure(Reason.InvalidReply);
                    all.Add(id);byte[]? bytes=null;bool sawRating=false;
                    foreach(var pair in item.EnumerateObject()) {
                        // Reject case-confusable rating properties rather than treating a typo as absent.
                        if(!pair.Name.Equals("OfficialRating",StringComparison.OrdinalIgnoreCase))continue;
                        if(pair.Name!="OfficialRating" || sawRating)throw new Failure(Reason.InvalidReply);
                        sawRating=true;
                        if(pair.Value.ValueKind==JsonValueKind.Null)continue;
                        if(pair.Value.ValueKind!=JsonValueKind.String)throw new Failure(Reason.InvalidReply);
                        var rating=pair.Value.GetString()!;
                        if(Utf8.GetByteCount(rating)>256)throw new Failure(Reason.InvalidReply);
                        bytes=Utf8.GetBytes(rating);
                    }
                    // This fixture contract requires an explicit property, including for null.
                    if(!sawRating)throw new Failure(Reason.InvalidReply);
                    int len=bytes?.Length??65535;
                    ratings.WriteByte((byte)len);ratings.WriteByte((byte)(len>>8));
                    if(bytes is not null)ratings.Write(bytes);
                }
                byte[] packed=ratings.ToArray(),rec=new byte[24];
                if(Filter(1,age,block,offset,expected,reported,count,packed,(uint)packed.Length,rec,24)!=24 ||
                   BinaryPrimitives.ReadUInt32LittleEndian(rec)!=1)throw new Failure(Reason.InvalidReply);
                int next=BinaryPrimitives.ReadInt32LittleEndian(rec.AsSpan(4));
                var allow=all.Where((x,i)=>(rec[8+i/8]&(1<<(i%8)))!=0).ToList();
                return(reported,next,all,allow);
            }catch(Exception e) when(e is JsonException or InvalidOperationException or KeyNotFoundException or FormatException
                                    or System.Text.EncoderFallbackException){throw new Failure(Reason.InvalidReply);}
        }
    }
}
