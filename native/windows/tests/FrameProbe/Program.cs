using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using Windows.Graphics.Imaging;
using Windows.Media.Core;
using Windows.Media.Editing;
using Windows.Media.Playback;
using Windows.Storage;

if (args.Length != 1) throw new ArgumentException("Pass the repository's synthetic loopback MP4.");
var path = Path.GetFullPath(args[0]);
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
using var server = new ClipServer(bytes);
using var media = MediaSource.CreateFromUri(new Uri(server.Base, "stream.mp4"));
using var player = new MediaPlayer { IsVideoFrameServerEnabled = true, IsMuted = true };
var frame = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
player.VideoFrameAvailable += (_, _) => frame.TrySetResult();
player.MediaFailed += (_, e) => frame.TrySetException(new InvalidOperationException($"MediaPlayer failure: {e.Error}"));
player.Source = media;
player.Play();
await frame.Task.WaitAsync(TimeSpan.FromSeconds(15));
if (server.Streams == 0) throw new InvalidOperationException("Native playback did not fetch the fixture.");
server.Dispose();
Console.WriteLine($"Windows MediaPlayer frame event from HTTP; OS decoder independently verified {colorful} colored pixels. No WinUI surface asserted.");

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
