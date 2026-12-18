namespace GrainWire;

/// <summary>
/// Marks a command handler. The method takes a <see cref="PlayerId"/> and optionally one payload parameter,
/// and returns nothing, a value, or a <see cref="Task"/> / <see cref="Task{TResult}"/>.
/// </summary>
/// <param name="name">The command name clients (or server code, see <see cref="From"/>) send.</param>
[AttributeUsage(AttributeTargets.Method, Inherited = true)]
public sealed class OnMessageAttribute(string name) : Attribute
{
    /// <summary>
    /// The command name clients send.
    /// </summary>
    public string Name { get; } = name;

    /// <summary>
    /// Comma-separated roles allowed to send this command. Empty means every member. Roles are checked for members
    /// only: server code has no role, and reaches the handler whenever <see cref="From"/> allows it.
    /// </summary>
    public string? Roles { get; set; }

    /// <summary>
    /// Who may send this command. Default: <see cref="CommandSenders.Members"/>, so server code cannot reach the
    /// handler unless it says so. A command from a sender this does not allow is refused with <c>forbidden</c>, and
    /// the handler does not run. A value with no known sender fails the room's validation when the silo starts.
    /// </summary>
    public CommandSenders From { get; set; } = CommandSenders.Members;
}
