namespace GrainWire.Client;

/// <summary>
/// How the messages between a client and its server are written. Both carry the same messages, and an app sees no
/// difference: its data is converted to and from JSON either way. See <see cref="GrainWireClientOptions.Format"/>.
/// </summary>
public enum WireFormat
{
    /// <summary>JSON text, which every server speaks.</summary>
    Json = 0,

    /// <summary>
    /// MessagePack, which is smaller, most of all for small messages. A number that has a
    /// fraction, or is beyond 64 bits, travels as a double: a <see cref="decimal"/> with more than about 15 significant
    /// digits loses the rest. Send such a value as a string.
    /// </summary>
    MessagePack = 1,
}
