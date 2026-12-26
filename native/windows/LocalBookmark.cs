using System;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace Viora.WinUI;

// Local preview only. The path is hashed in memory; the disk record contains milliseconds alone.
internal sealed class LocalBookmark
{
    private const long MaxMs = long.MaxValue / TimeSpan.TicksPerMillisecond;
    private readonly string _path;

    public static string Identity(string path, ulong size, long modifiedTicks)
    {
        if (string.IsNullOrWhiteSpace(path) || size == 0 || modifiedTicks <= 0)
            throw new InvalidDataException("Incomplete media identity.");
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            FormattableString.Invariant($"v1\0{path}\0{size}\0{modifiedTicks}"))));
    }

    public string Key { get; }
    public long StoredMs { get; private set; }

    public LocalBookmark(string directory, string key)
    {
        if (!Path.IsPathFullyQualified(directory) || key.Length != 64 || key.AsSpan().ContainsAnyExcept("0123456789ABCDEF"))
            throw new ArgumentException("Invalid local bookmark path or key.");
        Key = key;
        _path = Path.Combine(directory, key + ".ms");
        StoredMs = Read();
    }

    private long Read()
    {
        try
        {
            using var file = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (file.Length is < 1 or > 16) throw new InvalidDataException("Invalid bookmark length.");
            Span<byte> data = stackalloc byte[(int)file.Length];
            file.ReadExactly(data);
            if (data.ContainsAnyExceptInRange((byte)'0', (byte)'9')
                || !long.TryParse(data, NumberStyles.None, CultureInfo.InvariantCulture, out long ms)
                || ms is <= 0 or > MaxMs)
                throw new InvalidDataException("Invalid bookmark position.");
            return ms;
        }
        catch (FileNotFoundException) { return 0; }
        catch (DirectoryNotFoundException) { return 0; }
    }

    // Called from a serial background queue. Leave the last good file in place on failure.
    public void Save(long ms)
    {
        if (ms is < 0 or > MaxMs) throw new ArgumentOutOfRangeException(nameof(ms));
        if (StoredMs == ms) return;
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        using var writer = new FileStream(_path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite,
            FileShare.None, 1, FileOptions.DeleteOnClose);
        if (Read() != StoredMs) throw new IOException("Another player changed this bookmark.");
        if (ms == 0)
        {
            File.Delete(_path);
        }
        else
        {
            string tmp = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var file = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    file.Write(Encoding.ASCII.GetBytes(ms.ToString(CultureInfo.InvariantCulture)));
                    file.Flush(flushToDisk: true);
                }
                File.Move(tmp, _path, overwrite: true);
            }
            finally { File.Delete(tmp); }
        }
        StoredMs = ms;
    }
}
