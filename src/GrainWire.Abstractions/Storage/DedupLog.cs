namespace GrainWire.Storage;

/// <summary>
/// The command ids a room remembers for one player in one block (the record's open block, or a sealed
/// <see cref="DedupBlock"/>), so that a retried command gets its first outcome instead of running again. Only commands
/// that succeeded are remembered: their outcome is <c>ok</c>, with the handler's result.
/// </summary>
/// <remarks>
/// Every commit writes the whole room record, the open block included. So an entry is two list items and no object of
/// its own, and a result is a string keyed by a number: a storage provider's serializer writes each in a few bytes,
/// without a type name and without repeating the command id.
/// </remarks>
[GenerateSerializer]
public sealed class DedupLog
{
    /// <summary>
    /// The remembered command ids, oldest first.
    /// </summary>
    [Id(0)]
    public List<string> CommandIds { get; set; } = [];

    /// <summary>
    /// When each command of <see cref="CommandIds"/> was handled, in UTC ticks, at the same index.
    /// </summary>
    [Id(1)]
    public List<long> At { get; set; } = [];

    /// <summary>
    /// The handler's serialized result, in base64, by the command's index in <see cref="CommandIds"/>, for the
    /// remembered commands that returned one; null when none did.
    /// </summary>
    [Id(3)]
    public Dictionary<int, string>? Results { get; set; }
}
