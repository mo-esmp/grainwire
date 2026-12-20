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
/// has gone on to something else. Use it only in the call it was passed to, not from another thread. The command is
/// not over while a <c>next</c> that a step called is still running: the room waits for it.
/// </remarks>
public sealed class CommandContext
{
    private readonly ICommandRoom _room;
    private readonly CommandRequest _request;
    private readonly CommandHandler? _handler;

    // The room's outbox scope the command runs in, or null once the room has ended the command. The command is over
    // then, and also whenever the room is in another scope: the context then no longer reaches into the room.
    private object? _scope;

    // What the room's own code returned, once it was called: the room's AroundCommand (with the handler inside it) and
    // the handler. A room without an AroundCommand has one task in both. They tell the room what it has to wait for
    // before the command can end, and whether a rejection can be trusted to have changed nothing.
    private Task<object?>? _roomTask;
    private Task<object?>? _handlerTask;

    // What the filters after the first returned, where it was not finished yet: a filter before them may have left
    // it running. Null as long as none did, which is every command of a room with one filter.
    private Task<object?>[]? _filterTasks;

    // How many steps of the chain have begun: each step enters at its own place in it, once.
    private int _stage;

    // The room's own code threw, before it returned a task, something other than a rejection.
    private bool _threw;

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
    /// Whether the room's own code may have changed the state: its <c>AroundCommand</c> or its handler ran to its end,
    /// or failed with something other than a rejection. A rejection of the room's own code is trusted to have changed
    /// nothing, as <see cref="RollbackMode.None"/> says; a rejection that a step makes afterwards, or makes of another
    /// failure, says nothing about the state. Read it once nothing of the command is running (<see cref="Unfinished"/>).
    /// </summary>
    internal bool MayHaveChangedState =>
        _threw || MayHaveChanged(_roomTask) || (!ReferenceEquals(_handlerTask, _roomTask) && MayHaveChanged(_handlerTask));

    // The room has not ended the command, and is in the scope the command began in.
    private bool IsOver => _scope is null || !ReferenceEquals(_room.ActiveScope, _scope);

    /// <summary>
    /// Whether a failure is one that <see cref="RollbackMode.None"/> trusts to have changed nothing: a rejection, or
    /// an unknown command, but not the rejection of a payload that could not be read.
    /// </summary>
    /// <param name="failure">What was thrown.</param>
    /// <returns>True when the state is trusted to be what it was.</returns>
    internal static bool ChangesNothing(Exception? failure) =>
        failure is RoomUnknownCommandException or RoomRejectedException { MayHaveChangedState: false };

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
    /// to have changed nothing; one made after the room's own code ran, or in place of another failure of it, is not
    /// trusted, and costs a room with storage a reload of its saved state.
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
    internal Task<object?> RunInnermostAsync(Func<CommandContext, Task<object?>> handlerStep)
    {
        try
        {
            return _roomTask = _room.RunInnermostAsync(this, handlerStep);
        }
        catch (Exception failure)
        {
            NoteThrown(failure);
            throw;
        }
    }

    /// <summary>Runs the command's handler, or the room's <c>OnCommand</c>.</summary>
    /// <returns>What the handler returned.</returns>
    internal Task<object?> RunHandlerAsync()
    {
        try
        {
            return _handlerTask = _room.RunHandlerAsync(this);
        }
        catch (Exception failure)
        {
            NoteThrown(failure);
            throw;
        }
    }

    /// <summary>
    /// Notes what a filter after the first returned, when it is not finished: the filter before it may not wait.
    /// </summary>
    /// <param name="slot">The filter's place among those after the first, from 0.</param>
    /// <param name="slots">How many filters come after the first.</param>
    /// <param name="task">What the filter returned.</param>
    internal void Track(int slot, int slots, Task<object?> task) => (_filterTasks ??= new Task<object?>[slots])[slot] = task;

    /// <summary>Whether the command runs in a scope of the room.</summary>
    /// <param name="scope">The scope.</param>
    /// <returns>True when the command began in <paramref name="scope"/>.</returns>
    internal bool RunsIn(object scope) => ReferenceEquals(_scope, scope);

    /// <summary>
    /// Something of the command that is still running although the chain has returned: a step called <c>next</c> and
    /// did not wait for it. The innermost first.
    /// </summary>
    /// <returns>What is still running, or null when nothing is.</returns>
    internal Task? Unfinished()
    {
        if (_handlerTask is { IsCompleted: false } handler)
        {
            return handler;
        }

        if (_roomTask is { IsCompleted: false } room)
        {
            return room;
        }

        if (_filterTasks is { } filters)
        {
            for (int i = filters.Length - 1; i >= 0; i--)
            {
                if (filters[i] is { IsCompleted: false } filter)
                {
                    return filter;
                }
            }
        }

        return null;
    }

    /// <summary>Ends the command: from here on the context reaches into the room no more, and no step can begin.</summary>
    internal void End() => _scope = null;

    // A rejection the room's own code threw is trusted like one its task carries; anything else may have come after
    // a change.
    private void NoteThrown(Exception failure)
    {
        if (!ChangesNothing(failure))
        {
            _threw = true;
        }
    }

    // Reading the exception of a task also marks it as seen, for one that a step left behind.
    private static bool MayHaveChanged(Task<object?>? task) =>
        task is not null && !(task.IsFaulted && ChangesNothing(task.Exception?.InnerException));

    private void ThrowIfEnded()
    {
        if (IsOver)
        {
            throw new InvalidOperationException(
                $"The command '{_request.Name}' is over. A CommandContext can send and read the room only while its command runs.");
        }
    }
}
