#if DEBUG || VIORA_ENGINE || VIORA_TRAILER_TEST
using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Viora.WinUI;

// One volatile cursor group per open media source. Clones share I/O serialization,
// not a file snapshot or a position. These objects never cache a downloaded chunk.
internal sealed class HttpsMediaCursorGroup(long size,
    Func<long, long, CancellationToken, Task<byte[]>> fetch, Action<CancellationToken, Action> authorize) : IDisposable
{
    private readonly object _gate = new();
    private readonly CancellationTokenSource _lifetime = new();
    private readonly SemaphoreSlim _oneChunk = new(1);
    private bool _closed;
    internal long Size { get; } = size >= 0 ? size : throw new ArgumentOutOfRangeException(nameof(size));
    private bool IsOpen { get { lock (_gate) return !_closed; } }

    internal Cursor Open(long position = 0)
    {
        CheckPosition(position);
        Publish(default, () => { });
        return new Cursor(this, position);
    }

    private void CheckPosition(long position)
    {
        if (position < 0 || position > Size) throw new ArgumentOutOfRangeException(nameof(position));
    }

    private void Publish(CancellationToken cancel, Action action)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_closed, this);
            cancel.ThrowIfCancellationRequested();
            authorize(cancel, action);
        }
    }

    private CancellationTokenSource ReadLifetime(CancellationToken cancel)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_closed, this);
            return CancellationTokenSource.CreateLinkedTokenSource(cancel, _lifetime.Token);
        }
    }

    private async Task<byte[]> Fetch(long first, int length, CancellationToken cancel)
    {
        await _oneChunk.WaitAsync(cancel);
        try
        {
            cancel.ThrowIfCancellationRequested();
            return await fetch(first, checked(first + (length - 1)), cancel);
        }
        finally { _oneChunk.Release(); }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_closed) return;
            _closed = true;
        }
        _lifetime.Cancel();
        _lifetime.Dispose();
    }

    internal sealed class Cursor(HttpsMediaCursorGroup owner, long position) : IDisposable
    {
        internal const int ChunkLimit = 64 * 1024;
        private const int ExactReadLimit = 1024 * 1024;
        private readonly object _gate = new();
        private long _position = position;
        private CancellationTokenSource? _read;
        private bool _closed;
        private long _revision;
        internal long Size => owner.Size;
        internal long Position { get { lock (_gate) { CheckOpen(); return _position; } } }
        internal bool CanRead { get { lock (_gate) return !_closed && owner.IsOpen; } }

        internal Cursor Clone() => owner.Open(Position);
        internal Cursor InputAt(long offset)
        {
            lock (_gate) { CheckOpen(); return owner.Open(offset); }
        }

        internal void Seek(long offset)
        {
            owner.CheckPosition(offset);
            CancellationTokenSource? pending;
            lock (_gate)
            {
                CheckOpen();
                _position = offset;
                _revision++;
                pending = _read;
            }
            Cancel(pending);
        }

        internal async Task<TResult> ReadAsync<TResult>(uint requested, bool partial, Func<byte[], TResult> publish,
            CancellationToken cancel)
        {
            long start, revision;
            int count;
            CancellationTokenSource read;
            lock (_gate)
            {
                CheckOpen();
                cancel.ThrowIfCancellationRequested();
                if (_read is not null) throw new InvalidOperationException("The cursor already has a pending read.");
                start = _position;
                revision = _revision;
                // Only an explicitly partial operation or EOF can give a short
                // read. Refuse oversized exact buffers before any I/O or cast.
                long admitted = Math.Min((long)requested, Size - start);
                if (partial) admitted = Math.Min(admitted, ChunkLimit);
                if (admitted > ExactReadLimit)
                    throw new ArgumentOutOfRangeException(nameof(requested), "Exact media reads are limited to one MiB.");
                count = checked((int)admitted);
                _read = read = owner.ReadLifetime(cancel);
            }
            try
            {
                byte[] result = new byte[count];
                int done = 0;
                while (done < count)
                {
                    int n = Math.Min(ChunkLimit, count - done);
                    byte[] bytes = await owner.Fetch(checked(start + done), n, read.Token);
                    read.Token.ThrowIfCancellationRequested();
                    if (bytes.Length != n) throw new InvalidDataException("Incomplete media chunk.");
                    bytes.CopyTo(result, done);
                    done += n;
                }
                TResult output = default!;
                lock (_gate)
                {
                    read.Token.ThrowIfCancellationRequested();
                    CheckOpen();
                    if (revision != _revision) throw new OperationCanceledException("Media cursor changed.");
                    owner.Publish(read.Token, () =>
                    {
                        output = publish(result);
                        _position = checked(start + count);
                    });
                }
                return output;
            }
            finally
            {
                lock (_gate) { _read = null; read.Dispose(); }
            }
        }

        private void CheckOpen() => ObjectDisposedException.ThrowIf(_closed, this);

        private static void Cancel(CancellationTokenSource? pending)
        {
            try { pending?.Cancel(); }
            catch (ObjectDisposedException) { }
        }

        public void Dispose()
        {
            CancellationTokenSource? pending;
            lock (_gate) { _closed = true; _revision++; pending = _read; }
            Cancel(pending);
        }
    }
}
#endif
