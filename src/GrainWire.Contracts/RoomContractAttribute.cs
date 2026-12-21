namespace GrainWire;

/// <summary>
/// Marks an interface as the contract of a room type: its commands (<see cref="RoomCommandAttribute"/>) and its
/// events (<see cref="RoomEventAttribute"/>), declared once for the room and for every client.
/// </summary>
/// <remarks>
/// <para>
/// The interface is a declaration: nothing implements it. The room names it with <c>[ImplementsContract]</c>, and
/// the build then checks the room's handlers and events against it and gives the room a typed sender for every
/// event. A .NET client names it with <c>[RoomProxy]</c> on a partial class and gets a typed room. A project that
/// sets the MSBuild property <c>GrainWireTypeScriptFile</c> gets the contract as TypeScript types for
/// <c>@grainwire/client</c>.
/// </para>
/// <para>
/// Every instance member of the interface, and of the interfaces it inherits, is a command or an event. Nothing
/// changes on the wire: a client that sends and reads the names as strings keeps working.
/// </para>
/// </remarks>
/// <param name="roomType">
/// The room type, as in <c>[RoomType("chess")]</c> on the room: 1 to 128 characters of <c>[A-Za-z0-9_.~-]</c>.
/// </param>
[AttributeUsage(AttributeTargets.Interface, Inherited = false)]
public sealed class RoomContractAttribute(string roomType) : Attribute
{
    /// <summary>
    /// The room type the contract belongs to.
    /// </summary>
    public string RoomType { get; } = roomType;

    /// <summary>
    /// The type of the room's view: what its <c>GetSnapshot</c> returns, and what a client reads a snapshot as.
    /// <see langword="null"/>, the default, leaves the view as raw JSON.
    /// </summary>
    public Type? View { get; set; }
}
