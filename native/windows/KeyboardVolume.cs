using System;
using Windows.Media.Playback;
using Windows.System;

namespace Viora.WinUI;

internal static class KeyboardVolume
{
    // Read the current player, not a cached value: its transport slider can also change volume.
    internal static void Apply(MediaPlayer player, VirtualKey key, bool repeat)
    {
        if (key == VirtualKey.M)
        {
            if (!repeat) player.IsMuted = !player.IsMuted;
            return;
        }

        double step = key switch
        {
            VirtualKey.Up => .05,
            VirtualKey.Down => -.05,
            _ => throw new ArgumentOutOfRangeException(nameof(key))
        };
        double before = player.Volume;
        // Match _setVolume's percentage rounding, within MediaPlayer's native range.
        double after = Math.Clamp(Math.Round((before + step) * 100, MidpointRounding.AwayFromZero), 0, 100) / 100;
        if (after == before) return;
        bool muted = player.IsMuted && after <= before;
        player.Volume = after;
        if (player.IsMuted != muted) player.IsMuted = muted;
    }
}
