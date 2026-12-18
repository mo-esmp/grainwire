namespace GrainWire;

/// <summary>
/// Sends a room a command from server code: a Web API endpoint, a background job or another grain. The command runs
/// in the room's own <see cref="OnMessageAttribute"/> handler, through the same pipeline as a member's command
/// (validate, de-duplicate, protect the state, run, commit, then send), with <see cref="PlayerId.Server"/> as the
/// sender. Only handlers whose <see cref="OnMessageAttribute.From"/> allows <see cref="CommandSenders.Server"/> accept it.
/// </summary>
/// <remarks>
/// <para>
/// Registered by <c>AddGrainWire</c> on a silo and by <c>AddGrainWireClient</c> on an Orleans client. The payload is
/// written with the <see cref="IRoomSerializer"/> of the caller's services, and read by the room with its own: an app
/// that replaces the serializer on its silos registers the same one on its Orleans clients.
/// </para>
/// <para>
/// A command never creates a room: one that does not exist answers <c>room-not-found</c>.
/// </para>
/// </remarks>
public interface IRoomCommands
{
    /// <summary>
    /// Sends a room a command and waits for its outcome.
    /// </summary>
    /// <param name="room">The room.</param>
    /// <param name="name">The command name: the name of an <see cref="OnMessageAttribute"/> handler that allows the server.</param>
    /// <param name="data">The command payload, or <see langword="null"/> for none.</param>
    /// <param name="commandId">
    /// An id that lets a retry be recognized: the room remembers the id of a command that succeeded, as it does a
    /// member's, and answers a retry with the first result without running it again. Every piece of server code that
    /// sends to the room shares the ids, so choose unique ones (a GUID, the id of the payment).
    /// <see langword="null"/>: the command is not recognized again. The room remembers ids within limits: see the
    /// remarks.
    /// </param>
    /// <param name="incarnation">
    /// The creation of the room the command is meant for, from <see cref="RoomCommandResult.Incarnation"/> or from
    /// the room itself (<c>RoomGrain.Incarnation</c>); <see langword="null"/> for whichever room is at the address.
    /// A room closed and created again since answers <c>stale-room</c> and runs nothing. Pass it on the first
    /// attempt and on every retry whenever the command must not reach a later room at the same address.
    /// </param>
    /// <param name="cancellationToken">
    /// Stops the wait only. The room is never interrupted in the middle of a command, so the command may still run;
    /// a retry with the same <paramref name="commandId"/> is safe.
    /// </param>
    /// <returns>
    /// The outcome. A rejection, a command the room refuses (<c>forbidden</c>, <c>unknown-command</c>,
    /// <c>bad-payload</c>), a room that does not exist (<c>room-not-found</c>) and a failure in the room
    /// (<c>handler-error</c>, <c>not-committed</c>, <c>unavailable</c>) are results, not exceptions.
    /// </returns>
    /// <exception cref="ArgumentException">
    /// The room type, the room id or the command name is not 1 to 128 characters of <c>[A-Za-z0-9_.~-]</c>, or the
    /// command id is not 1 to 128 characters. Nothing is sent.
    /// </exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was canceled.</exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="incarnation"/> is empty. Nothing is sent.
    /// </exception>
    /// <remarks>
    /// <para>
    /// An exception from Orleans (a timeout, a lost silo, a room type no silo has) means the caller cannot know whether
    /// the command ran: retry with the same <paramref name="commandId"/> and <paramref name="incarnation"/>.
    /// </para>
    /// <para>
    /// A retry is recognized only within these limits. The room is sure to remember an id for
    /// <see cref="RoomOptions.DedupWindow"/>, as long as fewer than <see cref="RoomOptions.DedupCapacity"/> newer ids,
    /// shared with its members' commands, came after it. Past that a retry may run again: ids are dropped in whole
    /// blocks, so some are remembered longer, but none is promised. Use a fresh id for every new operation, even
    /// after the window has passed. It keeps results only up to 16 KiB each and within a budget for
    /// all of them: a retry of a command it remembers whose result it no longer keeps answers <c>unavailable</c> and
    /// does not run. Closing the room forgets every id: without <paramref name="incarnation"/>, a retry after the room
    /// was closed and created again at the same address runs in the new room.
    /// </para>
    /// </remarks>
    Task<RoomCommandResult> SendAsync(
        RoomAddress room, string name, object? data = null, string? commandId = null, string? incarnation = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Sends a room a command without waiting for it: a one-way call, for notices where a lost or a repeated one does
    /// no harm. It returns once the call is handed to Orleans; the room's outcome is not reported, and the room
    /// sends no reply. The command is not recognized again if it is sent twice.
    /// </summary>
    /// <param name="room">The room.</param>
    /// <param name="name">The command name: the name of an <see cref="OnMessageAttribute"/> handler that allows the server.</param>
    /// <param name="data">The command payload, or <see langword="null"/> for none.</param>
    /// <exception cref="ArgumentException">
    /// The room type, the room id or the command name is not 1 to 128 characters of <c>[A-Za-z0-9_.~-]</c>. Nothing is sent.
    /// </exception>
    void Post(RoomAddress room, string name, object? data = null);
}
