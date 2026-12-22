using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;

namespace Viora.WinUI;

internal enum DraftProvider { Emby = 1, Jellyfin = 2, Plex = 3, FnOs = 4 }

internal sealed record ProviderDraft(Guid Id, DraftProvider Provider, string Label, string Address = "")
{
    public override string ToString() => $"{nameof(ProviderDraft)} ({Provider})";
}

// VPD1: name-only records. VPD2 adds an optional non-secret HTTPS endpoint.
// Never stores credentials, tokens or connection state.
internal sealed class ProviderDraftStore(string path)
{
    public const int Capacity = 32;
    private const int MaxBytes = 5 + Capacity * (16 + 1 + 2 + 256 + 2 + NativeHttpsAddress.MaxLength);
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

    private static string NormalizeAddress(DraftProvider provider, string address)
    {
        if (address.Length == 0) return "";
        if (provider is not (DraftProvider.Emby or DraftProvider.Jellyfin)) throw new InvalidServerAddress();
        var (origin, prefix) = NativeHttpsAddress.Parse(address);
        return origin.GetLeftPart(UriPartial.Authority) + prefix;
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
            var header = reader.ReadBytes(4);
            bool withAddress = header.AsSpan().SequenceEqual("VPD2"u8);
            if (file.Length is < 5 or > MaxBytes || (!withAddress && !header.AsSpan().SequenceEqual("VPD1"u8)))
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
                    string address = "";
                    if (withAddress)
                    {
                        int size = reader.ReadUInt16();
                        if (size > NativeHttpsAddress.MaxLength) throw new InvalidDataException("Bad address size.");
                        byte[] value = reader.ReadBytes(size);
                        if (value.Length != size) throw new EndOfStreamException();
                        address = Utf8.GetString(value);
                        if (NormalizeAddress(provider, address) != address) throw new InvalidDataException("Noncanonical endpoint.");
                    }
                    records.Add(new(id, provider, label, address));
                }
                catch (ArgumentException error) { throw new InvalidDataException("Invalid native draft.", error); }
            }
            if (file.Position != file.Length) throw new InvalidDataException("Trailing native draft data.");
            return records;
        }
    }

    public ProviderDraft Save(ProviderDraft? prior, DraftProvider provider, string label, string? address = null)
    {
        // Keep the provider immutable when editing, like the stable Windows form.
        if (prior is not null && prior.Provider != provider) throw new ArgumentException("Cannot change draft provider.");
        var draft = new ProviderDraft(prior?.Id ?? Guid.NewGuid(), provider, Normalize(provider, label),
            NormalizeAddress(provider, address ?? prior?.Address ?? ""));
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

    public void Remove(ProviderDraft prior)
    {
        using var writeLock = File.Open(path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        var records = Read();
        if (!records.Remove(prior)) throw new IOException("Draft list changed before removal.");
        Write(records);
    }

    private void Write(List<ProviderDraft> records)
    {
        string pending = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var file = new FileStream(pending, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var writer = new BinaryWriter(file, Utf8))
            {
                bool withAddress = records.Any(record => record.Address.Length != 0);
                writer.Write(withAddress ? "VPD2"u8 : "VPD1"u8);
                writer.Write((byte)records.Count);
                foreach (var record in records)
                {
                    byte[] value = Utf8.GetBytes(record.Label);
                    writer.Write(record.Id.ToByteArray());
                    writer.Write((byte)record.Provider);
                    writer.Write((ushort)value.Length);
                    writer.Write(value);
                    if (withAddress)
                    {
                        byte[] endpoint = Utf8.GetBytes(record.Address);
                        writer.Write((ushort)endpoint.Length);
                        writer.Write(endpoint);
                    }
                }
                writer.Flush();
                file.Flush(flushToDisk: true);
            }
            File.Move(pending, path, overwrite: true);
        }
        finally { if (File.Exists(pending)) File.Delete(pending); }
    }
}
