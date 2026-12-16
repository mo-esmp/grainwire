namespace GrainWire;

/// <summary>
/// Settings of one room type. Configure with <c>silo.AddGrainWire(gw =&gt; gw.ConfigureRoom("chess", o =&gt; ...))</c>.
/// </summary>
public sealed class RoomOptions
{
    /// <summary>
    /// How long a member with no connection stays "reconnecting" before they are removed.
    /// </summary>
    public TimeSpan GracePeriod { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// The most members a room can hold. Further joins are rejected as room-full.
    /// </summary>
    public int MaxMembers { get; set; } = 1000;

    /// <summary>
    /// How state changes are undone when a handler is rejected or throws.
    /// </summary>
    public RollbackMode Rollback { get; set; } = RollbackMode.Copy;

    /// <summary>
    /// Name of an Orleans grain storage provider. Null (default) keeps the room in memory only.
    /// </summary>
    public string? StorageProvider { get; set; }

    /// <summary>
    /// A gateway that has not renewed for this long is treated as dead.
    /// </summary>
    public TimeSpan LeaseTimeout { get; set; } = TimeSpan.FromSeconds(25);

    /// <summary>
    /// How often the room checks whether gateway leases have expired.
    /// </summary>
    public TimeSpan LeaseCheckInterval { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// How many command ids the room remembers in all for retry de-duplication, so that a retried command returns its
    /// first outcome instead of running twice. Ids younger than <see cref="DedupWindow"/> are remembered up to this
    /// many, the newest first, and at least this many however long the player keys are. The handlers' results are kept apart, up to
    /// 2 MiB in a room and none over 16 KiB: a retry whose result is no longer kept is answered <c>unavailable</c>, and
    /// does not run.
    /// </summary>
    /// <remarks>
    /// A persistent room saves only the newest block with its record; older blocks are stored once each, and read
    /// when the room activates again. A larger capacity covers busier rooms and costs more reads then.
    /// </remarks>
    public int DedupCapacity { get; set; } = 16_384;

    /// <summary>
    /// How long a command id is remembered: every id younger than this, up to <see cref="DedupCapacity"/>. An id can
    /// be remembered for longer, until the rest of its block ages out.
    /// </summary>
    public TimeSpan DedupWindow { get; set; } = TimeSpan.FromMinutes(10);

    /// <summary>
    /// How much of the events a room keeps (<c>Broadcast(..., keep: true)</c>) stays readable.
    /// </summary>
    public RoomHistoryOptions History { get; } = new();
}
