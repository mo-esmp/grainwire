namespace GrainWire;

/// <summary>
/// Declares a command of a room contract (<see cref="RoomContractAttribute"/>). The method takes no parameter or
/// one, the command's payload, and its return type says how a client sends it: <see cref="Task"/> waits for the
/// outcome, <see cref="Task{TResult}"/> waits for the handler's result, and <see langword="void"/> sends it without
/// waiting for a reply.
/// </summary>
/// <param name="name">
/// The command name on the wire, as in <c>[OnMessage("move")]</c> on the room: 1 to 128 characters of
/// <c>[A-Za-z0-9_.~-]</c>. It is unique among the contract's commands.
/// </param>
[AttributeUsage(AttributeTargets.Method, Inherited = false)]
public sealed class RoomCommandAttribute(string name) : Attribute
{
    /// <summary>
    /// The command name on the wire.
    /// </summary>
    public string Name { get; } = name;
}
