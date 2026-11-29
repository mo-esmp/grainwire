namespace GrainWire.Server.Internal;

/// <summary>
/// A request a connection published and the gateway accepted: its topic and a copy of its payload. The requests that
/// wait for one connection are a linked list of these objects, so a waiting request costs nothing but itself.
/// </summary>
internal sealed class InboundRequest(ClientTopic topic, byte[] payload)
{
    public ClientTopic Topic { get; } = topic;

    public byte[] Payload { get; } = payload;

    /// <summary>The request accepted after this one that still waits. Read and written under the connection's lock.</summary>
    public InboundRequest? Next { get; set; }
}
