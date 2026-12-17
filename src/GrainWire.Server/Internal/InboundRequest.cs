namespace GrainWire.Server.Internal;

/// <summary>
/// A request a connection published and the gateway accepted: its topic and a copy of its payload. The requests that
/// wait for one connection are a linked list of these objects, so a waiting request costs nothing but itself.
/// </summary>
/// <param name="topic">The request's topic.</param>
/// <param name="payload">A copy of the request's payload.</param>
/// <param name="arrivedAt">
/// A <see cref="System.Diagnostics.Stopwatch.GetTimestamp"/> read when the request arrived, or 0 when nobody listened
/// to the gateway's request durations then: such a request is not measured.
/// </param>
internal sealed class InboundRequest(ClientTopic topic, byte[] payload, long arrivedAt = 0)
{
    public ClientTopic Topic { get; } = topic;

    public byte[] Payload { get; } = payload;

    /// <summary>When the request arrived, or 0 when it is not measured.</summary>
    public long ArrivedAt { get; } = arrivedAt;

    /// <summary>The request accepted after this one that still waits. Read and written under the connection's lock.</summary>
    public InboundRequest? Next { get; set; }
}
