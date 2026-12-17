#if DEBUG
using System;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Viora.WinUI;
using Windows.Foundation;
using Windows.Graphics.Imaging;
using Windows.Media.Core;
using Windows.Media.Playback;
using Client = Viora.WinUI.ProviderDiscovery.HttpsProvider;

internal static class HttpsDecoderProbe
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan SeekTime = TimeSpan.FromSeconds(6.25);
    // Packet offsets around 6.25 s for the pinned sample. Not just any nonzero
    // sequential fetch counts as proof of a fresh read near the seek.
    private const int SeekFirst = 637122, SeekLast = 699366;

    internal static async Task Run(string fixturePath)
    {
        byte[] sample = HttpsRangeCases.Sample(fixturePath); // exists only in the fake server
        using var issuer = Certificates.Create();
        using var root = X509CertificateLoader.LoadCertificate(issuer.RawData);
        using var leaf = Certificates.Create(issuer);
        await using var server = new Fixture(leaf);
        await server.Start();
        foreach (int provider in new[] { 1, 2 })
            await RunProvider(server, root, provider, sample);
        Console.WriteLine("viora_https_decoder=passed");
    }

    private static async Task RunProvider(Fixture server, X509Certificate2 root, int provider, byte[] sample)
    {
        const string user = "preview-user", item = "movie", version = "picked";
        const string path = "/decode";
        string prefix = provider == 1 ? path + "/emby" : path;
        string token = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
        var readCoverage = new Coverage(sample.Length);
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
        server.SetFallback(async ctx =>
        {
            var r = ctx.Request;
            string identity = "MediaBrowser Client=\"Viora\", Device=\"Native Fixture\", DeviceId=\"viora-loopback\", Version=\"1\"";
            if (provider == 2) identity += $", Token=\"{token}\"";
            string range = r.Headers.Range.ToString();
            var bounds = range.StartsWith("bytes=", StringComparison.Ordinal) ? range[6..].Split('-') : [];
            if (ctx.Features.Get<IHttpRequestFeature>()?.RawTarget != prefix + "/Videos/movie/stream.mp4?Static=true&MediaSourceId=picked" ||
                r.Host.Value != $"127.0.0.1:{server.Port}" || r.Method != "GET" || r.Protocol != "HTTP/1.1" ||
                r.ContentLength is > 0 || r.Headers.ContainsKey("Cookie") ||
                r.Headers[provider == 1 ? "X-Emby-Authorization" : "Authorization"] != identity ||
                r.Headers.ContainsKey(provider == 1 ? "Authorization" : "X-Emby-Authorization") ||
                (provider == 1 ? r.Headers["X-Emby-Token"] != token : r.Headers.ContainsKey("X-Emby-Token")) ||
                r.Headers.IfRange != Client.FixtureMediaETag || r.Headers.Connection != "close" ||
                r.Headers.AcceptEncoding != "identity" || r.Headers.Accept != "video/mp4" || bounds.Length != 2 ||
                !int.TryParse(bounds[0], NumberStyles.None, CultureInfo.InvariantCulture, out int first) ||
                !int.TryParse(bounds[1], NumberStyles.None, CultureInfo.InvariantCulture, out int last) ||
                first < 0 || last < first || last >= sample.Length || last - first >= HttpsMediaCursorGroup.Cursor.ChunkLimit)
            {
                server.Unexpected(ctx);
                return;
            }
            Interlocked.Increment(ref validWire);
            var reply = ctx.Response;
            reply.StatusCode = 206;
            reply.ContentLength = last - first + 1;
            reply.ContentType = "video/mp4";
            reply.Headers.ETag = Client.FixtureMediaETag;
            reply.Headers.ContentRange = FormattableString.Invariant($"bytes {first}-{last}/{sample.Length}");
            await reply.Body.WriteAsync(sample.AsMemory(first, last - first + 1), ctx.RequestAborted);
        });

        using var reader = new HttpsMediaCursorGroup(Client.FixtureMediaSize, async (first, last, cancel) =>
        {
            bool afterArm = readCoverage.StartRead();
            byte[] bytes = await client.ReadMediaRangeAsync(account, receipt, first, last, cancel);
            readCoverage.Delivered((int)first, (int)last, afterArm);
            return bytes;
        }, (cancel, action) => client.PublishMediaBytes(account, receipt, cancel, action));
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
            var firstFrame = NonblankFrame(player, healthy.Token);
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
                throw new InvalidOperationException($"Synthetic seek resolved at {actual.TotalMilliseconds:F0} ms, expected 6250 ±250 ms.");

            var secondFrame = NonblankFrame(player, healthy.Token);
            player.Play();
            await secondFrame;
            await readCoverage.FreshSeekBytes.Task.WaitAsync(Timeout, healthy.Token);
            if (Volatile.Read(ref validWire) == 0 || Volatile.Read(ref mediaFailed) != 0)
                throw new InvalidOperationException("Native TLS decoder playback did not remain healthy.");
            Console.WriteLine($"Windows {product}: nonblank D3D11 frames before and after {actual.TotalMilliseconds:F0} ms seek; verified fresh authenticated bytes near seek. No window or speaker asserted.");
        }
        catch (OperationCanceledException) when (Volatile.Read(ref mediaFailed) != 0)
        {
            throw new InvalidOperationException("Windows MediaPlayer rejected the synthetic Range stream.");
        }
        finally
        {
            player.Pause();
            player.Source = null;
            reader.Dispose();
            server.SetFallback(null);
        }
        server.Verify();
    }

    private static async Task NonblankFrame(MediaPlayer player, CancellationToken cancel)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        budget.CancelAfter(Timeout);
        // Some native pipelines emit an initial black preroll frame. Never
        // accept the callback alone, and don't wait through an entire clip.
        for (int i = 0; i < 8; i++)
            if (await CopyNonblankFrame(player, budget.Token)) return;
        throw new InvalidOperationException("Windows never decoded a nonblank synthetic frame.");
    }

    private static async Task<bool> CopyNonblankFrame(MediaPlayer player, CancellationToken cancel)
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
            int colored = 0;
            for (int i = 0; i + 3 < pixels.Length; i += 4)
            {
                int min = Math.Min(pixels[i], Math.Min(pixels[i + 1], pixels[i + 2]));
                int max = Math.Max(pixels[i], Math.Max(pixels[i + 1], pixels[i + 2]));
                if (max - min > 30) colored++;
            }
            return colored >= 30;
        }
        finally
        {
            lock (gate) stopped = true;
            player.VideoFrameAvailable -= Copy;
        }
    }

    private sealed class Coverage(int length)
    {
        private readonly object _gate = new();
        private readonly bool[] _delivered = new bool[length];
        private bool _armed;
        internal TaskCompletionSource FreshSeekBytes { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal bool StartRead() { lock (_gate) return _armed; }
        internal void Arm()
        {
            lock (_gate)
            {
                if (_delivered.AsSpan(SeekFirst, SeekLast - SeekFirst + 1).IndexOf(false) == -1)
                    throw new InvalidOperationException("Decoder prefetched the seek region; fresh TLS seek evidence is inconclusive.");
                _armed = true;
            }
        }
        internal void Delivered(int first, int last, bool startedAfterSeek)
        {
            lock (_gate)
            {
                if (startedAfterSeek && first > 0)
                    for (int i = Math.Max(first, SeekFirst); i <= Math.Min(last, SeekLast); i++)
                        if (!_delivered[i]) { FreshSeekBytes.TrySetResult(); break; }
                Array.Fill(_delivered, true, first, last - first + 1);
            }
        }
    }
}
#endif
