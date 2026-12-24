using GrainWire.Client.Protocol;
using MqttWire;

namespace GrainWire.Client.Internal;

/// <summary>A request that has no reply yet. It keeps its command id for as long as it lives, so every re-send is recognised by the room.</summary>
internal sealed class PendingRequest(string commandId, RequestKind kind, string roomKey, string topic, byte[] payload, long deadline, Action<ReplyEnvelope?, Exception?> settled)
{
    public string CommandId { get; } = commandId;

    public RequestKind Kind { get; } = kind;

    public string RoomKey { get; } = roomKey;

    /// <summary>
    /// The room a command was sent through; null for every other kind of request. A later room with the same key is
    /// another room: the command does not belong to it.
    /// </summary>
    public Room? Room { get; init; }

    public string Topic { get; } = topic;

    public byte[] Payload { get; } = payload;

    /// <summary>When the request is given up, on the client's clock.</summary>
    public long Deadline { get; } = deadline;

    /// <summary>
    /// When the request is given up, by the time of day. The client's clock can stand still while the device sleeps.
    /// </summary>
    public required DateTimeOffset ExpiresAt { get; init; }

    public bool IsOverdue(long now, DateTimeOffset timeOfDay) => now >= Deadline || timeOfDay >= ExpiresAt;

    public long LastSentAt { get; set; }

    /// <summary>
    /// True once an attempt was handed to a connection, so the server may have the request, whatever became of that
    /// connection. While it is false, the request is known not to have left this client.
    /// </summary>
    public bool MayHaveArrived { get; set; }

    /// <summary>
    /// The connection the request was last sent on. Null when it was not sent, or when the gateway said that it did
    /// nothing with it: it is then to be sent as soon as its room is joined.
    /// </summary>
    public MqttWireClient? SentOn { get; set; }

    /// <summary>Called once, under the client's lock, with the reply or with the reason there is none.</summary>
    public Action<ReplyEnvelope?, Exception?> Settled { get; } = settled;
}
