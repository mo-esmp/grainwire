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

    /// <summary>The prefix of the stored states of sealed blocks of remembered commands.</summary>
    internal const string DedupPrefix = "grainwire-dedup-";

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
/// What the history and the dedup log do alike with their sealed blocks: write one before the record that names it is
/// saved, take it away when that save fails, and delete the blocks that left the index or, at close, all of them.
/// </summary>
/// <remarks>
/// Block numbers are consecutive, and blocks leave an index oldest first. So an index needs only three numbers to say
/// which blocks may be stored: the oldest that may still be (its <c>StoredFrom</c>), the oldest it names, and the
/// number the next block gets. One instance belongs to one log of one activation.
/// </remarks>
/// <typeparam name="TBlock">The kind of block.</typeparam>
/// <param name="store">Where the blocks are held.</param>
/// <param name="kind">What the blocks hold, for the log: "kept events" or "remembered commands".</param>
/// <param name="log">Where failures are logged.</param>
internal sealed class SealedBlocks<TBlock>(IBlockStore<TBlock> store, string kind, ILogger log) where TBlock : class
{
    /// <summary>
    /// The most blocks one call of <see cref="DeleteDroppedAsync"/> deletes. A delete is a read and a clear in the
    /// room's turn, and a limit can push hundreds of blocks out at once; the rest wait for the next commits.
    /// </summary>
    internal const int MaxDeletesPerCommit = 16;

    // The number and the seal of a block that was stored by a commit whose record is not saved yet, or null. Until
    // the record is saved nothing names that block (see Settled and DiscardAsync).
    private (long Number, long Seal)? _unsaved;

    /// <summary>Where the blocks are held.</summary>
    public IBlockStore<TBlock> Store => store;

    /// <summary>
    /// Stores a sealed block, ahead of the save of the record that is to name it.
    /// </summary>
    /// <exception cref="Exception">The block could not be stored. Nothing has changed.</exception>
    public async ValueTask WriteAsync(long number, long seal, TBlock block)
    {
        await store.WriteAsync(number, block);
        _unsaved = (number, seal);
    }

    /// <summary>
    /// Says that nothing is to be done about the block <see cref="WriteAsync"/> stored: the record that names it was
    /// saved, or whether it was saved cannot be told.
    /// </summary>
    public void Settled() => _unsaved = null;

    /// <summary>
    /// Deletes the block that <see cref="WriteAsync"/> stored when the save of the record failed, unless the record
    /// that is in storage names it.
    /// </summary>
    /// <remarks>
    /// A storage provider can save the record and still report a failure, a timeout for one. The reloaded record then
    /// names the block, and the block must stay. Only a block that the stored record does not name is taken away: it
    /// would otherwise stay in storage with nothing pointing at it, and when the failed commit was the first to seal a
    /// block, not even a later close would find it. A delete that fails is logged: the block is then written over by
    /// the next seal, or deleted when the room closes.
    /// </remarks>
    /// <param name="named">Whether the reloaded record names a block of this number and seal.</param>
    /// <returns>The number of the block that was taken away, or null when none was.</returns>
    public async ValueTask<long?> DiscardAsync(Func<long, long, bool> named)
    {
        if (_unsaved is not { } stored)
        {
            return null;
        }

        _unsaved = null;
        if (named(stored.Number, stored.Seal))
        {
            return null;
        }

        try
        {
            await store.DeleteAsync(stored.Number);
        }
        catch (Exception ex)
        {
            log.LogWarning(ex, "A block of {Kind} ({Block}) of a commit that was not saved could not be deleted.", kind, stored.Number);
        }

        return stored.Number;
    }

    /// <summary>
    /// Deletes stored blocks that left the index, oldest first, at most <see cref="MaxDeletesPerCommit"/> of them.
    /// Call after the record that dropped them is saved. A block whose delete fails, and every block after it, stays
    /// reachable through the returned number and is tried again at the next call.
    /// </summary>
    /// <param name="storedFrom">The number of the oldest block that may still be stored.</param>
    /// <param name="firstIndexed">The number of the oldest block the index names, or the next block's when it names none.</param>
    /// <returns>The new number of the oldest block that may still be stored.</returns>
    public async ValueTask<long> DeleteDroppedAsync(long storedFrom, long firstIndexed)
    {
        for (int deleted = 0; deleted < MaxDeletesPerCommit && storedFrom < firstIndexed; deleted++)
        {
            try
            {
                await store.DeleteAsync(storedFrom);
            }
            catch (Exception ex)
            {
                log.LogWarning(ex, "A block of {Kind} ({Block}) could not be deleted; it is tried again later.", kind, storedFrom);
                break;
            }

            storedFrom++;
        }

        return storedFrom;
    }

    /// <summary>
    /// Deletes every stored block of a room that has been closed. Failures are logged: a block left behind names its
    /// incarnation, so no later room reads it.
    /// </summary>
    /// <param name="storedFrom">The number of the oldest block that may still be stored.</param>
    /// <param name="nextBlock">The number the next block would get.</param>
    public async ValueTask DeleteAllAsync(long storedFrom, long nextBlock)
    {
        // Up to the number the next block would get: a block can be stored under it that no record names, one sealed
        // by a commit whose save of the record failed.
        for (long number = storedFrom; number <= nextBlock; number++)
        {
            try
            {
                await store.DeleteAsync(number);
            }
            catch (Exception ex)
            {
                log.LogWarning(ex, "A block of {Kind} ({Block}) of a closed room could not be deleted.", kind, number);
            }
        }
    }
}
