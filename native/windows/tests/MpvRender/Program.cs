using System.Diagnostics;
using Viora.WinUI.Mpv;

// Use the shipped DLLs, no UI, networking, external media or encoder.
var folder = Directory.CreateTempSubdirectory("viora-mpv-");
var clip = Path.Combine(folder.FullName, "bands.yuv");
MpvTrace.Sink = Console.WriteLine;
try
{
    WriteClip(clip);
    foreach (var mode in new[] { "finish", "copy", "direct" })
        await Check(mode, clip);
}
finally
{
    folder.Delete(recursive: true);
}

static void WriteClip(string path)
{
    // BT.601 limited range red and blue. Swap the two half-planes each second.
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
            frame.AsSpan(start, length / 2).Fill(second % 2 == 0 ? red : blue);
            frame.AsSpan(start + length / 2, length / 2).Fill(second % 2 == 0 ? blue : red);
        }
    }
}

static async Task Check(string mode, string clip)
{
    Environment.SetEnvironmentVariable("VIORA_MPV_PRESENT", mode);
    Console.WriteLine($"Testing requested={mode}");
    using var player = new MpvPlayer("Viora-MpvRender");
    player.Log += Console.WriteLine;
    // The packaged libmpv omits the Y4M demuxer. Use its native raw I420 reader.
    foreach (var (key, value) in new[]
    {
        ("demuxer", "rawvideo"), ("demuxer-rawvideo-format", "I420"),
        ("demuxer-rawvideo-w", "128"), ("demuxer-rawvideo-h", "72"), ("demuxer-rawvideo-fps", "12")
    })
        if (!player.Set(key, value)) throw new InvalidOperationException($"mpv rejected {key}={value}");
    using var renderer = new MpvRenderer(player.Handle, 640, 360);
    await renderer.Ready.WaitAsync(TimeSpan.FromSeconds(20));
    Console.WriteLine($"requested={mode} actual={renderer.PathName} device={renderer.Device}");
    player.Load(clip, null, 0, paused: true);
    await WaitForFrame(0, true);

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
    // A property that only works on a different mpv build must not be offered.
    foreach (var (name, value) in new[] { ("scale", "ewa_lanczossharp"), ("tone-mapping", "mobius") })
    {
        var original = player.Get(name);
        if (string.IsNullOrEmpty(original) || !player.Set(name, value) || player.Get(name) != value)
            throw new InvalidOperationException($"Unavailable mpv filter: {name}={value}, previous={original}");
        await WaitForFrame(5.25, false);
        if (!player.Set(name, original) || player.Get(name) != original)
            throw new InvalidOperationException($"Could not restore {name}={original}");
        Console.WriteLine($"Checked {name}={value}, restored {original}");
    }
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
    Console.WriteLine($"PASS requested={mode} actual={renderer.PathName} fallback={mode != renderer.PathName} " +
                      $"seeks=2 resizes=3 probes={frames.Length} readbacks={frames.Count(f => f.HasValue)}");

    async Task WaitForFrame(double seconds, bool red)
    {
        var wait = Stopwatch.StartNew();
        while (true)
        {
            await Task.Delay(60);
            var position = player.GetDouble("time-pos");
            var frame = await renderer.Probe().WaitAsync(TimeSpan.FromSeconds(5));
            if (player.Paused && position is { } t && Math.Abs(t - seconds) < 0.2 && IsFrame(frame, red)) return;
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
