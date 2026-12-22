using GrainWire.Internal;
using GrainWire.Protocol;

namespace GrainWire;

/// <summary>
/// App-defined data sent by a client with a join request or a command.
/// </summary>
public readonly struct RoomPayload
{
    private readonly byte[]? _bytes;
    private readonly IRoomSerializer? _serializer;

    internal RoomPayload(byte[]? bytes, IRoomSerializer serializer)
    {
        _bytes = bytes;
        _serializer = serializer;
    }

    /// <summary>
    /// True when the client sent no data.
    /// </summary>
    public bool IsEmpty => _bytes is null || _bytes.Length == 0;

    /// <summary>
    /// The payload as the client sent it (the JSON of the <c>d</c> field, as UTF-8), or empty when there is none. From a
    /// client in MessagePack it is the JSON the gateway converted the payload to. Use it to pass the payload on unchanged, whatever the room's <see cref="IRoomSerializer"/>.
    /// </summary>
    public ReadOnlyMemory<byte> Raw => _bytes;

    /// <summary>
    /// Reads the payload as <typeparamref name="T"/>, or returns default when it is empty.
    /// </summary>
    /// <typeparam name="T">The type to read the payload as.</typeparam>
    /// <returns>The payload, or default when it is empty.</returns>
    /// <exception cref="RoomRejectedException">
    /// The payload cannot be read as <typeparamref name="T"/>. The code is <c>bad-payload</c>, the message holds at most
    /// 500 characters of the serializer's, and the serializer's exception is the inner one. The room rejects the
    /// request unless the handler catches this. The handler may have changed the state before it read the payload, so
    /// the room restores the state as its <see cref="RollbackMode"/> says. With <see cref="RollbackMode.None"/> a room with storage reloads its saved
    /// state, and an in-memory room keeps what the handler changed. The room logs the rejection once, with the
    /// serializer's exception: at Information level, or at Warning in that in-memory room.
    /// </exception>
    public T? As<T>()
    {
        if (IsEmpty)
        {
            return default;
        }

        try
        {
            return (T?)_serializer!.Deserialize(_bytes!, typeof(T));
        }
        catch (Exception ex)
        {
            throw new RoomRejectedException(PayloadRejection.Reason("The payload could not be read", ex), Wire.Codes.BadPayload, ex);
        }
    }
}
