using System.Globalization;
using GrainWire.Storage;
using Orleans.Storage;

namespace GrainWire.Internal;

/// <summary>
/// Where a room's sealed blocks of kept events are held. A block is written once, under its number, and read or
/// deleted by that number.
/// </summary>
internal interface IHistoryBlockStore
{
    /// <summary>
    /// Stores a block under <paramref name="number"/>, in place of whatever is stored under it.
    /// </summary>
    /// <exception cref="Exception">The block could not be stored. Nothing the caller holds has changed.</exception>
    Task WriteAsync(long number, HistoryBlock block);

    /// <summary>
    /// Reads the block stored under <paramref name="number"/>.
    /// </summary>
    /// <returns>The block, or null when none is stored under that number.</returns>
    Task<HistoryBlock?> ReadAsync(long number);

    /// <summary>
    /// Deletes the block stored under <paramref name="number"/>. Does nothing when there is none.
    /// </summary>
    Task DeleteAsync(long number);
}

/// <summary>
/// The sealed blocks of a room without storage: held by the activation, and gone with it.
/// </summary>
internal sealed class MemoryHistoryBlocks : IHistoryBlockStore
{
    private readonly Dictionary<long, HistoryBlock> _blocks = [];

    public Task WriteAsync(long number, HistoryBlock block)
    {
        _blocks[number] = block;
        return Task.CompletedTask;
    }

    public Task<HistoryBlock?> ReadAsync(long number) => Task.FromResult(_blocks.GetValueOrDefault(number));

    public Task DeleteAsync(long number)
    {
        _blocks.Remove(number);
        return Task.CompletedTask;
    }
}

/// <summary>
/// The sealed blocks of a persistent room: each one a stored state of the room's grain, named by its number, in the
/// room type's own storage provider.
/// </summary>
internal sealed class StoredHistoryBlocks(IGrainStorage storage, GrainId grain) : IHistoryBlockStore
{
    public async Task WriteAsync(long number, HistoryBlock block)
    {
        string name = Name(number);
        try
        {
            await storage.WriteStateAsync(name, grain, new GrainState<HistoryBlock>(block));
            return;
        }
        catch (Exception)
        {
            // Handled below: the usual cause is a block that no record names (see the remarks there).
        }

        // A state may already be stored under this number: the record write that followed an earlier seal failed, or
        // an earlier room with this id left it behind. Storage refuses to write over a state the writer has not read,
        // so read it to learn its version and write again. A write that failed for another reason fails here again.
        GrainState<HistoryBlock> existing = new();
        await storage.ReadStateAsync(name, grain, existing);
        existing.State = block;
        await storage.WriteStateAsync(name, grain, existing);
    }

    public async Task<HistoryBlock?> ReadAsync(long number)
    {
        GrainState<HistoryBlock> state = new();
        await storage.ReadStateAsync(Name(number), grain, state);
        return state.RecordExists ? state.State : null;
    }

    public async Task DeleteAsync(long number)
    {
        // Read first: storage checks the version on a clear as it does on a write.
        string name = Name(number);
        GrainState<HistoryBlock> state = new();
        await storage.ReadStateAsync(name, grain, state);
        if (state.RecordExists)
        {
            await storage.ClearStateAsync(name, grain, state);
        }
    }

    private static string Name(long number) => string.Create(CultureInfo.InvariantCulture, $"grainwire-history-{number}");
}
