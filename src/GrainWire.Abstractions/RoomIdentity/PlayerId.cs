using System.Text.Json;
using System.Text.Json.Serialization;

namespace GrainWire;

/// <summary>
/// Who a person is. Comes only from the authenticated connection, never from a message payload.
/// </summary>
/// <param name="Value">The player id text.</param>
[GenerateSerializer, Immutable]
[JsonConverter(typeof(PlayerIdJsonConverter))]
public readonly record struct PlayerId([property: Id(0)] string Value)
{
    private const string ServerValue = "$server";

    /// <summary>
    /// The sender of a command that server code sent through <see cref="IRoomCommands"/>, with the value
    /// <c>$server</c>. No connection can carry it: the gateway refuses a connection whose authenticator returns it,
    /// and a room refuses a join from it, so a handler that receives it knows the command did not come from a client.
    /// </summary>
    public static PlayerId Server { get; } = new(ServerValue);

    /// <summary>
    /// True when this is <see cref="Server"/>: the command came from server code, not from a member.
    /// </summary>
    public bool IsServer => string.Equals(Value, ServerValue, StringComparison.Ordinal);

    /// <inheritdoc />
    public override string ToString() => Value;
}

/// <summary>
/// Reads and writes a <see cref="PlayerId"/> as a plain JSON string.
/// </summary>
internal sealed class PlayerIdJsonConverter : JsonConverter<PlayerId>
{
    /// <inheritdoc />
    public override PlayerId Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) => new(reader.GetString() ?? "");

    /// <inheritdoc />
    public override void Write(Utf8JsonWriter writer, PlayerId value, JsonSerializerOptions options) => writer.WriteStringValue(value.Value);
}
