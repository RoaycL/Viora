#if DEBUG
using System;
using System.Buffers.Binary;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;
using Role = Viora.WinUI.ProviderDiscovery.HttpsProvider.HomeArtworkRole;

namespace Viora.WinUI;

internal static class HomeArtworkDecoder
{
    internal static async Task<WriteableBitmap?> DecodeAsync(byte[] bytes, Role role, CancellationToken cancel)
    {
        (uint maxWidth, uint maxHeight) = role switch
        {
            Role.Poster => (660u, 990u),
            Role.Backdrop => (1920u, 1080u),
            _ => throw new ArgumentOutOfRangeException(nameof(role)),
        };
        cancel.ThrowIfCancellationRequested();
        if (bytes.Length is < 4 or > 2 * 1024 * 1024 ||
            !TryReadJpegFrame(bytes, out uint width, out uint height) ||
            width > maxWidth || height > maxHeight)
            return null;

        using var input = new InMemoryRandomAccessStream();
        using (var writer = new DataWriter(input))
        {
            writer.WriteBytes(bytes);
            uint written = await writer.StoreAsync();
            writer.DetachStream();
            if (written != (uint)bytes.Length) return null;
        }
        input.Seek(0);
        cancel.ThrowIfCancellationRequested();
        try
        {
            var decoder = await BitmapDecoder.CreateAsync(BitmapDecoder.JpegDecoderId, input);
            // Enforce the decoded pixel budget before allocating the image. The
            // decoder ignores EXIF orientation below, so these are the output axes.
            if (decoder.PixelWidth != width || decoder.PixelHeight != height)
                return null;
            cancel.ThrowIfCancellationRequested();
            using var pixels = await decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8,
                BitmapAlphaMode.Premultiplied, new BitmapTransform(), ExifOrientationMode.IgnoreExifOrientation,
                ColorManagementMode.ColorManageToSRgb);
            cancel.ThrowIfCancellationRequested();
            if (pixels.PixelWidth != decoder.PixelWidth || pixels.PixelHeight != decoder.PixelHeight)
                return null;
            // A poster and the active wallpaper can reference this same XAML
            // source at once. Give the UI its own pixels before disposing the
            // short-lived WIC bitmap; changing focus needs no second decode.
            var source = new WriteableBitmap(pixels.PixelWidth, pixels.PixelHeight);
            pixels.CopyToBuffer(source.PixelBuffer);
            source.Invalidate();
            cancel.ThrowIfCancellationRequested();
            return source;
        }
        catch (Exception ex) when ((unchecked((uint)ex.HResult) & 0xFFFFFF00u) == 0x88982F00u)
        {
            cancel.ThrowIfCancellationRequested();
            return null; // Windows Imaging Component rejected the compressed image.
        }
    }

    // Inspect only segment headers before the first scan. Some codecs emit
    // process stderr on header errors. This is not an entropy-data validator.
    private static bool TryReadJpegFrame(ReadOnlySpan<byte> data, out uint width, out uint height)
    {
        width = height = 0;
        if (data.Length < 4 || data[0] != 0xFF || data[1] != 0xD8 ||
            data[^2] != 0xFF || data[^1] != 0xD9)
            return false;

        int offset = 2;
        while (offset < data.Length)
        {
            if (data[offset++] != 0xFF) return false;
            while (offset < data.Length && data[offset] == 0xFF) offset++;
            if (offset == data.Length) return false;
            byte marker = data[offset++];
            // Reject standalone/reserved markers in the pre-scan header.
            if (marker is 0x00 or 0x01 or >= 0xD0 and <= 0xD9 || data.Length - offset < 2)
                return false;
            int length = BinaryPrimitives.ReadUInt16BigEndian(data[offset..]);
            if (length < 2 || length > data.Length - offset - 2) return false; // reserve EOI

            if (marker == 0xDA)
                return width != 0 && height != 0 && length >= 8;
            if (marker is 0xC0 or 0xC1 or 0xC2)
            {
                if (width != 0 || length < 11 || data[offset + 2] != 8) return false;
                int components = data[offset + 7];
                if (components is not (1 or 3 or 4) || length != 8 + 3 * components) return false;
                height = BinaryPrimitives.ReadUInt16BigEndian(data[(offset + 3)..]);
                width = BinaryPrimitives.ReadUInt16BigEndian(data[(offset + 5)..]);
                if (width == 0 || height == 0) return false;
            }
            offset += length;
        }
        return false;
    }
}
#endif
