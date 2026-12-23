using System;
using System.IO;

namespace Viora.WinUI;

internal sealed partial class ProviderDraftStore
{
    // The only durable authentication metadata: a non-secret random installation UUID.
    // Existing VPD1 and VPL1 are not migrated. Never store a username, password or token.
    internal Guid InstallIdFor(ProviderDraft draft, DraftLine saved)
    {
        using var gate=File.Open(IndexPath+".lock",FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.None);
        RequireOwnedLine(draft);
        if(ReadLineFile(draft)!=saved) throw new IOException("Saved source changed.");
        string path=IndexPath+".client-id";
        try {
            if((File.GetAttributes(path)&(FileAttributes.ReparsePoint|FileAttributes.Directory))!=0)
                throw new InvalidDataException("Invalid installation identity.");
            using var f=File.Open(path,FileMode.Open,FileAccess.Read,FileShare.Read);
            Span<byte> data=stackalloc byte[20]; f.ReadExactly(data);
            if(f.ReadByte()!=-1 || !data[..4].SequenceEqual("VSI1"u8) || new Guid(data[4..])==Guid.Empty)
                throw new InvalidDataException("Invalid installation identity.");
            return new Guid(data[4..]);
        } catch(FileNotFoundException) { /* create only a missing identity, never replace a broken one */ }
        var id=Guid.NewGuid();
        string tmp=path+"."+Guid.NewGuid().ToString("N")+".tmp";
        using(var f=File.Open(tmp,FileMode.CreateNew,FileAccess.Write,FileShare.None))
        {
            try { f.Write("VSI1"u8); f.Write(id.ToByteArray()); f.Flush(true); }
            catch { f.Dispose(); File.Delete(tmp); throw; }
        }
        try { File.Move(tmp,path,false); }
        finally { if(File.Exists(tmp)) File.Delete(tmp); }
        return id;
    }
}
