namespace GrainWire;

/// <summary>
/// Who may send a command to a handler: set with <see cref="OnMessageAttribute.From"/>.
/// </summary>
[Flags]
public enum CommandSenders
{
    /// <summary>
    /// Members of the room, through their connections. The default.
    /// </summary>
    Members = 1,

    /// <summary>
    /// Server code, through <see cref="IRoomCommands"/>. The handler receives <see cref="PlayerId.Server"/> as the sender.
    /// </summary>
    Server = 2,

    /// <summary>
    /// Both members and server code.
    /// </summary>
    Any = Members | Server,
}
