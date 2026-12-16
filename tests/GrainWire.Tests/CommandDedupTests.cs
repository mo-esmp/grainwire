using System.Text.Json;
using GrainWire.Internal;
using GrainWire.Storage;
using Microsoft.Extensions.Logging.Abstractions;

namespace GrainWire.Tests;

/// <summary>
/// The commands a room remembers for retries, on their own: no cluster, no grain. The open block of ids and the open
/// chunk of results in the record, the sealed ones in stores, the indexes, and what the limits and failures do.
/// </summary>
public class CommandDedupTests
{
    private const string Incarnation = "c1a0";
    private const int Block = CommandDedupLog.BlockCommands;
    private static readonly long s_start = new DateTimeOffset(2026, 12, 16, 12, 0, 0, TimeSpan.Zero).UtcTicks;

    /// <summary>A block store that counts what is asked of it and can be made to fail.</summary>
    private sealed class CountingStore<TBlock> : IBlockStore<TBlock> where TBlock : class
    {
        private int _reads;

        public Dictionary<long, TBlock> Stored { get; } = [];
        public int Reads => _reads;
        public int Deletes { get; private set; }
        public bool FailWrites { get; set; }
        public bool FailReads { get; set; }
        public bool FailDeletes { get; set; }

        /// <summary>Runs while a read is pending, before it completes or fails.</summary>
        public Action? DuringRead { get; set; }

        public Task WriteAsync(long number, TBlock block)
        {
            if (FailWrites)
            {
                throw new IOException("Simulated storage failure.");
            }

            Stored[number] = block;
            return Task.CompletedTask;
        }

        public async Task<TBlock?> ReadAsync(long number)
        {
            // Reads run concurrently, off the caller's turn.
            await Task.Yield();
            Interlocked.Increment(ref _reads);
            DuringRead?.Invoke();
            if (FailReads)
            {
                throw new IOException("Simulated storage failure.");
            }

            return Stored.GetValueOrDefault(number);
        }

        public Task DeleteAsync(long number)
        {
            Deletes++;
            if (FailDeletes)
            {
                throw new IOException("Simulated storage failure.");
            }

            Stored.Remove(number);
            return Task.CompletedTask;
        }
    }

    public sealed class Empty;

    /// <summary>A clock the test sets.</summary>
    private sealed class Clock : TimeProvider
    {
        public long Ticks { get; set; } = s_start;

        public override DateTimeOffset GetUtcNow() => new(Ticks, TimeSpan.Zero);
    }

    private sealed class Fixture(int capacity = 16_384)
    {
        public CountingStore<DedupBlock> Blocks { get; } = new();
        public CountingStore<DedupResultChunk> Chunks { get; } = new();
        public RoomRecord<Empty> Record { get; set; } = new() { Exists = true, Incarnation = Incarnation };
        public RoomOptions Options { get; } = new() { DedupCapacity = capacity };
        public Clock Clock { get; } = new();
        public long Now { get => Clock.Ticks; set => Clock.Ticks = value; }
        public CommandDedupLog Log { get; private set; } = null!;

        public Fixture Activate()
        {
            Log = new CommandDedupLog(Blocks, Chunks, Options, Clock, NullLogger.Instance);
            return this;
        }

        /// <summary>Remembers one command the way a commit does: seal and add, then save, then delete what left.</summary>
        public async Task<bool> RememberAsync(string player, string commandId, byte[]? result = null)
        {
            if (!await Log.SealAndAddAsync(Record, new DedupEntry(player, commandId, result), Now))
            {
                return false;
            }

            Log.Saved(Record.DedupBlocks);
            if (Record.DedupBlocks is { } index && CommandDedupLog.HasDropped(index))
            {
                await Log.DeleteDroppedAsync(index);
            }

            return true;
        }

        /// <summary>Remembers <paramref name="count"/> commands, named with a prefix and their number.</summary>
        public async Task RememberManyAsync(string prefix, int count, string? player = null)
        {
            for (int i = 0; i < count; i++)
            {
                Assert.True(await RememberAsync(player ?? "alice", $"{prefix}{i}"));
            }
        }

        public async Task<(DedupLookup Lookup, byte[]? Result)> FindAsync(string player, string commandId) =>
            await Log.FindAsync(Record, player, commandId, Now);

        public async Task<DedupLookup> LookAsync(string commandId, string player = "alice") => (await FindAsync(player, commandId)).Lookup;

        /// <summary>The record as storage has it: a copy, for a reload.</summary>
        public RoomRecord<Empty> Copy() => JsonSerializer.Deserialize<RoomRecord<Empty>>(JsonSerializer.Serialize(Record))!;
    }

    [Fact]
    public async Task A_block_of_ids_is_sealed_before_the_entry_that_would_pass_128_commands_and_keeps_each_sender_once()
    {
        Fixture fixture = new Fixture().Activate();
        for (int i = 0; i < Block; i++)
        {
            Assert.True(await fixture.RememberAsync($"player-{i % 50}", $"c{i}"));
        }

        Assert.Empty(fixture.Blocks.Stored);
        Assert.Equal(Block, fixture.Record.Dedup.Count);
        Assert.Equal(50, fixture.Record.Dedup.Players.Count);

        Assert.True(await fixture.RememberAsync("carol", "last"));

        DedupBlock block = Assert.Single(fixture.Blocks.Stored).Value;
        Assert.Equal(Incarnation, block.Incarnation);
        Assert.Equal(Block, block.Entries.Count);
        Assert.Equal(50, block.Entries.Players.Count);
        Assert.Null(block.Entries.Result);
        Assert.Equal(["carol"], fixture.Record.Dedup.Players);
        Assert.Equal(["last"], fixture.Record.Dedup.CommandIds);
        SealedIndex ids = fixture.Record.DedupBlocks!.Ids;
        Assert.Equal([Block], ids.Counts);
        Assert.Equal([block.Seal], ids.Seals);
        Assert.Equal((0L, 1L), (ids.FirstIndexed, ids.NextBlock));
    }

    [Fact]
    public async Task A_block_of_ids_is_sealed_before_its_ids_and_keys_would_pass_16_KiB()
    {
        // Ids of 1,000 characters: 16 of them and the key fit, the 17th does not.
        Fixture fixture = new Fixture().Activate();
        for (int i = 0; i < 17; i++)
        {
            Assert.True(await fixture.RememberAsync("p", $"{i:D3}{new string('x', 997)}"));
        }

        Assert.Equal([16], fixture.Record.DedupBlocks!.Ids.Counts);
        Assert.Equal(1, fixture.Record.Dedup.Count);
    }

    [Fact]
    public async Task A_chunk_of_results_is_sealed_before_the_result_that_would_pass_16_KiB_and_two_of_15_KiB_make_two_chunks()
    {
        Fixture fixture = new Fixture().Activate();
        await fixture.RememberAsync("alice", "a", new byte[15 * 1024]);
        Assert.Empty(fixture.Chunks.Stored);

        await fixture.RememberAsync("alice", "b", new byte[15 * 1024]);
        DedupResultChunk chunk = Assert.Single(fixture.Chunks.Stored).Value;
        Assert.Equal(1, chunk.First);
        Assert.Single(chunk.Results);
        Assert.Single(fixture.Record.DedupResults!);

        await fixture.RememberAsync("alice", "c", new byte[15 * 1024]);
        Assert.Equal(2, fixture.Chunks.Stored.Count);

        // Ids are not sealed for it: three entries fit a block.
        Assert.Empty(fixture.Blocks.Stored);
        (DedupLookup lookup, byte[]? result) = await fixture.FindAsync("alice", "a");
        Assert.Equal(DedupLookup.Found, lookup);
        Assert.Equal(15 * 1024, result!.Length);
    }

    [Fact]
    public async Task A_result_over_16_KiB_is_not_kept_its_id_is_and_its_retry_is_unavailable()
    {
        Fixture fixture = new Fixture().Activate();
        Assert.True(await fixture.RememberAsync("alice", "big", new byte[(16 * 1024) + 1]));

        Assert.Null(fixture.Record.DedupResults);
        Assert.Empty(fixture.Chunks.Stored);
        Assert.Equal(DedupLookup.Unavailable, await fixture.LookAsync("big"));
        Assert.Equal(DedupLookup.NotFound, await fixture.LookAsync("other"));
    }

    [Fact]
    public async Task A_new_activation_reads_each_block_of_ids_once_and_a_chunk_only_for_a_result_in_it()
    {
        Fixture fixture = new Fixture().Activate();
        // Every other command returns 200 bytes: 81 results make a chunk.
        for (int i = 0; i < 3 * Block; i++)
        {
            await fixture.RememberAsync("alice", $"a{i}", i % 2 == 0 ? Enumerable.Repeat((byte)i, 200).ToArray() : null);
        }

        Assert.Equal(2, fixture.Blocks.Stored.Count);
        Assert.Equal(2, fixture.Chunks.Stored.Count);
        fixture.Activate();

        Assert.Equal(DedupLookup.Found, await fixture.LookAsync("a1"));
        Assert.Equal((2, 0), (fixture.Blocks.Reads, fixture.Chunks.Reads));

        // a2's and a4's results are in chunk 0, a200's in chunk 1, a330's in the open one.
        Assert.Equal(2, (await fixture.FindAsync("alice", "a2")).Result![0]);
        Assert.Equal(4, (await fixture.FindAsync("alice", "a4")).Result![0]);
        Assert.Equal(200, (await fixture.FindAsync("alice", "a200")).Result![0]);
        Assert.Equal(330 % 256, (await fixture.FindAsync("alice", "a330")).Result![0]);
        Assert.Equal((2, 2), (fixture.Blocks.Reads, fixture.Chunks.Reads));

        // A new id, or the same id from another player, is not a retry.
        Assert.Equal(DedupLookup.NotFound, await fixture.LookAsync("new"));
        Assert.Equal(DedupLookup.NotFound, await fixture.LookAsync("a1", "bob"));
        Assert.Equal((2, 2), (fixture.Blocks.Reads, fixture.Chunks.Reads));
    }

    [Fact]
    public async Task Blocks_sealed_after_the_first_look_are_found_without_reading_them()
    {
        Fixture fixture = new Fixture().Activate();
        await fixture.RememberManyAsync("a", Block + 1);
        fixture.Activate();
        Assert.Equal(DedupLookup.Found, await fixture.LookAsync("a0"));
        Assert.Equal(1, fixture.Blocks.Reads);

        await fixture.RememberManyAsync("b", Block);
        Assert.Equal(2, fixture.Blocks.Stored.Count);
        Assert.Equal(DedupLookup.Found, await fixture.LookAsync("b0"));
        Assert.Equal(1, fixture.Blocks.Reads);
    }

    [Fact]
    public async Task A_block_leaves_the_index_once_its_newest_command_has_aged_out_and_not_before()
    {
        TimeSpan window = new RoomOptions().DedupWindow;
        Fixture fixture = new Fixture().Activate();

        // Block 0 is sealed now. Block 1 holds commands from now and one from five minutes on.
        await fixture.RememberManyAsync("a", Block);
        await fixture.RememberManyAsync("b", Block - 1);
        fixture.Now = s_start + TimeSpan.FromMinutes(5).Ticks;
        await fixture.RememberAsync("alice", "b-late");
        await fixture.RememberAsync("alice", "c0");
        Assert.Equal(2, fixture.Blocks.Stored.Count);

        // Just past the window, block 0 goes at the next commit; block 1 has a command inside it and stays, whole.
        fixture.Now = s_start + window.Ticks + 1;
        await fixture.RememberAsync("alice", "c1");
        Assert.Equal([1L], fixture.Blocks.Stored.Keys);
        Assert.Equal(1, fixture.Record.DedupBlocks!.Ids.FirstIndexed);
        Assert.Equal(DedupLookup.NotFound, await fixture.LookAsync("a0"));
        Assert.Equal(DedupLookup.Found, await fixture.LookAsync("b0"));
    }

    [Fact]
    public async Task Past_128_chunks_the_oldest_results_go_and_their_retries_are_unavailable_while_their_ids_stay()
    {
        Fixture fixture = new Fixture().Activate();
        for (int i = 0; i < CommandDedupLog.MaxChunks + 2; i++)
        {
            Assert.True(await fixture.RememberAsync("alice", $"r{i}", new byte[16 * 1024]));
        }

        Assert.Equal(CommandDedupLog.MaxChunks, fixture.Chunks.Stored.Count);
        Assert.Equal(2, fixture.Record.DedupBlocks!.ResultsFirst);
        Assert.Equal(DedupLookup.Unavailable, await fixture.LookAsync("r0"));
        Assert.Equal(16 * 1024, (await fixture.FindAsync("alice", "r1")).Result!.Length);
        Assert.Equal(DedupLookup.NotFound, await fixture.LookAsync("new"));
    }

    [Fact]
    public async Task Past_the_capacity_the_oldest_blocks_leave_the_index_and_are_deleted()
    {
        Fixture fixture = new Fixture(capacity: 2 * Block).Activate();
        await fixture.RememberManyAsync("a", (3 * Block) + 1);

        Assert.Equal([1L, 2L], fixture.Blocks.Stored.Keys.Order());
        Assert.Equal(DedupLookup.NotFound, await fixture.LookAsync("a0"));
        Assert.Equal(DedupLookup.Found, await fixture.LookAsync($"a{Block}"));

        // Whatever the blocks hold, the index names at most the capacity in blocks of 32, and at least one block.
        Assert.Equal(1, new Fixture(capacity: 1).Activate().Log.MaxBlocks);
        Assert.Equal(512, new Fixture().Activate().Log.MaxBlocks);
    }

    [Fact]
    public async Task While_blocks_cannot_be_stored_commands_commit_up_to_four_blocks_worth_and_the_backlog_is_sealed_in_blocks_of_the_usual_size()
    {
        Fixture fixture = new Fixture().Activate();
        fixture.Blocks.FailWrites = true;
        int limit = CommandDedupLog.MaxUnsealedBlocks * Block;
        await fixture.RememberManyAsync("a", limit);
        Assert.Null(fixture.Record.DedupBlocks);
        Assert.Equal(limit, fixture.Record.Dedup.Count);

        // The next entry would pass four blocks' worth: the command fails, and the caller does not save.
        Assert.False(await fixture.Log.SealAndAddAsync(fixture.Record, new DedupEntry("alice", "fails", null), fixture.Now));

        // Once storage takes blocks again, the backlog goes as four blocks of 128.
        fixture.Blocks.FailWrites = false;
        Assert.True(await fixture.RememberAsync("alice", "next"));
        Assert.Equal([Block, Block, Block, Block], fixture.Record.DedupBlocks!.Ids.Counts);
        Assert.Equal(["next"], fixture.Record.Dedup.CommandIds);
        Assert.Equal(DedupLookup.Found, await fixture.LookAsync("a0"));
    }

    [Fact]
    public async Task While_chunks_cannot_be_stored_results_are_held_up_to_64_KiB()
    {
        Fixture fixture = new Fixture().Activate();
        fixture.Chunks.FailWrites = true;
        for (int i = 0; i < 4; i++)
        {
            Assert.True(await fixture.RememberAsync("alice", $"r{i}", new byte[16 * 1024]));
        }

        Assert.False(await fixture.Log.SealAndAddAsync(fixture.Record, new DedupEntry("alice", "fails", new byte[1]), fixture.Now));

        fixture.Chunks.FailWrites = false;
        Assert.True(await fixture.RememberAsync("alice", "next", new byte[1]));
        Assert.Equal([1, 1, 1, 1], fixture.Record.DedupBlocks!.Results.Counts);
        Assert.Equal(16 * 1024, (await fixture.FindAsync("alice", "r0")).Result!.Length);
    }

    [Fact]
    public async Task An_unreadable_block_makes_every_look_unavailable_and_reads_wait_longer_after_each_failure()
    {
        Fixture fixture = new Fixture().Activate();
        await fixture.RememberManyAsync("a", (9 * Block) + 1);
        fixture.Activate();

        fixture.Blocks.FailReads = true;
        Assert.Equal(DedupLookup.Unavailable, await fixture.LookAsync("a0"));
        int reads = fixture.Blocks.Reads;

        // Within the delay nothing is read, however many commands arrive.
        for (int i = 0; i < 5; i++)
        {
            Assert.Equal(DedupLookup.Unavailable, await fixture.LookAsync($"new{i}"));
        }

        Assert.Equal(reads, fixture.Blocks.Reads);

        // After it, the reads are tried again; the next delay is twice as long.
        fixture.Now += CommandDedupLog.FirstReadDelay.Ticks;
        Assert.Equal(DedupLookup.Unavailable, await fixture.LookAsync("a0"));
        Assert.True(fixture.Blocks.Reads > reads);
        reads = fixture.Blocks.Reads;
        fixture.Now += CommandDedupLog.FirstReadDelay.Ticks;
        Assert.Equal(DedupLookup.Unavailable, await fixture.LookAsync("a0"));
        Assert.Equal(reads, fixture.Blocks.Reads);

        // Once the store reads again, the blocks are read once each and the look goes on.
        fixture.Blocks.FailReads = false;
        fixture.Now += CommandDedupLog.FirstReadDelay.Ticks;
        Assert.Equal(DedupLookup.Found, await fixture.LookAsync("a0"));
        Assert.Equal(DedupLookup.NotFound, await fixture.LookAsync("new"));
    }

    [Fact]
    public async Task A_missing_block_refuses_every_command_until_it_ages_out_and_nothing_is_read_twice()
    {
        Fixture fixture = new Fixture().Activate();
        await fixture.RememberManyAsync("a", (9 * Block) + 1);
        fixture.Activate();
        Dictionary<long, DedupBlock> stored = new(fixture.Blocks.Stored);
        fixture.Blocks.Stored.Remove(8);

        // Block 8 is missing: it is unknown, and every look is unavailable until it ages out.
        Assert.Equal(DedupLookup.Unavailable, await fixture.LookAsync("new"));
        Assert.Equal(9, fixture.Blocks.Reads);
        Assert.Equal(DedupLookup.Unavailable, await fixture.LookAsync("a0"));
        Assert.Equal(9, fixture.Blocks.Reads);

        // When it has aged out, the room goes on without reading anything again.
        fixture.Blocks.Stored[8] = stored[8];
        fixture.Now += fixture.Options.DedupWindow.Ticks + 1;
        Assert.Equal(DedupLookup.NotFound, await fixture.LookAsync("new"));
        Assert.Equal(9, fixture.Blocks.Reads);
    }

    [Fact]
    public async Task A_block_of_another_incarnation_or_seal_is_unknown_and_neither_a_retry_nor_a_new_command_runs()
    {
        Fixture fixture = new Fixture().Activate();
        await fixture.RememberManyAsync("a", (2 * Block) + 1);
        fixture.Blocks.Stored[0] = new DedupBlock { Incarnation = "earlier", Seal = fixture.Record.DedupBlocks!.Ids.Seals[0], Entries = fixture.Blocks.Stored[0].Entries };
        fixture.Activate();
        Assert.Equal(DedupLookup.Unavailable, await fixture.LookAsync("a0"));
        Assert.Equal(DedupLookup.Unavailable, await fixture.LookAsync("new"));

        fixture.Blocks.Stored[0] = new DedupBlock { Incarnation = Incarnation, Seal = 42, Entries = fixture.Blocks.Stored[0].Entries };
        fixture.Activate();
        Assert.Equal(DedupLookup.Unavailable, await fixture.LookAsync($"a{Block}"));
    }

    [Fact]
    public async Task A_lost_chunk_refuses_only_the_retries_of_its_results()
    {
        Fixture fixture = new Fixture().Activate();
        await fixture.RememberAsync("alice", "r0", new byte[15 * 1024]);
        await fixture.RememberAsync("alice", "r1", new byte[15 * 1024]);
        await fixture.RememberAsync("alice", "plain");
        fixture.Chunks.Stored.Clear();
        fixture.Activate();

        Assert.Equal(DedupLookup.Unavailable, await fixture.LookAsync("r0"));
        Assert.Equal(DedupLookup.Unavailable, await fixture.LookAsync("r0"));
        Assert.Equal(1, fixture.Chunks.Reads);
        Assert.Equal(DedupLookup.Found, await fixture.LookAsync("r1"));
        Assert.Equal(DedupLookup.Found, await fixture.LookAsync("plain"));
        Assert.Equal(DedupLookup.NotFound, await fixture.LookAsync("new"));
    }

    // The review's case: at the cap, a commit that seals one block more trims the oldest. If its save fails, the
    // record in storage still names the oldest block, and the table must still hold its ids.
    [Fact]
    public async Task A_failed_save_at_the_cap_keeps_the_ids_of_the_block_it_would_have_trimmed()
    {
        Fixture fixture = new Fixture(capacity: 2 * Block).Activate();
        await fixture.RememberManyAsync("a", (2 * Block) + 1);
        Assert.Equal(DedupLookup.Found, await fixture.LookAsync("a0"));
        await fixture.RememberManyAsync("b", Block - 1);
        RoomRecord<Empty> stored = fixture.Copy();
        Assert.True(await fixture.Log.SealAndAddAsync(fixture.Record, new DedupEntry("alice", "seals-and-trims", null), fixture.Now));
        Assert.Equal(1, fixture.Record.DedupBlocks!.Ids.FirstIndexed);

        // The save fails; the room reloads the record as it was before this commit.
        fixture.Record = stored;
        await fixture.Log.AfterFailedSaveAsync(stored.DedupBlocks, reloaded: true);
        Assert.Equal(DedupLookup.Found, await fixture.LookAsync("a0"));
        Assert.Equal([0L, 1L], fixture.Blocks.Stored.Keys.Order());
    }

    [Fact]
    public async Task A_save_reported_as_failed_that_happened_keeps_its_block_and_the_table_takes_it()
    {
        Fixture fixture = new Fixture().Activate();
        await fixture.RememberManyAsync("a", Block);
        Assert.Equal(DedupLookup.NotFound, await fixture.LookAsync("nothing-sealed-yet"));
        Assert.True(await fixture.Log.SealAndAddAsync(fixture.Record, new DedupEntry("alice", "seals", null), fixture.Now));

        await fixture.Log.AfterFailedSaveAsync(fixture.Copy().DedupBlocks, reloaded: true);
        Assert.Single(fixture.Blocks.Stored);
        int reads = fixture.Blocks.Reads;
        Assert.Equal(DedupLookup.Found, await fixture.LookAsync("a0"));
        Assert.Equal(reads, fixture.Blocks.Reads);
    }

    [Fact]
    public async Task A_delete_that_keeps_failing_holds_back_nothing_and_closing_stays_bounded()
    {
        Fixture fixture = new Fixture(capacity: Block).Activate();
        fixture.Blocks.FailDeletes = true;
        await fixture.RememberManyAsync("a", (40 * Block) + 1);

        // 39 blocks left the index; each delete was tried once, the newest 16 wait to be tried again.
        SealedIndex ids = fixture.Record.DedupBlocks!.Ids;
        Assert.Equal(ids.FirstIndexed, ids.StoredFrom);
        Assert.Equal(SealedBlocks<DedupBlock>.MaxRetryDeletes, ids.RetryDeletes!.Count);
        Assert.Equal(Enumerable.Range(23, 16).Select(n => (long)n), ids.RetryDeletes);

        fixture.Blocks.FailDeletes = false;
        int before = fixture.Blocks.Deletes;
        await fixture.Log.DeleteAllAsync(fixture.Record.DedupBlocks);
        Assert.Equal(16 + 2, fixture.Blocks.Deletes - before);
        Assert.Equal(23, fixture.Blocks.Stored.Count);
    }

    // Senders with long keys fill a block by its characters long before 128 ids: 56 here, each with a key of 256
    // characters and an id of 32. The index still keeps the newest DedupCapacity ids, and a new activation finds the
    // oldest of them.
    [Fact]
    public async Task Blocks_filled_by_their_characters_still_keep_the_newest_capacity_of_ids_across_a_restart()
    {
        const int capacity = 1024;
        Fixture fixture = new Fixture(capacity).Activate();
        List<(string Player, string Id)> sent = [];
        for (int i = 0; i < 2000; i++)
        {
            (string Player, string Id) command = ($"{i % 1000:D4}{new string('k', 252)}", $"{i:D4}{new string('c', 28)}");
            sent.Add(command);
            Assert.True(await fixture.RememberAsync(command.Player, command.Id));
        }

        Assert.Equal([56], fixture.Record.DedupBlocks!.Ids.Counts.Distinct());
        fixture.Activate();
        (string Player, string Id) oldest = sent[^capacity];
        Assert.Equal(DedupLookup.Found, await fixture.LookAsync(oldest.Id, oldest.Player));
        Assert.Equal(DedupLookup.Found, await fixture.LookAsync(sent[^1].Id, sent[^1].Player));
        Assert.Equal(DedupLookup.NotFound, await fixture.LookAsync(sent[0].Id, sent[0].Player));
    }

    [Fact]
    public async Task Deletes_of_ids_that_keep_failing_do_not_hold_back_the_deletes_of_results()
    {
        Fixture fixture = new Fixture(capacity: Block).Activate();
        fixture.Blocks.FailDeletes = true;
        await fixture.RememberManyAsync("a", (20 * Block) + 1);
        Assert.Equal(SealedBlocks<DedupBlock>.MaxRetryDeletes, fixture.Record.DedupBlocks!.Ids.RetryDeletes!.Count);

        // Each result fills a chunk of its own: 199 chunks are sealed, and the 71 that left the index are deleted.
        for (int i = 0; i < 200; i++)
        {
            Assert.True(await fixture.RememberAsync("alice", $"r{i}", new byte[16 * 1024]));
        }

        SealedIndex results = fixture.Record.DedupBlocks.Results;
        Assert.Equal(CommandDedupLog.MaxChunks, fixture.Chunks.Stored.Count);
        Assert.Equal(results.FirstIndexed, results.StoredFrom);
        Assert.Null(results.RetryDeletes);
    }

    [Fact]
    public async Task One_byte_results_are_sealed_by_their_stored_size_so_the_open_chunk_stays_under_its_ceiling()
    {
        Fixture fixture = new Fixture().Activate();
        int largest = 0;
        for (int i = 0; i < 4000; i++)
        {
            // Below 200, a byte's base64 has no '+' for the serializer to escape.
            Assert.True(await fixture.RememberAsync("alice", $"r{i}", [(byte)(i % 200)]));
            largest = Math.Max(largest, JsonSerializer.Serialize(fixture.Record.DedupResults).Length);
        }

        // Each result takes "AQ==" with its quotes and separator, 7 bytes: 3,121 of them fill a chunk, not 16,384.
        Assert.Equal(CommandDedupLog.ChunkStoredBytes / CommandDedupLog.StoredBytes(1), fixture.Record.DedupBlocks!.Results.Counts[0]);
        Assert.True(largest <= CommandDedupLog.ChunkStoredBytes, $"The open chunk of results took {largest} bytes; its ceiling is {CommandDedupLog.ChunkStoredBytes}.");
        Assert.Equal(7, (await fixture.FindAsync("alice", "r7")).Result![0]);
        Assert.Equal(3999 % 200, (await fixture.FindAsync("alice", "r3999")).Result![0]);
    }

    [Fact]
    public async Task The_open_chunk_of_a_reloaded_record_is_counted_again()
    {
        Fixture fixture = new Fixture().Activate();
        await fixture.RememberAsync("alice", "a", new byte[15 * 1024]);
        RoomRecord<Empty> stored = fixture.Copy();

        // This commit seals a's chunk, and its save fails: the record is reloaded with a's 15 KiB open again.
        Assert.True(await fixture.Log.SealAndAddAsync(fixture.Record, new DedupEntry("alice", "b", new byte[15 * 1024]), fixture.Now));
        fixture.Record = stored;
        await fixture.Log.AfterFailedSaveAsync(stored.DedupBlocks, reloaded: true);
        Assert.Empty(fixture.Chunks.Stored);

        Assert.True(await fixture.RememberAsync("alice", "c", new byte[15 * 1024]));
        Assert.Equal([1], fixture.Record.DedupBlocks!.Results.Counts);
        Assert.Single(fixture.Record.DedupResults!);
        Assert.Equal(15 * 1024, (await fixture.FindAsync("alice", "a")).Result!.Length);
    }

    [Fact]
    public async Task The_wait_after_a_failed_read_starts_when_the_failure_comes_back()
    {
        Fixture fixture = new Fixture().Activate();
        await fixture.RememberManyAsync("a", Block + 1);
        fixture.Activate();

        // A slow store: the read fails five seconds after the look began, longer than the first wait.
        fixture.Blocks.FailReads = true;
        fixture.Blocks.DuringRead = () => fixture.Now += TimeSpan.FromSeconds(5).Ticks;
        Assert.Equal(DedupLookup.Unavailable, await fixture.LookAsync("a0"));
        fixture.Blocks.DuringRead = null;
        int reads = fixture.Blocks.Reads;

        // The next command, at once, reads nothing: the wait began when the failure came back.
        Assert.Equal(DedupLookup.Unavailable, await fixture.LookAsync("new"));
        Assert.Equal(reads, fixture.Blocks.Reads);

        fixture.Blocks.FailReads = false;
        fixture.Now += CommandDedupLog.FirstReadDelay.Ticks;
        Assert.Equal(DedupLookup.Found, await fixture.LookAsync("a0"));
    }

    [Fact]
    public async Task A_commit_that_seals_nothing_and_a_look_in_a_complete_table_allocate_nothing()
    {
        Fixture fixture = new Fixture().Activate();
        await fixture.RememberManyAsync("a", 3);
        Action commit = () =>
        {
            ValueTask<bool> sealing = fixture.Log.SealAndAddAsync(fixture.Record, null, fixture.Now);
            Assert.True(sealing.IsCompletedSuccessfully && sealing.Result);
            fixture.Log.Saved(fixture.Record.DedupBlocks);
        };
        Action look = () =>
        {
            ValueTask<(DedupLookup Lookup, byte[]? Result)> finding = fixture.Log.FindAsync(fixture.Record, "alice", "new", fixture.Now);
            Assert.True(finding.IsCompletedSuccessfully && finding.Result.Lookup == DedupLookup.NotFound);
        };

        // Before the first seal there is no index to make.
        Assert.Equal(0, AllocatedBy(commit));
        Assert.Null(fixture.Record.DedupBlocks);

        // Once blocks are sealed and read, neither a commit nor a look that misses makes anything.
        await fixture.RememberManyAsync("b", 3 * Block);
        fixture.Activate();
        Assert.Equal(DedupLookup.Found, await fixture.LookAsync("a0"));
        Assert.Equal(0, AllocatedBy(commit));
        Assert.Equal(0, AllocatedBy(look));
    }

    // What an action allocates on this thread, run once more after a first run that warms it up.
    private static long AllocatedBy(Action action)
    {
        action();
        long before = GC.GetAllocatedBytesForCurrentThread();
        action();
        return GC.GetAllocatedBytesForCurrentThread() - before;
    }
}
