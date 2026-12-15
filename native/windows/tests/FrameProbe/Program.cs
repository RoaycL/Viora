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

if (args.Length != 2) throw new ArgumentException("Pass the Rust core DLL and synthetic loopback MP4.");
var corePath = Path.GetFullPath(args[0]);
var core = NativeLibrary.Load(corePath);
NativeLibrary.SetDllImportResolver(typeof(ProviderDiscovery).Assembly, (name, _, _) =>
    name == "viora_core" ? core : IntPtr.Zero);
var path = Path.GetFullPath(args[1]);
if (new FileInfo(path).Length != 2507) throw new InvalidDataException("Invalid fixture length.");
var bytes = await File.ReadAllBytesAsync(path);
if (!Convert.ToHexString(SHA256.HashData(bytes)).Equals(
     "16b7614123344644d1f37a71d4b3f3333ae9d950d508c99599e6459ecfaabf54", StringComparison.OrdinalIgnoreCase))
    throw new InvalidDataException("This probe accepts only the generated fixture.");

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
using var fixture = new ProviderLoopbackFixture(bytes);
var deadline = TimeSpan.FromSeconds(5);
foreach (var (provider, name, scenario) in new[] { (1, "Emby", "valid-emby"), (2, "Jellyfin", "jellyfin") })
{
    var origin = new Uri(fixture.BaseUri, $"login/{scenario}/");
    var login = await ProviderDiscovery.SignInFixtureAsync(origin, provider, deadline, default);
    var account = login.Session ?? throw new InvalidOperationException($"{name} sign-in: {login.Result}");
    var views = await ProviderDiscovery.ListFixtureViewsAsync(account, deadline, default);
    var view = views.Views?.SingleOrDefault(row => row.Id == "films") ?? throw new InvalidOperationException($"{name} views: {views.Result}");
    var catalog = await ProviderDiscovery.ListFixtureItemsAsync(account, view, deadline, default);
    var movie = catalog.Items?.SingleOrDefault(row => row.Id == "a" && row.Type == "Movie")
        ?? throw new InvalidOperationException($"{name} catalog: {catalog.Result}");
    var resolved = await ProviderDiscovery.ReadFixturePlaybackInfoAsync(account, movie, "second", deadline, default);
    if (resolved.Playback is not { Version: "second", Session: "visit" } ticket)
        throw new InvalidOperationException($"{name} selected source: {resolved.Result}");
    var stream = await ProviderDiscovery.ReadFixtureClipAsync(account, ticket, null, deadline, default);
    if (stream.Bytes is not { } received || !received.AsSpan().SequenceEqual(bytes))
        throw new InvalidDataException($"{name} transfer did not return the selected clip: {stream.Result}");

    // Serve precisely the provider response, never the original file as a fallback.
    using var server = new ClipServer(received);
    using var media = MediaSource.CreateFromUri(new Uri(server.Base, "stream.mp4"));
    using var player = new MediaPlayer { IsVideoFrameServerEnabled = true, IsMuted = true };
    var frame = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    player.VideoFrameAvailable += (_, _) => frame.TrySetResult();
    player.MediaFailed += (_, e) => frame.TrySetException(new InvalidOperationException($"{name} MediaPlayer failure: {e.Error}"));
    player.Source = media;
    player.Play();
    await frame.Task.WaitAsync(TimeSpan.FromSeconds(15));
    if (server.Streams == 0) throw new InvalidOperationException($"{name} native playback did not fetch the fixture.");
    Console.WriteLine($"Windows {name}: MediaPlayer frame event from selected provider bytes; independently decoded identical clip: {colorful} colored pixels. No WinUI surface asserted.");
}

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
