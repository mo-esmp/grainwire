namespace GrainWire.Server.Internal;

/// <summary>What becomes of a room's message for a connection that may be joining the room: see <see cref="GatewayConnection.ReserveHeld"/>.</summary>
internal enum HoldDecision
{
    /// <summary>No join is under way: the caller sends the message.</summary>
    Send,

    /// <summary>The join has kept room for the message: the caller makes it and hands it over.</summary>
    Hold,

    /// <summary>The join is at its bound: the message is dropped, unmade.</summary>
    Drop,
}
