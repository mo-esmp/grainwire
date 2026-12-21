namespace GrainWire;

/// <summary>
/// A step that runs around every command of one room type, or of all of them: an audit log, tracing, a check on the
/// sender. Add it with <see cref="GrainWireSiloBuilder.AddCommandFilter{TFilter}()"/>. A step that needs the room's
/// state belongs in the room instead: override <c>AroundCommand</c> of <see cref="RoomGrain{TState}"/>.
/// </summary>
/// <remarks>
/// <para>
/// One instance serves every room of the silo, and rooms run at the same time: a filter must be thread-safe, and
/// what it keeps is shared by all of them.
/// </para>
/// <para>
/// A filter runs inside the room's operation, where the handler runs: after the room has checked the sender and
/// found that the command is not a retry it has answered before, and before the room commits. It runs in the room's
/// turn, so the room handles nothing else while the filter awaits something.
/// </para>
/// </remarks>
public interface IRoomCommandFilter
{
    /// <summary>
    /// Runs around one command. Call <paramref name="next"/> with <paramref name="command"/> to run the rest: the
    /// filters added after this one, the room's own <c>AroundCommand</c>, then the handler.
    /// </summary>
    /// <param name="command">The command: its name, sender and data, and a way to send or to reject.</param>
    /// <param name="next">
    /// Runs the rest and returns what the handler returned. An exception of the handler, a
    /// <see cref="RoomRejectedException"/> among them, comes out of it. Call it at most once: a second call throws
    /// <see cref="InvalidOperationException"/>. A filter that does not call it ends the command without its handler.
    /// Await what it returns: the command is not over while it runs. When the filter returns or throws before that,
    /// the room still waits for it before it commits or undoes anything, so the filter cannot cut the handler short.
    /// </param>
    /// <returns>
    /// The data of the reply to the sender, or <see langword="null"/> for none: usually what
    /// <paramref name="next"/> returned.
    /// </returns>
    /// <exception cref="RoomRejectedException">
    /// The filter refused the command with <see cref="CommandContext.Reject"/>: nothing the command changed or sent is
    /// kept. Any other exception fails the command, as one from its handler does.
    /// </exception>
    Task<object?> InvokeAsync(CommandContext command, Func<CommandContext, Task<object?>> next);
}
