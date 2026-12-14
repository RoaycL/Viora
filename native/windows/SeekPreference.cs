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

    public (int Seconds, bool Readable) Read()
    {
        try
        {
            using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (stream.Length is < 1 or > 4) return (Default, false);
            using var text = new StreamReader(stream);
            return int.TryParse(text.ReadToEnd().Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out int seconds)
                && SeekPosition.PreferredStepMs(seconds) > 0
                ? (seconds, true)
                : (Default, false);
        }
        catch (FileNotFoundException) { return (Default, true); }
        catch (DirectoryNotFoundException) { return (Default, true); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return (Default, false); }
    }

    public void Write(int seconds)
    {
        if (SeekPosition.PreferredStepMs(seconds) < 0) throw new ArgumentOutOfRangeException(nameof(seconds));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = File.Open(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                byte[] value = System.Text.Encoding.ASCII.GetBytes(seconds.ToString(CultureInfo.InvariantCulture) + "\n");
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
