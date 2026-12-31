using Viora.WinUI.Mpv;
using Vortice.DXGI;
using System.Diagnostics;

// The clock has to produce new pixel values between adjacent source frames.
// Merely accepting the mpv property or presenting the same frame faster isn't enough.
internal static class PictureTest
{
    public static async Task Run(string file)
    {
        using (var writer = File.Create(file))
        {
            var data = new byte[128 * 72 * 3 / 2];
            for (int i = 0; i < 12 * 18; i++)
            {
                data.AsSpan(0, 9216).Fill((byte)(i % 2 == 1 ? 81 : 41));
                data.AsSpan(9216, 2304).Fill((byte)(i % 2 == 1 ? 90 : 240));
                data.AsSpan(11520).Fill((byte)(i % 2 == 1 ? 240 : 110));
                writer.Write(data);
            }
        }
        Environment.SetEnvironmentVariable("VIORA_MPV_PRESENT", "direct");
        using var p = new MpvPlayer("Viora-MpvRender");
        foreach (var (name, value) in new[] { ("demuxer","rawvideo"), ("demuxer-rawvideo-format","I420"),
            ("demuxer-rawvideo-w","128"), ("demuxer-rawvideo-h","72"), ("demuxer-rawvideo-fps","12"), ("hwdec","no") })
            if (!p.Set(name, value)) throw new Exception(name);
        if (!MpvPlayer.IsHdrTransfer("pq") || !MpvPlayer.IsHdrTransfer("hlg") ||
            MpvPlayer.IsHdrTransfer(null) || MpvPlayer.IsHdrTransfer("bt.1886"))
            throw new InvalidOperationException("Incorrect HDR signal detection");
        if (p.Interpolate(double.NaN) || p.Get("video-sync") != "audio")
            throw new InvalidOperationException("Invalid display clock was accepted");
        if (!p.Interpolate(60)) throw new InvalidOperationException("Cannot configure interpolation");
        using var r = new MpvRenderer(p, 320, 180, enhanced: true);
        await r.Ready.WaitAsync(TimeSpan.FromSeconds(12));
        p.Log += line => Console.WriteLine("test player: " + line);
        var samples = 0;
        var blended = 0;
        var frames = 0;
        r.TestPixel = pixel =>
        {
            Interlocked.Increment(ref frames);
            if ((pixel & 255) is > 70 and < 250 && (pixel >> 16 & 255) is > 70 and < 250 &&
                (pixel >> 8 & 255) < 40) Interlocked.Increment(ref blended);
        };
        r.Analyze(new(() => true, () => 1234, (bytes, w, h, captured, position) =>
        {
            var center = (w * (h / 2) + w / 2) * 4;
            if (position == 1234 && captured > 0 && w == 192 && h == 192 && bytes[center + 1] < 40 &&
                Math.Max(bytes[center], bytes[center + 2]) > 125)
                Interlocked.Increment(ref samples);
        }, () => { }));
        Console.WriteLine($"motion={p.InterpolationHz} sync={p.Get("video-sync")} tscale={p.Get("tscale")}");
        p.Load(file, null, 0);
        var timer = Stopwatch.StartNew();
        while ((samples < 3 || blended < 12) && timer.Elapsed.TotalSeconds < 8) await Task.Delay(100);
        if (p.Get("display-sync-active") != "yes" || samples < 3 || blended < 12)
            throw new Exception($"Temporal output frames={frames} intermediate={blended} samples={samples} error={r.SampleError}");
        Console.WriteLine($"PASS display interpolation frames={frames} intermediate={blended} GPU samples={samples}");
        r.TestPixel = null;
        r.Analyze(null);
        // Use off-screen DXGI only. The test never changes the OS HDR setting.
        r.SetOutput(true, false, 0, 0);
        await WaitForSurface(true);
        using (var back = r.SwapChain.GetBuffer<Vortice.Direct3D11.ID3D11Texture2D>(0))
        {
            if (r.HdrRejected || !r.HdrActive || back.Description.Format != Format.R10G10B10A2_UNorm ||
                p.Get("target-trc") != "pq" || p.Get("target-prim") != "bt.2020")
                throw new Exception($"Unexpected HDR target {back.Description.Format}");
        }
        var pixel = await r.Probe().WaitAsync(TimeSpan.FromSeconds(5));
        if (pixel is not { } hdr || Math.Max(hdr.Top & 1023, hdr.Top >> 20 & 1023) < 100)
            throw new Exception($"Missing HDR pixels: {pixel?.Top:X8}");
        p.Paused = true;
        r.SetOutput(false, true, 128, 72);
        await WaitForSurface(false);
        if (p.Get("target-trc") != "auto" || p.Get("target-prim") != "auto" ||
            r.HdrActive || r.IsSoftware && string.IsNullOrEmpty(r.RtxStatus))
            throw new Exception("SDR / unsupported RTX fallback lost");
        var again = await r.Probe().WaitAsync(TimeSpan.FromSeconds(5));
        if (again is not { } sdr || Math.Max(sdr.Top & 255, sdr.Top >> 16 & 255) < 70)
            throw new Exception($"Missing SDR pixels on paused transition: {again?.Top:X8}");
        if (!p.Interpolate(0) || p.Get("interpolation") != "no" || p.Get("video-sync") != "audio")
            throw new Exception("Display clock was not released");
        Console.WriteLine($"PASS 10-bit PQ to paused SDR. RTX status {r.RtxStatus}");

        async Task WaitForSurface(bool enable)
        {
            timer.Restart();
            while (r.HdrActive != enable && !r.HdrRejected && timer.Elapsed.TotalSeconds < 5)
                await Task.Delay(20);
            if (r.HdrActive != enable || r.HdrRequested != enable)
                throw new Exception($"Could not apply HDR={enable} rejected={r.HdrRejected}");
        }
    }
}
