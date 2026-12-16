namespace GrainWire.Client;

/// <summary>Why a room ended for this client.</summary>
public enum RoomClosedReason
{
    /// <summary>The room was closed on the server.</summary>
    Closed,

    /// <summary>This player was kicked.</summary>
    Kicked,

    /// <summary>
    /// The room ended for this client without being closed: the player was removed or their grace period ran out, or
    /// the room refused this client's rejoin. A refused rejoin does not remove the player on the server.
    /// </summary>
    Removed,

    /// <summary>The room's state was lost on the server.</summary>
    Lost,

    /// <summary>This client left the room itself. Never sent by the server.</summary>
    Left,
}
