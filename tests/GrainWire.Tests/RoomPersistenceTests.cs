using System.Text.Json;
using GrainWire.Internal;
using GrainWire.Protocol;
using GrainWire.Storage;
using GrainWire.Tests.Support;

namespace GrainWire.Tests;

/// <summary>Persistent rooms: commit-then-publish, durable de-duplication, deadlines, and recovery after re-activation.</summary>
[Collection(ClusterCollection.Name)]
public class RoomPersistenceTests(ClusterFixture fixture)
{
    private FakeGateway NewGateway() => new(fixture.Cluster.Client);

    private static async Task<(RoomAddress Room, string Incarnation, string Epoch)> AliceAndBob(FakeGateway gateway, string type = "pcounter")
    {
        RoomAddress room = Rooms.New(type);
        RoomReply created = await gateway.Join(room, "alice", "a1");
        await gateway.Join(room, "bob", "b1", create: false);
        return (room, created.Incarnation!, created.Snapshot!.Epoch);
    }

    /// <summary>Makes the room deactivate, so that the next call runs on a fresh activation loaded from storage.</summary>
    private static async Task Reactivate(FakeGateway gateway, RoomAddress room)
    {
        await gateway.Command(room, "alice", "a1", "deactivate");
        await Task.Delay(300);
    }

    // Failure test #1 of the design: a failed save after a state change.
    [Fact]
    public async Task When_saving_fails_nobody_sees_the_change_and_the_state_is_restored()
    {
        FakeGateway gateway = NewGateway();
        (RoomAddress room, string _, string _) = await AliceAndBob(gateway);
        Assert.Equal(5, FakeGateway.Read<int>((await gateway.Command(room, "alice", "a1", "add", new AddRequest(5))).Data));
        await gateway.WaitFor("b1", e => e.Count == 1);

        SharedTestStorage.FailWrites[room.Id] = true;
        try
        {
            RoomReply failed = await gateway.Command(room, "alice", "a1", "add", new AddRequest(7), commandId: "will-fail");
            Assert.Equal(ReplyStatus.Error, failed.Status);
            Assert.Equal(Wire.Codes.NotCommitted, failed.Code);
        }
        finally
        {
            SharedTestStorage.FailWrites.TryRemove(room.Id, out _);
        }

        await Task.Delay(200);
        Assert.Single(gateway.For("b1"));   // no "changed" for the failed command

        // Later commands work from the restored state, and the failed command id was not recorded as done.
        RoomReply retry = await gateway.Command(room, "alice", "a1", "add", new AddRequest(7), commandId: "will-fail");
        Assert.Equal(12, FakeGateway.Read<int>(retry.Data));
        List<Delivered> bob = await gateway.WaitFor("b1", e => e.Count == 2);
        Assert.Equal([1L, 2L], bob.Select(e => e.Seq));
        Assert.Equal(12, bob[1].Data.GetProperty("value").GetInt32());
    }

    [Fact]
    public async Task A_result_that_cannot_be_serialized_undoes_the_command()
    {
        FakeGateway gateway = NewGateway();
        (RoomAddress room, string? incarnation, string? epoch) = await AliceAndBob(gateway);
        Assert.Equal(5, FakeGateway.Read<int>((await gateway.Command(room, "alice", "a1", "add", new AddRequest(5))).Data));
        await gateway.WaitFor("b1", e => e.Count == 1);

        RoomReply failed = await gateway.Command(room, "alice", "a1", "add-then-return-unserializable", new AddRequest(7), commandId: "bad-result");
        Assert.Equal(ReplyStatus.Error, failed.Status);
        Assert.Equal(Wire.Codes.HandlerError, failed.Code);

        // Nobody saw the change, the state is back, and a later command does not save the failed one's changes.
        await Task.Delay(200);
        Assert.Single(gateway.For("b1"));
        await gateway.Command(room, "alice", "a1", "touch");
        await Reactivate(gateway, room);
        RoomReply sync = await gateway.Sync(room, "alice", "a1", incarnation, epoch, 0);
        Assert.Equal(5, FakeGateway.Read<CounterView>(sync.Snapshot!.View).Value);

        // The command id was not recorded as done, so a retry runs.
        RoomReply retry = await gateway.Command(room, "alice", "a1", "add", new AddRequest(7), commandId: "bad-result");
        Assert.Equal(12, FakeGateway.Read<int>(retry.Data));
    }

    [Fact]
    public async Task A_join_that_cannot_be_saved_does_not_add_the_member()
    {
        FakeGateway gateway = NewGateway();
        (RoomAddress room, string _, string _) = await AliceAndBob(gateway);
        SharedTestStorage.FailWrites[room.Id] = true;
        try
        {
            Assert.Equal(Wire.Codes.NotCommitted, (await gateway.Join(room, "carol", "c1", create: false)).Code);
        }
        finally
        {
            SharedTestStorage.FailWrites.TryRemove(room.Id, out _);
        }

        Assert.Equal(Wire.Codes.NotMember, (await gateway.Command(room, "carol", "c1", "add", new AddRequest(1))).Code);
        Assert.DoesNotContain(gateway.For("a1"), e => e.Type == Wire.Types.Presence && e.Data.GetProperty("player").GetString() == "carol");
        RoomReply members = await gateway.Command(room, "alice", "a1", "members");
        Assert.Equal(2, FakeGateway.ReadJson(members.Data).GetArrayLength());
    }

    // Failure test #2 of the design: the success reply is lost and the client retries.
    [Fact]
    public async Task A_retry_after_the_room_restarted_still_returns_the_recorded_outcome()
    {
        FakeGateway gateway = NewGateway();
        (RoomAddress room, string? incarnation, string? epoch) = await AliceAndBob(gateway);
        RoomReply first = await gateway.Command(room, "alice", "a1", "add", new AddRequest(4), commandId: "once", incarnation: incarnation);
        Assert.Equal(4, FakeGateway.Read<int>(first.Data));

        await Reactivate(gateway, room);

        RoomReply retry = await gateway.Command(room, "alice", "a1", "add", new AddRequest(4), commandId: "once", incarnation: incarnation);
        Assert.Equal(ReplyStatus.Ok, retry.Status);
        Assert.Equal(4, FakeGateway.Read<int>(retry.Data));

        RoomReply sync = await gateway.Sync(room, "alice", "a1", incarnation, epoch, 0);
        Assert.Equal(4, FakeGateway.Read<CounterView>(sync.Snapshot!.View).Value);
        Assert.Equal(incarnation, sync.Snapshot.Incarnation);     // same room...
        Assert.NotEqual(epoch, sync.Snapshot.Epoch);              // ...new stream epoch
    }

    // Every commit writes the whole record, and the room's newest remembered commands are in it, up to a block of 128.
    // Each one must cost the record little: at 245 bytes apiece, a room whose member sent 25 commands a second wrote
    // 370 KB, and allocated 5 MB to write it, on every command by its 60th second.
    [Fact]
    public async Task A_remembered_command_id_adds_little_to_the_record_each_commit_writes()
    {
        // A touch returns nothing, and adds one line to the state's log besides its command id.
        int stateLine = "\"touch:alice\",".Length;
        (ProviderFormatWrite before, ProviderFormatWrite after, List<string> sent) = await MeasureRememberedCommandsAsync("touch", null);

        DedupLog log = after.Record.Dedup["alice"];
        Assert.Equal(sent, log.CommandIds);
        Assert.Null(log.Results);
        int growth = after.Bytes - before.Bytes;
        Assert.True(growth <= MeasuredCommands * (stateLine + 64), $"{MeasuredCommands} remembered command ids added {growth} bytes to the record.");
    }

    // A handler that returns a result has it remembered too, for the retry. It must not repeat the command id, nor
    // carry a type name of its own.
    [Fact]
    public async Task A_remembered_result_adds_little_more_than_itself_to_the_record_each_commit_writes()
    {
        (ProviderFormatWrite before, ProviderFormatWrite after, List<string> sent) = await MeasureRememberedCommandsAsync("add", new AddRequest(1));

        DedupLog log = after.Record.Dedup["alice"];
        Assert.Equal(sent, log.CommandIds);
        Assert.Equal(sent.Count, log.Results?.Count);
        Assert.True(CommandDedup.TryFind(log, sent[^1], out byte[]? result));
        Assert.Equal(sent.Count, FakeGateway.Read<int>(result));

        // Each result is a counter's value, three digits at most: "120" is "MTIw" in base64, under a key of three
        // digits. 24 bytes cover that with the quotes and separators.
        int growth = after.Bytes - before.Bytes;
        Assert.True(growth <= MeasuredCommands * (64 + 24), $"{MeasuredCommands} remembered commands with results added {growth} bytes to the record.");
    }

    // Below a block's worth: all of them are still in the record.
    private const int MeasuredCommands = 100;

    // Sends 20 commands, then MeasuredCommands more, each with a fresh command id as the clients make them, and returns
    // the record written after each set, as a storage provider writes it by default, and every command id sent.
    private async Task<(ProviderFormatWrite Before, ProviderFormatWrite After, List<string> Sent)> MeasureRememberedCommandsAsync(string type, object? payload)
    {
        FakeGateway gateway = NewGateway();
        (RoomAddress room, string? incarnation, string _) = await AliceAndBob(gateway);
        List<string> sent = [];
        SharedTestStorage.ProviderFormatWrites[room.Id] = null;
        try
        {
            await SendAsync(20);
            ProviderFormatWrite? before = SharedTestStorage.ProviderFormatWrites[room.Id];
            Assert.NotNull(before);
            Assert.Equal(sent, before.Record.Dedup["alice"].CommandIds);

            await SendAsync(MeasuredCommands);
            ProviderFormatWrite? after = SharedTestStorage.ProviderFormatWrites[room.Id];
            Assert.NotNull(after);
            return (before, after, sent);
        }
        finally
        {
            SharedTestStorage.ProviderFormatWrites.TryRemove(room.Id, out _);
        }

        async Task SendAsync(int count)
        {
            for (int i = 0; i < count; i++)
            {
                sent.Add(await SendCommandAsync(gateway, room, incarnation, type, payload));
            }
        }
    }

    // However many commands the room remembers, what each commit writes for them stays under a block's worth: the
    // record holds the open block and an index, and every 128 commands one block is stored on its own.
    [Fact]
    public async Task The_record_each_commit_writes_stays_small_however_many_commands_the_room_remembers()
    {
        FakeGateway gateway = NewGateway();
        (RoomAddress room, string? incarnation, string _) = await AliceAndBob(gateway);
        SharedTestStorage.ProviderFormatWrites[room.Id] = null;
        try
        {
            await gateway.Command(room, "alice", "a1", "add", new AddRequest(0));
            int empty = SharedTestStorage.ProviderFormatWrites[room.Id]!.Bytes;
            int largest = 0;
            List<string> sent = [];
            for (int i = 0; i < (4 * CommandDedupLog.BlockCommands) + 60; i++)
            {
                sent.Add(await SendCommandAsync(gateway, room, incarnation, "add", new AddRequest(1)));
                largest = Math.Max(largest, SharedTestStorage.ProviderFormatWrites[room.Id]!.Bytes);
            }

            // 128 commands with results at 64 + 24 bytes each, and an index of four blocks at 64 bytes each.
            int bound = empty + (CommandDedupLog.BlockCommands * (64 + 24)) + (4 * 64);
            Assert.True(largest <= bound, $"The record grew to {largest} bytes; the bound is {bound}.");
            Assert.Equal(4, SharedTestStorage.DedupBlockCount("pcounter", room.Id));
            Assert.Equal(60, SharedTestStorage.ProviderFormatWrites[room.Id]!.Record.Dedup["alice"].CommandIds.Count);

            // The first of them is in the oldest block. After a restart its retry still gets its first outcome.
            await Reactivate(gateway, room);
            RoomReply retried = await gateway.Command(room, "alice", "a1", "add", new AddRequest(1), commandId: sent[0], incarnation: incarnation);
            Assert.Equal(ReplyStatus.Ok, retried.Status);
            Assert.Equal(1, FakeGateway.Read<int>(retried.Data));
            Assert.Equal(sent.Count, FakeGateway.Read<int>((await gateway.Command(room, "alice", "a1", "add", new AddRequest(0))).Data));
        }
        finally
        {
            SharedTestStorage.ProviderFormatWrites.TryRemove(room.Id, out _);
        }
    }

    [Fact]
    public async Task The_sealed_blocks_are_read_at_the_first_command_after_a_restart_and_not_at_a_join_or_a_sync()
    {
        FakeGateway gateway = NewGateway();
        (RoomAddress room, string? incarnation, string? epoch) = await AliceAndBob(gateway);
        string touched = await SendCommandAsync(gateway, room, incarnation, "touch", null);
        await SealAsync(gateway, room, incarnation);
        await Reactivate(gateway, room);
        SharedTestStorage.DedupBlockReads.TryRemove(room.Id, out _);

        await gateway.Sync(room, "alice", "a1", incarnation, epoch, 0);
        await gateway.Join(room, "carol", "c1", create: false);
        Assert.False(SharedTestStorage.DedupBlockReads.ContainsKey(room.Id));

        RoomReply retried = await gateway.Command(room, "alice", "a1", "touch", commandId: touched, incarnation: incarnation);
        Assert.Equal(ReplyStatus.Ok, retried.Status);
        Assert.Equal(1, SharedTestStorage.DedupBlockReads[room.Id]);
        await SendCommandAsync(gateway, room, incarnation, "touch", null);
        Assert.Equal(1, SharedTestStorage.DedupBlockReads[room.Id]);
    }

    [Fact]
    public async Task A_block_of_remembered_commands_that_cannot_be_stored_leaves_them_in_the_record_and_the_next_command_seals_it()
    {
        FakeGateway gateway = NewGateway();
        (RoomAddress room, string? incarnation, string _) = await AliceAndBob(gateway);
        string first = await SendCommandAsync(gateway, room, incarnation, "add", new AddRequest(1));
        SharedTestStorage.FailDedupBlockWrites[room.Id] = true;
        try
        {
            // The block is full, cannot be stored, and every command still commits.
            await SealAsync(gateway, room, incarnation);
            Assert.Equal(0, SharedTestStorage.DedupBlockCount("pcounter", room.Id));
        }
        finally
        {
            SharedTestStorage.FailDedupBlockWrites.TryRemove(room.Id, out _);
        }

        await SendCommandAsync(gateway, room, incarnation, "touch", null);
        Assert.Equal(1, SharedTestStorage.DedupBlockCount("pcounter", room.Id));
        await Reactivate(gateway, room);
        RoomReply retried = await gateway.Command(room, "alice", "a1", "add", new AddRequest(1), commandId: first, incarnation: incarnation);
        Assert.Equal(1, FakeGateway.Read<int>(retried.Data));
    }

    [Fact]
    public async Task A_block_of_remembered_commands_stored_by_a_command_whose_save_failed_is_deleted_and_the_command_is_not_remembered()
    {
        FakeGateway gateway = NewGateway();
        (RoomAddress room, string? incarnation, string _) = await AliceAndBob(gateway);
        string first = await SendCommandAsync(gateway, room, incarnation, "add", new AddRequest(1));
        for (int i = 0; i < CommandDedupLog.BlockCommands - 2; i++)
        {
            await SendCommandAsync(gateway, room, incarnation, "touch", null);
        }

        // The 128th command fills the block. The block is stored, then the record that names it is refused.
        SharedTestStorage.FailRecordWrites[room.Id] = true;
        try
        {
            RoomReply failed = await gateway.Command(room, "alice", "a1", "add", new AddRequest(10), commandId: "fills-the-block", incarnation: incarnation);
            Assert.Equal(Wire.Codes.NotCommitted, failed.Code);
        }
        finally
        {
            SharedTestStorage.FailRecordWrites.TryRemove(room.Id, out _);
        }

        Assert.Equal(0, SharedTestStorage.DedupBlockCount("pcounter", room.Id));

        // The commands before it are remembered still, and its retry runs, once.
        Assert.Equal(1, FakeGateway.Read<int>((await gateway.Command(room, "alice", "a1", "add", new AddRequest(1), commandId: first, incarnation: incarnation)).Data));
        Assert.Equal(11, FakeGateway.Read<int>((await gateway.Command(room, "alice", "a1", "add", new AddRequest(10), commandId: "fills-the-block", incarnation: incarnation)).Data));
        Assert.Equal(1, SharedTestStorage.DedupBlockCount("pcounter", room.Id));
        Assert.Equal(11, FakeGateway.Read<int>((await gateway.Command(room, "alice", "a1", "add", new AddRequest(10), commandId: "fills-the-block", incarnation: incarnation)).Data));
    }

    // A storage provider can save the record and then report a failure, a timeout for one. The command was saved: its
    // reply said not-committed, and its retry gets the outcome it had.
    [Fact]
    public async Task A_command_whose_save_was_reported_as_failed_but_had_been_saved_is_remembered_in_its_block()
    {
        FakeGateway gateway = NewGateway();
        (RoomAddress room, string? incarnation, string _) = await AliceAndBob(gateway);
        for (int i = 0; i < CommandDedupLog.BlockCommands - 1; i++)
        {
            await SendCommandAsync(gateway, room, incarnation, "touch", null);
        }

        SharedTestStorage.FailAfterRecordWrites[room.Id] = true;
        try
        {
            RoomReply failed = await gateway.Command(room, "alice", "a1", "add", new AddRequest(10), commandId: "saved-anyway", incarnation: incarnation);
            Assert.Equal(Wire.Codes.NotCommitted, failed.Code);
        }
        finally
        {
            SharedTestStorage.FailAfterRecordWrites.TryRemove(room.Id, out _);
        }

        Assert.Equal(1, SharedTestStorage.DedupBlockCount("pcounter", room.Id));
        RoomReply retried = await gateway.Command(room, "alice", "a1", "add", new AddRequest(10), commandId: "saved-anyway", incarnation: incarnation);
        Assert.Equal(ReplyStatus.Ok, retried.Status);
        Assert.Equal(10, FakeGateway.Read<int>(retried.Data));
        Assert.Equal(10, FakeGateway.Read<int>((await gateway.Command(room, "alice", "a1", "add", new AddRequest(0))).Data));
    }

    [Fact]
    public async Task A_command_waits_with_unavailable_while_the_blocks_of_remembered_commands_cannot_be_read()
    {
        FakeGateway gateway = NewGateway();
        (RoomAddress room, string? incarnation, string _) = await AliceAndBob(gateway);
        string first = await SendCommandAsync(gateway, room, incarnation, "add", new AddRequest(1));
        await SealAsync(gateway, room, incarnation);
        await Reactivate(gateway, room);

        SharedTestStorage.FailDedupBlockReads[room.Id] = true;
        try
        {
            RoomReply waiting = await gateway.Command(room, "alice", "a1", "add", new AddRequest(1), commandId: first, incarnation: incarnation);
            Assert.Equal(ReplyStatus.Error, waiting.Status);
            Assert.Equal(Wire.Codes.Unavailable, waiting.Code);
            RoomReply fresh = await gateway.Command(room, "alice", "a1", "add", new AddRequest(1), commandId: "fresh", incarnation: incarnation);
            Assert.Equal(Wire.Codes.Unavailable, fresh.Code);
        }
        finally
        {
            SharedTestStorage.FailDedupBlockReads.TryRemove(room.Id, out _);
        }

        // Nothing ran meanwhile, and once the blocks can be read the retry gets its first outcome.
        RoomReply retried = await gateway.Command(room, "alice", "a1", "add", new AddRequest(1), commandId: first, incarnation: incarnation);
        Assert.Equal(1, FakeGateway.Read<int>(retried.Data));
        Assert.Equal(1, FakeGateway.Read<int>((await gateway.Command(room, "alice", "a1", "add", new AddRequest(0))).Data));
    }

    // Only a store that has lost data gets here. The room cannot tell such a retry from a new command, and runs it.
    [Fact]
    public async Task The_commands_of_a_block_storage_lost_are_forgotten_and_the_room_goes_on()
    {
        FakeGateway gateway = NewGateway();
        (RoomAddress room, string? incarnation, string _) = await AliceAndBob(gateway);
        string first = await SendCommandAsync(gateway, room, incarnation, "add", new AddRequest(1));
        await SealAsync(gateway, room, incarnation);
        await Reactivate(gateway, room);
        SharedTestStorage.LoseDedupBlocks("pcounter", room.Id);

        RoomReply ranAgain = await gateway.Command(room, "alice", "a1", "add", new AddRequest(1), commandId: first, incarnation: incarnation);
        Assert.Equal(2, FakeGateway.Read<int>(ranAgain.Data));
    }

    [Fact]
    public async Task Closing_the_room_deletes_its_blocks_of_remembered_commands()
    {
        FakeGateway gateway = NewGateway();
        (RoomAddress room, string? incarnation, string _) = await AliceAndBob(gateway);
        await SealAsync(gateway, room, incarnation);
        Assert.Equal(1, SharedTestStorage.DedupBlockCount("pcounter", room.Id));

        Assert.Equal(ReplyStatus.Ok, (await gateway.Command(room, "alice", "a1", "close")).Status);
        Assert.Equal(0, SharedTestStorage.DedupBlockCount("pcounter", room.Id));
        Assert.False(SharedTestStorage.Contains("pcounter", room.Id));
    }

    // Sends one command of alice's with a fresh command id, as the clients make them, and returns the id.
    private static async Task<string> SendCommandAsync(FakeGateway gateway, RoomAddress room, string? incarnation, string type, object? payload)
    {
        string commandId = Guid.NewGuid().ToString("N");
        RoomReply reply = await gateway.Command(room, "alice", "a1", type, payload, commandId: commandId, incarnation: incarnation);
        Assert.Equal(ReplyStatus.Ok, reply.Status);
        return commandId;
    }

    // Sends a block's worth of alice's commands, which seals the open block when nothing else is in it.
    private static async Task SealAsync(FakeGateway gateway, RoomAddress room, string? incarnation)
    {
        for (int i = 0; i < CommandDedupLog.BlockCommands; i++)
        {
            await SendCommandAsync(gateway, room, incarnation, "touch", null);
        }
    }

    [Fact]
    public async Task After_a_restart_a_lease_renewal_reattaches_connections_and_sends_snapshots()
    {
        FakeGateway gateway = NewGateway();
        (RoomAddress room, string? incarnation, string? epoch) = await AliceAndBob(gateway);
        await gateway.Command(room, "alice", "a1", "add", new AddRequest(9));
        await Reactivate(gateway, room);

        RenewReply renewed = await gateway.Renew(room, ("a1", "alice"), ("b1", "bob"));
        Assert.True(renewed.RoomExists);
        Assert.Equal(2, renewed.Snapshots.Count);
        Assert.All(renewed.Snapshots, s =>
        {
            Assert.Equal(incarnation, s.Snapshot.Incarnation);
            Assert.NotEqual(epoch, s.Snapshot.Epoch);
            Assert.Equal(9, FakeGateway.Read<CounterView>(s.Snapshot.View).Value);
            Assert.All(s.Snapshot.Members, m => Assert.NotEqual(PresenceStatus.Left, m.Status));
        });

        // Events flow again, in the new epoch, from a fresh sequence.
        int before = gateway.For("b1").Count;
        await gateway.Command(room, "alice", "a1", "add", new AddRequest(1));
        List<Delivered> bob = await gateway.WaitFor("b1", e => e.Count > before && e.Last().Type == "changed");
        Assert.Equal(renewed.Snapshots[0].Snapshot.Epoch, bob.Last().Epoch);
    }

    [Fact]
    public async Task After_a_restart_nobody_is_removed_before_a_fresh_grace_period_has_passed()
    {
        FakeGateway gateway = NewGateway();
        (RoomAddress room, string _, string _) = await AliceAndBob(gateway, "pquick");
        await Reactivate(gateway, room);

        // The room is active again but knows no connections: everyone is "reconnecting".
        RenewReply renewed = await gateway.Renew(room, ("a1", "alice"));
        Assert.Equal(PresenceStatus.Online, renewed.Snapshots[0].Snapshot.Members.Single(m => m.Player == "alice").Status);
        Assert.Equal(PresenceStatus.Reconnecting, renewed.Snapshots[0].Snapshot.Members.Single(m => m.Player == "bob").Status);

        // Bob's gateway never reattaches him, so after the grace period he is removed; alice stays.
        await gateway.WaitFor("a1", e => e.Any(x => x.Type == Wire.Types.Presence && x.Data.GetProperty("status").GetString() == "left"));
        for (int i = 0; i < 5; i++)
        {
            await gateway.Renew(room, ("a1", "alice"));
            await Task.Delay(100);
        }

        JsonElement members = FakeGateway.ReadJson((await gateway.Command(room, "alice", "a1", "members")).Data);
        Assert.Equal("alice", Assert.Single(members.EnumerateArray()).GetProperty("player").GetString());
    }

    [Fact]
    public async Task Deadlines_survive_a_restart()
    {
        FakeGateway gateway = NewGateway();
        (RoomAddress room, string _, string _) = await AliceAndBob(gateway);
        await gateway.Command(room, "alice", "a1", "schedule", new DelayRequest(1500));
        await Reactivate(gateway, room);
        await gateway.Renew(room, ("a1", "alice"), ("b1", "bob"));   // activates the room again; the deadline is re-armed

        List<Delivered> bob = await gateway.WaitFor("b1", e => e.Any(x => x.Type == "bumped"), timeoutMs: 8000);
        Assert.Equal(100, bob.Last(e => e.Type == "bumped").Data.GetProperty("value").GetInt32());
    }

    [Fact]
    public async Task A_deadline_whose_hook_throws_is_kept_and_tried_again()
    {
        FakeGateway gateway = NewGateway();
        (RoomAddress room, string _, string _) = await AliceAndBob(gateway);
        CounterRoomBase.DeadlineFailures[room.Id] = 1;
        try
        {
            await gateway.Command(room, "alice", "a1", "schedule", new DelayRequest(100));

            // The first attempt throws after changing the state and broadcasting; neither may be seen.
            await Task.Delay(600);
            Assert.DoesNotContain(gateway.For("b1"), e => e.Type == "bumped");
            Assert.Equal(0, FakeGateway.Read<int>((await gateway.Command(room, "alice", "a1", "add", new AddRequest(0))).Data));

            // The failed attempt did not remove the deadline from storage, so it also survives a restart.
            await Reactivate(gateway, room);
            await gateway.Renew(room, ("a1", "alice"), ("b1", "bob"));

            // The overdue deadline fires as soon as the room runs again, exactly once.
            int value = 0;
            for (int i = 0; i < 100 && value == 0; i++)
            {
                await Task.Delay(50);
                value = FakeGateway.Read<int>((await gateway.Command(room, "alice", "a1", "add", new AddRequest(0))).Data);
            }

            Assert.Equal(100, value);
            await Task.Delay(1500);
            Assert.Equal(100, FakeGateway.Read<int>((await gateway.Command(room, "alice", "a1", "add", new AddRequest(0))).Data));
        }
        finally
        {
            CounterRoomBase.DeadlineFailures.TryRemove(room.Id, out _);
        }
    }

    [Fact]
    public async Task A_failed_deadline_is_tried_again_without_a_restart()
    {
        FakeGateway gateway = NewGateway();
        (RoomAddress room, string _, string _) = await AliceAndBob(gateway);
        CounterRoomBase.DeadlineFailures[room.Id] = 1;
        try
        {
            await gateway.Command(room, "alice", "a1", "schedule", new DelayRequest(100));
            List<Delivered> bob = await gateway.WaitFor("b1", e => e.Any(x => x.Type == "bumped"), timeoutMs: 8000);
            Assert.Equal(100, bob.Single(e => e.Type == "bumped").Data.GetProperty("value").GetInt32());

            // It fired once: nothing is left to fire again.
            await Task.Delay(1500);
            Assert.Single(gateway.For("b1"), e => e.Type == "bumped");
        }
        finally
        {
            CounterRoomBase.DeadlineFailures.TryRemove(room.Id, out _);
        }
    }

    [Fact]
    public async Task An_in_memory_room_is_lost_when_it_restarts_and_a_persistent_one_is_deleted_when_closed()
    {
        FakeGateway gateway = NewGateway();
        RoomAddress memory = Rooms.New("counter");
        await gateway.Join(memory, "alice", "a1");
        await Reactivate(gateway, memory);
        Assert.False((await gateway.Renew(memory, ("a1", "alice"))).RoomExists);

        (RoomAddress room, string _, string _) = await AliceAndBob(gateway);
        Assert.True(SharedTestStorage.Contains("pcounter", room.Id));
        await gateway.Command(room, "alice", "a1", "close");
        Assert.False(SharedTestStorage.Contains("pcounter", room.Id));
        Assert.Equal(Wire.Codes.RoomNotFound, (await gateway.Join(room, "alice", "a1", create: false)).Code);
    }

    [Fact]
    public async Task Rejected_commands_do_not_write_to_storage()
    {
        FakeGateway gateway = NewGateway();
        (RoomAddress room, string _, string _) = await AliceAndBob(gateway);
        SharedTestStorage.FailWrites[room.Id] = true;   // any write would now fail the command
        try
        {
            RoomReply reply = await gateway.Command(room, "alice", "a1", "add-then-reject", new AddRequest(1));
            Assert.Equal("custom-code", reply.Code);
        }
        finally
        {
            SharedTestStorage.FailWrites.TryRemove(room.Id, out _);
        }
    }
}
