using GrainWire.Protocol;
using GrainWire.Storage;
using Microsoft.Extensions.Logging;

namespace GrainWire.Internal;

/// <summary>
/// What a read of a room's kept events found.
/// </summary>
/// <param name="Events">The events addressed to the reader, oldest first, or null when there are none.</param>
/// <param name="CoveredFrom">
/// The lowest position the read looked at: every kept event addressed to the reader from here up to the end of the
/// range is in <paramref name="Events"/>.
/// </param>
/// <param name="Floor">The position of the oldest kept event that can still be read.</param>
/// <param name="Failed">True when the read stopped because a sealed block could not be read.</param>
internal readonly record struct HistoryRead(List<KeptEvent>? Events, long CoveredFrom, long Floor, bool Failed);

/// <summary>
/// Keeps and reads a room's events. It works on the <see cref="RoomHistory"/> of the room record, which holds the
/// open block and the index, and on a block store, which holds the sealed blocks.
/// </summary>
/// <remarks>
/// One instance belongs to one activation of one room, and is used from that grain's turns only.
/// </remarks>
internal sealed class RoomHistoryLog(IHistoryBlockStore blocks, RoomHistoryOptions options, ILogger log)
{
    /// <summary>The open block is sealed once it holds this many events.</summary>
    internal const int BlockEvents = 64;

    /// <summary>The open block is sealed once its events hold this many payload bytes.</summary>
    internal const int BlockBytes = 16 * 1024;

    /// <summary>The most events one catch-up or one page of history holds.</summary>
    internal const int PageEvents = 100;

    /// <summary>The events of a page of history when the client names no limit.</summary>
    internal const int DefaultPageEvents = 50;

    /// <summary>The most payload bytes one catch-up or one page holds, beyond its first event.</summary>
    internal const int PageBytes = 32 * 1024;

    /// <summary>The most sealed blocks one read takes from the store.</summary>
    internal const int MaxBlockReads = 4;

    /// <summary>
    /// The most blocks one call of <see cref="DeleteDroppedAsync"/> deletes. A delete is a read and a clear in the
    /// room's turn, and a limit can push hundreds of blocks out at once; the rest wait for the next commits.
    /// </summary>
    internal const int MaxDeletesPerCommit = 16;

    // The sealed block that was written or read last. Paging through one block then reads the store once, and a
    // catch-up that reaches just past the open block reads it not at all.
    private HistoryBlock? _cached;
    private long _cachedNumber = -1;

    // The number and the seal of a block that was stored by a commit whose record is not saved yet, or null. Until
    // the record is saved nothing names that block (see SealSaved and DiscardSealAsync).
    private (long Number, long Seal)? _unsavedSeal;

    /// <summary>
    /// Adds one event to the open block and returns its history position.
    /// </summary>
    public static long Append(RoomHistory history, string type, byte[]? data, string? only, string? except, long now)
    {
        history.Open.Add(new HistoryEntry { Type = type, Data = data, At = now, Only = only, Except = except });
        return history.Head;
    }

    /// <summary>
    /// Seals the open block when it is full, then applies the limits. Call once per commit, after the appends and
    /// before the record is saved.
    /// </summary>
    /// <exception cref="Exception">
    /// The block could not be stored. The history holds the appended events and is otherwise unchanged; the caller
    /// must not save it.
    /// </exception>
    public async ValueTask SealAndTrimAsync(RoomHistory history, string incarnation, long now)
    {
        List<HistoryEntry> open = history.Open;
        long openBytes = PayloadBytes(open);
        if (open.Count >= BlockEvents || openBytes >= BlockBytes)
        {
            // The block takes the list itself: the record gets a new, empty one.
            // The seal is what ties the stored block to this record. Should anything else write a block under this
            // number later (an activation that should no longer exist, say), the record no longer matches it, and
            // its events, which this room never committed, are not read.
            long number = history.NextBlock;
            HistoryBlock block = new()
            {
                Incarnation = incarnation, First = history.OpenFirst, Entries = open, Seal = Random.Shared.NextInt64(),
            };
            await blocks.WriteAsync(number, block);
            history.Blocks.Add(new HistoryBlockInfo
            {
                Number = number,
                First = block.First,
                Count = open.Count,
                Bytes = openBytes,
                NewestAt = open[^1].At,
                Seal = block.Seal,
            });
            history.NextBlock = number + 1;
            history.OpenFirst += open.Count;
            history.Open = [];
            openBytes = 0;
            _cached = block;
            _cachedNumber = number;
            _unsavedSeal = (number, block.Seal);
        }

        Trim(history, openBytes, now);
    }

    /// <summary>
    /// Says that nothing is to be done about the block <see cref="SealAndTrimAsync"/> stored: the record that names it
    /// was saved, or whether it was saved cannot be told.
    /// </summary>
    public void SealSettled() => _unsavedSeal = null;

    /// <summary>
    /// Deletes the block that <see cref="SealAndTrimAsync"/> stored when the save of the record failed, unless the
    /// record that is in storage names it. Call with the history of the record as it was reloaded after the failure.
    /// </summary>
    /// <remarks>
    /// A storage provider can save the record and still report a failure, a timeout for one. The reloaded record then
    /// names the block, with every event it holds, and the block must stay. Only a block that the stored record does
    /// not name is taken away: it would otherwise stay in storage with nothing pointing at it, and when the failed
    /// commit was the room's first to keep anything, not even a later close would find it. A delete that fails is
    /// logged: the block is then written over by the next seal, or deleted when the room closes.
    /// </remarks>
    /// <param name="saved">The history of the reloaded record, or null when that record has none.</param>
    public async ValueTask DiscardSealAsync(RoomHistory? saved)
    {
        if (_unsavedSeal is not { } stored)
        {
            return;
        }

        _unsavedSeal = null;
        if (saved is not null)
        {
            foreach (HistoryBlockInfo info in saved.Blocks)
            {
                if (info.Number == stored.Number && info.Seal == stored.Seal)
                {
                    return;
                }
            }
        }

        if (_cachedNumber == stored.Number)
        {
            _cached = null;
            _cachedNumber = -1;
        }

        try
        {
            await blocks.DeleteAsync(stored.Number);
        }
        catch (Exception ex)
        {
            log.LogWarning(ex, "A block of kept events ({Block}) of a commit that was not saved could not be deleted.", stored.Number);
        }
    }

    /// <summary>Whether blocks have left the index of <paramref name="history"/> and still wait for their delete.</summary>
    public static bool HasDropped(RoomHistory history) => history.StoredFrom < FirstIndexed(history);

    /// <summary>
    /// Deletes stored blocks that left the index, oldest first, at most <see cref="MaxDeletesPerCommit"/> of them.
    /// Call after the record that dropped them is saved. A block whose delete fails, and every block after it, stays
    /// reachable through <see cref="RoomHistory.StoredFrom"/> and is tried again at the next call.
    /// </summary>
    public async ValueTask DeleteDroppedAsync(RoomHistory history)
    {
        long end = FirstIndexed(history);
        for (int deleted = 0; deleted < MaxDeletesPerCommit && history.StoredFrom < end; deleted++)
        {
            long number = history.StoredFrom;
            try
            {
                await blocks.DeleteAsync(number);
            }
            catch (Exception ex)
            {
                log.LogWarning(ex, "A block of kept events ({Block}) could not be deleted; it is tried again later.", number);
                return;
            }

            history.StoredFrom = number + 1;
        }
    }

    /// <summary>
    /// Deletes every stored block of a room that has been closed. Failures are logged: a block left behind names its
    /// incarnation, so no later room reads it.
    /// </summary>
    public async ValueTask DeleteAllAsync(RoomHistory history)
    {
        // From the oldest block that may still be stored up to the number the next block would get. A block can be
        // stored under that last number which no record names: one sealed by a commit whose save of the record failed.
        for (long number = history.StoredFrom; number <= history.NextBlock; number++)
        {
            try
            {
                await blocks.DeleteAsync(number);
            }
            catch (Exception ex)
            {
                log.LogWarning(ex, "A block of kept events ({Block}) of a closed room could not be deleted.", number);
            }
        }
    }

    /// <summary>
    /// Reads the kept events addressed to <paramref name="player"/> with a position above <paramref name="after"/>
    /// and below <paramref name="before"/>: the newest of them, up to <paramref name="limit"/> events,
    /// <see cref="PageBytes"/> of payload and <see cref="MaxBlockReads"/> blocks from the store.
    /// </summary>
    /// <returns>What was found. A sealed block that cannot be read ends the read; it does not throw.</returns>
    public async ValueTask<HistoryRead> ReadAsync(RoomHistory history, string incarnation, string player, long after, long before, int limit, long now)
    {
        long cutoff = options.MaxAge is { } age ? now - age.Ticks : long.MinValue;
        long floor = history.First;
        long lower = Math.Max(after + 1, floor);
        long position = Math.Min(before - 1, history.Head);
        List<KeptEvent>? events = null;
        int bytes = 0;
        int reads = 0;
        bool failed = false;
        HistoryBlock? block = null;
        int index = -1;

        // Newest first, so that what does not fit is the oldest part.
        while (position >= lower)
        {
            HistoryEntry entry;
            if (position >= history.OpenFirst)
            {
                entry = history.Open[(int)(position - history.OpenFirst)];
            }
            else
            {
                if (block is null || position < block.First)
                {
                    // The first sealed block a read needs is found by its position; after it, each block is the
                    // one before the last. A page far back in a long history does not walk the index to get there.
                    index = block is null ? FindBlock(history.Blocks, position) : index - 1;
                    if (index < 0 || position < history.Blocks[index].First || position >= history.Blocks[index].First + history.Blocks[index].Count)
                    {
                        // The index has no block for this position. It cannot be read, whatever the reason.
                        failed = true;
                        break;
                    }

                    HistoryBlockInfo info = history.Blocks[index];
                    if (info.Number == _cachedNumber)
                    {
                        block = _cached;
                    }
                    else
                    {
                        if (reads == MaxBlockReads)
                        {
                            break;
                        }

                        reads++;
                        block = await LoadAsync(info, incarnation);
                    }

                    if (block is null)
                    {
                        failed = true;
                        break;
                    }
                }

                entry = block.Entries[(int)(position - block.First)];
            }

            if (entry.At < cutoff)
            {
                // Entries are in time order: everything from here down is past the age limit too.
                floor = position + 1;
                break;
            }

            if (entry.IsFor(player))
            {
                int size = entry.Data?.Length ?? 0;
                if (events is not null && bytes + size > PageBytes)
                {
                    break;
                }

                (events ??= []).Add(new KeptEvent { Type = entry.Type, History = position, Data = entry.Data });
                bytes += size;
                if (events.Count >= limit)
                {
                    // The page is full. The read ends here and not at the next event for this reader, which could
                    // be several blocks further back: what lies below is left for the next page.
                    position--;
                    break;
                }
            }

            position--;
        }

        events?.Reverse();
        return new HistoryRead(events, position + 1, floor, failed);
    }

    /// <summary>
    /// The index of the sealed block that holds <paramref name="position"/>: the last one that starts at or before
    /// it. -1 when every block starts after it.
    /// </summary>
    private static int FindBlock(List<HistoryBlockInfo> sealedBlocks, long position)
    {
        int low = 0;
        int high = sealedBlocks.Count - 1;
        int found = -1;
        while (low <= high)
        {
            int middle = low + ((high - low) / 2);
            if (sealedBlocks[middle].First <= position)
            {
                found = middle;
                low = middle + 1;
            }
            else
            {
                high = middle - 1;
            }
        }

        return found;
    }

    /// <summary>The number of the oldest block the index still names, or the next block's number when it names none.</summary>
    private static long FirstIndexed(RoomHistory history) => history.Blocks.Count > 0 ? history.Blocks[0].Number : history.NextBlock;

    private async ValueTask<HistoryBlock?> LoadAsync(HistoryBlockInfo info, string incarnation)
    {
        HistoryBlock? block;
        try
        {
            block = await blocks.ReadAsync(info.Number);
        }
        catch (Exception ex)
        {
            log.LogWarning(ex, "A block of kept events ({Block}) could not be read.", info.Number);
            return null;
        }

        // A block of another incarnation, or one that does not match the index, was left behind by an earlier room
        // or written by something other than the commit that sealed this one, and the one the index names is missing.
        if (block is null || block.Incarnation != incarnation || block.Seal != info.Seal || block.First != info.First || block.Entries.Count != info.Count)
        {
            log.LogWarning("A block of kept events ({Block}) is missing or is not the one the room sealed.", info.Number);
            return null;
        }

        _cached = block;
        _cachedNumber = info.Number;
        return block;
    }

    private void Trim(RoomHistory history, long openBytes, long now)
    {
        List<HistoryBlockInfo> sealedBlocks = history.Blocks;
        long first = Math.Max(history.First, history.Head - options.MaxEvents + 1);

        // Bytes and age are applied block by block: the oldest sealed blocks go, the open block stays.
        long total = openBytes;
        foreach (HistoryBlockInfo info in sealedBlocks)
        {
            total += info.Bytes;
        }

        // The newest sealed block stays whatever the limit: a limit below the size of a block, or one event larger
        // than the limit, would otherwise empty the history at every seal.
        int drop = 0;
        while (drop < sealedBlocks.Count - 1 && total > options.MaxBytes)
        {
            total -= sealedBlocks[drop].Bytes;
            drop++;
        }

        if (options.MaxAge is { } age)
        {
            long cutoff = now - age.Ticks;
            while (drop < sealedBlocks.Count && sealedBlocks[drop].NewestAt < cutoff)
            {
                drop++;
            }
        }

        while (drop < sealedBlocks.Count && sealedBlocks[drop].First + sealedBlocks[drop].Count <= first)
        {
            drop++;
        }

        if (drop > 0)
        {
            // The blocks leave the index and stay reachable: StoredFrom still names the oldest of them, and moves
            // up only as each one is deleted (DeleteDroppedAsync). However many go at once, none is forgotten.
            HistoryBlockInfo last = sealedBlocks[drop - 1];
            first = Math.Max(first, last.First + last.Count);
            sealedBlocks.RemoveRange(0, drop);
        }

        history.First = first;

        // Entries of the open block below the first readable position are let go, so the record does not carry them.
        if (first > history.OpenFirst)
        {
            int remove = (int)Math.Min(first - history.OpenFirst, history.Open.Count);
            history.Open.RemoveRange(0, remove);
            history.OpenFirst += remove;
        }
    }

    private static long PayloadBytes(List<HistoryEntry> entries)
    {
        long bytes = 0;
        foreach (HistoryEntry entry in entries)
        {
            bytes += entry.Data?.Length ?? 0;
        }

        return bytes;
    }
}
