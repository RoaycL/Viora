#if DEBUG
using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;
using Role = Viora.WinUI.ProviderDiscovery.HttpsProvider.HomeArtworkRole;

namespace Viora.WinUI;

internal static class HomeArtworkDecoder
{
    internal static async Task<SoftwareBitmapSource?> DecodeAsync(byte[] bytes, Role role, CancellationToken cancel)
    {
        (uint maxWidth, uint maxHeight) = role switch
        {
            Role.Poster => (660u, 990u),
            Role.Backdrop => (1920u, 1080u),
            _ => throw new ArgumentOutOfRangeException(nameof(role)),
        };
        cancel.ThrowIfCancellationRequested();
        if (bytes.Length is < 4 or > 2 * 1024 * 1024) return null;

        using var input = new InMemoryRandomAccessStream();
        using (var writer = new DataWriter(input))
        {
            writer.WriteBytes(bytes);
            await writer.StoreAsync();
            writer.DetachStream();
        }
        input.Seek(0);
        cancel.ThrowIfCancellationRequested();
        try
        {
            var decoder = await BitmapDecoder.CreateAsync(BitmapDecoder.JpegDecoderId, input);
            // Enforce the decoded pixel budget before allocating the image. The
            // decoder ignores EXIF orientation below, so these are the output axes.
            if (decoder.PixelWidth == 0 || decoder.PixelWidth > maxWidth ||
                decoder.PixelHeight == 0 || decoder.PixelHeight > maxHeight)
                return null;
            cancel.ThrowIfCancellationRequested();
            using var pixels = await decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8,
                BitmapAlphaMode.Premultiplied, new BitmapTransform(), ExifOrientationMode.IgnoreExifOrientation,
                ColorManagementMode.ColorManageToSRgb);
            cancel.ThrowIfCancellationRequested();
            if (pixels.PixelWidth != decoder.PixelWidth || pixels.PixelHeight != decoder.PixelHeight)
                return null;
            var source = new SoftwareBitmapSource();
            await source.SetBitmapAsync(pixels);
            cancel.ThrowIfCancellationRequested();
            return source;
        }
        catch (Exception ex) when ((unchecked((uint)ex.HResult) & 0xFFFFFF00u) == 0x88982F00u)
        {
            cancel.ThrowIfCancellationRequested();
            return null; // Windows Imaging Component rejected the compressed image.
        }
    }
}
#endif
