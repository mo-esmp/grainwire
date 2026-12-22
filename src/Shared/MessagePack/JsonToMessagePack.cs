using System.Buffers;
using System.Text.Json;
using System.Text.Unicode;

#if GRAINWIRE_CLIENT
namespace GrainWire.Client.Internal;
#else
namespace GrainWire.Server.Internal;
#endif

/// <summary>Converts JSON to the MessagePack that says the same, in its smallest form. See docs/protocol.md.</summary>
internal static class JsonToMessagePack
{
    /// <summary>The levels of objects and arrays a document may have.</summary>
    public const int MaxDepth = 512;

    private const int LevelsOnStack = 64;

    /// <summary>
    /// Appends the MessagePack of one JSON value to <paramref name="output"/>. The order of an object's names is kept,
    /// and so is a name that comes twice. A whole number beyond 64 bits, or with more digits than a double has, is
    /// rounded to a double.
    /// </summary>
    /// <param name="utf8Json">The input. It must not be a span of <paramref name="output"/>.</param>
    /// <param name="output">Gets the MessagePack. When the conversion fails it is left with what it held before.</param>
    /// <exception cref="JsonException">
    /// The input is not exactly one JSON value in valid UTF-8, is deeper than <see cref="MaxDepth"/>, or holds what
    /// MessagePack cannot carry: half of a surrogate pair, or a number that no finite double is near.
    /// </exception>
    public static void Convert(ReadOnlySpan<byte> utf8Json, ref PooledBytes output)
    {
        // Once for the whole input, so that strings can be copied without a look at each. The reader does not check.
        if (!Utf8.IsValid(utf8Json))
        {
            throw new JsonException("The JSON text is not valid UTF-8.");
        }

        int start = output.Length;
        bool converted = false;
        OpenContainer[]? rented = null;
        try
        {
            Span<OpenContainer> open = stackalloc OpenContainer[LevelsOnStack];
            int depth = 0;
            Utf8JsonReader reader = new(utf8Json, new JsonReaderOptions { MaxDepth = MaxDepth });
            while (reader.Read())
            {
                switch (reader.TokenType)
                {
                    case JsonTokenType.EndObject:
                    case JsonTokenType.EndArray:
                        Close(open[--depth], ref output);
                        continue;
                    case JsonTokenType.PropertyName:
                        open[depth - 1].Count++;
                        WriteString(ref reader, ref output);
                        continue;
                }

                // An object counts its names, an array its values.
                if (depth > 0 && !open[depth - 1].IsMap)
                {
                    open[depth - 1].Count++;
                }

                switch (reader.TokenType)
                {
                    case JsonTokenType.StartObject:
                    case JsonTokenType.StartArray:
                        if (depth == open.Length)
                        {
                            // The reader stops at MaxDepth, so this happens once.
                            rented = ArrayPool<OpenContainer>.Shared.Rent(MaxDepth);
                            open.CopyTo(rented);
                            open = rented;
                        }

                        open[depth++] = new(output.Length, reader.TokenType == JsonTokenType.StartObject);

                        // Room for the header of up to 15 entries, whose number is known at the end.
                        output.Append(0);
                        break;
                    case JsonTokenType.String:
                        WriteString(ref reader, ref output);
                        break;
                    case JsonTokenType.Number:
                        WriteNumber(ref reader, ref output);
                        break;
                    case JsonTokenType.True:
                        output.Append(MessagePackCode.True);
                        break;
                    case JsonTokenType.False:
                        output.Append(MessagePackCode.False);
                        break;
                    default:
                        output.Append(MessagePackCode.Nil);
                        break;
                }
            }

            converted = true;
        }
        finally
        {
            if (!converted)
            {
                output.Truncate(start);
            }

            if (rented is not null)
            {
                ArrayPool<OpenContainer>.Shared.Return(rented);
            }
        }
    }

    /// <summary>Converts into an array of its own. Throws as <see cref="Convert(ReadOnlySpan{byte}, ref PooledBytes)"/> does.</summary>
    public static byte[] Convert(ReadOnlySpan<byte> utf8Json)
    {
        PooledBytes output = new(utf8Json.Length);
        try
        {
            Convert(utf8Json, ref output);
            return output.ToArray();
        }
        finally
        {
            output.Dispose();
        }
    }

    /// <summary>Writes the header of a finished container, and moves its content up when the header needs more than a byte.</summary>
    private static void Close(OpenContainer container, ref PooledBytes output)
    {
        if (container.Count > MessagePackCode.MaxFixCount)
        {
            output.InsertGap(container.Start + 1, container.Count <= ushort.MaxValue ? 2 : 4);
        }

        Span<byte> header = output.WrittenFrom(container.Start);
        if (container.IsMap)
        {
            MessagePackCode.WriteMapHeader(header, container.Count);
        }
        else
        {
            MessagePackCode.WriteArrayHeader(header, container.Count);
        }
    }

    /// <summary>Writes the string or the property name the reader is at.</summary>
    private static void WriteString(ref Utf8JsonReader reader, ref PooledBytes output)
    {
        ReadOnlySpan<byte> raw = reader.ValueSpan;
        int headerLength = MessagePackCode.StringHeaderLength(raw.Length);
        Span<byte> destination = output.GetSpan(headerLength + raw.Length);
        if (!reader.ValueIsEscaped)
        {
            MessagePackCode.WriteStringHeader(destination, raw.Length);
            raw.CopyTo(destination[headerLength..]);
            output.Advance(headerLength + raw.Length);
            return;
        }

        // Unescaping never makes a string longer, so its header is this long or shorter.
        int length;
        try
        {
            length = reader.CopyString(destination[headerLength..]);
        }
        catch (InvalidOperationException exception)
        {
            throw new JsonException("A string of the JSON text holds half of a surrogate pair.", exception);
        }

        int written = MessagePackCode.WriteStringHeader(destination, length);
        if (written < headerLength)
        {
            destination.Slice(headerLength, length).CopyTo(destination[written..]);
        }

        output.Advance(written + length);
    }

    private static void WriteNumber(ref Utf8JsonReader reader, ref PooledBytes output)
    {
        // The two integer reads take digits only: 1.0 and 1e2 are doubles, as they are written.
        Span<byte> destination = output.GetSpan(MessagePackCode.MaxHeaderLength);
        if (reader.TryGetInt64(out long integer))
        {
            output.Advance(MessagePackCode.WriteInteger(destination, integer));
            return;
        }

        if (reader.TryGetUInt64(out ulong unsigned))
        {
            output.Advance(MessagePackCode.WriteInteger(destination, unsigned));
            return;
        }

        if (!reader.TryGetDouble(out double value) || !double.IsFinite(value))
        {
            throw new JsonException("A number of the JSON text is too large for a double.");
        }

        output.Advance(MessagePackCode.WriteDouble(destination, value));
    }

    /// <summary>An object or an array that is being read: where its header is, and how many entries it has so far.</summary>
    private struct OpenContainer(int start, bool isMap)
    {
        public int Count;

        public readonly int Start = start;

        public readonly bool IsMap = isMap;
    }
}
