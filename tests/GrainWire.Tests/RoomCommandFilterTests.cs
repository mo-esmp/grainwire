using GrainWire.Internal;
using GrainWire.Protocol;
using GrainWire.Tests.Support;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using static GrainWire.Tests.Support.Polling;

namespace GrainWire.Tests;

/// <summary>
/// The step around every command: registered filters (<see cref="IRoomCommandFilter"/>) and a room's own
/// <c>AroundCommand</c>, through the room pipeline with a fake gateway. The filters of this cluster are registered for
/// the room types of these tests only (<see cref="FilterRooms"/>).
/// </summary>
[Collection(ClusterCollection.Name)]
public class RoomCommandFilterTests(ClusterFixture fixture)
{
    private FakeGateway NewGateway() => new(fixture.Cluster.Client);

    private IRoomCommands Commands() => new RoomCommands(fixture.Cluster.Client, new JsonRoomSerializer());

    // The bound of every wait of these tests for a gate or a reply. No outcome depends on it.
    private static readonly TimeSpan s_bound = TimeSpan.FromSeconds(15);

    /// <summary>A room with alice (owner, connection "a1") and bob (guest, connection "b1"), at 0.</summary>
    private async Task<(FakeGateway Gateway, RoomAddress Room, string Incarnation)> TwoPlayers(string type = "filtered")
    {
        FakeGateway gateway = NewGateway();
        RoomAddress room = Rooms.New(type);
        RoomReply created = await gateway.Join(room, "alice", "a1");
        Assert.Equal(ReplyStatus.Ok, created.Status);
        Assert.Equal(ReplyStatus.Ok, (await gateway.Join(room, "bob", "b1", create: false)).Status);

        // A successful create always carries the room's incarnation.
        return (gateway, room, created.Incarnation!);
    }

    /// <summary>The room's value, read by a command that adds nothing, with no step in its way.</summary>
    private static async Task<int> ValueOf(FakeGateway gateway, RoomAddress room)
    {
        FilterScript.Modes.TryRemove(room.Id, out _);
        FilterScript.HookModes.TryRemove(room.Id, out _);
        RoomReply reply = await gateway.Command(room, "alice", "a1", "add", new AddRequest(0));
        Assert.Equal(ReplyStatus.Ok, reply.Status);
        return FakeGateway.Read<int>(reply.Data);
    }

    [Fact]
    public void Only_a_room_that_overrides_AroundCommand_has_a_step_of_its_own_also_when_a_base_class_overrides_it()
    {
        Assert.False(RoomTypeInfo.For(typeof(CounterRoom)).OverridesAroundCommand);
        Assert.False(RoomTypeInfo.For(typeof(FilteredTrustingRoom)).OverridesAroundCommand);
        Assert.True(RoomTypeInfo.For(typeof(FilteredRoom)).OverridesAroundCommand);
        Assert.True(RoomTypeInfo.For(typeof(HookOnlyRoom)).OverridesAroundCommand);
    }

    [Fact]
    public async Task The_filters_run_in_the_order_added_then_the_rooms_own_step_then_the_handler_and_see_the_command()
    {
        (FakeGateway gateway, RoomAddress room, _) = await TwoPlayers();

        // Joining is no command: no step ran for the two joins.
        Assert.Empty(FilterScript.LogOf(room.Id));

        RoomReply reply = await gateway.Command(room, "alice", "a1", "add", new AddRequest(5), commandId: "c1");
        Assert.Equal(ReplyStatus.Ok, reply.Status);
        Assert.Equal(5, FakeGateway.Read<int>(reply.Data));
        Assert.Equal(
            [
                "A:before:add:alice:owner:c1:True:{\"amount\":5}",
                "B:before:add",
                "H:before:add:0",
                "H:after:5",
                "B:after:5",
                "A:after:5",
            ],
            FilterScript.LogOf(room.Id));
        Assert.Single(await gateway.WaitFor("b1", e => e.Any(x => x.Type == "changed")), x => x.Type == "changed");
    }

    [Fact]
    public async Task A_command_without_a_declared_handler_runs_through_the_filter_on_its_way_to_OnCommand()
    {
        (FakeGateway gateway, RoomAddress room, _) = await TwoPlayers("filtered-open");

        RoomReply echo = await gateway.Command(room, "bob", "b1", "echo");
        Assert.Equal(ReplyStatus.Ok, echo.Status);
        Assert.Equal("echo", FakeGateway.Read<string>(echo.Data));

        // A name the room's OnCommand does not know reaches the filter too, and ends as the room ends it.
        RoomReply unknown = await gateway.Command(room, "bob", "b1", "nope");
        Assert.Equal((ReplyStatus.Error, Wire.Codes.UnknownCommand), (unknown.Status, unknown.Code));
        Assert.Equal(
            ["A:before:echo:bob:guest::False:", "A:after:echo", "A:before:nope:bob:guest::False:", "A:failed:RoomUnknownCommandException"],
            FilterScript.LogOf(room.Id));
    }

    [Fact]
    public async Task A_room_with_no_filter_runs_none_and_a_room_with_only_its_own_step_runs_that()
    {
        (FakeGateway plainGateway, RoomAddress plain, _) = await TwoPlayers("counter");
        Assert.Equal(ReplyStatus.Ok, (await plainGateway.Command(plain, "alice", "a1", "add", new AddRequest(5))).Status);
        Assert.Empty(FilterScript.LogOf(plain.Id));

        (FakeGateway gateway, RoomAddress room, _) = await TwoPlayers("hook-only");
        RoomReply reply = await gateway.Command(room, "alice", "a1", "add", new AddRequest(5));
        Assert.Equal(5, FakeGateway.Read<int>(reply.Data));
        Assert.Equal(["H:before:add:0", "H:after:5"], FilterScript.LogOf(room.Id));
    }

    [Fact]
    public async Task A_filter_that_rejects_ends_the_command_before_its_handler_and_nothing_is_kept_or_sent()
    {
        (FakeGateway gateway, RoomAddress room, _) = await TwoPlayers();
        FilterScript.Modes[room.Id] = "reject";

        RoomReply reply = await gateway.Command(room, "alice", "a1", "add", new AddRequest(5), commandId: "r1");
        Assert.Equal((ReplyStatus.Rejected, "filter-code", "filtered out"), (reply.Status, reply.Code, reply.Reason));

        // Neither the filter after it, nor the room's own step, nor the handler ran.
        Assert.Equal(["A:before:add:alice:owner:r1:True:{\"amount\":5}"], FilterScript.LogOf(room.Id));

        // A rejection is not remembered: with the filter out of the way, the same command id runs.
        FilterScript.Modes.TryRemove(room.Id, out _);
        RoomReply retry = await gateway.Command(room, "alice", "a1", "add", new AddRequest(5), commandId: "r1");
        Assert.Equal(5, FakeGateway.Read<int>(retry.Data));
        Assert.Single(await gateway.WaitFor("b1", e => e.Any(x => x.Type == "changed")), x => x.Type == "changed");
    }

    [Fact]
    public async Task What_a_filter_sends_is_delivered_with_the_commands_own_events_when_the_command_commits()
    {
        (FakeGateway gateway, RoomAddress room, _) = await TwoPlayers();
        FilterScript.Modes[room.Id] = "send";

        Assert.Equal(ReplyStatus.Ok, (await gateway.Command(room, "alice", "a1", "add", new AddRequest(5))).Status);

        // The sender gets its private event; everyone gets the broadcast; all in the order they were sent.
        List<Delivered> alice = await gateway.WaitFor("a1", e => e.Any(x => x.Type == "changed"));
        Assert.Equal(["audited", "seen", "changed"], alice.Where(x => x.Type != Wire.Types.Presence).Select(x => x.Type));
        List<Delivered> bob = await gateway.WaitFor("b1", e => e.Any(x => x.Type == "changed"));
        Assert.Equal(["seen", "changed"], bob.Select(x => x.Type));

        // The filter asked for its broadcast to be kept, and it is.
        RoomReply history = await gateway.History(room, "bob");
        Assert.Equal("seen", Assert.Single(history.Page!.Events).Type);
    }

    [Fact]
    public async Task What_a_filter_sends_is_dropped_when_the_handler_rejects_or_throws()
    {
        (FakeGateway gateway, RoomAddress room, _) = await TwoPlayers();
        FilterScript.Modes[room.Id] = "send";

        RoomReply rejected = await gateway.Command(room, "alice", "a1", "add-then-reject", new AddRequest(5));
        Assert.Equal((ReplyStatus.Rejected, "custom-code"), (rejected.Status, rejected.Code));
        RoomReply failed = await gateway.Command(room, "alice", "a1", "add-then-throw", new AddRequest(5));
        Assert.Equal((ReplyStatus.Error, Wire.Codes.HandlerError), (failed.Status, failed.Code));

        // The filter saw both end, as exceptions out of next.
        Assert.Contains("A:rejected:custom-code", FilterScript.LogOf(room.Id));
        Assert.Contains("A:failed:InvalidOperationException", FilterScript.LogOf(room.Id));

        // The next event the members get is the first: nothing of the two commands was sent or kept.
        Assert.Equal(1, await ValueOf(gateway, room) + 1);
        List<Delivered> bob = await gateway.WaitFor("b1", e => e.Any(x => x.Type == "changed"));
        Assert.Equal(["changed"], bob.Select(x => x.Type));
        Assert.Empty((await gateway.History(room, "bob")).Page!.Events);
    }

    [Fact]
    public async Task What_a_filter_sends_is_dropped_when_the_save_fails()
    {
        (FakeGateway gateway, RoomAddress room, _) = await TwoPlayers("pfiltered");
        FilterScript.Modes[room.Id] = "send";
        SharedTestStorage.FailWrites[room.Id] = true;
        try
        {
            RoomReply reply = await gateway.Command(room, "alice", "a1", "add", new AddRequest(5));
            Assert.Equal((ReplyStatus.Error, Wire.Codes.NotCommitted), (reply.Status, reply.Code));

            // The filter could not know: the handler had returned.
            Assert.Contains("A:after:5", FilterScript.LogOf(room.Id));
        }
        finally
        {
            SharedTestStorage.FailWrites.TryRemove(room.Id, out _);
        }

        Assert.Equal(0, await ValueOf(gateway, room));
        List<Delivered> bob = await gateway.WaitFor("b1", e => e.Any(x => x.Type == "changed"));
        Assert.Equal(["changed"], bob.Select(x => x.Type));
        Assert.Empty((await gateway.History(room, "bob")).Page!.Events);
    }

    [Fact]
    public async Task No_step_runs_for_a_command_the_room_refuses_itself()
    {
        (FakeGateway gateway, RoomAddress room, _) = await TwoPlayers();

        RoomReply stranger = await gateway.Command(room, "carol", "c1", "add", new AddRequest(1));
        Assert.Equal(Wire.Codes.NotMember, stranger.Code);
        RoomReply role = await gateway.Command(room, "bob", "b1", "kick", new TargetRequest("alice"));
        Assert.Equal(Wire.Codes.Forbidden, role.Code);
        RoomReply serverOnly = await gateway.Command(room, "alice", "a1", "server-add", new AddRequest(1));
        Assert.Equal(Wire.Codes.Forbidden, serverOnly.Code);
        RoomCommandResult membersOnly = await Commands().SendAsync(room, "add", new AddRequest(1));
        Assert.Equal(Wire.Codes.Forbidden, membersOnly.Code);
        RoomReply unknown = await gateway.Command(room, "alice", "a1", "nope");
        Assert.Equal(Wire.Codes.UnknownCommand, unknown.Code);
        RoomReply stale = await gateway.Command(room, "alice", "a1", "add", new AddRequest(1), incarnation: "another");
        Assert.Equal(Wire.Codes.StaleRoom, stale.Code);

        Assert.Empty(FilterScript.LogOf(room.Id));
    }

    [Fact]
    public async Task A_retry_that_is_answered_from_the_record_runs_no_step_again()
    {
        (FakeGateway gateway, RoomAddress room, _) = await TwoPlayers();

        RoomReply first = await gateway.Command(room, "alice", "a1", "add", new AddRequest(4), commandId: "cmd-1");
        RoomReply retry = await gateway.Command(room, "alice", "a1", "add", new AddRequest(4), commandId: "cmd-1");
        Assert.Equal(4, FakeGateway.Read<int>(first.Data));
        Assert.Equal(4, FakeGateway.Read<int>(retry.Data));
        Assert.Single(FilterScript.LogOf(room.Id), entry => entry.StartsWith("A:before", StringComparison.Ordinal));
        Assert.Single(FilterScript.LogOf(room.Id), entry => entry.StartsWith("H:before", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_command_from_server_code_sent_or_posted_runs_through_the_steps_with_the_server_as_its_sender()
    {
        (_, RoomAddress room, _) = await TwoPlayers();

        RoomCommandResult sent = await Commands().SendAsync(room, "server-add", new AddRequest(5), commandId: "s1");
        Assert.Equal(ReplyStatus.Ok, sent.Status);
        Assert.Equal(5, sent.Data.As<int>());

        // The server is no member: it has no role.
        Assert.Equal("A:before:server-add:$server::s1:True:{\"amount\":5}", FilterScript.LogOf(room.Id)[0]);

        Commands().Post(room, "server-add", new AddRequest(2));
        await Until(() => FilterScript.LogOf(room.Id).Contains("H:after:7"), "the posted command to run through the room's own step");
        Assert.Contains("A:before:server-add:$server:::True:{\"amount\":2}", FilterScript.LogOf(room.Id));
    }

    [Fact]
    public async Task A_filter_that_throws_fails_the_command_as_its_handler_would_and_the_room_records_the_problem()
    {
        (FakeGateway gateway, RoomAddress room, _) = await TwoPlayers();
        FilterScript.Modes[room.Id] = "throw";

        RoomReply reply = await gateway.Command(room, "alice", "a1", "add", new AddRequest(5));
        Assert.Equal((ReplyStatus.Error, Wire.Codes.HandlerError), (reply.Status, reply.Code));

        ProblemLog problems = fixture.Cluster.GetSiloServiceProvider().GetRequiredService<ProblemLog>();
        RoomProblem problem = Assert.Single(problems.OfRoom(room.Type, room.Id));
        Assert.Equal((ProblemKind.Command, "add", "alice", "filter boom"), (problem.Kind, problem.Name, problem.Player, problem.Message));
        Assert.Equal(0, await ValueOf(gateway, room));
    }

    [Fact]
    public async Task A_filter_that_does_not_call_next_ends_the_command_with_its_own_result_and_the_handler_does_not_run()
    {
        (FakeGateway gateway, RoomAddress room, _) = await TwoPlayers();
        FilterScript.Modes[room.Id] = "skip";

        RoomReply reply = await gateway.Command(room, "alice", "a1", "add", new AddRequest(5), commandId: "k1");
        Assert.Equal(ReplyStatus.Ok, reply.Status);
        Assert.Equal("skipped", FakeGateway.Read<string>(reply.Data));

        // It is a command that succeeded: what the filter sent is delivered, and a retry gets the same answer and runs
        // nothing.
        Assert.Equal(["skipped"], (await gateway.WaitFor("b1", e => e.Count > 0)).Select(x => x.Type));
        RoomReply retry = await gateway.Command(room, "alice", "a1", "add", new AddRequest(5), commandId: "k1");
        Assert.Equal("skipped", FakeGateway.Read<string>(retry.Data));
        Assert.Equal(["A:before:add:alice:owner:k1:True:{\"amount\":5}"], FilterScript.LogOf(room.Id));
        Assert.Equal(0, await ValueOf(gateway, room));
    }

    [Fact]
    public async Task A_filter_can_replace_the_handlers_result()
    {
        (FakeGateway gateway, RoomAddress room, _) = await TwoPlayers();
        FilterScript.Modes[room.Id] = "replace";

        RoomReply reply = await gateway.Command(room, "alice", "a1", "add", new AddRequest(5));
        Assert.Equal("replaced", FakeGateway.Read<string>(reply.Data));
        Assert.Equal(5, await ValueOf(gateway, room));
    }

    [Fact]
    public async Task Calling_next_twice_fails_the_command_and_what_the_handler_did_once_is_undone()
    {
        (FakeGateway gateway, RoomAddress room, _) = await TwoPlayers();
        FilterScript.Modes[room.Id] = "twice";

        RoomReply reply = await gateway.Command(room, "alice", "a1", "add", new AddRequest(5));
        Assert.Equal((ReplyStatus.Error, Wire.Codes.HandlerError), (reply.Status, reply.Code));

        // The handler ran once, and never a second time.
        Assert.Single(FilterScript.LogOf(room.Id), entry => entry.StartsWith("H:before", StringComparison.Ordinal));
        Assert.Equal(0, await ValueOf(gateway, room));
        Assert.Equal(["changed"], (await gateway.WaitFor("b1", e => e.Count > 0)).Select(x => x.Type));
    }

    [Fact]
    public async Task A_context_kept_past_its_command_can_be_read_but_no_longer_reaches_the_room()
    {
        (FakeGateway gateway, RoomAddress room, _) = await TwoPlayers();
        FilterScript.Modes[room.Id] = "keep";
        Assert.Equal(ReplyStatus.Ok, (await gateway.Command(room, "alice", "a1", "add", new AddRequest(5), commandId: "c9")).Status);

        CommandContext kept = FilterScript.Kept[room.Id];
        Assert.Equal((room, "add", new PlayerId("alice"), "c9", true), (kept.Room, kept.Name, kept.Sender, kept.CommandId, kept.HasHandler));
        Assert.Equal(5, kept.Data.As<AddRequest>()!.Amount);

        Assert.Throws<InvalidOperationException>(() => kept.Broadcast("late"));
        Assert.Throws<InvalidOperationException>(() => kept.SendTo(new PlayerId("bob"), "late"));
        Assert.Throws<InvalidOperationException>(() => kept.Member);
        await Assert.ThrowsAsync<InvalidOperationException>(() => FilterScript.KeptNext[room.Id](kept));

        // Nothing of it reached the room: its members got the command's own event and no other.
        Assert.Equal(5, await ValueOf(gateway, room));
        Assert.Equal(["changed", "changed"], (await gateway.WaitFor("b1", e => e.Count > 1)).Select(x => x.Type));
    }

    [Fact]
    public async Task The_rooms_own_step_can_reject_and_what_it_changed_and_sent_before_is_undone()
    {
        (FakeGateway gateway, RoomAddress room, _) = await TwoPlayers();
        FilterScript.Modes[room.Id] = "hook-change-then-reject";

        RoomReply reply = await gateway.Command(room, "alice", "a1", "add", new AddRequest(5));
        Assert.Equal((ReplyStatus.Rejected, "hook-code", "the room says no"), (reply.Status, reply.Code, reply.Reason));

        // The filters around it saw the rejection come out of next.
        Assert.Contains("A:rejected:hook-code", FilterScript.LogOf(room.Id));
        Assert.DoesNotContain("B:after:", string.Join('|', FilterScript.LogOf(room.Id)));

        Assert.Equal(0, await ValueOf(gateway, room));
        Assert.Equal(["changed"], (await gateway.WaitFor("b1", e => e.Count > 0)).Select(x => x.Type));
    }

    [Fact]
    public async Task Deadlines_and_work_run_through_ExecuteAsync_go_through_no_step()
    {
        (FakeGateway gateway, RoomAddress room, _) = await TwoPlayers();

        Assert.Equal(ReplyStatus.Ok, (await gateway.Command(room, "alice", "a1", "schedule", new DelayRequest(50))).Status);
        Assert.Equal(ReplyStatus.Ok, (await gateway.Command(room, "alice", "a1", "execute-later")).Status);
        await gateway.WaitFor("b1", e => e.Any(x => x.Type == "bumped") && e.Any(x => x.Type == "executed"));

        // Two commands ran through the steps; the deadline's hook and the timer's work did not.
        Assert.Equal(["schedule", "execute-later"],
            FilterScript.LogOf(room.Id).Where(entry => entry.StartsWith("A:before", StringComparison.Ordinal)).Select(entry => entry.Split(':')[2]));
        Assert.Equal(2, FilterScript.LogOf(room.Id).Count(entry => entry.StartsWith("H:before", StringComparison.Ordinal)));
        Assert.Equal(107, await ValueOf(gateway, room));
    }

    [Fact]
    public async Task With_no_rollback_a_rejection_before_next_is_trusted_and_one_after_the_handler_ran_reloads_a_stored_room()
    {
        (FakeGateway gateway, RoomAddress room, _) = await TwoPlayers("pfiltered-none");
        Assert.Equal(ReplyStatus.Ok, (await gateway.Command(room, "alice", "a1", "add", new AddRequest(3))).Status);

        FilterScript.Modes[room.Id] = "reject";
        RoomReply early = await gateway.Command(room, "alice", "a1", "add", new AddRequest(5));
        Assert.Equal((ReplyStatus.Rejected, "filter-code"), (early.Status, early.Code));

        // The handler added 5 before the filter rejected: the room goes back to what it last saved.
        FilterScript.Modes[room.Id] = "reject-after";
        RoomReply late = await gateway.Command(room, "alice", "a1", "add", new AddRequest(5));
        Assert.Equal((ReplyStatus.Rejected, "late-code", "too late"), (late.Status, late.Code, late.Reason));
        Assert.Equal(3, await ValueOf(gateway, room));

        // Nothing of the rejected command was sent.
        List<Delivered> bob = await gateway.WaitFor("b1", e => e.Count(x => x.Type == "changed") == 2);
        Assert.Equal([3, 3], bob.Where(x => x.Type == "changed").Select(x => x.Data.GetProperty("value").GetInt32()));
    }

    [Fact]
    public async Task With_no_rollback_and_no_storage_a_rejection_after_the_handler_ran_is_logged_as_a_state_that_may_be_inconsistent()
    {
        (FakeGateway gateway, RoomAddress room, _) = await TwoPlayers("filtered-none");
        FilterScript.Modes[room.Id] = "reject-after";

        RoomReply late = await gateway.Command(room, "alice", "a1", "add", new AddRequest(5));
        Assert.Equal((ReplyStatus.Rejected, "late-code"), (late.Status, late.Code));

        // There is nothing to go back to: the room keeps what the handler changed, sends nothing, and says so.
        LogEntry warning = Assert.Single(ClusterFixture.FilteredRoomLog.Entries(), entry => entry.Names(room, fixture.LogIds));
        Assert.Equal(LogLevel.Warning, warning.Level);
        Assert.Contains("rejected after its handler or the room's AroundCommand ran", warning.Message, StringComparison.Ordinal);
        Assert.Equal(5, await ValueOf(gateway, room));
        Assert.Equal([5], (await gateway.WaitFor("b1", e => e.Count > 0)).Select(x => x.Data.GetProperty("value").GetInt32()));
    }

    [Fact]
    public async Task A_filter_that_rejects_while_the_handler_still_runs_keeps_the_room_in_the_command_until_the_handler_has_ended()
    {
        (FakeGateway gateway, RoomAddress room, _) = await TwoPlayers();
        FilterScript.Modes[room.Id] = "give-up";

        Task<RoomReply> first = gateway.Command(room, "alice", "a1", "add-when-released", new AddRequest(5));
        await FilterScript.Gate(room.Id, "handler-waiting").Task.WaitAsync(s_bound);

        // The filter stops waiting for the handler and rejects. The handler is still in the room.
        FilterScript.Gate(room.Id, "give-up").TrySetResult();
        await FilterScript.Gate(room.Id, "gave-up").Task.WaitAsync(s_bound);

        // A second command has to wait for all of the first, although the first's outcome is decided.
        FilterScript.Modes.TryRemove(room.Id, out _);
        Task<RoomReply> second = gateway.Command(room, "bob", "b1", "add", new AddRequest(1));

        FilterScript.Gate(room.Id, "handler").TrySetResult();
        await FilterScript.Gate(room.Id, "handler-done").Task.WaitAsync(s_bound);
        RoomReply rejected = await first.WaitAsync(s_bound);
        RoomReply added = await second.WaitAsync(s_bound);

        // What the handler changed and sent after the filter had given up belongs to the rejected command: it is
        // undone and dropped, and no part of it reaches the second command.
        Assert.Equal((ReplyStatus.Rejected, "gave-up"), (rejected.Status, rejected.Code));
        Assert.Equal(ReplyStatus.Ok, added.Status);
        Assert.Equal(1, FakeGateway.Read<int>(added.Data));
        Assert.Equal(1, await ValueOf(gateway, room));
        List<Delivered> bob = await gateway.WaitFor("b1", e => e.Count(x => x.Type == "changed") == 2);
        Assert.Equal([1, 1], bob.Where(x => x.Type == "changed").Select(x => x.Data.GetProperty("value").GetInt32()));

        string[] log = FilterScript.LogOf(room.Id);
        Assert.True(
            Array.IndexOf(log, "handler:done") < Array.FindIndex(log, entry => entry.StartsWith("A:before:add:bob", StringComparison.Ordinal)),
            string.Join(" | ", log));
        Assert.Contains(
            ClusterFixture.FilteredRoomLog.Entries(),
            entry => entry.Level == LogLevel.Warning
                && entry.Names(room, fixture.LogIds)
                && entry.Message.Contains("still running", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_filter_that_returns_without_waiting_for_next_ends_the_command_only_when_the_filter_after_it_the_rooms_step_and_the_handler_have()
    {
        (FakeGateway gateway, RoomAddress room, _) = await TwoPlayers();
        FilterScript.Modes[room.Id] = "forget";

        // Not "handler-waiting", which opens before the filter has gone on without the handler.
        Task<RoomReply> first = gateway.Command(room, "alice", "a1", "add-when-released", new AddRequest(5));
        await FilterScript.Gate(room.Id, "forgot").Task.WaitAsync(s_bound);
        FilterScript.Modes.TryRemove(room.Id, out _);
        Task<RoomReply> second = gateway.Command(room, "bob", "b1", "add", new AddRequest(1));

        FilterScript.Gate(room.Id, "handler").TrySetResult();
        RoomReply forgot = await first.WaitAsync(s_bound);
        RoomReply added = await second.WaitAsync(s_bound);

        // The command succeeds with what the filter returned, and with everything its handler did: all of it ran
        // inside the command, before the second began.
        Assert.Equal(ReplyStatus.Ok, forgot.Status);
        Assert.Equal("forgot", FakeGateway.Read<string>(forgot.Data));
        Assert.Equal(6, FakeGateway.Read<int>(added.Data));
        List<Delivered> bob = await gateway.WaitFor("b1", e => e.Count(x => x.Type == "changed") == 2);
        Assert.Equal([5, 6], bob.Where(x => x.Type == "changed").Select(x => x.Data.GetProperty("value").GetInt32()));
        Assert.Equal(
            [
                "A:before:add-when-released:alice:owner::True:{\"amount\":5}",
                "B:before:add-when-released",
                "H:before:add-when-released:0",
                "handler:waiting",
                "A:forgot",
                "handler:done",
                "H:after:5",
                "B:after:5",
                "A:before:add:bob:guest::True:{\"amount\":1}",
            ],
            FilterScript.LogOf(room.Id).Take(9));
    }

    [Fact]
    public async Task With_no_rollback_a_rejection_made_while_the_handler_still_runs_reloads_a_stored_room_once_the_handler_has_ended()
    {
        (FakeGateway gateway, RoomAddress room, _) = await TwoPlayers("pfiltered-none");
        Assert.Equal(ReplyStatus.Ok, (await gateway.Command(room, "alice", "a1", "add", new AddRequest(3))).Status);
        FilterScript.Modes[room.Id] = "give-up";

        Task<RoomReply> first = gateway.Command(room, "alice", "a1", "add-when-released", new AddRequest(5));
        await FilterScript.Gate(room.Id, "handler-waiting").Task.WaitAsync(s_bound);
        FilterScript.Gate(room.Id, "give-up").TrySetResult();
        await FilterScript.Gate(room.Id, "gave-up").Task.WaitAsync(s_bound);
        FilterScript.Gate(room.Id, "handler").TrySetResult();
        RoomReply rejected = await first.WaitAsync(s_bound);
        await FilterScript.Gate(room.Id, "handler-done").Task.WaitAsync(s_bound);

        // The handler added 5 after the filter had rejected. The room waited for it, and then went back to what it
        // last saved.
        Assert.Equal((ReplyStatus.Rejected, "gave-up"), (rejected.Status, rejected.Code));
        Assert.Equal(3, await ValueOf(gateway, room));
    }

    [Fact]
    public async Task With_no_rollback_a_rejection_after_the_rooms_own_step_changed_the_state_without_its_handler_reloads_a_stored_room()
    {
        (FakeGateway gateway, RoomAddress room, _) = await TwoPlayers("phooked-none");
        Assert.Equal(ReplyStatus.Ok, (await gateway.Command(room, "alice", "a1", "add", new AddRequest(3))).Status);

        // The room's step adds 5 and returns in place of the handler; the filter then rejects. No handler ran, but
        // the room's own code did.
        FilterScript.HookModes[room.Id] = "hook-skip";
        FilterScript.Modes[room.Id] = "reject-after";
        using (SharedTestStorage.RecordReads reads = SharedTestStorage.CountRecordReads(room.Id))
        {
            RoomReply late = await gateway.Command(room, "alice", "a1", "add", new AddRequest(100));
            Assert.Equal((ReplyStatus.Rejected, "late-code"), (late.Status, late.Code));
            Assert.Equal(1, reads.Count);
        }

        Assert.Equal(3, await ValueOf(gateway, room));

        // Left alone, such a step is the command: it succeeds with what the step returned and changed.
        FilterScript.HookModes[room.Id] = "hook-skip";
        RoomReply skipped = await gateway.Command(room, "alice", "a1", "add", new AddRequest(100));
        Assert.Equal(ReplyStatus.Ok, skipped.Status);
        Assert.Equal(42, FakeGateway.Read<int>(skipped.Data));
        Assert.Equal(8, await ValueOf(gateway, room));
    }

    [Fact]
    public async Task With_no_rollback_a_rejection_a_filter_makes_of_a_failure_reloads_a_stored_room_and_one_it_makes_of_a_rejection_is_trusted()
    {
        (FakeGateway gateway, RoomAddress room, _) = await TwoPlayers("phooked-none");
        Assert.Equal(ReplyStatus.Ok, (await gateway.Command(room, "alice", "a1", "add", new AddRequest(3))).Status);
        FilterScript.Modes[room.Id] = "reject-any";
        using SharedTestStorage.RecordReads reads = SharedTestStorage.CountRecordReads(room.Id);

        // The handler rejects before it changes anything, and so does the room's step: the room trusts that, also
        // when the filter puts its own rejection in its place. Nothing is read back.
        RoomReply refused = await gateway.Command(room, "alice", "a1", "add-then-reject", new AddRequest(0));
        Assert.Equal((ReplyStatus.Rejected, "unavailable"), (refused.Status, refused.Code));
        FilterScript.HookModes[room.Id] = "hook-reject";
        RoomReply refusedByStep = await gateway.Command(room, "alice", "a1", "add", new AddRequest(5));
        Assert.Equal((ReplyStatus.Rejected, "unavailable"), (refusedByStep.Status, refusedByStep.Code));
        FilterScript.HookModes.TryRemove(room.Id, out _);
        Assert.Equal(0, reads.Count);

        // The handler adds 5 and throws. The filter makes a rejection of it, which says nothing about the state.
        RoomReply failed = await gateway.Command(room, "alice", "a1", "add-then-throw", new AddRequest(5));
        Assert.Equal((ReplyStatus.Rejected, "unavailable"), (failed.Status, failed.Code));
        Assert.Equal(1, reads.Count);

        // The same for the room's own step.
        FilterScript.HookModes[room.Id] = "hook-add-then-throw";
        RoomReply failedInStep = await gateway.Command(room, "alice", "a1", "add", new AddRequest(100));
        Assert.Equal((ReplyStatus.Rejected, "unavailable"), (failedInStep.Status, failedInStep.Code));
        Assert.Equal(2, reads.Count);

        FilterScript.Modes[room.Id] = "none";
        Assert.Equal(3, await ValueOf(gateway, room));
        Assert.Equal(
            ["A:rejected:custom-code", "A:rejected:hook-code", "A:failed:InvalidOperationException", "A:failed:InvalidOperationException"],
            FilterScript.LogOf(room.Id).Where(entry => entry.StartsWith("A:rejected", StringComparison.Ordinal) || entry.StartsWith("A:failed", StringComparison.Ordinal)));
    }
}
