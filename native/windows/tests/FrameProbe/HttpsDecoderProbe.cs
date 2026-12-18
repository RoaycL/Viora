#if DEBUG
using System;
using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Viora.WinUI;
using Windows.Foundation;
using Windows.Graphics.Imaging;
using Windows.Media.Core;
using Windows.Media.Playback;
using Client = Viora.WinUI.ProviderDiscovery.HttpsProvider;

internal static class HttpsDecoderProbe
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan SeekTime = TimeSpan.FromSeconds(72);
    private const int SampleLength = 48_045_781;
    private const string SampleSha256 = "29912a4b615d20329ab31158daafe0c106a24e964842ef86e133de74d7ea009b";

    private static byte[] ReadSeekSample(string fixturePath)
    {
        // Keep the small Range fixture unmodified for transport, TV and the
        // WinUI window test. This pinned sibling is only for the decoder seek.
        using var file = File.OpenRead(Path.Combine(Path.GetDirectoryName(fixturePath)!,
            "https-decoder-seek-sample.mp4.gz.b64"));
        var b64 = new byte[192 * 1024 + 1];
        int n = file.ReadAtLeast(b64, b64.Length, false);
        if (n == b64.Length) throw new InvalidDataException("Synthetic seek fixture exceeds its encoded budget.");
        using var compressed = new MemoryStream(Convert.FromBase64String(System.Text.Encoding.ASCII.GetString(b64, 0, n)));
        using var gzip = new GZipStream(compressed, CompressionMode.Decompress);
        var sample = new byte[SampleLength];
        gzip.ReadExactly(sample);
        if (gzip.ReadByte() != -1 || !Convert.ToHexString(SHA256.HashData(sample))
                .Equals(SampleSha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Synthetic seek fixture does not match the verified byte map.");
        return sample;
    }

    internal static async Task Run(string fixturePath)
    {
        byte[] sample = ReadSeekSample(fixturePath); // exists only in the fake server
        using var issuer = Certificates.Create();
        using var root = X509CertificateLoader.LoadCertificate(issuer.RawData);
        using var leaf = Certificates.Create(issuer);
        foreach (int provider in new[] { 1, 2 })
        {
            // WinRT may still unwind an already-admitted HTTP read while the
            // player/stream disposes. Keep *this* provider's strict handler in
            // place through Kestrel shutdown; never hand its listener to another
            // provider or verify a queue that can still receive requests.
            var server = new Fixture(leaf);
            double seekMs;
            await using (server)
            {
                await server.Start();
                seekMs = await RunProvider(server, root, provider, sample);
            }
            server.Verify();
            string product = provider == 1 ? "Emby Server" : "Jellyfin Server";
            Console.WriteLine($"Windows {product}: blue and red D3D11 frames before and after {seekMs:F0} ms seek; entire fresh authenticated video packet near seek. No window or speaker asserted.");
        }
        Console.WriteLine("viora_https_decoder=passed");
    }

    private static async Task<double> RunProvider(Fixture server, X509Certificate2 root, int provider, byte[] sample)
    {
        const string user = "preview-user", item = "movie", version = "picked";
        const string path = "/decode";
        string prefix = provider == 1 ? path + "/emby" : path;
        string token = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
        var readCoverage = new Coverage();
        using var client = new Client(server.Origin + path, provider, server.Port, root);
        string product = provider == 1 ? "Emby Server" : "Jellyfin Server";
        server.Expect(provider, prefix + "/System/Info/Public", JsonSerializer.Serialize(new { Id = "synthetic-server", ProductName = product }));
        var probe = await client.DiscoverAsync();
        server.Expect(provider, prefix + "/Users/AuthenticateByName",
            JsonSerializer.Serialize(new { ServerId = "synthetic-server", User = new { Id = user }, AccessToken = token }));
        var account = await client.LoginAsync(probe);
        server.Expect(provider, prefix + "/Items/movie/PlaybackInfo?UserId=preview-user&IsPlayback=false&AutoOpenLiveStream=false",
            """
            {"PlaySessionId":"decode-session","MediaSources":[
              {"Id":"picked","Container":"mp4","Protocol":"File","SupportsDirectPlay":true,
               "MediaStreams":[{"Type":"Video","Codec":"h264"},{"Type":"Audio","Codec":"aac"}]}]}
            """, token, postBody: """{"UserId":"preview-user"}""");
        var receipt = await client.InspectPlaybackAsync(account, item, version);

        int validWire = 0;
        server.ServeVerifiedRanges(provider, prefix + "/Videos/movie/stream.mp4?Static=true&MediaSourceId=picked",
            token, sample, (_, _) => Interlocked.Increment(ref validWire));

        var media = await client.OpenMediaLeaseAsync(account, receipt);
        if (media.Size != sample.LongLength) throw new InvalidOperationException("Fixture probe yielded the wrong length.");
        using var reader = new HttpsMediaCursorGroup(media.Size, async (first, last, cancel) =>
        {
            bool afterArm = readCoverage.StartRead((int)first, (int)last);
            byte[] bytes = await client.ReadMediaRangeAsync(account, media, first, last, cancel);
            readCoverage.Delivered((int)first, (int)last, afterArm);
            return bytes;
        }, (cancel, action) => client.PublishMediaBytes(account, media, cancel, action));
        using var stream = new WinRangeStream(reader.Open());
        using var source = MediaSource.CreateFromStream(stream, "video/mp4");
        using var player = new MediaPlayer { IsVideoFrameServerEnabled = true, IsMuted = true, AutoPlay = false };
        using var healthy = new CancellationTokenSource();
        var opened = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var seek = new TaskCompletionSource<TimeSpan>(TaskCreationOptions.RunContinuationsAsynchronously);
        var playback = player.PlaybackSession;
        int seekArmed = 0, mediaFailed = 0;
        player.MediaFailed += (_, _) =>
        {
            Interlocked.Exchange(ref mediaFailed, 1);
            healthy.Cancel();
        };
        player.MediaOpened += (_, _) => opened.TrySetResult();
        playback.SeekCompleted += (sender, _) =>
        {
            if (Volatile.Read(ref seekArmed) == 1) seek.TrySetResult(sender.Position);
        };

        try
        {
            var firstFrame = MarkerFrame(player, red: false, healthy.Token);
            player.Source = source;
            player.Play();
            await opened.Task.WaitAsync(Timeout, healthy.Token);
            await firstFrame;
            player.Pause();
            if (!playback.CanSeek || playback.NaturalDuration < SeekTime.Add(TimeSpan.FromSeconds(0.5)) ||
                playback.Position >= SeekTime - TimeSpan.FromSeconds(1))
                throw new InvalidOperationException("The source did not open as the expected seekable sample.");

            readCoverage.Arm();
            Volatile.Write(ref seekArmed, 1);
            playback.Position = SeekTime;
            var actual = await seek.Task.WaitAsync(Timeout, healthy.Token);
            if ((actual - SeekTime).Duration() > TimeSpan.FromMilliseconds(250))
                throw new InvalidOperationException($"Synthetic seek resolved at {actual.TotalMilliseconds:F0} ms, expected {SeekTime.TotalMilliseconds:F0} ±250 ms.");

            var secondFrame = MarkerFrame(player, red: true, healthy.Token);
            player.Play();
            await secondFrame;
            await readCoverage.FreshSeekBytes.Task.WaitAsync(Timeout, healthy.Token);
            if (Volatile.Read(ref validWire) == 0 || Volatile.Read(ref mediaFailed) != 0)
                throw new InvalidOperationException("Native TLS decoder playback did not remain healthy.");
            return actual.TotalMilliseconds;
        }
        catch (OperationCanceledException) when (Volatile.Read(ref mediaFailed) != 0)
        {
            throw new InvalidOperationException("Windows MediaPlayer rejected the synthetic Range stream.");
        }
        finally
        {
            player.Pause();
            reader.Dispose();
            client.RetireMediaLease(account, media);
            player.Source = null;
        }
    }

    private static async Task MarkerFrame(MediaPlayer player, bool red, CancellationToken cancel)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        budget.CancelAfter(Timeout);
        // Some native pipelines emit an initial black preroll frame. Never
        // accept the callback alone, and don't wait through an entire clip.
        for (int i = 0; i < 8; i++)
            if (await CopyMarkerFrame(player, red, budget.Token)) return;
        throw new InvalidOperationException(red ? "Windows did not decode the red seek marker." : "Windows did not decode the blue opening marker.");
    }

    private static async Task<bool> CopyMarkerFrame(MediaPlayer player, bool red, CancellationToken cancel)
    {
        using var destination = FrameSurface.Create();
        var captured = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        // Synchronize frame writes with teardown; a late callback must not touch a
        // released D3D surface. Pixel readback is independently checked below.
        object gate = new();
        bool stopped = false;
        void Copy(MediaPlayer sender, object _)
        {
            lock (gate)
            {
                if (stopped || captured.Task.IsCompleted) return;
                try { sender.CopyFrameToVideoSurface(destination); captured.TrySetResult(); }
                catch (Exception) { captured.TrySetException(new InvalidOperationException("Native frame surface copy failed.")); }
            }
        }
        player.VideoFrameAvailable += Copy;
        try
        {
            await captured.Task.WaitAsync(Timeout, cancel);
            using var bitmap = await SoftwareBitmap.CreateCopyFromSurfaceAsync(destination).AsTask(cancel).WaitAsync(Timeout, cancel);
            if (bitmap.PixelWidth != 640 || bitmap.PixelHeight != 360 || bitmap.BitmapPixelFormat != BitmapPixelFormat.Bgra8)
                throw new InvalidOperationException("Decoded frame had the wrong layout.");
            var buffer = new Windows.Storage.Streams.Buffer(640 * 360 * 4) { Length = 640 * 360 * 4 };
            bitmap.CopyToBuffer(buffer);
            var pixels = buffer.ToArray();
            if (pixels.Length != 640 * 360 * 4) throw new InvalidOperationException("Decoded frame was truncated.");
            int matched = 0, checkedPixels = 0;
            // Assert the marker colour, not merely a fresh callback or a
            // nonblank first frame reused from the start of the clip.
            for (int i = 0; i + 3 < pixels.Length; i += 64 * 4)
            {
                int wanted = pixels[i + (red ? 2 : 0)], opposite = pixels[i + (red ? 0 : 2)];
                if (wanted >= 128 && wanted - Math.Max(opposite, pixels[i + 1]) >= 80) matched++;
                checkedPixels++;
            }
            return matched >= checkedPixels * 9 / 10;
        }
        finally
        {
            lock (gate) stopped = true;
            player.VideoFrameAvailable -= Copy;
        }
    }

    private sealed class Coverage
    {
        private sealed class Packet(int offset, int length)
        {
            private readonly bool[] _covered = new bool[length];
            private int _remaining = length;
            internal bool PrefetchStarted { get; set; }

            internal bool Overlaps(int first, int last) => first < offset + _covered.Length && last >= offset;

            internal bool Include(int first, int last)
            {
                if (PrefetchStarted || !Overlaps(first, last)) return false;
                for (int i = Math.Max(0, first - offset); i <= Math.Min(_covered.Length - 1, last - offset); i++)
                    if (!_covered[i]) { _covered[i] = true; _remaining--; }
                return _remaining == 0;
            }
        }

        // Complete all-intra video packets within 72s ±250ms from ffprobe for
        // the pinned sample. No preceding audio packet or partial cache hit
        // can satisfy this assertion. Memory grows with the witness, not MP4 size.
        private readonly Packet[] _packets =
        [
            new(35_915_296, 41_670), new(35_956_982, 41_670), new(35_998_668, 41_669),
            new(36_040_349, 41_670), new(36_082_035, 41_670), new(36_123_721, 41_669),
            new(36_165_406, 41_670),
        ];
        private readonly object _gate = new();
        private bool _armed;
        internal TaskCompletionSource FreshSeekBytes { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal bool StartRead(int first, int last)
        {
            lock (_gate)
            {
                // Record before I/O so a pre-seek in-flight read cannot count
                // as fresh when it finishes after the native seek is armed.
                if (!_armed)
                {
                    // A pre-arm exact cursor operation may finish additional
                    // contiguous chunks after arming. Its entire possible tail
                    // (bounded by the cursor's one-MiB read limit) is ineligible.
                    int possibleTail = checked(last + 1024 * 1024);
                    foreach (var packet in _packets)
                        if (packet.Overlaps(first, possibleTail)) packet.PrefetchStarted = true;
                }
                return _armed;
            }
        }

        internal void Arm()
        {
            lock (_gate)
            {
                if (Array.TrueForAll(_packets, packet => packet.PrefetchStarted))
                    throw new InvalidOperationException("Decoder reached all mapped seek packets before the seek; fresh TLS proof is unavailable.");
                _armed = true;
            }
        }

        internal void Delivered(int first, int last, bool startedAfterSeek)
        {
            if (!startedAfterSeek) return;
            lock (_gate)
                foreach (var packet in _packets)
                    if (packet.Include(first, last)) FreshSeekBytes.TrySetResult();
        }
    }
}
#endif
