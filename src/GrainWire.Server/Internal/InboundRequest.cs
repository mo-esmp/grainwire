using System.Diagnostics;
using GrainWire.Internal;

namespace GrainWire.Server.Internal;

/// <summary>
/// A request a connection published and the gateway accepted: its topic and a copy of its payload. The requests that
/// wait for one connection are a linked list of these objects, so a waiting request costs nothing but itself.
/// It is not sealed, for <see cref="TimedInboundRequest"/> alone.
/// </summary>
/// <param name="topic">The request's topic.</param>
/// <param name="payload">A copy of the request's payload.</param>
internal class InboundRequest(ClientTopic topic, byte[] payload)
{
    public ClientTopic Topic { get; } = topic;

    public byte[] Payload { get; } = payload;

    /// <summary>The request accepted after this one that still waits. Read and written under the connection's lock.</summary>
    public InboundRequest? Next { get; set; }
}

/// <summary>
/// A request that arrived while somebody listened to the gateway's request durations. It carries what is reported
/// about it, so that a request nobody measures costs nothing for it: neither here, nor in the async method that
/// handles it, where a local would be kept for every request while the room is asked.
/// </summary>
/// <param name="topic">The request's topic.</param>
/// <param name="payload">A copy of the request's payload.</param>
/// <param name="arrivedAt">A <see cref="Stopwatch.GetTimestamp"/> read when the request arrived.</param>
internal sealed class TimedInboundRequest(ClientTopic topic, byte[] payload, long arrivedAt) : InboundRequest(topic, payload)
{
    /// <summary>When the request arrived.</summary>
    public long ArrivedAt { get; } = arrivedAt;

    /// <summary>When the gateway began to handle the request: until then it waited behind earlier ones of its connection.</summary>
    public long StartedAt { get; private set; }

    /// <summary>The room type as it is reported: <see cref="RoomMetrics.Other"/> for one the cluster does not have, since a client chose it.</summary>
    public string RoomType { get; set; } = RoomMetrics.Other;

    /// <summary>One of the <see cref="Outcomes"/>: an error until the reply is known.</summary>
    public string Outcome { get; set; } = Outcomes.Error;

    /// <summary>Notes that the gateway begins to handle the request now.</summary>
    public void Start() => StartedAt = Stopwatch.GetTimestamp();
}
