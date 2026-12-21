using System.Buffers;

namespace GrainWire.Rules.Internal;

/// <summary>
/// An <see cref="IBufferWriter{T}"/> over arrays rented from a pool. It grows by renting a larger array and returning
/// the smaller one, so a request sized well up front is written into one rented array and copied nowhere.
/// </summary>
/// <remarks>
/// Not thread-safe. <see cref="Detach"/> hands the array over to whoever sends it; <see cref="Dispose"/> returns an
/// array that was not handed over.
/// </remarks>
internal sealed class PooledBufferWriter : IBufferWriter<byte>, IDisposable
{
    private readonly ArrayPool<byte> _pool;
    private byte[]? _buffer;
    private int _written;

    /// <summary>Rents the first array.</summary>
    /// <param name="pool">The pool the arrays come from and go back to.</param>
    /// <param name="initialCapacity">The size expected, so that the writer need not grow.</param>
    public PooledBufferWriter(ArrayPool<byte> pool, int initialCapacity)
    {
        _pool = pool;
        _buffer = pool.Rent(Math.Max(initialCapacity, 256));
    }

    /// <summary>How many bytes have been written.</summary>
    public int WrittenCount => _written;

    /// <summary>What has been written.</summary>
    public ReadOnlySpan<byte> WrittenSpan => Buffer.AsSpan(0, _written);

    private byte[] Buffer => _buffer ?? throw new ObjectDisposedException(nameof(PooledBufferWriter));

    /// <inheritdoc />
    public void Advance(int count)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        if (_written + count > Buffer.Length)
        {
            throw new InvalidOperationException("Advanced past the end of the buffer.");
        }

        _written += count;
    }

    /// <inheritdoc />
    public Memory<byte> GetMemory(int sizeHint = 0)
    {
        Reserve(sizeHint);
        return Buffer.AsMemory(_written);
    }

    /// <inheritdoc />
    public Span<byte> GetSpan(int sizeHint = 0)
    {
        Reserve(sizeHint);
        return Buffer.AsSpan(_written);
    }

    /// <summary>
    /// Hands the rented array over: from now on the caller returns it to the pool, or leaves it to the garbage
    /// collector, and <see cref="Dispose"/> does nothing.
    /// </summary>
    /// <returns>The array (larger than what was written) and the number of bytes written.</returns>
    public (byte[] Buffer, int Length) Detach()
    {
        byte[] buffer = Buffer;
        _buffer = null;
        return (buffer, _written);
    }

    /// <summary>Returns the array to the pool, unless it was handed over.</summary>
    public void Dispose()
    {
        if (_buffer is { } buffer)
        {
            _buffer = null;
            _pool.Return(buffer);
        }
    }

    private void Reserve(int sizeHint)
    {
        byte[] buffer = Buffer;
        int needed = Math.Max(sizeHint, 1);
        if (buffer.Length - _written >= needed)
        {
            return;
        }

        int size = (int)Math.Min(Array.MaxLength, Math.Max((long)buffer.Length * 2, (long)_written + needed));
        if (size - _written < needed)
        {
            throw new OutOfMemoryException("The request is too large.");
        }

        byte[] larger = _pool.Rent(size);
        buffer.AsSpan(0, _written).CopyTo(larger);
        _buffer = larger;
        _pool.Return(buffer);
    }
}
