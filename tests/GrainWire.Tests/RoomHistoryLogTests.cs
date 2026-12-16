using GrainWire.Internal;
using GrainWire.Protocol;
using GrainWire.Storage;
using Microsoft.Extensions.Logging.Abstractions;

namespace GrainWire.Tests;

/// <summary>The log that keeps and reads a room's events, on its own: no cluster, no grain.</summary>
public class RoomHistoryLogTests
{
    private const string Incarnation = "c1a0";

    /// <summary>A block store that counts what is asked of it and can be made to fail.</summary>
    private sealed class CountingBlocks : IBlockStore<HistoryBlock>
    {
        public Dictionary<long, HistoryBlock> Stored { get; } = [];
        public int Reads { get; private set; }
        public bool FailWrites { get; set; }
        public bool FailDeletes { get; set; }

        public Task WriteAsync(long number, HistoryBlock block)
        {
            if (FailWrites)
            {
                throw new IOException("Simulated storage failure.");
            }

            Stored[number] = block;
            return Task.CompletedTask;
        }

        public Task<HistoryBlock?> ReadAsync(long number)
        {
            Reads++;
            return Task.FromResult(Stored.GetValueOrDefault(number));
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

    private sealed class Fixture(RoomHistoryOptions? options = null)
    {
        public CountingBlocks Blocks { get; } = new();
        public RoomHistory History { get; } = new();
        public long Now { get; set; } = new DateTimeOffset(2026, 11, 30, 12, 0, 0, TimeSpan.Zero).UtcTicks;

        private RoomHistoryLog? _log;

        public RoomHistoryLog Log => _log ??= new RoomHistoryLog(Blocks, options ?? new RoomHistoryOptions(), NullLogger.Instance);

        /// <summary>Keeps one event the way a commit does: append, then seal and trim.</summary>
        public async Task<long> Keep(int size = 10, string? only = null, string? except = null)
        {
            long position = RoomHistoryLog.Append(History, "said", new byte[size], only, except, Now);
            await Log.SealAndTrimAsync(History, Incarnation, Now);
            return position;
        }

        public async Task KeepMany(int count, int size = 10)
        {
            for (int i = 0; i < count; i++)
            {
                await Keep(size);
            }
        }

        public async Task<long[]> ReadPositions(string player = "alice", long after = 0, long before = long.MaxValue, int limit = RoomHistoryLog.PageEvents) =>
            Positions(await Read(player, after, before, limit));

        public ValueTask<HistoryRead> Read(string player = "alice", long after = 0, long before = long.MaxValue, int limit = RoomHistoryLog.PageEvents) =>
            Log.ReadAsync(History, Incarnation, player, after, before, limit, Now);
    }

    private static long[] Positions(HistoryRead read) => [.. (read.Events ?? []).Select(e => e.History)];

    // An array, not a collection expression: next to an await that would be a span, which cannot cross it.
    private static long[] Of(params long[] values) => values;

    private static long[] Range(long from, long to) => [.. Enumerable.Range(0, (int)(to - from + 1)).Select(i => from + i)];

    [Fact]
    public async Task Kept_events_get_consecutive_positions_from_one()
    {
        Fixture fixture = new();
        Assert.Equal(0, fixture.History.Head);
        Assert.Equal(1, await fixture.Keep());
        Assert.Equal(2, await fixture.Keep());
        Assert.Equal(3, await fixture.Keep());
        Assert.Equal(3, fixture.History.Head);
        Assert.Equal(Of(1L, 2L, 3L), await fixture.ReadPositions());
    }

    [Fact]
    public async Task The_open_block_is_sealed_when_it_holds_64_events()
    {
        Fixture fixture = new();
        await fixture.KeepMany(RoomHistoryLog.BlockEvents - 1);
        Assert.Empty(fixture.Blocks.Stored);
        Assert.Equal(63, fixture.History.Open.Count);

        await fixture.Keep();
        HistoryBlock block = Assert.Single(fixture.Blocks.Stored).Value;
        Assert.Equal(Incarnation, block.Incarnation);
        Assert.Equal(1, block.First);
        Assert.Equal(64, block.Entries.Count);
        Assert.Empty(fixture.History.Open);
        Assert.Equal(65, fixture.History.OpenFirst);
        Assert.Equal(64, fixture.History.Head);
        HistoryBlockInfo info = Assert.Single(fixture.History.Blocks);
        Assert.Equal((0L, 1L, 64, 640L), (info.Number, info.First, info.Count, info.Bytes));

        // The next event starts a new open block, and everything is still read in order.
        Assert.Equal(65, await fixture.Keep());
        Assert.Equal(Range(1, 65), await fixture.ReadPositions());
    }

    [Fact]
    public async Task The_open_block_is_sealed_when_its_payload_reaches_16_KiB()
    {
        Fixture fixture = new();
        await fixture.KeepMany(3, size: 5000);
        Assert.Empty(fixture.Blocks.Stored);

        await fixture.Keep(size: 5000);
        Assert.Equal(4, Assert.Single(fixture.Blocks.Stored).Value.Entries.Count);
        Assert.Empty(fixture.History.Open);
    }

    [Fact]
    public async Task Only_the_newest_MaxEvents_can_be_read_and_blocks_below_them_are_dropped()
    {
        Fixture fixture = new(new RoomHistoryOptions { MaxEvents = 80 });
        await fixture.KeepMany(143);
        Assert.Equal(64, fixture.History.First);
        Assert.Equal(2, fixture.History.Blocks.Count);
        Assert.Equal(Range(64, 143), await fixture.ReadPositions());

        // With event 144 the first block holds nothing readable any more: it leaves the index and waits for its delete.
        await fixture.Keep();
        Assert.Equal(65, fixture.History.First);
        Assert.Equal(1, Assert.Single(fixture.History.Blocks).Number);
        Assert.True(RoomHistoryLog.HasDropped(fixture.History));
        Assert.Equal(0, fixture.History.StoredFrom);
        Assert.Equal(2, fixture.Blocks.Stored.Count);

        await fixture.Log.DeleteDroppedAsync(fixture.History);
        Assert.False(RoomHistoryLog.HasDropped(fixture.History));
        Assert.Equal(1, fixture.History.StoredFrom);
        Assert.Single(fixture.Blocks.Stored);
        Assert.Equal(Range(65, 144), await fixture.ReadPositions());
    }

    [Fact]
    public async Task A_small_limit_keeps_the_open_block_small()
    {
        Fixture fixture = new(new RoomHistoryOptions { MaxEvents = 5 });
        await fixture.KeepMany(20);
        Assert.Equal(5, fixture.History.Open.Count);
        Assert.Equal(16, fixture.History.OpenFirst);
        Assert.Equal(20, fixture.History.Head);
        Assert.Equal(Range(16, 20), await fixture.ReadPositions());
    }

    [Fact]
    public async Task The_oldest_block_goes_when_the_payload_is_over_MaxBytes()
    {
        // Each block seals at four events of 5,000 bytes. Ten events are exactly 50,000 bytes; the eleventh is over.
        Fixture fixture = new(new RoomHistoryOptions { MaxBytes = 50_000 });
        await fixture.KeepMany(10, size: 5000);
        Assert.Equal(2, fixture.History.Blocks.Count);
        Assert.Equal(1, fixture.History.First);
        Assert.False(RoomHistoryLog.HasDropped(fixture.History));

        // The open block is never cut for bytes: the oldest sealed block goes, whole.
        await fixture.Keep(size: 5000);
        Assert.Equal([1L], fixture.History.Blocks.Select(b => b.Number));
        Assert.Equal(5, fixture.History.First);
        Assert.True(RoomHistoryLog.HasDropped(fixture.History));
        Assert.Equal(0, fixture.History.StoredFrom);
        Assert.Equal(Range(6, 11), await fixture.ReadPositions());
    }

    [Fact]
    public async Task A_byte_limit_below_the_size_of_a_block_keeps_the_newest_block()
    {
        // Each block seals at four events of 5,000 bytes, which is more than the limit allows in all.
        Fixture fixture = new(new RoomHistoryOptions { MaxBytes = 8192 });
        await fixture.KeepMany(4, size: 5000);
        Assert.Equal(0, Assert.Single(fixture.History.Blocks).Number);
        Assert.Equal(Range(1, 4), await fixture.ReadPositions());

        // The next block takes its place; there is never none.
        await fixture.KeepMany(5, size: 5000);
        Assert.Equal(1, Assert.Single(fixture.History.Blocks).Number);
        Assert.Equal(Range(5, 9), await fixture.ReadPositions());

        // One event larger than the limit is kept like any other.
        Fixture large = new(new RoomHistoryOptions { MaxBytes = 100 });
        await large.Keep(size: 40_000);
        Assert.Equal(Of(1), await large.ReadPositions());
    }

    [Fact]
    public async Task An_event_past_MaxAge_is_not_read_and_its_block_goes_at_the_next_kept_event()
    {
        Fixture fixture = new(new RoomHistoryOptions { MaxAge = TimeSpan.FromHours(1) });
        await fixture.KeepMany(64);
        await fixture.KeepMany(2);
        fixture.Now += TimeSpan.FromMinutes(30).Ticks;
        await fixture.KeepMany(2);

        // Half an hour later the first 66 are too old, although nothing has been trimmed yet.
        fixture.Now += TimeSpan.FromMinutes(40).Ticks;
        HistoryRead read = await fixture.Read();
        Assert.Equal([67L, 68L], Positions(read));
        Assert.Equal(67, read.Floor);
        Assert.Equal(67, read.CoveredFrom);
        Assert.Single(fixture.History.Blocks);

        await fixture.Keep();
        Assert.Empty(fixture.History.Blocks);
        Assert.True(RoomHistoryLog.HasDropped(fixture.History));
        Assert.Equal(Of(67L, 68L, 69L), await fixture.ReadPositions());
    }

    [Fact]
    public async Task A_member_reads_only_the_events_that_were_addressed_to_them()
    {
        Fixture fixture = new();
        await fixture.Keep();                    // 1: everyone
        await fixture.Keep(only: "alice");       // 2: alice alone
        await fixture.Keep(only: "bob");         // 3: bob alone
        await fixture.Keep(except: "alice");     // 4: everyone but alice
        await fixture.Keep();                    // 5: everyone

        Assert.Equal(Of(1L, 2L, 5L), await fixture.ReadPositions("alice"));
        Assert.Equal(Of(1L, 3L, 4L, 5L), await fixture.ReadPositions("bob"));
        Assert.Equal(Of(1L, 4L, 5L), await fixture.ReadPositions("carol"));
    }

    [Fact]
    public async Task A_read_returns_the_newest_events_in_range_oldest_first_and_says_how_far_back_it_looked()
    {
        Fixture fixture = new();
        await fixture.KeepMany(30);

        HistoryRead all = await fixture.Read(after: 20);
        Assert.Equal(Range(21, 30), Positions(all));
        Assert.Equal(21, all.CoveredFrom);

        HistoryRead page = await fixture.Read(before: 21, limit: 5);
        Assert.Equal(Range(16, 20), Positions(page));
        Assert.Equal(16, page.CoveredFrom);

        HistoryRead nothing = await fixture.Read(after: 30);
        Assert.Null(nothing.Events);
        Assert.Equal(31, nothing.CoveredFrom);
    }

    [Fact]
    public async Task A_read_holds_at_most_100_events()
    {
        Fixture fixture = new();
        await fixture.KeepMany(150);
        HistoryRead read = await fixture.Read(limit: RoomHistoryLog.PageEvents);
        Assert.Equal(Range(51, 150), Positions(read));
        Assert.Equal(51, read.CoveredFrom);
    }

    [Fact]
    public async Task A_read_holds_at_most_32_KiB_of_payload_but_always_one_event()
    {
        Fixture fixture = new();
        await fixture.KeepMany(10, size: 5000);
        HistoryRead read = await fixture.Read();
        Assert.Equal(Range(5, 10), Positions(read));   // six events of 5,000 bytes fit in 32,768; a seventh does not
        Assert.Equal(5, read.CoveredFrom);

        Fixture large = new();
        await large.Keep(size: 40_000);
        await large.Keep(size: 40_000);
        Assert.Equal(Of(2L), await large.ReadPositions());
    }

    [Fact]
    public async Task A_read_takes_at_most_four_blocks_from_the_store()
    {
        // Every event but the last is for bob alone, so alice's read walks back through block after block.
        Fixture fixture = new(new RoomHistoryOptions { MaxEvents = 10_000 });
        for (int i = 0; i < 64 * 7; i++)
        {
            await fixture.Keep(only: "bob");
        }

        await fixture.Keep();
        HistoryRead read = await fixture.Read("alice");
        Assert.Equal([449L], Positions(read));
        Assert.False(read.Failed);

        // The newest block was sealed by this log and is still held, so the store was read four times for five blocks.
        Assert.Equal(RoomHistoryLog.MaxBlockReads, fixture.Blocks.Reads);
        Assert.Equal((64 * 2) + 1, read.CoveredFrom);
        Assert.True(read.CoveredFrom > read.Floor);
    }

    [Fact]
    public async Task Paging_backwards_gives_every_event_once()
    {
        Fixture fixture = new();
        await fixture.KeepMany(200);
        List<long> seen = [];
        long before = long.MaxValue;
        while (true)
        {
            HistoryRead page = await fixture.Read(before: before, limit: 30);
            seen.InsertRange(0, Positions(page));
            if (page.CoveredFrom <= page.Floor)
            {
                break;
            }

            before = page.CoveredFrom;
        }

        Assert.Equal(Range(1, 200), seen);
    }

    [Fact]
    public async Task A_block_that_cannot_be_stored_fails_the_seal_and_leaves_the_events_in_the_open_block()
    {
        Fixture fixture = new();
        await fixture.KeepMany(63);
        fixture.Blocks.FailWrites = true;
        RoomHistoryLog.Append(fixture.History, "said", new byte[10], null, null, fixture.Now);
        await Assert.ThrowsAsync<IOException>(async () => await fixture.Log.SealAndTrimAsync(fixture.History, Incarnation, fixture.Now));
        Assert.Equal(64, fixture.History.Open.Count);
        Assert.Empty(fixture.History.Blocks);
        Assert.Equal(0, fixture.History.NextBlock);

        fixture.Blocks.FailWrites = false;
        await fixture.Log.SealAndTrimAsync(fixture.History, Incarnation, fixture.Now);
        Assert.Single(fixture.History.Blocks);
        Assert.Empty(fixture.History.Open);
    }

    [Fact]
    public async Task A_block_whose_record_was_not_saved_is_deleted_unless_the_stored_record_names_it()
    {
        Fixture fixture = new();
        await fixture.KeepMany(64);
        Assert.Single(fixture.Blocks.Stored);

        // The record was saved: nothing is left to decide.
        fixture.Log.SealSettled();
        await fixture.Log.DiscardSealAsync(null);
        Assert.Single(fixture.Blocks.Stored);

        // The save of the next seal's record was reported as failed, and the record that was reloaded names the
        // block all the same: storage had saved it. The block holds 64 committed events and stays.
        await fixture.KeepMany(64);
        await fixture.Log.DiscardSealAsync(fixture.History);
        Assert.Equal(2, fixture.Blocks.Stored.Count);
        Assert.Equal(Range(29, 128), await fixture.ReadPositions());

        // A reloaded record that names a block of that number with another seal does not name this one.
        await fixture.KeepMany(64);
        RoomHistory other = new() { Blocks = [new HistoryBlockInfo { Number = 2, Seal = fixture.History.Blocks[2].Seal + 1 }] };
        await fixture.Log.DiscardSealAsync(other);
        Assert.Equal(Of(0, 1), fixture.Blocks.Stored.Keys.Order());

        // Nor does a record without a history: the commit was the room's first to keep anything.
        Fixture first = new();
        await first.KeepMany(64);
        await first.Log.DiscardSealAsync(null);
        Assert.Empty(first.Blocks.Stored);
        HistoryRead read = await first.Read();
        Assert.True(read.Failed);
        Assert.Null(read.Events);

        // A delete that fails is not an error of the commit.
        Fixture stuck = new();
        await stuck.KeepMany(64);
        stuck.Blocks.FailDeletes = true;
        await stuck.Log.DiscardSealAsync(null);
        Assert.Single(stuck.Blocks.Stored);
    }

    // However many blocks a limit pushes out at once, each stays reachable until it is deleted.
    [Fact]
    public async Task Three_hundred_blocks_that_expire_together_are_all_deleted_a_few_at_a_time()
    {
        // 300 blocks of four events of 5,000 bytes: 6 MB, under the limit of 8 MiB. Then all of it is past MaxAge.
        Fixture fixture = new(new RoomHistoryOptions { MaxEvents = 100_000, MaxBytes = 8 * 1024 * 1024, MaxAge = TimeSpan.FromHours(1) });
        await fixture.KeepMany(1200, size: 5000);
        Assert.Equal(300, fixture.History.Blocks.Count);
        Assert.Equal(300, fixture.Blocks.Stored.Count);

        fixture.Now += TimeSpan.FromHours(2).Ticks;
        await fixture.Keep();
        Assert.Empty(fixture.History.Blocks);
        Assert.Equal(300, fixture.Blocks.Stored.Count);
        Assert.Equal(0, fixture.History.StoredFrom);

        // One call takes a bounded number, oldest first, and the rest stay on record.
        await fixture.Log.DeleteDroppedAsync(fixture.History);
        Assert.Equal(300 - RoomHistoryLog.MaxDeletesPerCommit, fixture.Blocks.Stored.Count);
        Assert.Equal(RoomHistoryLog.MaxDeletesPerCommit, fixture.History.StoredFrom);
        Assert.Equal(RoomHistoryLog.MaxDeletesPerCommit, fixture.Blocks.Stored.Keys.Min());

        int calls = 1;
        while (RoomHistoryLog.HasDropped(fixture.History))
        {
            await fixture.Log.DeleteDroppedAsync(fixture.History);
            Assert.True(++calls <= 300, "The deletes do not end.");
        }

        Assert.Empty(fixture.Blocks.Stored);
        Assert.Equal(300, fixture.History.StoredFrom);
        Assert.Equal(19, calls);

        // Deletes that fail hold back none after them: each goes into the list to retry, and the next call makes them.
        Fixture failing = new(new RoomHistoryOptions { MaxEvents = 100_000, MaxAge = TimeSpan.FromHours(1) });
        await failing.KeepMany(40, size: 5000);
        failing.Now += TimeSpan.FromHours(2).Ticks;
        await failing.Keep();
        failing.Blocks.FailDeletes = true;
        await failing.Log.DeleteDroppedAsync(failing.History);
        Assert.Equal((10L, 10), (failing.History.StoredFrom, failing.Blocks.Stored.Count));
        Assert.Equal(Enumerable.Range(0, 10).Select(n => (long)n), failing.History.RetryDeletes);
        failing.Blocks.FailDeletes = false;
        await failing.Log.DeleteDroppedAsync(failing.History);
        Assert.Empty(failing.Blocks.Stored);
        Assert.Null(failing.History.RetryDeletes);
        Assert.False(RoomHistoryLog.HasDropped(failing.History));

        // Closing deletes what is left, also the blocks that had left the index.
        Fixture closing = new(new RoomHistoryOptions { MaxEvents = 100_000, MaxAge = TimeSpan.FromHours(1) });
        await closing.KeepMany(400, size: 5000);
        closing.Now += TimeSpan.FromHours(2).Ticks;
        await closing.KeepMany(8, size: 5000);
        Assert.Equal(102, closing.Blocks.Stored.Count);
        await closing.Log.DeleteAllAsync(closing.History);
        Assert.Empty(closing.Blocks.Stored);
    }

    [Fact]
    public async Task A_page_that_is_full_reads_no_further()
    {
        // Six blocks of events for bob alone, then one event for everyone, read by a log that holds no block.
        Fixture fixture = new(new RoomHistoryOptions { MaxEvents = 10_000 });
        for (int i = 0; i < 64 * 6; i++)
        {
            await fixture.Keep(only: "bob");
        }

        await fixture.Keep();
        RoomHistoryLog restarted = new(fixture.Blocks, new RoomHistoryOptions { MaxEvents = 10_000 }, NullLogger.Instance);
        HistoryRead page = await restarted.ReadAsync(fixture.History, Incarnation, "alice", 0, long.MaxValue, limit: 1, fixture.Now);
        Assert.Equal(Of(385), Positions(page));
        Assert.Equal(0, fixture.Blocks.Reads);

        // What lies below was not looked at, and the next page starts there.
        Assert.Equal(385, page.CoveredFrom);
        Assert.True(page.CoveredFrom > page.Floor);

        // A page whose last slot is filled by the oldest event there is ends at the floor: there is no next page.
        Fixture small = new();
        await small.KeepMany(3);
        HistoryRead last = await small.Read(limit: 3);
        Assert.Equal((1L, 1L), (last.CoveredFrom, last.Floor));
        Assert.Equal(Of(1, 2, 3), Positions(last));
    }

    [Fact]
    public async Task A_page_far_back_reads_only_the_block_it_starts_in()
    {
        Fixture fixture = new(new RoomHistoryOptions { MaxEvents = 100_000 });
        await fixture.KeepMany(64 * 40);
        RoomHistoryLog restarted = new(fixture.Blocks, new RoomHistoryOptions { MaxEvents = 100_000 }, NullLogger.Instance);

        // Positions 198 to 202 are in the fourth of forty blocks.
        HistoryRead page = await restarted.ReadAsync(fixture.History, Incarnation, "alice", 0, before: 203, limit: 5, fixture.Now);
        Assert.Equal(Range(198, 202), Positions(page));
        Assert.Equal(1, fixture.Blocks.Reads);

        // Across a block boundary the block before is the next one read, and a position in no block is not found.
        page = await restarted.ReadAsync(fixture.History, Incarnation, "alice", 0, before: 195, limit: 5, fixture.Now);
        Assert.Equal(Range(190, 194), Positions(page));
        Assert.Equal(2, fixture.Blocks.Reads);
        page = await restarted.ReadAsync(fixture.History, Incarnation, "alice", 0, before: 2, limit: 5, fixture.Now);
        Assert.Equal(Of(1), Positions(page));
        Assert.Equal((1L, 1L), (page.CoveredFrom, page.Floor));
    }

    [Fact]
    public async Task A_stored_block_that_is_not_the_one_the_room_sealed_is_not_read()
    {
        Fixture fixture = new();
        await fixture.KeepMany(70);

        // A second log over the same history and store, as after a restart: it holds no block in memory.
        RoomHistoryLog restarted = new(fixture.Blocks, new RoomHistoryOptions(), NullLogger.Instance);
        HistoryBlock stored = fixture.Blocks.Stored[0];
        fixture.Blocks.Stored[0] = new HistoryBlock { Incarnation = "another", First = 1, Entries = stored.Entries, Seal = stored.Seal };
        HistoryRead read = await restarted.ReadAsync(fixture.History, Incarnation, "alice", 0, long.MaxValue, RoomHistoryLog.PageEvents, fixture.Now);
        Assert.True(read.Failed);
        Assert.Equal(Range(65, 70), Positions(read));
        Assert.Equal(65, read.CoveredFrom);

        // A block of this incarnation, with the same shape, that something else stored under the number: the record
        // was not saved with it, so its events were never committed by this room.
        fixture.Blocks.Stored[0] = new HistoryBlock { Incarnation = Incarnation, First = 1, Entries = stored.Entries, Seal = stored.Seal + 1 };
        read = await restarted.ReadAsync(fixture.History, Incarnation, "alice", 0, long.MaxValue, RoomHistoryLog.PageEvents, fixture.Now);
        Assert.True(read.Failed);
        Assert.Equal(Range(65, 70), Positions(read));

        fixture.Blocks.Stored[0] = stored;
        read = await restarted.ReadAsync(fixture.History, Incarnation, "alice", 0, long.MaxValue, RoomHistoryLog.PageEvents, fixture.Now);
        Assert.False(read.Failed);
        Assert.Equal(Range(1, 70), Positions(read));
    }

    [Fact]
    public async Task A_block_whose_delete_failed_is_tried_again()
    {
        Fixture fixture = new(new RoomHistoryOptions { MaxEvents = 80 });
        await fixture.KeepMany(144);
        fixture.Blocks.FailDeletes = true;
        await fixture.Log.DeleteDroppedAsync(fixture.History);
        Assert.True(RoomHistoryLog.HasDropped(fixture.History));
        Assert.Equal(1, fixture.History.StoredFrom);
        Assert.Equal([0L], fixture.History.RetryDeletes);
        Assert.Equal(2, fixture.Blocks.Stored.Count);

        fixture.Blocks.FailDeletes = false;
        await fixture.Log.DeleteDroppedAsync(fixture.History);
        Assert.False(RoomHistoryLog.HasDropped(fixture.History));
        Assert.Single(fixture.Blocks.Stored);
    }

    [Fact]
    public async Task Closing_deletes_every_block_also_the_ones_that_waited_for_their_delete()
    {
        Fixture fixture = new(new RoomHistoryOptions { MaxEvents = 100 });
        fixture.Blocks.FailDeletes = true;
        await fixture.KeepMany(64 * 4);
        await fixture.Log.DeleteDroppedAsync(fixture.History);
        Assert.True(RoomHistoryLog.HasDropped(fixture.History));
        Assert.Equal(4, fixture.Blocks.Stored.Count);

        // A block that no record names can be stored under the next number: its seal went through, and the save of
        // the record that would have named it did not.
        fixture.Blocks.Stored[fixture.History.NextBlock] = new HistoryBlock { Incarnation = Incarnation };

        fixture.Blocks.FailDeletes = false;
        await fixture.Log.DeleteAllAsync(fixture.History);
        Assert.Empty(fixture.Blocks.Stored);
    }

    [Fact]
    public void The_limits_refuse_values_that_would_keep_nothing()
    {
        RoomHistoryOptions options = new();
        Assert.Equal((1000, 1024L * 1024, null), (options.MaxEvents, options.MaxBytes, options.MaxAge));
        Assert.Throws<ArgumentOutOfRangeException>(() => options.MaxEvents = 0);
        Assert.Throws<ArgumentOutOfRangeException>(() => options.MaxBytes = 0);
        Assert.Throws<ArgumentOutOfRangeException>(() => options.MaxAge = TimeSpan.Zero);
    }
}
