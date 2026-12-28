#if VIORA_ENGINE
using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using Viora.WinUI.EngineTrial;
using Windows.Graphics.Imaging;
using Windows.Storage;
using Windows.Storage.Streams;

namespace Viora.WinUI;

/// <summary>Pages can retain the file on Back without keeping its decoded surface.</summary>
internal sealed record MediaArt(string Path, int Width)
{
    // Disk hits bypass the HTTP queue. Limit concurrent WIC decodes even on a warm wall.
    private static readonly SemaphoreSlim Decoders = new(2, 2);

    // A snapshot of live card slots, not a registry of controls or XAML surfaces.
    public static object Statistics => new
    {
        activeCards = Volatile.Read(ref CardPicture.Active),
        decodedCards = Volatile.Read(ref CardPicture.Decoded),
        cardBytes = Interlocked.Read(ref CardPicture.Bytes),
        decoding = 2 - Decoders.CurrentCount,
    };

    public async Task<BitmapImage?> Decode(CancellationToken cancel = default)
    {
        await Decoders.WaitAsync(cancel);
        try
        {
            cancel.ThrowIfCancellationRequested();
            using var file = await FileRandomAccessStream.OpenAsync(Path, FileAccessMode.Read);
            if (file.Size is 0 or > PosterCache.MaxBytes) return null;
            cancel.ThrowIfCancellationRequested();
            var decoder = await BitmapDecoder.CreateAsync(file);
            if (PosterCache.DecodeSize(decoder.OrientedPixelWidth, decoder.OrientedPixelHeight, Width) is not { } size)
                return null;
            var image = new BitmapImage
            {
                AutoPlay = false,
                DecodePixelWidth = size.Width,
                DecodePixelHeight = size.Height,
            };
            cancel.ThrowIfCancellationRequested();
            file.Seek(0);
            await image.SetSourceAsync(file);
            return image;
        }
        catch (Exception e) when (e is not (OutOfMemoryException or OperationCanceledException))
        {
            System.Diagnostics.Debug.WriteLine($"artwork decode: {e.GetType().Name} 0x{e.HResult:X8}");
            return null;
        }
        finally { Decoders.Release(); }
    }
}

/// <summary>One card, active only inside the viewport and its prefetch margin.</summary>
internal sealed class CardPicture(Image image, Func<Task<MediaArt?>> file, TextBlock? fallback = null)
{
    // A fast fling should not queue an entire library behind the four HTTP slots.
    private static readonly SemaphoreSlim Readers = new(8, 8);
    internal static int Active, Decoded;
    internal static long Bytes;
    private CancellationTokenSource? _active;
    private long _bytes;

    public void Show(bool visible)
    {
        if (visible == (_active is not null)) return;
        if (!visible)
        {
            _active!.Cancel();
            _active.Dispose();
            _active = null;
            Interlocked.Decrement(ref Active);
            if (_bytes > 0)
            {
                Interlocked.Decrement(ref Decoded);
                Interlocked.Add(ref Bytes, -_bytes);
                _bytes = 0;
            }
            image.Source = null;
            return;
        }
        _active = new();
        Interlocked.Increment(ref Active);
        _ = Load(_active.Token);
    }

    private async Task Load(CancellationToken cancel)
    {
        try
        {
            await Readers.WaitAsync(cancel);
            MediaArt? art;
            try
            {
                cancel.ThrowIfCancellationRequested();
                art = await file();
            }
            finally { Readers.Release(); }
            var source = art is null ? null : await art.Decode(cancel);
            if (cancel.IsCancellationRequested) return;
            image.Source = source;
            if (cancel.IsCancellationRequested) return;
            if (source is { PixelWidth: > 0, PixelHeight: > 0 })
            {
                _bytes = 4L * source.PixelWidth * source.PixelHeight;
                Interlocked.Increment(ref Decoded);
                Interlocked.Add(ref Bytes, _bytes);
            }
            if (fallback is not null) fallback.Visibility = source is null ? Visibility.Visible : Visibility.Collapsed;
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            System.Diagnostics.Debug.WriteLine($"card picture: {e.GetType().Name} 0x{e.HResult:X8}");
            if (!cancel.IsCancellationRequested && fallback is not null) fallback.Visibility = Visibility.Visible;
        }
    }
}
#endif
