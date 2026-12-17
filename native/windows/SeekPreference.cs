using System;
using System.Collections.Concurrent;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace Viora.WinUI;

// Dedicated preview profile. Do not read or mutate the installed Flutter settings.
internal sealed class SeekPreference(string path, Action? beforeReplace = null)
{
    public const int Default = 10;
    private static readonly ConcurrentDictionary<string, object> Versions = new();
    private readonly string _path = Path.GetFullPath(path);

    public static SeekPreference ForPreview() => new(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Viora.NativePreview", "seek-step-v1"));

    internal string ProfileDirectory => Path.GetDirectoryName(_path)!;

    public (int Seconds, bool Readable) Read() =>
        PreviewSetting.Read(_path, Default, Allowed);

    public void Write(int seconds)
    {
        if (!Allowed(seconds)) throw new ArgumentOutOfRangeException(nameof(seconds));
        _ = Exclusive(key =>
        {
            Replace(key, seconds);
            return true;
        });
    }

    internal readonly record struct ImportSnapshot(string Key, PreviewSetting.State State, object? Version)
    {
        internal int Seconds => State.Value;
        internal bool Readable => State.Readable;
    }

    internal enum ImportResult { Saved, Unchanged, Stale, Unreadable, Unverified }

    internal ImportSnapshot PrepareImport() => Exclusive(Snapshot);

    internal ImportResult ConfirmImport(ImportSnapshot expected, int seconds)
    {
        if (!Allowed(seconds)) throw new ArgumentOutOfRangeException(nameof(seconds));
        return Exclusive(key =>
        {
            var current = Snapshot(key);
            if (!current.Readable || !expected.Readable) return ImportResult.Unreadable;
            if (current != expected) return ImportResult.Stale;
            if (current.Seconds == seconds) return ImportResult.Unchanged;
            Replace(key, seconds);
            var after = Snapshot(key);
            return after.Readable && after.State.Exists && after.Seconds == seconds
                ? ImportResult.Saved : ImportResult.Unverified;
        });
    }

    private static bool Allowed(int seconds) => SeekPosition.PreferredStepMs(seconds) > 0;

    private ImportSnapshot Snapshot(string key) => new(key,
        PreviewSetting.ReadState(_path, Default, Allowed),
        Versions.TryGetValue(key, out var version) ? version : null);

    private void Replace(string key, int seconds)
    {
        PreviewSetting.Write(_path, seconds, beforeReplace);
        Versions[key] = new object();
    }

    private T Exclusive<T>(Func<string, T> action)
    {
        string normalized = OperatingSystem.IsWindows() ? _path.ToUpperInvariant() : _path;
        string key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalized)));
        string name = (OperatingSystem.IsWindows() ? @"Global\" : "") + "Viora.NativePreview.Seek." + key;
        using var mutex = new Mutex(initiallyOwned: false, name);
        bool entered = false;
        try
        {
            try { entered = mutex.WaitOne(TimeSpan.FromSeconds(2)); }
            catch (AbandonedMutexException) { entered = true; } // Re-read after the prior writer's crash.
            if (!entered) throw new IOException("Native seek setting is busy.");
            return action(key);
        }
        finally { if (entered) mutex.ReleaseMutex(); }
    }
}

// Bounded, independently replaceable keys in the isolated preview directory.
internal static class PreviewSetting
{
    internal readonly record struct State(int Value, bool Readable, bool Exists = false,
        DateTime LastWrite = default, string? Bytes = null);

    internal static (int Value, bool Readable) Read(string path, int fallback, Func<int, bool> allowed)
    {
        var state = ReadState(path, fallback, allowed, includeRevision: false);
        return (state.Value, state.Readable);
    }

    internal static State ReadState(string path, int fallback, Func<int, bool> allowed, bool includeRevision = true)
    {
        try
        {
            using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            long length = stream.Length;
            if (length is < 1 or > 4) return new(fallback, false, Exists: true);
            Span<byte> bytes = stackalloc byte[(int)length];
            stream.ReadExactly(bytes);
            if (stream.ReadByte() != -1 || bytes.Contains((byte)0)) return new(fallback, false, Exists: true);
            return int.TryParse(System.Text.Encoding.ASCII.GetString(bytes).Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out int value)
                && allowed(value)
                ? new(value, true, Exists: true,
                    includeRevision ? File.GetLastWriteTimeUtc(stream.SafeFileHandle) : default,
                    includeRevision ? Convert.ToHexString(bytes) : null)
                : new(fallback, false, Exists: true);
        }
        catch (FileNotFoundException) { return new(fallback, true); }
        catch (DirectoryNotFoundException) { return new(fallback, true); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return new(fallback, false); }
    }

    internal static void Write(string path, int number, Action? beforeReplace = null)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = File.Open(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                byte[] value = System.Text.Encoding.ASCII.GetBytes(number.ToString(CultureInfo.InvariantCulture) + "\n");
                stream.Write(value);
                stream.Flush(flushToDisk: true);
            }
            beforeReplace?.Invoke();
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }
}
