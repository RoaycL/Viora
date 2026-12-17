using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace Viora.WinUI;

// Debug only. Capture the complete validated films list, never the first 20 UI rows.
// A result is an ordinal in this one immutable projection, not a playback capability.
internal sealed class CatalogSearch
{
    private static readonly Encoding Utf8 = new UTF8Encoding(false, true);
    private readonly CatalogPreview.Row[] _rows;
    internal string Endpoint { get; }
    internal int Count => _rows.Length;
    internal CatalogPreview.Row this[int index] => _rows[index];

    private CatalogSearch(string endpoint, CatalogPreview.Row[] rows)
    {
        Endpoint = endpoint;
        _rows = rows;
    }

    internal static CatalogSearch? Capture(string endpoint, IReadOnlyList<ProviderDiscovery.CatalogItem> items)
    {
        if (items.Count > 1000) return null;
        if (items.Count != 0)
        {
            var view = items[0].Library;
            var owner = view.Owner;
            if (view.Id != "films" || owner.UserId != "fixture-user-id" || !owner.OwnsView(view) ||
                !owner.Origin.IsLoopback || owner.Provider is not (1 or 2) ||
                endpoint != (owner.Provider == 1 ? "emby:" : "jellyfin:") + owner.Origin.Port)
                return null;
        }
        var rows = new CatalogPreview.Row[items.Count];
        for (int i = 0; i < items.Count; i++)
        {
            var item = items[i];
            if (!ReferenceEquals(item.Library, items[0].Library)) return null;
            rows[i] = new(item.Id, item.Name, item.Type);
        }
        return new(endpoint, rows);
    }

    [DllImport("viora_core", EntryPoint = "viora_search_snapshot_v1", ExactSpelling = true,
        CallingConvention = CallingConvention.Cdecl)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static extern int SearchNative(byte[] input, uint length, [Out] byte[] output, uint capacity);

    internal int[] Find(string query)
    {
        if (query.Length > 256 || Utf8.GetByteCount(query) > 256)
            throw new ArgumentOutOfRangeException(nameof(query), "Search supports at most 256 UTF-8 bytes.");
        using var input = new MemoryStream();
        using var writer = new BinaryWriter(input, Utf8);
        var bytes = Utf8.GetBytes(query);
        writer.Write((ushort)bytes.Length);
        writer.Write(bytes);
        writer.Write((ushort)Count);
        foreach (var row in _rows)
        {
            int size = Utf8.GetByteCount(row.Title);
            if (size is < 1 or > 512 || input.Length + 2 + size > 262144)
                throw new InvalidDataException("The complete test catalog exceeds the search contract.");
            writer.Write((ushort)size);
            writer.Write(Utf8.GetBytes(row.Title));
        }

        var output = new byte[200];
        int count = SearchNative(input.GetBuffer(), (uint)input.Length, output, (uint)output.Length);
        if (count is < 0 or > 100 || count > Count)
            throw new InvalidDataException("Invalid native search result.");
        var hits = new int[count];
        var seen = new HashSet<int>();
        for (int i = 0; i < count; i++)
        {
            int index = BinaryPrimitives.ReadUInt16LittleEndian(output.AsSpan(i * 2));
            if (index >= Count || !seen.Add(index))
                throw new InvalidDataException("Invalid native search index.");
            hits[i] = index;
        }
        return hits;
    }
}
