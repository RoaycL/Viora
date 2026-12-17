using System.Runtime.InteropServices;
using Viora.WinUI;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using Windows.Graphics.Imaging;
using Windows.Media.Core;
using Windows.Media.Editing;
using Windows.Media.Playback;
using Windows.Storage;
using Windows.System;

bool httpsDecoder = args is [_, "--https-range-decoder", _];
if (args.Length != 2 && !httpsDecoder) throw new ArgumentException("Pass Rust core DLL and a synthetic fixture.");
var corePath = Path.GetFullPath(args[0]);
var core = NativeLibrary.Load(corePath);
NativeLibrary.SetDllImportResolver(typeof(ProviderDiscovery).Assembly, (name, _, _) =>
    name == "viora_core" ? core : IntPtr.Zero);
if (httpsDecoder)
{
#if DEBUG
    await HttpsDecoderProbe.Run(Path.GetFullPath(args[2]));
    return;
#else
    throw new InvalidOperationException("The synthetic HTTPS decoder probe requires a Debug build.");
#endif
}
var path = Path.GetFullPath(args[1]);
if (new FileInfo(path).Length != 2507) throw new InvalidDataException("Invalid fixture length.");
var bytes = await File.ReadAllBytesAsync(path);
if (!Convert.ToHexString(SHA256.HashData(bytes)).Equals(
     "16b7614123344644d1f37a71d4b3f3333ae9d950d508c99599e6459ecfaabf54", StringComparison.OrdinalIgnoreCase))
    throw new InvalidDataException("This probe accepts only the generated fixture.");

// Exercise the same native handler as WinUI, without a source or audio output.
using (var volume = new MediaPlayer { Volume = 1, IsMuted = false })
{
    void Press(VirtualKey key, bool repeat, double expected, bool muted)
    {
        KeyboardVolume.Apply(volume, key, repeat);
        if (Math.Abs(volume.Volume - expected) > 0.00001 || volume.IsMuted != muted)
            throw new InvalidOperationException($"Volume {key} repeat={repeat}: got {volume.Volume}, muted={volume.IsMuted}.");
    }

    Press(VirtualKey.Down, false, .95, false);
    Press(VirtualKey.M, false, .95, true);
    Press(VirtualKey.M, true, .95, true);
    Press(VirtualKey.Down, true, .90, true);
    Press(VirtualKey.M, false, .90, false);
    Press(VirtualKey.M, false, .90, true);
    Press(VirtualKey.Up, true, .95, false);
    volume.Volume = .98; // Independent slider position, not the last keyboard value.
    Press(VirtualKey.Up, false, 1, false);
    Press(VirtualKey.M, false, 1, true);
    Press(VirtualKey.Up, true, 1, true);
    Press(VirtualKey.Up, false, 1, true);
    volume.Volume = .03;
    Press(VirtualKey.Down, true, 0, true);
    Press(VirtualKey.Up, false, .05, false);
    volume.Volume = .826;
    Press(VirtualKey.Up, true, .88, false);
    Console.WriteLine("Player volume: 5% steps, repeats, mute, independent slider and native limits passed.");
}

var clipFile = await StorageFile.GetFileFromPathAsync(path);
var clip = await MediaClip.CreateFromFileAsync(clipFile);
var composition = new MediaComposition();
composition.Clips.Add(clip);
using var image = await composition.GetThumbnailAsync(TimeSpan.Zero, 64, 36, VideoFramePrecision.NearestFrame);
var decoder = await BitmapDecoder.CreateAsync(image);
var pixels = (await decoder.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore,
    new BitmapTransform(), ExifOrientationMode.IgnoreExifOrientation, ColorManagementMode.DoNotColorManage)).DetachPixelData();
int colorful = 0;
for (int i = 0; i + 3 < pixels.Length; i += 4)
{
    int min = Math.Min(pixels[i], Math.Min(pixels[i + 1], pixels[i + 2]));
    int max = Math.Max(pixels[i], Math.Max(pixels[i + 1], pixels[i + 2]));
    if (max - min > 30) colorful++;
}
if (colorful < 30) throw new InvalidDataException("Windows decoded a blank thumbnail.");
using var fixture = new ProviderLoopbackFixture(bytes, expectedStopTicks: 2_500_000L, withholdJellyfinStopAck: false);
var deadline = TimeSpan.FromSeconds(5);
foreach (var (provider, name, scenario) in new[] { (1, "Emby", "valid-emby"), (2, "Jellyfin", "jellyfin") })
{
    var origin = new Uri(fixture.BaseUri, $"login/{scenario}/");
    var (account, ticket, received) = await OpenFixtureAsync(origin, provider, ProviderDiscovery.FixtureLogin.Primary);
    if (ticket.Session != "visit") throw new InvalidOperationException($"{name} did not issue the primary playback session.");
    var initial = await ProviderDiscovery.ObserveFixtureProgressAsync(account, ticket, deadline, default);
    if (initial != (ProviderDiscovery.Result.Identified, provider == 1 ? 600_000_000L : 0L))
        throw new InvalidDataException($"{name} did not return the expected initial fixture position.");
    await VerifyPlayerAsync(name, received, initial,
        provider == 1 ? ResumeDisposition.OutOfRange : ResumeDisposition.StartAtZero);

    // Synthetic stop well inside the 500 ms generated clip, not a timestamp
    // inferred from a frame event or a user's file.
    var stopped = await ProviderDiscovery.ReportFixtureStopAsync(account, ticket, 250, deadline, default);
    if (stopped != ProviderDiscovery.StopResult.Confirmed)
        throw new InvalidOperationException($"{name} fixture stop was not acknowledged: {stopped}");
    var (fresh, freshTicket, freshBytes) = await OpenFixtureAsync(origin, provider, ProviderDiscovery.FixtureLogin.ReturningClient);
    if (ReferenceEquals(account, fresh) || fresh.Token == account.Token || fresh.UserId != account.UserId ||
        freshTicket.Session != "visit-return")
        throw new InvalidOperationException($"{name} did not open an independent login and playback session.");
    var observed = await ProviderDiscovery.ObserveFixtureProgressAsync(fresh, freshTicket, deadline, default);
    if (observed.Result != ProviderDiscovery.Result.Identified || observed.Ticks != 2_500_000L)
        throw new InvalidDataException($"{name} did not read back the saved 250 ms.");
    await VerifyPlayerAsync(name, freshBytes, observed, ResumeDisposition.SeekApplied);
    var renewed = await ProviderDiscovery.ListFixtureViewsAsync(fresh, deadline, default);
    if (renewed.Result != ProviderDiscovery.Result.Identified)
        throw new InvalidOperationException($"{name} could not supersede the old ticket.");
    var stale = await ProviderDiscovery.ObserveFixtureProgressAsync(fresh, freshTicket, deadline, default);
    if (stale != (ProviderDiscovery.Result.StaleSelection, null))
        throw new InvalidDataException($"{name} stale ticket exposed progress.");
    await VerifyPlayerAsync(name + " stale", freshBytes, stale, ResumeDisposition.InvalidProgress);
}

var missingOrigin = new Uri(fixture.BaseUri, "login/progress-missing/");
var (missingAccount, missingTicket, missingBytes) = await OpenFixtureAsync(
    missingOrigin, 2, ProviderDiscovery.FixtureLogin.Primary);
var missing = await ProviderDiscovery.ObserveFixtureProgressAsync(missingAccount, missingTicket, deadline, default);
if (missing != (ProviderDiscovery.Result.InvalidResponse, null))
    throw new InvalidDataException("Missing playback position was interpreted as a valid start.");
await VerifyPlayerAsync("Jellyfin missing", missingBytes, missing, ResumeDisposition.InvalidProgress);

// The Debug shell feeds authenticated provider bytes into an in-memory source, not the URL probe above.
foreach (string provider in new[] { "emby", "jellyfin" })
{
    var catalog = await ProviderPreview.LoadAsync($"{provider}:{fixture.BaseUri.Port}", default);
    var sample = await ProviderPreview.ReadSampleAsync(catalog.Single(ProviderPreview.CanPlay), default);
    using var stream = new MemoryStream(sample.Bytes, writable: false).AsRandomAccessStream();
    using var source = MediaSource.CreateFromStream(stream, "video/mp4");
    using var player = new MediaPlayer { IsVideoFrameServerEnabled = true, IsMuted = true, AutoPlay = false };
    var frame = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    player.VideoFrameAvailable += (_, _) => frame.TrySetResult();
    player.MediaFailed += (_, error) => frame.TrySetException(
        new InvalidOperationException($"{provider} Debug stream: {error.Error}"));
    player.Source = source;
    player.Play();
    await frame.Task.WaitAsync(TimeSpan.FromSeconds(15));
    Console.WriteLine($"Windows {provider} Debug catalog: MediaPlayer frame from verified in-memory provider stream. No WinUI surface asserted.");
}

async Task<(ProviderDiscovery.FixtureSession Account, ProviderDiscovery.FixturePlayback Ticket, byte[] Bytes)>
    OpenFixtureAsync(Uri origin, int provider, ProviderDiscovery.FixtureLogin kind)
{
    var login = await ProviderDiscovery.SignInFixtureAsync(origin, provider, deadline, default, kind);
    var account = login.Session ?? throw new InvalidOperationException($"Fixture sign-in: {login.Result}");
    var views = await ProviderDiscovery.ListFixtureViewsAsync(account, deadline, default);
    var view = views.Views?.SingleOrDefault(row => row.Id == "films") ?? throw new InvalidOperationException($"Fixture views: {views.Result}");
    var catalog = await ProviderDiscovery.ListFixtureItemsAsync(account, view, deadline, default);
    var movie = catalog.Items?.SingleOrDefault(row => row.Id == "a" && row.Type == "Movie")
        ?? throw new InvalidOperationException($"Fixture catalog: {catalog.Result}");
    var resolved = await ProviderDiscovery.ReadFixturePlaybackInfoAsync(account, movie, "second", deadline, default);
    if (resolved.Playback is not { Version: "second", Session: not null } ticket)
        throw new InvalidOperationException($"Fixture selected source: {resolved.Result}");
    var stream = await ProviderDiscovery.ReadFixtureClipAsync(account, ticket, null, deadline, default);
    if (stream.Bytes is not { } received || !received.AsSpan().SequenceEqual(bytes))
        throw new InvalidDataException($"Fixture transfer did not return the selected clip: {stream.Result}");
    return (account, ticket, received);
}

async Task VerifyPlayerAsync(string name, byte[] received,
    (ProviderDiscovery.Result Result, long? Ticks) progress, ResumeDisposition expected)
{
    // Serve precisely the provider response, never the original file as a fallback.
    using var server = new ClipServer(received);
    using var media = MediaSource.CreateFromUri(new Uri(server.Base, "stream.mp4"));
    using var player = new MediaPlayer { IsVideoFrameServerEnabled = true, IsMuted = true };
    var opened = new TaskCompletionSource<TimeSpan>(TaskCreationOptions.RunContinuationsAsynchronously);
    var frame = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var seek = new TaskCompletionSource<TimeSpan>(TaskCreationOptions.RunContinuationsAsynchronously);
    var playback = player.PlaybackSession;
    // A paused Windows decoder can advance Position during preroll (166.7 ms for this
    // 12 fps fixture) without a seek. Capture the first ready position, not the
    // position after an arbitrary scheduler delay. Still require MediaOpened.
    bool requestedSeek = false;
    long firstReady = long.MinValue;
    long ReadyPosition()
    {
        Interlocked.CompareExchange(ref firstReady, playback.Position.Ticks, long.MinValue);
        return Interlocked.Read(ref firstReady);
    }
    playback.PlaybackStateChanged += (sender, _) =>
    {
        if (Interlocked.Read(ref firstReady) == long.MinValue && sender.PlaybackState == MediaPlaybackState.Paused)
            ReadyPosition();
    };
    playback.SeekCompleted += (sender, _) => seek.TrySetResult(sender.Position);
    player.MediaOpened += (_, _) => opened.TrySetResult(TimeSpan.FromTicks(ReadyPosition()));
    player.MediaFailed += (_, e) =>
    {
        var failure = new InvalidOperationException($"{name} MediaPlayer failure: {e.Error}");
        opened.TrySetException(failure);
        seek.TrySetException(failure);
        frame.TrySetException(failure);
    };
    player.Source = media;
    switch (await PrepareResumeAsync())
    {
        case var actual when actual != expected:
            throw new InvalidDataException($"{name}: expected {expected}, got {actual}.");
        case ResumeDisposition.InvalidProgress:
        case ResumeDisposition.OutOfRange:
            if (requestedSeek || seek.Task.IsCompletedSuccessfully)
                throw new InvalidDataException($"{name}: rejected resume caused a native seek.");
            Console.WriteLine($"Windows {name} resume boundary: {expected}; no native seek issued.");
            return;
        case ResumeDisposition.StartAtZero:
            if (requestedSeek || seek.Task.IsCompletedSuccessfully)
                throw new InvalidDataException($"{name}: zero progress triggered a seek.");
            Console.WriteLine($"Windows {name} resume boundary: explicit zero; playback starts at the beginning.");
            break;
    }
    player.VideoFrameAvailable += (_, _) => frame.TrySetResult();
    player.Play();
    await frame.Task.WaitAsync(TimeSpan.FromSeconds(15));
    if (server.Streams == 0) throw new InvalidOperationException($"{name} native playback did not fetch the fixture.");
    Console.WriteLine($"Windows {name}: MediaPlayer frame event from selected provider bytes; independently decoded identical clip: {colorful} colored pixels. No WinUI surface asserted.");

    async Task<ResumeDisposition> PrepareResumeAsync()
    {
        var start = await opened.Task.WaitAsync(TimeSpan.FromSeconds(15));
        if (start.Duration() > TimeSpan.FromMilliseconds(50))
            throw new InvalidDataException($"{name} fresh player opened at {start.TotalMilliseconds:F1} ms, not near zero.");
        if (progress is not (ProviderDiscovery.Result.Identified, >= 0L))
            return ResumeDisposition.InvalidProgress;
        var saved = TimeSpan.FromTicks(progress.Ticks.Value);
        if (saved == TimeSpan.Zero) return ResumeDisposition.StartAtZero;
        if (!playback.CanSeek || saved >= playback.NaturalDuration)
            return ResumeDisposition.OutOfRange;
        if (seek.Task.IsCompletedSuccessfully)
            throw new InvalidDataException($"{name} unexpected seek before the requested resume.");
        requestedSeek = true;
        playback.Position = saved;
        var actual = await seek.Task.WaitAsync(TimeSpan.FromSeconds(15));
        if ((actual - saved).Duration() > TimeSpan.FromMilliseconds(50))
            throw new InvalidDataException($"{name} seek should land at {saved.TotalMilliseconds} ms, got {actual.TotalMilliseconds} ms.");
        Console.WriteLine($"Windows {name} native resume: SeekCompleted at {actual.TotalMilliseconds:F1} ms from saved {saved.TotalMilliseconds:F1} ms.");
        return ResumeDisposition.SeekApplied;
    }
}

enum ResumeDisposition { InvalidProgress, OutOfRange, StartAtZero, SeekApplied }

sealed class ClipServer : IDisposable
{
    private readonly HttpListener _listener = new();
    private readonly Task _server;
    private int _streams;
    private int _stopping;
    public Uri Base { get; }
    public int Streams => Volatile.Read(ref _streams);

    public ClipServer(byte[] clip)
    {
        // One loopback, ephemeral port. No account, internet or app data.
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        Base = new Uri($"http://127.0.0.1:{((IPEndPoint)probe.LocalEndpoint).Port}/viora/");
        probe.Stop();
        _listener.Prefixes.Add(Base.AbsoluteUri);
        _listener.Start();
        _server = Serve(clip);
    }

    private async Task Serve(byte[] clip)
    {
        try
        {
            while (_listener.IsListening)
            {
                var request = await _listener.GetContextAsync();
                using var reply = request.Response;
                reply.KeepAlive = false;
                if (request.Request.Url?.AbsolutePath != "/viora/stream.mp4" || request.Request.HttpMethod is not ("GET" or "HEAD"))
                {
                    reply.StatusCode = 404;
                    reply.ContentLength64 = 0;
                    continue;
                }
                int first = 0, last = clip.Length - 1;
                string? range = request.Request.Headers["Range"];
                if (range is not null)
                {
                    var m = System.Text.RegularExpressions.Regex.Match(range, @"\Abytes=([0-9]+)-([0-9]*)\z");
                    if (!m.Success || !int.TryParse(m.Groups[1].Value, out first) ||
                        (m.Groups[2].Length != 0 && !int.TryParse(m.Groups[2].Value, out last)) ||
                        first >= clip.Length || last < first)
                    {
                        reply.StatusCode = 416;
                        reply.AddHeader("Content-Range", $"bytes */{clip.Length}");
                        reply.ContentLength64 = 0;
                        continue;
                    }
                    last = Math.Min(last, clip.Length - 1);
                    reply.StatusCode = 206;
                    reply.AddHeader("Content-Range", $"bytes {first}-{last}/{clip.Length}");
                }
                reply.ContentType = "video/mp4";
                reply.AddHeader("Accept-Ranges", "bytes");
                reply.ContentLength64 = last - first + 1;
                if (request.Request.HttpMethod == "GET")
                {
                    Interlocked.Increment(ref _streams);
                    await reply.OutputStream.WriteAsync(clip.AsMemory(first, last - first + 1));
                }
            }
        }
        catch (HttpListenerException) when (Volatile.Read(ref _stopping) != 0) { }
        catch (ObjectDisposedException) when (Volatile.Read(ref _stopping) != 0) { }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _stopping, 1) != 0) return;
        _listener.Stop();
        _server.GetAwaiter().GetResult();
        _listener.Close();
    }
}
