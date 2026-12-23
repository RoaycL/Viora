using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;

namespace Viora.WinUI;

internal enum DraftProvider { Emby = 1, Jellyfin = 2, Plex = 3, FnOs = 4 }

internal sealed record ProviderDraft(Guid Id, DraftProvider Provider, string Label);

// Separate native-only file: identity, provider, display name. No accounts,
// addresses, routes, or legacy config fields are accepted by this store.
internal sealed partial class ProviderDraftStore(string path)
{
    private string IndexPath => path;
    public const int Capacity = 32;
    private const int MaxBytes = 5 + Capacity * (16 + 1 + 2 + 256);
    private static readonly UTF8Encoding Utf8 = new(false, true);

    public static ProviderDraftStore ForNative() => new(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Viora.Native.Windows", "ServerDrafts", "drafts-v1.bin"));

    [DllImport("viora_core", EntryPoint = "viora_provider_draft_v1", ExactSpelling = true,
        CallingConvention = CallingConvention.Cdecl)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static extern int Validate(int provider, int labelUtf8Bytes);

    public static string Normalize(DraftProvider provider, string label)
    {
        string normalized = label.Trim();
        if (normalized.Any(char.IsControl)) throw new ArgumentException("Control character in display name.");
        if (Validate((int)provider, Utf8.GetByteCount(normalized)) != 0)
            throw new ArgumentException("Unknown provider or invalid display-name length.");
        return normalized;
    }

    public List<ProviderDraft> Read()
    {
        FileStream file;
        try { file = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete); }
        catch (FileNotFoundException) { return []; }
        catch (DirectoryNotFoundException) { return []; }

        using (file)
        using (var reader = new BinaryReader(file, Utf8))
        {
            if (file.Length is < 5 or > MaxBytes || !reader.ReadBytes(4).AsSpan().SequenceEqual("VPD1"u8))
                throw new InvalidDataException("Bad native draft header.");
            int count = reader.ReadByte();
            if (count > Capacity) throw new InvalidDataException("Bad native draft count.");
            var records = new List<ProviderDraft>(count);
            var ids = new HashSet<Guid>();
            for (int i = 0; i < count; i++)
            {
                byte[] identity = reader.ReadBytes(16);
                if (identity.Length != 16) throw new EndOfStreamException();
                var id = new Guid(identity);
                if (id == Guid.Empty || !ids.Add(id)) throw new InvalidDataException("Bad native draft identity.");
                var provider = (DraftProvider)reader.ReadByte();
                int bytes = reader.ReadUInt16();
                if (bytes is < 1 or > 256) throw new InvalidDataException("Bad native draft display-name length.");
                byte[] labelBytes = reader.ReadBytes(bytes);
                if (labelBytes.Length != bytes) throw new EndOfStreamException();
                try
                {
                    string label = Utf8.GetString(labelBytes);
                    if (Normalize(provider, label) != label) throw new InvalidDataException("Noncanonical draft.");
                    records.Add(new(id, provider, label));
                }
                catch (ArgumentException error) { throw new InvalidDataException("Invalid native draft.", error); }
            }
            if (file.Position != file.Length) throw new InvalidDataException("Trailing native draft data.");
            return records;
        }
    }

    public ProviderDraft Save(ProviderDraft? prior, DraftProvider provider, string label)
    {
        // Keep the provider immutable when editing, like the stable Windows form.
        if (prior is not null && prior.Provider != provider) throw new ArgumentException("Cannot change draft provider.");
        var draft = new ProviderDraft(prior?.Id ?? Guid.NewGuid(), provider, Normalize(provider, label));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var writeLock = File.Open(path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        var records = Read();
        int index = prior is null ? -1 : records.IndexOf(prior);
        if (prior is not null && index < 0) throw new IOException("Draft list changed before save.");
        if (index < 0)
        {
            if (records.Count >= Capacity) throw new IOException("Draft list reached capacity.");
            records.Add(draft);
        }
        else records[index] = draft;

        Write(records);
        return draft;
    }

    // An operation targets these two exact adjacent records, not two indexes or names.
    // Re-read under the existing VPD1 writer lock so unrelated edits survive.
    public void MoveAdjacent(ProviderDraft source, ProviderDraft neighbour, int step)
    {
        if (step is not (-1 or 1)) throw new ArgumentOutOfRangeException(nameof(step));
        using var gate = File.Open(path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        var records = Read();
        int from = records.IndexOf(source), to = from + step;
        if (from < 0 || to < 0 || to >= records.Count || records[to] != neighbour)
            throw new IOException("Draft or adjacent record changed; order not saved.");
        (records[from], records[to]) = (records[to], records[from]);
        Write(records);
    }

    // Capture the exact owner + line shown to the user; the write rechecks both
    // under the same lock shared with older VPD1 editors.
    public DraftLine? ReadRemovalLine(ProviderDraft owner)
    {
        using var gate = File.Open(path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        if (!Read().Contains(owner)) throw new IOException("Draft has changed.");
        return ReadLineFile(owner);
    }

    // A non-null result means the VPD1 deletion COMMITTED but this particular
    // verified line was not removed. Only the originating dialog gets a retry;
    // nothing scans old profiles or automatically removes orphaned addresses.
    public Action? Remove(ProviderDraft prior, DraftLine? expected = null)
    {
        using var gate = File.Open(path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        var rows = Read();
        if (!rows.Remove(prior) || ReadLineFile(prior) != expected)
            throw new IOException("Draft or primary line changed; nothing removed.");
        Write(rows);
        if (expected is null) return null;

        void ClearConfirmedLine()
        {
            var current = ReadLineFile(prior);
            if (current is null) return;
            if (current != expected) throw new IOException("Line changed; not removed.");
            File.Delete(LinePath(prior));
        }

        try { ClearConfirmedLine(); return null; }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            return () =>
            {
                using var retryGate = File.Open(path + ".lock", FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                if (!File.Exists(path) || Read().Any(record => record.Id == prior.Id))
                    throw new IOException("Missing index or restored draft; not removed.");
                ClearConfirmedLine();
            };
        }
    }

    private void Write(List<ProviderDraft> records)
    {
        string pending = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var file = new FileStream(pending, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var writer = new BinaryWriter(file, Utf8))
            {
                writer.Write("VPD1"u8);
                writer.Write((byte)records.Count);
                foreach (var record in records)
                {
                    byte[] value = Utf8.GetBytes(record.Label);
                    writer.Write(record.Id.ToByteArray());
                    writer.Write((byte)record.Provider);
                    writer.Write((ushort)value.Length);
                    writer.Write(value);
                }
                writer.Flush();
                file.Flush(flushToDisk: true);
            }
            File.Move(pending, path, overwrite: true);
        }
        finally { if (File.Exists(pending)) File.Delete(pending); }
    }
}
