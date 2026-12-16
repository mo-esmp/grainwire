namespace GrainWire.Storage;

/// <summary>
/// One block of the command ids a room remembers, so that a retried command gets its first outcome instead of running
/// again: the record's open block, or a sealed <see cref="DedupBlock"/>. Only commands that succeeded are remembered.
/// </summary>
/// <remarks>
/// Every commit writes the open block with the record. So the block keeps lists shared by all its entries, and an
/// entry is an item in each of them with no object of its own: a storage provider's serializer writes each sender's
/// player key once, and an entry in a few bytes besides its id, without a type name.
/// </remarks>
[GenerateSerializer]
public sealed class DedupLog
{
    /// <summary>
    /// The distinct player keys of the block's entries.
    /// </summary>
    [Id(0)]
    public List<string> Players { get; set; } = [];

    /// <summary>
    /// The remembered command ids, oldest first.
    /// </summary>
    [Id(1)]
    public List<string> CommandIds { get; set; } = [];

    /// <summary>
    /// When each command was handled, in UTC ticks, at the same index as its id.
    /// </summary>
    [Id(2)]
    public List<long> At { get; set; } = [];

    /// <summary>
    /// The index in <see cref="Players"/> of the player who sent each command, at the same index as its id.
    /// </summary>
    [Id(3)]
    public List<int> Player { get; set; } = [];

    /// <summary>
    /// Where each command's result is, at the same index as its id: 0 when the handler returned none, -1 when it was
    /// too large to keep, otherwise its position among the room's kept results (see <see cref="DedupResultChunk"/>).
    /// Null while every entry of the block has 0.
    /// </summary>
    [Id(4)]
    public List<long>? Result { get; set; }

    /// <summary>
    /// How many commands the block remembers.
    /// </summary>
    public int Count => CommandIds.Count;
}
