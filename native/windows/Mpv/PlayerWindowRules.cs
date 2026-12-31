using System;

namespace Viora.WinUI.Mpv;

// Coordinates here (including negative monitor origins) are desktop pixels.
internal readonly record struct PlayerBounds(int X, int Y, int Width, int Height)
{
    public PlayerBounds Fit(PlayerBounds work, uint dpi, uint previousDpi = 0)
    {
        if (work.Width <= 0 || work.Height <= 0) return this;
        var mini = previousDpi == 0;
        var scale = (dpi is >= 96 and <= 768 ? dpi : 96) / (mini ? 96d : previousDpi);
        var width = mini ? 512 : Math.Max(1, Width);
        var height = mini ? 288 : Math.Max(1, Height);
        var fit = Math.Min(scale, Math.Min((double)work.Width / width, (double)work.Height / height));
        width = Math.Max(1, (int)(width * fit));
        height = Math.Max(1, (int)(height * fit));
        var right = work.X + work.Width - width;
        var bottom = work.Y + work.Height - height;
        var margin = (int)(24 * scale);
        return new(Math.Clamp(mini ? right - margin : X, work.X, right),
            Math.Clamp(mini ? bottom - margin : Y, work.Y, bottom), width, height);
    }
}

// A stopped dispatcher timer can still have an old Tick queued.
internal sealed class PauseClick
{
    private long? _due;
    public void Schedule(long now, uint doubleClickMs) => _due = now + Math.Max(1u, doubleClickMs);
    public void Cancel() => _due = null;
    public bool Take(long now)
    {
        if (_due is not long due || now < due) return false;
        Cancel();
        return true;
    }
}
