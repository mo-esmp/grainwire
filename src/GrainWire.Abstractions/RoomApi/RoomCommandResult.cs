using GrainWire.Protocol;

namespace GrainWire;

/// <summary>
/// The outcome of a command sent with <see cref="IRoomCommands.SendAsync"/>: the same outcome a member gets for a
/// command.
/// </summary>
public sealed class RoomCommandResult
{
    internal RoomCommandResult(RoomReply reply, IRoomSerializer serializer)
    {
        Status = reply.Status;
        Code = reply.Code;
        Reason = reply.Reason;
        Incarnation = reply.Incarnation;
        Data = new RoomPayload(reply.Data, serializer);
    }

    /// <summary>
    /// <see cref="ReplyStatus.Ok"/> when the command ran and committed; <see cref="ReplyStatus.Rejected"/> when the
    /// room refused it and changed nothing; <see cref="ReplyStatus.Error"/> when it failed.
    /// </summary>
    public ReplyStatus Status { get; }

    /// <summary>
    /// Why the command did not succeed, for a program: the handler's own code, or <c>rejected</c>, <c>forbidden</c>,
    /// <c>bad-payload</c>, <c>unknown-command</c>, <c>room-not-found</c>, <c>handler-error</c>, <c>not-committed</c>
    /// or <c>unavailable</c>. Null when the command succeeded.
    /// </summary>
    public string? Code { get; }

    /// <summary>
    /// Why the command did not succeed, for a person, or null.
    /// </summary>
    public string? Reason { get; }

    /// <summary>
    /// The handler's return value; empty when it returned nothing or the command did not succeed. Read it with
    /// <see cref="RoomPayload.As{T}"/>.
    /// </summary>
    public RoomPayload Data { get; }

    /// <summary>
    /// The incarnation of the room that ran the command, when it succeeded; null otherwise. Pass it to later calls of
    /// <see cref="IRoomCommands.SendAsync"/> so that they reach this creation of the room only.
    /// </summary>
    public string? Incarnation { get; }
}
