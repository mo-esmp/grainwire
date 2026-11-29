using System.Text;
using System.Text.Json;

namespace GrainWire.Server.Internal;

/// <summary>The JSON object a client publishes. Every field is optional.</summary>
internal sealed class ClientMessage
{
    private const int MaxCommandIdLength = 128;

    public string? CommandId;
    public string? Incarnation;
    public bool NoReply;
    public byte[]? Data;
    public bool Create;
    public byte[]? Options;
    public byte[]? JoinData;
    public string? Epoch;
    public long Seq;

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

    private static string? AsString(JsonElement value, int maxLength) =>
        value.ValueKind == JsonValueKind.String && value.GetString() is { Length: > 0 } text && text.Length <= maxLength ? text : null;

    private static byte[]? Raw(JsonElement value) =>
        value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined ? null : Encoding.UTF8.GetBytes(value.GetRawText());
}
