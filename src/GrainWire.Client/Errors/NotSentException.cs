namespace GrainWire.Client;

/// <summary>
/// The request was not sent, and would not be however often it was tried on this connection: the server does not
/// take it as it is, because of the MQTT quality of service it is published with or because of its size, or the
/// connection is in MessagePack and the request holds a number or a text that MessagePack cannot carry. Nothing reached
/// the room, so nothing changed.
/// </summary>
/// <remarks>
/// It is reported at once, without waiting for a reply, and only when no earlier attempt can have reached the server.
/// A request that may have arrived before, on another connection, ends with <see cref="OutcomeUnknownException"/>
/// instead.
/// </remarks>
public sealed class NotSentException : GrainWireClientException
{
    internal NotSentException(string message)
        : base(message)
    {
    }
}
