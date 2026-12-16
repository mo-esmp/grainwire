namespace GrainWire.Storage;

/// <summary>
/// What the room record knows about the sealed blocks of remembered commands: one entry per block, oldest first, in
/// compact lists at the same index.
/// </summary>
/// <remarks>
/// Block numbers are consecutive and blocks leave the index oldest first, so the blocks the index names are the
/// <see cref="Seals"/>.Count numbers just below <see cref="NextBlock"/>, and no entry stores its own number.
/// </remarks>
[GenerateSerializer]
public sealed class DedupIndex
{
    /// <summary>
    /// The random number each block was sealed with. The stored block carries the same one; a stored block with
    /// another was written by something else and is not read.
    /// </summary>
    [Id(0)]
    public List<long> Seals { get; set; } = [];

    /// <summary>
    /// How many commands each block remembers.
    /// </summary>
    [Id(1)]
    public List<int> Counts { get; set; } = [];

    /// <summary>
    /// When the newest command of each block was handled, in UTC ticks. A block leaves the index once this is older
    /// than the room's <c>DedupWindow</c>.
    /// </summary>
    [Id(2)]
    public List<long> NewestAt { get; set; } = [];

    /// <summary>
    /// The number the next sealed block gets.
    /// </summary>
    [Id(3)]
    public long NextBlock { get; set; }

    /// <summary>
    /// The number of the oldest sealed block that may still be stored. The blocks from this number up to the first
    /// the index names are exactly the ones that have left the index and still wait for their delete. It moves up
    /// only when a delete has succeeded.
    /// </summary>
    [Id(4)]
    public long StoredFrom { get; set; }

    /// <summary>
    /// The number of the oldest block the index names, or <see cref="NextBlock"/> when it names none.
    /// </summary>
    public long FirstIndexed => NextBlock - Seals.Count;
}

/// <summary>
/// A sealed block of remembered commands: the commands that filled the record's open block, written once as a stored
/// state of its own and never changed.
/// </summary>
[GenerateSerializer]
public sealed class DedupBlock
{
    /// <summary>
    /// The incarnation of the room that sealed the block. A block of another incarnation was left behind by an
    /// earlier room with the same id and is never read.
    /// </summary>
    [Id(0)]
    public string? Incarnation { get; set; }

    /// <summary>
    /// The random number the block was sealed with, which the room record's index holds too
    /// (<see cref="DedupIndex.Seals"/>).
    /// </summary>
    [Id(1)]
    public long Seal { get; set; }

    /// <summary>
    /// The remembered commands, by player id.
    /// </summary>
    [Id(2)]
    public Dictionary<string, DedupLog> Entries { get; set; } = [];
}
