using System;
using System.Globalization;
using System.IO;

namespace Viora.WinUI.Mpv;

// Output is authoritative. A tagged HDR source may have been transcoded, tone-mapped,
// or moved to a different monitor before the first PQ frame was presented.
internal readonly record struct SubtitleExposure(bool Hdr, double Text, double Graphic, double Translation)
{
    public static SubtitleExposure ForOutput(bool requested, bool active, bool presented, bool rejected,
        double text, double graphic, double translation)
    {
        static double Limit(double v) => double.IsFinite(v) ? Math.Clamp(v, 0.2, 1) : 1;
        return requested && active && presented && !rejected
            ? new(true, Limit(text), Limit(graphic), Limit(translation))
            : new(false, 1, 1, 1);
    }

    public static uint Tint(uint color, double gain)
    {
        uint Channel(int shift) => (uint)Math.Round((color >> shift & 255) * gain);
        return 0xFF000000u | (Channel(16) << 16) | (Channel(8) << 8) | Channel(0);
    }
}

internal sealed class SubtitleShader : IDisposable
{
    private DirectoryInfo? _folder;

    // mpv reads shaders asynchronously from real files and keeps each path's
    // first contents. Give each level a distinct file for this player only.
    private string Store(string level, string shader)
    {
        _folder ??= Directory.CreateTempSubdirectory("Viora-sub-");
        var path = Path.Combine(_folder.FullName, level + ".glsl");
        if (!File.Exists(path)) File.WriteAllText(path, shader);
        return path;
    }

    public void Dispose()
    {
        try { _folder?.Delete(true); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            System.Diagnostics.Debug.WriteLine($"subtitle shader cleanup: {e.GetType().Name}");
        }
        _folder = null;
    }

    // Bitmap subtitles have no font color. mpv's video blend places them between
    // MAINPRESUB and MAIN. Only change pixels contributed by the subtitle, before
    // video scaling. The secondary text line is kept out of this pass.
    public bool SetGraphic(Func<string, string, bool> set, double gain, string? transfer)
    {
        if (gain < 1)
        {
            double white = transfer switch
            {
                "pq" or "smpte2084" => 0.58, // PQ code near SDR reference white
                "hlg" or "arib-std-b67" => 0.75,
                _ => 1,
            };
            string level = (white * gain).ToString("0.0000", CultureInfo.InvariantCulture);
            var shader = $$"""
                //!HOOK MAIN
                //!BIND HOOKED
                //!BIND MAINPRESUB
                //!DESC Viora subtitle brightness
                vec4 hook() {
                    vec4 pixel = HOOKED_tex(HOOKED_pos);
                    vec3 delta = abs(pixel.rgb - MAINPRESUB_tex(MAINPRESUB_pos).rgb);
                    float mask = smoothstep(0.002, 0.04, max(delta.r, max(delta.g, delta.b)));
                    return vec4(pixel.rgb * mix(1.0, {{level}}, mask), pixel.a);
                }
                """;
            try
            {
                string path = Store(level, shader);
                if (set("glsl-shaders", path.Replace(";", "\\;")) && set("blend-subtitles", "video")) return true;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                System.Diagnostics.Debug.WriteLine($"subtitle shader write: {e.GetType().Name}");
            }
        }
        bool reset = set("blend-subtitles", "no") & set("glsl-shaders", "");
        return reset && gain == 1;
    }
}
