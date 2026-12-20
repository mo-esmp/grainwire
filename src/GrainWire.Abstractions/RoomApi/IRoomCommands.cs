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
/// <para>
/// It also sends a user notices outside any room, on the user's own channel (<see cref="SendToUserAsync"/> and
/// <see cref="PostToUser"/>).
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

    /// <summary>
    /// Sends a user a notice on their user channel and waits for what became of it. Every connection of the user that
    /// has the channel open gets it as an event named <paramref name="name"/>, in order with the channel's other
    /// notices. Nobody else can read it.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The gateway offers the channel to clients only when <c>GrainWireGatewayOptions.UserChannels</c> is on. A client
    /// has the channel open from the first time its app reads <c>client.User</c> (<c>client.user</c> in the browser)
    /// until it disconnects, and again after every reconnect.
    /// </para>
    /// <para>
    /// A notice for a user who has nothing open is dropped, unless <paramref name="keep"/> is set and the channel can keep
    /// it: for a user who is not there at all, that takes a storage provider for the channel
    /// (<c>ConfigureUserChannels</c>). Kept notices are caught up like a room's kept events: a client that comes back
    /// gets what it missed, and any client can page back through them. How many are kept, and for how long, is set by
    /// the channel's <see cref="RoomOptions.History"/>.
    /// </para>
    /// <para>
    /// The notice is not recognized again if it is sent twice: a retry after an exception may deliver or keep it twice.
    /// An exception from Orleans (a timeout, a lost silo) means the caller cannot know whether it was sent.
    /// </para>
    /// </remarks>
    /// <param name="player">The user.</param>
    /// <param name="name">The event name. It must not be empty or start with a dollar sign.</param>
    /// <param name="data">The payload, or <see langword="null"/> for none. It is written once, with the caller's <see cref="IRoomSerializer"/>.</param>
    /// <param name="keep">True to keep the notice in the user's channel, for a client that was away to catch up on.</param>
    /// <param name="cancellationToken">
    /// Stops the wait only. A token canceled before the call sends nothing; once sent, the notice may still be delivered.
    /// </param>
    /// <returns>Whether the notice was sent, kept or dropped.</returns>
    /// <exception cref="ArgumentException">
    /// The player id is not 1 to 256 characters or is <see cref="PlayerId.Server"/>, or the name is empty or starts with
    /// a dollar sign. Nothing is sent.
    /// </exception>
    /// <exception cref="RoomNotCommittedException">
    /// A kept notice could not be saved, and the channel read its saved state back without it: nothing was kept or sent.
    /// Sending it again is safe.
    /// </exception>
    /// <exception cref="RoomOutcomeUnknownException">
    /// A kept notice could not be confirmed as saved, and storage may hold it all the same (a provider can write and
    /// then fail). It was not sent. Sending it again may keep it twice.
    /// </exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was canceled.</exception>
    Task<UserNoticeOutcome> SendToUserAsync(
        PlayerId player, string name, object? data = null, bool keep = false, CancellationToken cancellationToken = default);

    /// <summary>
    /// Sends a user a notice on their user channel without waiting for it: a one-way call, as <see cref="Post"/> is
    /// for a room. It returns once the call is handed to Orleans; what became of the notice is not reported. See
    /// <see cref="SendToUserAsync"/> for who gets it and when it is kept.
    /// </summary>
    /// <param name="player">The user.</param>
    /// <param name="name">The event name. It must not be empty or start with a dollar sign.</param>
    /// <param name="data">The payload, or <see langword="null"/> for none.</param>
    /// <param name="keep">True to keep the notice in the user's channel, for a client that was away to catch up on.</param>
    /// <exception cref="ArgumentException">
    /// The player id is not 1 to 256 characters or is <see cref="PlayerId.Server"/>, or the name is empty or starts with
    /// a dollar sign. Nothing is sent.
    /// </exception>
    void PostToUser(PlayerId player, string name, object? data = null, bool keep = false);
}
