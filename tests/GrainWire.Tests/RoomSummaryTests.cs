using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using GrainWire.Internal;
using GrainWire.Protocol;
using GrainWire.Tests.Support;
using Microsoft.Extensions.DependencyInjection;
using static GrainWire.Tests.Support.Polling;

namespace GrainWire.Tests;

/// <summary>A counter room whose snapshot waits while a test holds a gate for its id, once.</summary>
[RoomType("snapshot-hold")]
public sealed class SnapshotHoldRoom : CounterRoomBase
{
    /// <summary>Room ids whose next snapshot waits: it completes Entered and waits for Release.</summary>
    internal static readonly ConcurrentDictionary<string, Gate> Gates = new();

    protected override object? GetSnapshot(PlayerId viewer)
    {
        if (Gates.TryRemove(RoomId, out Gate? gate))
        {
            // GetSnapshot is synchronous, so it holds the room's turn by blocking; bounded, so a broken test ends.
            gate.Entered.TrySetResult();
            gate.Release.Wait(TimeSpan.FromSeconds(30));
        }

        return base.GetSnapshot(viewer);
    }

    /// <summary>What a test holds a snapshot with.</summary>
    internal sealed class Gate
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ManualResetEventSlim Release { get; } = new();
    }
}

/// <summary>
/// What a room's summary says of it: its counts, its last activity, what has its turn, and its problems, which the
/// silo keeps in its log. The tests of the class share a silo and run one at a time, and each ends the rooms it made,
/// so that the silo's totals move only for what a test does.
/// </summary>
public sealed class RoomSummaryTests(SingleSiloFixture fixture) : IClassFixture<SingleSiloFixture>
{
    private static readonly TimeSpan s_wait = TimeSpan.FromSeconds(15);

    private RoomTable Table => fixture.Node.App.Services.GetRequiredService<RoomTable>();

    private ProblemLog Problems => fixture.Node.App.Services.GetRequiredService<ProblemLog>();

    private FakeGateway NewGateway() => new(fixture.Node.Grains);

    private RoomSummary SummaryOf(RoomAddress room)
    {
        Assert.True(Table.TryGet(room.ToGrainId(), out RoomSummary? summary), $"Room {room.Id} is not in the table.");

        // Safe: TryGet returned true.
        return summary!;
    }

    [Fact]
    public async Task Every_command_that_reached_the_room_counts_and_a_repeated_one_does_not()
    {
        FakeGateway gateway = NewGateway();
        RoomAddress room = Rooms.New("tiny");
        await gateway.Join(room, "alice", "a1");
        await gateway.Join(room, "bob", "b1", create: false);
        RoomSummary summary = SummaryOf(room);
        Assert.Equal((0, 0, 0), (summary.Commands, summary.Rejections, summary.Problems));
        (long commands, long rejections, long problems) = (Table.Commands, Table.Rejections, Table.Problems);

        Assert.Equal(ReplyStatus.Ok, (await gateway.Command(room, "alice", "a1", "add", new AddRequest(1), commandId: "once")).Status);
        Assert.Equal("custom-code", (await gateway.Command(room, "alice", "a1", "add-then-reject", new AddRequest(1))).Code);
        Assert.Equal(Wire.Codes.HandlerError, (await gateway.Command(room, "alice", "a1", "add-then-throw", new AddRequest(1))).Code);
        Assert.Equal(Wire.Codes.Forbidden, (await gateway.Command(room, "bob", "b1", "kick", new TargetRequest("alice"))).Code);
        Assert.Equal(Wire.Codes.UnknownCommand, (await gateway.Command(room, "alice", "a1", "no-such-command")).Code);
        Assert.Equal(Wire.Codes.NotMember, (await gateway.Command(room, "carol", "c1", "add", new AddRequest(1))).Code);
        Assert.Equal(Wire.Codes.StaleRoom, (await gateway.Command(room, "alice", "a1", "add", new AddRequest(1), incarnation: "another")).Code);
        Assert.Equal(ReplyStatus.Ok, (await gateway.Command(room, "alice", "a1", "add", new AddRequest(1), commandId: "once")).Status);

        // The handler that threw is a problem and no rejection: something is wrong on the server.
        Assert.Equal((7, 5, 1), (summary.Commands, summary.Rejections, summary.Problems));
        Assert.Equal((commands + 7, rejections + 5, problems + 1), (Table.Commands, Table.Rejections, Table.Problems));

        // The silo's totals do not go down when the room ends.
        Assert.Equal(ReplyStatus.Ok, (await gateway.Command(room, "alice", "a1", "close")).Status);
        await Until(() => !Table.TryGet(room.ToGrainId(), out _), "the closed room to leave the table");
        Assert.Equal((commands + 8, rejections + 5, problems + 1), (Table.Commands, Table.Rejections, Table.Problems));
    }

    [Fact]
    public async Task Each_command_that_ran_is_counted_by_its_name_with_how_it_ended_and_how_long_it_took()
    {
        FakeGateway gateway = NewGateway();
        RoomAddress room = Rooms.New("tiny");
        await gateway.Join(room, "alice", "a1");
        CommandCount add = CountOf("add");
        CommandCount rejects = CountOf("add-then-reject");
        CommandCount throws = CountOf("add-then-throw");
        CommandCount other = CountOf(RoomMetrics.Other);

        Assert.Equal(ReplyStatus.Ok, (await gateway.Command(room, "alice", "a1", "add", new AddRequest(1), commandId: "once")).Status);
        Assert.Equal(ReplyStatus.Ok, (await gateway.Command(room, "alice", "a1", "add", new AddRequest(1), commandId: "once")).Status);
        Assert.Equal("custom-code", (await gateway.Command(room, "alice", "a1", "add-then-reject", new AddRequest(1))).Code);
        Assert.Equal(Wire.Codes.HandlerError, (await gateway.Command(room, "alice", "a1", "add-then-throw", new AddRequest(1))).Code);

        // Refused before they ran: a name the room does not know, and a sender who is not a member.
        Assert.Equal(Wire.Codes.UnknownCommand, (await gateway.Command(room, "alice", "a1", "no-such-command")).Code);
        Assert.Equal(Wire.Codes.NotMember, (await gateway.Command(room, "carol", "c1", "add", new AddRequest(1))).Code);

        Assert.Equal((1, 0, 0), Since(add));
        Assert.Equal((1, 1, 0), Since(rejects));
        Assert.Equal((1, 0, 1), Since(throws));
        Assert.Equal((0, 0, 0), Since(other));
        Assert.True(CountOf("add").Milliseconds > add.Milliseconds, "The command took no time.");
        Assert.DoesNotContain(Table.ByCommand, count => count.Name == "no-such-command");

        Assert.Equal(ReplyStatus.Ok, (await gateway.Command(room, "alice", "a1", "close")).Status);

        (long, long, long) Since(CommandCount before)
        {
            CommandCount now = CountOf(before.Name);
            return (now.Count - before.Count, now.Rejections - before.Rejections, now.Failures - before.Failures);
        }

        CommandCount CountOf(string name) =>
            Table.ByCommand.SingleOrDefault(count => count.Type == "tiny" && count.Name == name) ?? new CommandCount("tiny", name, 0, 0, 0, 0);
    }

    [Fact]
    public async Task A_command_the_room_cannot_look_up_now_counts_and_one_answered_from_the_record_does_not()
    {
        FakeGateway gateway = NewGateway();
        RoomAddress room = Rooms.New("pcounter");
        await gateway.Join(room, "alice", "a1");

        // The 129th remembered command seals a block of ids, c0 among them. A new activation must read the block to
        // look c0 up.
        for (int i = 0; i <= CommandDedupLog.BlockCommands; i++)
        {
            Assert.Equal(ReplyStatus.Ok, (await gateway.Command(room, "alice", "a1", "touch", commandId: $"c{i}")).Status);
        }

        await gateway.Command(room, "alice", "a1", "deactivate");
        await Until(() => !Table.TryGet(room.ToGrainId(), out _), "the room to deactivate");
        (long commands, long rejections) = (Table.Commands, Table.Rejections);

        SharedTestStorage.FailDedupBlockReads[room.Id] = true;
        long failedBy;
        try
        {
            Assert.Equal(Wire.Codes.Unavailable, (await gateway.Command(room, "alice", "a1", "touch", commandId: "c0")).Code);

            // Read after the answer: the room noted its failed read before this, on the same clock.
            failedBy = DateTimeOffset.UtcNow.UtcTicks;
        }
        finally
        {
            SharedTestStorage.FailDedupBlockReads.TryRemove(room.Id, out _);
        }

        // It reached the room, and failed on the server: a command, and no rejection.
        RoomSummary summary = SummaryOf(room);
        Assert.Equal((1, 0), (summary.Commands, summary.Rejections));
        Assert.False(summary.TryGetTurn(out _, out _, out _));

        // After a failed read the room reads again only once its delay has passed on its clock, which is this one; then
        // it answers from the record, does nothing, and counts nothing.
        await Until(() => DateTimeOffset.UtcNow.UtcTicks >= failedBy + CommandDedupLog.FirstReadDelay.Ticks, "the room's delay before it reads again to pass");
        Assert.Equal(ReplyStatus.Ok, (await gateway.Command(room, "alice", "a1", "touch", commandId: "c0")).Status);
        Assert.Equal((1, 0), (summary.Commands, summary.Rejections));
        Assert.Equal((commands + 1, rejections), (Table.Commands, Table.Rejections));
        Assert.False(summary.TryGetTurn(out _, out _, out _));

        Assert.Equal(ReplyStatus.Ok, (await gateway.Command(room, "alice", "a1", "close")).Status);
    }

    [Fact]
    public async Task A_command_refused_for_who_sent_it_counts_as_a_rejection()
    {
        FakeGateway gateway = NewGateway();
        RoomAddress room = Rooms.New("counter");
        await gateway.Join(room, "alice", "a1");
        RoomSummary summary = SummaryOf(room);
        (long commands, long rejections) = (Table.Commands, Table.Rejections);

        // A member's command to a handler for the server, and the server's to a handler for members.
        Assert.Equal(Wire.Codes.Forbidden, (await gateway.Command(room, "alice", "a1", "server-add", new AddRequest(1))).Code);
        RoomCommandResult fromServer = await new RoomCommands(fixture.Node.Grains, new JsonRoomSerializer()).SendAsync(room, "add", new AddRequest(1));
        Assert.Equal(Wire.Codes.Forbidden, fromServer.Code);

        Assert.Equal((2, 2), (summary.Commands, summary.Rejections));
        Assert.Equal((commands + 2, rejections + 2), (Table.Commands, Table.Rejections));
        Assert.Equal(ReplyStatus.Ok, (await gateway.Command(room, "alice", "a1", "close")).Status);
    }

    [Fact]
    public async Task A_created_room_shows_as_committed_while_its_creators_snapshot_is_built()
    {
        FakeGateway gateway = NewGateway();
        RoomAddress room = Rooms.New("snapshot-hold");
        SnapshotHoldRoom.Gate gate = new();
        SnapshotHoldRoom.Gates[room.Id] = gate;
        Task<RoomReply> joining = gateway.Join(room, "alice", "a1");
        try
        {
            await gate.Entered.Task.WaitAsync(s_wait);

            // The creation has committed: the row says so while the snapshot is built, in the same turn.
            RoomSummary summary = SummaryOf(room);
            Assert.False(summary.Creating);
            Assert.NotNull(summary.Incarnation);
            Assert.NotEqual(0, summary.CreatedAt);
            Assert.Equal((1, 1), (summary.Members, summary.Online));
            Assert.True(summary.TryGetTurn(out TurnKind kind, out _, out _));
            Assert.Equal(TurnKind.Create, kind);
        }
        finally
        {
            gate.Release.Set();
            SnapshotHoldRoom.Gates.TryRemove(room.Id, out _);
        }

        RoomReply created = await joining.WaitAsync(s_wait);
        Assert.Equal(Wire.Codes.Created, created.Code);
        Assert.Equal(created.Incarnation, SummaryOf(room).Incarnation);
        Assert.Equal(ReplyStatus.Ok, (await gateway.Command(room, "alice", "a1", "close")).Status);
    }

    [Fact]
    public void The_turn_lets_go_of_its_name_when_it_ends()
    {
        RoomSummary summary = new(new FakeGrainContext(new RoomAddress("counter", "r1").ToGrainId()), "counter", stored: false, activeSince: 1);
        WeakReference name = EnterTurnWithNewName(summary);

        summary.LeaveTurn();
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        Assert.False(name.IsAlive);
        Assert.False(summary.TryGetTurn(out _, out _, out _));
    }

    // Not inlined, so that no local of the test keeps the name, not even the one a discarded out value is read into.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference EnterTurnWithNewName(RoomSummary summary)
    {
        string name = string.Concat("deadline-", new string('d', 100_000));
        summary.EnterTurn(TurnKind.Deadline, name);
        Assert.True(summary.TryGetTurn(out _, out string? noted, out _));
        Assert.Same(name, noted);
        return new WeakReference(name);
    }

    [Fact]
    public async Task A_lease_renewal_is_not_activity()
    {
        FakeGateway gateway = NewGateway();
        RoomAddress room = Rooms.New("counter");
        await gateway.Join(room, "alice", "a1");
        RoomSummary summary = SummaryOf(room);
        long joined = summary.LastActivity;
        Assert.NotEqual(0, joined);
        Assert.True(summary.ActiveSince > 0 && summary.ActiveSince <= joined);
        Assert.InRange(summary.CreatedAt, summary.ActiveSince, DateTimeOffset.UtcNow.UtcTicks);
        Assert.NotNull(summary.Incarnation);

        // The clock moves on, so that anything that counted as activity now would show.
        await Until(() => DateTimeOffset.UtcNow.UtcTicks > joined, "the clock to move on");
        RenewReply renewed = await gateway.Renew(room, ("a1", "alice"));
        Assert.True(renewed.RoomExists);
        Assert.Equal(joined, summary.LastActivity);

        Assert.Equal(ReplyStatus.Ok, (await gateway.Command(room, "alice", "a1", "add", new AddRequest(1))).Status);
        Assert.True(summary.LastActivity > joined);

        Assert.Equal(ReplyStatus.Ok, (await gateway.Command(room, "alice", "a1", "close")).Status);
    }

    [Theory]
    [InlineData("command", "counter", "add-then-throw", "alice")]
    [InlineData("hook", "hooky", "OnJoin", "bob")]
    [InlineData("execute", "hooky", "ExecuteAsync", null)]
    [InlineData("snapshot", "bad-snapshot", "GetSnapshot", "alice")]
    [InlineData("save", "pmetrics", "WriteStateAsync", null)]
    [InlineData("reload", "pmetrics", "ReadStateAsync", null)]
    public async Task Each_kind_of_problem_is_kept_with_its_name_and_player(string kind, string type, string name, string? player)
    {
        FakeGateway gateway = NewGateway();
        RoomAddress room = Rooms.New(type);
        long problems = Table.Problems;
        RoomSummary summary;
        if (kind == "snapshot")
        {
            // The room is created, and then its creator cannot be shown it.
            await Assert.ThrowsAnyAsync<Exception>(() => gateway.Join(room, "alice", "a1"));
            summary = SummaryOf(room);
        }
        else
        {
            await gateway.Join(room, "alice", "a1");
            summary = SummaryOf(room);
            Assert.Equal(0, summary.LatestProblemAt);
            switch (kind)
            {
                case "command":
                    Assert.Equal(Wire.Codes.HandlerError, (await gateway.Command(room, "alice", "a1", "add-then-throw", new AddRequest(1))).Code);
                    break;
                case "hook":
                    HookyRoom.Failing[room.Id] = "OnJoin";
                    Assert.Equal(Wire.Codes.HandlerError, (await gateway.Join(room, "bob", "b1", create: false)).Code);
                    break;
                case "execute":
                    HookyRoom.Failing[room.Id] = "ExecuteAsync";
                    Assert.Equal(ReplyStatus.Ok, (await gateway.Command(room, "alice", "a1", "execute")).Status);
                    await Until(() => summary.Problems == 1, "the work run through ExecuteAsync to fail");
                    break;
                default:
                    SharedTestStorage.FailWrites[room.Id] = true;
                    if (kind == "reload")
                    {
                        SharedTestStorage.FailRecordReads[room.Id] = true;
                    }

                    try
                    {
                        Assert.Equal(Wire.Codes.NotCommitted, (await gateway.Command(room, "alice", "a1", "add", new AddRequest(1))).Code);
                    }
                    finally
                    {
                        SharedTestStorage.FailWrites.TryRemove(room.Id, out _);
                        SharedTestStorage.FailRecordReads.TryRemove(room.Id, out _);
                    }

                    break;
            }
        }

        // A save that fails and cannot be read back is two problems: the save, then the reload.
        int expected = kind == "reload" ? 2 : 1;
        IReadOnlyList<RoomProblem> kept = Problems.OfRoom(type, room.Id);
        Assert.Equal(expected, kept.Count);
        RoomProblem problem = kept[0];
        Assert.Equal(kind, problem.Kind.ToString().ToLowerInvariant());
        Assert.Equal(name, problem.Name);
        Assert.Equal(player, problem.Player);
        Assert.Equal(type, problem.RoomType);
        Assert.Equal(room.Id, problem.RoomId);
        Assert.Equal(summary.Incarnation, problem.Incarnation);
        Assert.False(string.IsNullOrEmpty(problem.ExceptionType));
        Assert.False(string.IsNullOrEmpty(problem.Message));
        Assert.True(problem.At > DateTimeOffset.UtcNow.AddMinutes(-1) && problem.At <= DateTimeOffset.UtcNow);

        Assert.Equal(expected, summary.Problems);
        Assert.Equal(problem.Kind, summary.LatestProblemKind);
        Assert.Equal(name, summary.LatestProblemName);
        Assert.Equal(problem.At.UtcTicks, summary.LatestProblemAt);
        Assert.Equal(problems + expected, Table.Problems);

        if (kind != "reload")
        {
            Assert.Equal(ReplyStatus.Ok, (await gateway.Command(room, "alice", "a1", "close")).Status);
        }
    }

    [Theory]
    [InlineData("command")]
    [InlineData("OnCreate")]
    [InlineData("OnJoin")]
    [InlineData("OnRejoin")]
    [InlineData("OnPresenceChanged")]
    [InlineData("OnPlayerLeft")]
    [InlineData("OnDeadline")]
    [InlineData("ExecuteAsync")]
    [InlineData("GetSnapshot")]
    public async Task A_rejection_is_not_a_problem_wherever_it_is_thrown(string where)
    {
        FakeGateway gateway = NewGateway();
        RoomAddress room = Rooms.New("hooky");
        long problems = Table.Problems;
        switch (where)
        {
            case "OnCreate":
                HookyRoom.Rejecting[room.Id] = where;
                Assert.Equal(ReplyStatus.Rejected, (await gateway.Join(room, "alice", "a1")).Status);
                break;
            case "GetSnapshot":
                HookyRoom.Rejecting[room.Id] = where;
                await Assert.ThrowsAnyAsync<Exception>(() => gateway.Join(room, "alice", "a1"));
                break;
            default:
                await gateway.Join(room, "alice", "a1");
                await gateway.Join(room, "bob", "b1", create: false);
                if (where != "command")
                {
                    HookyRoom.Rejecting[room.Id] = where;
                }

                switch (where)
                {
                    case "command":
                        Assert.Equal(ReplyStatus.Rejected, (await gateway.Command(room, "alice", "a1", "add-then-reject", new AddRequest(1))).Status);
                        break;
                    case "OnJoin":
                        Assert.Equal(ReplyStatus.Rejected, (await gateway.Join(room, "carol", "c1", create: false)).Status);
                        break;
                    case "OnRejoin":
                        Assert.Equal(ReplyStatus.Rejected, (await gateway.Join(room, "bob", "b2", create: false)).Status);
                        break;
                    case "OnPresenceChanged":
                    case "OnPlayerLeft":
                        await gateway.Detach(room, "b1");
                        break;
                    case "OnDeadline":
                        await gateway.Command(room, "alice", "a1", "schedule", new DelayRequest(20));
                        break;
                    default:
                        await gateway.Command(room, "alice", "a1", "execute");
                        break;
                }

                await Until(() => !HookyRoom.Rejecting.ContainsKey(room.Id), $"{where} to reject");
                break;
        }

        // The room handles one call at a time, so once this one has an answer the turn that rejected is over.
        if (where != "OnCreate")
        {
            Assert.Equal(ReplyStatus.Ok, (await gateway.Command(room, "alice", "a1", "add", new AddRequest(1))).Status);
            Assert.Equal(0, SummaryOf(room).Problems);
            Assert.Equal(0, SummaryOf(room).LatestProblemAt);
            Assert.Equal(ReplyStatus.Ok, (await gateway.Command(room, "alice", "a1", "close")).Status);
        }

        Assert.Empty(Problems.OfRoom("hooky", room.Id));
        Assert.Equal(problems, Table.Problems);
    }

    [Fact]
    public async Task An_unreadable_payload_is_not_a_problem()
    {
        FakeGateway gateway = NewGateway();
        RoomAddress room = Rooms.New("payload");
        long problems = Table.Problems;

        Assert.Equal(Wire.Codes.BadPayload, (await gateway.Join(room, "alice", "a1", options: "nonsense")).Code);
        await gateway.Join(room, "alice", "a1");
        Assert.Equal(Wire.Codes.BadPayload, (await gateway.Join(room, "bob", "b1", create: false, data: "nonsense")).Code);
        Assert.Equal(Wire.Codes.BadPayload, (await gateway.Join(room, "alice", "a2", create: false, data: "nonsense")).Code);
        Assert.Equal(Wire.Codes.BadPayload, (await gateway.Command(room, "alice", "a1", "anything", "nonsense")).Code);
        Assert.Equal(Wire.Codes.BadPayload, (await gateway.Command(room, "alice", "a1", "declared-hostile", "nonsense")).Code);

        Assert.Equal(0, SummaryOf(room).Problems);
        Assert.Empty(Problems.OfRoom("payload", room.Id));
        Assert.Equal(problems, Table.Problems);
        await gateway.Command(room, "alice", "a1", "deactivate");
    }

    [Fact]
    public async Task A_problem_stays_after_its_room_closed()
    {
        FakeGateway gateway = NewGateway();
        RoomAddress room = Rooms.New("counter");
        await gateway.Join(room, "alice", "a1");
        Assert.Equal(Wire.Codes.HandlerError, (await gateway.Command(room, "alice", "a1", "add-then-throw", new AddRequest(1))).Code);

        Assert.Equal(ReplyStatus.Ok, (await gateway.Command(room, "alice", "a1", "close")).Status);
        await Until(() => !Table.TryGet(room.ToGrainId(), out _), "the closed room to leave the table");

        RoomProblem problem = Assert.Single(Problems.OfRoom("counter", room.Id));
        Assert.Equal(ProblemKind.Command, problem.Kind);
        Assert.Contains(problem, Problems.Latest("counter", ProblemLog.Capacity));
    }

    [Theory]
    [InlineData("hold")]
    [InlineData("OnCreate")]
    [InlineData("OnDeadline")]
    [InlineData("ExecuteAsync")]
    [InlineData("history")]
    [InlineData("dedup")]
    public async Task What_has_the_turn_is_named_while_it_has_it(string what)
    {
        FakeGateway gateway = NewGateway();
        RoomAddress room = Rooms.New(what is "history" or "dedup" ? "pcounter" : "counter");
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource handler = new(TaskCreationOptions.RunContinuationsAsynchronously);
        (TurnKind Kind, string? Name) expected = what switch
        {
            "hold" or "dedup" => (TurnKind.Command, "hold"),
            "OnCreate" => (TurnKind.Create, null),
            "OnDeadline" => (TurnKind.Deadline, "bump"),
            "ExecuteAsync" => (TurnKind.Execute, null),
            _ => (TurnKind.History, null),
        };

        Task running;
        try
        {
            if (what == "OnCreate")
            {
                CounterRoomBase.HeldCreations[room.Id] = release;
                running = gateway.Join(room, "alice", "a1", options: new CreateOptions(Hold: true));
                await Until(() => Table.TryGet(room.ToGrainId(), out _), "the room that is being created to be listed");
            }
            else
            {
                Assert.Equal(ReplyStatus.Ok, (await gateway.Join(room, "alice", "a1")).Status);
                switch (what)
                {
                    case "hold":
                        CounterRoomBase.Held[room.Id] = release;
                        running = gateway.Command(room, "alice", "a1", "hold");
                        break;
                    case "dedup":
                        // The 129th remembered command seals a block of ids. A new activation has none of them in
                        // memory, and reads the block from storage to look up the next command that has an id.
                        for (int i = 0; i <= CommandDedupLog.BlockCommands; i++)
                        {
                            Assert.Equal(ReplyStatus.Ok, (await gateway.Command(room, "alice", "a1", "touch", commandId: $"c{i}")).Status);
                        }

                        await gateway.Command(room, "alice", "a1", "deactivate");
                        await Until(() => !Table.TryGet(room.ToGrainId(), out _), "the room to deactivate");
                        SharedTestStorage.HoldDedupBlockReads[room.Id] = release;
                        CounterRoomBase.Held[room.Id] = handler;
                        running = gateway.Command(room, "alice", "a1", "hold", commandId: "new");
                        break;
                    case "OnDeadline":
                        CounterRoomBase.HeldDeadlines[room.Id] = release;
                        Assert.Equal(ReplyStatus.Ok, (await gateway.Command(room, "alice", "a1", "schedule", new DelayRequest(20))).Status);
                        running = Task.CompletedTask;
                        break;
                    case "ExecuteAsync":
                        CounterRoomBase.Held[room.Id] = release;
                        Assert.Equal(ReplyStatus.Ok, (await gateway.Command(room, "alice", "a1", "execute-hold")).Status);
                        running = Task.CompletedTask;
                        break;
                    default:
                        // Two events fill the open block, so the third seals it. A new activation has none of it in
                        // memory, and reads the block from storage for a page that reaches back to it.
                        for (int i = 1; i <= 3; i++)
                        {
                            await gateway.Command(room, "alice", "a1", "say", new SayRequest(i.ToString(System.Globalization.CultureInfo.InvariantCulture), 6000));
                        }

                        await gateway.Command(room, "alice", "a1", "deactivate");
                        await Until(() => !Table.TryGet(room.ToGrainId(), out _), "the room to deactivate");
                        SharedTestStorage.HoldBlockReads[room.Id] = release;
                        running = gateway.History(room, "alice", before: 3);
                        break;
                }
            }

            TurnKind kind = default;
            string? name = null;
            long startedAt = 0;
            await Until(() => Table.TryGet(room.ToGrainId(), out RoomSummary? listed) && listed is not null
                && listed.TryGetTurn(out kind, out name, out startedAt), $"{what} to have the room's turn");

            Assert.Equal(expected, (kind, name));
            Assert.InRange(startedAt, 1, Environment.TickCount64);
            await Until(() => Environment.TickCount64 > startedAt, "the clock to move on");

            release.SetResult();
            if (what == "dedup")
            {
                // The lookup and the handler are one call, so its turn keeps the start the lookup gave it. The clock
                // moved on before the lookup ended, so a start given again would be a later one.
                await Until(() => CounterRoomBase.Holding.ContainsKey(room.Id), "the handler to run after the lookup");
                Assert.True(SummaryOf(room).TryGetTurn(out TurnKind handlerKind, out string? handlerName, out long handlerStartedAt));
                Assert.Equal((TurnKind.Command, "hold", startedAt), (handlerKind, handlerName, handlerStartedAt));
                handler.SetResult();
            }

            await running.WaitAsync(s_wait);
            await Until(() => !SummaryOf(room).TryGetTurn(out _, out _, out _), "the turn to be over");
            Assert.False(SummaryOf(room).TryGetTurn(out _, out _, out _));
        }
        finally
        {
            release.TrySetResult();
            handler.TrySetResult();
            CounterRoomBase.HeldCreations.TryRemove(room.Id, out _);
            CounterRoomBase.Holding.TryRemove(room.Id, out _);
            SharedTestStorage.HoldDedupBlockReads.TryRemove(room.Id, out _);
            CounterRoomBase.Held.TryRemove(room.Id, out _);
            CounterRoomBase.HeldDeadlines.TryRemove(room.Id, out _);
            SharedTestStorage.HoldBlockReads.TryRemove(room.Id, out _);
        }

        Assert.Equal(ReplyStatus.Ok, (await gateway.Command(room, "alice", "a1", "close")).Status);
    }
}
