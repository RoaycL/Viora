using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace Viora.WinUI;

// Read-only projection of the Android synthetic VCS1 format. Never use a user-supplied path in the shell.
internal static class CatalogPreview
{
    internal const string Scope = "synthetic:isolated-tv-library";
    private const int MaxBytes = 4 * 1024 * 1024;
    private const int MaxRows = 100_000;
    internal const int VisibleRows = 20;
    internal const int FixtureClipLength = 2507;
    private static readonly UTF8Encoding Unicode = new(false, true);
    internal enum State { Missing, Unreadable, Ready }
    internal readonly record struct Row(string Id, string Title, string Kind);
    internal readonly record struct Snapshot(State Status, IReadOnlyList<Row> Rows, int Total);

    // Only the known Java fixture row can select the built-in clip. Never treat catalog text as a location.
    internal static bool IsSample(Row row) => row is { Id: "one", Kind: "Movie", Title: "电影 🎬" };

    internal static byte[] ReadSample(Row row, string? enabled, Stream? clip)
    {
        if (enabled != "1" || !IsSample(row) || clip is not { CanSeek: true, Length: FixtureClipLength })
            throw new InvalidDataException("Expected the debug catalog sample.");
        var bytes = new byte[FixtureClipLength];
        clip.ReadExactly(bytes);
        if (!IsFixtureClip(bytes)) throw new InvalidDataException("Invalid debug clip digest.");
        return bytes;
    }

    internal static bool IsFixtureClip(byte[] bytes) => bytes.Length == FixtureClipLength &&
        Convert.ToHexString(SHA256.HashData(bytes)).Equals(
            "16b7614123344644d1f37a71d4b3f3333ae9d950d508c99599e6459ecfaabf54", StringComparison.OrdinalIgnoreCase);

    internal static string ScopeKey(string scope) =>
        Convert.ToHexString(SHA256.HashData(Unicode.GetBytes(scope))).ToLowerInvariant();

    internal static Snapshot Read(string directory, string scope)
    {
        string key = ScopeKey(scope);
        try
        {
            using var file = new FileStream(Path.Combine(directory, key + ".v1"),
                FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (ReadInt(file) != 0x56435331) return Failed(State.Unreadable);
            int length = ReadInt(file);
            if (length is < 1 or > MaxBytes || file.Length != 40L + length) return Failed(State.Unreadable);
            Span<byte> expected = stackalloc byte[32];
            file.ReadExactly(expected);
            var bytes = new byte[length];
            file.ReadExactly(bytes);
            if (file.ReadByte() != -1 || !CryptographicOperations.FixedTimeEquals(expected, SHA256.HashData(bytes)))
                return Failed(State.Unreadable);
            return Decode(bytes, key);
        }
        catch (FileNotFoundException) { return Failed(State.Missing); }
        catch (DirectoryNotFoundException) { return Failed(State.Missing); }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or DecoderFallbackException or EncoderFallbackException)
        {
            return Failed(State.Unreadable);
        }
    }

    private static Snapshot Decode(byte[] bytes, string key)
    {
        using var stream = new MemoryStream(bytes, writable: false);
        if (!StringComparer.Ordinal.Equals(ReadText(stream), key)) return Failed(State.Unreadable);
        int count = ReadInt(stream);
        if (count is < 0 or > MaxRows || count > (stream.Length - stream.Position) / 6) return Failed(State.Unreadable);
        var result = new List<Row>(Math.Min(count, VisibleRows));
        var ids = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < count; i++)
        {
            string id = ReadText(stream), title = ReadText(stream), type = ReadText(stream);
            if (id.Length > 256 || string.IsNullOrWhiteSpace(id) || !ids.Add(id) ||
                title.Length > 4096 || string.IsNullOrWhiteSpace(title) || type is not ("Series" or "Movie"))
                return Failed(State.Unreadable);
            if (result.Count < VisibleRows) result.Add(new Row(id, title, type));
        }
        return stream.Position == stream.Length ? new Snapshot(State.Ready, result.AsReadOnly(), count)
                                                : Failed(State.Unreadable);
    }

    private static int ReadInt(Stream stream)
    {
        Span<byte> b = stackalloc byte[4];
        stream.ReadExactly(b);
        return BinaryPrimitives.ReadInt32BigEndian(b);
    }

    // DataOutputStream.writeUTF encodes UTF-16 code units separately, including surrogate pairs.
    private static string ReadText(Stream stream)
    {
        Span<byte> size = stackalloc byte[2];
        stream.ReadExactly(size);
        var bytes = new byte[BinaryPrimitives.ReadUInt16BigEndian(size)];
        stream.ReadExactly(bytes);
        var chars = new char[bytes.Length];
        int written = 0;
        for (int i = 0; i < bytes.Length;)
        {
            int first = bytes[i++], code;
            if (first is >= 1 and <= 0x7f) code = first;
            else if (first is >= 0xc0 and <= 0xdf)
            {
                code = ((first & 0x1f) << 6) | Continuation(bytes, ref i);
                if (code is > 0 and < 0x80) throw new InvalidDataException();
            }
            else if (first is >= 0xe0 and <= 0xef)
            {
                code = ((first & 0x0f) << 12) | (Continuation(bytes, ref i) << 6) | Continuation(bytes, ref i);
                if (code < 0x800) throw new InvalidDataException();
            }
            else throw new InvalidDataException();
            chars[written++] = (char)code;
        }
        _ = Unicode.GetByteCount(chars.AsSpan(0, written)); // reject unpaired surrogates
        return new string(chars, 0, written);
    }

    private static int Continuation(byte[] bytes, ref int offset)
    {
        if (offset >= bytes.Length || (bytes[offset] & 0xc0) != 0x80) throw new InvalidDataException();
        return bytes[offset++] & 0x3f;
    }

    private static Snapshot Failed(State state) => new(state, Array.Empty<Row>(), 0);
}
