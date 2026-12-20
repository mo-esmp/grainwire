namespace GrainWire;

/// <summary>
/// Declares an event of a room contract (<see cref="RoomContractAttribute"/>): something the room sends its
/// members with <c>Broadcast</c> or <c>SendTo</c>. The method returns <see langword="void"/> and takes no parameter
/// or one, the event's payload.
/// </summary>
/// <param name="name">
/// The event name on the wire: 1 to 128 characters of <c>[A-Za-z0-9_.~-]</c>. It is unique among the contract's
/// events.
/// </param>
[AttributeUsage(AttributeTargets.Method, Inherited = false)]
public sealed class RoomEventAttribute(string name) : Attribute
{
    /// <summary>
    /// The event name on the wire.
    /// </summary>
    public string Name { get; } = name;
}
