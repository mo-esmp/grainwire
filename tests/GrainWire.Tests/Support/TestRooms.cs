using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.DependencyInjection;
using Orleans.Serialization;
using Orleans.Storage;

namespace GrainWire.Tests.Support;

[GenerateSerializer]
public sealed class CounterState
{
    [Id(0)] public int Value { get; set; }
    [Id(1)] public List<string> Log { get; set; } = [];
}

public sealed record CreateOptions(bool Deny = false, int? Start = null, bool Hold = false, bool Throw = false);
public sealed record JoinOptions(bool Deny = false, string? Role = null);
public sealed record AddRequest(int Amount);

public sealed record BlobRequest(int Size);
public sealed record StampRequest(long At);
public sealed record WhisperRequest(string To, string Text);
public sealed record TargetRequest(string Player, string? Role = null);
public sealed record DelayRequest(int Ms);
public sealed record BurstRequest(int Amount, int Pad = 200);
public sealed record SayRequest(string Text, int Pad = 0);
/// <summary>
/// A payload whose reading fails with an exception that is hard to report: <see cref="Huge"/> gives one with a very long
/// message, <see cref="Throwing"/> one whose message cannot even be read.
/// </summary>
[JsonConverter(typeof(HostilePayloadConverter))]
public sealed record HostilePayload
{
    public const string Huge = "huge";
    public const string Throwing = "throwing";
}

public sealed class HostilePayloadConverter : JsonConverter<HostilePayload>
{
    public override HostilePayload Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        throw (reader.GetString() == HostilePayload.Throwing ? new UnreadableException() : new FormatException(new string('"', 65_536)));

    public override void Write(Utf8JsonWriter writer, HostilePayload value, JsonSerializerOptions options) => throw new NotSupportedException();
}

public sealed class UnreadableException : Exception
{
    public override string Message => throw new InvalidOperationException("This exception has no message.");
}

public sealed record CounterView(int Value, string Viewer, List<string> Log);

/// <summary>A room with one handler for each behaviour the tests need.</summary>
public abstract class CounterRoomBase : RoomGrain<CounterState>
{
    /// <summary>Room ids for which OnRejoin refuses the player named "banned".</summary>
    public static readonly ConcurrentDictionary<string, bool> Banned = new();

    /// <summary>Room ids whose OnDeadline throws, with how many more times it does.</summary>
    public static readonly ConcurrentDictionary<string, int> DeadlineFailures = new();

    /// <summary>
    /// Room ids with a "hold" command that has started and not returned. The command returns when the test completes
    /// the room's entry; it is how a test gets a room handler that does not return.
    /// </summary>
    public static readonly ConcurrentDictionary<string, TaskCompletionSource> Held = new();

    /// <summary>
    /// Room ids whose creation waits in OnCreate (when the options say <c>Hold</c>) until the test completes the room's
    /// entry. The test adds the entry before it asks for the room.
    /// </summary>
    public static readonly ConcurrentDictionary<string, TaskCompletionSource> HeldCreations = new();

    /// <summary>
    /// Room ids whose OnDeadline waits until the test completes the room's entry. The test adds the entry before the
    /// deadline is due.
    /// </summary>
    public static readonly ConcurrentDictionary<string, TaskCompletionSource> HeldDeadlines = new();

    protected override async Task<CreateResult> OnCreate(CreateContext context)
    {
        CreateOptions? options = context.Options.As<CreateOptions>();
        if (options?.Hold == true)
        {
            await HeldCreations.GetOrAdd(RoomId, static _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
        }

        if (options?.Throw == true)
        {
            throw new InvalidOperationException("Simulated creation failure.");
        }

        if (options?.Deny == true)
        {
            return CreateResult.Deny("creation denied");
        }

        if (options?.Start is { } start)
        {
            State.Value = start;
        }

        return CreateResult.Allow();
    }

    protected override Task<JoinResult> OnJoin(JoinContext context)
    {
        JoinOptions? data = context.Data.As<JoinOptions>();
        if (data?.Deny == true)
        {
            return Task.FromResult(JoinResult.Reject("not invited"));
        }

        return Task.FromResult(JoinResult.Accept(context.IsCreator ? "owner" : data?.Role ?? "guest"));
    }

    protected override Task<JoinResult> OnRejoin(JoinContext context) =>
        Task.FromResult(Banned.ContainsKey(RoomId + "/" + context.Player.Value) ? JoinResult.Reject("banned") : JoinResult.Accept());

    protected override object? GetSnapshot(PlayerId viewer) => new CounterView(State.Value, viewer.Value, State.Log);

    protected override async Task OnDeadline(string name)
    {
        if (HeldDeadlines.TryGetValue(RoomId, out TaskCompletionSource? held))
        {
            await held.Task;
        }

        State.Value += 100;
        Broadcast("bumped", new { value = State.Value, name });
        if (DeadlineFailures.TryGetValue(RoomId, out int left) && left > 0)
        {
            DeadlineFailures[RoomId] = left - 1;
            throw new InvalidOperationException("Simulated deadline failure.");
        }
    }

    protected override Task OnPlayerLeft(PlayerId player, LeaveReason reason)
    {
        State.Log.Add($"left:{player}");
        Broadcast("departed", new { player = player.Value });
        return Task.CompletedTask;
    }

    [OnMessage("add")]
    public int Add(PlayerId player, AddRequest request)
    {
        State.Value += request.Amount;
        Broadcast("changed", new { value = State.Value, by = player.Value });
        return State.Value;
    }

    [OnMessage("add-async")]
    public async Task<int> AddAsync(PlayerId player, AddRequest request)
    {
        await Task.Yield();
        return Add(player, request);
    }

    [OnMessage("touch")]
    public Task Touch(PlayerId player)
    {
        State.Log.Add("touch:" + player.Value);
        return Task.CompletedTask;
    }

    // Returns a result of a given size, and counts its runs in the state's value.
    [OnMessage("blob")]
    public string Blob(PlayerId player, BlobRequest request)
    {
        State.Value++;
        return new string('x', request.Size);
    }

    /// <summary>Returns a number it reads as a <c>long</c>, which takes digits only: no fraction and no exponent.</summary>
    [OnMessage("stamp")]
    public long Stamp(PlayerId player, StampRequest request) => request.At;

    [OnMessage("add-then-reject")]
    public void AddThenReject(PlayerId player, AddRequest request)
    {
        State.Value += request.Amount;
        Broadcast("changed", new { value = State.Value, by = player.Value });
        Reject("nope", "custom-code");
    }

    [OnMessage("add-then-throw")]
    public void AddThenThrow(PlayerId player, AddRequest request)
    {
        State.Value += request.Amount;
        Broadcast("changed", new { value = State.Value, by = player.Value });
        throw new InvalidOperationException("boom");
    }

    /// <summary>Changes the state, then returns something that cannot be turned into JSON.</summary>
    [OnMessage("add-then-return-unserializable")]
    public object AddThenReturnUnserializable(PlayerId player, AddRequest request)
    {
        State.Value += request.Amount;
        Broadcast("changed", new { value = State.Value, by = player.Value });
        Loop loop = new();
        loop.Next = loop;
        return loop;
    }

    public sealed class Loop
    {
        public Loop? Next { get; set; }
    }

    [OnMessage("whisper")]
    public void Whisper(PlayerId player, WhisperRequest request)
    {
        Broadcast("before", null);
        SendTo(new PlayerId(request.To), "whispered", new { from = player.Value, text = request.Text });
        Broadcast("after", null);
    }

    [OnMessage("kick", Roles = "owner")]
    public void KickPlayer(PlayerId player, TargetRequest request)
    {
        Broadcast("kicking", new { player = request.Player });
        Kick(new PlayerId(request.Player), "bye");
    }

    [OnMessage("promote", Roles = "owner")]
    public void Promote(PlayerId player, TargetRequest request) => SetRole(new PlayerId(request.Player), request.Role);

    [OnMessage("close", Roles = "owner")]
    public void Close(PlayerId player) => CloseRoom("done");

    [OnMessage("schedule")]
    public void ScheduleBump(PlayerId player, DelayRequest request) => Schedule("bump", TimeSpan.FromMilliseconds(request.Ms));

    [OnMessage("unschedule")]
    public void Unschedule(PlayerId player) => CancelSchedule("bump");

    /// <summary>Broadcasts many events from one command, to fill what may wait for a connection that does not read.</summary>
    [OnMessage("burst")]
    public void Burst(PlayerId player, BurstRequest request)
    {
        string pad = new('x', request.Pad);
        for (int i = 0; i < request.Amount; i++)
        {
            Broadcast("noise", new { i, pad });
        }
    }

    /// <summary>Room ids whose "hold" handler has started.</summary>
    public static readonly ConcurrentDictionary<string, bool> Holding = new();

    /// <summary>Does not return until the test completes the room's entry in <see cref="Held"/>.</summary>
    [OnMessage("hold")]
    public Task Hold(PlayerId player)
    {
        Holding[RoomId] = true;
        return Held.GetOrAdd(RoomId, static _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
    }

    /// <summary>
    /// Starts a timer whose callback runs work through ExecuteAsync, outside any operation, that does not return until
    /// the test completes the room's entry in <see cref="Held"/>.
    /// </summary>
    [OnMessage("execute-hold")]
    public void ExecuteHold(PlayerId player) =>
        this.RegisterGrainTimer(
            () => ExecuteAsync(() => Held.GetOrAdd(RoomId, static _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).Task),
            new GrainTimerCreationOptions { DueTime = TimeSpan.FromMilliseconds(10), Period = Timeout.InfiniteTimeSpan });

    [OnMessage("where")]
    public string Where() => RuntimeIdentity;

    [OnMessage("deactivate")]
    public void Deactivate() => DeactivateOnIdle();

    [OnMessage("slow")]
    public async Task Slow(PlayerId player, DelayRequest request) => await Task.Delay(request.Ms);

    /// <summary>Tells everyone, and keeps what was said.</summary>
    [OnMessage("say")]
    public void Say(PlayerId player, SayRequest request) =>
        Broadcast("said", new { text = request.Text, by = player.Value, pad = new string('x', request.Pad) }, keep: true);

    /// <summary>Tells everyone but the speaker, and keeps what was said.</summary>
    [OnMessage("say-to-others")]
    public void SayToOthers(PlayerId player, SayRequest request) =>
        Broadcast("said", new { text = request.Text, by = player.Value, pad = "" }, except: player, keep: true);

    /// <summary>Keeps many events from one command. Their texts are the numbers from 0.</summary>
    [OnMessage("say-many")]
    public void SayMany(PlayerId player, BurstRequest request)
    {
        string pad = new('x', request.Pad);
        for (int i = 0; i < request.Amount; i++)
        {
            Broadcast("said", new { text = i.ToString(System.Globalization.CultureInfo.InvariantCulture), by = player.Value, pad }, keep: true);
        }
    }

    /// <summary>Tells one member, and keeps it for them alone.</summary>
    [OnMessage("note")]
    public void Note(PlayerId player, WhisperRequest request) =>
        SendTo(new PlayerId(request.To), "noted", new { text = request.Text, by = player.Value }, keep: true);

    /// <summary>Makes the room's view larger: the text, padded, goes into the log every snapshot shows.</summary>
    [OnMessage("remember")]
    public void Remember(PlayerId player, SayRequest request) => State.Log.Add(request.Text + new string('x', request.Pad));

    /// <summary>Tells everyone something that is not kept.</summary>
    [OnMessage("typing")]
    public void Typing(PlayerId player) => Broadcast("typing", new { by = player.Value });

    [OnMessage("say-then-reject")]
    public void SayThenReject(PlayerId player, SayRequest request)
    {
        Say(player, request);
        Reject("nope");
    }

    [OnMessage("say-then-throw")]
    public void SayThenThrow(PlayerId player, SayRequest request)
    {
        Say(player, request);
        throw new InvalidOperationException("boom");
    }

    /// <summary>Adds, for server code only, and keeps in the log who sent it.</summary>
    [OnMessage("server-add", From = CommandSenders.Server)]
    public int ServerAdd(PlayerId sender, AddRequest request)
    {
        State.Log.Add($"server-add:{sender.Value}:{sender.IsServer}");
        return Add(sender, request);
    }

    /// <summary>Adds, for members and for server code.</summary>
    [OnMessage("any-add", From = CommandSenders.Any)]
    public int AnyAdd(PlayerId sender, AddRequest request) => Add(sender, request);

    [OnMessage("server-add-then-reject", From = CommandSenders.Server)]
    public void ServerAddThenReject(PlayerId sender, AddRequest request) => AddThenReject(sender, request);

    [OnMessage("server-add-then-throw", From = CommandSenders.Server)]
    public void ServerAddThenThrow(PlayerId sender, AddRequest request) => AddThenThrow(sender, request);

    /// <summary>Adds, for server code, and returns a result that counts how often it is read, by room id.</summary>
    [OnMessage("server-add-counted", From = CommandSenders.Server)]
    public CountedResult ServerAddCounted(PlayerId sender, AddRequest request) => new(RoomId, Add(sender, request));

    /// <summary>Kicks, for owners and for server code: the role is checked for members only.</summary>
    [OnMessage("server-kick", From = CommandSenders.Any, Roles = "owner")]
    public void ServerKick(PlayerId sender, TargetRequest request) => KickPlayer(sender, request);

    [OnMessage("members")]
    public object MembersNow() => Members.Select(m => new { player = m.Player.Value, role = m.Role, presence = m.Presence.ToString() }).ToList();
}

[RoomType("counter")]
public sealed class CounterRoom : CounterRoomBase;

/// <summary>
/// A handler's result that counts, by room id, how often its value is read: writing it reads it, so a count of 0 says
/// the result was never serialized.
/// </summary>
/// <param name="room">The room id to count under.</param>
/// <param name="value">The value.</param>
public sealed class CountedResult(string room, int value)
{
    /// <summary>How often the value of a result of each room was read.</summary>
    public static readonly ConcurrentDictionary<string, int> Reads = new();

    /// <summary>The value. Reading it counts.</summary>
    public int Value
    {
        get
        {
            Reads.AddOrUpdate(room, 1, static (_, count) => count + 1);
            return value;
        }
    }
}

/// <summary>
/// Accepts a join without reading its data, and cannot read the data at a rejoin: a client that joined with data this
/// room cannot read is rejected when it rejoins after its connection was cut.
/// </summary>
[RoomType("strict-return")]
public sealed class StrictReturnRoom : CounterRoomBase
{
    /// <summary>How many times each room id's OnRejoin has run.</summary>
    public static readonly ConcurrentDictionary<string, int> Rejoins = new();

    protected override Task<JoinResult> OnJoin(JoinContext context) =>
        Task.FromResult(JoinResult.Accept(context.IsCreator ? "owner" : "guest"));

    protected override Task<JoinResult> OnRejoin(JoinContext context)
    {
        Rejoins.AddOrUpdate(RoomId, 1, (_, count) => count + 1);
        context.Data.As<JoinOptions>();
        return Task.FromResult(JoinResult.Accept());
    }
}

/// <summary>Saved to the shared test storage.</summary>
[RoomType("pcounter")]
public sealed class PersistentCounterRoom : CounterRoomBase;

/// <summary>Saved to the shared test storage, and remembers two blocks of command ids.</summary>
[RoomType("pcounter-small-dedup")]
public sealed class SmallDedupCounterRoom : CounterRoomBase;

/// <summary>In memory, RollbackMode.None.</summary>
[RoomType("trusting")]
public sealed class TrustingRoom : CounterRoomBase;

/// <summary>At most two members.</summary>
[RoomType("tiny")]
public sealed class TinyRoom : CounterRoomBase;

/// <summary>In memory with a very short grace period and lease timeout.</summary>
[RoomType("quick")]
public sealed class QuickRoom : CounterRoomBase;

/// <summary>
/// In memory with a very short grace period and the default lease timeout: members are removed quickly, and a pause of
/// the test process does not cut off the gateway of those who stay.
/// </summary>
[RoomType("short-grace")]
public sealed class ShortGraceRoom : CounterRoomBase;

/// <summary>
/// In memory with a grace period of three seconds: a test can wait until it is over, and a pause of the test process
/// does not remove a member who comes back at once.
/// </summary>
[RoomType("seconds-grace")]
public sealed class SecondsGraceRoom : CounterRoomBase;

/// <summary>In memory with a very short lease timeout and the default grace period: nobody is removed meanwhile.</summary>
[RoomType("short-lease")]
public sealed class ShortLeaseRoom : CounterRoomBase;

/// <summary>Persistent with a very short grace period and lease timeout.</summary>
[RoomType("pquick")]
public sealed class PersistentQuickRoom : CounterRoomBase;

/// <summary>
/// Persistent with a very short grace period and the default lease timeout: members are removed quickly, and a pause
/// of the test process does not cut off the gateway of those who stay.
/// </summary>
[RoomType("pshort-grace")]
public sealed class PersistentShortGraceRoom : CounterRoomBase;

/// <summary>Persistent, RollbackMode.None, and OnPresenceChanged throws for the room ids in <see cref="Throwing"/>.</summary>
[RoomType("pnone-presence")]
public sealed class PresenceThrowingRoom : CounterRoomBase
{
    public static readonly ConcurrentDictionary<string, bool> Throwing = new();

    protected override Task OnPresenceChanged(PlayerId player, PresenceStatus status) =>
        Throwing.ContainsKey(RoomId) ? throw new InvalidOperationException("Simulated presence failure.") : Task.CompletedTask;
}

/// <summary>Persistent, for the tests of the room's metrics that need a stored room of a type of their own.</summary>
[RoomType("pmetrics")]
public sealed class PersistentMetricsRoom : CounterRoomBase;

/// <summary>
/// In memory with a short grace period. Each hook fails once, when the test has named it for the room's id in
/// <see cref="Failing"/>, or rejects once, when the test has named it in <see cref="Rejecting"/>; so do GetSnapshot and
/// the work that "execute" runs through ExecuteAsync. "remove" removes a member, and "execute-fail" runs work that
/// fails through ExecuteAsync.
/// </summary>
[RoomType("hooky")]
public sealed class HookyRoom : CounterRoomBase
{
    /// <summary>Room ids whose next call of the named hook throws, once.</summary>
    public static readonly ConcurrentDictionary<string, string> Failing = new();

    /// <summary>Room ids whose next call of the named hook rejects, once.</summary>
    public static readonly ConcurrentDictionary<string, string> Rejecting = new();

    private void FailOnce(string hook)
    {
        if (Failing.TryGetValue(RoomId, out string? named) && named == hook && Failing.TryRemove(RoomId, out _))
        {
            throw new InvalidOperationException($"Simulated failure of {hook}.");
        }

        if (Rejecting.TryGetValue(RoomId, out named) && named == hook && Rejecting.TryRemove(RoomId, out _))
        {
            Reject($"Simulated rejection in {hook}.");
        }
    }

    protected override object? GetSnapshot(PlayerId viewer)
    {
        FailOnce(nameof(GetSnapshot));
        return base.GetSnapshot(viewer);
    }

    /// <summary>Starts a timer whose callback runs work through ExecuteAsync, outside any operation.</summary>
    [OnMessage("execute")]
    public void Execute(PlayerId player) =>
        this.RegisterGrainTimer(
            async () =>
            {
                try
                {
                    await ExecuteAsync(() =>
                    {
                        FailOnce(nameof(ExecuteAsync));
                        return Task.CompletedTask;
                    });
                }
                catch (Exception ex) when (ex is RoomRejectedException or InvalidOperationException)
                {
                    // The caller gets the exception, as documented: this is the caller.
                }
            },
            new GrainTimerCreationOptions { DueTime = TimeSpan.FromMilliseconds(10), Period = Timeout.InfiniteTimeSpan });

    protected override Task<CreateResult> OnCreate(CreateContext context)
    {
        FailOnce(nameof(OnCreate));
        return base.OnCreate(context);
    }

    protected override Task<JoinResult> OnJoin(JoinContext context)
    {
        FailOnce(nameof(OnJoin));
        return base.OnJoin(context);
    }

    protected override Task<JoinResult> OnRejoin(JoinContext context)
    {
        FailOnce(nameof(OnRejoin));
        return base.OnRejoin(context);
    }

    protected override Task OnPresenceChanged(PlayerId player, PresenceStatus status)
    {
        FailOnce(nameof(OnPresenceChanged));
        return Task.CompletedTask;
    }

    protected override Task OnPlayerLeft(PlayerId player, LeaveReason reason)
    {
        FailOnce(nameof(OnPlayerLeft));
        return base.OnPlayerLeft(player, reason);
    }

    protected override Task OnDeadline(string name)
    {
        FailOnce(nameof(OnDeadline));
        return base.OnDeadline(name);
    }

    [OnMessage("remove")]
    public void Remove(PlayerId player, TargetRequest request) => RemoveMember(new PlayerId(request.Player));

    /// <summary>Starts a timer whose callback runs work that throws through ExecuteAsync, outside any operation.</summary>
    [OnMessage("execute-fail")]
    public void ExecuteFail(PlayerId player) =>
        this.RegisterGrainTimer(
            async () =>
            {
                try
                {
                    await ExecuteAsync(() => Task.FromException(new InvalidOperationException("Simulated failure of ExecuteAsync.")));
                }
                catch (InvalidOperationException)
                {
                    // The caller gets the exception, as documented: this is the caller.
                }
            },
            new GrainTimerCreationOptions { DueTime = TimeSpan.FromMilliseconds(10), Period = Timeout.InfiniteTimeSpan });
}

/// <summary>In memory, and cannot build a snapshot.</summary>
[RoomType("bad-snapshot")]
public sealed class BadSnapshotRoom : CounterRoomBase
{
    protected override object? GetSnapshot(PlayerId viewer) => throw new InvalidOperationException("Simulated snapshot failure.");
}

/// <summary>Like "short-grace", and says nothing when a member's grace period runs out: no event moves anyone's stream then.</summary>
[RoomType("quiet")]
public sealed class QuietLeaveRoom : CounterRoomBase
{
    protected override Task OnPlayerLeft(PlayerId player, LeaveReason reason) => Task.CompletedTask;
}

/// <summary>Persistent, and reads back only its newest ten kept events.</summary>
[RoomType("pshort")]
public sealed class ShortHistoryRoom : CounterRoomBase;

/// <summary>Persistent, and fails to activate every time after the first.</summary>
[RoomType("fails-to-activate")]
public sealed class FailsToActivateRoom : CounterRoomBase
{
    /// <summary>How often each room id has been activated.</summary>
    public static readonly ConcurrentDictionary<string, int> Activations = new();

    public override Task OnActivateAsync(CancellationToken cancellationToken) =>
        Activations.AddOrUpdate(RoomId, 1, static (_, count) => count + 1) > 1
            ? throw new InvalidOperationException("Simulated activation failure.")
            : Task.CompletedTask;
}

/// <summary>Records presence changes in its state through OnPresenceChanged.</summary>
[RoomType("watcher")]
public sealed class WatcherRoom : CounterRoomBase
{
    protected override Task OnPresenceChanged(PlayerId player, PresenceStatus status)
    {
        State.Log.Add($"{status}:{player}");
        return Task.CompletedTask;
    }
}

/// <summary>Handles commands it has no [OnMessage] handler for in OnCommand.</summary>
[RoomType("open")]
public sealed class OpenRoom : CounterRoomBase
{
    protected override async Task<object?> OnCommand(string name, PlayerId player, RoomPayload data)
    {
        await Task.Yield();
        switch (name)
        {
            case "double":
                State.Value *= 2;
                Broadcast("changed", new { value = State.Value, by = player.Value });
                return State.Value;
            case "double-then-reject":
                State.Value *= 2;
                Broadcast("changed", new { value = State.Value, by = player.Value });
                Reject("nope", "custom-code");
                return null;
            case "double-then-throw":
                State.Value *= 2;
                Broadcast("changed", new { value = State.Value, by = player.Value });
                throw new InvalidOperationException("boom");
            case "raw":
                return data.IsEmpty ? "(empty)" : System.Text.Encoding.UTF8.GetString(data.Raw.Span);
            case "typed":
                // The test always sends an AddRequest with this command, so the payload is never empty.
                return data.As<AddRequest>()!.Amount;
            case "add":
                // Never reached: the [OnMessage("add")] handler wins.
                return -1;
            default:
                UnknownCommand(name);
                return null;
        }
    }
}

/// <summary>
/// Changes the state in every hook and in OnCommand, and only then reads its payload. A payload that cannot be read
/// therefore fails the operation after the state was changed.
/// </summary>
public abstract class PayloadRoomBase : RoomGrain<CounterState>
{
    protected override Task<CreateResult> OnCreate(CreateContext context)
    {
        State.Value += 100;
        context.Options.As<CreateOptions>();
        return Task.FromResult(CreateResult.Allow());
    }

    protected override Task<JoinResult> OnJoin(JoinContext context)
    {
        State.Value += 100;
        context.Data.As<JoinOptions>();
        return Task.FromResult(JoinResult.Accept());
    }

    protected override Task<JoinResult> OnRejoin(JoinContext context)
    {
        State.Value += 100;
        context.Data.As<JoinOptions>();
        return Task.FromResult(JoinResult.Accept());
    }

    protected override Task<object?> OnCommand(string name, PlayerId player, RoomPayload data)
    {
        State.Value += 100;
        Broadcast("changed", new { value = State.Value, by = player.Value });
        if (name == "hostile")
        {
            data.As<HostilePayload>();
        }
        else
        {
            data.As<AddRequest>();
        }

        return Task.FromResult<object?>(State.Value);
    }

    [OnMessage("declared-hostile")]
    public void DeclaredHostile(HostilePayload payload) => State.Value += 100;

    [OnMessage("get")]
    public int Get() => State.Value;

    /// <summary>Refuses on purpose, without having changed anything.</summary>
    [OnMessage("refuse")]
    public void Refuse() => Reject("no", "refused");

    [OnMessage("deactivate")]
    public void Deactivate() => DeactivateOnIdle();
}

/// <summary>Saved to the shared test storage, RollbackMode.Copy.</summary>
[RoomType("payload")]
public sealed class PayloadRoom : PayloadRoomBase;

/// <summary>Saved to the shared test storage, RollbackMode.None.</summary>
[RoomType("payload-none")]
public sealed class PayloadNoneRoom : PayloadRoomBase;

/// <summary>In memory, RollbackMode.None: there is nothing to restore the state from.</summary>
[RoomType("payload-memory")]
public sealed class PayloadMemoryRoom : PayloadRoomBase;

/// <summary>Overrides OnCommand only to defer to the base class, which means "no such command".</summary>
[RoomType("deferring")]
public sealed class DeferringRoom : CounterRoomBase
{
    protected override Task<object?> OnCommand(string name, PlayerId player, RoomPayload data) => base.OnCommand(name, player, data);

    /// <summary>A handler that happens to share the hook's name: must not confuse the override check.</summary>
    [OnMessage("on-command")]
    public int OnCommand(PlayerId player) => 42;
}

public static class TestSilo
{
    public const string Storage = "shared";

    /// <summary>Adds GrainWire with the settings of the test rooms.</summary>
    /// <param name="silo">The silo.</param>
    /// <param name="more">What a test cluster adds of its own, after the settings of the test rooms.</param>
    public static void Configure(ISiloBuilder silo, Action<GrainWireSiloBuilder>? more = null)
    {
        silo.Services.AddKeyedSingleton<IGrainStorage>(Storage, (services, _) => new SharedTestStorage(
            services.GetRequiredService<Serializer>(), services.GetRequiredService<IGrainStorageSerializer>()));
        more ??= static _ => { };
        silo.AddGrainWire(gw => more(gw
            .ConfigureRoom("pcounter", o => o.StorageProvider = Storage)
            .ConfigureRoom("pcounter-small-dedup", o =>
            {
                o.StorageProvider = Storage;
                // Two blocks of 128 ids. The test host compiles this file too, and cannot see the internal constant.
                o.DedupCapacity = 256;
            })
            .ConfigureRoom("trusting", o => o.Rollback = RollbackMode.None)
            .ConfigureRoom("payload", o => o.StorageProvider = Storage)
            .ConfigureRoom("payload-none", o =>
            {
                o.StorageProvider = Storage;
                o.Rollback = RollbackMode.None;
            })
            .ConfigureRoom("payload-memory", o => o.Rollback = RollbackMode.None)
            .ConfigureRoom("pnone-presence", o =>
            {
                o.StorageProvider = Storage;
                o.Rollback = RollbackMode.None;
            })
            .ConfigureRoom("tiny", o => o.MaxMembers = 2)
            .ConfigureRoom("quick", Quick)
            .ConfigureRoom("pmetrics", o => o.StorageProvider = Storage)
            .ConfigureRoom("hooky", o => o.GracePeriod = TimeSpan.FromMilliseconds(500))
            .ConfigureRoom("short-grace", o => o.GracePeriod = TimeSpan.FromMilliseconds(500))
            .ConfigureRoom("seconds-grace", o => o.GracePeriod = TimeSpan.FromSeconds(3))
            .ConfigureRoom("short-lease", o =>
            {
                o.LeaseTimeout = TimeSpan.FromMilliseconds(900);
                o.LeaseCheckInterval = TimeSpan.FromMilliseconds(100);
            })
            .ConfigureRoom("pshort-grace", o =>
            {
                o.StorageProvider = Storage;
                o.GracePeriod = TimeSpan.FromMilliseconds(500);
            })
            .ConfigureRoom("watcher", Quick)
            .ConfigureRoom("quiet", o => o.GracePeriod = TimeSpan.FromMilliseconds(500))
            .ConfigureRoom("fails-to-activate", o => o.StorageProvider = Storage)
            .ConfigureRoom("pshort", o =>
            {
                o.StorageProvider = Storage;
                o.History.MaxEvents = 10;
            })
            .ConfigureRoom("pquick", o =>
            {
                Quick(o);
                o.StorageProvider = Storage;
            })));
    }

    private static void Quick(RoomOptions options)
    {
        options.GracePeriod = TimeSpan.FromMilliseconds(500);
        options.LeaseTimeout = TimeSpan.FromMilliseconds(900);
        options.LeaseCheckInterval = TimeSpan.FromMilliseconds(100);
    }
}

/// <summary>
/// Grain storage kept in a static dictionary, so it survives a silo being stopped. Writes can be made to fail per room,
/// and the size of a room's record in the format of Orleans' own storage providers can be measured.
/// </summary>
/// <summary>
/// A room record as a storage provider writes it by default: its size, the record read back from it, and how many of
/// its bytes are what it remembers of commands.
/// </summary>
public sealed record ProviderFormatWrite(int Bytes, GrainWire.Storage.RoomRecord<CounterState> Record, int DedupBytes);

public sealed class SharedTestStorage(Serializer serializer, IGrainStorageSerializer providerFormat) : IGrainStorage
{
    private static readonly ConcurrentDictionary<string, (byte[] Data, string ETag)> s_store = new();

    /// <summary>Room ids whose writes fail.</summary>
    public static readonly ConcurrentDictionary<string, bool> FailWrites = new();

    /// <summary>
    /// Room ids whose failures name the grain, in the message and in <see cref="Exception.Data"/>, as some storage
    /// providers write them.
    /// </summary>
    public static readonly ConcurrentDictionary<string, bool> NameGrainInFailures = new();

    private static IOException Failure(GrainId grainId)
    {
        if (!NameGrainInFailures.ContainsKey(grainId.Key.ToString()))
        {
            return new IOException("Simulated storage failure.");
        }

        IOException failure = new($"Simulated storage failure of {grainId}.");
        failure.Data["Grain"] = grainId.ToString();
        return failure;
    }

    /// <summary>Room ids for which only the writes of blocks of remembered commands fail.</summary>
    public static readonly ConcurrentDictionary<string, bool> FailDedupBlockWrites = new();

    /// <summary>Room ids for which only the writes of chunks of results of remembered commands fail.</summary>
    public static readonly ConcurrentDictionary<string, bool> FailDedupChunkWrites = new();

    /// <summary>Room ids for which the deletes of blocks and chunks of remembered commands fail.</summary>
    public static readonly ConcurrentDictionary<string, bool> FailDedupDeletes = new();

    /// <summary>How many deletes of blocks and chunks of remembered commands each room id has made.</summary>
    public static readonly ConcurrentDictionary<string, int> DedupDeletes = new();

    /// <summary>Room ids for which the reads of blocks of remembered commands fail.</summary>
    public static readonly ConcurrentDictionary<string, bool> FailDedupBlockReads = new();

    /// <summary>How many reads of blocks of remembered command ids each room id has made, by block number.</summary>
    public static readonly ConcurrentDictionary<(string Room, string Block), int> DedupBlockReadsByBlock = new();

    /// <summary>How many reads of blocks of remembered command ids each room id has made.</summary>
    public static readonly ConcurrentDictionary<string, int> DedupBlockReads = new();

    /// <summary>Room ids for which only the writes of blocks of kept events fail.</summary>
    public static readonly ConcurrentDictionary<string, bool> FailBlockWrites = new();

    /// <summary>Room ids for which the writes of the room record fail, while blocks are stored.</summary>
    public static readonly ConcurrentDictionary<string, bool> FailRecordWrites = new();

    /// <summary>Room ids for which a write of the room record is saved and then reported as failed, as after a timeout.</summary>
    public static readonly ConcurrentDictionary<string, bool> FailAfterRecordWrites = new();

    /// <summary>Room ids for which the reads of the room record fail.</summary>
    public static readonly ConcurrentDictionary<string, bool> FailRecordReads = new();

    /// <summary>
    /// Room ids whose reads of blocks of kept events wait until the test completes the room's entry. The test adds the
    /// entry before the read.
    /// </summary>
    public static readonly ConcurrentDictionary<string, TaskCompletionSource> HoldBlockReads = new();

    /// <summary>
    /// Room ids whose reads of blocks of remembered command ids wait until the test completes the room's entry. The
    /// test adds the entry before the read.
    /// </summary>
    public static readonly ConcurrentDictionary<string, TaskCompletionSource> HoldDedupBlockReads = new();

    /// <summary>Room ids for which a block of kept events cannot be deleted.</summary>
    public static readonly ConcurrentDictionary<string, bool> FailBlockClears = new();

    /// <summary>
    /// Room ids whose record writes are measured: the last record written, in the format Orleans' storage providers
    /// write by default, by room id; null until the room's next write.
    /// </summary>
    public static readonly ConcurrentDictionary<string, ProviderFormatWrite?> ProviderFormatWrites = new();

    // Room ids whose record reads are counted, by CountRecordReads.
    private static readonly ConcurrentDictionary<string, RecordReads> s_recordReads = new();

    private const string BlockPrefix = "grainwire-history-";
    private const string DedupBlockPrefix = "grainwire-dedup-";
    private const string DedupChunkPrefix = "grainwire-dedup-results-";

    private static bool IsDedupBlock(string stateName) =>
        stateName.StartsWith(DedupBlockPrefix, StringComparison.Ordinal) && !stateName.StartsWith(DedupChunkPrefix, StringComparison.Ordinal);

    // A block of kept events, of remembered commands or of their results: everything stored for a room but its record.
    private static bool IsAnyBlock(string stateName) =>
        stateName.StartsWith(BlockPrefix, StringComparison.Ordinal) || stateName.StartsWith(DedupBlockPrefix, StringComparison.Ordinal);

    // Whether the room record stored under a key holds a history. Kept apart because the stored bytes are opaque here.
    private static readonly ConcurrentDictionary<string, bool> s_hasHistory = new();

    public static int WriteCount;

    /// <summary>
    /// Counts the reads of one room's record, its activations and reloads, until the result is disposed. Reads of its
    /// blocks, of kept events and of remembered commands, are not counted.
    /// </summary>
    public static RecordReads CountRecordReads(string room)
    {
        RecordReads reads = new(room);
        return s_recordReads.TryAdd(room, reads) ? reads : throw new InvalidOperationException($"The reads of room {room} are counted already.");
    }

    /// <summary>The reads counted by <see cref="CountRecordReads"/>.</summary>
    public sealed class RecordReads(string room) : IDisposable
    {
        private int _count;

        public int Count => Volatile.Read(ref _count);

        public void Add() => Interlocked.Increment(ref _count);

        public void Dispose() => s_recordReads.TryRemove(room, out _);
    }

    public Task ReadStateAsync<T>(string stateName, GrainId grainId, IGrainState<T> grainState)
    {
        if (!HoldBlockReads.IsEmpty
            && stateName.StartsWith(BlockPrefix, StringComparison.Ordinal)
            && HoldBlockReads.TryGetValue(grainId.Key.ToString(), out TaskCompletionSource? held))
        {
            return ReadWhenReleasedAsync(held.Task, stateName, grainId, grainState);
        }

        if (!HoldDedupBlockReads.IsEmpty
            && IsDedupBlock(stateName)
            && HoldDedupBlockReads.TryGetValue(grainId.Key.ToString(), out TaskCompletionSource? heldDedup))
        {
            return ReadWhenReleasedAsync(heldDedup.Task, stateName, grainId, grainState);
        }

        return ReadNowAsync(stateName, grainId, grainState);
    }

    private async Task ReadWhenReleasedAsync<T>(Task released, string stateName, GrainId grainId, IGrainState<T> grainState)
    {
        await released;
        await ReadNowAsync(stateName, grainId, grainState);
    }

    private Task ReadNowAsync<T>(string stateName, GrainId grainId, IGrainState<T> grainState)
    {
        if (!s_recordReads.IsEmpty
            && !IsAnyBlock(stateName)
            && s_recordReads.TryGetValue(grainId.Key.ToString(), out RecordReads? counted))
        {
            counted.Add();
        }

        if (!IsAnyBlock(stateName) && FailRecordReads.ContainsKey(grainId.Key.ToString()))
        {
            throw Failure(grainId);
        }

        if (IsDedupBlock(stateName))
        {
            string room = grainId.Key.ToString();
            DedupBlockReads.AddOrUpdate(room, 1, (_, reads) => reads + 1);
            DedupBlockReadsByBlock.AddOrUpdate((room, stateName), 1, (_, reads) => reads + 1);
            if (FailDedupBlockReads.ContainsKey(room))
            {
                throw Failure(grainId);
            }
        }

        if (s_store.TryGetValue(Key(stateName, grainId), out (byte[] Data, string ETag) stored))
        {
            grainState.State = serializer.Deserialize<T>(stored.Data);
            grainState.ETag = stored.ETag;
            grainState.RecordExists = true;
        }
        else
        {
            grainState.State = Activator.CreateInstance<T>();
            grainState.ETag = null;
            grainState.RecordExists = false;
        }

        return Task.CompletedTask;
    }

    public Task WriteStateAsync<T>(string stateName, GrainId grainId, IGrainState<T> grainState)
    {
        bool isHistoryBlock = stateName.StartsWith(BlockPrefix, StringComparison.Ordinal);
        bool isDedupChunk = stateName.StartsWith(DedupChunkPrefix, StringComparison.Ordinal);
        bool isDedupBlock = IsDedupBlock(stateName);
        bool isBlock = isHistoryBlock || isDedupBlock || isDedupChunk;
        string room = grainId.Key.ToString();
        if (FailWrites.ContainsKey(room) || (isHistoryBlock && FailBlockWrites.ContainsKey(room))
            || (isDedupBlock && FailDedupBlockWrites.ContainsKey(room)) || (isDedupChunk && FailDedupChunkWrites.ContainsKey(room))
            || (!isBlock && FailRecordWrites.ContainsKey(room)))
        {
            throw Failure(grainId);
        }

        string key = Key(stateName, grainId);
        if (s_store.TryGetValue(key, out (byte[] Data, string ETag) stored) && stored.ETag != grainState.ETag)
        {
            throw new InconsistentStateException("ETag mismatch.");
        }

        string etag = Guid.NewGuid().ToString("N");
        s_store[key] = (serializer.SerializeToArray(grainState.State), etag);
        if (grainState.State is GrainWire.Storage.RoomRecord<CounterState> record)
        {
            s_hasHistory[key] = record.History is not null;
        }

        if (!isBlock && ProviderFormatWrites.ContainsKey(room) && grainState.State is GrainWire.Storage.RoomRecord<CounterState> measured)
        {
            BinaryData written = providerFormat.Serialize(measured);
            GrainWire.Storage.RoomRecord<CounterState> readBack = providerFormat.Deserialize<GrainWire.Storage.RoomRecord<CounterState>>(written)
                ?? throw new InvalidOperationException("The provider format read back no record.");

            // What the record carries for de-duplication: the same record written without it. The room's turn waits for
            // this call, so nothing else sees the record while its fields are swapped.
            (GrainWire.Storage.DedupLog dedup, List<string>? results, GrainWire.Storage.DedupIndex? index) = (measured.Dedup, measured.DedupResults, measured.DedupBlocks);
            (measured.Dedup, measured.DedupResults, measured.DedupBlocks) = (new(), null, null);
            int without = providerFormat.Serialize(measured).ToMemory().Length;
            (measured.Dedup, measured.DedupResults, measured.DedupBlocks) = (dedup, results, index);
            ProviderFormatWrites[room] = new(written.ToMemory().Length, readBack, written.ToMemory().Length - without);
        }

        grainState.ETag = etag;
        grainState.RecordExists = true;
        Interlocked.Increment(ref WriteCount);
        if (!isBlock && FailAfterRecordWrites.ContainsKey(room))
        {
            throw new TimeoutException("Simulated: the write was saved, and its answer was lost.");
        }

        return Task.CompletedTask;
    }

    public Task ClearStateAsync<T>(string stateName, GrainId grainId, IGrainState<T> grainState)
    {
        bool isDedup = stateName.StartsWith(DedupBlockPrefix, StringComparison.Ordinal);
        if (isDedup)
        {
            DedupDeletes.AddOrUpdate(grainId.Key.ToString(), 1, (_, deletes) => deletes + 1);
        }

        if (FailWrites.ContainsKey(grainId.Key.ToString()) || (stateName.StartsWith(BlockPrefix, StringComparison.Ordinal) && FailBlockClears.ContainsKey(grainId.Key.ToString()))
            || (isDedup && FailDedupDeletes.ContainsKey(grainId.Key.ToString())))
        {
            throw Failure(grainId);
        }

        // Like a real provider, a clear is refused when the caller has not read the state it clears.
        string key = Key(stateName, grainId);
        if (s_store.TryGetValue(key, out (byte[] Data, string ETag) stored) && stored.ETag != grainState.ETag)
        {
            throw new InconsistentStateException("ETag mismatch.");
        }

        s_store.TryRemove(key, out _);
        grainState.State = Activator.CreateInstance<T>();
        grainState.ETag = null;
        grainState.RecordExists = false;
        return Task.CompletedTask;
    }

    /// <summary>Whether the room record last stored for a room holds a history.</summary>
    public static bool HasHistory(string roomType, string roomId) =>
        s_hasHistory.Any(entry => entry.Value && entry.Key.EndsWith($"gw-room-{roomType}/{roomId}", StringComparison.Ordinal));

    /// <summary>How many blocks of kept events are stored for a room.</summary>
    public static int BlockCount(string roomType, string roomId) =>
        s_store.Keys.Count(k => k.StartsWith(BlockPrefix, StringComparison.Ordinal) && k.EndsWith($"gw-room-{roomType}/{roomId}", StringComparison.Ordinal));

    /// <summary>How many blocks of remembered command ids are stored for a room.</summary>
    public static int DedupBlockCount(string roomType, string roomId) =>
        s_store.Keys.Count(k => IsDedupBlock(k) && k.EndsWith($"gw-room-{roomType}/{roomId}", StringComparison.Ordinal));

    /// <summary>How many chunks of results of remembered commands are stored for a room.</summary>
    public static int DedupChunkCount(string roomType, string roomId) =>
        s_store.Keys.Count(k => k.StartsWith(DedupChunkPrefix, StringComparison.Ordinal) && k.EndsWith($"gw-room-{roomType}/{roomId}", StringComparison.Ordinal));

    /// <summary>
    /// Takes away the block of remembered command ids of a number stored for a room, or puts it back when
    /// <paramref name="restore"/> holds what was taken, as a store that lost it would.
    /// </summary>
    /// <returns>What was taken away, to put back later.</returns>
    public static (string Key, (byte[] Data, string ETag) Value)? LoseDedupBlock(string roomType, string roomId, long number)
    {
        string? key = s_store.Keys.FirstOrDefault(k => k.StartsWith($"{DedupBlockPrefix}{number}|", StringComparison.Ordinal) && k.EndsWith($"gw-room-{roomType}/{roomId}", StringComparison.Ordinal));
        return key is not null && s_store.TryRemove(key, out (byte[] Data, string ETag) value) ? (key, value) : null;
    }

    /// <summary>Puts back a block that <see cref="LoseDedupBlock"/> took away.</summary>
    public static void Restore((string Key, (byte[] Data, string ETag) Value) taken) => s_store[taken.Key] = taken.Value;

    /// <summary>Takes away every chunk of results of remembered commands stored for a room, as a store that lost them would.</summary>
    public static void LoseDedupChunks(string roomType, string roomId)
    {
        foreach (string key in s_store.Keys.Where(k => k.StartsWith(DedupChunkPrefix, StringComparison.Ordinal) && k.EndsWith($"gw-room-{roomType}/{roomId}", StringComparison.Ordinal)).ToList())
        {
            s_store.TryRemove(key, out _);
        }
    }

    public static bool Contains(string roomType, string roomId) => s_store.Keys.Any(k => k.EndsWith($"gw-room-{roomType}/{roomId}", StringComparison.Ordinal));

    private static string Key(string stateName, GrainId grainId) => $"{stateName}|{grainId}";
}
