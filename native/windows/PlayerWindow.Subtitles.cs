using System;
using System.Collections.Generic;
using System.IO;
using Windows.Media.Core;
using Windows.Media.Playback;
using Mode = Windows.Media.Playback.TimedMetadataTrackPresentationMode;

namespace Viora.WinUI;

public sealed partial class PlayerWindow
{
    private SubtitleDefaults? _subtitleDefaults;

    // Owned by a single Bind generation. Never reapply a default after the
    // first non-empty caption list: later transport-bar changes are manual.
    private sealed class SubtitleDefaults(MediaPlaybackItem item, SubtitleChoice choice)
    {
        private bool _consumed;

        internal void Apply()
        {
            if (_consumed) return;
            var tracks = item.TimedMetadataTracks;
            var indices = new List<uint>();
            var rows = new List<(string, string, bool)>();
            for (int i = 0; i < tracks.Count; i++)
            {
                var track = tracks[i];
                if (track.TimedMetadataKind is not (TimedMetadataKind.Caption or TimedMetadataKind.Subtitle))
                    continue;
                if (rows.Count == SubtitlePicker.MaxTracks) throw new InvalidDataException("Too many text tracks.");
                indices.Add((uint)i);
                rows.Add(choice == SubtitleChoice.Off ? ("", "", false) :
                    (track.Language ?? "", track.Label ?? "", item.Source.ExternalTimedMetadataTracks.Contains(track)));
            }
            if (rows.Count == 0) return;
            _consumed = true;
            var selected = SubtitlePicker.Pick(choice, rows);
            if (selected == null && choice != SubtitleChoice.Off) return; // Preserve source defaults on no match.
            var before = indices.ConvertAll(index => tracks.GetPresentationMode(index));
            try
            {
                // Hidden/Disabled would also remove tracks from the built-in selector.
                // ApplicationPresented leaves them available without OS rendering.
                for (int i = 0; i < indices.Count; i++)
                    if (selected != i && before[i] != Mode.ApplicationPresented)
                        tracks.SetPresentationMode(indices[i], Mode.ApplicationPresented);
                if (selected is int index)
                    tracks.SetPresentationMode(indices[index], Mode.PlatformPresented);
            }
            catch
            {
                for (int i = 0; i < indices.Count; i++)
                    try { tracks.SetPresentationMode(indices[i], before[i]); }
                    catch (Exception error) when (error is not OutOfMemoryException) { }
                throw;
            }
        }
    }
}
