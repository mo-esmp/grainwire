﻿using GrainWire.Internal;
using GrainWire.Storage;
using Microsoft.Extensions.Logging.Abstractions;

namespace GrainWire.Tests;

/// <summary>
/// The commands a room remembers for retries, on their own: no cluster, no grain. The open block in the record, the
/// sealed blocks in a store, the index, and what the limits and failures let go.
/// </summary>
public class CommandDedupTests
{
    private const string Incarnation = "c1a0";
    private static readonly long s_start = new DateTimeOffset(2026, 12, 16, 12, 0, 0, TimeSpan.Zero).UtcTicks;

    /// <summary>A block store that counts what is asked of it and can be made to fail.</summary>
    private sealed class CountingBlocks : IBlockStore<DedupBlock>
    {
        public Dictionary<long, DedupBlock> Stored { get; } = [];
        public int Reads { get; private set; }
        public bool FailWrites { get; set; }
        public bool FailReads { get; set; }
        public bool FailDeletes { get; set; }

        public Task WriteAsync(long number, DedupBlock block)
        {
            if (FailWrites)
            {
                throw new IOException("Simulated storage failure.");
            }

            Stored[number] = block;
            return Task.CompletedTask;
        }

        public async Task<DedupBlock?> ReadAsync(long number)
        {
            await Task.Yield();
            Reads++;
            if (FailReads)
            {
                throw new IOException("Simulated storage failure.");
            }

            return Stored.GetValueOrDefault(number);
        }

        public Task DeleteAsync(long number)
        {
            if (FailDeletes)
            {
                throw new IOException("Simulated storage failure.");
            }

            Stored.Remove(number);
            return Task.CompletedTask;
        }
    }

    private sealed class Empty;

    private sealed class Fixture(int capacity = 16_384)
    {
        public CountingBlocks Blocks { get; } = new();
        public RoomRecord<Empty> Record { get; } = new() { Exists = true, Incarnation = Incarnation };
        public RoomOptions Options { get; } = new() { DedupCapacity = capacity };
        public long Now { get; set; } = s_start;
        public CommandDedupLog Log { get; private set; } = null!;

        public Fixture Activate()
        {
            Log = new CommandDedupLog(Blocks, Options, NullLogger.Instance);
            return this;
        }

        /// <summary>Remembers one command the way a commit does: remember, then seal and trim, then save.</summary>
        public async Task<bool> RememberAsync(string player, string commandId, byte[]? result = null)
        {
            if (!Record.Dedup.TryGetValue(player, out DedupLog? log))
            {
                Record.Dedup[player] = log = new DedupLog();
            }

            CommandDedup.Remember(log, commandId, result, Now);
            bool sealedOk = await Log.SealAndTrimAsync(Record, Now);
            Log.SealSettled();
            if (Record.DedupBlocks is { } index && CommandDedupLog.HasDropped(index))
            {
                await Log.DeleteDroppedAsync(index);
            }

            return sealedOk;
        }

        /// <summary>Remembers <paramref name="count"/> commands of one player, named with a prefix and their number.</summary>
        public async Task RememberManyAsync(string player, string prefix, int count)
        {
            for (int i = 0; i < count; i++)
            {
                Assert.True(await RememberAsync(player, $"{prefix}{i}"));
            }
        }

        /// <summary>Looks for a command the way a command does: the open block, then the sealed blocks.</summary>
        public async Task<(DedupLookup Lookup, byte[]? Result)> FindAsync(string player, string commandId)
        {
            if (Record.Dedup.TryGetValue(player, out DedupLog? log) && CommandDedup.TryFind(log, commandId, out byte[]? open))
            {
                return (DedupLookup.Found, open);
            }

            return Record.DedupBlocks is { } index
                ? await Log.FindAsync(index, Incarnation, player, commandId, Now)
                : (DedupLookup.NotFound, null);
        }
    }

    [Fact]
    public void A_remembered_command_is_found_with_its_result_and_one_without_a_result_is_found_without_one()
    {
        DedupLog log = new();
        CommandDedup.Remember(log, "a", [1, 2], s_start);
        CommandDedup.Remember(log, "b", null, s_start);

        Assert.True(CommandDedup.TryFind(log, "a", out byte[]? a));
        Assert.Equal([1, 2], a);
        Assert.True(CommandDedup.TryFind(log, "b", out byte[]? b));
        Assert.Null(b);
        Assert.False(CommandDedup.TryFind(log, "c", out _));
        Assert.Single(log.Results!);
    }

    [Fact]
    public async Task The_open_block_is_sealed_at_128_commands_of_the_whole_room_and_the_record_keeps_only_the_index()
    {
        Fixture fixture = new Fixture().Activate();
        await fixture.RememberManyAsync("alice", "a", 100);
        await fixture.RememberManyAsync("bob", "b", 27);
        Assert.Empty(fixture.Blocks.Stored);
        Assert.Equal(127, fixture.Record.Dedup.Values.Sum(l => l.CommandIds.Count));

        Assert.True(await fixture.RememberAsync("carol", "c0"));

        Assert.Empty(fixture.Record.Dedup);
        DedupBlock block = Assert.Single(fixture.Blocks.Stored).Value;
        Assert.Equal(Incarnation, block.Incarnation);
        Assert.Equal(["alice", "bob", "carol"], block.Entries.Keys.Order());
        DedupIndex index = fixture.Record.DedupBlocks!;
        Assert.Equal([128], index.Counts);
        Assert.Equal([block.Seal], index.Seals);
        Assert.Equal(1, index.NextBlock);
        Assert.Equal(0, index.FirstIndexed);
    }

    [Fact]
    public async Task The_open_block_is_sealed_at_16_KiB_of_results()
    {
        // 6,000 bytes are 8,000 in base64: the third result crosses 16 KiB.
        Fixture fixture = new Fixture().Activate();
        await fixture.RememberAsync("alice", "a0", new byte[6000]);
        await fixture.RememberAsync("alice", "a1", new byte[6000]);
        Assert.Empty(fixture.Blocks.Stored);

        await fixture.RememberAsync("alice", "a2", new byte[6000]);
        Assert.Single(fixture.Blocks.Stored);
        Assert.Equal([3], fixture.Record.DedupBlocks!.Counts);
    }

    [Fact]
    public async Task A_new_activation_reads_every_block_once_at_its_first_look_and_a_result_once_more()
    {
        Fixture fixture = new Fixture().Activate();
        for (int i = 0; i < 3 * CommandDedupLog.BlockCommands; i++)
        {
            await fixture.RememberAsync("alice", $"a{i}", i % 2 == 0 ? [(byte)i] : null);
        }

        Assert.Equal(3, fixture.Blocks.Stored.Count);
        fixture.Activate();

        // The first look reads the three blocks. An id whose command returned nothing needs nothing more.
        (DedupLookup lookup, byte[]? result) = await fixture.FindAsync("alice", "a1");
        Assert.Equal(DedupLookup.Found, lookup);
        Assert.Null(result);
        Assert.Equal(3, fixture.Blocks.Reads);

        // An id whose command returned a result reads its block again for it, once.
        (lookup, result) = await fixture.FindAsync("alice", "a130");
        Assert.Equal(DedupLookup.Found, lookup);
        Assert.Equal([130], result);
        Assert.Equal(4, fixture.Blocks.Reads);
        Assert.Equal([132], (await fixture.FindAsync("alice", "a132")).Result);
        Assert.Equal(4, fixture.Blocks.Reads);

        // A new id, or the same id from another player, is not a retry.
        Assert.Equal(DedupLookup.NotFound, (await fixture.FindAsync("alice", "new")).Lookup);
        Assert.Equal(DedupLookup.NotFound, (await fixture.FindAsync("bob", "a1")).Lookup);
        Assert.Equal(4, fixture.Blocks.Reads);
    }

    [Fact]
    public async Task Blocks_sealed_after_the_first_look_are_found_without_reading_them()
    {
        Fixture fixture = new Fixture().Activate();
        await fixture.RememberManyAsync("alice", "a", CommandDedupLog.BlockCommands);
        fixture.Activate();
        Assert.Equal(DedupLookup.Found, (await fixture.FindAsync("alice", "a0")).Lookup);
        Assert.Equal(1, fixture.Blocks.Reads);

        await fixture.RememberManyAsync("alice", "b", CommandDedupLog.BlockCommands);
        Assert.Equal(2, fixture.Blocks.Stored.Count);
        Assert.Equal(DedupLookup.Found, (await fixture.FindAsync("alice", "b0")).Lookup);
        Assert.Equal(1, fixture.Blocks.Reads);
    }

    [Fact]
    public async Task A_block_leaves_the_index_once_its_newest_command_has_aged_out_and_not_before()
    {
        TimeSpan window = new RoomOptions().DedupWindow;
        Fixture fixture = new Fixture().Activate();

        // Block 0 is sealed now. Block 1 holds a command from now and one from five minutes on.
        await fixture.RememberManyAsync("alice", "a", CommandDedupLog.BlockCommands);
        await fixture.RememberManyAsync("alice", "b", CommandDedupLog.BlockCommands - 1);
        fixture.Now = s_start + TimeSpan.FromMinutes(5).Ticks;
        await fixture.RememberAsync("alice", "b-late");
        Assert.Equal(2, fixture.Blocks.Stored.Count);

        // Just past the window, block 0 goes at the next commit; block 1 has a command inside it and stays, whole.
        fixture.Now = s_start + window.Ticks + 1;
        await fixture.RememberAsync("alice", "c0");

        Assert.Equal([1L], fixture.Blocks.Stored.Keys);
        Assert.Equal(1, fixture.Record.DedupBlocks!.FirstIndexed);
        Assert.Equal(1, fixture.Record.DedupBlocks.StoredFrom);
        Assert.Equal(DedupLookup.NotFound, (await fixture.FindAsync("alice", "a0")).Lookup);
        Assert.Equal(DedupLookup.Found, (await fixture.FindAsync("alice", "b0")).Lookup);

        // A new activation does not read a block that has aged out, before a commit lets it go.
        fixture.Now = s_start + TimeSpan.FromMinutes(5).Ticks + window.Ticks + 1;
        fixture.Activate();
        int reads = fixture.Blocks.Reads;
        Assert.Equal(DedupLookup.NotFound, (await fixture.FindAsync("alice", "b0")).Lookup);
        Assert.Equal(reads, fixture.Blocks.Reads);
    }

    [Fact]
    public async Task Past_the_capacity_the_oldest_blocks_leave_the_index_and_are_deleted()
    {
        Fixture fixture = new Fixture(capacity: 2 * CommandDedupLog.BlockCommands).Activate();
        await fixture.RememberManyAsync("alice", "a", 3 * CommandDedupLog.BlockCommands);

        Assert.Equal([1L, 2L], fixture.Blocks.Stored.Keys.Order());
        Assert.Equal(2, fixture.Record.DedupBlocks!.Seals.Count);
        Assert.Equal(DedupLookup.NotFound, (await fixture.FindAsync("alice", "a0")).Lookup);
        Assert.Equal(DedupLookup.Found, (await fixture.FindAsync("alice", $"a{CommandDedupLog.BlockCommands}")).Lookup);

        // The capacity is rounded up to whole blocks, and is at least one.
        Assert.Equal(1, new CommandDedupLog(new CountingBlocks(), new RoomOptions { DedupCapacity = 1 }, NullLogger.Instance).MaxBlocks);
        Assert.Equal(128, new CommandDedupLog(new CountingBlocks(), new RoomOptions(), NullLogger.Instance).MaxBlocks);
    }

    [Fact]
    public async Task A_block_that_cannot_be_stored_leaves_its_commands_in_the_record_up_to_four_blocks_worth()
    {
        Fixture fixture = new Fixture().Activate();
        fixture.Blocks.FailWrites = true;
        int limit = CommandDedupLog.MaxUnsealedBlocks * CommandDedupLog.BlockCommands;
        for (int i = 0; i < limit - 1; i++)
        {
            Assert.True(await fixture.RememberAsync("alice", $"a{i}"));
        }

        Assert.Null(fixture.Record.DedupBlocks);
        Assert.Equal(limit - 1, fixture.Record.Dedup["alice"].CommandIds.Count);

        // At four blocks' worth the command fails: the caller does not save the record.
        Assert.False(await fixture.RememberAsync("alice", "fails"));

        // Once storage takes blocks again, all of it is sealed as one block.
        fixture.Blocks.FailWrites = false;
        fixture.Record.Dedup["alice"].CommandIds.RemoveAt(limit - 1);
        fixture.Record.Dedup["alice"].At.RemoveAt(limit - 1);
        Assert.True(await fixture.RememberAsync("alice", "next"));
        Assert.Equal([limit], fixture.Record.DedupBlocks!.Counts);
        Assert.Empty(fixture.Record.Dedup);
    }

    [Fact]
    public async Task A_block_that_cannot_be_read_makes_the_look_unavailable_until_it_can_be()
    {
        Fixture fixture = new Fixture().Activate();
        await fixture.RememberManyAsync("alice", "a", CommandDedupLog.BlockCommands);
        fixture.Activate();

        fixture.Blocks.FailReads = true;
        Assert.Equal(DedupLookup.Unavailable, (await fixture.FindAsync("alice", "a0")).Lookup);
        Assert.Equal(DedupLookup.Unavailable, (await fixture.FindAsync("alice", "new")).Lookup);

        fixture.Blocks.FailReads = false;
        Assert.Equal(DedupLookup.Found, (await fixture.FindAsync("alice", "a0")).Lookup);
        Assert.Equal(DedupLookup.NotFound, (await fixture.FindAsync("alice", "new")).Lookup);
    }

    [Fact]
    public async Task A_result_whose_block_cannot_be_read_is_unavailable_and_is_found_once_it_can_be()
    {
        Fixture fixture = new Fixture().Activate();
        await fixture.RememberAsync("alice", "a0", [7]);
        await fixture.RememberManyAsync("alice", "x", CommandDedupLog.BlockCommands - 1);
        await fixture.RememberManyAsync("alice", "b", CommandDedupLog.BlockCommands);
        fixture.Activate();
        Assert.Equal(DedupLookup.Found, (await fixture.FindAsync("alice", "b0")).Lookup);

        fixture.Blocks.FailReads = true;
        Assert.Equal(DedupLookup.Unavailable, (await fixture.FindAsync("alice", "a0")).Lookup);
        fixture.Blocks.FailReads = false;
        (DedupLookup lookup, byte[]? result) = await fixture.FindAsync("alice", "a0");
        Assert.Equal(DedupLookup.Found, lookup);
        Assert.Equal([7], result);
    }

    [Fact]
    public async Task A_missing_block_or_one_sealed_by_something_else_is_forgotten_and_the_others_are_still_found()
    {
        Fixture fixture = new Fixture().Activate();
        await fixture.RememberManyAsync("alice", "a", CommandDedupLog.BlockCommands);
        await fixture.RememberManyAsync("alice", "b", CommandDedupLog.BlockCommands);
        await fixture.RememberManyAsync("alice", "c", CommandDedupLog.BlockCommands);
        await fixture.RememberManyAsync("alice", "d", CommandDedupLog.BlockCommands);

        // Block 0 is lost; block 1 is one an earlier room with this id left; block 2 has another seal.
        fixture.Blocks.Stored.Remove(0);
        fixture.Blocks.Stored[1] = new DedupBlock { Incarnation = "earlier", Seal = fixture.Record.DedupBlocks!.Seals[1], Entries = fixture.Blocks.Stored[1].Entries };
        fixture.Blocks.Stored[2] = new DedupBlock { Incarnation = Incarnation, Seal = 42, Entries = fixture.Blocks.Stored[2].Entries };
        fixture.Activate();

        Assert.Equal(DedupLookup.NotFound, (await fixture.FindAsync("alice", "a0")).Lookup);
        Assert.Equal(DedupLookup.NotFound, (await fixture.FindAsync("alice", "b0")).Lookup);
        Assert.Equal(DedupLookup.NotFound, (await fixture.FindAsync("alice", "c0")).Lookup);
        Assert.Equal(DedupLookup.Found, (await fixture.FindAsync("alice", "d0")).Lookup);
    }

    [Fact]
    public async Task A_block_lost_after_the_first_look_is_forgotten_when_a_result_is_read_from_it()
    {
        Fixture fixture = new Fixture().Activate();
        await fixture.RememberAsync("alice", "a0", [7]);
        await fixture.RememberManyAsync("alice", "x", CommandDedupLog.BlockCommands - 1);
        await fixture.RememberManyAsync("alice", "b", CommandDedupLog.BlockCommands);
        fixture.Activate();
        Assert.Equal(DedupLookup.Found, (await fixture.FindAsync("alice", "x1")).Lookup);

        fixture.Blocks.Stored.Remove(0);
        Assert.Equal(DedupLookup.NotFound, (await fixture.FindAsync("alice", "a0")).Lookup);
        Assert.Equal(DedupLookup.NotFound, (await fixture.FindAsync("alice", "x1")).Lookup);
        Assert.Equal(DedupLookup.Found, (await fixture.FindAsync("alice", "b0")).Lookup);
    }

    [Fact]
    public async Task After_a_failed_save_a_block_the_saved_record_does_not_name_is_deleted_and_one_it_names_is_kept()
    {
        Fixture fixture = new Fixture().Activate();
        await fixture.RememberManyAsync("alice", "a", CommandDedupLog.BlockCommands);
        DedupIndex before = Copy(fixture.Record.DedupBlocks!);

        // A commit seals block 1, and its save fails. The record in storage is the one from before: block 1 goes.
        await fixture.RememberManyAsync("alice", "b", CommandDedupLog.BlockCommands - 1);
        CommandDedup.Remember(fixture.Record.Dedup["alice"], "b-last", null, fixture.Now);
        Assert.True(await fixture.Log.SealAndTrimAsync(fixture.Record, fixture.Now));
        Assert.Equal(2, fixture.Blocks.Stored.Count);
        await fixture.Log.AfterFailedSaveAsync(before, reloaded: true);
        Assert.Equal([0L], fixture.Blocks.Stored.Keys);

        // The room reloaded the record from before. Then the same again, but the save had happened before it
        // reported a failure: the saved record names block 1.
        fixture.Record.DedupBlocks = before;
        fixture.Record.Dedup = [];
        await fixture.RememberManyAsync("alice", "c", CommandDedupLog.BlockCommands - 1);
        CommandDedup.Remember(fixture.Record.Dedup["alice"], "c-last", null, fixture.Now);
        Assert.True(await fixture.Log.SealAndTrimAsync(fixture.Record, fixture.Now));
        await fixture.Log.AfterFailedSaveAsync(Copy(fixture.Record.DedupBlocks!), reloaded: true);
        Assert.Equal([0L, 1L], fixture.Blocks.Stored.Keys.Order());
        Assert.Equal(DedupLookup.Found, (await fixture.FindAsync("alice", "c-last")).Lookup);
    }

    [Fact]
    public async Task Closing_deletes_every_block_up_to_the_next_number_and_a_failed_delete_is_tried_again_later()
    {
        Fixture fixture = new Fixture(capacity: CommandDedupLog.BlockCommands).Activate();
        await fixture.RememberManyAsync("alice", "a", CommandDedupLog.BlockCommands);
        fixture.Blocks.FailDeletes = true;
        await fixture.RememberManyAsync("alice", "b", CommandDedupLog.BlockCommands);

        // Block 0 left the index; its delete failed, so it is still reachable.
        DedupIndex index = fixture.Record.DedupBlocks!;
        Assert.Equal(0, index.StoredFrom);
        Assert.Equal(1, index.FirstIndexed);
        Assert.Equal(2, fixture.Blocks.Stored.Count);

        // A block a failed save left behind under the next number goes too.
        fixture.Blocks.Stored[index.NextBlock] = new DedupBlock();
        fixture.Blocks.FailDeletes = false;
        await fixture.Log.DeleteAllAsync(index);
        Assert.Empty(fixture.Blocks.Stored);
    }

    private static DedupIndex Copy(DedupIndex index) => new()
    {
        Seals = [.. index.Seals], Counts = [.. index.Counts], NewestAt = [.. index.NewestAt],
        NextBlock = index.NextBlock, StoredFrom = index.StoredFrom,
    };
}
