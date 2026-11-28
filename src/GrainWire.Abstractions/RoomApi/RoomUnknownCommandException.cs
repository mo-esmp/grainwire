namespace GrainWire;

/// <summary>
/// Thrown by <see cref="RoomGrain{TState}.UnknownCommand"/>: the room has no command of this name. The sender gets the
/// same <c>unknown-command</c> error as for a command with no handler, and nothing the command did is kept or sent.
/// </summary>
/// <param name="command">The command name the room does not know.</param>
public sealed class RoomUnknownCommandException(string command) : Exception($"This room has no command '{command}'.")
{
    /// <summary>
    /// The command name the room does not know.
    /// </summary>
    public string Command { get; } = command;
}
