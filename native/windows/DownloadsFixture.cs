using System;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace Viora.WinUI;

// Debug smoke format, not the Flutter download index or a new production format.
// Every path is fixed and lives in the fresh app-owned smoke directory.
internal static class DownloadsFixture
{
    internal const string IndexFile = "downloads-fixture.v1";
    internal const string MediaFile = "loopback.mp4";
    internal const string EmptyIndex = "VDL1";
    internal const string WindowMarker =
        "VIORA_WINUI_DOWNLOADS: stale file blocked, offline frame decoded, focus restored, no provider.";
    private const string Server = "synthetic-emby";
    private const string Account = "fixture-user-id";
    private const string Item = "a";
    private const string Source = "second";
    private const int MaxIndexBytes = 1024;
    private static readonly UTF8Encoding Utf8 = new(false, true);
    internal static string CompletedIndex => Index("4", CatalogPreview.FixtureClipLength);
    internal const string StrongTag = "\"viora-v1\"";
    internal static string PausedIndex(int received, Guid session) =>
        $"{Index("2", received)}\n{StrongTag}\n{session:N}";
    private static string Index(string state, int received) => string.Join('\n', EmptyIndex, Server, Account, Item, Source,
        state, received.ToString(CultureInfo.InvariantCulture),
        CatalogPreview.FixtureClipLength.ToString(CultureInfo.InvariantCulture));

    internal enum Outcome
    {
        Ready = 1, Paused = 2, Failed = 3, WrongCopy = -1, InvalidIdentity = -2, InvalidSize = -3,
        FileMissing = -4, Unavailable = -5, Unverified = -6, Uncommitted = -7, InvalidArguments = -8,
        Empty = 4, IndexMissing = 5, InvalidIndex = 6, PolicyUnavailable = 7,
    }

    internal readonly record struct Snapshot(Outcome Result, byte[]? Clip = null);
    private enum Observation { Missing, Unavailable, Part, Final, Conflict }

    [DllImport("viora_core", EntryPoint = "viora_offline_status_v1", ExactSpelling = true,
        CallingConvention = CallingConvention.Cdecl)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static extern int Status(int identity, int saved, long received, long total, int observed, long bytes, int verified);

    internal static Snapshot Read(string directory, string? expectedIndex = null)
    {
        string[] fields;
        try
        {
            using var file = OpenRegular(Path.Combine(directory, IndexFile));
            if (file.Length is < 1 or > MaxIndexBytes) return new(Outcome.InvalidIndex);
            var bytes = new byte[(int)file.Length];
            file.ReadExactly(bytes);
            if (file.ReadByte() != -1) return new(Outcome.InvalidIndex);
            var text = Utf8.GetString(bytes);
            if (expectedIndex != null && text != expectedIndex) return new(Outcome.InvalidIndex);
            fields = text.Split('\n');
        }
        catch (Exception error) when (IsMissing(error)) { return new(Outcome.IndexMissing); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or DecoderFallbackException)
        {
            return new(Outcome.InvalidIndex);
        }

        if (fields is [EmptyIndex]) return new(Outcome.Empty);
        if (fields.Length is not (8 or 10) || fields[0] != EmptyIndex ||
            !int.TryParse(fields[5], NumberStyles.None, CultureInfo.InvariantCulture, out var saved) ||
            !long.TryParse(fields[6], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var received) ||
            !long.TryParse(fields[7], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var total))
            return new(Outcome.InvalidIndex);

        // ReadPrefix also checks the exact expected attempt before any network I/O.
        if (saved == 2 ? fields.Length != 10 || fields[8] != StrongTag ||
            !Guid.TryParseExact(fields[9], "N", out var session) || session == Guid.Empty : fields.Length != 8)
            return new(Outcome.InvalidIndex);

        // The selected tuple is a single valid app-owned fixture. A mismatched field
        // is never an alternate selection or a path, and never causes a media read.
        var matches = fields is [EmptyIndex, Server, Account, Item, Source, ..];
        var (observed, size, clip) = matches ? Observe(directory) : (Observation.Missing, 0L, (byte[]?)null);
        if (observed == Observation.Conflict) return new(Outcome.Uncommitted);
        try
        {
            var result = (Outcome)Status(matches ? 1 : 0, saved, received, total, (int)observed, size, clip is null ? 0 : 1);
            return result == Outcome.Ready
                ? clip is null ? new(Outcome.PolicyUnavailable) : new(result, clip)
                : new(result);
        }
        catch (Exception error) when (error is DllNotFoundException or BadImageFormatException or EntryPointNotFoundException)
        {
            return new(Outcome.PolicyUnavailable);
        }
    }

    private static (Observation State, long Bytes, byte[]? Clip) Observe(string directory)
    {
        string path = Path.Combine(directory, MediaFile);
        try
        {
            try
            {
                // A part, even one with the full length, cannot be a committed final.
                using var part = OpenRegular(path + ".part");
                try
                {
                    File.GetAttributes(path);
                    return (Observation.Conflict, 0, null); // do not resume over a final
                }
                catch (Exception error) when (IsMissing(error)) { return (Observation.Part, part.Length, null); }
            }
            catch (Exception error) when (IsMissing(error)) { }

            using var file = OpenRegular(path);
            long length = file.Length;
            if (length != CatalogPreview.FixtureClipLength) return (Observation.Final, length, null);
            var clip = new byte[CatalogPreview.FixtureClipLength];
            file.ReadExactly(clip);
            return (Observation.Final, length,
                file.ReadByte() == -1 && CatalogPreview.IsFixtureClip(clip) ? clip : null);
        }
        catch (Exception error) when (IsMissing(error)) { return (Observation.Missing, 0, null); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            return (Observation.Unavailable, 0, null);
        }
    }

    internal static FileStream OpenRegular(string path)
    {
        if ((File.GetAttributes(path) & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0)
            throw new InvalidDataException("Offline fixture must be a regular file.");
        return File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
    }

    private static bool IsMissing(Exception error) => error is FileNotFoundException or DirectoryNotFoundException;
}
