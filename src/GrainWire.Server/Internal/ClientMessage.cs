using System.Text;
using System.Text.Json;

namespace GrainWire.Server.Internal;

/// <summary>The JSON object a client publishes. Every field is optional.</summary>
internal sealed class ClientMessage
{
    private const int MaxCommandIdLength = 128;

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

    /// <summary>The history position the client has reached (<c>h</c>), or null when it named none.</summary>
    public long? History => _history?.Place;

    /// <summary>The position a page of history ends before (<c>before</c>), or null for the newest events.</summary>
    public long? Before => _history?.Before;

    /// <summary>The most events of a page of history (<c>limit</c>), or null for the default.</summary>
    public int? Limit => _history?.Limit;

    /// <summary>True when <c>h</c>, <c>before</c> or <c>limit</c> is there and is not a whole number in its range.</summary>
    public bool BadHistoryNumber => _history is { Bad: true };

    public static bool TryParse(ReadOnlyMemory<byte> payload, out ClientMessage message)
    {
        message = new ClientMessage();
        if (payload.Length == 0)
        {
            return true;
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
                    case "cmd": message.CommandId = AsString(value, MaxCommandIdLength); break;
                    case "ri": message.Incarnation = AsString(value, 64); break;
                    case "se": message.Epoch = AsString(value, 64); break;
                    case "noreply": message.NoReply = value.ValueKind == JsonValueKind.True; break;
                    case "create": message.Create = value.ValueKind == JsonValueKind.True; break;
                    case "seq": message.Seq = value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out long seq) ? seq : -1; break;
                    case "h": (message._history ??= new HistoryNumbers()).Place = Whole(value, 0, long.MaxValue, message._history); break;
                    case "before": (message._history ??= new HistoryNumbers()).Before = Whole(value, 1, long.MaxValue, message._history); break;
                    case "limit": (message._history ??= new HistoryNumbers()).Limit = (int?)Whole(value, 1, MaxHistoryLimit, message._history); break;
                    case "d": message.Data = Raw(value); break;
                    case "options": message.Options = Raw(value); break;
                    case "data": message.JoinData = Raw(value); break;
                }
            }

            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>
    /// Reads from a payload only what a refusal needs, without copying it: the command id to answer to. It reads the
    /// fields as <see cref="TryParse"/> does.
    /// </summary>
    /// <param name="payload">The payload as it arrived; it is valid only during the call and is not kept.</param>
    /// <returns>
    /// The command id, or <see langword="null"/> when no reply is to be sent: the payload is empty or is not a JSON
    /// object, it has no usable <c>cmd</c>, or the client asked for no reply.
    /// </returns>
    public static string? ReplyTarget(ReadOnlySpan<byte> payload)
    {
        if (payload.IsEmpty)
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
                bool isCommandId = reader.ValueTextEquals("cmd"u8);
                bool isNoReply = !isCommandId && reader.ValueTextEquals("noreply"u8);
                reader.Read();
                if (isCommandId)
                {
                    commandId = reader.TokenType == JsonTokenType.String && reader.GetString() is { Length: > 0 and <= MaxCommandIdLength } text ? text : null;
                }
                else if (isNoReply)
                {
                    noReply = reader.TokenType == JsonTokenType.True;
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
        catch (JsonException)
        {
            return null;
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
