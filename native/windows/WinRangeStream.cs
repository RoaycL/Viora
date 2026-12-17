#if DEBUG
using System;
using System.IO;
using System.Runtime.InteropServices.WindowsRuntime;
using Windows.Foundation;
using Windows.Storage.Streams;

namespace Viora.WinUI;

// Keep the projected object separate from the core cursor. Native decoder clones
// have independent positions and cancellation, yet still share one media owner.
internal sealed class WinRangeStream(HttpsMediaCursorGroup.Cursor cursor) : IRandomAccessStream
{
    public bool CanRead => cursor.CanRead;
    public bool CanWrite => false;
    public ulong Position => (ulong)cursor.Position;
    public ulong Size { get => (ulong)cursor.Size; set => throw new NotSupportedException(); }
    public void Seek(ulong position) => cursor.Seek(Offset(position));
    public IRandomAccessStream CloneStream() => new WinRangeStream(cursor.Clone());
    public IInputStream GetInputStreamAt(ulong position) => new WinRangeStream(cursor.InputAt(Offset(position)));
    public IOutputStream GetOutputStreamAt(ulong position) => throw new NotSupportedException();
    public IAsyncOperationWithProgress<uint, uint> WriteAsync(IBuffer buffer) => throw new NotSupportedException();
    public IAsyncOperation<bool> FlushAsync() => throw new NotSupportedException();

    public IAsyncOperationWithProgress<IBuffer, uint> ReadAsync(IBuffer buffer, uint count, InputStreamOptions options)
    {
        if (count > buffer.Capacity) throw new ArgumentOutOfRangeException(nameof(count));
        return AsyncInfo.Run<IBuffer, uint>((cancel, _) =>
            cursor.ReadAsync(count, (options & InputStreamOptions.Partial) != 0, ToBuffer, cancel));
    }

    private static IBuffer ToBuffer(byte[] bytes) =>
        bytes.Length == 0 ? new Windows.Storage.Streams.Buffer(1) : bytes.AsBuffer();

    private static long Offset(ulong position) => position > long.MaxValue
        ? throw new ArgumentOutOfRangeException(nameof(position)) : (long)position;

    public void Dispose() => cursor.Dispose();
}
#endif
