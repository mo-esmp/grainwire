using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace GrainWire.Rules.Internal;

/// <summary>
/// JSON that is already JSON: the room's serializer writes its bytes as they are, with no parse and no tree. It is
/// how event data, a reply, a snapshot and the dashboard's view of the state reach the serializer.
/// </summary>
/// <remarks>
/// One made from a <see cref="JsonElement"/> points into the decision's pooled buffer, so it may be used only where
/// the serializer runs before the decision is disposed: event data, which <c>Broadcast</c> and <c>SendTo</c>
/// serialize at once. A reply is returned from the hook and serialized after it, so it is made from a copy. It needs
/// a room serializer built on System.Text.Json, as the default is.
/// </remarks>
[JsonConverter(typeof(RawJsonConverter))]
internal sealed class RawJson
{
    private readonly byte[]? _bytes;
    private readonly JsonElement _element;

    /// <summary>JSON in an array that outlives the decision.</summary>
    /// <param name="utf8Json">Valid JSON, as UTF-8.</param>
    public RawJson(byte[] utf8Json) => _bytes = utf8Json;

    /// <summary>A value of a decision, good only until the decision is disposed.</summary>
    /// <param name="element">The value.</param>
    public RawJson(JsonElement element) => _element = element;

    /// <summary>The JSON, as UTF-8.</summary>
    public ReadOnlySpan<byte> Utf8Json => _bytes is not null ? _bytes : JsonMarshal.GetRawUtf8Value(_element);
}

/// <summary>Writes a <see cref="RawJson"/> as it is. It cannot be read back: nothing reads one.</summary>
internal sealed class RawJsonConverter : JsonConverter<RawJson>
{
    /// <inheritdoc />
    public override RawJson Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        throw new NotSupportedException("Raw JSON of a rules room is only written.");

    /// <inheritdoc />
    public override void Write(Utf8JsonWriter writer, RawJson value, JsonSerializerOptions options) =>
        // Checked when it was read from the service, its UTF-8 included, so not again.
        writer.WriteRawValue(value.Utf8Json, skipInputValidation: true);
}
