using System.Buffers.Binary;
using System.Text.Unicode;

#if GRAINWIRE_CLIENT
namespace GrainWire.Client.Internal;
#else
namespace GrainWire.Server.Internal;
#endif

/// <summary>
/// Reads MessagePack values from a span, one after the other. Nothing throws on bad input: a read that returns
/// <see langword="false"/> has consumed nothing, so the caller can look at the same value again.
/// </summary>
/// <remarks>
/// A read fails when the next value is of another kind, or when it is malformed or cut short.
/// <see cref="PeekKind"/> tells the first case from the other two.
/// </remarks>
internal ref struct MessagePackReader(ReadOnlySpan<byte> source)
{
    private readonly ReadOnlySpan<byte> _source = source;

    /// <summary>How many bytes have been read.</summary>
    public int Consumed { get; private set; }

    /// <summary>The bytes that have not been read.</summary>
    public readonly ReadOnlySpan<byte> Remaining => _source[Consumed..];

    /// <summary>
    /// The kind of the next value, from its first byte alone: the rest of the value may still be malformed or missing.
    /// </summary>
    public readonly MessagePackKind PeekKind() =>
        Consumed < _source.Length ? MessagePackCode.KindOf(_source[Consumed]) : MessagePackKind.End;

    /// <summary>
    /// Passes over <paramref name="count"/> bytes that the caller has read from <see cref="Remaining"/> by other
    /// means, such as <see cref="MessagePackToJson.TryConvert"/>.
    /// </summary>
    public void Advance(int count)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(count, _source.Length - Consumed);
        Consumed += count;
    }

    /// <summary>
    /// Reads the header of a map; its <paramref name="count"/> keys follow, each with its value. A count that the
    /// bytes left cannot hold is malformed and fails here, so a loop up to it is bounded by the input.
    /// </summary>
    public bool TryReadMapHeader(out int count)
    {
        bool read = TryReadContainerHeader(MessagePackKind.Map, out int children);
        count = children / 2;
        return read;
    }

    /// <summary>Reads the header of an array, with the same check as <see cref="TryReadMapHeader"/>.</summary>
    public bool TryReadArrayHeader(out int count) => TryReadContainerHeader(MessagePackKind.Array, out count);

    /// <summary>
    /// Reads a string as the bytes it is made of. They are not checked: the caller finds out whether they are UTF-8,
    /// and treats a string that is not as malformed.
    /// </summary>
    public bool TryReadString(out ReadOnlySpan<byte> utf8)
    {
        ReadOnlySpan<byte> rest = Remaining;
        if (PeekKind() != MessagePackKind.String || !TryReadFrame(rest, out int headerLength, out int bodyLength, out _))
        {
            utf8 = default;
            return false;
        }

        utf8 = rest.Slice(headerLength, bodyLength);
        Consumed += headerLength + bodyLength;
        return true;
    }

    /// <summary>
    /// Reads an integer in any of its forms. A uint 64 above <see cref="long.MaxValue"/> fails too: when
    /// <see cref="PeekKind"/> says <see cref="MessagePackKind.Integer"/>, a <see cref="TrySkip()"/> that then succeeds
    /// means out of range, and one that fails means cut short.
    /// </summary>
    public bool TryReadInteger(out long value)
    {
        if (!TryReadInteger(out value, out ulong unsigned, out int length) || unsigned > long.MaxValue)
        {
            value = 0;
            return false;
        }

        Consumed += length;
        return true;
    }

    /// <summary>Reads an integer of 0 or more, up to the largest uint 64. A negative one fails.</summary>
    public bool TryReadUnsignedInteger(out ulong value)
    {
        if (!TryReadInteger(out long signed, out value, out int length) || signed < 0)
        {
            value = 0;
            return false;
        }

        Consumed += length;
        return true;
    }

    /// <summary>Reads a float 32. A float 64 fails.</summary>
    public bool TryReadSingle(out float value)
    {
        ReadOnlySpan<byte> rest = Remaining;
        if (rest.Length < 5 || rest[0] != MessagePackCode.Float32)
        {
            value = 0;
            return false;
        }

        value = BinaryPrimitives.ReadSingleBigEndian(rest[1..]);
        Consumed += 5;
        return true;
    }

    /// <summary>Reads a float 64. A float 32 fails.</summary>
    public bool TryReadDouble(out double value)
    {
        ReadOnlySpan<byte> rest = Remaining;
        if (rest.Length < 9 || rest[0] != MessagePackCode.Float64)
        {
            value = 0;
            return false;
        }

        value = BinaryPrimitives.ReadDoubleBigEndian(rest[1..]);
        Consumed += 9;
        return true;
    }

    public bool TryReadBoolean(out bool value)
    {
        value = false;
        if (PeekKind() != MessagePackKind.Boolean)
        {
            return false;
        }

        value = _source[Consumed] == MessagePackCode.True;
        Consumed++;
        return true;
    }

    public bool TryReadNil()
    {
        if (PeekKind() != MessagePackKind.Nil)
        {
            return false;
        }

        Consumed++;
        return true;
    }

    /// <summary>Passes over the next value, as <see cref="TrySkip(ReadOnlySpan{byte}, out int)"/> does.</summary>
    public bool TrySkip()
    {
        if (!TrySkip(Remaining, out int consumed))
        {
            return false;
        }

        Consumed += consumed;
        return true;
    }

    /// <summary>
    /// Passes over the value at the start of <paramref name="source"/>, with everything in it: any type, those JSON
    /// has no form for among them, at any depth. <see langword="false"/> means malformed: cut short, the byte 0xc1,
    /// or a string that is not UTF-8.
    /// </summary>
    public static bool TrySkip(ReadOnlySpan<byte> source, out int consumed)
    {
        consumed = 0;
        int position = 0;

        // Values still to pass over, on all levels together: skipping needs no more than their number, so no depth is
        // too deep. It cannot overflow, since it is compared with the bytes left before anything is added to it again.
        long pending = 1;
        while (pending > 0)
        {
            ReadOnlySpan<byte> rest = source[position..];
            if (!TryReadFrame(rest, out int headerLength, out int bodyLength, out int childCount))
            {
                return false;
            }

            if (MessagePackCode.KindOf(rest[0]) == MessagePackKind.String
                && !Utf8.IsValid(rest.Slice(headerLength, bodyLength)))
            {
                return false;
            }

            position += headerLength + bodyLength;
            pending += childCount - 1;
            if (pending > source.Length - position)
            {
                return false;
            }
        }

        consumed = position;
        return true;
    }

    private bool TryReadContainerHeader(MessagePackKind kind, out int childCount)
    {
        if (PeekKind() != kind || !TryReadFrame(Remaining, out int headerLength, out _, out childCount))
        {
            childCount = 0;
            return false;
        }

        Consumed += headerLength;
        return true;
    }

    /// <summary>
    /// Reads an integer without consuming it. <paramref name="unsigned"/> is 0 when it is negative, and
    /// <paramref name="signed"/> is 0 when only an unsigned integer holds it.
    /// </summary>
    private readonly bool TryReadInteger(out long signed, out ulong unsigned, out int length)
    {
        signed = 0;
        unsigned = 0;
        ReadOnlySpan<byte> rest = Remaining;
        if (PeekKind() != MessagePackKind.Integer || !TryReadFrame(rest, out int headerLength, out int bodyLength, out _))
        {
            length = 0;
            return false;
        }

        ReadOnlySpan<byte> body = rest.Slice(headerLength, bodyLength);
        length = headerLength + bodyLength;
        switch (rest[0])
        {
            case MessagePackCode.UInt8:
                signed = body[0];
                break;
            case MessagePackCode.UInt16:
                signed = BinaryPrimitives.ReadUInt16BigEndian(body);
                break;
            case MessagePackCode.UInt32:
                signed = BinaryPrimitives.ReadUInt32BigEndian(body);
                break;
            case MessagePackCode.UInt64:
                unsigned = BinaryPrimitives.ReadUInt64BigEndian(body);
                signed = unsigned <= long.MaxValue ? (long)unsigned : 0;
                return true;
            case MessagePackCode.Int8:
                signed = unchecked((sbyte)body[0]);
                break;
            case MessagePackCode.Int16:
                signed = BinaryPrimitives.ReadInt16BigEndian(body);
                break;
            case MessagePackCode.Int32:
                signed = BinaryPrimitives.ReadInt32BigEndian(body);
                break;
            case MessagePackCode.Int64:
                signed = BinaryPrimitives.ReadInt64BigEndian(body);
                break;
            default:
                // A fixint is its own value: 0x00 to 0x7f, and 0xe0 to 0xff for -32 to -1.
                signed = unchecked((sbyte)rest[0]);
                break;
        }

        unsigned = signed > 0 ? (ulong)signed : 0;
        return true;
    }

    /// <summary>
    /// Measures the value at the start of <paramref name="source"/>: its header, its body, and the values that follow
    /// as its content (two for each entry of a map). <see langword="false"/> when there is no value, when its body is
    /// not all there, or when there are fewer bytes left than values announced, each of which takes at least one.
    /// </summary>
    private static bool TryReadFrame(
        ReadOnlySpan<byte> source, out int headerLength, out int bodyLength, out int childCount)
    {
        headerLength = 1;
        bodyLength = 0;
        childCount = 0;
        if (source.IsEmpty)
        {
            return false;
        }

        long body = 0;
        long children = 0;
        byte code = source[0];
        switch (code)
        {
            case <= MessagePackCode.PositiveFixIntMax or >= MessagePackCode.NegativeFixIntMin:
            case MessagePackCode.Nil or MessagePackCode.False or MessagePackCode.True:
                return true;
            case < MessagePackCode.FixArray:
                children = 2 * (code & 0x0f);
                break;
            case < MessagePackCode.FixString:
                children = code & 0x0f;
                break;
            case < MessagePackCode.Nil:
                body = code & 0x1f;
                break;
            case MessagePackCode.NeverUsed:
                return false;
            case MessagePackCode.UInt8 or MessagePackCode.Int8:
                body = 1;
                break;
            case MessagePackCode.UInt16 or MessagePackCode.Int16:
                body = 2;
                break;
            case MessagePackCode.UInt32 or MessagePackCode.Int32 or MessagePackCode.Float32:
                body = 4;
                break;
            case MessagePackCode.UInt64 or MessagePackCode.Int64 or MessagePackCode.Float64:
                body = 8;
                break;
            case >= MessagePackCode.FixExtension1 and <= MessagePackCode.FixExtension16:
                // The byte after the format byte is the extension's type.
                headerLength = 2;
                body = 1 << (code - MessagePackCode.FixExtension1);
                break;
            default:
                int lengthSize = code switch
                {
                    MessagePackCode.Binary8 or MessagePackCode.Extension8 or MessagePackCode.String8 => 1,
                    MessagePackCode.Binary16 or MessagePackCode.Extension16 or MessagePackCode.String16
                        or MessagePackCode.Array16 or MessagePackCode.Map16 => 2,
                    _ => 4,
                };
                if (source.Length <= lengthSize)
                {
                    return false;
                }

                long declared = lengthSize switch
                {
                    1 => source[1],
                    2 => BinaryPrimitives.ReadUInt16BigEndian(source[1..]),
                    _ => BinaryPrimitives.ReadUInt32BigEndian(source[1..]),
                };
                headerLength = 1 + lengthSize;
                switch (MessagePackCode.KindOf(code))
                {
                    case MessagePackKind.Map:
                        children = 2 * declared;
                        break;
                    case MessagePackKind.Array:
                        children = declared;
                        break;
                    case MessagePackKind.Extension:
                        headerLength++;
                        body = declared;
                        break;
                    default:
                        body = declared;
                        break;
                }

                break;
        }

        // Checked before the casts: a declared length that passes is no larger than the input.
        if (headerLength + body + children > source.Length)
        {
            return false;
        }

        bodyLength = (int)body;
        childCount = (int)children;
        return true;
    }
}
