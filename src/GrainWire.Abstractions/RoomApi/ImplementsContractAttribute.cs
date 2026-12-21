namespace GrainWire;

/// <summary>
/// Says that a room implements a room contract: an interface with <see cref="RoomContractAttribute"/> that declares
/// the room's commands and events once, for the room and for its clients.
/// </summary>
/// <remarks>
/// <para>
/// The build then checks the room against the contract. It is an error when the room's <see cref="RoomTypeAttribute"/>
/// is not the contract's room type, when a command of the contract has no <see cref="OnMessageAttribute"/> handler
/// that members may send, and when a handler takes another payload type or returns another result type than the
/// contract declares. It is a warning when members may send a command the contract does not declare, and when the
/// room sends an event the contract does not declare, or with other data. A room that overrides <c>OnCommand</c> is
/// not asked for a handler per command.
/// </para>
/// <para>
/// The room class must be <see langword="partial"/>. For every event of the contract it gets two methods that
/// send it with the contract's name and payload type: <c>Broadcast{Event}</c> and <c>Send{Event}To</c>, where
/// <c>{Event}</c> is the name of the contract's method. <c>Broadcast</c> and <c>SendTo</c> with the name as a string
/// keep working, and are checked too when the name is a constant.
/// </para>
/// <para>
/// The room type and the handler of every command are checked again when the silo starts, with the room's other
/// checks, so a build that ran without the analyzer cannot start a room that misses a command of its contract.
/// </para>
/// </remarks>
/// <param name="contract">The contract: an interface that has <see cref="RoomContractAttribute"/>.</param>
[AttributeUsage(AttributeTargets.Class, Inherited = false)]
public sealed class ImplementsContractAttribute(Type contract) : Attribute
{
    /// <summary>
    /// The contract the room implements.
    /// </summary>
    public Type Contract { get; } = contract;
}
