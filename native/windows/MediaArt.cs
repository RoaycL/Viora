#if VIORA_ENGINE
using System;
using System.Buffers;
using System.IO;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using Viora.WinUI.EngineTrial;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace Viora.WinUI;

/// <summary>Each decode belongs to one slot. Detach it before releasing the native surface.</summary>
internal sealed class DecodedArt(SoftwareBitmapSource source, int width, int height) : IDisposable
{
    public SoftwareBitmapSource Source => source;
    public int PixelWidth => width;
    public int PixelHeight => height;
    public long Bytes => 4L * width * height;
    public void Dispose() => source.Dispose();
}

/// <summary>Pages can retain the file on Back without keeping its decoded surface.</summary>
internal sealed record MediaArt(string Path, int Width)
{
    // Disk hits bypass the HTTP queue. Limit concurrent WIC decodes even on a warm wall.
    private static readonly SemaphoreSlim Decoders = new(2, 2);

    private static long _backdrops, _homeLogos, _decodedTotal;
    public static long BackdropBytes => Interlocked.Read(ref _backdrops);
    public static long DecodedBytesTotal => Interlocked.Read(ref _decodedTotal);
    public static long HomeLogoBytes => Interlocked.Read(ref _homeLogos);

    public static void SetBackdrop(Image image, ref DecodedArt? current, DecodedArt? next) =>
        Replace(image, ref current, next, ref _backdrops);
    public static void SetHomeLogo(Image image, ref DecodedArt? current, DecodedArt? next) =>
        Replace(image, ref current, next, ref _homeLogos);

    private static void Replace(Image image, ref DecodedArt? current, DecodedArt? next, ref long bytes)
    {
        var old = current;
        if (ReferenceEquals(old, next)) return;
        image.Source = next?.Source;
        current = next;
        Interlocked.Add(ref bytes, (next?.Bytes ?? 0) - (old?.Bytes ?? 0));
        old?.Dispose();
    }

    // These are RGBA estimates at the XAML slots, not physical GPU allocation.
    // decodedBytesTotal counts throughput and can grow while all slots are empty.
    public static object Statistics => new
    {
        activeCards = Volatile.Read(ref CardPicture.Active),
        decodedCards = Volatile.Read(ref CardPicture.Decoded),
        cardBytes = Interlocked.Read(ref CardPicture.Bytes),
        previewPixels = Mpv.PlayerPreview.ActivePixels,
        backdropBytes = BackdropBytes,
        homeLogoBytes = HomeLogoBytes,
        decodedBytesTotal = DecodedBytesTotal,
        decoding = 2 - Decoders.CurrentCount,
    };

    public async Task<DecodedArt?> Decode(CancellationToken cancel = default)
    {
        await Decoders.WaitAsync(cancel);
        SoftwareBitmap? pixels = null;
        SoftwareBitmapSource? source = null;
        try
        {
            pixels = await ReadPixels(cancel);
            if (pixels is null) return null;
            cancel.ThrowIfCancellationRequested();
            source = new SoftwareBitmapSource();
            var art = new DecodedArt(source, pixels.PixelWidth, pixels.PixelHeight);
            // WinUI can read these pixels again after reattachment or device loss.
            // SetBitmapAsync transfers them to the source, which closes them on Dispose.
            var upload = source.SetBitmapAsync(pixels);
            pixels = null;
            await upload;
            cancel.ThrowIfCancellationRequested();
            Interlocked.Add(ref _decodedTotal, art.Bytes);
            source = null;
            return art;
        }
        catch (Exception e) when (e is not (OutOfMemoryException or OperationCanceledException))
        {
            System.Diagnostics.Debug.WriteLine($"artwork decode: {e.GetType().Name} 0x{e.HResult:X8}");
            return null;
        }
        finally
        {
            Decoders.Release();
            source?.Dispose();
            pixels?.Dispose();
        }
    }

    // FileRandomAccessStream + WIC keeps file-backed clones alive until GC. Give WIC
    // a bounded memory stream instead, close the file before decoding, and use this
    // decoder for the pixels too (BitmapImage.SetSourceAsync retained a second copy).
    private async Task<SoftwareBitmap?> ReadPixels(CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        using var input = new InMemoryRandomAccessStream();
        using (var file = new FileStream(Path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete,
                   bufferSize: 1, useAsync: true))
        {
            var fileLength = file.Length;
            if (fileLength is <= 0 or > PosterCache.MaxBytes) return null;
            var length = (int)fileLength;
            var data = ArrayPool<byte>.Shared.Rent(length);
            try
            {
                await file.ReadExactlyAsync(data.AsMemory(0, length), cancel).ConfigureAwait(false);
                if (await input.WriteAsync(data.AsBuffer(0, length)) != (uint)length) throw new EndOfStreamException();
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(data);
            }
        }
        cancel.ThrowIfCancellationRequested();
        input.Seek(0);
        var decoder = await BitmapDecoder.CreateAsync(input);
        if (PosterCache.DecodeSize(decoder.OrientedPixelWidth, decoder.OrientedPixelHeight, Width) is not { } size)
            return null;
        // WIC scales in source coordinates, before applying EXIF orientation.
        var swapped = decoder.PixelWidth != decoder.OrientedPixelWidth;
        var transform = new BitmapTransform
        {
            ScaledWidth = (uint)(swapped ? size.Height : size.Width),
            ScaledHeight = (uint)(swapped ? size.Width : size.Height),
        };
        cancel.ThrowIfCancellationRequested();
        return await decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied,
            transform, ExifOrientationMode.RespectExifOrientation, ColorManagementMode.ColorManageToSRgb);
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
    private DecodedArt? _art;
    // The hero can reuse the file, never the card's disposable XAML surface.
    internal Task<MediaArt?>? Current { get; private set; }

    public void Show(bool visible)
    {
        if (visible == (_active is not null)) return;
        if (!visible)
        {
            _active!.Cancel();
            _active.Dispose();
            _active = null;
            Current = null;
            Interlocked.Decrement(ref Active);
            if (_art is { } old)
            {
                _art = null;
                image.Source = null;
                Interlocked.Decrement(ref Decoded);
                Interlocked.Add(ref Bytes, -old.Bytes);
                old.Dispose();
            }
            return;
        }
        _active = new();
        Interlocked.Increment(ref Active);
        Current = Load(_active.Token);
    }

    private async Task<MediaArt?> Load(CancellationToken cancel)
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
            if (cancel.IsCancellationRequested) { source?.Dispose(); return null; }
            if (source is not null)
            {
                _art = source;
                Interlocked.Increment(ref Decoded);
                Interlocked.Add(ref Bytes, source.Bytes);
                image.Source = source.Source;
            }
            if (cancel.IsCancellationRequested) return null;
            if (fallback is not null) fallback.Visibility = source is null ? Visibility.Visible : Visibility.Collapsed;
            return source is null ? null : art;
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            System.Diagnostics.Debug.WriteLine($"card picture: {e.GetType().Name} 0x{e.HResult:X8}");
            if (!cancel.IsCancellationRequested && fallback is not null) fallback.Visibility = Visibility.Visible;
        }
        return null;
    }
}
#endif
