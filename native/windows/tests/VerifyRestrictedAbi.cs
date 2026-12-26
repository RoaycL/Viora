#!/usr/bin/env dotnet
// Run against the exact built Rust DLL/.so, independent of the application UI.
using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text;
if(args.Length!=1 || !Path.IsPathFullyQualified(args[0]))throw new ArgumentException("Expected exact library path");
var h=NativeLibrary.Load(args[0]);
try {
    var version=Marshal.GetDelegateForFunctionPointer<Abi>(NativeLibrary.GetExport(h,"viora_abi_version"));
    var target=Marshal.GetDelegateForFunctionPointer<Route>(NativeLibrary.GetExport(h,"viora_restricted_items_target_v1"));
    var page=Marshal.GetDelegateForFunctionPointer<Page>(NativeLibrary.GetExport(h,"viora_restricted_page_v1"));
    if(version()!=1)throw new InvalidDataException("ABI version");
    var path=new byte[1024];
    foreach(int provider in new[]{1,2})foreach(var pair in new[]{(7,"G"),(12,"PG"),(16,"PG-13")}) {
        int n=target(1,provider,"/p"u8.ToArray(),2,"u"u8.ToArray(),1,"L"u8.ToArray(),1,0,pair.Item1,path,(uint)path.Length);
        if(n<=0 || !Encoding.ASCII.GetString(path,0,n).EndsWith("&MaxOfficialRating="+pair.Item2,StringComparison.Ordinal))throw new InvalidDataException("Missing cap");
    }
    Array.Fill(path,(byte)0xce);
    if(target(0,1,Array.Empty<byte>(),0,"u"u8.ToArray(),1,"L"u8.ToArray(),1,0,7,path,1024)!=-1 || path.Any(x=>x!=0))
        throw new InvalidDataException("Old bytes exposed after version mismatch");
    var result=new byte[24];byte[] raw={1,0,82,255,255}; // R, absent
    if(page(1,12,1,0,-1,5,2,raw,4+1,result,24)!=24 || BinaryPrimitives.ReadUInt32LittleEndian(result)!=1 ||
       BinaryPrimitives.ReadInt32LittleEndian(result.AsSpan(4))!=2 || result.Skip(8).Any(x=>x!=0))
        throw new InvalidDataException("Filtered raw continuation");
    if(page(2,12,1,0,-1,5,2,raw,5,result,24)!=-1 || result.Any(x=>x!=0))throw new InvalidDataException("Bad version did not clear result");
    static byte[] Encoded(params string?[] labels){
        using var packed=new MemoryStream();
        foreach(var label in labels){
            var bytes=label is null?null:Encoding.UTF8.GetBytes(label);
            int count=bytes?.Length??65535;
            packed.WriteByte((byte)count);packed.WriteByte((byte)(count>>8));
            if(bytes is not null)packed.Write(bytes);
        }
        return packed.ToArray();
    }
    var known=Encoded(null," ","nR","TV-MA-L","未识别","ＮＲ","Us-G","US-TV-MA-L","notrated");
    foreach(int flag in new[]{0,1}){
        if(page(1,12,flag,0,-1,9,9,known,(uint)known.Length,result,24)!=24 ||
            BinaryPrimitives.ReadInt32LittleEndian(result.AsSpan(4))!=-1 ||
            BinaryPrimitives.ReadUInt64LittleEndian(result.AsSpan(8))!=(flag==0?327UL:64UL) ||
            BinaryPrimitives.ReadUInt64LittleEndian(result.AsSpan(16))!=0)throw new InvalidDataException("Unknown is not unrated");
        foreach(var invalid in new[]{"TV-MA 2","FSK-2","FSK-00+","DE-FSK-07+"}){
            var mixed=Encoded("G",invalid);
            if(page(1,12,flag,0,-1,2,2,mixed,(uint)mixed.Length,result,24)!=-1 || result.Any(x=>x!=0))
                throw new InvalidDataException("Malformed rating leaves no visible rows");
        }
    }
    Console.WriteLine("RESTRICTED_ABI_PASS: real library, strict version and cap, raw continuation, erased failure buffer, unknown never treated as unrated");
} finally {NativeLibrary.Free(h);}
[UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate uint Abi();
[UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int Route(uint v,int provider,byte[] p,uint plen,byte[] u,uint ulen,byte[] lib,uint llen,int offset,int age,[Out]byte[] output,uint cap);
[UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int Page(uint v,int age,int block,int start,int expected,int total,int count,byte[] b,uint bytes,[Out]byte[] output,uint capacity);
