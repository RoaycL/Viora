// Posters for the engine pages: the engine says which URL and headers (sized on
// the server; fnOS needs its token header), this keeps them on disk keyed by
// item, poster version and width — never by URL, so no token lands in a file
// name. Four downloads at a time. No WinUI here (tested on Linux).
using System;
using System.Collections.Concurrent;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using uniffi.viora_engine;

namespace Viora.WinUI.EngineTrial;

internal sealed class PosterCache(string dir, Func<MediaItem, uint, Task<PlaybackRequest?>> request)
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(15) };
    private readonly SemaphoreSlim _gate = new(4);
    private readonly ConcurrentDictionary<string, Task<string?>> _loading = new();

    public static string Key(MediaItem item, uint width) =>
        Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes($"{item.Id}|{item.PrimaryImageTag}|{width}"))).ToLowerInvariant();

    /// <summary>The poster file, downloading it first if needed; null when the title has none or it can't be had.</summary>
    public Task<string?> File(MediaItem item, uint width) =>
        string.IsNullOrEmpty(item.PrimaryImageTag)
            ? Task.FromResult<string?>(null)
            : Fetch(Key(item, width), () => request(item, width));

    /// <summary>
    /// Any other image (a backdrop, a TMDB picture): <paramref name="identity"/> names it
    /// (item, image version, size; never a URL with a token), <paramref name="source"/> says where it is.
    /// </summary>
    public Task<string?> File(string identity, Func<Task<PlaybackRequest?>> source) =>
        Fetch(Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(identity))).ToLowerInvariant(), source);

    private Task<string?> Fetch(string key, Func<Task<PlaybackRequest?>> source)
    {
        var path = Path.Combine(dir, key);
        if (System.IO.File.Exists(path)) return Task.FromResult<string?>(path);
        return _loading.GetOrAdd(key, k => Download(source, path).ContinueWith(t =>
        {
            _loading.TryRemove(k, out _);
            return t.IsCompletedSuccessfully ? t.Result : null;
        }, TaskScheduler.Default));
    }

    private async Task<string?> Download(Func<Task<PlaybackRequest?>> source, string path)
    {
        await _gate.WaitAsync();
        try
        {
            if (await source() is not { } req) return null;
            using var message = new HttpRequestMessage(HttpMethod.Get, req.Url);
            foreach (var h in req.Headers) message.Headers.TryAddWithoutValidation(h.Name, h.Value);
            using var response = await Http.SendAsync(message, HttpCompletionOption.ResponseHeadersRead);
            if (!response.IsSuccessStatusCode) return null;
            if (response.Content.Headers.ContentType?.MediaType is { } type && !type.StartsWith("image/", StringComparison.OrdinalIgnoreCase)) return null;
            Directory.CreateDirectory(dir);
            var part = path + ".part";
            await using (var file = System.IO.File.Create(part))
                await response.Content.CopyToAsync(file);
            System.IO.File.Move(part, path, overwrite: true);
            return path;
        }
        catch (Exception e) when (e is HttpRequestException or IOException or TaskCanceledException or EngineException)
        {
            return null;
        }
        finally
        {
            _gate.Release();
        }
    }
}
