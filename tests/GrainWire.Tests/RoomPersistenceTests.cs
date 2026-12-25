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

    // Every commit writes the whole record, and the room's newest remembered commands are in it: the open block of ids,
    // up to 128, and the open chunk of results. At 245 bytes a command, a room whose member sent 25 commands a second
    // wrote 370 KB on every command by its 60th second; in a log per player, 127 senders cost seven times one. Whatever
    // the number of commands and of senders, what a commit writes for them stays under a fixed size.
    [Theory]
    [InlineData(1)]
    [InlineData(150)]
    public async Task What_the_record_carries_for_remembered_commands_stays_under_a_fixed_size_with_one_sender_or_many(int senders)
    {
        FakeGateway gateway = NewGateway();
        (RoomAddress room, string? incarnation, string _) = await AliceAndBob(gateway);
        for (int i = 0; i < senders; i++)
        {
            Assert.Equal(ReplyStatus.Ok, (await gateway.Join(room, $"p{i}", $"c{i}", create: false)).Status);
        }

        SharedTestStorage.ProviderFormatWrites[room.Id] = null;
        try
        {
            int largest = 0;
            int commands = (4 * CommandDedupLog.BlockCommands) + 60;
            List<(string Player, string Id)> sent = [];
            for (int i = 0; i < commands; i++)
            {
                // A new sender for every command, in turn; ids of 32 characters, as the clients make them.
                string player = $"p{i % senders}";
                sent.Add((player, await SendCommandAsync(gateway, room, incarnation, "touch", null, player, $"c{i % senders}")));
                largest = Math.Max(largest, SharedTestStorage.ProviderFormatWrites[room.Id]!.DedupBytes);
            }

            // 128 ids of 32 characters with their times and senders, and an index of four blocks. Many senders add only
            // their keys, each once: 128 short keys of at most 8 bytes with their quotes. (In a log per player, 127
            // senders cost seven times one.)
            int bound = (9 * 1024) + (senders > 1 ? CommandDedupLog.BlockCommands * 8 : 0);
            Assert.True(largest <= bound, $"With {senders} senders the record carried {largest} bytes for remembered commands; the bound is {bound}.");
            Assert.Equal(4, SharedTestStorage.DedupBlockCount("pcounter", room.Id));
            Assert.Equal(60, SharedTestStorage.ProviderFormatWrites[room.Id]!.Record.Dedup.Count);

            // The first of them is in the oldest block. After a restart its retry still gets its first outcome.
            await Reactivate(gateway, room);
            RoomReply retried = await gateway.Command(room, sent[0].Player, "c0", "touch", commandId: sent[0].Id, incarnation: incarnation);
            Assert.Equal(ReplyStatus.Ok, retried.Status);
        }
        finally
        {
            SharedTestStorage.ProviderFormatWrites.TryRemove(room.Id, out _);
        }
    }

    // Results are sealed into chunks of their own at 16 KiB, so a room whose handlers return results carries at most
    // that much more, however many it remembers; and its oldest result is still returned after a restart.
    [Fact]
    public async Task What_the_record_carries_for_remembered_results_stays_under_a_fixed_size()
    {
        FakeGateway gateway = NewGateway();
        (RoomAddress room, string? incarnation, string _) = await AliceAndBob(gateway);
        SharedTestStorage.ProviderFormatWrites[room.Id] = null;
        try
        {
            int largest = 0;
            List<string> sent = [];
            for (int i = 0; i < 300; i++)
            {
                sent.Add(await SendCommandAsync(gateway, room, incarnation, "blob", new BlobRequest(1000)));
                largest = Math.Max(largest, SharedTestStorage.ProviderFormatWrites[room.Id]!.DedupBytes);
            }

            // The ids as above, and 16 KiB of results in base64.
            int bound = (9 * 1024) + (CommandDedupLog.ChunkResultBytes * 4 / 3) + 1024;
            Assert.True(largest <= bound, $"The record carried {largest} bytes for remembered commands with results; the bound is {bound}.");
            Assert.True(SharedTestStorage.DedupChunkCount("pcounter", room.Id) >= 17);

            await Reactivate(gateway, room);
            RoomReply retried = await gateway.Command(room, "alice", "a1", "blob", new BlobRequest(1000), commandId: sent[0], incarnation: incarnation);
            Assert.Equal(1000, FakeGateway.Read<string>(retried.Data).Length);
            Assert.Equal(300, FakeGateway.Read<int>((await gateway.Command(room, "alice", "a1", "add", new AddRequest(0))).Data));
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
    public async Task Blocks_of_remembered_commands_that_cannot_be_stored_leave_them_in_the_record_up_to_a_ceiling_and_are_sealed_when_storage_is_back()
    {
        FakeGateway gateway = NewGateway();
        (RoomAddress room, string? incarnation, string _) = await AliceAndBob(gateway);
        string first = await SendCommandAsync(gateway, room, incarnation, "add", new AddRequest(1));
        SharedTestStorage.FailDedupBlockWrites[room.Id] = true;
        try
        {
            // Blocks cannot be stored, and commands still commit up to four blocks' worth; the next one fails.
            for (int i = 1; i < CommandDedupLog.MaxUnsealedBlocks * CommandDedupLog.BlockCommands; i++)
            {
                await SendCommandAsync(gateway, room, incarnation, "touch", null);
            }

            Assert.Equal(0, SharedTestStorage.DedupBlockCount("pcounter", room.Id));
            RoomReply refused = await gateway.Command(room, "alice", "a1", "touch", commandId: "past-the-ceiling", incarnation: incarnation);
            Assert.Equal(Wire.Codes.NotCommitted, refused.Code);
        }
        finally
        {
            SharedTestStorage.FailDedupBlockWrites.TryRemove(room.Id, out _);
        }

        // Storage is back: the backlog goes as four blocks of the usual size.
        await SendCommandAsync(gateway, room, incarnation, "touch", null);
        Assert.Equal(4, SharedTestStorage.DedupBlockCount("pcounter", room.Id));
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
        for (int i = 0; i < CommandDedupLog.BlockCommands - 1; i++)
        {
            await SendCommandAsync(gateway, room, incarnation, "touch", null);
        }

        // The block is full, and the next command seals it first. The block is stored, then the record that names it
        // is refused.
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
        for (int i = 0; i < CommandDedupLog.BlockCommands; i++)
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

        // After a failed read the room waits a second before it reads again, however many commands arrive.
        Assert.Equal(Wire.Codes.Unavailable, (await gateway.Command(room, "alice", "a1", "add", new AddRequest(1), commandId: first, incarnation: incarnation)).Code);
        await Task.Delay(CommandDedupLog.FirstReadDelay + TimeSpan.FromMilliseconds(200));

        // Nothing ran meanwhile, and once the blocks can be read the retry gets its first outcome.
        RoomReply retried = await gateway.Command(room, "alice", "a1", "add", new AddRequest(1), commandId: first, incarnation: incarnation);
        Assert.Equal(1, FakeGateway.Read<int>(retried.Data));
        Assert.Equal(1, FakeGateway.Read<int>((await gateway.Command(room, "alice", "a1", "add", new AddRequest(0))).Data));
    }

    // Only a store that has lost data gets here. Any id could have been in the block, so neither a retry nor a new
    // command runs until it ages out; the room says so to the clients, which retry and then report the outcome unknown.
    [Fact]
    public async Task While_a_block_of_remembered_commands_is_lost_no_command_runs_and_its_block_is_not_read_again()
    {
        FakeGateway gateway = NewGateway();
        (RoomAddress room, string? incarnation, string _) = await AliceAndBob(gateway);
        string first = await SendCommandAsync(gateway, room, incarnation, "add", new AddRequest(1));
        await SealAsync(gateway, room, incarnation);
        await Reactivate(gateway, room);
        Assert.NotNull(SharedTestStorage.LoseDedupBlock("pcounter", room.Id, 0));
        SharedTestStorage.DedupBlockReads.TryRemove(room.Id, out _);

        RoomReply retry = await gateway.Command(room, "alice", "a1", "add", new AddRequest(1), commandId: first, incarnation: incarnation);
        Assert.Equal(Wire.Codes.Unavailable, retry.Code);
        RoomReply fresh = await gateway.Command(room, "alice", "a1", "add", new AddRequest(1), commandId: "fresh", incarnation: incarnation);
        Assert.Equal(Wire.Codes.Unavailable, fresh.Code);
        Assert.Equal(1, SharedTestStorage.DedupBlockReads[room.Id]);

        // Commands without an id are not looked for, and nothing ran meanwhile.
        Assert.Equal(1, FakeGateway.Read<int>((await gateway.Command(room, "alice", "a1", "add", new AddRequest(0))).Data));
    }

    // A chunk of results lost: the retries of its results are unavailable; every other command goes on.
    [Fact]
    public async Task When_a_chunk_of_results_is_lost_only_the_retries_of_its_results_are_unavailable()
    {
        FakeGateway gateway = NewGateway();
        (RoomAddress room, string? incarnation, string _) = await AliceAndBob(gateway);
        string first = await SendCommandAsync(gateway, room, incarnation, "blob", new BlobRequest(10_000));
        string second = await SendCommandAsync(gateway, room, incarnation, "blob", new BlobRequest(10_000));
        string touched = await SendCommandAsync(gateway, room, incarnation, "touch", null);
        Assert.Equal(1, SharedTestStorage.DedupChunkCount("pcounter", room.Id));
        await Reactivate(gateway, room);
        SharedTestStorage.LoseDedupChunks("pcounter", room.Id);

        Assert.Equal(Wire.Codes.Unavailable, (await gateway.Command(room, "alice", "a1", "blob", new BlobRequest(10_000), commandId: first, incarnation: incarnation)).Code);
        Assert.Equal(10_000, FakeGateway.Read<string>((await gateway.Command(room, "alice", "a1", "blob", new BlobRequest(10_000), commandId: second, incarnation: incarnation)).Data).Length);
        Assert.Equal(ReplyStatus.Ok, (await gateway.Command(room, "alice", "a1", "touch", commandId: touched, incarnation: incarnation)).Status);
        Assert.Equal(2, FakeGateway.Read<int>((await gateway.Command(room, "alice", "a1", "add", new AddRequest(0))).Data));
    }

    // At the cap, a commit that seals one block more trims the oldest. When its save fails, the record in storage still
    // names the oldest block, and a retry of a command in it must not run.
    [Fact]
    public async Task A_failed_save_at_the_cap_does_not_forget_the_oldest_block()
    {
        FakeGateway gateway = NewGateway();
        (RoomAddress room, string? incarnation, string _) = await AliceAndBob(gateway, "pcounter-small-dedup");
        string first = await SendCommandAsync(gateway, room, incarnation, "add", new AddRequest(1));
        await SealAsync(gateway, room, incarnation);
        await SealAsync(gateway, room, incarnation);
        Assert.Equal(2, SharedTestStorage.DedupBlockCount("pcounter-small-dedup", room.Id));

        // The open block holds one command; 127 more fill it, and the next command seals a third block.
        for (int i = 0; i < CommandDedupLog.BlockCommands - 1; i++)
        {
            await SendCommandAsync(gateway, room, incarnation, "touch", null);
        }

        SharedTestStorage.FailRecordWrites[room.Id] = true;
        try
        {
            RoomReply failed = await gateway.Command(room, "alice", "a1", "touch", commandId: "seals-and-trims", incarnation: incarnation);
            Assert.Equal(Wire.Codes.NotCommitted, failed.Code);
        }
        finally
        {
            SharedTestStorage.FailRecordWrites.TryRemove(room.Id, out _);
        }

        RoomReply retried = await gateway.Command(room, "alice", "a1", "add", new AddRequest(1), commandId: first, incarnation: incarnation);
        Assert.Equal(1, FakeGateway.Read<int>(retried.Data));
        Assert.Equal(1, FakeGateway.Read<int>((await gateway.Command(room, "alice", "a1", "add", new AddRequest(0))).Data));
    }

    // A delete that keeps failing holds back no other, and what is left for a close stays bounded.
    [Fact]
    public async Task Deletes_that_keep_failing_do_not_hold_back_the_others_and_a_close_makes_a_bounded_number_of_them()
    {
        FakeGateway gateway = NewGateway();
        (RoomAddress room, string? incarnation, string _) = await AliceAndBob(gateway, "pcounter-small-dedup");
        SharedTestStorage.FailDedupDeletes[room.Id] = true;
        try
        {
            for (int i = 0; i < 25; i++)
            {
                await SealAsync(gateway, room, incarnation);
            }
        }
        finally
        {
            SharedTestStorage.FailDedupDeletes.TryRemove(room.Id, out _);
        }

        // 24 blocks were sealed and 22 left the index of 2. Each delete was tried; the oldest 6 were given up on, and the
        // newest 16 wait for their retry. Once deletes go through, the next commits make them and the new one.
        Assert.Equal(24, SharedTestStorage.DedupBlockCount("pcounter-small-dedup", room.Id));
        await SealAsync(gateway, room, incarnation);
        Assert.Equal(6 + 2, SharedTestStorage.DedupBlockCount("pcounter-small-dedup", room.Id));

        // The close deletes the two blocks indexed; it also looks under the number the next block would get, and the
        // first chunk's, and finds nothing there to clear.
        SharedTestStorage.DedupDeletes.TryRemove(room.Id, out _);
        Assert.Equal(ReplyStatus.Ok, (await gateway.Command(room, "alice", "a1", "close")).Status);
        Assert.Equal(2, SharedTestStorage.DedupDeletes[room.Id]);
        Assert.Equal(6, SharedTestStorage.DedupBlockCount("pcounter-small-dedup", room.Id));
    }

    [Fact]
    public async Task Closing_the_room_deletes_its_blocks_of_remembered_commands()
    {
        FakeGateway gateway = NewGateway();
        (RoomAddress room, string? incarnation, string _) = await AliceAndBob(gateway);
        await SendCommandAsync(gateway, room, incarnation, "blob", new BlobRequest(10_000));
        await SealAsync(gateway, room, incarnation);
        await SendCommandAsync(gateway, room, incarnation, "blob", new BlobRequest(10_000));
        Assert.Equal(1, SharedTestStorage.DedupBlockCount("pcounter", room.Id));
        Assert.Equal(1, SharedTestStorage.DedupChunkCount("pcounter", room.Id));

        Assert.Equal(ReplyStatus.Ok, (await gateway.Command(room, "alice", "a1", "close")).Status);
        Assert.Equal(0, SharedTestStorage.DedupBlockCount("pcounter", room.Id));
        Assert.Equal(0, SharedTestStorage.DedupChunkCount("pcounter", room.Id));
        Assert.False(SharedTestStorage.Contains("pcounter", room.Id));
    }

    // Sends one command with a fresh command id, as the clients make them, and returns the id.
    private static async Task<string> SendCommandAsync(FakeGateway gateway, RoomAddress room, string? incarnation, string type, object? payload, string player = "alice", string clientId = "a1")
    {
        string commandId = Guid.NewGuid().ToString("N");
        RoomReply reply = await gateway.Command(room, player, clientId, type, payload, commandId: commandId, incarnation: incarnation);
        Assert.Equal(ReplyStatus.Ok, reply.Status);
        return commandId;
    }

    // Sends a block's worth of alice's commands, which seals the open block when it holds a command or more.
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

    // The room knows no connection after a restart, so this disconnect is of one it has never heard of.
    [Fact]
    public async Task After_a_restart_a_lease_renewal_does_not_attach_a_connection_whose_disconnect_came_first()
    {
        FakeGateway gateway = NewGateway();
        (RoomAddress room, string _, string _) = await AliceAndBob(gateway);
        await Reactivate(gateway, room);

        await gateway.Detach(room, "b1");
        RenewReply renewed = await gateway.Renew(room, ("a1", "alice"), ("b1", "bob"));
        ConnectionSnapshot alice = Assert.Single(renewed.Snapshots);
        Assert.Equal("a1", alice.Connection.ClientId);
        Assert.Equal(PresenceStatus.Reconnecting, alice.Snapshot.Members.Single(m => m.Player == "bob").Status);
    }

    [Fact]
    public async Task After_a_restart_nobody_is_removed_before_a_fresh_grace_period_has_passed()
    {
        FakeGateway gateway = NewGateway();
        (RoomAddress room, string _, string _) = await AliceAndBob(gateway, "pshort-grace");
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

        // It throws until the room has been restarted, however long the first part of the test takes.
        CounterRoomBase.DeadlineFailures[room.Id] = int.MaxValue;
        try
        {
            await gateway.Command(room, "alice", "a1", "schedule", new DelayRequest(100));

            // The first attempt throws after changing the state and broadcasting; neither may be seen.
            for (int i = 0; i < 200 && CounterRoomBase.DeadlineFailures[room.Id] == int.MaxValue; i++)
            {
                await Task.Delay(50);
            }

            Assert.NotEqual(int.MaxValue, CounterRoomBase.DeadlineFailures[room.Id]);
            Assert.DoesNotContain(gateway.For("b1"), e => e.Type == "bumped");
            Assert.Equal(0, FakeGateway.Read<int>((await gateway.Command(room, "alice", "a1", "add", new AddRequest(0))).Data));

            // The failed attempt did not remove the deadline from storage, so it also survives a restart.
            await Reactivate(gateway, room);
            CounterRoomBase.DeadlineFailures[room.Id] = 0;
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
