using GrainWire.Storage;
using Microsoft.Extensions.Logging;

namespace GrainWire.Internal;

/// <summary>
/// What a look for a command id found.
/// </summary>
internal enum DedupLookup
{
    /// <summary>The room does not remember the id: the command has not run, or is forgotten.</summary>
    NotFound,

    /// <summary>The command ran and committed: its outcome is <c>ok</c>, with the result found.</summary>
    Found,

    /// <summary>
    /// The room cannot tell now whether the command ran, or it ran and its result is not kept. It must not run; the
    /// client retries, and in the end reports that the outcome is unknown.
    /// </summary>
    Unavailable,
}

/// <summary>
/// A command that succeeded, to be remembered by the commit that saves it.
/// </summary>
/// <param name="Player">The player who sent it.</param>
/// <param name="CommandId">Its command id.</param>
/// <param name="Result">The handler's serialized result, or null when it returned none.</param>
internal readonly record struct DedupEntry(string Player, string CommandId, byte[]? Result);

/// <summary>
/// Keeps what a room remembers of its commands bounded, whatever the command rate and the number of members.
/// </summary>
/// <remarks>
/// <para>
/// The record holds the open block of ids (<see cref="RoomRecord{TState}.Dedup"/>) and the open chunk of results
/// (<see cref="RoomRecord{TState}.DedupResults"/>). Each is sealed into a stored state of its own before an entry
/// would take it past its ceiling, and the record keeps an index of each kind (<see cref="RoomRecord{TState}.DedupBlocks"/>).
/// Blocks leave an index when they have aged out of the window, or when there are too many. Ids and results are sealed
/// and dropped apart, so a large result never shortens how long an id is remembered, and an activation reads ids
/// without reading results.
/// </para>
/// <para>
/// The activation holds the ids of the sealed blocks in a table, read when a command first needs them. The table
/// always describes the index of the last record saved: what a commit seals or trims is applied to it only once the
/// save has succeeded.
/// </para>
/// <para>
/// One instance belongs to one activation of one room, and is used from that grain's turns only. See the design
/// "A bounded record for command de-duplication" (docs/specs/2026-12-16-bounded-command-dedup-amendment-design.md).
/// </para>
/// <para>
/// A block or chunk that cannot be written is logged here, and <c>writeFailed</c> is called with the exception each
/// time, also when the commit goes on and tries again later.
/// </para>
/// </remarks>
internal sealed class CommandDedupLog(
    IBlockStore<DedupBlock> blocks, IBlockStore<DedupResultChunk> chunks, RoomOptions options, TimeProvider time, RoomLog log,
    Action<Exception>? writeFailed = null)
{
    /// <summary>The open block of ids is sealed before it would hold more than this many commands.</summary>
    internal const int BlockCommands = 128;

    /// <summary>The open block of ids is sealed before its ids and player keys would pass this many characters.</summary>
    internal const int BlockIdChars = 16 * 1024;

    /// <summary>
    /// The fewest commands a sealed block of ids holds when each command's id and key come to at most 512 characters
    /// (the gateway allows 384: an id of 128 and a key of 256). A block is sealed by its characters only when the next
    /// entry would take it past <see cref="BlockIdChars"/>, so it holds more than 15,872 characters, in entries of at
    /// most 512.
    /// </summary>
    internal const int MinBlockCommands = 32;

    /// <summary>The largest result kept, in bytes. A larger one is not kept, and its retry is answered unavailable.</summary>
    internal const int ChunkResultBytes = 16 * 1024;

    /// <summary>
    /// The open chunk of results is sealed before its results would pass this many bytes as stored: each result in
    /// base64 with its quotes and separator (<see cref="StoredBytes(int)"/>). It is what the largest result takes, so
    /// a chunk holds one result of <see cref="ChunkResultBytes"/>, or about 3,100 of one byte.
    /// </summary>
    internal const int ChunkStoredBytes = (4 * ((ChunkResultBytes + 2) / 3)) + 3;

    /// <summary>The most sealed chunks of results the index names: 2 MiB of results.</summary>
    internal const int MaxChunks = 128;

    /// <summary>
    /// While blocks cannot be stored, a command still commits until its entry would take the open block or the open
    /// chunk past this many times its ceiling; past it the command fails.
    /// </summary>
    internal const int MaxUnsealedBlocks = 4;

    /// <summary>The most blocks of ids, and the most chunks of results, one commit seals.</summary>
    internal const int MaxSealsPerCommit = 4;

    /// <summary>How many blocks of ids a look reads at once.</summary>
    internal const int ConcurrentReads = 8;

    /// <summary>How long a look waits after a failed read before it reads again; it doubles with every failure.</summary>
    internal static readonly TimeSpan FirstReadDelay = TimeSpan.FromSeconds(1);

    /// <summary>The longest wait after failed reads.</summary>
    internal static readonly TimeSpan MaxReadDelay = TimeSpan.FromSeconds(30);

    private readonly SealedBlocks<DedupBlock> _sealedIds = new(blocks, "remembered commands", log);
    private readonly SealedBlocks<DedupResultChunk> _sealedResults = new(chunks, "results of remembered commands", log);

    // The ids of the sealed blocks that were read or sealed: the number of each one's block and where its result is.
    // An entry counts only while the index names its block with the seal in _read.
    private readonly Dictionary<(string Player, string CommandId), (long Block, long Result)> _ids = [];

    // The seal of each block whose ids are in _ids, and of each block found missing or not the one the index names.
    private readonly Dictionary<long, long> _read = [];
    private readonly Dictionary<long, long> _unknown = [];

    // Blocks this commit sealed, whose ids join the table once the record that names them is saved.
    private readonly List<(long Number, long Seal, DedupLog Entries)> _pending = [];

    // Chunks of results found missing or not the ones the index names, by number, with their seal.
    private readonly Dictionary<long, long> _lostChunks = [];

    // Below this number the table holds nothing of any block, and _lostChunks nothing of any chunk.
    private long _purgedBelow;
    private long _chunksPurgedBelow;

    // The NextBlock of the index of ids for which the table is complete: every block it names was read or sealed here,
    // or has aged out, and none is unknown. -1 while it is not known to be complete. A look then scans nothing.
    private long _completeThrough = -1;

    // The open chunk of results whose stored bytes _openResultBytes counts. Another list, a reloaded record's, is
    // counted again once.
    private List<string>? _openResults;
    private long _openResultBytes;

    // After a failed read: when the next read may be made, and the wait after the next failure.
    private long _readAfter;
    private TimeSpan _readDelay;

    // The chunk of results that was written or read last, for a retry that needs its result.
    private DedupResultChunk? _cached;
    private long _cachedNumber = -1;

    /// <summary>
    /// The most sealed blocks of ids the index names, whatever they hold: <see cref="RoomOptions.DedupCapacity"/> in
    /// blocks of <see cref="MinBlockCommands"/>, at least one. Blocks leave by the commands they hold (see
    /// <see cref="Trim"/>); this bound is reached only by blocks of commands whose ids and keys pass 512 characters.
    /// </summary>
    internal int MaxBlocks => Math.Max(1, (int)Math.Min(int.MaxValue, ((long)options.DedupCapacity + MinBlockCommands - 1) / MinBlockCommands));

    /// <summary>
    /// Looks for a command id: in the open block, then in the sealed blocks, whose ids are read the first time they
    /// are needed; then for its result.
    /// </summary>
    /// <returns>
    /// What was found, and the handler's result when it was found and the command returned one. A block of ids that
    /// cannot be read, or that is missing or not the one the index names while it has not aged out, gives
    /// <see cref="DedupLookup.Unavailable"/> for every command: the id could be in it. So does a found command whose
    /// result is not kept or cannot be read. Nothing here throws.
    /// </returns>
    public async ValueTask<(DedupLookup Lookup, byte[]? Result)> FindAsync<TState>(RoomRecord<TState> record, string player, string commandId, long now)
        where TState : class, new()
    {
        if (IndexOf(record.Dedup, player, commandId) is { } open)
        {
            return await ResultAsync(record, ResultOf(record.Dedup, open));
        }

        if (record.DedupBlocks is not { } index || index.Ids.Seals.Count == 0)
        {
            return (DedupLookup.NotFound, null);
        }

        if (!await ReadIdsAsync(index.Ids, record.Incarnation ?? "", now))
        {
            return (DedupLookup.Unavailable, null);
        }

        if (_ids.TryGetValue((player, commandId), out (long Block, long Result) found)
            && index.Ids.SealOf(found.Block) is { } seal && _read.TryGetValue(found.Block, out long read) && read == seal)
        {
            return await ResultAsync(record, found.Result);
        }

        return (DedupLookup.NotFound, null);
    }

    /// <summary>
    /// Seals what would pass its ceiling, remembers <paramref name="entry"/>, and lets go of the blocks that aged out or
    /// are too many. Call once per commit that saves, before the record is saved.
    /// </summary>
    /// <param name="record">The room record.</param>
    /// <param name="entry">The command to remember, or null when the commit remembers none.</param>
    /// <param name="now">The time now, in UTC ticks.</param>
    /// <returns>
    /// False when a block could not be stored and the entry would take the open block or chunk past
    /// <see cref="MaxUnsealedBlocks"/> times its ceiling: the caller must not save the record. A block that cannot be
    /// stored below that leaves its entries open and returns true: the next commit tries again.
    /// </returns>
    public async ValueTask<bool> SealAndAddAsync<TState>(RoomRecord<TState> record, DedupEntry? entry, long now) where TState : class, new()
    {
        string incarnation = record.Incarnation ?? "";

        // Null until the first seal: a room that never seals writes no index, and a commit before then makes none.
        DedupIndex? index = record.DedupBlocks;

        // Ids: seal whole blocks of the usual size from the front of the open block while the new entry would not fit.
        int entryCount = entry is null ? 0 : 1;
        int entryChars = entry is { } e ? e.CommandId.Length + (record.Dedup.Players.Contains(e.Player) ? 0 : e.Player.Length) : 0;
        bool idsFailed = false;
        for (int seals = 0; seals < MaxSealsPerCommit && record.Dedup.Count > 0
            && (record.Dedup.Count + entryCount > BlockCommands || IdChars(record.Dedup) + entryChars > BlockIdChars); seals++)
        {
            DedupLog open = record.Dedup;
            int take = FittingPrefix(open);
            DedupLog sealedPart = Slice(open, 0, take);
            long number = index?.Ids.NextBlock ?? 0;
            DedupBlock block = new() { Incarnation = incarnation, Seal = Random.Shared.NextInt64(), Entries = sealedPart };
            try
            {
                await _sealedIds.WriteAsync(number, block.Seal, block);
            }
            catch (Exception ex)
            {
                log.Logger.LogWarning(log.Exception(ex), "A block of remembered commands ({Block}) of room {RoomType}/{Room} could not be stored; its commands stay in the record and the next commit tries again.", number, log.RoomType, log.Room());
                writeFailed?.Invoke(ex);
                idsFailed = true;
                break;
            }

            index ??= new DedupIndex();
            index.Ids.Seals.Add(block.Seal);
            index.Ids.Counts.Add(take);
            index.Ids.NewestAt.Add(sealedPart.At[^1]);
            index.Ids.NextBlock = number + 1;
            record.DedupBlocks = index;
            record.Dedup = Slice(open, take, open.Count - take);
            entryChars = entry is { } again ? again.CommandId.Length + (record.Dedup.Players.Contains(again.Player) ? 0 : again.Player.Length) : 0;
            _pending.Add((number, block.Seal, sealedPart));
        }

        if (idsFailed && entry is not null
            && (record.Dedup.Count + 1 > MaxUnsealedBlocks * BlockCommands || IdChars(record.Dedup) + entryChars > MaxUnsealedBlocks * BlockIdChars))
        {
            log.Logger.LogError("Blocks of remembered commands of room {RoomType}/{Room} could not be stored, and the record holds {Count} unsealed commands; the command fails.", log.RoomType, log.Room(), record.Dedup.Count);
            return false;
        }

        // Results: the same, by their stored size. A result larger than ChunkResultBytes is not kept at all.
        long code = 0;
        int resultBytes = entry?.Result is { } result && result.Length <= ChunkResultBytes ? StoredBytes(result.Length) : 0;
        if (entry?.Result is { Length: > ChunkResultBytes })
        {
            code = -1;
        }

        if (!await SealResultsAsync(record, incarnation, resultBytes, now))
        {
            return false;
        }

        if (entry is { } add)
        {
            if (add.Result is { } kept && code == 0)
            {
                List<string> chunk = record.DedupResults ??= [];
                long bytes = OpenResultBytes(chunk);
                code = (record.DedupBlocks is { } sealedIndex ? OpenChunkFirst(sealedIndex) : 1) + chunk.Count;
                chunk.Add(Convert.ToBase64String(kept));
                _openResultBytes = bytes + resultBytes;
            }

            Append(record.Dedup, add.Player, add.CommandId, now, code);
        }

        if (record.DedupBlocks is { } trimmed)
        {
            long cutoff = now - options.DedupWindow.Ticks;
            Trim(trimmed.Ids, cutoff, MaxBlocks, options.DedupCapacity);
            trimmed.ResultsFirst += Trim(trimmed.Results, cutoff, MaxChunks, long.MaxValue);
        }

        return true;
    }

    /// <summary>
    /// Says that the record <see cref="SealAndAddAsync"/> changed was saved (or, for a room without storage, that the
    /// commit is done): the table takes the blocks it sealed and lets go of those it trimmed.
    /// </summary>
    /// <param name="saved">The index of the record that was saved, or null when it has none.</param>
    public void Saved(DedupIndex? saved)
    {
        // The table stays complete when it was complete up to the first block sealed here: the blocks sealed here are
        // the next numbers, and their ids join it now.
        long through = _completeThrough;
        foreach ((long number, long seal, DedupLog entries) in _pending)
        {
            AddToTable(number, seal, entries);
            through = through == number ? number + 1 : -1;
        }

        _completeThrough = saved is not null && through == saved.Ids.NextBlock ? through : -1;
        _pending.Clear();
        _sealedIds.Settled();
        _sealedResults.Settled();
        Purge(saved);
    }

    /// <summary>
    /// Puts the log in step with the record reloaded after its save failed: deletes each block and chunk this commit
    /// stored that the reloaded record does not name, and keeps the table describing the reloaded index. If that index
    /// names what this commit sealed, the save happened after all, and the table takes it.
    /// </summary>
    /// <param name="saved">The index of the reloaded record, or null when it has none.</param>
    /// <param name="reloaded">False when the record could not be read either: then nothing is known, the blocks are left alone, and the table is emptied.</param>
    public async ValueTask AfterFailedSaveAsync(DedupIndex? saved, bool reloaded)
    {
        _cached = null;
        _cachedNumber = -1;
        _completeThrough = -1;
        _openResults = null;
        if (!reloaded)
        {
            _sealedIds.Settled();
            _sealedResults.Settled();
            _pending.Clear();
            _ids.Clear();
            _read.Clear();
            _unknown.Clear();
            return;
        }

        await _sealedIds.DiscardAsync((number, seal) => saved?.Ids.SealOf(number) == seal);
        await _sealedResults.DiscardAsync((number, seal) => saved?.Results.SealOf(number) == seal);
        foreach ((long number, long seal, DedupLog entries) in _pending)
        {
            if (saved?.Ids.SealOf(number) == seal)
            {
                AddToTable(number, seal, entries);
            }
        }

        _pending.Clear();
        Purge(saved);
    }

    /// <summary>Whether blocks or chunks have left <paramref name="index"/> and wait for their delete.</summary>
    public static bool HasDropped(DedupIndex index) =>
        SealedBlocks<DedupBlock>.HasDropped(index.Ids) || SealedBlocks<DedupResultChunk>.HasDropped(index.Results);

    /// <summary>
    /// Deletes stored blocks and chunks that left the index, at most <see cref="SealedBlocks{TBlock}.MaxDeletesPerCommit"/>
    /// delete calls in all. Call after the record that dropped them is saved.
    /// </summary>
    /// <remarks>
    /// Blocks and chunks that left now go before the deletes to try again, and the two kinds share each turn: each
    /// gets half of what is left, and what one does not use goes to the other. So deletes of one kind that keep
    /// failing never hold back the other kind.
    /// </remarks>
    public async ValueTask DeleteDroppedAsync(DedupIndex index)
    {
        // Retries are of numbers that failed before this commit: those that fail now wait for the next one.
        long idsBelow = index.Ids.StoredFrom;
        long resultsBelow = index.Results.StoredFrom;
        int left = SealedBlocks<DedupBlock>.MaxDeletesPerCommit;

        int ids = await _sealedIds.DeleteNewAsync(index.Ids, left - (left / 2));
        int results = await _sealedResults.DeleteNewAsync(index.Results, left - ids);
        ids += await _sealedIds.DeleteNewAsync(index.Ids, left - ids - results);
        left -= ids + results;

        ids = await _sealedIds.RetryDeletesAsync(index.Ids, idsBelow, left - (left / 2));
        results = await _sealedResults.RetryDeletesAsync(index.Results, resultsBelow, left - ids);
        await _sealedIds.RetryDeletesAsync(index.Ids, idsBelow, left - ids - results);
    }

    /// <summary>
    /// Deletes every stored block and chunk of a room that has been closed. Failures are logged: a block left behind
    /// names its incarnation, so no later room reads it.
    /// </summary>
    public async ValueTask DeleteAllAsync(DedupIndex index)
    {
        await _sealedIds.DeleteAllAsync(index.Ids);
        await _sealedResults.DeleteAllAsync(index.Results);
    }

    // Reads the blocks of ids the index names, has not read and that have not aged out, a few at a time. False when the
    // table cannot be complete now: a read failed or is waiting for its delay, or a block needed is unknown.
    private async ValueTask<bool> ReadIdsAsync(SealedIndex ids, string incarnation, long now)
    {
        if (_completeThrough == ids.NextBlock)
        {
            return true;
        }

        long cutoff = now - options.DedupWindow.Ticks;
        long first = ids.FirstIndexed;
        List<long>? wanted = null;
        bool unknown = false;
        for (int i = 0; i < ids.Seals.Count; i++)
        {
            // An aged-out block leaves the index at the next commit that saves; its ids are not needed before then.
            long number = first + i;
            long seal = ids.Seals[i];
            if (ids.NewestAt[i] < cutoff || (_read.TryGetValue(number, out long read) && read == seal))
            {
                continue;
            }

            if (_unknown.TryGetValue(number, out long lost) && lost == seal)
            {
                unknown = true;
                continue;
            }

            (wanted ??= []).Add(number);
        }

        if (wanted is null)
        {
            return Complete(ids, unknown);
        }

        if (now < _readAfter)
        {
            return false;
        }

        for (int start = 0; start < wanted.Count; start += ConcurrentReads)
        {
            // Only the storage calls run concurrently; what they return is taken here, on the grain's scheduler. Each is
            // awaited on its own, so that the blocks read are kept when another read fails.
            List<(long Number, Task<DedupBlock?> Read)> batch = [];
            foreach (long number in wanted.Skip(start).Take(ConcurrentReads))
            {
                batch.Add((number, ReadBlockAsync(number)));
            }

            bool failed = false;
            foreach ((long number, Task<DedupBlock?> read) in batch)
            {
                DedupBlock? block;
                try
                {
                    block = await read;
                }
                catch (Exception ex)
                {
                    log.Logger.LogWarning(log.Exception(ex), "A block of remembered commands ({Block}) of room {RoomType}/{Room} could not be read; commands wait until it can be.", number, log.RoomType, log.Room());
                    failed = true;
                    continue;
                }

                long seal = ids.Seals[(int)(number - first)];
                if (block is not null && block.Incarnation == incarnation && block.Seal == seal && block.Entries.Count == ids.Counts[(int)(number - first)])
                {
                    AddToTable(number, seal, block.Entries);
                }
                else
                {
                    // Any id could be in it: commands wait until the block ages out of the index.
                    log.Logger.LogError("A block of remembered commands ({Block}) of room {RoomType}/{Room} is missing or is not the one the room sealed; commands are answered unavailable until it ages out.", number, log.RoomType, log.Room());
                    _unknown[number] = seal;
                    unknown = true;
                }
            }

            if (failed)
            {
                // The wait starts when the failure comes back, not when the look began: a slow store that fails must
                // not be read again at once.
                _readDelay = _readDelay == TimeSpan.Zero ? FirstReadDelay : TimeSpan.FromTicks(Math.Min(_readDelay.Ticks * 2, MaxReadDelay.Ticks));
                _readAfter = time.GetUtcNow().UtcTicks + _readDelay.Ticks;
                return false;
            }
        }

        _readDelay = TimeSpan.Zero;
        _readAfter = 0;
        return Complete(ids, unknown);
    }

    // Once a look has nothing left to read: the table is complete for this index unless a block is unknown. Blocks
    // skipped as aged out stay so, since the cutoff only moves on.
    private bool Complete(SealedIndex ids, bool unknown)
    {
        _completeThrough = unknown ? -1 : ids.NextBlock;
        return !unknown;
    }

    private Task<DedupBlock?> ReadBlockAsync(long number)
    {
        try
        {
            return blocks.ReadAsync(number);
        }
        catch (Exception ex)
        {
            return Task.FromException<DedupBlock?>(ex);
        }
    }

    // The outcome of a command found, from where its result is.
    private async ValueTask<(DedupLookup, byte[]?)> ResultAsync<TState>(RoomRecord<TState> record, long code) where TState : class, new()
    {
        if (code == 0)
        {
            return (DedupLookup.Found, null);
        }

        if (code < 0)
        {
            // The command ran; its result was too large to keep.
            return (DedupLookup.Unavailable, null);
        }

        DedupIndex? index = record.DedupBlocks;
        long openFirst = index is null ? 1 : OpenChunkFirst(index);
        if (code >= openFirst)
        {
            return record.DedupResults is { } open && code - openFirst < open.Count
                ? (DedupLookup.Found, Convert.FromBase64String(open[(int)(code - openFirst)]))
                : (DedupLookup.Unavailable, null);
        }

        // Not null: a result below the open chunk was sealed, and only a sealed chunk makes the index.
        SealedIndex results = index!.Results;
        long position = index.ResultsFirst;
        if (code < position)
        {
            // Its chunk has left the index: the command ran, and its result is no longer kept.
            return (DedupLookup.Unavailable, null);
        }

        for (int i = 0; i < results.Seals.Count; i++)
        {
            if (code < position + results.Counts[i])
            {
                DedupResultChunk? chunk = await ReadChunkAsync(results, i, position, record.Incarnation ?? "");
                return chunk is null
                    ? (DedupLookup.Unavailable, null)
                    : (DedupLookup.Found, Convert.FromBase64String(chunk.Results[(int)(code - position)]));
            }

            position += results.Counts[i];
        }

        // Not reached: the chunks of the index run up to the open one.
        return (DedupLookup.Unavailable, null);
    }

    private async ValueTask<DedupResultChunk?> ReadChunkAsync(SealedIndex results, int i, long first, string incarnation)
    {
        long number = results.FirstIndexed + i;
        long seal = results.Seals[i];
        if (number == _cachedNumber && _cached is { } cached && cached.Seal == seal)
        {
            return cached;
        }

        if (_lostChunks.TryGetValue(number, out long lost) && lost == seal)
        {
            return null;
        }

        DedupResultChunk? chunk;
        try
        {
            chunk = await chunks.ReadAsync(number);
        }
        catch (Exception ex)
        {
            log.Logger.LogWarning(log.Exception(ex), "A chunk of results of remembered commands ({Block}) of room {RoomType}/{Room} could not be read.", number, log.RoomType, log.Room());
            return null;
        }

        if (chunk is null || chunk.Incarnation != incarnation || chunk.Seal != seal || chunk.First != first || chunk.Results.Count != results.Counts[i])
        {
            log.Logger.LogError("A chunk of results of remembered commands ({Block}) of room {RoomType}/{Room} is missing or is not the one the room sealed; the retries of its results are answered unavailable.", number, log.RoomType, log.Room());
            _lostChunks[number] = seal;
            return null;
        }

        _cached = chunk;
        _cachedNumber = number;
        return chunk;
    }

    // Seals the open chunk of results in chunks of the usual size while a result of resultBytes, as stored, would not
    // fit. False when a chunk could not be stored and the result would take the open chunk past its limit.
    private async ValueTask<bool> SealResultsAsync<TState>(RoomRecord<TState> record, string incarnation, int resultBytes, long now)
        where TState : class, new()
    {
        bool failed = false;
        for (int seals = 0; seals < MaxSealsPerCommit && record.DedupResults is { Count: > 0 } open
            && OpenResultBytes(open) + resultBytes > ChunkStoredBytes; seals++)
        {
            int take = 1;
            long bytes = StoredBytes(open[0]);
            while (take < open.Count && bytes + StoredBytes(open[take]) <= ChunkStoredBytes)
            {
                bytes += StoredBytes(open[take]);
                take++;
            }

            DedupIndex? index = record.DedupBlocks;
            long number = index?.Results.NextBlock ?? 0;
            DedupResultChunk chunk = new()
            {
                Incarnation = incarnation, Seal = Random.Shared.NextInt64(), First = index is null ? 1 : OpenChunkFirst(index), Results = open.GetRange(0, take),
            };
            try
            {
                await _sealedResults.WriteAsync(number, chunk.Seal, chunk);
            }
            catch (Exception ex)
            {
                log.Logger.LogWarning(log.Exception(ex), "A chunk of results of remembered commands ({Block}) of room {RoomType}/{Room} could not be stored; its results stay in the record and the next commit tries again.", number, log.RoomType, log.Room());
                writeFailed?.Invoke(ex);
                failed = true;
                break;
            }

            // Results carry no time of their own; the chunk ages from its seal, which is no earlier than any of them.
            index ??= new DedupIndex();
            index.Results.Seals.Add(chunk.Seal);
            index.Results.Counts.Add(take);
            index.Results.NewestAt.Add(now);
            index.Results.NextBlock = number + 1;
            record.DedupBlocks = index;
            open.RemoveRange(0, take);
            _openResultBytes -= bytes;
            if (open.Count == 0)
            {
                record.DedupResults = null;
            }

            _cached = chunk;
            _cachedNumber = number;
        }

        if (failed && resultBytes > 0 && OpenResultBytes(record.DedupResults) + resultBytes > MaxUnsealedBlocks * ChunkStoredBytes)
        {
            log.Logger.LogError("Chunks of results of remembered commands of room {RoomType}/{Room} could not be stored, and the record holds {Count} unsealed results; the command fails.", log.RoomType, log.Room(), record.DedupResults?.Count ?? 0);
            return false;
        }

        return true;
    }

    // The position the first result of the open chunk has.
    private static long OpenChunkFirst(DedupIndex index)
    {
        long first = index.ResultsFirst;
        foreach (int count in index.Results.Counts)
        {
            first += count;
        }

        return first;
    }

    // Blocks leave the index oldest first while their newest entry is older than the cutoff, while the newer blocks
    // hold maxEntries without them, or while there are more than maxBlocks. So the index keeps at least the newest
    // maxEntries, however full its blocks are; maxBlocks bounds the index whatever the blocks hold. A block leaves only
    // when all of its entries have aged out, unless a limit pushes it out. Returns how many entries left with them.
    private static long Trim(SealedIndex index, long cutoff, int maxBlocks, long maxEntries)
    {
        int count = index.Seals.Count;
        long held = 0;
        foreach (int blockCount in index.Counts)
        {
            held += blockCount;
        }

        int drop = 0;
        long entries = 0;
        while (drop < count && (count - drop > maxBlocks || index.NewestAt[drop] < cutoff || held - index.Counts[drop] >= maxEntries))
        {
            entries += index.Counts[drop];
            held -= index.Counts[drop];
            drop++;
        }

        if (drop > 0)
        {
            index.Seals.RemoveRange(0, drop);
            index.Counts.RemoveRange(0, drop);
            index.NewestAt.RemoveRange(0, drop);
        }

        return entries;
    }

    private void AddToTable(long number, long seal, DedupLog entries)
    {
        for (int i = 0; i < entries.Count; i++)
        {
            _ids[(entries.Players[entries.Player[i]], entries.CommandIds[i])] = (number, ResultOf(entries, i));
        }

        _read[number] = seal;
        _unknown.Remove(number);
    }

    // Lets go of what the table holds of blocks the saved index no longer names.
    private void Purge(DedupIndex? saved)
    {
        long first = saved?.Ids.FirstIndexed ?? 0;
        if (first > _purgedBelow)
        {
            foreach (KeyValuePair<(string Player, string CommandId), (long Block, long Result)> id in _ids)
            {
                if (id.Value.Block < first)
                {
                    _ids.Remove(id.Key);
                }
            }

            RemoveBelow(_read, first);
            RemoveBelow(_unknown, first);
            _purgedBelow = first;
        }

        long firstChunk = saved?.Results.FirstIndexed ?? 0;
        if (firstChunk > _chunksPurgedBelow)
        {
            if (_lostChunks.Count > 0)
            {
                RemoveBelow(_lostChunks, firstChunk);
            }

            _chunksPurgedBelow = firstChunk;
        }
    }

    // Removing the current entry while enumerating a Dictionary is allowed, and allocates nothing.
    private static void RemoveBelow(Dictionary<long, long> blocks, long first)
    {
        foreach (KeyValuePair<long, long> block in blocks)
        {
            if (block.Key < first)
            {
                blocks.Remove(block.Key);
            }
        }
    }

    // ---------------------------------------------------------------- the shared lists of a block

    /// <summary>The index of the entry of <paramref name="player"/> and <paramref name="commandId"/> in <paramref name="log"/>, or null.</summary>
    internal static int? IndexOf(DedupLog log, string player, string commandId)
    {
        int ordinal = log.Players.IndexOf(player);
        if (ordinal < 0)
        {
            return null;
        }

        // Newest first: a retry is most likely of a recent command.
        for (int i = log.Count - 1; i >= 0; i--)
        {
            if (log.Player[i] == ordinal && log.CommandIds[i] == commandId)
            {
                return i;
            }
        }

        return null;
    }

    /// <summary>Where the result of entry <paramref name="i"/> is (see <see cref="DedupLog.Result"/>).</summary>
    internal static long ResultOf(DedupLog log, int i) => log.Result is { } results ? results[i] : 0;

    /// <summary>Adds an entry at the end of <paramref name="log"/>.</summary>
    internal static void Append(DedupLog log, string player, string commandId, long now, long result)
    {
        int ordinal = log.Players.IndexOf(player);
        if (ordinal < 0)
        {
            ordinal = log.Players.Count;
            log.Players.Add(player);
        }

        if (result != 0 && log.Result is null)
        {
            log.Result = [.. Enumerable.Repeat(0L, log.Count)];
        }

        log.CommandIds.Add(commandId);
        log.At.Add(now);
        log.Player.Add(ordinal);
        log.Result?.Add(result);
    }

    // The characters of a block's ids and of its distinct player keys.
    private static int IdChars(DedupLog log)
    {
        int chars = 0;
        foreach (string id in log.CommandIds)
        {
            chars += id.Length;
        }

        foreach (string player in log.Players)
        {
            chars += player.Length;
        }

        return chars;
    }

    // The longest prefix of the open block that fits a block: at most BlockCommands entries and BlockIdChars of ids
    // and keys, and at least one entry, whatever its length.
    private static int FittingPrefix(DedupLog log)
    {
        HashSet<int> players = [];
        int chars = 0;
        int take = 0;
        while (take < log.Count && take < BlockCommands)
        {
            int next = log.CommandIds[take].Length + (players.Contains(log.Player[take]) ? 0 : log.Players[log.Player[take]].Length);
            if (take > 0 && chars + next > BlockIdChars)
            {
                break;
            }

            players.Add(log.Player[take]);
            chars += next;
            take++;
        }

        return take;
    }

    // The entries from start, as a block of their own with only their own players.
    private static DedupLog Slice(DedupLog log, int start, int count)
    {
        DedupLog slice = new();
        for (int i = start; i < start + count; i++)
        {
            Append(slice, log.Players[log.Player[i]], log.CommandIds[i], log.At[i], ResultOf(log, i));
        }

        return slice;
    }

    /// <summary>
    /// What a result of <paramref name="length"/> bytes takes in a stored chunk: its base64, with the quotes and the
    /// separator a provider's serializer writes around each string of a list.
    /// </summary>
    internal static int StoredBytes(int length) => (4 * ((length + 2) / 3)) + 3;

    private static int StoredBytes(string base64) => base64.Length + 3;

    // The stored bytes of the open chunk of results, counted as results are added and sealed, and counted afresh once
    // for a list it has not counted: a reloaded record's.
    private long OpenResultBytes(List<string>? open)
    {
        if (open is null)
        {
            return 0;
        }

        if (!ReferenceEquals(open, _openResults))
        {
            long bytes = 0;
            foreach (string result in open)
            {
                bytes += StoredBytes(result);
            }

            _openResults = open;
            _openResultBytes = bytes;
        }

        return _openResultBytes;
    }
}
