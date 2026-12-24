namespace GrainWire.Client;

/// <summary>
/// The request was not sent because there is no connection right now, or, for a <see cref="Room.Send"/>, because the room
/// has not been joined again yet after a reconnect.
/// </summary>
public sealed class NotConnectedException : GrainWireClientException
{
    /// <summary>Creates the exception for a client without a connection.</summary>
    public NotConnectedException() : base("Not connected.")
    {
    }

    internal NotConnectedException(string message) : base(message)
    {
    }
}
