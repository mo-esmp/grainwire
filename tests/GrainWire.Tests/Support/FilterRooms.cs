using System.Collections.Concurrent;
using System.Text;

namespace GrainWire.Tests.Support;

/// <summary>
/// What the test filters and the hook of the filtered rooms do and have seen, by room id: the filters are one instance
/// for the silo, so a test steers them through its room's id.
/// </summary>
public static class FilterScript
{
    /// <summary>What the steps do for a room id: see <see cref="OuterFilter"/> and <see cref="HookedRoomBase"/>.</summary>
    public static readonly ConcurrentDictionary<string, string> Modes = new();

    /// <summary>
    /// What the room's own step does for a room id, where a test steers it apart from the filter. Without an entry it
    /// goes by <see cref="Modes"/>.
    /// </summary>
    public static readonly ConcurrentDictionary<string, string> HookModes = new();

    private static readonly ConcurrentDictionary<(string Room, string Name), TaskCompletionSource> s_gates = new();

    /// <summary>The context of the last command of a room id whose mode was "keep".</summary>
    public static readonly ConcurrentDictionary<string, CommandContext> Kept = new();

    /// <summary>The <c>next</c> the outer filter was passed with that context.</summary>
    public static readonly ConcurrentDictionary<string, Func<CommandContext, Task<object?>>> KeptNext = new();

    private static readonly ConcurrentDictionary<string, ConcurrentQueue<string>> s_logs = new();

    /// <summary>Notes what a step saw.</summary>
    public static void Log(string room, string entry) => s_logs.GetOrAdd(room, static _ => new ConcurrentQueue<string>()).Enqueue(entry);

    /// <summary>What the steps saw for a room id, in order.</summary>
    public static string[] LogOf(string room) => s_logs.TryGetValue(room, out ConcurrentQueue<string>? log) ? [.. log] : [];

    /// <summary>The mode of a room id, or null.</summary>
    public static string? Mode(string room) => Modes.TryGetValue(room, out string? mode) ? mode : null;

    /// <summary>The mode of the room's own step for a room id, or null.</summary>
    public static string? HookMode(string room) => HookModes.TryGetValue(room, out string? mode) ? mode : Mode(room);

    /// <summary>
    /// A gate of a room id, by name: a step or a handler waits at it until the test opens it, or opens it to tell the
    /// test how far it is.
    /// </summary>
    public static TaskCompletionSource Gate(string room, string name) =>
        s_gates.GetOrAdd((room, name), static _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
}

/// <summary>
/// The outermost test filter, "A". It notes what it sees of each command and how the rest ended, and does what the
/// room's mode says: "reject" and "throw" before the rest, "skip" in place of it, "send" (to the sender, and to
/// everyone) before it, "keep" the context, and after the rest "replace" its result, call it "twice", or "reject-after".
/// "give-up" starts the rest, waits for it only until the test opens the gate "give-up", and then rejects; "forget"
/// starts the rest, opens the gate "forgot", and returns without waiting for the rest. "reject-failure" rejects when the
/// rest failed, and "reject-any" also when the rest rejected.
/// </summary>
public sealed class OuterFilter : IRoomCommandFilter
{
    public async Task<object?> InvokeAsync(CommandContext command, Func<CommandContext, Task<object?>> next)
    {
        string room = command.Room.Id;
        string? mode = FilterScript.Mode(room);
        FilterScript.Log(room,
            $"A:before:{command.Name}:{command.Sender}:{command.Member?.Role}:{command.CommandId}:{command.HasHandler}:{Encoding.UTF8.GetString(command.Data.Raw.Span)}");
        switch (mode)
        {
            case "reject":
                command.Reject("filtered out", "filter-code");
                break;
            case "throw":
                throw new InvalidOperationException("filter boom");
            case "skip":
                command.Broadcast("skipped", new { by = command.Sender.Value });
                return "skipped";
            case "send":
                command.SendTo(command.Sender, "audited", new { name = command.Name });
                command.Broadcast("seen", new { name = command.Name }, keep: true);
                break;
            case "keep":
                FilterScript.Kept[room] = command;
                FilterScript.KeptNext[room] = next;
                break;
            case "give-up":
                Task<object?> rest = next(command);
                if (await Task.WhenAny(rest, FilterScript.Gate(room, "give-up").Task) != rest)
                {
                    FilterScript.Log(room, "A:gave-up");
                    FilterScript.Gate(room, "gave-up").TrySetResult();
                    command.Reject("it took too long", "gave-up");
                }

                return await rest;
            case "forget":
                _ = next(command);
                FilterScript.Log(room, "A:forgot");
                FilterScript.Gate(room, "forgot").TrySetResult();
                return "forgot";
        }

        object? result;
        try
        {
            result = await next(command);
        }
        catch (RoomRejectedException rejected)
        {
            FilterScript.Log(room, $"A:rejected:{rejected.Code}");
            if (mode == "reject-any")
            {
                command.Reject("not now", "unavailable");
            }

            throw;
        }
        catch (Exception failure)
        {
            FilterScript.Log(room, $"A:failed:{failure.GetType().Name}");
            if (mode is "reject-failure" or "reject-any")
            {
                command.Reject("not now", "unavailable");
            }

            throw;
        }

        FilterScript.Log(room, $"A:after:{result}");
        switch (mode)
        {
            case "replace":
                return "replaced";
            case "twice":
                return await next(command);
            case "reject-after":
                command.Reject("too late", "late-code");
                break;
        }

        return result;
    }
}

/// <summary>The second test filter, "B": notes that it ran, around the rest.</summary>
public sealed class InnerFilter : IRoomCommandFilter
{
    public async Task<object?> InvokeAsync(CommandContext command, Func<CommandContext, Task<object?>> next)
    {
        FilterScript.Log(command.Room.Id, $"B:before:{command.Name}");
        object? result = await next(command);
        FilterScript.Log(command.Room.Id, $"B:after:{result}");
        return result;
    }
}

/// <summary>A service no test registers.</summary>
public sealed class MissingService;

/// <summary>A filter that cannot be created: its service is missing.</summary>
public sealed class DependentFilter(MissingService missing) : IRoomCommandFilter
{
    public Task<object?> InvokeAsync(CommandContext command, Func<CommandContext, Task<object?>> next)
    {
        _ = missing;
        return next(command);
    }
}

/// <summary>
/// A counter room with "add-when-released": a handler that waits at the room's gate "handler" before it adds and
/// sends, and opens the gates "handler-waiting" and "handler-done" to say how far it is.
/// </summary>
public abstract class GatedCounterRoomBase : CounterRoomBase
{
    [OnMessage("add-when-released")]
    public async Task<int> AddWhenReleased(PlayerId player, AddRequest request)
    {
        FilterScript.Log(RoomId, "handler:waiting");
        FilterScript.Gate(RoomId, "handler-waiting").TrySetResult();
        await FilterScript.Gate(RoomId, "handler").Task;
        try
        {
            return Add(player, request);
        }
        finally
        {
            FilterScript.Log(RoomId, "handler:done");
            FilterScript.Gate(RoomId, "handler-done").TrySetResult();
        }
    }
}

/// <summary>
/// A counter room with a step of its own around every command, "H": it notes the room's value before and after the
/// handler, and does what the room's mode says: "hook-reject", or "hook-change-then-reject", which changes the state and
/// sends before it rejects; "hook-skip" adds 5 and returns 42 in place of the handler, and "hook-add-then-throw" adds 5
/// and throws. "execute-later" runs work through ExecuteAsync from a timer, outside any command.
/// </summary>
public abstract class HookedRoomBase : GatedCounterRoomBase
{
    protected override async Task<object?> AroundCommand(CommandContext command, Func<CommandContext, Task<object?>> next)
    {
        FilterScript.Log(RoomId, $"H:before:{command.Name}:{State.Value}");
        switch (FilterScript.HookMode(RoomId))
        {
            case "hook-skip":
                State.Value += 5;
                return 42;
            case "hook-add-then-throw":
                State.Value += 5;
                throw new InvalidOperationException("hook boom");
            case "hook-reject":
                Reject("the room says no", "hook-code");
                break;
            case "hook-change-then-reject":
                State.Value += 1000;
                Broadcast("changed", new { value = State.Value, by = "hook" });
                Reject("the room says no", "hook-code");
                break;
        }

        object? result = await next(command);
        FilterScript.Log(RoomId, $"H:after:{State.Value}");
        return result;
    }

    [OnMessage("execute-later")]
    public void ExecuteLater(PlayerId player) =>
        this.RegisterGrainTimer(
            () => ExecuteAsync(() =>
            {
                State.Value += 7;
                Broadcast("executed", new { value = State.Value });
                return Task.CompletedTask;
            }),
            new GrainTimerCreationOptions { DueTime = TimeSpan.FromMilliseconds(10), Period = Timeout.InfiniteTimeSpan });
}

/// <summary>In memory, with the filters A and B and the room's own step.</summary>
[RoomType("filtered")]
public sealed class FilteredRoom : HookedRoomBase;

/// <summary>Saved to the shared test storage, with the filter A and the room's own step.</summary>
[RoomType("pfiltered")]
public sealed class FilteredPersistentRoom : HookedRoomBase;

/// <summary>In memory, RollbackMode.None, with the filter A.</summary>
[RoomType("filtered-none")]
public sealed class FilteredTrustingRoom : GatedCounterRoomBase;

/// <summary>Saved to the shared test storage, RollbackMode.None, with the filter A.</summary>
[RoomType("pfiltered-none")]
public sealed class FilteredPersistentTrustingRoom : GatedCounterRoomBase;

/// <summary>Saved to the shared test storage, RollbackMode.None, with the filter A and the room's own step.</summary>
[RoomType("phooked-none")]
public sealed class HookedPersistentTrustingRoom : HookedRoomBase;

/// <summary>In memory, with the room's own step and no registered filter.</summary>
[RoomType("hook-only")]
public sealed class HookOnlyRoom : HookedRoomBase;

/// <summary>In memory, with the filter A, and commands that have no declared handler: "echo" returns its name.</summary>
[RoomType("filtered-open")]
public sealed class FilteredOpenRoom : CounterRoomBase
{
    protected override Task<object?> OnCommand(string name, PlayerId player, RoomPayload data)
    {
        if (name != "echo")
        {
            UnknownCommand(name);
        }

        State.Value++;
        return Task.FromResult<object?>(name);
    }
}

/// <summary>The filters and settings of the filtered rooms, for a test cluster that has them.</summary>
public static class FilterRooms
{
    public static void Configure(GrainWireSiloBuilder gw) => gw
        .AddCommandFilter<OuterFilter>("filtered")
        .AddCommandFilter<InnerFilter>("filtered")
        .AddCommandFilter<OuterFilter>("pfiltered")
        .AddCommandFilter<OuterFilter>("filtered-none")
        .AddCommandFilter<OuterFilter>("pfiltered-none")
        .AddCommandFilter<OuterFilter>("phooked-none")
        .AddCommandFilter<OuterFilter>("filtered-open")
        .ConfigureRoom("pfiltered", o => o.StorageProvider = TestSilo.Storage)
        .ConfigureRoom("filtered-none", o => o.Rollback = RollbackMode.None)
        .ConfigureRoom("pfiltered-none", o =>
        {
            o.StorageProvider = TestSilo.Storage;
            o.Rollback = RollbackMode.None;
        })
        .ConfigureRoom("phooked-none", o =>
        {
            o.StorageProvider = TestSilo.Storage;
            o.Rollback = RollbackMode.None;
        });
}
