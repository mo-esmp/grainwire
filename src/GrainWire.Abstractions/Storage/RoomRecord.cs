namespace GrainWire.Storage;

/// <summary>
/// Everything about a room that is saved when the room type has a storage provider.
/// </summary>
/// <typeparam name="TState">The room's state type.</typeparam>
[GenerateSerializer]
public sealed class RoomRecord<TState> where TState : class, new()
{
    /// <summary>
    /// True once the room has been created.
    /// </summary>
    [Id(0)]
    public bool Exists { get; set; }

    /// <summary>
    /// Room incarnation (<c>ri</c>): set when the room is created, stable for its lifetime.
    /// </summary>
    [Id(1)]
    public string? Incarnation { get; set; }

    /// <summary>
    /// The app-defined room state.
    /// </summary>
    [Id(2)]
    public TState State { get; set; } = new();

    /// <summary>
    /// Members by player id.
    /// </summary>
    [Id(3)]
    public Dictionary<string, MemberRecord> Members { get; set; } = [];

    /// <summary>
    /// The newest commands the room remembers for retry de-duplication, by player id: those not yet sealed into a
    /// block, at most a block's worth for the whole room (see <see cref="DedupBlocks"/>).
    /// </summary>
    [Id(4)]
    public Dictionary<string, DedupLog> Dedup { get; set; } = [];

    /// <summary>
    /// Scheduled deadlines by name.
    /// </summary>
    [Id(5)]
    public Dictionary<string, DateTimeOffset> Deadlines { get; set; } = [];

    /// <summary>
    /// When the room was created.
    /// </summary>
    [Id(6)]
    public DateTimeOffset CreatedAt { get; set; }

    /// <summary>
    /// The room's kept events, or null while it has kept none.
    /// </summary>
    [Id(7)]
    public RoomHistory? History { get; set; }

    /// <summary>
    /// The index of the sealed blocks of remembered commands, each stored once as a <see cref="DedupBlock"/> of its
    /// own; null until the room has sealed one.
    /// </summary>
    [Id(8)]
    public DedupIndex? DedupBlocks { get; set; }
}
