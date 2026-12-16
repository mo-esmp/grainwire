namespace GrainWire;

/// <summary>
/// Thrown by <c>Reject</c> to end a command without changing anything. With <see cref="RollbackMode.None"/> the room
/// trusts it to have changed nothing, except the one <see cref="RoomPayload.As{T}"/> throws for a payload it cannot read.
/// </summary>
public sealed class RoomRejectedException : Exception
{
    /// <summary>
    /// Creates a rejection a room made on purpose.
    /// </summary>
    /// <param name="reason">Why the command was rejected. It is sent to the client.</param>
    /// <param name="code">Optional machine-readable code for the client.</param>
    public RoomRejectedException(string reason, string? code = null)
        : base(reason)
    {
        Code = code;
    }

    /// <summary>
    /// Creates the rejection of a payload that could not be read. Unlike a rejection the room made on purpose, it is
    /// not trusted to have changed nothing: the handler may have changed the state before it read the payload.
    /// </summary>
    /// <param name="reason">Why the command was rejected. It is sent to the client.</param>
    /// <param name="code">The machine-readable code for the client.</param>
    /// <param name="inner">The serializer's exception.</param>
    internal RoomRejectedException(string reason, string code, Exception inner)
        : base(reason, inner)
    {
        Code = code;
        MayHaveChangedState = true;
    }

    /// <summary>
    /// The machine-readable code sent to the client, or null to use the default.
    /// </summary>
    public string? Code { get; }

    /// <summary>
    /// True when the rejection came from code that may already have changed the state, so that
    /// <see cref="RollbackMode.None"/> cannot trust it to have changed nothing.
    /// </summary>
    internal bool MayHaveChangedState { get; }
}
