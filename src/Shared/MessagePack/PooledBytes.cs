using System.Buffers;

#if GRAINWIRE_CLIENT
namespace GrainWire.Client.Internal;
#else
namespace GrainWire.Server.Internal;
#endif

/// <summary>
/// A growing buffer on the shared array pool, for bytes that are written in order and patched afterwards. The default
/// value is an empty buffer that has rented nothing yet.
/// </summary>
/// <remarks>
/// A mutable struct: pass it by <c>ref</c>, never copy it, since two copies would return the same array twice. A
/// <c>using</c> variable cannot be passed by <c>ref</c>, so an owner disposes it in a <c>finally</c>. A span taken from
/// it is good only until the next call that writes.
/// </remarks>
internal struct PooledBytes : IDisposable
{
    private const int MinimumCapacity = 256;

    private byte[]? _buffer;

    /// <summary>Rents room for <paramref name="capacity"/> bytes at once, for a caller that can tell the size.</summary>
    public PooledBytes(int capacity)
    {
        _buffer = ArrayPool<byte>.Shared.Rent(Math.Max(capacity, MinimumCapacity));
    }

    /// <summary>How many bytes have been written.</summary>
    public int Length { get; private set; }

    public readonly ReadOnlySpan<byte> WrittenSpan => _buffer.AsSpan(0, Length);

    /// <summary>What <see cref="WrittenSpan"/> has, for a call that takes memory. Good only until the next call that writes.</summary>
    public readonly ReadOnlyMemory<byte> WrittenMemory => _buffer.AsMemory(0, Length);

    /// <summary>The written bytes from <paramref name="start"/> on, to change in place.</summary>
    public readonly Span<byte> WrittenFrom(int start) => _buffer.AsSpan(0, Length)[start..];

    /// <summary>
    /// Free room after the written bytes, at least <paramref name="size"/> bytes of it. <see cref="Advance"/> then
    /// says how much was used.
    /// </summary>
    public Span<byte> GetSpan(int size)
    {
        if (_buffer is null || _buffer.Length - Length < size)
        {
            Grow(size);
        }

        return _buffer.AsSpan(Length);
    }

    /// <summary>What <see cref="GetSpan"/> returns, for a writer that takes memory.</summary>
    public Memory<byte> GetMemory(int size)
    {
        if (_buffer is null || _buffer.Length - Length < size)
        {
            Grow(size);
        }

        return _buffer.AsMemory(Length);
    }

    /// <summary>Counts <paramref name="count"/> bytes of the last <see cref="GetSpan"/> as written.</summary>
    public void Advance(int count)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(count, (_buffer?.Length ?? 0) - Length);
        Length += count;
    }

    public void Append(byte value)
    {
        byte[]? buffer = _buffer;
        if (buffer is null || Length >= buffer.Length)
        {
            Grow(1);
            buffer = _buffer!; // Grow has just rented it.
        }

        buffer[Length++] = value;
    }

    /// <summary>Copies <paramref name="bytes"/>, which must not be a span of this buffer: growing returns its array.</summary>
    public void Append(ReadOnlySpan<byte> bytes)
    {
        bytes.CopyTo(GetSpan(bytes.Length));
        Length += bytes.Length;
    }

    /// <summary>
    /// Moves the bytes from <paramref name="position"/> on up by <paramref name="count"/>. The bytes in the gap are
    /// whatever was there; the caller writes them.
    /// </summary>
    public void InsertGap(int position, int count)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        GetSpan(count);
        _buffer.AsSpan(position, Length - position).CopyTo(_buffer.AsSpan(position + count));
        Length += count;
    }

    /// <summary>Drops the written bytes from <paramref name="length"/> on. The array is kept.</summary>
    public void Truncate(int length)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(length, Length);
        Length = length;
    }

    public readonly byte[] ToArray() => WrittenSpan.ToArray();

    /// <summary>Returns the array to the pool and leaves an empty buffer, which may be used and disposed again.</summary>
    public void Dispose()
    {
        byte[]? buffer = _buffer;
        _buffer = null;
        Length = 0;
        if (buffer is not null)
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private void Grow(int size)
    {
        long needed = (long)Length + size;
        long doubled = Math.Min(2L * (_buffer?.Length ?? 0), Array.MaxLength);
        long capacity = Math.Max(Math.Max(needed, doubled), MinimumCapacity);

        // Past int.MaxValue the cast throws, and past the largest array the pool does: no caller gets a short span.
        byte[] larger = ArrayPool<byte>.Shared.Rent(checked((int)capacity));
        if (_buffer is not null)
        {
            _buffer.AsSpan(0, Length).CopyTo(larger);
            ArrayPool<byte>.Shared.Return(_buffer);
        }

        _buffer = larger;
    }
}
