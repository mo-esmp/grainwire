namespace GrainWire.Client;

/// <summary>
/// An MQTT quality of service level: how a message is acknowledged inside one connection. See
/// <see cref="GrainWireClientOptions.CommandQoS"/> and <see cref="GrainWireClientOptions.InboxQoS"/>.
/// </summary>
/// <remarks>
/// No level says anything about a message that was on its way when the connection ended. GrainWire's guarantees
/// across reconnects come from command ids, sequence numbers and sync, at every level.
/// </remarks>
public enum QosLevel
{
    /// <summary>QoS 0: sent once, with no acknowledgement.</summary>
    AtMostOnce = 0,

    /// <summary>QoS 1: acknowledged by the receiver, and may arrive more than once.</summary>
    AtLeastOnce = 1,

    /// <summary>QoS 2: acknowledged in two steps, so that it arrives once.</summary>
    ExactlyOnce = 2,
}
