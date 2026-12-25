#if VIORA_ENGINE || VIORA_MPV_TEST
using System;

namespace Viora.WinUI.Mpv;

/// <summary>Start-up steps of the mpv player, for the CI shots log (no addresses or tokens).</summary>
internal static class MpvTrace
{
    private static readonly object Gate = new();
    public static Action<string>? Sink { get; set; }

    public static void Write(string line)
    {
        System.Diagnostics.Debug.WriteLine("mpv: " + line);
        if (Sink is not { } sink) return;
        lock (Gate)
        {
            try { sink("mpv: " + line); } catch (Exception) { }
        }
    }
}
#endif
