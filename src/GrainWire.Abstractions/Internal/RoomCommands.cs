using GrainWire.Protocol;

namespace GrainWire.Internal;

/// <summary>
/// Sends rooms commands from server code, through the grain factory of a silo or of an Orleans client.
/// </summary>
/// <param name="grains">Reaches the rooms.</param>
/// <param name="serializer">Writes the payloads and reads the results.</param>
internal sealed class RoomCommands(IGrainFactory grains, IRoomSerializer serializer) : IRoomCommands
{
    // The gateway's own limit on a member's command id.
    private const int MaxCommandIdLength = 128;

    /// <inheritdoc />
    public async Task<RoomCommandResult> SendAsync(RoomAddress room, string name, object? data = null, string? commandId = null, CancellationToken cancellationToken = default)
    {
        if (commandId is { Length: 0 or > MaxCommandIdLength })
        {
            throw new ArgumentException($"A command id is 1 to {MaxCommandIdLength} characters.", nameof(commandId));
        }

        ServerCommandRequest request = Request(room, name, data, commandId);
        cancellationToken.ThrowIfCancellationRequested();

        // Not grain code: nothing here touches a grain's state, so the continuation may run anywhere.
        RoomReply reply = await Room(room).ServerCommand(request).WaitAsync(cancellationToken).ConfigureAwait(false);
        return new RoomCommandResult(reply, serializer);
    }

    /// <inheritdoc />
    public void Post(RoomAddress room, string name, object? data = null)
    {
        ServerCommandRequest request = Request(room, name, data, commandId: null);

        // One-way: the task completes once the call is sent, and the room's outcome never comes back.
        _ = Room(room).PostServerCommand(request);
    }

    /// <summary>Checks the address and the name, and writes the payload.</summary>
    /// <exception cref="ArgumentException">The address or the name is not valid.</exception>
    private ServerCommandRequest Request(RoomAddress room, string name, object? data, string? commandId)
    {
        if (!RoomAddress.IsValidSegment(room.Type) || !RoomAddress.IsValidSegment(room.Id))
        {
            throw new ArgumentException("A room type and a room id are 1 to 128 characters of [A-Za-z0-9_.~-].", nameof(room));
        }

        if (!RoomAddress.IsValidSegment(name))
        {
            throw new ArgumentException("A command name is 1 to 128 characters of [A-Za-z0-9_.~-].", nameof(name));
        }

        return new ServerCommandRequest { Name = name, CommandId = commandId, Data = serializer.Serialize(data) };
    }

    private IRoomGrain Room(RoomAddress room) => grains.GetGrain<IRoomGrain>(room.ToGrainId());
}
