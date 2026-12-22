using System.Text;
using System.Text.Json;
using System.Text.Unicode;

namespace GrainWire.Server.Internal;

/// <summary>
/// The object a client publishes, in the format of its connection. Every field is optional. The JSON reader is in this
/// file and the MessagePack reader in ClientMessage.MessagePack.cs; the two follow the same rules, and the tests hold
/// them to one table of cases.
/// </summary>
internal sealed partial class ClientMessage
{
    private const int MaxCommandIdLength = 128;
    private const int MaxStreamIdLength = 64;

    // What follows the name of a field in BadData.
    private const string NotJson = " holds a value that JSON has no form for: binary, an extension type, a key that is not a string, NaN or an infinity, or too many levels.";
    private const string TooLarge = " is larger than the gateway accepts once it is JSON.";

    // The most events a client may ask for in one page of history. The room holds the same bound.
    private const int MaxHistoryLimit = 100;

    public string? CommandId;
    public string? Incarnation;
    public bool NoReply;
    public byte[]? Data;
    public bool Create;
    public byte[]? Options;
    public byte[]? JoinData;
    public string? Epoch;
    public long Seq;

    // What a message says about the room's history. Apart from the message, and made only for a message that
    // names one of them, so that every other message is one reference larger and no more.
    private HistoryNumbers? _history;

    // What the message holds that JSON, and so the room, cannot be given. One byte beside the flags above, so that it
    // makes no message larger.
    private BadField _badField;

    /// <summary>The history position the client has reached (<c>h</c>), or null when it named none.</summary>
    public long? History => _history?.Place;

    /// <summary>The position a page of history ends before (<c>before</c>), or null for the newest events.</summary>
    public long? Before => _history?.Before;

    /// <summary>The most events of a page of history (<c>limit</c>), or null for the default.</summary>
    public int? Limit => _history?.Limit;

    /// <summary>True when <c>h</c>, <c>before</c> or <c>limit</c> is there and is not a whole number in its range.</summary>
    public bool BadHistoryNumber => _history is { Bad: true };

    /// <summary>
    /// Why the message is refused although it could be read, in words for the author of the client; null when there is
    /// nothing wrong with it. The fields that could be read are set all the same, so that the refusal can name the
    /// command. Always null for JSON.
    /// </summary>
    public string? BadData => _badField switch
    {
        BadField.None => null,
        BadField.Key => "Every key of the message must be a string.",
        BadField.Data => "d" + NotJson,
        BadField.Options => "options" + NotJson,
        BadField.JoinData => "data" + NotJson,
        BadField.DataSize => "d" + TooLarge,
        BadField.OptionsSize => "options" + TooLarge,
        _ => "data" + TooLarge,
    };

    /// <summary>Reads a client's message.</summary>
    /// <param name="payload">The payload. What the message keeps is copied out of it.</param>
    /// <param name="format">The format of the connection it came on.</param>
    /// <param name="maxPayloadBytes">
    /// The most bytes of JSON that <c>d</c>, <c>options</c> and <c>data</c> may each become. For MessagePack only: a
    /// JSON payload has been held to the same limit as a whole.
    /// </param>
    /// <param name="message">The message. When the result is false, what it holds means nothing.</param>
    /// <returns>
    /// False when the payload is malformed: it is not one object in the format, with nothing after it and every string
    /// in valid UTF-8. An empty payload is a message with no field.
    /// </returns>
    public static bool TryParse(ReadOnlyMemory<byte> payload, WireFormat format, int maxPayloadBytes, out ClientMessage message)
    {
        message = new ClientMessage();
        if (payload.Length == 0)
        {
            return true;
        }

        return format == WireFormat.MessagePack
            ? message.TryReadMessagePack(payload.Span, maxPayloadBytes)
            : message.TryReadJson(payload);
    }

    private bool TryReadJson(ReadOnlyMemory<byte> payload)
    {
        // JsonDocument does not look inside strings. Bytes that are not UTF-8 would throw only when a string is taken
        // out of it, and pass where none is.
        if (!Utf8.IsValid(payload.Span))
        {
            return false;
        }

        try
        {
            using JsonDocument document = JsonDocument.Parse(payload);
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            foreach (JsonProperty property in root.EnumerateObject())
            {
                JsonElement value = property.Value;
                switch (property.Name)
                {
                    case "cmd": CommandId = AsString(value, MaxCommandIdLength); break;
                    case "ri": Incarnation = AsString(value, MaxStreamIdLength); break;
                    case "se": Epoch = AsString(value, MaxStreamIdLength); break;
                    case "noreply": NoReply = value.ValueKind == JsonValueKind.True; break;
                    case "create": Create = value.ValueKind == JsonValueKind.True; break;
                    case "seq": Seq = value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out long seq) ? seq : -1; break;
                    case "h": (_history ??= new HistoryNumbers()).Place = Whole(value, 0, long.MaxValue, _history); break;
                    case "before": (_history ??= new HistoryNumbers()).Before = Whole(value, 1, long.MaxValue, _history); break;
                    case "limit": (_history ??= new HistoryNumbers()).Limit = (int?)Whole(value, 1, MaxHistoryLimit, _history); break;
                    case "d": Data = Raw(value); break;
                    case "options": Options = Raw(value); break;
                    case "data": JoinData = Raw(value); break;
                }
            }

            return true;
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException)
        {
            // Not JSON, or a name or a string that escapes half of a surrogate pair, which .NET has no text for.
            return false;
        }
    }

    /// <summary>
    /// Reads from a payload only what a refusal needs, without copying it: the command id to answer to. It reads the
    /// fields as <see cref="TryParse"/> does.
    /// </summary>
    /// <param name="payload">The payload as it arrived; it is valid only during the call and is not kept.</param>
    /// <param name="format">The format of the connection it came on.</param>
    /// <returns>
    /// The command id, or <see langword="null"/> when no reply is to be sent: the payload is empty or malformed, it
    /// has no usable <c>cmd</c>, or the client asked for no reply.
    /// </returns>
    public static string? ReplyTarget(ReadOnlySpan<byte> payload, WireFormat format)
    {
        if (payload.IsEmpty)
        {
            return null;
        }

        return format == WireFormat.MessagePack ? ReplyTargetInMessagePack(payload) : ReplyTargetInJson(payload);
    }

    private static string? ReplyTargetInJson(ReadOnlySpan<byte> payload)
    {
        if (!Utf8.IsValid(payload))
        {
            return null;
        }

        try
        {
            Utf8JsonReader reader = new(payload);
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
            {
                return null;
            }

            string? commandId = null;
            bool noReply = false;
            while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
            {
                ThrowIfUnreadable(ref reader);
                bool isCommandId = reader.ValueTextEquals("cmd"u8);
                bool isNoReply = !isCommandId && reader.ValueTextEquals("noreply"u8);
                bool isStreamId = !isCommandId && !isNoReply && (reader.ValueTextEquals("ri"u8) || reader.ValueTextEquals("se"u8));
                reader.Read();
                if (isCommandId)
                {
                    commandId = reader.TokenType == JsonTokenType.String && reader.GetString() is { Length: > 0 and <= MaxCommandIdLength } text ? text : null;
                }
                else if (isNoReply)
                {
                    noReply = reader.TokenType == JsonTokenType.True;
                }
                else if (isStreamId)
                {
                    ThrowIfUnreadable(ref reader);
                }

                // A value that is an object or an array is passed over whole; any other value is one token.
                reader.Skip();
            }

            // Read to the end, so that a payload JsonDocument would refuse gets no reply here either.
            if (reader.TokenType != JsonTokenType.EndObject || reader.Read())
            {
                return null;
            }

            return noReply ? null : commandId;
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>
    /// Throws for a name or a string with half of a surrogate pair in its escapes, which <see cref="TryParse"/> calls
    /// malformed. Only a text with an escape is made for it, and no client needs one in what this is asked about.
    /// </summary>
    /// <exception cref="InvalidOperationException">The text cannot be read.</exception>
    private static void ThrowIfUnreadable(ref Utf8JsonReader reader)
    {
        if (reader is { TokenType: JsonTokenType.PropertyName or JsonTokenType.String, ValueIsEscaped: true })
        {
            reader.GetString();
        }
    }

    /// <summary>
    /// Reads a whole number between <paramref name="min"/> and <paramref name="max"/>. A null counts as absent;
    /// anything else that is not such a number marks <paramref name="numbers"/> as bad.
    /// </summary>
    private static long? Whole(JsonElement value, long min, long max, HistoryNumbers numbers)
    {
        if (value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            return null;
        }

        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out long number) && number >= min && number <= max)
        {
            return number;
        }

        numbers.Bad = true;
        return null;
    }

    /// <summary>
    /// What is wrong with a message that could be read. The first problem counts, and a later field of the same name
    /// does not take it back, as with <see cref="BadHistoryNumber"/>.
    /// </summary>
    private enum BadField : byte
    {
        None,
        Key,
        Data,
        Options,
        JoinData,
        DataSize,
        OptionsSize,
        JoinDataSize,
    }

    private sealed class HistoryNumbers
    {
        public long? Place;
        public long? Before;
        public int? Limit;
        public bool Bad;
    }

    private static string? AsString(JsonElement value, int maxLength) =>
        value.ValueKind == JsonValueKind.String && value.GetString() is { Length: > 0 } text && text.Length <= maxLength ? text : null;

    private static byte[]? Raw(JsonElement value) =>
        value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined ? null : Encoding.UTF8.GetBytes(value.GetRawText());
}
