// Posters for the engine pages: the engine says which URL and headers (sized on
// the server; fnOS needs its token header), this keeps them on disk keyed by
// item, poster version and width — never by URL, so no token lands in a file
// name. Four downloads at a time. No WinUI here (tested on Linux).
using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Generic;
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
    internal const int MaxBytes = 32 * 1024 * 1024;

    // A server may ignore maxWidth or return a portrait for a landscape card.
    // Use the oriented dimensions and constrain both axes without upscaling.
    internal static (int Width, int Height)? DecodeSize(uint width, uint height, int requestedWidth)
    {
        if (width is 0 or > 16384 || height is 0 or > 16384 || (ulong)width * height > 32 * 1024 * 1024
            || requestedWidth <= 0) return null;
        var scale = Math.Min(1, Math.Min((double)requestedWidth / width, Math.Min(2160, requestedWidth * 2.0) / height));
        return (Math.Max(1, (int)Math.Round(width * scale)), Math.Max(1, (int)Math.Round(height * scale)));
    }

    private static readonly HttpClient Http = new();
    private readonly Stack<TaskCompletionSource> _waiting = new();
    private int _free = 4;

    /// <summary>Four at a time, and the last one asked for goes first: that is what the page now open shows.</summary>
    private Task Enter()
    {
        lock (_waiting)
        {
            if (_free > 0) { _free--; return Task.CompletedTask; }
            var turn = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _waiting.Push(turn);
            return turn.Task;
        }
    }

    private void Leave()
    {
        lock (_waiting)
            if (_waiting.TryPop(out var next)) next.SetResult(); else _free++;
    }
    private readonly ConcurrentDictionary<string, Lazy<Task<string?>>> _loading = new();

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

    private async Task<string?> Fetch(string key, Func<Task<PlaybackRequest?>> source)
    {
        var path = Path.Combine(dir, key);
        if (System.IO.File.Exists(path)) return path;
        // GetOrAdd may invoke the factory several times. Only start the winning request,
        // and never let a late waiter remove a newer retry for the same file.
        var pending = _loading.GetOrAdd(key, _ => new(() => Download(source, path)));
        try { return await pending.Value.ConfigureAwait(false); }
        finally { _loading.TryRemove(new(key, pending)); }
    }

    private async Task<string?> Download(Func<Task<PlaybackRequest?>> source, string path)
    {
        await Enter();
        try
        {
            if (System.IO.File.Exists(path)) return path;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var token = timeout.Token;
            if (await source().WaitAsync(token) is not { } req) return null;
            using var message = new HttpRequestMessage(HttpMethod.Get, req.Url);
            foreach (var h in req.Headers) message.Headers.TryAddWithoutValidation(h.Name, h.Value);
            // ResponseHeadersRead ends HttpClient.Timeout at the headers, before any pixels.
            using var response = await Http.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode || response.Content.Headers.ContentLength is 0 or > MaxBytes) return null;
            if (response.Content.Headers.ContentType?.MediaType is { } type && !type.StartsWith("image/", StringComparison.OrdinalIgnoreCase)) return null;
            Directory.CreateDirectory(dir);
            await using var body = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
            var part = path + "." + Environment.ProcessId + ".part";
            try
            {
                await using (var file = System.IO.File.Create(part))
                    if (!await CopyImage(body, file, token).ConfigureAwait(false)) return null;
                System.IO.File.Move(part, path, overwrite: true);
            }
            finally { System.IO.File.Delete(part); }
            return path;
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            System.Diagnostics.Debug.WriteLine($"poster request: {e.GetType().Name} 0x{e.HResult:X8}");
            return null;
        }
        finally
        {
            Leave();
        }
    }

    // Chunked responses may provide no Content-Length.
    internal static async Task<bool> CopyImage(Stream body, Stream file, CancellationToken token)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
        try
        {
            var total = 0;
            while (true)
            {
                var n = await body.ReadAsync(buffer.AsMemory(), token).ConfigureAwait(false);
                if (n == 0) return total > 0;
                total += n;
                if (total > MaxBytes) return false;
                await file.WriteAsync(buffer.AsMemory(0, n), token).ConfigureAwait(false);
            }
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }
}
