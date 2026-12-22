namespace GrainWire.Server.Internal;

/// <summary>
/// How the messages of a connection are written, in both directions. The gateway chooses it when the client connects
/// (<see cref="Gateway.OnConnectAsync"/>), and it stays the same until the connection ends. See docs/protocol.md.
/// </summary>
internal enum WireFormat : byte
{
    /// <summary>JSON: what every connection has that was not granted another format.</summary>
    Json = 0,

    /// <summary>The same messages in MessagePack.</summary>
    MessagePack = 1,
}
