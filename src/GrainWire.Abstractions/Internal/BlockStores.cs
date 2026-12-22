using System.Globalization;
using GrainWire.Storage;
using Microsoft.Extensions.Logging;
using Orleans.Storage;

namespace GrainWire.Internal;

/// <summary>
/// Where a room's sealed blocks of one kind are held: its kept events (<see cref="HistoryBlock"/>) or the commands it
/// remembers (<see cref="DedupBlock"/>). A block is written once, under its number, and read or deleted by that number.
/// </summary>
/// <typeparam name="TBlock">The kind of block.</typeparam>
internal interface IBlockStore<TBlock> where TBlock : class
{
    /// <summary>
    /// Stores a block under <paramref name="number"/>, in place of whatever is stored under it.
    /// </summary>
    /// <exception cref="Exception">The block could not be stored. Nothing the caller holds has changed.</exception>
    Task WriteAsync(long number, TBlock block);

    /// <summary>
    /// Reads the block stored under <paramref name="number"/>.
    /// </summary>
    /// <returns>The block, or null when none is stored under that number.</returns>
    /// <exception cref="Exception">The block could not be read.</exception>
    Task<TBlock?> ReadAsync(long number);

    /// <summary>
    /// Deletes the block stored under <paramref name="number"/>. Does nothing when there is none.
    /// </summary>
    /// <exception cref="Exception">The block could not be deleted.</exception>
    Task DeleteAsync(long number);
}

/// <summary>
/// The sealed blocks of a room without storage: held by the activation, and gone with it.
/// </summary>
internal sealed class MemoryBlocks<TBlock> : IBlockStore<TBlock> where TBlock : class
{
    private readonly Dictionary<long, TBlock> _blocks = [];

    public Task WriteAsync(long number, TBlock block)
    {
        _blocks[number] = block;
        return Task.CompletedTask;
    }

    public Task<TBlock?> ReadAsync(long number) => Task.FromResult(_blocks.GetValueOrDefault(number));

    public Task DeleteAsync(long number)
    {
        _blocks.Remove(number);
        return Task.CompletedTask;
    }
}

/// <summary>
/// The sealed blocks of a persistent room: each one a stored state of the room's grain, named by a prefix of its kind
/// and its number, in the room type's own storage provider.
/// </summary>
internal sealed class StoredBlocks<TBlock>(IGrainStorage storage, GrainId grain, string prefix) : IBlockStore<TBlock>
    where TBlock : class, new()
{
    /// <summary>The prefix of the stored states of sealed blocks of kept events.</summary>
    internal const string HistoryPrefix = "grainwire-history-";

    /// <summary>The prefix of the stored states of sealed blocks of remembered command ids.</summary>
    internal const string DedupPrefix = "grainwire-dedup-";

    /// <summary>The prefix of the stored states of sealed chunks of the results of remembered commands.</summary>
    internal const string DedupResultsPrefix = "grainwire-dedup-results-";

    public async Task WriteAsync(long number, TBlock block)
    {
        string name = Name(number);
        try
        {
            await storage.WriteStateAsync(name, grain, new GrainState<TBlock>(block));
            return;
        }
        catch (Exception)
        {
            // Handled below: the usual cause is a block that no record names (see the remarks there).
        }

        // A state may already be stored under this number: the record write that followed an earlier seal failed, or
        // an earlier room with this id left it behind. Storage refuses to write over a state the writer has not read,
        // so read it to learn its version and write again. A write that failed for another reason fails here again.
        GrainState<TBlock> existing = new();
        await storage.ReadStateAsync(name, grain, existing);
        existing.State = block;
        await storage.WriteStateAsync(name, grain, existing);
    }

    public async Task<TBlock?> ReadAsync(long number)
    {
        GrainState<TBlock> state = new();
        await storage.ReadStateAsync(Name(number), grain, state);
        return state.RecordExists ? state.State : null;
    }

    public async Task DeleteAsync(long number)
    {
        // Read first: storage checks the version on a clear as it does on a write.
        string name = Name(number);
        GrainState<TBlock> state = new();
        await storage.ReadStateAsync(name, grain, state);
        if (state.RecordExists)
        {
            await storage.ClearStateAsync(name, grain, state);
        }
    }

    private string Name(long number) => string.Create(CultureInfo.InvariantCulture, $"{prefix}{number}");
}

/// <summary>
/// Which sealed blocks of one kind may still be stored: the numbers an index names, those that left it and wait for
/// their delete, and those whose delete failed and is to be tried again.
/// </summary>
internal interface IBlockRange
{
    /// <summary>The number of the oldest block that left the index and has not been tried for its delete yet.</summary>
    long StoredFrom { get; set; }

    /// <summary>The number of the oldest block the index names, or <see cref="NextBlock"/> when it names none.</summary>
    long FirstIndexed { get; }

    /// <summary>The number the next sealed block gets.</summary>
    long NextBlock { get; }

    /// <summary>Blocks whose delete failed, to be tried again; null while there are none.</summary>
    List<long>? RetryDeletes { get; set; }
}

/// <summary>
/// What the history and the dedup log do alike with their sealed blocks: write them before the record that is to name
/// them is saved, take them away when that save fails, and delete the blocks that left the index or, at close, all of
/// them.
/// </summary>
/// <remarks>
/// Block numbers are consecutive, and blocks leave an index oldest first (see <see cref="IBlockRange"/>). A delete
/// that fails does not hold back the ones after it: its number goes into a short list of deletes to retry. So however
/// long storage refuses deletes, the numbers that may still be stored are bounded, and so is the work of a close. One
/// instance belongs to one log of one activation.
/// </remarks>
/// <typeparam name="TBlock">The kind of block.</typeparam>
/// <param name="store">Where the blocks are held.</param>
/// <param name="kind">What the blocks hold, for the log: "kept events", "remembered commands" or "results".</param>
/// <param name="log">Where failures are logged.</param>
internal sealed class SealedBlocks<TBlock>(IBlockStore<TBlock> store, string kind, RoomLog log) where TBlock : class
{
    /// <summary>
    /// The most delete calls one commit makes for a log. A delete is a read and a clear in the room's turn, and a limit
    /// can push many blocks out at once; the rest wait for the next commits.
    /// </summary>
    internal const int MaxDeletesPerCommit = 16;

    /// <summary>The most failed deletes kept to be tried again. Past it the oldest is given up on and logged.</summary>
    internal const int MaxRetryDeletes = 16;

    /// <summary>How many deletes a close runs at once.</summary>
    internal const int ConcurrentDeletes = 8;

    // The numbers and seals of the blocks stored by a commit whose record is not saved yet. Until the record is saved
    // nothing names them (see Settled and DiscardAsync).
    private readonly List<(long Number, long Seal)> _unsaved = [];

    /// <summary>Where the blocks are held.</summary>
    public IBlockStore<TBlock> Store => store;

    /// <summary>
    /// Stores a sealed block, ahead of the save of the record that is to name it.
    /// </summary>
    /// <exception cref="Exception">The block could not be stored. Nothing has changed.</exception>
    public async ValueTask WriteAsync(long number, long seal, TBlock block)
    {
        await store.WriteAsync(number, block);
        _unsaved.Add((number, seal));
    }

    /// <summary>
    /// Says that nothing is to be done about the blocks <see cref="WriteAsync"/> stored: the record that names them was
    /// saved, or whether it was saved cannot be told.
    /// </summary>
    public void Settled() => _unsaved.Clear();

    /// <summary>
    /// Deletes the blocks that <see cref="WriteAsync"/> stored when the save of the record failed, unless the record
    /// that is in storage names them.
    /// </summary>
    /// <remarks>
    /// A storage provider can save the record and still report a failure, a timeout for one. The reloaded record then
    /// names the block, and the block must stay. Only a block that the stored record does not name is taken away: it
    /// would otherwise stay in storage with nothing pointing at it, and when the failed commit was the first to seal a
    /// block, not even a later close would find it. A delete that fails is logged: the block is then written over by
    /// the next seal, or deleted when the room closes.
    /// </remarks>
    /// <param name="named">Whether the reloaded record names a block of this number and seal.</param>
    /// <returns>The numbers of the blocks that were taken away.</returns>
    public async ValueTask<List<long>> DiscardAsync(Func<long, long, bool> named)
    {
        List<long> discarded = [];
        foreach ((long number, long seal) in _unsaved)
        {
            if (named(number, seal))
            {
                continue;
            }

            discarded.Add(number);
            try
            {
                await store.DeleteAsync(number);
            }
            catch (Exception ex)
            {
                log.Logger.LogWarning(log.Exception(ex), "A block of {Kind} ({Block}) of room {RoomType}/{Room}, of a commit that was not saved, could not be deleted.", kind, number, log.RoomType, log.Room());
            }
        }

        _unsaved.Clear();
        return discarded;
    }

    /// <summary>Whether blocks of <paramref name="range"/> wait for their delete.</summary>
    public static bool HasDropped(IBlockRange range) => range.StoredFrom < range.FirstIndexed || range.RetryDeletes is { Count: > 0 };

    /// <summary>
    /// Deletes stored blocks that left the index: first the next ones in order, then those whose delete failed
    /// before, at most <paramref name="budget"/> calls in all. A delete that fails goes into the list to retry, and the
    /// ones after it go on; when the list is full, the oldest in it is given up on. So blocks that keep failing never
    /// hold back the others, and the numbers that may still be stored stay bounded. Call after the record that dropped
    /// them is saved.
    /// </summary>
    /// <returns>How many delete calls were made.</returns>
    public async ValueTask<int> DeleteDroppedAsync(IBlockRange range, int budget = MaxDeletesPerCommit)
    {
        long below = range.StoredFrom;
        int calls = await DeleteNewAsync(range, budget);
        return calls + await RetryDeletesAsync(range, below, budget - calls);
    }

    /// <summary>
    /// Deletes the next blocks in order that left the index and have not been tried yet, at most
    /// <paramref name="budget"/> calls. A delete that fails goes into the list to retry; when the list is full, the
    /// oldest in it is given up on and logged.
    /// </summary>
    /// <returns>How many delete calls were made.</returns>
    public async ValueTask<int> DeleteNewAsync(IBlockRange range, int budget)
    {
        int calls = 0;
        while (calls < budget && range.StoredFrom < range.FirstIndexed)
        {
            long number = range.StoredFrom;
            calls++;
            if (!await TryDeleteAsync(number))
            {
                List<long> list = range.RetryDeletes ??= [];
                if (list.Count == MaxRetryDeletes)
                {
                    log.Logger.LogError("A block of {Kind} ({Block}) of room {RoomType}/{Room} could not be deleted and is given up on; it stays in storage under its incarnation and seal, and nothing reads it.", kind, list[0], log.RoomType, log.Room());
                    list.RemoveAt(0);
                }

                list.Add(number);
            }

            range.StoredFrom = number + 1;
        }

        return calls;
    }

    /// <summary>
    /// Tries again the deletes that failed, oldest first, at most <paramref name="budget"/> calls; one that succeeds
    /// leaves the list.
    /// </summary>
    /// <param name="range">The blocks of one index.</param>
    /// <param name="below">Only blocks numbered below this are tried: pass the <see cref="IBlockRange.StoredFrom"/> of
    /// before this commit's <see cref="DeleteNewAsync"/>, so that a delete that has just failed waits for the next
    /// commit.</param>
    /// <param name="budget">The most delete calls to make.</param>
    /// <returns>How many delete calls were made.</returns>
    public async ValueTask<int> RetryDeletesAsync(IBlockRange range, long below, int budget)
    {
        int calls = 0;
        int i = 0;
        while (calls < budget && range.RetryDeletes is { } list && i < list.Count)
        {
            long number = list[i];
            if (number >= below)
            {
                i++;
                continue;
            }

            calls++;
            if (await TryDeleteAsync(number))
            {
                list.RemoveAt(i);
                if (list.Count == 0)
                {
                    range.RetryDeletes = null;
                }
            }
            else
            {
                i++;
            }
        }

        return calls;
    }

    /// <summary>
    /// Deletes every stored block of a room that has been closed, a few at a time: those from
    /// <see cref="IBlockRange.StoredFrom"/> up to and including <see cref="IBlockRange.NextBlock"/>, and those whose
    /// delete is to be tried again. Failures are logged: a block left behind names its incarnation, so no later room
    /// reads it.
    /// </summary>
    public async ValueTask DeleteAllAsync(IBlockRange range)
    {
        // Up to the number the next block would get: a block can be stored under it that no record names, one sealed
        // by a commit whose save of the record failed.
        List<long> numbers = [.. range.RetryDeletes ?? []];
        for (long number = range.StoredFrom; number <= range.NextBlock; number++)
        {
            numbers.Add(number);
        }

        for (int start = 0; start < numbers.Count; start += ConcurrentDeletes)
        {
            // Only the storage calls run concurrently; each logs its own failure.
            await Task.WhenAll(numbers.Skip(start).Take(ConcurrentDeletes).Select(async number =>
            {
                try
                {
                    await store.DeleteAsync(number);
                }
                catch (Exception ex)
                {
                    log.Logger.LogWarning(log.Exception(ex), "A block of {Kind} ({Block}) of room {RoomType}/{Room}, which closed, could not be deleted.", kind, number, log.RoomType, log.Room());
                }
            }));
        }
    }

    private async ValueTask<bool> TryDeleteAsync(long number)
    {
        try
        {
            await store.DeleteAsync(number);
            return true;
        }
        catch (Exception ex)
        {
            log.Logger.LogWarning(log.Exception(ex), "A block of {Kind} ({Block}) of room {RoomType}/{Room} could not be deleted; it is tried again later.", kind, number, log.RoomType, log.Room());
            return false;
        }
    }
}
