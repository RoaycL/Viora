using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace Viora.WinUI;

internal enum SubtitleChoice { Auto = 0, ZhHans = 1, ZhHant = 2, English = 3, Off = 4 }

internal sealed class SubtitlePreference(string directory)
{
    private readonly string _path = Path.Combine(directory, "subtitle-v1");

    internal (SubtitleChoice Choice, bool Readable) Read()
    {
        var (value, readable) = PreviewSetting.Read(_path, (int)SubtitleChoice.Auto,
            value => Enum.IsDefined((SubtitleChoice)value));
        return ((SubtitleChoice)value, readable);
    }

    internal void Write(SubtitleChoice choice)
    {
        if (!Enum.IsDefined(choice)) throw new ArgumentOutOfRangeException(nameof(choice));
        PreviewSetting.Write(_path, (int)choice);
    }
}

internal static class SubtitlePicker
{
    internal const int MaxTracks = 128;
    private static readonly Encoding Utf8 = new UTF8Encoding(false, true);

    [DllImport("viora_core", EntryPoint = "viora_pick_subtitle_v1", ExactSpelling = true,
        CallingConvention = CallingConvention.Cdecl)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static extern int PickNative(int preference, byte[] rows, uint size);

    // Keep language ranking and tie-breaking in Rust. A null index leaves the
    // engine default intact unless the user explicitly selected Off.
    internal static int? Pick(SubtitleChoice choice, IReadOnlyList<(string Language, string Title, bool External)> tracks)
    {
        if (!Enum.IsDefined(choice)) throw new ArgumentOutOfRangeException(nameof(choice));
        if (tracks.Count > MaxTracks) throw new InvalidDataException("Too many subtitle tracks.");
        using var data = new MemoryStream();
        using var writer = new BinaryWriter(data, Utf8);
        writer.Write((ushort)tracks.Count);
        foreach (var track in tracks)
        {
            writer.Write((byte)(track.External ? 1 : 0));
            WriteField(track.Language);
            WriteField(track.Title);
        }
        int result = PickNative((int)choice, data.GetBuffer(), checked((uint)data.Length));
        if (choice == SubtitleChoice.Off ? result == 1 : result == 0) return null;
        if (choice is not (SubtitleChoice.Off or SubtitleChoice.Auto) && result >= 2 && result - 2 < tracks.Count)
            return result - 2;
        throw new InvalidDataException("Invalid subtitle metadata or native selection.");

        void WriteField(string text)
        {
            if (text.Length > 256 || Utf8.GetByteCount(text) > 256)
                throw new InvalidDataException("Subtitle field exceeds 256 UTF-8 bytes.");
            var bytes = Utf8.GetBytes(text);
            if (data.Length + 2 + bytes.Length > 65536)
                throw new InvalidDataException("Subtitle metadata exceeds 64 KiB.");
            writer.Write((ushort)bytes.Length);
            writer.Write(bytes);
        }
    }
}
