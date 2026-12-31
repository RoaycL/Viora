using System.Diagnostics;
using Viora.WinUI.Mpv;

// Use the shipped DLLs, no UI, networking, external media or encoder.
var folder = Directory.CreateTempSubdirectory("viora-mpv-");
var clip = Path.Combine(folder.FullName, "bands.yuv");
MpvTrace.Sink = Console.WriteLine;
try
{
    await WindowsHdrTest.Run();
    RtxTest.Run();
    await PictureTest.Run(clip);
    WriteClip(clip);
    await ExposureTest.Run(clip);
    foreach (var mode in new[] { "finish", "copy", "direct" })
        await Check(mode, clip, false);
    await Check("direct", clip, true);
    // The player has closed its handles. Check the actual files, including
    // drivers that postpone publishing the length until the last close.
    var bytes = folder.GetDirectories("disk").Single().GetFiles("*", SearchOption.AllDirectories).Sum(f => f.Length);
    if (bytes <= 0) throw new InvalidOperationException("No buffered bytes in the selected disk directory");
    Console.WriteLine($"PASS real disk buffer bytes={bytes} with 256 MiB prefetch fallback on denial");
    // Exercise a new EGL context after the intentional device failure.
    await PictureTest.Run(clip);
}
finally
{
    folder.Delete(recursive: true);
}

static void WriteClip(string path)
{
    // BT.601 limited range. Swap colors each second, keeping the edge at
    // one third so a vertically flipped blur misses the edge completely.
    const int pixels = 128 * 72, fps = 12;
    using var file = File.Create(path);
    var frame = new byte[pixels * 3 / 2];
    for (int second = 0; second < 8; second++)
    {
        Bands(0, pixels, 81, 41);
        Bands(pixels, pixels / 4, 90, 240);
        Bands(pixels * 5 / 4, pixels / 4, 240, 110);
        for (int i = 0; i < fps; i++)
            file.Write(frame);

        void Bands(int start, int length, byte red, byte blue)
        {
            frame.AsSpan(start, length / 3).Fill(second % 2 == 0 ? red : blue);
            frame.AsSpan(start + length / 3, length - length / 3).Fill(second % 2 == 0 ? blue : red);
        }
    }
}

static async Task Check(string mode, string clip, bool enhanced)
{
    Environment.SetEnvironmentVariable("VIORA_MPV_PRESENT", mode);
    Console.WriteLine($"Testing requested={mode}");
    using var player = new MpvPlayer("Viora-MpvRender", highQuality: enhanced, mapHdr: enhanced);
    if (player.ScaleRejected || player.MappingRejected || player.Get("scale") != (enhanced ? "ewa_lanczossharp" : "ewa_lanczos") ||
        player.Get("tone-mapping") != (enhanced ? "mobius" : "auto"))
        throw new InvalidOperationException($"mpv did not apply the expected filters, enhanced={enhanced}");
    Console.WriteLine($"scale={player.Get("scale")} tone-mapping={player.Get("tone-mapping")}");
    if (enhanced)
    {
        string DirectoryForTest() => PlayerBuffer.WritableDirectory(Path.Combine(Path.GetDirectoryName(clip)!, "disk"));
        var disk = PlayerBuffer.Apply(1024, 256, DirectoryForTest, player.Set, player.Get);
        var memory = PlayerBuffer.Apply(1024, 256, () => throw new UnauthorizedAccessException(), player.Set, player.Get);
        Console.WriteLine($"buffer disk={disk.Disk} reason={disk.Failure} fallback={memory.Summary}");
        if (disk.Disk != true || memory is not { Disk: false, Limit: 256 } ||
            player.GetDouble("demuxer-max-bytes") != (256L << 20) || player.GetDouble("demuxer-max-back-bytes") != (64L << 20))
            throw new InvalidOperationException("mpv disk buffer or bounded fallback did not take effect");
        // Keep this synthetic clip's files only until the test's finally block.
        if (!player.Set("demuxer-cache-unlink-files", "no") ||
            PlayerBuffer.Apply(1024, 256, DirectoryForTest, player.Set, player.Get).Disk != true)
            throw new InvalidOperationException("Could not re-enable disk buffering on the reused player");
    }
    player.Log += Console.WriteLine;
    // The packaged libmpv omits the Y4M demuxer. Use its native raw I420 reader.
    foreach (var (key, value) in new[]
    {
        ("demuxer", "rawvideo"), ("demuxer-rawvideo-format", "I420"),
        ("demuxer-rawvideo-w", "128"), ("demuxer-rawvideo-h", "72"), ("demuxer-rawvideo-fps", "12")
    })
        if (!player.Set(key, value)) throw new InvalidOperationException($"mpv rejected {key}={value}");
    using var renderer = new MpvRenderer(player, 640, 360, enhanced);
    await renderer.Ready.WaitAsync(TimeSpan.FromSeconds(20));
    Console.WriteLine($"requested={mode} actual={renderer.PathName} device={renderer.Device}");
    bool simple = renderer.Device.StartsWith("D3D11 WARP") && !enhanced;
    if (simple != (player.Get("gpu-dumb-mode") == "yes") ||
        player.Get("scale") != (simple ? "bilinear" : enhanced ? "ewa_lanczossharp" : "ewa_lanczos"))
        throw new InvalidOperationException($"Unexpected scaling mode on {renderer.Device}, enhanced={enhanced}");
    // A probe forces a redraw. Wait for the decoder to actually start before
    // requesting the paused picture, just like the real player's handover.
    var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var firstPresent = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
    int presentCount = 0;
    player.FileLoaded += () =>
    {
        long loaded = Environment.TickCount64;
        renderer.OnNextPresentation(when =>
        {
            Interlocked.Increment(ref presentCount);
            firstPresent.TrySetResult(when - loaded);
        });
    };
    player.PlaybackRestarted += () => started.TrySetResult();
    player.Load(clip, null, 0, paused: true);
    await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
    await WaitForFrame(0, true);
    var afterLoaded = await firstPresent.Task.WaitAsync(TimeSpan.FromSeconds(5));
    if (afterLoaded < 0) throw new InvalidOperationException("Reported a frame from before file load");

    // Compare a continuous run before sizing or seeking resets the timing counters.
    player.Paused = false;
    var elapsed = Stopwatch.StartNew();
    bool wasRed = true;
    int changes = 0;
    while (true)
    {
        await Task.Delay(120);
        var frame = await renderer.Probe().WaitAsync(TimeSpan.FromSeconds(5));
        var red = IsFrame(frame, true);
        if (!red && !IsFrame(frame, false))
            throw new InvalidOperationException($"Invalid playback frame {Describe(frame)}");
        if (red != wasRed) changes++;
        wasRed = red;
        var position = player.GetDouble("time-pos");
        if (position >= 2.6 && changes >= 2 && renderer.Timing is { } timing)
        {
            Console.WriteLine($"requested={mode} actual={renderer.PathName} position={position:F3}s changes={changes} timing={timing}");
            break;
        }
        if (elapsed.Elapsed > TimeSpan.FromSeconds(15))
            throw new TimeoutException($"Playback position={position} changes={changes} timing={renderer.Timing}");
    }

    player.Paused = true;
    player.Seek(4.25);
    await WaitForFrame(4.25, true);
    player.Seek(5.25);
    await WaitForFrame(5.25, false);
    var bmp = Path.ChangeExtension(clip, ".bmp");
    foreach (var (w, h) in new[] { (320, 180), (1920, 1080), (640, 360) })
    {
        renderer.Resize(w, h);
        var frame = await renderer.Probe(bmp).WaitAsync(TimeSpan.FromSeconds(5));
        using var header = new BinaryReader(File.OpenRead(bmp));
        header.BaseStream.Position = 18;
        if (header.ReadInt32() != w || header.ReadInt32() != -h || !IsFrame(frame, false))
            throw new InvalidOperationException($"Wrong resized frame {w}x{h} {Describe(frame)}");
    }
    renderer.Resize(640, 360, 1.25f, 1.25f);
    await WaitForFrame(5.25, false);

    var probes = Enumerable.Range(0, 16).Select(_ => renderer.Probe()).ToArray();
    var frames = await Task.WhenAll(probes).WaitAsync(TimeSpan.FromSeconds(10));
    if (!IsFrame(frames[^1], false) || frames.Any(f => f.HasValue && !IsFrame(f, false)))
        throw new InvalidOperationException($"Overlapping probes returned stale pixels, last={Describe(frames[^1])}");
    if (Volatile.Read(ref presentCount) != 1) throw new InvalidOperationException("First frame reported more than once");
    Console.WriteLine($"PASS requested={mode} actual={renderer.PathName} fallback={mode != renderer.PathName} firstPresentMs={afterLoaded} " +
                      $"seeks=2 resizes=3 probes={frames.Length} readbacks={frames.Count(f => f.HasValue)}");

    // Popup frosted glass: blurred inside the area only, in the right orientation, and gone again after.
    // The paused frame is blue above y=120 and red below. Center the area on
    // that edge, then reflect the area about the midpoint of the picture.
    uint[]? column = null;
    renderer.TestColumn = c => Volatile.Write(ref column, c);
    int Mixed()
    {
        var c = Volatile.Read(ref column) ?? throw new InvalidOperationException("No column read back");
        return c.Skip(86).Take(68).Count(p => (p & 255) > 50 && (p >> 16 & 255) > 50);
    }
    await renderer.Probe().WaitAsync(TimeSpan.FromSeconds(5));
    var sharp = Mixed();
    renderer.Blur([new MpvBlur.Area(160, 48, 320, 144, 24)]);
    await renderer.Probe().WaitAsync(TimeSpan.FromSeconds(5));
    var soft = Mixed();
    renderer.Blur([new MpvBlur.Area(160, 168, 320, 144, 24)]);
    await renderer.Probe().WaitAsync(TimeSpan.FromSeconds(5));
    var outside = Mixed();
    renderer.Blur(null);
    await renderer.Probe().WaitAsync(TimeSpan.FromSeconds(5));
    var cleared = Mixed();
    renderer.TestColumn = null;
    if (soft < sharp + 8 || Math.Abs(outside - sharp) > 1 || Math.Abs(cleared - sharp) > 1)
        throw new InvalidOperationException($"Popup blur wrong: mixed rows sharp={sharp} blurred={soft} outside={outside} cleared={cleared}");
    Console.WriteLine($"PASS popup blur requested={mode} mixed rows {sharp} → {soft} → {outside} → {cleared}");

    if (mode == "finish")
    {
        await ReviewTest.Run(player, clip);
        await SubtitleTrackTest.Run(player, clip);
    }
    if (mode == "direct" && enhanced)
    {
        // A retained DXGI reference makes ResizeBuffers fail on both paths.
        // Check teardown and outstanding work instead of relying on a mock HRESULT.
        var failed = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        renderer.RenderFailed += code => failed.TrySetResult(code);
        using var held = renderer.SwapChain.GetBuffer<Vortice.Direct3D11.ID3D11Texture2D>(0);
        renderer.Resize(800, 450);
        var pending = renderer.Probe();
        var hr = await failed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        if (await pending.WaitAsync(TimeSpan.FromSeconds(2)) != null ||
            await renderer.Probe().WaitAsync(TimeSpan.FromSeconds(2)) != null)
            throw new InvalidOperationException("Failed resize published old pixels");
        Console.WriteLine($"PASS retained buffer resize failed explicitly hr=0x{hr:X8}");
    }

    async Task WaitForFrame(double seconds, bool red)
    {
        var wait = Stopwatch.StartNew();
        int stable = 0;
        while (true)
        {
            await Task.Delay(60);
            var position = player.GetDouble("time-pos");
            var frame = await renderer.Probe().WaitAsync(TimeSpan.FromSeconds(5));
            stable = player.Paused && position is { } t && Math.Abs(t - seconds) < 0.2 && IsFrame(frame, red) ? stable + 1 : 0;
            if (stable >= 3) return;
            if (wait.Elapsed > TimeSpan.FromSeconds(10))
                throw new TimeoutException($"Expected paused at {seconds}s redTop={red}, got {position}s {Describe(frame)}");
        }
    }
}

static bool IsFrame((uint Top, uint Bottom)? frame, bool redTop)
{
    if (frame is not { } pixels) return false;
    var (red, blue) = redTop ? pixels : (pixels.Bottom, pixels.Top);
    return (red >> 16 & 255) > 175 && (red & 255) < 80 && (red >> 8 & 255) < 80 &&
           (blue & 255) > 175 && (blue >> 16 & 255) < 80 && (blue >> 8 & 255) < 80;
}

static string Describe((uint Top, uint Bottom)? frame) =>
    frame is { } p ? $"top=0x{p.Top:X8} bottom=0x{p.Bottom:X8}" : "no frame";
