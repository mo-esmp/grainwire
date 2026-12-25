using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using GrainWire.Internal;
using GrainWire.Protocol;
using GrainWire.Tests.Support;
using Microsoft.Extensions.DependencyInjection;
using Orleans.Configuration;
using Orleans.Serialization;
using Orleans.TestingHost;
using Xunit.Abstractions;
using static GrainWire.Tests.Support.Polling;

namespace GrainWire.Tests;

/// <summary>What a look into a room can show of its state, and how the room decides.</summary>
public enum LookMode
{
    Default,
    Hidden,
    Throwing,
    Unserializable,
    Blocking,
}

/// <summary>
/// A room whose <c>GetInspectedState</c> does what the test asks for its id, and counts its calls. "deadlines" schedules
/// many deadlines with long names.
/// </summary>
public abstract class LookRoomBase : CounterRoomBase
{
    /// <summary>What each room id shows of its state; the default when the id is not named.</summary>
    public static readonly ConcurrentDictionary<string, LookMode> Modes = new();

    /// <summary>How often each room id's GetInspectedState has run.</summary>
    public static readonly ConcurrentDictionary<string, int> Inspections = new();

    /// <summary>
    /// The gates of the rooms in <see cref="LookMode.Blocking"/>: GetInspectedState completes Entered, then waits for
    /// Release, at most 30 seconds.
    /// </summary>
    internal static readonly ConcurrentDictionary<string, (TaskCompletionSource Entered, ManualResetEventSlim Release)> Blocking = new();

    protected override object? GetInspectedState()
    {
        Inspections.AddOrUpdate(RoomId, 1, static (_, count) => count + 1);
        switch (Modes.GetValueOrDefault(RoomId))
        {
            case LookMode.Hidden:
                return null;
            case LookMode.Throwing:
                throw new InvalidOperationException("Cannot show this room: " + new string('e', 2_000));
            case LookMode.Unserializable:
                Loop loop = new();
                loop.Next = loop;
                return loop;
            case LookMode.Blocking:
                // GetInspectedState is synchronous, so it holds the room's turn by blocking.
                if (Blocking.TryGetValue(RoomId, out (TaskCompletionSource Entered, ManualResetEventSlim Release) gate))
                {
                    gate.Entered.TrySetResult();
                    gate.Release.Wait(TimeSpan.FromSeconds(30));
                }

                return base.GetInspectedState();
            default:
                return base.GetInspectedState();
        }
    }

    /// <summary>
    /// Schedules <see cref="ManyDeadlines.Count"/> deadlines whose names begin with their number and are
    /// <see cref="ManyDeadlines.NameLength"/> characters long; the later the number, the sooner it is due. The last one's
    /// name has a character of two UTF-16 units across the cut at 256.
    /// </summary>
    [OnMessage("deadlines")]
    public void Deadlines(ManyDeadlines request)
    {
        DateTimeOffset start = Now + TimeSpan.FromHours(1);
        for (int i = 0; i < request.Count; i++)
        {
            Schedule(RoomLookTests.DeadlineName(i, request.Count, request.NameLength), start + TimeSpan.FromSeconds(request.Count - i));
        }
    }
}

public sealed record ManyDeadlines(int Count, int NameLength);

[RoomType("look")]
public sealed class LookRoom : LookRoomBase;

/// <summary>Saved to the shared test storage.</summary>
[RoomType("plook")]
public sealed class StoredLookRoom : LookRoomBase;

/// <summary>Saved to the shared test storage; its kept events cannot be read after a minute.</summary>
[RoomType("plook-aged")]
public sealed class AgedLookRoom : LookRoomBase;

/// <summary>
/// Reads itself as a look would while it is being created, before its record exists. A look's tick never gets there:
/// the room is busy creating itself, and a creation that is refused deactivates the room before the next message.
/// </summary>
[RoomType("look-early")]
public sealed class EarlyLookRoom : LookRoomBase
{
    /// <summary>What reading itself in OnCreate gave, by room id.</summary>
    internal static readonly ConcurrentDictionary<string, RoomDetails?> Read = new();

    protected override Task<CreateResult> OnCreate(CreateContext context)
    {
        Read[RoomId] = ((IInspectedRoom)this).Inspect();
        return base.OnCreate(context);
    }
}

/// <summary>
/// Saved to the shared test storage. While a test holds a gate for its id, its deactivation waits in
/// <c>OnDeactivateAsync</c>: the activation is then stopping, and still in the silo's table.
/// </summary>
[RoomType("plook-stopping")]
public sealed class StoppingLookRoom : LookRoomBase
{
    /// <summary>Room ids whose deactivation waits: it completes Entered and waits for Release.</summary>
    internal static readonly ConcurrentDictionary<string, (TaskCompletionSource Entered, TaskCompletionSource Release)> Gates = new();

    public override async Task OnDeactivateAsync(DeactivationReason reason, CancellationToken cancellationToken)
    {
        if (Gates.TryGetValue(RoomId, out (TaskCompletionSource Entered, TaskCompletionSource Release) gate))
        {
            gate.Entered.TrySetResult();
            await gate.Release.Task.WaitAsync(cancellationToken);
        }
    }
}

/// <summary>Goes to sleep after a few seconds without a call.</summary>
[RoomType("look-sleepy")]
public sealed class SleepyLookRoom : LookRoomBase;

/// <summary>
/// The host's clock, moved forward by the tests and never back: Orleans plans by it when a room goes to sleep, and
/// after a step back it does not activate a room whose sleep would come before a time it has already dealt with.
/// </summary>
public sealed class LookClock : TimeProvider
{
    public static readonly LookClock Instance = new();

    private long _offsetTicks;

    public void Advance(TimeSpan by)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(by, TimeSpan.Zero);
        Interlocked.Add(ref _offsetTicks, by.Ticks);
    }

    public override DateTimeOffset GetUtcNow() => System.GetUtcNow() + TimeSpan.FromTicks(Interlocked.Read(ref _offsetTicks));
}

/// <summary>The JSON serializer, counting the states it serializes by the text that begins their log.</summary>
public sealed class CountingSerializer : IRoomSerializer
{
    public static readonly CountingSerializer Instance = new();

    private readonly JsonRoomSerializer _json = new();

    /// <summary>How often a state was serialized, by the first 32 characters of the first entry of its log.</summary>
    public ConcurrentDictionary<string, int> States { get; } = new();

    public byte[]? Serialize(object? value)
    {
        if (value is CounterState { Log: [{ Length: >= 32 } first, ..] })
        {
            States.AddOrUpdate(first[..32], 1, static (_, count) => count + 1);
        }

        return _json.Serialize(value);
    }

    public object? Deserialize(byte[] data, Type type) => _json.Deserialize(data, type);
}

/// <summary>
/// One silo of its own for the looks: the test rooms, the "look" rooms, a type that goes to sleep after 3 seconds, the
/// counting serializer and a clock the tests can move.
/// </summary>
public sealed class LookClusterFixture : IAsyncLifetime
{
    // Safe: xUnit calls InitializeAsync, which sets it, before any test reads it.
    public TestCluster Cluster { get; private set; } = null!;

    public IServiceProvider Silo => Cluster.GetSiloServiceProvider();

    public async Task InitializeAsync()
    {
        TestClusterBuilder builder = new(1);
        builder.AddSiloBuilderConfigurator<Configurator>();
        Cluster = builder.Build();
        await Cluster.DeployAsync();
    }

    public async Task DisposeAsync() => await Cluster.DisposeAsync();

    private sealed class Configurator : ISiloConfigurator
    {
        public void Configure(ISiloBuilder silo)
        {
            silo.Services.AddSingleton<TimeProvider>(LookClock.Instance);
            silo.Services.AddSingleton<IRoomSerializer>(CountingSerializer.Instance);
            silo.Configure<GrainCollectionOptions>(options =>
            {
                options.CollectionQuantum = TimeSpan.FromSeconds(1);
                // Safe: a class that is not generic has a full name.
                options.ClassSpecificCollectionAge[typeof(SleepyLookRoom).FullName!] = TimeSpan.FromSeconds(3);
            });
            TestSilo.Configure(silo);
            silo.AddGrainWire(gw => gw
                .ConfigureRoom("plook", o => o.StorageProvider = TestSilo.Storage)
                .ConfigureRoom("plook-aged", o =>
                {
                    o.StorageProvider = TestSilo.Storage;
                    o.History.MaxAge = TimeSpan.FromMinutes(1);
                })
                .ConfigureRoom("plook-stopping", o => o.StorageProvider = TestSilo.Storage));
        }
    }
}

/// <summary>
/// Looking into one room (design 6.5): the silo gets a turn in the room by a one-time grain timer, which reaches only
/// the activation in its table, does not keep it awake, and is dropped when the activation is gone. That is how Orleans
/// 10.4.2 behaves by its source and not a documented promise, so these tests pin it.
/// </summary>
public sealed class RoomLookTests(LookClusterFixture fixture, ITestOutputHelper output) : IClassFixture<LookClusterFixture>
{
    private static readonly TimeSpan s_wait = TimeSpan.FromSeconds(15);

    private RoomTable Table => fixture.Silo.GetRequiredService<RoomTable>();

    private SiloAddress SiloAddress => fixture.Silo.GetRequiredService<ILocalSiloDetails>().SiloAddress;

    private FakeGateway NewGateway() => new(fixture.Cluster.GrainFactory);

    private ISiloInspectorGrain Inspector => fixture.Cluster.GrainFactory.GetGrain<ISiloInspectorGrain>(SiloAddress.ToParsableString());

    private async Task<RoomDetails> Look(RoomAddress room)
    {
        SiloRoom answer = await Inspector.Room(room.Type, room.Id).WaitAsync(s_wait);
        Assert.Equal(SiloAddress, answer.Silo);
        Assert.NotNull(answer.Details);

        // Safe: asserted just above.
        return answer.Details!;
    }

    private RoomSummary SummaryOf(RoomAddress room)
    {
        Assert.True(Table.TryGet(room.ToGrainId(), out RoomSummary? summary), $"Room {room.Id} is not in the table.");

        // Safe: TryGet returned true.
        return summary!;
    }

    // Whether a stream has every event from its first to its last: one-way deliveries can arrive out of order.
    private static bool Contiguous(List<Delivered> events)
    {
        long[] seqs = [.. events.Where(e => e.Sequenced).Select(e => e.Seq).Distinct().Order()];
        return seqs.Length > 0 && seqs[^1] - seqs[0] + 1 == seqs.Length;
    }

    private static int StateBytesOf(RoomDetails details)
    {
        Assert.NotNull(details.State);
        return details.State.Length;
    }

    private static T StateOf<T>(RoomDetails details)
    {
        Assert.NotNull(details.State);
        T? state = JsonSerializer.Deserialize<T>(details.State, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.NotNull(state);
        return state;
    }

    internal static string DeadlineName(int i, int count, int length)
    {
        string name = i.ToString("D5", System.Globalization.CultureInfo.InvariantCulture);
        if (i == count - 1 && length > 256)
        {
            // The first one due: a character of two units at 255 and 256, which a cut must not split.
            return (name + new string('s', 250) + "\U0001F600").PadRight(length, 's');
        }

        return name.PadRight(length, 'd');
    }

    [Fact]
    public async Task A_room_shows_its_state_members_deadlines_and_kept_events()
    {
        FakeGateway gateway = NewGateway();
        RoomAddress room = Rooms.New("plook");
        RoomReply created = await gateway.Join(room, "alice", "a1", options: new CreateOptions(Start: 7));
        Assert.Equal(ReplyStatus.Ok, created.Status);
        Assert.Equal(ReplyStatus.Ok, (await gateway.Join(room, "bob", "b1", create: false, data: new JoinOptions(Role: "player"))).Status);
        Assert.Equal(ReplyStatus.Ok, (await gateway.Join(room, "bob", "b2", create: false)).Status);
        Assert.Equal(ReplyStatus.Ok, (await gateway.Command(room, "alice", "a1", "schedule", new DelayRequest(3_600_000))).Status);
        Assert.Equal(ReplyStatus.Ok, (await gateway.Command(room, "alice", "a1", "say", new SayRequest("one"))).Status);
        Assert.Equal(ReplyStatus.Ok, (await gateway.Command(room, "bob", "b1", "say", new SayRequest("two"))).Status);

        RoomSummary summary = SummaryOf(room);
        (long commands, long lastActivity) = (summary.Commands, summary.LastActivity);
        SharedTestStorage.ProviderFormatWrites[room.Id] = null;
        try
        {
            RoomDetails details = await Look(room);

            Assert.Equal(LookOutcome.Ok, details.Outcome);
            Assert.Equal((room.Type, room.Id, created.Incarnation, SiloAddress), (details.Room.Type, details.Room.Id, details.Room.Incarnation, details.Room.Silo));
            Assert.Equal(7, StateOf<CounterState>(details).Value);
            Assert.Equal(StateBytesOf(details), details.StateBytes);
            Assert.Null(details.StateError);
            Assert.Equal(
                [("alice", "owner", PresenceStatus.Online, 1), ("bob", "player", PresenceStatus.Online, 2)],
                details.Members.Select(m => (m.Player, m.Role, m.Presence, m.Connections)));
            // By the host's clock, which another test may have moved on.
            DateTimeOffset now = LookClock.Instance.GetUtcNow();
            Assert.All(details.Members, m => Assert.InRange(m.JoinedAt, now.AddMinutes(-1), now));
            Assert.Equal(2, details.MemberCount);
            DeadlineRow deadline = Assert.Single(details.Deadlines);
            Assert.Equal("bump", deadline.Name);
            Assert.InRange(deadline.DueAt, now.AddMinutes(59), now.AddMinutes(60));
            Assert.Equal(1, details.DeadlineCount);
            Assert.Equal(2, details.KeptEvents);
            Assert.False(details.Truncated);
            Assert.Empty(details.Problems);

            // It changed nothing: no save, no command or activity, and the connections are as they were.
            RoomDetails again = await Look(room);
            Assert.Equal(details.Members, again.Members);
            Assert.Null(SharedTestStorage.ProviderFormatWrites[room.Id]);
            Assert.Equal((commands, lastActivity), (summary.Commands, summary.LastActivity));
            Assert.Equal(ReplyStatus.Ok, (await gateway.Command(room, "alice", "a1", "add", new AddRequest(1))).Status);
            Assert.Equal(8, StateOf<CounterState>(await Look(room)).Value);

            // And sent no event: in every stream the change comes right after what was said.
            foreach (string client in new[] { "a1", "b1", "b2" })
            {
                List<Delivered> events = await gateway.WaitFor(client, list => list.Any(e => e.Type == "changed") && Contiguous(list));
                Assert.Equal(["said", "said", "changed"], events.Where(e => e.Sequenced).OrderBy(e => e.Seq).Select(e => e.Type).TakeLast(3));
            }
        }
        finally
        {
            SharedTestStorage.ProviderFormatWrites.TryRemove(room.Id, out _);
            await gateway.Command(room, "alice", "a1", "close");
        }
    }

    /// <summary>
    /// The count is of the kept events the room's record holds, which a look reads without storage: the times of the
    /// events of a sealed block are in the block alone. One past its age stays in the count until the room lets go of
    /// it, while a read of the history leaves it out.
    /// </summary>
    [Fact]
    public async Task Kept_events_count_those_past_their_age_that_the_room_still_holds()
    {
        FakeGateway gateway = NewGateway();
        RoomAddress room = Rooms.New("plook-aged");
        await gateway.Join(room, "alice", "a1");
        Assert.Equal(ReplyStatus.Ok, (await gateway.Command(room, "alice", "a1", "say", new SayRequest("one"))).Status);
        Assert.Equal(1, (await Look(room)).KeptEvents);

        try
        {
            LookClock.Instance.Advance(TimeSpan.FromMinutes(2));
            RoomReply page = await gateway.History(room, "alice");
            Assert.Equal(ReplyStatus.Ok, page.Status);
            Assert.Empty(page.Page?.Events ?? []);
            Assert.Equal(1, (await Look(room)).KeptEvents);
        }
        finally
        {
            await gateway.Command(room, "alice", "a1", "close");
        }
    }

    [Fact]
    public async Task A_room_whose_handler_never_returns_gives_the_summary_after_2_seconds()
    {
        FakeGateway gateway = NewGateway();
        RoomAddress room = Rooms.New("look");
        await gateway.Join(room, "alice", "a1");
        Task<RoomReply> held = gateway.Command(room, "alice", "a1", "hold");
        try
        {
            await Until(() => CounterRoomBase.Holding.ContainsKey(room.Id), "the hold to start");
            Stopwatch watch = Stopwatch.StartNew();
            RoomDetails details = await Look(room);
            watch.Stop();

            Assert.Equal(LookOutcome.NoAnswer, details.Outcome);
            Assert.True(watch.Elapsed >= TimeSpan.FromSeconds(1.9), $"The answer came after {watch.Elapsed}.");
            Assert.Equal((TurnKind.Command, "hold"), (details.Room.Running, details.Room.RunningName));
            Assert.InRange(details.Room.RunningMs, 1_900, 60_000);
            Assert.Null(details.State);
            Assert.Empty(details.Members);
            Assert.Equal(0, LookRoomBase.Inspections.GetValueOrDefault(room.Id));
        }
        finally
        {
            CounterRoomBase.Held.GetOrAdd(room.Id, static _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult();
            await held.WaitAsync(s_wait);
        }

        await gateway.Command(room, "alice", "a1", "close");
    }

    [Fact]
    public async Task A_look_that_blocks_in_the_room_shows_as_the_inspection_that_has_its_turn()
    {
        FakeGateway gateway = NewGateway();
        RoomAddress room = Rooms.New("look");
        await gateway.Join(room, "alice", "a1");
        RoomSummary summary = SummaryOf(room);
        (long commands, long lastActivity) = (summary.Commands, summary.LastActivity);
        (TaskCompletionSource Entered, ManualResetEventSlim Release) gate = (new(TaskCreationOptions.RunContinuationsAsynchronously), new());
        LookRoomBase.Blocking[room.Id] = gate;
        LookRoomBase.Modes[room.Id] = LookMode.Blocking;
        try
        {
            Task<RoomDetails> looking = Look(room);
            await gate.Entered.Task.WaitAsync(s_wait);

            // Commands wait behind the look, so it has the turn as anything else would: a look that hangs is a stuck room.
            Assert.True(summary.TryGetTurn(out TurnKind kind, out string? name, out _));
            Assert.Equal((TurnKind.Inspect, null), (kind, name));
            Assert.True(RoomOrder.NeedsAttention(summary, Environment.TickCount64 + RoomOrder.StuckAfterMs + 1));

            // The silo stops waiting after 2 seconds and answers with the row, which names the look.
            RoomDetails details = await looking.WaitAsync(s_wait);
            Assert.Equal(LookOutcome.NoAnswer, details.Outcome);
            Assert.Equal(TurnKind.Inspect, details.Room.Running);
        }
        finally
        {
            gate.Release.Set();
            LookRoomBase.Modes.TryRemove(room.Id, out _);
            LookRoomBase.Blocking.TryRemove(room.Id, out _);
        }

        // The look ends its turn, and started no operation and no activity.
        await Until(() => !summary.TryGetTurn(out _, out _, out _), "the look to end its turn");
        Assert.Equal((commands, lastActivity), (summary.Commands, summary.LastActivity));
        RoomDetails next = await Look(room);
        Assert.Equal(LookOutcome.Ok, next.Outcome);
        Assert.Null(next.Room.Running);
        await gateway.Command(room, "alice", "a1", "close");
    }

    [Fact]
    public async Task Viewers_who_keep_asking_leave_one_look_waiting()
    {
        // They ask the look itself and not the inspector, whose callers give up after 5 seconds: a machine that stands still
        // for longer would fail them.
        FakeGateway gateway = NewGateway();
        RoomAddress room = Rooms.New("look");
        await gateway.Join(room, "alice", "a1");
        RoomSummary summary = SummaryOf(room);
        Task<RoomReply> held = gateway.Command(room, "alice", "a1", "hold");
        try
        {
            await Until(() => CounterRoomBase.Holding.ContainsKey(room.Id), "the hold to start");

            // 20 looks, a quarter of a second apart: they span more than two waits of 2 seconds.
            List<Task> looks = [];
            for (int i = 0; i < 20; i++)
            {
                looks.Add(Assert.ThrowsAsync<TimeoutException>(() => RoomLook.At(summary, RoomLook.Wait)));
                await Task.Delay(250);
            }

            await Task.WhenAll(looks).WaitAsync(s_wait);
        }
        finally
        {
            CounterRoomBase.Held.GetOrAdd(room.Id, static _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult();
            await held.WaitAsync(s_wait);
        }

        // The one look that waited runs after the hold; a new one runs after it, and nothing else waited in between. It is
        // counted a moment before it is over, and who asks in that moment still gets its answer.
        await Until(() => LookRoomBase.Inspections.GetValueOrDefault(room.Id) >= 1 && summary.Look is null, "the waiting look to end");
        Assert.Equal(LookOutcome.Ok, (await Look(room)).Outcome);
        Assert.Equal(2, LookRoomBase.Inspections.GetValueOrDefault(room.Id));

        await gateway.Command(room, "alice", "a1", "close");
    }

    [Fact]
    public async Task A_look_never_wakes_a_room()
    {
        // Each round holds a stored room in its deactivation, after it has stopped taking messages and while it is still
        // in the table, and looks at it then: the tick is queued on an activation that is stopping (RoomLook.Queued). It
        // must be dropped with the activation, not run on it and not passed to a new one.
        FakeGateway gateway = NewGateway();
        List<RoomAddress> rooms = [];
        List<WeakReference> looks = [];
        for (int i = 0; i < 50; i++)
        {
            RoomAddress room = Rooms.New("plook-stopping");
            rooms.Add(room);
            await gateway.Join(room, "alice", "a1");

            // Due soon after the room has gone to sleep: a room that woke would run it at once, and fail.
            Assert.Equal(ReplyStatus.Ok, (await gateway.Command(room, "alice", "a1", "schedule", new DelayRequest(1_000))).Status);
            CounterRoomBase.DeadlineFailures[room.Id] = 1;
            RoomSummary summary = SummaryOf(room);
            (TaskCompletionSource Entered, TaskCompletionSource Release) gate =
                (new(TaskCreationOptions.RunContinuationsAsynchronously), new(TaskCreationOptions.RunContinuationsAsynchronously));
            StoppingLookRoom.Gates[room.Id] = gate;
            try
            {
                await gateway.Command(room, "alice", "a1", "deactivate");
                await gate.Entered.Task.WaitAsync(s_wait);
                Assert.True(Table.TryGet(room.ToGrainId(), out RoomSummary? listed) && ReferenceEquals(summary, listed), "The stopping room left the table early.");
                SharedTestStorage.ProviderFormatWrites[room.Id] = null;

                looks.Add(await LookWhileStopping(summary, gate.Release));
            }
            finally
            {
                gate.Release.TrySetResult();
                StoppingLookRoom.Gates.TryRemove(room.Id, out _);
            }

            await summary.Context.Deactivated.WaitAsync(s_wait);
            Assert.Null(summary.Look);
            Assert.Equal(0, LookRoomBase.Inspections.GetValueOrDefault(room.Id));
        }

        // Every deadline is due by now, and would have run in a room that woke.
        await Task.Delay(1_500);
        foreach (RoomAddress room in rooms)
        {
            Assert.False(Table.TryGet(room.ToGrainId(), out _), $"Room {room.Id} woke.");
            Assert.Equal(1, CounterRoomBase.DeadlineFailures[room.Id]);
            Assert.Null(SharedTestStorage.ProviderFormatWrites[room.Id]);
            Assert.Equal(0, LookRoomBase.Inspections.GetValueOrDefault(room.Id));
            SharedTestStorage.ProviderFormatWrites.TryRemove(room.Id, out _);
        }

        // And nothing holds on to the looks.
        await Until(() =>
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            return looks.All(look => !look.IsAlive);
        }, "every look to be collected");
    }

    // Not inlined, so that nothing of the look stays on the caller's stack.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task<WeakReference> LookWhileStopping(RoomSummary summary, TaskCompletionSource release)
    {
        RoomLook look = RoomLook.For(summary);

        // The registration returned the tick's timer: it was queued on the stopping activation, not refused.
        Assert.True(look.Queued);
        Assert.False(look.Answer.IsCompleted);
        release.TrySetResult();
        Assert.Null(await look.Answer.WaitAsync(s_wait));
        return new WeakReference(look);
    }

    [Fact]
    public async Task A_room_that_is_closed_and_created_again_never_gives_the_old_summary_with_the_new_state()
    {
        FakeGateway gateway = NewGateway();
        RoomAddress room = Rooms.New("look");
        Dictionary<string, int> values = [];
        RoomReply first = await gateway.Join(room, "alice", "a1", options: new CreateOptions(Start: 1_000));
        Assert.NotNull(first.Incarnation);
        values[first.Incarnation] = 1_000;
        for (int i = 1; i <= 50; i++)
        {
            RoomSummary old = SummaryOf(room);

            // One look races the close, one comes after it, and the new room is created while either may still wait.
            Task<RoomDetails?> during = RoomLook.At(old, RoomLook.Wait);
            Task<RoomReply> closing = gateway.Command(room, "alice", "a1", "close");
            Assert.Equal(ReplyStatus.Ok, (await closing.WaitAsync(s_wait)).Status);
            Task<RoomDetails?> after = RoomLook.At(old, RoomLook.Wait);
            RoomReply created = await gateway.Join(room, "alice", "a1", options: new CreateOptions(Start: 1_000 + i)).WaitAsync(s_wait);
            Assert.Equal(ReplyStatus.Ok, created.Status);
            Assert.NotNull(created.Incarnation);
            values[created.Incarnation] = 1_000 + i;

            foreach (Task<RoomDetails?> look in new[] { during, after })
            {
                if (await look.WaitAsync(s_wait) is { } details)
                {
                    Assert.NotNull(details.Room.Incarnation);
                    Assert.Equal(values[details.Room.Incarnation], StateOf<CounterState>(details).Value);
                }
            }

            RoomDetails current = await Look(room);
            Assert.Equal(created.Incarnation, current.Room.Incarnation);
            Assert.Equal(1_000 + i, StateOf<CounterState>(current).Value);
        }

        await gateway.Command(room, "alice", "a1", "close");
    }

    [Fact]
    public async Task A_room_whose_record_does_not_exist_shows_nothing()
    {
        FakeGateway gateway = NewGateway();
        RoomAddress room = Rooms.New("look-early");
        Assert.Equal(ReplyStatus.Ok, (await gateway.Join(room, "alice", "a1")).Status);

        // Listed as being created, and not shown: as if it were not there.
        Assert.True(EarlyLookRoom.Read.TryGetValue(room.Id, out RoomDetails? early));
        Assert.Null(early);
        Assert.Equal(LookOutcome.Ok, (await Look(room)).Outcome);
        await gateway.Command(room, "alice", "a1", "close");
    }

    [Fact]
    public async Task A_room_that_is_watched_still_goes_to_sleep()
    {
        FakeGateway gateway = NewGateway();
        RoomAddress room = Rooms.New("look-sleepy");
        await gateway.Join(room, "alice", "a1");
        RoomSummary summary = SummaryOf(room);

        // Its type sleeps after 3 seconds without a call; it is looked at every 200 ms.
        Stopwatch watch = Stopwatch.StartNew();
        while (Table.TryGet(room.ToGrainId(), out _))
        {
            Assert.True(watch.Elapsed < s_wait, "The watched room stayed awake.");
            SiloRoom answer = await Inspector.Room(room.Type, room.Id).WaitAsync(s_wait);
            Assert.True(answer.Details is null || answer.Details.Outcome == LookOutcome.Ok);
            await Task.Delay(200);
        }

        await summary.Context.Deactivated.WaitAsync(s_wait);
        Assert.True(LookRoomBase.Inspections.GetValueOrDefault(room.Id) >= 5);
        Assert.Null((await Inspector.Room(room.Type, room.Id).WaitAsync(s_wait)).Details);
    }

    [Fact]
    public async Task A_look_leaves_no_timer_behind()
    {
        FakeGateway gateway = NewGateway();
        RoomAddress room = Rooms.New("look");
        await gateway.Join(room, "alice", "a1");
        RoomSummary summary = SummaryOf(room);

        List<WeakReference> looks = [];
        for (int i = 0; i < 100; i++)
        {
            looks.Add(await LookOnce(summary));
        }

        Assert.Null(summary.Look);

        // The last tick may still be returning from its turn when its answer is read.
        await Until(() =>
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            return looks.All(look => !look.IsAlive);
        }, "every look to be collected");
        Assert.Equal(100, LookRoomBase.Inspections.GetValueOrDefault(room.Id));

        await gateway.Command(room, "alice", "a1", "close");
    }

    // Not inlined, so that nothing of the look stays on the caller's stack.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task<WeakReference> LookOnce(RoomSummary summary)
    {
        RoomLook look = RoomLook.For(summary);
        RoomDetails? details = await look.Answer.WaitAsync(s_wait);
        Assert.Equal(LookOutcome.Ok, details?.Outcome);
        return new WeakReference(look);
    }

    [Fact]
    public async Task State_that_cannot_be_serialized_shows_why()
    {
        FakeGateway gateway = NewGateway();
        RoomAddress room = Rooms.New("look");
        LookRoomBase.Modes[room.Id] = LookMode.Unserializable;
        await gateway.Join(room, "alice", "a1");

        RoomDetails details = await Look(room);

        Assert.Equal(LookOutcome.StateFailed, details.Outcome);
        Assert.Null(details.State);
        Assert.Contains(nameof(JsonException), details.StateError, StringComparison.Ordinal);
        Assert.Single(details.Members);
        Assert.Equal(ReplyStatus.Ok, (await gateway.Command(room, "alice", "a1", "close")).Status);
    }

    [Fact]
    public async Task GetInspectedState_that_throws_does_not_harm_the_room()
    {
        FakeGateway gateway = NewGateway();
        RoomAddress room = Rooms.New("look");
        LookRoomBase.Modes[room.Id] = LookMode.Throwing;
        await gateway.Join(room, "alice", "a1");

        RoomDetails details = await Look(room);

        Assert.Equal(LookOutcome.StateFailed, details.Outcome);
        Assert.Null(details.State);
        Assert.NotNull(details.StateError);
        Assert.StartsWith($"{typeof(InvalidOperationException).FullName}: Cannot show this room: eee", details.StateError, StringComparison.Ordinal);
        Assert.Equal(500, details.StateError.Length);

        // The room goes on, and counts no problem.
        RoomSummary summary = SummaryOf(room);
        Assert.Equal(0, summary.Problems);
        Assert.Equal(ReplyStatus.Ok, (await gateway.Command(room, "alice", "a1", "add", new AddRequest(2))).Status);
        Assert.Equal(LookOutcome.StateFailed, (await Look(room)).Outcome);
        Assert.Equal(0, summary.Problems);
        Assert.Equal(ReplyStatus.Ok, (await gateway.Command(room, "alice", "a1", "close")).Status);
    }

    [Fact]
    public async Task A_room_can_hide_its_state()
    {
        FakeGateway gateway = NewGateway();
        RoomAddress room = Rooms.New("look");
        LookRoomBase.Modes[room.Id] = LookMode.Hidden;
        await gateway.Join(room, "alice", "a1");

        RoomDetails details = await Look(room);

        Assert.Equal(LookOutcome.StateHidden, details.Outcome);
        Assert.Equal((null, 0, null), (details.State, details.StateBytes, details.StateError));
        Assert.Single(details.Members);
        await gateway.Command(room, "alice", "a1", "close");
    }

    [Fact]
    public async Task State_over_256_KB_is_not_sent_and_not_serialized_again_for_a_minute()
    {
        FakeGateway gateway = NewGateway();
        RoomAddress room = Rooms.New("look");
        await gateway.Join(room, "alice", "a1");
        Assert.Equal(ReplyStatus.Ok, (await gateway.Command(room, "alice", "a1", "remember", new SayRequest(room.Id, Pad: 300_000))).Status);
        int Serialized() => CountingSerializer.Instance.States.GetValueOrDefault(room.Id);

        RoomDetails details = await Look(room);
        Assert.Equal(LookOutcome.StateTooLarge, details.Outcome);
        Assert.Null(details.State);
        Assert.InRange(details.StateBytes, 300_000, 310_000);
        Assert.Single(details.Members);
        Assert.Equal(1, Serialized());

        // Within the minute the size alone is answered.
        try
        {
            LookClock.Instance.Advance(TimeSpan.FromSeconds(58));
            RoomDetails held = await Look(room);
            Assert.Equal((LookOutcome.StateTooLarge, details.StateBytes), (held.Outcome, held.StateBytes));
            Assert.Equal(1, Serialized());

            LookClock.Instance.Advance(TimeSpan.FromSeconds(3));
            Assert.Equal(LookOutcome.StateTooLarge, (await Look(room)).Outcome);
            Assert.Equal(2, Serialized());
        }
        finally
        {
            await gateway.Command(room, "alice", "a1", "close");
        }
    }

    [Fact]
    public async Task At_most_500_members_are_listed_with_the_number_of_all()
    {
        FakeGateway gateway = NewGateway();
        RoomAddress room = Rooms.New("look");
        await gateway.Join(room, "p000", "c000");
        for (int i = 1; i < 502; i++)
        {
            Assert.Equal(ReplyStatus.Ok, (await gateway.Join(room, $"p{i:D3}", $"c{i:D3}", create: false)).Status);
        }

        RoomDetails details = await Look(room);

        Assert.Equal(LookOutcome.Ok, details.Outcome);
        Assert.Equal(500, details.Members.Count);
        Assert.Equal(502, details.MemberCount);
        Assert.Equal(Enumerable.Range(0, 500).Select(i => $"p{i:D3}"), details.Members.Select(m => m.Player));
        Assert.True(details.Truncated);
        await gateway.Command(room, "p000", "c000", "close");
    }

    [Fact]
    public async Task A_room_with_many_long_deadline_names_gives_a_bounded_answer()
    {
        const int Count = 10_000;
        const int NameLength = 4_000;
        FakeGateway gateway = NewGateway();
        RoomAddress room = Rooms.New("look");
        LookRoomBase.Modes[room.Id] = LookMode.Hidden;
        await gateway.Join(room, "alice", "a1");
        try
        {
            Assert.Equal(ReplyStatus.Ok, (await gateway.Command(room, "alice", "a1", "deadlines", new ManyDeadlines(Count, NameLength)).WaitAsync(s_wait)).Status);

            RoomDetails details = await Look(room);

            Assert.Equal(LookOutcome.StateHidden, details.Outcome);
            Assert.Equal(Count, details.DeadlineCount);
            Assert.True(details.Truncated);
            Assert.Equal(RoomLook.MaxDeadlines, details.Deadlines.Count);

            // The 100 due first, in their order, each name cut to 256 characters; the first not between the halves of a pair.
            Assert.Equal(
                Enumerable.Range(Count - RoomLook.MaxDeadlines, RoomLook.MaxDeadlines).Reverse().Select(i => DeadlineName(i, Count, NameLength)[..256]).Skip(1),
                details.Deadlines.Skip(1).Select(d => d.Name));
            Assert.Equal(DeadlineName(Count - 1, Count, NameLength)[..255], details.Deadlines[0].Name);
            Assert.Equal(details.Deadlines.OrderBy(d => d.DueAt).Select(d => d.Name), details.Deadlines.Select(d => d.Name));

            int bytes = SerializedSize(details);
            Assert.True(bytes < 700 * 1024, $"The answer has {bytes} bytes.");
            output.WriteLine($"Many deadlines: the answer has {bytes} bytes.");
        }
        finally
        {
            await gateway.Command(room, "alice", "a1", "close");
        }
    }

    [Fact]
    public async Task Long_roles_do_not_push_the_answer_over_its_bound()
    {
        FakeGateway gateway = NewGateway();
        RoomAddress room = Rooms.New("look");
        await gateway.Join(room, "owner", "c-owner");
        try
        {
            // 4,000 characters of three bytes each.
            string role = new('€', 4_000);
            for (int i = 0; i < 500; i++)
            {
                Assert.Equal(ReplyStatus.Ok, (await gateway.Join(room, $"p{i:D3}", $"c{i:D3}", create: false, data: new JoinOptions(Role: role))).Status);
            }

            // Nearly 256 KB of state, and the 10 problems a silo keeps of a room, each as large as a problem gets.
            Assert.Equal(ReplyStatus.Ok, (await gateway.Command(room, "owner", "c-owner", "remember", new SayRequest(room.Id, Pad: 255_000))).Status);
            ProblemLog log = fixture.Silo.GetRequiredService<ProblemLog>();
            for (int i = 0; i < ProblemLog.PerRoom; i++)
            {
                log.Add(RoomProblem.Create(DateTimeOffset.UtcNow, ProblemKind.Command, room.Type, room.Id, null, "move", "owner", new LargeException()));
            }

            RoomDetails details = await Look(room);

            Assert.Equal(LookOutcome.Ok, details.Outcome);
            Assert.InRange(details.StateBytes, 255_000, RoomLook.MaxStateBytes);
            Assert.Equal(ProblemLog.PerRoom, details.Problems.Count);
            Assert.Equal(501, details.MemberCount);
            Assert.True(details.Truncated);
            Assert.InRange(details.Members.Count, 2, 499);
            Assert.All(details.Members.Skip(1), m => Assert.Equal(role[..256], m.Role));
            int listed = details.Members.Sum(m => Encoding.UTF8.GetByteCount(m.Player) + Encoding.UTF8.GetByteCount(m.Role ?? ""));
            Assert.True(listed <= RoomLook.MaxListBytes, $"The lists have {listed} bytes.");

            int bytes = SerializedSize(details);
            Assert.True(bytes < 700 * 1024, $"The answer has {bytes} bytes.");
            output.WriteLine($"Long roles: the answer has {bytes} bytes.");
        }
        finally
        {
            await gateway.Command(room, "owner", "c-owner", "close");
        }
    }

    [Fact]
    public async Task A_small_room_is_not_marked_as_truncated()
    {
        FakeGateway gateway = NewGateway();
        RoomAddress room = Rooms.New("look");
        await gateway.Join(room, "alice", "a1");
        await gateway.Join(room, "bob", "b1", create: false, data: new JoinOptions(Role: new string('r', 256)));
        Assert.Equal(ReplyStatus.Ok, (await gateway.Command(room, "alice", "a1", "deadlines", new ManyDeadlines(RoomLook.MaxDeadlines, 256))).Status);

        RoomDetails details = await Look(room);

        Assert.Equal(LookOutcome.Ok, details.Outcome);
        Assert.Equal((2, 2), (details.Members.Count, details.MemberCount));
        Assert.Equal((RoomLook.MaxDeadlines, RoomLook.MaxDeadlines), (details.Deadlines.Count, details.DeadlineCount));
        Assert.False(details.Truncated);
        await gateway.Command(room, "alice", "a1", "close");
    }

    private int SerializedSize(RoomDetails details) => fixture.Silo.GetRequiredService<Serializer>().SerializeToArray(details).Length;

    /// <summary>An exception whose message and stack trace are as long as a problem keeps, in characters of three bytes.</summary>
    private sealed class LargeException() : Exception(new string('€', RoomProblem.MaxMessage))
    {
        public override string StackTrace => new('€', RoomProblem.MaxCharacters);
    }
}
