using System.Buffers;
using System.Buffers.Text;
using System.Text.Json;
using GrainWire.Internal;
using GrainWire.Protocol;

namespace GrainWire.Server.Internal;

/// <summary>
/// One sequenced event, pre-rendered so that sending it to many connections only splices in each player's <c>seq</c>.
/// </summary>
internal readonly struct EventTemplate
{
    private readonly byte[] _head;
    private readonly byte[] _tail;

    public EventTemplate(DeliveryBatch batch, DeliveryItem item)
    {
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

    /// <summary>
    /// The length of what <see cref="Render"/> returns for this <paramref name="seq"/>. Nothing is copied, so an
    /// event that is too large to send is found before a copy of it is made for every member.
    /// </summary>
    public int Length(long seq)
    {
        Span<byte> digits = stackalloc byte[20];
        Utf8Formatter.TryFormat(seq, digits, out int written);
        return _head.Length + written + _tail.Length;
    }

    public byte[] Render(long seq)
    {
        Span<byte> digits = stackalloc byte[20];
        Utf8Formatter.TryFormat(seq, digits, out int written);
        byte[] result = new byte[_head.Length + written + _tail.Length];
        _head.CopyTo(result, 0);
        digits[..written].CopyTo(result.AsSpan(_head.Length));
        _tail.CopyTo(result, _head.Length + written);
        return result;
    }
}
