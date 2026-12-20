using System.Diagnostics.CodeAnalysis;
using GrainWire.Internal;
using GrainWire.Protocol;

namespace GrainWire;

/// <summary>
/// One command, as the step around it sees it: an <see cref="IRoomCommandFilter"/>, or a room's
/// <c>AroundCommand</c>.
/// </summary>
/// <remarks>
/// It belongs to the command. Once the command is over, what it says about the command can still be read, for a log,
/// but <see cref="Member"/>, <see cref="Broadcast"/> and <see cref="SendTo"/> throw: they reach into the room, which
/// has gone on to something else. Use it only in the call it was passed to, not from another thread.
/// </remarks>
public sealed class CommandContext
{
    private readonly ICommandRoom _room;
    private readonly CommandRequest _request;
    private readonly CommandHandler? _handler;

    // The room's outbox scope the command runs in. The command is over once the room has left it, and the context
    // then no longer reaches into the room: nothing has to end the context, so nothing has to wait for the command.
    private readonly object _scope;

    // What the handler returned, once it was called: whether it has run to its end tells a rejection the handler
    // made from one that a step made after it.
    private Task<object?>? _handlerTask;

    // How many steps of the chain have begun: each step enters at its own place in it, once.
    private int _stage;

    internal CommandContext(ICommandRoom room, CommandRequest request, CommandHandler? handler, object scope)
    {
        _room = room;
        _request = request;
        _handler = handler;
        _scope = scope;
    }

    /// <summary>
    /// The room the command was sent to.
    /// </summary>
    public RoomAddress Room => new(_room.RoomType, _room.RoomId);

    /// <summary>
    /// The command name the sender sent. When <see cref="HasHandler"/> is false the sender chose it freely: do not
    /// use it as a metric's tag then.
    /// </summary>
    public string Name => _request.Name;

    /// <summary>
    /// Who sent the command: a member of the room, or <see cref="PlayerId.Server"/> for server code.
    /// </summary>
    public PlayerId Sender => _request.Player;

    /// <summary>
    /// The sender as a member, with their role and presence, or <see langword="null"/> when server code sent the
    /// command.
    /// </summary>
    /// <exception cref="InvalidOperationException">The command is over.</exception>
    public RoomMember? Member
    {
        get
        {
            ThrowIfEnded();
            return _room.FindMember(_request.Player);
        }
    }

    /// <summary>
    /// The command's payload.
    /// </summary>
    public RoomPayload Data => new(_request.Data, _room.Serializer);

    /// <summary>
    /// The id the sender gave the command so that a retry is recognized, or <see langword="null"/> when it gave none.
    /// </summary>
    public string? CommandId => _request.CommandId;

    /// <summary>
    /// True when the room declares a handler for <see cref="Name"/> with <see cref="OnMessageAttribute"/>; false when
    /// the command goes to the room's <c>OnCommand</c>.
    /// </summary>
    public bool HasHandler => _handler is not null;

    /// <summary>The command, as the room received it.</summary>
    internal CommandRequest Request => _request;

    /// <summary>The declared handler, or null for a command that goes to <c>OnCommand</c>.</summary>
    internal CommandHandler? Handler => _handler;

    /// <summary>
    /// True once the command's handler has run to its end without an exception: what fails the command after that is
    /// not the handler's doing, and the handler has changed what it changes.
    /// </summary>
    internal bool HandlerReturned => _handlerTask is { IsCompletedSuccessfully: true };

    // The room is still in the scope the command began in.
    private bool IsOver => !ReferenceEquals(_room.ActiveScope, _scope);

    /// <summary>
    /// Sends an event to every member (optionally all but one) once the command has committed, like a handler's
    /// <c>Broadcast</c>: it is dropped when the command is rejected, fails or cannot be saved.
    /// </summary>
    /// <param name="name">The event name. It must be a valid segment and may not start with a dollar sign.</param>
    /// <param name="data">The event payload, or <see langword="null"/> for none.</param>
    /// <param name="except">A member who does not get the event, for example the sender.</param>
    /// <param name="keep">True to keep the event in the room's history.</param>
    /// <exception cref="InvalidOperationException">The command is over.</exception>
    public void Broadcast(string name, object? data = null, PlayerId? except = null, bool keep = false)
    {
        ThrowIfEnded();
        _room.Broadcast(name, data, except, keep);
    }

    /// <summary>
    /// Sends an event to one member once the command has committed, like a handler's <c>SendTo</c>: it is dropped
    /// when the command is rejected, fails or cannot be saved.
    /// </summary>
    /// <param name="player">The member who gets the event.</param>
    /// <param name="name">The event name. It must be a valid segment and may not start with a dollar sign.</param>
    /// <param name="data">The event payload, or <see langword="null"/> for none.</param>
    /// <param name="keep">True to keep the event in the room's history, where only <paramref name="player"/> can read it.</param>
    /// <exception cref="InvalidOperationException">The command is over.</exception>
    public void SendTo(PlayerId player, string name, object? data = null, bool keep = false)
    {
        ThrowIfEnded();
        _room.SendTo(player, name, data, keep);
    }

    /// <summary>
    /// Ends the command with a rejection, like a handler's <c>Reject</c>: nothing the command changed or sent is kept.
    /// </summary>
    /// <remarks>
    /// Reject before calling <c>next</c> where you can. A room with <see cref="RollbackMode.None"/> trusts a rejection
    /// to have changed nothing; one made after the handler ran is not trusted, and costs a room with storage a reload
    /// of its saved state.
    /// </remarks>
    /// <param name="reason">A message for the sender.</param>
    /// <param name="code">An optional machine-readable code the client can act on.</param>
    /// <exception cref="RoomRejectedException">Always thrown.</exception>
    [DoesNotReturn]
    public void Reject(string reason, string? code = null) => throw new RoomRejectedException(reason, code);

    /// <summary>
    /// Marks that the step at <paramref name="place"/> of the chain begins.
    /// </summary>
    /// <param name="place">The step's place in the chain, from 0.</param>
    /// <exception cref="InvalidOperationException">
    /// The step began before, or the command is over: <c>next</c> was called twice, or after the call it was passed to.
    /// </exception>
    internal void Enter(int place)
    {
        if (IsOver)
        {
            throw new InvalidOperationException(
                $"The command '{_request.Name}' is over: its 'next' can only be called while the command runs.");
        }

        if (_stage != place)
        {
            throw new InvalidOperationException(
                $"'next' was called more than once for the command '{_request.Name}'. A command's handler runs at most once.");
        }

        _stage = place + 1;
    }

    /// <summary>Runs the room's own <c>AroundCommand</c> when it has one, and the handler.</summary>
    /// <param name="handlerStep">The step that runs the handler.</param>
    /// <returns>The data of the reply.</returns>
    internal Task<object?> RunInnermostAsync(Func<CommandContext, Task<object?>> handlerStep) => _room.RunInnermostAsync(this, handlerStep);

    /// <summary>Runs the command's handler, or the room's <c>OnCommand</c>.</summary>
    /// <returns>What the handler returned.</returns>
    internal Task<object?> RunHandlerAsync() => _handlerTask = _room.RunHandlerAsync(this);

    private void ThrowIfEnded()
    {
        if (IsOver)
        {
            throw new InvalidOperationException(
                $"The command '{_request.Name}' is over. A CommandContext can send and read the room only while its command runs.");
        }
    }
}
