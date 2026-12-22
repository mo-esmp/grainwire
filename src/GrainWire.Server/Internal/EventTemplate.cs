using System.Buffers;
using System.Buffers.Text;
using System.Text;
using System.Text.Json;
using GrainWire.Internal;
using GrainWire.Protocol;

namespace GrainWire.Server.Internal;

/// <summary>
/// One sequenced event in one format, pre-rendered so that sending it to many connections only splices in each
/// player's <c>seq</c>.
/// </summary>
internal readonly struct EventTemplate
{
    // t, room, ri, se and seq. A kept event has h too, and one with a payload has d.
    private const int RequiredFields = 5;

    private readonly byte[] _head;
    private readonly byte[] _tail;
    private readonly WireFormat _format;

    /// <summary>Renders what every member's copy of the event has in common.</summary>
    /// <param name="batch">The batch the event came in.</param>
    /// <param name="item">The event.</param>
    /// <param name="format">The format of the connections it is for.</param>
    /// <exception cref="JsonException">
    /// The format is MessagePack, and the payload the room's serializer wrote is not JSON, or holds what MessagePack
    /// cannot carry: see <see cref="JsonToMessagePack"/>. The JSON template takes any payload as it is.
    /// </exception>
    public EventTemplate(DeliveryBatch batch, DeliveryItem item, WireFormat format)
    {
        _format = format;
        if (format == WireFormat.MessagePack)
        {
            (_head, _tail) = RenderMessagePack(batch, item);
            return;
        }

        ArrayBufferWriter<byte> buffer = new(160);
        using (Utf8JsonWriter writer = new(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("t", item.Type);
            writer.WriteString("room", UserChannel.WireName(batch.Room));
            writer.WriteString("ri", batch.Incarnation);
            writer.WriteString("se", batch.Epoch);
            writer.WritePropertyName("seq");
            writer.Flush();
        }

        _head = buffer.WrittenSpan.ToArray();

        // What follows the sequence number is the same for every member: the history position of a kept event, the
        // payload, and the closing brace.
        Span<byte> digits = stackalloc byte[20];
        int historyLength = 0;
        if (item.History > 0)
        {
            Utf8Formatter.TryFormat(item.History, digits, out int written);
            historyLength = HistoryName.Length + written;
        }

        ReadOnlySpan<byte> data = item.Data;
        _tail = new byte[historyLength + (data.Length > 0 ? DataName.Length + data.Length : 0) + 1];
        Span<byte> tail = _tail;
        if (historyLength > 0)
        {
            HistoryName.CopyTo(tail);
            digits[..(historyLength - HistoryName.Length)].CopyTo(tail[HistoryName.Length..]);
            tail = tail[historyLength..];
        }

        if (data.Length > 0)
        {
            DataName.CopyTo(tail);
            data.CopyTo(tail[DataName.Length..]);
        }

        _tail[^1] = (byte)'}';
    }

    private static ReadOnlySpan<byte> HistoryName => ",\"h\":"u8;

    private static ReadOnlySpan<byte> DataName => ",\"d\":"u8;

    /// <summary>False for the default value, which is no template: a template is made when the first connection needs it.</summary>
    public bool IsMade => _head is not null;

    /// <summary>
    /// The length of what <see cref="Render"/> returns for this <paramref name="seq"/>. Nothing is copied, so an
    /// event that is too large to send is found before a copy of it is made for every member.
    /// </summary>
    public int Length(long seq)
    {
        Span<byte> number = stackalloc byte[20];
        return _head.Length + WriteNumber(number, seq) + _tail.Length;
    }

    public byte[] Render(long seq)
    {
        Span<byte> number = stackalloc byte[20];
        int written = WriteNumber(number, seq);
        byte[] result = new byte[_head.Length + written + _tail.Length];
        _head.CopyTo(result, 0);
        number[..written].CopyTo(result.AsSpan(_head.Length));
        _tail.CopyTo(result, _head.Length + written);
        return result;
    }

    /// <summary>Writes the sequence number as the format has it, and returns its length: 20 bytes hold every one.</summary>
    private int WriteNumber(Span<byte> destination, long seq)
    {
        if (_format == WireFormat.MessagePack)
        {
            return MessagePackCode.WriteInteger(destination, seq);
        }

        Utf8Formatter.TryFormat(seq, destination, out int written);
        return written;
    }

    /// <summary>
    /// The same event in MessagePack, with the fields in the same order. A map says in front how many entries it has,
    /// so the head knows what the tail holds; nothing closes it.
    /// </summary>
    private static (byte[] Head, byte[] Tail) RenderMessagePack(DeliveryBatch batch, DeliveryItem item)
    {
        ReadOnlySpan<byte> data = item.Data;
        PooledBytes buffer = new(160 + data.Length);
        try
        {
            int fields = RequiredFields + (item.History > 0 ? 1 : 0) + (data.Length > 0 ? 1 : 0);
            buffer.Advance(MessagePackCode.WriteMapHeader(buffer.GetSpan(MessagePackCode.MaxHeaderLength), fields));
            Write(ref buffer, "t");
            Write(ref buffer, item.Type);
            Write(ref buffer, "room");
            Write(ref buffer, UserChannel.WireName(batch.Room));
            Write(ref buffer, "ri");
            Write(ref buffer, batch.Incarnation);
            Write(ref buffer, "se");
            Write(ref buffer, batch.Epoch);
            Write(ref buffer, "seq");
            byte[] head = buffer.ToArray();

            buffer.Truncate(0);
            if (item.History > 0)
            {
                Write(ref buffer, "h");
                buffer.Advance(MessagePackCode.WriteInteger(buffer.GetSpan(MessagePackCode.MaxHeaderLength), item.History));
            }

            if (data.Length > 0)
            {
                Write(ref buffer, "d");
                JsonToMessagePack.Convert(data, ref buffer);
            }

            return (head, buffer.ToArray());
        }
        finally
        {
            buffer.Dispose();
        }
    }

    /// <summary>Writes a string. Half of a surrogate pair becomes U+FFFD, as in the JSON.</summary>
    private static void Write(ref PooledBytes buffer, string text)
    {
        int length = Encoding.UTF8.GetByteCount(text);
        Span<byte> destination = buffer.GetSpan(MessagePackCode.MaxHeaderLength + length);
        int header = MessagePackCode.WriteStringHeader(destination, length);
        buffer.Advance(header + Encoding.UTF8.GetBytes(text, destination[header..]));
    }
}
