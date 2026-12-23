using System;
using System.IO;
using System.Linq;
using System.Text;

namespace Viora.WinUI;

internal sealed record DraftLine(string Name, string Address)
{
    public override string ToString() => "Primary server line";
}

internal sealed partial class ProviderDraftStore
{
    // The existing VPD1 index and its lock are unchanged. Older previews can still
    // open/edit it. A line is attached to the stable draft GUID, never a row or label.
    // Each edit replaces exactly one file. Never store accounts, tokens or URL queries.
    private string LinePath(ProviderDraft draft) => IndexPath + "." + draft.Id.ToString("N") + ".line";
    private static string Header(ProviderDraft draft) => $"VPL1 {draft.Id:N} {(int)draft.Provider}";
    private const int MaxLineBytes = 4096;

    internal static DraftLine NormalizeLine(string name, string address)
    {
        name = name.Trim();
        if (name.Length == 0) name = "主线路";
        if (name.Any(char.IsControl) || Utf8.GetByteCount(name) > 128)
            throw new ArgumentException("Invalid primary line name.");
        var (origin, prefix) = DraftAddress.Parse(address.Trim());
        return new(name, origin.GetLeftPart(UriPartial.Authority) + prefix);
    }

    private DraftLine? ReadLineFile(ProviderDraft draft)
    {
        FileStream stream;
        try
        {
            string target = LinePath(draft);
            if ((File.GetAttributes(target) & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0)
                throw new InvalidDataException("Primary line is not a regular file.");
            stream = File.Open(target, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
        using (stream)
        {
            if (stream.Length is <= 0 or > MaxLineBytes) throw new InvalidDataException("Invalid primary line length.");
            byte[] bytes = new byte[(int)stream.Length];
            stream.ReadExactly(bytes);
            if (stream.ReadByte() != -1) throw new InvalidDataException("Trailing primary line data.");
            try
            {
                string[] fields = Utf8.GetString(bytes).Split('\n');
                if (draft.Provider is not (DraftProvider.Emby or DraftProvider.Jellyfin) ||
                    fields.Length != 3 || fields[0] != Header(draft)) throw new InvalidDataException("Wrong primary line owner or format.");
                var line = NormalizeLine(fields[1], fields[2]);
                if (line.Name != fields[1] || line.Address != fields[2]) throw new InvalidDataException("Noncanonical primary line.");
                return line;
            }
            catch (ArgumentException error) { throw new InvalidDataException("Invalid primary line.", error); }
        }
    }

    private void RequireOwnedLine(ProviderDraft draft)
    {
        if (draft.Provider is not (DraftProvider.Emby or DraftProvider.Jellyfin))
            throw new ArgumentException("Unsupported provider.");
        if (!Read().Contains(draft)) throw new IOException("Draft has changed.");
    }

    public DraftLine? ReadLine(ProviderDraft draft)
    {
        using var gate = File.Open(IndexPath + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        RequireOwnedLine(draft);
        return ReadLineFile(draft);
    }

    public void SaveLine(ProviderDraft draft, DraftLine? expected, DraftLine? desired)
    {
        var next = desired is null ? null : NormalizeLine(desired.Name, desired.Address);
        using var gate = File.Open(IndexPath + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        RequireOwnedLine(draft);
        var previous = ReadLineFile(draft);
        if (previous != expected) throw new IOException("Primary line has changed.");
        if (previous == next) return;
        string target = LinePath(draft);
        if (next is null) { File.Delete(target); return; }
        byte[] data = Utf8.GetBytes(Header(draft) + "\n" + next.Name + "\n" + next.Address);
        string tmp = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var file = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            { file.Write(data); file.Flush(flushToDisk: true); }
            File.Move(tmp, target, overwrite: true);
        }
        finally { if (File.Exists(tmp)) File.Delete(tmp); }
    }
}
