using GrainWire.Protocol;

namespace GrainWire.Internal;

/// <summary>
/// Sends rooms commands, and users notices, from server code, through the grain factory of a silo or of an Orleans client.
/// </summary>
/// <param name="grains">Reaches the rooms.</param>
/// <param name="serializer">Writes the payloads and reads the results.</param>
internal sealed class RoomCommands(IGrainFactory grains, IRoomSerializer serializer) : IRoomCommands
{
    // The gateway's own limit on a member's command id.
    private const int MaxCommandIdLength = 128;

    /// <inheritdoc />
    public async Task<RoomCommandResult> SendAsync(
        RoomAddress room, string name, object? data = null, string? commandId = null, string? incarnation = null,
        CancellationToken cancellationToken = default)
    {
        if (commandId is { Length: 0 or > MaxCommandIdLength })
        {
            throw new ArgumentException($"A command id is 1 to {MaxCommandIdLength} characters.", nameof(commandId));
        }

        if (incarnation is { Length: 0 })
        {
            throw new ArgumentException("An incarnation is null or the id a room gave.", nameof(incarnation));
        }

        Check(room, name);

        // Before the payload is written: a canceled call costs no serialization, and reports the cancellation even
        // for a payload that could not be written.
        cancellationToken.ThrowIfCancellationRequested();
        ServerCommandRequest request = Request(name, data, commandId);
        request.Incarnation = incarnation;

        // Writing a large payload takes time; a cancellation meanwhile still sends nothing.
        cancellationToken.ThrowIfCancellationRequested();

        // Not grain code: nothing here touches a grain's state, so the continuation may run anywhere.
        RoomReply reply = await Room(room).ServerCommand(request).WaitAsync(cancellationToken).ConfigureAwait(false);
        return new RoomCommandResult(reply, serializer);
    }

    /// <inheritdoc />
    public void Post(RoomAddress room, string name, object? data = null)
    {
        Check(room, name);
        ServerCommandRequest request = Request(name, data, commandId: null);

        // One-way: the task completes once the call is sent, and the room's outcome never comes back.
        _ = Room(room).PostServerCommand(request);
    }

    /// <inheritdoc />
    public async Task<UserNoticeOutcome> SendToUserAsync(
        PlayerId player, string name, object? data = null, bool keep = false, CancellationToken cancellationToken = default)
    {
        Check(player, name);

        // As for a command: a canceled call writes no payload, and a cancellation while it is written sends nothing.
        cancellationToken.ThrowIfCancellationRequested();
        UserNoticeRequest request = Notice(name, data, keep);
        cancellationToken.ThrowIfCancellationRequested();
        UserNoticeResult result = await Channel(player).Notify(request).WaitAsync(cancellationToken).ConfigureAwait(false);
        return result switch
        {
            UserNoticeResult.Sent => UserNoticeOutcome.Sent,
            UserNoticeResult.Kept => UserNoticeOutcome.Kept,
            UserNoticeResult.Dropped => UserNoticeOutcome.Dropped,
            UserNoticeResult.NotCommitted => throw new RoomNotCommittedException(),
            _ => throw new RoomOutcomeUnknownException(),
        };
    }

    /// <inheritdoc />
    public void PostToUser(PlayerId player, string name, object? data = null, bool keep = false)
    {
        Check(player, name);

        // One-way: the task completes once the call is sent, and the channel's outcome never comes back.
        _ = Channel(player).PostNotify(Notice(name, data, keep));
    }

    /// <summary>Checks the player and the event name of a notice.</summary>
    /// <exception cref="ArgumentException">The player or the name is not valid.</exception>
    private static void Check(PlayerId player, string name)
    {
        if (player.Value is not { Length: > 0 and <= UserChannel.MaxPlayerLength } || player.IsServer)
        {
            throw new ArgumentException($"A player id is 1 to {UserChannel.MaxPlayerLength} characters, and not the server's.", nameof(player));
        }

        if (name is not { Length: > 0 } || name[0] == '$')
        {
            throw new ArgumentException("An event name is not empty and does not start with '$'.", nameof(name));
        }
    }

    /// <summary>Writes the payload into a notice.</summary>
    private UserNoticeRequest Notice(string name, object? data, bool keep) =>
        new() { Name = name, Data = serializer.Serialize(data), Keep = keep };

    private IUserChannelGrain Channel(PlayerId player) =>
        grains.GetGrain<IUserChannelGrain>(UserChannel.For(player.Value).ToGrainId());

    /// <summary>Checks the address and the name.</summary>
    /// <exception cref="ArgumentException">The address or the name is not valid.</exception>
    private static void Check(RoomAddress room, string name)
    {
        if (!RoomAddress.IsValidSegment(room.Type) || !RoomAddress.IsValidSegment(room.Id))
        {
            throw new ArgumentException("A room type and a room id are 1 to 128 characters of [A-Za-z0-9_.~-].", nameof(room));
        }

        if (!RoomAddress.IsValidSegment(name))
        {
            throw new ArgumentException("A command name is 1 to 128 characters of [A-Za-z0-9_.~-].", nameof(name));
        }
    }

    /// <summary>Writes the payload into a request.</summary>
    private ServerCommandRequest Request(string name, object? data, string? commandId) =>
        new() { Name = name, CommandId = commandId, Data = serializer.Serialize(data) };

    private IRoomGrain Room(RoomAddress room) => grains.GetGrain<IRoomGrain>(room.ToGrainId());
}
