using System.Buffers;
using System.Net;
using System.Net.Http.Headers;

namespace GrainWire.Rules.Internal;

/// <summary>
/// A request body in an array rented from a pool, sent with a <c>Content-Length</c>. The array goes back to the pool
/// only when no write of it can still be running.
/// </summary>
/// <remarks>
/// A handler can still be writing the body after <c>SendAsync</c> has failed or been cancelled (a write that ignores
/// the cancellation, or a body sent on after the answer came). An array returned to the pool then would be rented by
/// the next request and overwritten while it is still being sent. So <see cref="Release"/> returns it only when no
/// write is running, and otherwise leaves it to the garbage collector; a write that would start after
/// <see cref="Release"/> fails instead of reading the array.
/// </remarks>
internal sealed class PooledRequestContent : HttpContent
{
    private static readonly MediaTypeHeaderValue s_json = new("application/json");

    private readonly ArrayPool<byte> _pool;
    private readonly int _offset;
    private readonly int _length;
    private readonly Lock _gate = new();
    private byte[]? _buffer;
    private int _writing;
    private bool _released;

    /// <summary>Takes over a rented array.</summary>
    /// <param name="pool">The pool the array goes back to.</param>
    /// <param name="buffer">The array.</param>
    /// <param name="offset">Where the body starts in it.</param>
    /// <param name="length">The length of the body.</param>
    public PooledRequestContent(ArrayPool<byte> pool, byte[] buffer, int offset, int length)
    {
        _pool = pool;
        _buffer = buffer;
        _offset = offset;
        _length = length;
        Headers.ContentType = s_json;
    }

    /// <summary>Whether the array went back to the pool: false while it is held, or when it was left to the collector.</summary>
    internal bool Returned { get; private set; }

    /// <summary>
    /// Gives the array up: it goes back to the pool when no write is running, else to the garbage collector. Every
    /// write that starts later fails. Called once the call is over, however it ended; calling it again does nothing.
    /// </summary>
    public void Release()
    {
        byte[]? toReturn = null;
        lock (_gate)
        {
            if (_released)
            {
                return;
            }

            _released = true;
            if (_writing == 0)
            {
                toReturn = _buffer;
            }

            _buffer = null;
        }

        if (toReturn is not null)
        {
            _pool.Return(toReturn);
            Returned = true;
        }
    }

    /// <inheritdoc />
    protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken)
    {
        byte[] buffer = BeginWrite();
        try
        {
            await stream.WriteAsync(buffer.AsMemory(_offset, _length), cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            EndWrite();
        }
    }

    /// <inheritdoc />
    protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
        SerializeToStreamAsync(stream, context, CancellationToken.None);

    /// <inheritdoc />
    protected override void SerializeToStream(Stream stream, TransportContext? context, CancellationToken cancellationToken)
    {
        byte[] buffer = BeginWrite();
        try
        {
            stream.Write(buffer, _offset, _length);
        }
        finally
        {
            EndWrite();
        }
    }

    /// <inheritdoc />
    protected override bool TryComputeLength(out long length)
    {
        length = _length;
        return true;
    }

    /// <inheritdoc />
    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            Release();
        }

        base.Dispose(disposing);
    }

    private byte[] BeginWrite()
    {
        lock (_gate)
        {
            if (_buffer is not { } buffer)
            {
                throw new ObjectDisposedException(nameof(PooledRequestContent), "The request body was released: its call is over.");
            }

            _writing++;
            return buffer;
        }
    }

    private void EndWrite()
    {
        lock (_gate)
        {
            _writing--;
        }
    }
}
