using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace GrainWire.Internal;

/// <summary>
/// What a <see cref="CommandContext"/> reaches of the room its command runs in.
/// </summary>
internal interface ICommandRoom
{
    /// <summary>The room type name.</summary>
    string RoomType { get; }

    /// <summary>The room's id.</summary>
    string RoomId { get; }

    /// <summary>The room's payload serializer.</summary>
    IRoomSerializer Serializer { get; }

    /// <summary>Finds one member of the room.</summary>
    /// <param name="player">The player to look for.</param>
    /// <returns>The member, or null when the player is not a member.</returns>
    RoomMember? FindMember(PlayerId player);

    /// <summary>Puts an event for every member into the running command's outbox.</summary>
    /// <param name="name">The event name.</param>
    /// <param name="data">The event payload.</param>
    /// <param name="except">A member who does not get the event.</param>
    /// <param name="keep">True to keep the event.</param>
    void Broadcast(string name, object? data, PlayerId? except, bool keep);

    /// <summary>Puts an event for one member into the running command's outbox.</summary>
    /// <param name="player">The member who gets the event.</param>
    /// <param name="name">The event name.</param>
    /// <param name="data">The event payload.</param>
    /// <param name="keep">True to keep the event.</param>
    void SendTo(PlayerId player, string name, object? data, bool keep);

    /// <summary>Runs the room's own <c>AroundCommand</c> when the room overrides it, and otherwise the handler step.</summary>
    /// <param name="command">The command.</param>
    /// <param name="handlerStep">The step that runs the handler.</param>
    /// <returns>The data of the reply.</returns>
    Task<object?> RunInnermostAsync(CommandContext command, Func<CommandContext, Task<object?>> handlerStep);

    /// <summary>Runs the command's handler, or <c>OnCommand</c>.</summary>
    /// <param name="command">The command.</param>
    /// <returns>What the handler returned.</returns>
    Task<object?> RunHandlerAsync(CommandContext command);

    /// <summary>
    /// The outbox scope the room's code runs in at the moment, or null between operations. A command is over once
    /// this is no longer the scope it began in. Only compared, never used.
    /// </summary>
    object? ActiveScope { get; }
}

/// <summary>
/// Chains the command filters of a room type into one delegate, once: each link holds its filter and the link after
/// it, and the last ones are the room's own <c>AroundCommand</c> and the handler. The command travels as the
/// argument, so one chain serves every room and every command of the type, and a command allocates no delegate.
/// </summary>
internal static class CommandFilterChain
{
    /// <summary>The chain of a room type with no registered filter, for a room that overrides <c>AroundCommand</c>.</summary>
    public static readonly Func<CommandContext, Task<object?>> Empty = Build([]);

    /// <summary>Builds the chain.</summary>
    /// <param name="filters">The registered filters, the outermost first.</param>
    /// <returns>The delegate that runs a command through the filters, the room's own step and its handler.</returns>
    public static Func<CommandContext, Task<object?>> Build(IRoomCommandFilter[] filters)
    {
        Func<CommandContext, Task<object?>> next = new Innermost(filters.Length).Invoke;
        for (int i = filters.Length - 1; i >= 0; i--)
        {
            next = new Link(filters[i], i, filters.Length, next).Invoke;
        }

        return next;
    }

    private sealed class Link(IRoomCommandFilter filter, int place, int count, Func<CommandContext, Task<object?>> next)
    {
        public Task<object?> Invoke(CommandContext command)
        {
            command.Enter(place);
            Task<object?> task = filter.InvokeAsync(command, next);

            // The room waits for the first filter itself. One after it was called by a filter that may not wait, so
            // the command keeps what it returned for the room to wait for, unless it is finished already.
            if (place > 0 && !task.IsCompleted)
            {
                command.Track(place - 1, count - 1, task);
            }

            return task;
        }
    }

    private sealed class Innermost(int place)
    {
        private readonly Func<CommandContext, Task<object?>> _handlerStep = new HandlerStep(place + 1).Invoke;

        public Task<object?> Invoke(CommandContext command)
        {
            command.Enter(place);
            return command.RunInnermostAsync(_handlerStep);
        }
    }

    private sealed class HandlerStep(int place)
    {
        public Task<object?> Invoke(CommandContext command)
        {
            command.Enter(place);
            return command.RunHandlerAsync();
        }
    }
}

/// <summary>
/// Resolves the command filters of a room type when its options are built, and chains them. Registered only once a
/// filter is added, so a silo without one builds its options as before.
/// </summary>
/// <param name="services">The silo's services, where each filter is a singleton.</param>
internal sealed class CommandFilterSetup(IServiceProvider services) : IPostConfigureOptions<RoomOptions>
{
    /// <inheritdoc />
    public void PostConfigure(string? name, RoomOptions options)
    {
        if (options.CommandFilterTypes is not { Count: > 0 } types)
        {
            return;
        }

        IRoomCommandFilter[] filters = new IRoomCommandFilter[types.Count];
        for (int i = 0; i < filters.Length; i++)
        {
            filters[i] = (IRoomCommandFilter)services.GetRequiredService(types[i]);
        }

        options.CommandChain = CommandFilterChain.Build(filters);
    }
}
