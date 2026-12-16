namespace GrainWire.Storage;

/// <summary>
/// The kept events of a room: the open block, which is saved with the room record, and an index of the sealed
/// blocks, each of which is stored once as a <see cref="HistoryBlock"/> of its own.
/// </summary>
/// <remarks>
/// Kept events have consecutive positions, starting at 1. The entry at index <c>i</c> of a block is at the block's
/// first position plus <c>i</c>, so no entry stores its own position.
/// </remarks>
[GenerateSerializer]
public sealed class RoomHistory : GrainWire.Internal.IBlockRange
{
    /// <summary>
    /// The position of the oldest kept event that can still be read. One above <see cref="Head"/> when none can.
    /// </summary>
    [Id(0)]
    public long First { get; set; } = 1;

    /// <summary>
    /// The position of the first entry of <see cref="Open"/>, or the position the next kept event gets when
    /// <see cref="Open"/> is empty.
    /// </summary>
    [Id(1)]
    public long OpenFirst { get; set; } = 1;

    /// <summary>
    /// The newest kept events, oldest first: those not yet sealed into a block.
    /// </summary>
    [Id(2)]
    public List<HistoryEntry> Open { get; set; } = [];

    /// <summary>
    /// The sealed blocks that still hold readable events, oldest first.
    /// </summary>
    [Id(3)]
    public List<HistoryBlockInfo> Blocks { get; set; } = [];

    /// <summary>
    /// The number the next sealed block gets.
    /// </summary>
    [Id(4)]
    public long NextBlock { get; set; }

    /// <summary>
    /// The number of the oldest sealed block that left the index and has not been tried for its delete yet. Block
    /// numbers are consecutive and blocks leave <see cref="Blocks"/> oldest first, so the blocks from this number up
    /// to the first of <see cref="Blocks"/> (or <see cref="NextBlock"/>, when it is empty) are the ones that still
    /// wait for their delete. It moves up with every delete tried; one that failed goes into <see cref="RetryDeletes"/>.
    /// </summary>
    [Id(5)]
    public long StoredFrom { get; set; }

    /// <summary>
    /// Sealed blocks whose delete failed, to be tried again; at most 16. Null while there are none.
    /// </summary>
    [Id(6)]
    public List<long>? RetryDeletes { get; set; }

    /// <inheritdoc />
    long GrainWire.Internal.IBlockRange.FirstIndexed => Blocks.Count > 0 ? Blocks[0].Number : NextBlock;

    /// <summary>
    /// The position of the newest kept event, or 0 when the room has kept none.
    /// </summary>
    public long Head => OpenFirst + Open.Count - 1;
}

/// <summary>
/// One kept event, as it was sent.
/// </summary>
[GenerateSerializer]
public struct HistoryEntry
{
    /// <summary>
    /// The event name.
    /// </summary>
    [Id(0)]
    public string Type { get; set; }

    /// <summary>
    /// The serialized event payload, or null when the event has none.
    /// </summary>
    [Id(1)]
    public byte[]? Data { get; set; }

    /// <summary>
    /// When the event was kept, in UTC ticks.
    /// </summary>
    [Id(2)]
    public long At { get; set; }

    /// <summary>
    /// The one player the event was sent to, or null when it was sent to every member.
    /// </summary>
    [Id(3)]
    public string? Only { get; set; }

    /// <summary>
    /// The player a broadcast left out, or null when it left out nobody.
    /// </summary>
    [Id(4)]
    public string? Except { get; set; }

    /// <summary>
    /// Whether <paramref name="player"/> was sent this event, and so may read it.
    /// </summary>
    /// <param name="player">The player id of the reader.</param>
    /// <returns>True when the event was addressed to the player.</returns>
    public readonly bool IsFor(string player) => Only is null ? Except != player : Only == player;
}

/// <summary>
/// What the room record knows about one sealed block.
/// </summary>
[GenerateSerializer]
public struct HistoryBlockInfo
{
    /// <summary>
    /// The block's number, which names its stored state.
    /// </summary>
    [Id(0)]
    public long Number { get; set; }

    /// <summary>
    /// The position of the block's first entry.
    /// </summary>
    [Id(1)]
    public long First { get; set; }

    /// <summary>
    /// How many entries the block holds.
    /// </summary>
    [Id(2)]
    public int Count { get; set; }

    /// <summary>
    /// The payload bytes of the block's entries.
    /// </summary>
    [Id(3)]
    public long Bytes { get; set; }

    /// <summary>
    /// When the block's newest entry was kept, in UTC ticks.
    /// </summary>
    [Id(4)]
    public long NewestAt { get; set; }

    /// <summary>
    /// A random number the block was sealed with. The stored block carries the same one; a stored block with
    /// another was written by something else and is not read.
    /// </summary>
    [Id(5)]
    public long Seal { get; set; }
}

/// <summary>
/// A sealed block of kept events: written once when the open block is full, and never changed.
/// </summary>
[GenerateSerializer]
public sealed class HistoryBlock
{
    /// <summary>
    /// The incarnation of the room that sealed the block. A block of another incarnation was left behind by an
    /// earlier room with the same id and is never read.
    /// </summary>
    [Id(0)]
    public string? Incarnation { get; set; }

    /// <summary>
    /// The position of the first entry.
    /// </summary>
    [Id(1)]
    public long First { get; set; }

    /// <summary>
    /// The entries, oldest first.
    /// </summary>
    [Id(2)]
    public List<HistoryEntry> Entries { get; set; } = [];

    /// <summary>
    /// The random number the block was sealed with, which the room record holds too (<see cref="HistoryBlockInfo.Seal"/>).
    /// </summary>
    [Id(3)]
    public long Seal { get; set; }
}
