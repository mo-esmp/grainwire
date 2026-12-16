﻿using GrainWire.Storage;
using Microsoft.Extensions.Logging;

namespace GrainWire.Internal;

/// <summary>
/// What a look for a command id in the sealed blocks found.
/// </summary>
internal enum DedupLookup
{
    /// <summary>The room does not remember the id: the command has not run, or is forgotten.</summary>
    NotFound,

    /// <summary>The command ran and committed: its outcome is <c>ok</c>, with the result found.</summary>
    Found,

    /// <summary>
    /// A block the look needed could not be read. Whether the command ran is not known now, so it must not run; the
    /// client retries.
    /// </summary>
    Unavailable,
}

/// <summary>
/// Looks up and records the commands a <see cref="DedupLog"/> remembers.
/// </summary>
internal static class CommandDedup
{
    /// <summary>
    /// Finds a remembered command.
    /// </summary>
    /// <returns>True when <paramref name="commandId"/> is remembered; <paramref name="result"/> is then the handler's result, or null when it returned none.</returns>
    public static bool TryFind(DedupLog log, string commandId, out byte[]? result)
    {
        // Newest first: a retry is most likely of a recent command.
        List<string> ids = log.CommandIds;
        for (int i = ids.Count - 1; i >= 0; i--)
        {
            if (ids[i] == commandId)
            {
                result = log.Results?.GetValueOrDefault(i) is { } stored ? Convert.FromBase64String(stored) : null;
                return true;
            }
        }

        result = null;
        return false;
    }

    /// <summary>
    /// Remembers a command that succeeded. What is remembered is bounded by sealing, not here
    /// (<see cref="CommandDedupLog.SealAndTrimAsync"/>).
    /// </summary>
    /// <param name="log">The player's log in the open block.</param>
    /// <param name="commandId">The command id, which the room does not remember yet.</param>
    /// <param name="result">The handler's serialized result, or null when it returned none.</param>
    /// <param name="now">When the command was handled, in UTC ticks.</param>
    public static void Remember(DedupLog log, string commandId, byte[]? result, long now)
    {
        log.CommandIds.Add(commandId);
        log.At.Add(now);
        if (result is not null)
        {
            (log.Results ??= [])[log.CommandIds.Count - 1] = Convert.ToBase64String(result);
        }
    }
}

/// <summary>
/// Keeps what a room remembers of its commands bounded: the open block in the room record (<see cref="RoomRecord{TState}.Dedup"/>)
/// is sealed into a block of its own once it is full, the record keeps an index of the sealed blocks
/// (<see cref="RoomRecord{TState}.DedupBlocks"/>), and blocks leave the index when they have aged out of the window
/// or when there are too many. The ids of the sealed blocks are held in memory, read at the activation's first look.
/// </summary>
/// <remarks>
/// One instance belongs to one activation of one room, and is used from that grain's turns only. See the design
/// "A bounded record for command de-duplication" (docs/specs/2026-12-16-bounded-command-dedup-amendment-design.md).
/// </remarks>
internal sealed class CommandDedupLog(IBlockStore<DedupBlock> blocks, RoomOptions options, ILogger log)
{
    /// <summary>The open block is sealed once it remembers this many commands, in the whole room.</summary>
    internal const int BlockCommands = 128;

    /// <summary>The open block is sealed once its results hold this many bytes, as stored (in base64).</summary>
    internal const int BlockResultBytes = 16 * 1024;

    /// <summary>
    /// While blocks cannot be stored, a command still commits until the open block holds this many blocks' worth;
    /// past it the command fails.
    /// </summary>
    internal const int MaxUnsealedBlocks = 4;

    /// <summary>How many blocks the activation's first look reads at once.</summary>
    internal const int ConcurrentReads = 8;

    private readonly SealedBlocks<DedupBlock> _sealed = new(blocks, "remembered commands", log);

    // Every id in the sealed blocks the index names and that were read, by player and id: the number of its block,
    // times two, plus one when its command returned a result. Null until the activation's first look builds it.
    private Dictionary<(string Player, string CommandId), long>? _ids;

    // The sealed block that was written or read last, for a retry that needs its result.
    private DedupBlock? _cached;
    private long _cachedNumber = -1;

    /// <summary>The most sealed blocks the index names: <see cref="RoomOptions.DedupCapacity"/> in whole blocks, at least one.</summary>
    internal int MaxBlocks => Math.Max(1, (int)Math.Min(int.MaxValue, ((long)options.DedupCapacity + BlockCommands - 1) / BlockCommands));

    /// <summary>
    /// Looks for a command id in the sealed blocks. The first look of the activation reads every block the index names
    /// that has not aged out, to learn their ids; a found id whose command returned a result reads its block again,
    /// unless it was the last one read.
    /// </summary>
    /// <param name="index">The record's index of sealed blocks.</param>
    /// <param name="incarnation">The room's incarnation, which every block it sealed carries.</param>
    /// <param name="player">The player who sent the command.</param>
    /// <param name="commandId">The command id.</param>
    /// <param name="now">The time now, in UTC ticks.</param>
    /// <returns>
    /// What was found, and the handler's result when it was found and the command returned one. A block that cannot be
    /// read gives <see cref="DedupLookup.Unavailable"/> and does not throw. A block that is missing, or is not the one
    /// the index names, is logged and its ids are forgotten.
    /// </returns>
    public async ValueTask<(DedupLookup Lookup, byte[]? Result)> FindAsync(DedupIndex index, string incarnation, string player, string commandId, long now)
    {
        if (_ids is null && !await BuildAsync(index, incarnation, now))
        {
            return (DedupLookup.Unavailable, null);
        }

        // BuildAsync sets the table when it succeeds.
        if (!_ids!.TryGetValue((player, commandId), out long entry))
        {
            return (DedupLookup.NotFound, null);
        }

        if ((entry & 1) == 0)
        {
            return (DedupLookup.Found, null);
        }

        long number = entry >> 1;
        DedupBlock? block = _cached;
        if (number != _cachedNumber)
        {
            try
            {
                block = await blocks.ReadAsync(number);
            }
            catch (Exception ex)
            {
                log.LogWarning(ex, "A block of remembered commands ({Block}) could not be read; the command waits.", number);
                return (DedupLookup.Unavailable, null);
            }

            if (!Matches(block, index, number, incarnation))
            {
                Lost(number);
                return (DedupLookup.NotFound, null);
            }

            _cached = block;
            _cachedNumber = number;
        }

        // Not null: the cached number is set only with a block, and a block read above passed Matches.
        if (block!.Entries.TryGetValue(player, out DedupLog? found) && CommandDedup.TryFind(found, commandId, out byte[]? result))
        {
            return (DedupLookup.Found, result);
        }

        // The block matched its seal and still lacks the id: it is not the block that was read for the table.
        Lost(number);
        return (DedupLookup.NotFound, null);
    }

    /// <summary>
    /// Seals the open block when it is full, then lets go of the blocks that aged out or are too many. Call once per
    /// commit that saves, after the commands are remembered and before the record is saved.
    /// </summary>
    /// <returns>
    /// False when the open block is full and could not be stored, and it holds <see cref="MaxUnsealedBlocks"/> blocks'
    /// worth: the caller must not save the record. A block that cannot be stored below that leaves the record as it was
    /// and returns true: the next commit tries again.
    /// </returns>
    public async ValueTask<bool> SealAndTrimAsync<TState>(RoomRecord<TState> record, long now) where TState : class, new()
    {
        Dictionary<string, DedupLog> open = record.Dedup;
        int count = 0;
        long bytes = 0;
        long newest = long.MinValue;
        foreach (DedupLog player in open.Values)
        {
            count += player.CommandIds.Count;
            if (player.At.Count > 0)
            {
                newest = Math.Max(newest, player.At[^1]);
            }

            if (player.Results is { } results)
            {
                foreach (string result in results.Values)
                {
                    bytes += result.Length;
                }
            }
        }

        if (count >= BlockCommands || bytes >= BlockResultBytes)
        {
            DedupIndex index = record.DedupBlocks ?? new DedupIndex();
            long number = index.NextBlock;

            // The block takes the open block itself: the record gets a new, empty one. The seal ties the stored block
            // to this record, as the history's does.
            DedupBlock block = new() { Incarnation = record.Incarnation, Seal = Random.Shared.NextInt64(), Entries = open };
            try
            {
                await _sealed.WriteAsync(number, block.Seal, block);
            }
            catch (Exception ex)
            {
                if (count >= MaxUnsealedBlocks * BlockCommands || bytes >= MaxUnsealedBlocks * (long)BlockResultBytes)
                {
                    log.LogError(ex, "A block of remembered commands ({Block}) could not be stored, and the record holds {Count} unsealed commands; the command fails.", number, count);
                    return false;
                }

                log.LogWarning(ex, "A block of remembered commands ({Block}) could not be stored; its commands stay in the record and the next commit tries again.", number);
                Trim(record.DedupBlocks, now);
                return true;
            }

            index.Seals.Add(block.Seal);
            index.Counts.Add(count);
            index.NewestAt.Add(newest);
            index.NextBlock = number + 1;
            record.DedupBlocks = index;
            record.Dedup = [];
            if (_ids is not null)
            {
                Add(_ids, number, block);
            }

            _cached = block;
            _cachedNumber = number;
        }

        Trim(record.DedupBlocks, now);
        return true;
    }

    /// <summary>
    /// Says that nothing is to be done about the block <see cref="SealAndTrimAsync"/> stored: the record that names it
    /// was saved.
    /// </summary>
    public void SealSettled() => _sealed.Settled();

    /// <summary>
    /// Puts the log in step with a record that was reloaded after its save failed: deletes the block that
    /// <see cref="SealAndTrimAsync"/> stored unless the reloaded record names it, and forgets the ids it holds in
    /// memory, so that the next look reads them again from the reloaded index.
    /// </summary>
    /// <param name="saved">The index of the reloaded record, or null when it has none.</param>
    /// <param name="reloaded">False when the record could not be read either: then nothing is known, and the block is left alone.</param>
    public async ValueTask AfterFailedSaveAsync(DedupIndex? saved, bool reloaded)
    {
        if (reloaded)
        {
            await _sealed.DiscardAsync((number, seal) => saved is not null && number >= saved.FirstIndexed && number < saved.NextBlock
                && saved.Seals[(int)(number - saved.FirstIndexed)] == seal);
        }
        else
        {
            _sealed.Settled();
        }

        _ids = null;
        _cached = null;
        _cachedNumber = -1;
    }

    /// <summary>Whether blocks have left <paramref name="index"/> and still wait for their delete.</summary>
    public static bool HasDropped(DedupIndex index) => index.StoredFrom < index.FirstIndexed;

    /// <summary>
    /// Deletes stored blocks that left the index, oldest first, a few per call (see
    /// <see cref="SealedBlocks{TBlock}.DeleteDroppedAsync"/>). Call after the record that dropped them is saved.
    /// </summary>
    public async ValueTask DeleteDroppedAsync(DedupIndex index) =>
        index.StoredFrom = await _sealed.DeleteDroppedAsync(index.StoredFrom, index.FirstIndexed);

    /// <summary>
    /// Deletes every stored block of a room that has been closed. Failures are logged: a block left behind names its
    /// incarnation, so no later room reads it.
    /// </summary>
    public ValueTask DeleteAllAsync(DedupIndex index) => _sealed.DeleteAllAsync(index.StoredFrom, index.NextBlock);

    // Reads every block the index names that has not aged out, a few at a time, and builds the table of their ids.
    // A block that cannot be read fails the build; one that is missing or does not match is logged and left out.
    private async ValueTask<bool> BuildAsync(DedupIndex index, string incarnation, long now)
    {
        long cutoff = now - options.DedupWindow.Ticks;
        long first = index.FirstIndexed;
        List<long> wanted = [];
        for (int i = 0; i < index.Seals.Count; i++)
        {
            // An aged-out block leaves the index at the next commit that saves; its ids are not needed before then.
            if (index.NewestAt[i] >= cutoff)
            {
                wanted.Add(first + i);
            }
        }

        Dictionary<(string Player, string CommandId), long> ids = [];
        for (int start = 0; start < wanted.Count; start += ConcurrentReads)
        {
            long[] numbers = [.. wanted.Skip(start).Take(ConcurrentReads)];
            DedupBlock?[] read;
            try
            {
                // Only the storage calls run concurrently; what they return is taken here, on the grain's scheduler.
                read = await Task.WhenAll(numbers.Select(blocks.ReadAsync));
            }
            catch (Exception ex)
            {
                log.LogWarning(ex, "The blocks of remembered commands could not be read; commands wait until they can be.");
                return false;
            }

            for (int i = 0; i < numbers.Length; i++)
            {
                if (Matches(read[i], index, numbers[i], incarnation))
                {
                    // Matches checked that the block is there.
                    Add(ids, numbers[i], read[i]!);
                }
                else
                {
                    log.LogError("A block of remembered commands ({Block}) is missing or is not the one the room sealed; its commands are forgotten.", numbers[i]);
                }
            }
        }

        _ids = ids;
        return true;
    }

    private static bool Matches(DedupBlock? block, DedupIndex index, long number, string incarnation)
    {
        long i = number - index.FirstIndexed;
        if (block is null || i < 0 || i >= index.Seals.Count || block.Incarnation != incarnation || block.Seal != index.Seals[(int)i])
        {
            return false;
        }

        int count = 0;
        foreach (DedupLog player in block.Entries.Values)
        {
            count += player.CommandIds.Count;
        }

        return count == index.Counts[(int)i];
    }

    private static void Add(Dictionary<(string Player, string CommandId), long> ids, long number, DedupBlock block)
    {
        foreach ((string player, DedupLog entries) in block.Entries)
        {
            for (int i = 0; i < entries.CommandIds.Count; i++)
            {
                ids[(player, entries.CommandIds[i])] = (number * 2) + (entries.Results?.ContainsKey(i) == true ? 1 : 0);
            }
        }
    }

    // A block found missing or changed after the table was built: its ids are forgotten, as at the build.
    private void Lost(long number)
    {
        log.LogError("A block of remembered commands ({Block}) is missing or is not the one the room sealed; its commands are forgotten.", number);
        Forget(number, number + 1);
    }

    // Takes the ids of the blocks numbered from first up to end out of the table.
    private void Forget(long first, long end)
    {
        if (_ids is not null)
        {
            foreach (KeyValuePair<(string Player, string CommandId), long> id in _ids)
            {
                long number = id.Value >> 1;
                if (number >= first && number < end)
                {
                    _ids.Remove(id.Key);
                }
            }
        }

        if (_cachedNumber >= first && _cachedNumber < end)
        {
            _cached = null;
            _cachedNumber = -1;
        }
    }

    // Blocks leave the index oldest first while their newest command is older than the window, or while there are
    // more than MaxBlocks. A block leaves only when all of its commands have aged out, unless the cap pushes it out.
    // They stay reachable through StoredFrom until DeleteDroppedAsync deletes them.
    private void Trim(DedupIndex? index, long now)
    {
        if (index is null)
        {
            return;
        }

        long cutoff = now - options.DedupWindow.Ticks;
        int count = index.Seals.Count;
        int drop = 0;
        while (drop < count && (count - drop > MaxBlocks || index.NewestAt[drop] < cutoff))
        {
            drop++;
        }

        if (drop == 0)
        {
            return;
        }

        long first = index.FirstIndexed;
        Forget(first, first + drop);
        index.Seals.RemoveRange(0, drop);
        index.Counts.RemoveRange(0, drop);
        index.NewestAt.RemoveRange(0, drop);
    }
}
