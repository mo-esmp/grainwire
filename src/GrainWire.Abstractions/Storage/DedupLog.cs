namespace GrainWire.Storage;

/// <summary>
/// The command ids a room remembers for one player, so that a retried command gets its first outcome instead of
/// running again. Only commands that succeeded are remembered: their outcome is <c>ok</c>, with the handler's result.
/// </summary>
/// <remarks>
/// Every commit writes the whole room record, this log included, and a player who sends often has hundreds or
/// thousands of entries in it. So an entry is two list items and no object of its own: a storage provider's
/// serializer writes it in a few bytes, without a type name.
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
    /// The handler's serialized result, by command id, for the remembered commands that returned one; null when none
    /// did.
    /// </summary>
    [Id(2)]
    public Dictionary<string, byte[]>? Results { get; set; }
}
