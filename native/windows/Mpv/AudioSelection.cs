using System;
using System.Collections.Generic;
using System.Linq;

namespace Viora.WinUI.Mpv;

/// <summary>A queued "aid" may not be selected yet. Remember only what mpv actually plays.</summary>
internal sealed record AudioSelection(long Id, long Started, bool Announce, bool Remember)
{
    public MpvTrack? Confirmed(IReadOnlyList<MpvTrack> tracks) =>
        tracks.FirstOrDefault(track => track.Type == "audio" && track.Selected && track.Id == Id);

    public bool Expired(long now) => now - Started >= 2000;

    public static bool ApplyDelay(double seconds, Func<double, bool> set, Func<double?> read) =>
        double.IsFinite(seconds) && set(seconds) && read() is double actual &&
        Math.Abs(seconds - actual) < 0.0005;
}
