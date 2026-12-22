using System.Buffers;
using System.Globalization;
using System.Text.Unicode;

#if GRAINWIRE_CLIENT
namespace GrainWire.Client.Internal;
#else
namespace GrainWire.Server.Internal;
#endif

/// <summary>How <see cref="MessagePackToJson.TryConvert"/> ended.</summary>
internal enum MessagePackConversion : byte
{
    Ok,

    /// <summary>Not MessagePack: cut short, the byte 0xc1, or a string that is not UTF-8.</summary>
    Malformed,

    /// <summary>
    /// JSON has no form for it: binary data, an extension type, a map key that is not a string, NaN, an infinity, or
    /// too many levels.
    /// </summary>
    NotJson,

    /// <summary>The JSON would be larger than the caller allows.</summary>
    TooLarge,
}

/// <summary>Converts MessagePack to the JSON that says the same. See docs/protocol.md.</summary>
internal static class MessagePackToJson
{
    /// <summary>The levels of maps and arrays a value may have: what <c>JsonDocument</c> reads by default.</summary>
    public const int MaxDepth = 64;

    // The longest number is a float 64 such as -1.2345678901234567E-308.
    private const int MaxNumberLength = 32;

    // What JSON does not allow in a string as it is. Everything else, non-ASCII included, is copied.
    private static readonly SearchValues<byte> s_escaped = SearchValues.Create(
        [
            0x00, 0x01, 0x02, 0x03, 0x04, 0x05, 0x06, 0x07, 0x08, 0x09, 0x0a, 0x0b, 0x0c, 0x0d, 0x0e, 0x0f,
            0x10, 0x11, 0x12, 0x13, 0x14, 0x15, 0x16, 0x17, 0x18, 0x19, 0x1a, 0x1b, 0x1c, 0x1d, 0x1e, 0x1f,
            (byte)'"', (byte)'\\',
        ]);

    /// <summary>
    /// Appends the JSON of the one value at the start of <paramref name="messagePack"/> to <paramref name="output"/>.
    /// Bytes after the value are left to the caller, who compares <paramref name="consumed"/> with the input.
    /// </summary>
    /// <param name="messagePack">The input. It must not be a span of <paramref name="output"/>.</param>
    /// <param name="output">Gets the JSON, minified. Unless the result is Ok it is left with what it held before.</param>
    /// <param name="maxOutputBytes">The most bytes of JSON to append. Exactly that many are allowed.</param>
    /// <param name="consumed">
    /// How many bytes the value takes, or 0 unless the result is Ok. After NotJson and TooLarge,
    /// <see cref="MessagePackReader.TrySkip()"/> finds the end of the value, or that the rest of it is malformed.
    /// </param>
    /// <param name="maxDepth">
    /// The levels allowed, at most <see cref="MaxDepth"/>. A value that will be put inside another one has fewer left.
    /// </param>
    /// <returns>The first problem met while reading from the start; what comes after the value that has it is not looked at.</returns>
    public static MessagePackConversion TryConvert(
        ReadOnlySpan<byte> messagePack,
        ref PooledBytes output,
        int maxOutputBytes,
        out int consumed,
        int maxDepth = MaxDepth)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maxDepth);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(maxDepth, MaxDepth);
        int start = output.Length;
        MessagePackReader reader = new(messagePack);
        MessagePackConversion result = Convert(ref reader, ref output, start + (long)maxOutputBytes, maxDepth);
        if (result != MessagePackConversion.Ok)
        {
            output.Truncate(start);
            consumed = 0;
            return result;
        }

        consumed = reader.Consumed;
        return MessagePackConversion.Ok;
    }

    private static MessagePackConversion Convert(
        ref MessagePackReader reader, ref PooledBytes output, long maxLength, int maxDepth)
    {
        Span<OpenContainer> open = stackalloc OpenContainer[MaxDepth];
        int depth = 0;
        do
        {
            // An even number of values left in a map means that a key is next.
            bool isKey = depth > 0 && open[depth - 1].IsMap && (open[depth - 1].Remaining & 1) == 0;
            MessagePackKind kind = reader.PeekKind();
            if (isKey && kind != MessagePackKind.String)
            {
                return Refuse(reader);
            }

            switch (kind)
            {
                case MessagePackKind.Map:
                case MessagePackKind.Array:
                    bool isMap = kind == MessagePackKind.Map;
                    if (!(isMap ? reader.TryReadMapHeader(out int count) : reader.TryReadArrayHeader(out count)))
                    {
                        return MessagePackConversion.Malformed;
                    }

                    if (depth == maxDepth)
                    {
                        return MessagePackConversion.NotJson;
                    }

                    output.Append(isMap ? (byte)'{' : (byte)'[');
                    if (count > 0)
                    {
                        open[depth++] = new(isMap ? 2 * count : count, isMap);
                        continue;
                    }

                    output.Append(isMap ? (byte)'}' : (byte)']');
                    break;
                case MessagePackKind.String:
                    if (!reader.TryReadString(out ReadOnlySpan<byte> text) || !Utf8.IsValid(text))
                    {
                        return MessagePackConversion.Malformed;
                    }

                    if (!TryWriteString(ref output, text, maxLength))
                    {
                        return MessagePackConversion.TooLarge;
                    }

                    break;
                case MessagePackKind.Integer:
                    if (!TryWriteInteger(ref reader, ref output))
                    {
                        return MessagePackConversion.Malformed;
                    }

                    break;
                case MessagePackKind.Float:
                    MessagePackConversion number = WriteFloat(ref reader, ref output);
                    if (number != MessagePackConversion.Ok)
                    {
                        return number;
                    }

                    break;
                case MessagePackKind.Boolean:
                    // The kind has been checked, and the value is in the byte that says so: this cannot fail.
                    reader.TryReadBoolean(out bool value);
                    output.Append(value ? "true"u8 : "false"u8);
                    break;
                case MessagePackKind.Nil:
                    reader.TryReadNil();
                    output.Append("null"u8);
                    break;
                case MessagePackKind.Binary:
                case MessagePackKind.Extension:
                    return Refuse(reader);
                default:
                    return MessagePackConversion.Malformed;
            }

            CloseFinished(open, ref depth, ref output);

            // Once for each value is enough: what is written between two checks is bounded by the value read.
            if (output.Length > maxLength)
            {
                return MessagePackConversion.TooLarge;
            }
        }
        while (depth > 0);
        return MessagePackConversion.Ok;
    }

    /// <summary>Counts a finished value in its container, closes what that fills, and writes what separates it from the next.</summary>
    private static void CloseFinished(Span<OpenContainer> open, ref int depth, ref PooledBytes output)
    {
        while (depth > 0)
        {
            ref OpenContainer container = ref open[depth - 1];
            container.Remaining--;
            if (container.Remaining > 0)
            {
                output.Append(container.IsMap && (container.Remaining & 1) == 1 ? (byte)':' : (byte)',');
                return;
            }

            output.Append(container.IsMap ? (byte)'}' : (byte)']');
            depth--;
        }
    }

    /// <summary>
    /// The result for a value JSON has no form for. It is read to its end, because one that is cut short is malformed.
    /// </summary>
    private static MessagePackConversion Refuse(MessagePackReader reader) =>
        reader.TrySkip() ? MessagePackConversion.NotJson : MessagePackConversion.Malformed;

    private static bool TryWriteInteger(ref MessagePackReader reader, ref PooledBytes output)
    {
        int written;
        if (reader.TryReadInteger(out long value))
        {
            value.TryFormat(output.GetSpan(MaxNumberLength), out written, default, CultureInfo.InvariantCulture);
        }
        else if (reader.TryReadUnsignedInteger(out ulong unsigned))
        {
            unsigned.TryFormat(output.GetSpan(MaxNumberLength), out written, default, CultureInfo.InvariantCulture);
        }
        else
        {
            return false;
        }

        output.Advance(written);
        return true;
    }

    private static MessagePackConversion WriteFloat(ref MessagePackReader reader, ref PooledBytes output)
    {
        // Without a format a float is written with the fewest digits that give the same float of its own width: a
        // float 32 must not be widened first, or 0.1 would become 0.10000000149011612.
        int written;
        if (reader.TryReadDouble(out double value))
        {
            if (!double.IsFinite(value))
            {
                return MessagePackConversion.NotJson;
            }

            value.TryFormat(output.GetSpan(MaxNumberLength), out written, default, CultureInfo.InvariantCulture);
        }
        else if (reader.TryReadSingle(out float single))
        {
            if (!float.IsFinite(single))
            {
                return MessagePackConversion.NotJson;
            }

            single.TryFormat(output.GetSpan(MaxNumberLength), out written, default, CultureInfo.InvariantCulture);
        }
        else
        {
            return MessagePackConversion.Malformed;
        }

        output.Advance(written);
        return MessagePackConversion.Ok;
    }

    /// <summary><see langword="false"/> as soon as the string cannot fit, before its escapes are all written.</summary>
    private static bool TryWriteString(ref PooledBytes output, ReadOnlySpan<byte> utf8, long maxLength)
    {
        int index = utf8.IndexOfAny(s_escaped);
        if (index < 0)
        {
            // Nearly every string.
            if (utf8.Length + 2L > maxLength - output.Length)
            {
                return false;
            }

            Span<byte> destination = output.GetSpan(utf8.Length + 2);
            destination[0] = (byte)'"';
            utf8.CopyTo(destination[1..]);
            destination[utf8.Length + 1] = (byte)'"';
            output.Advance(utf8.Length + 2);
            return true;
        }

        output.Append((byte)'"');
        while (output.Length + (long)utf8.Length < maxLength)
        {
            if (index < 0)
            {
                output.Append(utf8);
                output.Append((byte)'"');
                return true;
            }

            output.Append(utf8[..index]);
            WriteEscaped(ref output, utf8[index]);
            utf8 = utf8[(index + 1)..];
            index = utf8.IndexOfAny(s_escaped);
        }

        return false;
    }

    private static void WriteEscaped(ref PooledBytes output, byte value)
    {
        ReadOnlySpan<byte> escape = value switch
        {
            (byte)'"' => "\\\""u8,
            (byte)'\\' => "\\\\"u8,
            (byte)'\b' => "\\b"u8,
            (byte)'\t' => "\\t"u8,
            (byte)'\n' => "\\n"u8,
            (byte)'\f' => "\\f"u8,
            (byte)'\r' => "\\r"u8,
            _ => default,
        };
        if (!escape.IsEmpty)
        {
            output.Append(escape);
            return;
        }

        output.Append("\\u00"u8);
        output.Append("0123456789ABCDEF"u8[value >> 4]);
        output.Append("0123456789ABCDEF"u8[value & 0x0f]);
    }

    /// <summary>A map or an array that is being read, with the values it still has: keys count too.</summary>
    private struct OpenContainer(int remaining, bool isMap)
    {
        public int Remaining = remaining;

        public readonly bool IsMap = isMap;
    }
}
