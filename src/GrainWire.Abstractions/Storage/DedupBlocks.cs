namespace GrainWire.Storage;

/// <summary>
/// What the room record knows about the sealed blocks of remembered commands: the blocks of ids and the chunks of
/// results, each with an index of its own.
/// </summary>
[GenerateSerializer]
public sealed class DedupIndex
{
    /// <summary>
    /// The sealed blocks of ids (<see cref="DedupBlock"/>).
    /// </summary>
    [Id(0)]
    public SealedIndex Ids { get; set; } = new();

    /// <summary>
    /// The sealed chunks of results (<see cref="DedupResultChunk"/>).
    /// </summary>
    [Id(1)]
    public SealedIndex Results { get; set; } = new();

    /// <summary>
    /// The position of the first result of the oldest chunk <see cref="Results"/> names, or of the record's open chunk
    /// when it names none. Kept results have consecutive positions, starting at 1, and a chunk holds a run of them.
    /// </summary>
    [Id(2)]
    public long ResultsFirst { get; set; } = 1;
}

/// <summary>
/// An index of sealed blocks of one kind: one entry per block, oldest first, in compact lists at the same index.
/// </summary>
/// <remarks>
/// Block numbers are consecutive and blocks leave the index oldest first, so the blocks it names are the
/// <see cref="Seals"/>.Count numbers just below <see cref="NextBlock"/>, and no entry stores its own number.
/// </remarks>
[GenerateSerializer]
public sealed class SealedIndex : GrainWire.Internal.IBlockRange
{
    /// <summary>
    /// The random number each block was sealed with. The stored block carries the same one; a stored block with
    /// another was written by something else and is not read.
    /// </summary>
    [Id(0)]
    public List<long> Seals { get; set; } = [];

    /// <summary>
    /// How many entries each block holds.
    /// </summary>
    [Id(1)]
    public List<int> Counts { get; set; } = [];

    /// <summary>
    /// When the newest entry of each block was made, in UTC ticks. A block leaves the index once this is older than the
    /// room's <c>DedupWindow</c>.
    /// </summary>
    [Id(2)]
    public List<long> NewestAt { get; set; } = [];

    /// <summary>
    /// The number the next sealed block gets.
    /// </summary>
    [Id(3)]
    public long NextBlock { get; set; }

    /// <summary>
    /// The number of the oldest block that left the index and has not been deleted or given up on yet. It moves up
    /// with every delete tried, whether it succeeded or not.
    /// </summary>
    [Id(4)]
    public long StoredFrom { get; set; }

    /// <summary>
    /// Blocks whose delete failed, to be tried again; at most 16. Null while there are none.
    /// </summary>
    [Id(5)]
    public List<long>? RetryDeletes { get; set; }

    /// <summary>
    /// The number of the oldest block the index names, or <see cref="NextBlock"/> when it names none.
    /// </summary>
    public long FirstIndexed => NextBlock - Seals.Count;

    /// <summary>
    /// The seal of block <paramref name="number"/>, or null when the index does not name it.
    /// </summary>
    public long? SealOf(long number) =>
        number >= FirstIndexed && number < NextBlock ? Seals[(int)(number - FirstIndexed)] : null;
}

/// <summary>
/// A sealed block of remembered command ids: written once, when the record's open block of ids is full, and never
/// changed.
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
    /// The random number the block was sealed with, which the room record's index holds too.
    /// </summary>
    [Id(1)]
    public long Seal { get; set; }

    /// <summary>
    /// The remembered commands.
    /// </summary>
    [Id(2)]
    public DedupLog Entries { get; set; } = new();
}

/// <summary>
/// A sealed chunk of the results of remembered commands: a run of kept results, written once and never changed.
/// </summary>
[GenerateSerializer]
public sealed class DedupResultChunk
{
    /// <summary>
    /// The incarnation of the room that sealed the chunk.
    /// </summary>
    [Id(0)]
    public string? Incarnation { get; set; }

    /// <summary>
    /// The random number the chunk was sealed with, which the room record's index holds too.
    /// </summary>
    [Id(1)]
    public long Seal { get; set; }

    /// <summary>
    /// The position of the first result.
    /// </summary>
    [Id(2)]
    public long First { get; set; }

    /// <summary>
    /// The handlers' serialized results, in base64, oldest first.
    /// </summary>
    [Id(3)]
    public List<string> Results { get; set; } = [];
}
