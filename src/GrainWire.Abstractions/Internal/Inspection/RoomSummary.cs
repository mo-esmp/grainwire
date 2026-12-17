namespace GrainWire.Internal;

/// <summary>
/// What a silo knows of one active room, at a glance. The room writes it during its own turn; other threads read it
/// without a lock, each field whole, so two fields of one summary may be a moment apart. A summary costs at most 256
/// bytes: it holds nothing that can be derived.
/// </summary>
internal sealed class RoomSummary
{
    private readonly string _roomType;
    private bool _creating;
    private int _members;
    private int _online;

    /// <summary>
    /// Creates the summary of the room in <paramref name="context"/>.
    /// </summary>
    /// <param name="context">The room's activation.</param>
    /// <param name="roomType">The room type name.</param>
    /// <param name="stored">Whether the room keeps its record in storage.</param>
    public RoomSummary(IGrainContext context, string roomType, bool stored)
        : this(context.GrainId, roomType, stored)
    {
    }

    /// <summary>
    /// Creates the summary of the room with the grain id <paramref name="id"/>.
    /// </summary>
    /// <param name="id">The room's grain id.</param>
    /// <param name="roomType">The room type name.</param>
    /// <param name="stored">Whether the room keeps its record in storage.</param>
    public RoomSummary(GrainId id, string roomType, bool stored)
    {
        Id = id;
        _roomType = roomType;
        Stored = stored;
    }

    /// <summary>The room's grain id.</summary>
    public GrainId Id { get; }

    /// <summary>The room type name.</summary>
    public string RoomType => _roomType;

    /// <summary>
    /// The room's id. It is made from <see cref="Id"/> when asked for, not kept.
    /// </summary>
    // Safe: a room is a grain with a string key, and ToString of a key made from a string returns it, never null.
    public string RoomId => Id.Key.ToString()!;

    /// <summary>Whether the room keeps its record in storage, and not in memory.</summary>
    public bool Stored { get; }

    /// <summary>
    /// Whether the room is being created: a join has started to create it and the creation has not committed. Such a
    /// room is listed, because its hooks can hang, but is counted by no metric.
    /// </summary>
    public bool Creating
    {
        get => Volatile.Read(ref _creating);
        set => Volatile.Write(ref _creating, value);
    }

    /// <summary>The number of members, online or not.</summary>
    public int Members
    {
        get => Volatile.Read(ref _members);
        set => Volatile.Write(ref _members, value);
    }

    /// <summary>Whether the summary is in a table now. Written by <see cref="RoomTable"/>, in the room's turn.</summary>
    internal bool Listed { get; set; }

    /// <summary>The number of members who are online.</summary>
    public int Online
    {
        get => Volatile.Read(ref _online);
        set => Volatile.Write(ref _online, value);
    }
}
