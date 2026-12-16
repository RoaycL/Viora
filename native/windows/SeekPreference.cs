using System;
using System.Globalization;
using System.IO;

namespace Viora.WinUI;

// Dedicated preview profile. Do not read or mutate the installed Flutter settings.
internal sealed class SeekPreference(string path)
{
    public const int Default = 10;

    public static SeekPreference ForPreview() => new(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Viora.NativePreview", "seek-step-v1"));

    internal string ProfileDirectory => Path.GetDirectoryName(path)!;

    public (int Seconds, bool Readable) Read() =>
        PreviewSetting.Read(path, Default, seconds => SeekPosition.PreferredStepMs(seconds) > 0);

    public void Write(int seconds)
    {
        if (SeekPosition.PreferredStepMs(seconds) < 0) throw new ArgumentOutOfRangeException(nameof(seconds));
        PreviewSetting.Write(path, seconds);
    }
}

// Bounded, independently replaceable keys in the isolated preview directory.
internal static class PreviewSetting
{
    internal static (int Value, bool Readable) Read(string path, int fallback, Func<int, bool> allowed)
    {
        try
        {
            using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            long length = stream.Length;
            if (length is < 1 or > 4) return (fallback, false);
            Span<byte> bytes = stackalloc byte[(int)length];
            stream.ReadExactly(bytes);
            if (stream.ReadByte() != -1 || bytes.Contains((byte)0)) return (fallback, false);
            return int.TryParse(System.Text.Encoding.ASCII.GetString(bytes).Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out int value)
                && allowed(value)
                ? (value, true)
                : (fallback, false);
        }
        catch (FileNotFoundException) { return (fallback, true); }
        catch (DirectoryNotFoundException) { return (fallback, true); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return (fallback, false); }
    }

    internal static void Write(string path, int number)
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
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }
}
