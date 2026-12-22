using Microsoft.Extensions.Logging;

namespace GrainWire.Internal;

/// <summary>
/// The log of one room, for the parts of a room that write lines of their own (the logs of kept events and of
/// remembered commands, and their stored blocks): its logger, and the room named as <see cref="GrainWireLogOptions"/>
/// says. Made with those parts, once per room that has them, so a room without them pays nothing for it.
/// </summary>
internal sealed class RoomLog(ILogger logger, LogIds ids, RoomAddress room)
{
    /// <summary>The room's logger.</summary>
    public ILogger Logger { get; } = logger;

    /// <summary>The room's type, which lines write as it is.</summary>
    public string RoomType => room.Type;

    /// <summary>What a line writes for the room's id: see <see cref="LogIds.Room(RoomAddress)"/>.</summary>
    public string Room() => ids.Room(room);

    /// <summary>The exception a line about the room passes on: see <see cref="LogIds.Exception(System.Exception?, RoomAddress)"/>.</summary>
    public Exception? Exception(Exception? exception) => ids.Exception(exception, room);
}
