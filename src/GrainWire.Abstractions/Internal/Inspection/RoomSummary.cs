namespace GrainWire.Internal;

/// <summary>
/// What a silo knows of one active room, at a glance. The room writes it during its own turn; other threads read it
/// without a lock, each field whole, so two fields of one summary may be a moment apart. A summary costs at most 256
/// bytes with its entry in the table: it holds nothing that can be derived, its times are <see langword="long"/> and its
/// names are references to strings the room has anyway. It also holds the look into the room that waits, if any.
/// </summary>
internal sealed class RoomSummary
{
    private readonly string _roomType;
    private string? _incarnation;
    private string? _latestProblemName;
    private string? _turnName;
    private RoomLook? _look;
    private long _createdAt;
    private long _lastActivity;
    private long _commands;
    private long _rejections;
    private long _problems;
    private long _latestProblemAt;
    private long _turnStartedAt;
    private long _stateHeld;
    private int _members;
    private int _online;
    private bool _creating;
    private byte _latestProblemKind;
    private byte _turnKind;

    /// <summary>
    /// Creates the summary of the room in <paramref name="context"/>.
    /// </summary>
    /// <param name="context">The room's activation.</param>
    /// <param name="roomType">The room type name.</param>
    /// <param name="stored">Whether the room keeps its record in storage.</param>
    /// <param name="activeSince">When the activation began, in UTC ticks.</param>
    public RoomSummary(IGrainContext context, string roomType, bool stored, long activeSince)
    {
        Context = context;
        _roomType = roomType;
        Stored = stored;
        ActiveSince = activeSince;
    }

    /// <summary>The room's activation. Orleans keeps it anyway, so the summary holds the grain id through it.</summary>
    public IGrainContext Context { get; }

    /// <summary>The room's grain id.</summary>
    public GrainId Id => Context.GrainId;

    /// <summary>The room type name.</summary>
    public string RoomType => _roomType;

    /// <summary>
    /// The room's id. It is made from <see cref="Id"/> when asked for, not kept.
    /// </summary>
    // Safe: a room is a grain with a string key, and ToString of a key made from a string returns it, never null.
    public string RoomId => Id.Key.ToString()!;

    /// <summary>The room's incarnation, or null while the room is being created.</summary>
    public string? Incarnation
    {
        get => Volatile.Read(ref _incarnation);
        set => Volatile.Write(ref _incarnation, value);
    }

    /// <summary>When the room was created, in UTC ticks; 0 while it is being created.</summary>
    public long CreatedAt
    {
        get => Volatile.Read(ref _createdAt);
        set => Volatile.Write(ref _createdAt, value);
    }

    /// <summary>When this activation of the room began, in UTC ticks.</summary>
    public long ActiveSince { get; }

    /// <summary>
    /// When the room last had a command, a join or a departure, in UTC ticks; 0 if it had none in this activation. A
    /// lease renewal is no activity.
    /// </summary>
    public long LastActivity
    {
        get => Volatile.Read(ref _lastActivity);
        set => Volatile.Write(ref _lastActivity, value);
    }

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

    /// <summary>
    /// The commands that reached the room in this activation, refused ones included; a repeated command that was
    /// answered from what the room remembers is none.
    /// </summary>
    public long Commands => Volatile.Read(ref _commands);

    /// <summary>The <see cref="Commands"/> that were refused, for whatever reason. One that failed on the server is none.</summary>
    public long Rejections => Volatile.Read(ref _rejections);

    /// <summary>The problems of the room in this activation. The silo's log may keep fewer of them.</summary>
    public long Problems => Volatile.Read(ref _problems);

    /// <summary>The kind of the latest problem; meaningful only when <see cref="LatestProblemAt"/> is not 0.</summary>
    public ProblemKind LatestProblemKind => (ProblemKind)Volatile.Read(ref _latestProblemKind);

    /// <summary>The command, hook or call of the latest problem, or null when there was none.</summary>
    public string? LatestProblemName => Volatile.Read(ref _latestProblemName);

    /// <summary>When the latest problem happened, in UTC ticks; 0 when there was none.</summary>
    public long LatestProblemAt => Volatile.Read(ref _latestProblemAt);

    /// <summary>
    /// Counts a command that reached the room, as its activity. Called by <see cref="RoomTable"/>, in the room's turn.
    /// </summary>
    /// <param name="rejected">Whether the command was refused.</param>
    /// <param name="at">When, in UTC ticks.</param>
    internal void CountCommand(bool rejected, long at)
    {
        // Only the room writes, one turn at a time, so a read and a write are enough; readers see each count whole.
        Volatile.Write(ref _commands, _commands + 1);
        if (rejected)
        {
            Volatile.Write(ref _rejections, _rejections + 1);
        }

        LastActivity = at;
    }

    /// <summary>
    /// Counts a problem and makes it the latest. Called by <see cref="RoomTable"/>, in the room's turn. The time is
    /// written last, so a reader that finds it new finds the kind and name of the same problem, or of a newer one.
    /// </summary>
    /// <param name="kind">What went wrong.</param>
    /// <param name="name">The command, hook or call that failed.</param>
    /// <param name="at">When, in UTC ticks.</param>
    internal void CountProblem(ProblemKind kind, string name, long at)
    {
        Volatile.Write(ref _problems, _problems + 1);
        Volatile.Write(ref _latestProblemKind, (byte)kind);
        Volatile.Write(ref _latestProblemName, name);
        Volatile.Write(ref _latestProblemAt, at);
    }

    /// <summary>
    /// Notes what has the room's turn from now on. Called by the room, in that turn. The start is written last.
    /// </summary>
    /// <param name="kind">What has the turn.</param>
    /// <param name="name">The command's or the deadline's name, or null.</param>
    public void EnterTurn(TurnKind kind, string? name)
    {
        Volatile.Write(ref _turnKind, (byte)kind);
        Volatile.Write(ref _turnName, name);

        // 0 means "no turn": a clock that reads 0, just after the machine started, is taken as 1.
        Volatile.Write(ref _turnStartedAt, Math.Max(1, Environment.TickCount64));
    }

    /// <summary>
    /// The look that waits for its turn in the room, or null. Everyone who asks while it waits gets that one, so that a
    /// room's queue holds at most one look however often it is asked.
    /// </summary>
    internal RoomLook? Look => Volatile.Read(ref _look);

    /// <summary>Makes <paramref name="look"/> the one that waits, unless another one does.</summary>
    /// <param name="look">The new look.</param>
    /// <returns>True when <paramref name="look"/> is now the one that waits; false when another one was first.</returns>
    internal bool TryBeginLook(RoomLook look) => Interlocked.CompareExchange(ref _look, look, null) is null;

    /// <summary>Takes <paramref name="look"/> off the summary once its turn has run or will never run; a newer look stays.</summary>
    /// <param name="look">The look that ended.</param>
    internal void EndLook(RoomLook look) => Interlocked.CompareExchange(ref _look, null, look);

    /// <summary>
    /// Notes that the room's state was too large to send, so that until <paramref name="untilUtcTicks"/> a look answers
    /// its size alone and does not serialize it again. Called by the room, in its turn.
    /// </summary>
    /// <param name="untilUtcTicks">Until when, in UTC ticks; kept to the next whole second.</param>
    /// <param name="bytes">The size of the serialized state.</param>
    internal void HoldState(long untilUtcTicks, int bytes)
    {
        // One field for both, to keep the summary within its bytes: the whole seconds since 1970 in the upper half, which
        // they fit until the year 2106, and the size in the lower.
        long seconds = Math.Max(0, (untilUtcTicks - DateTime.UnixEpoch.Ticks + TimeSpan.TicksPerSecond - 1) / TimeSpan.TicksPerSecond);
        Volatile.Write(ref _stateHeld, (long)(((ulong)seconds << 32) | (uint)bytes));
    }

    /// <summary>Whether the room's state is held back from looks now, as <see cref="HoldState"/> noted. Called by the room, in its turn.</summary>
    /// <param name="nowUtcTicks">Now, in UTC ticks, by the room's clock.</param>
    /// <param name="bytes">The size of the state that was too large; 0 when it is not held back.</param>
    /// <returns>True when a look is to answer the size alone.</returns>
    internal bool IsStateHeld(long nowUtcTicks, out int bytes)
    {
        long held = Volatile.Read(ref _stateHeld);
        if (held != 0 && nowUtcTicks < DateTime.UnixEpoch.Ticks + (long)((ulong)held >> 32) * TimeSpan.TicksPerSecond)
        {
            bytes = (int)(uint)held;
            return true;
        }

        bytes = 0;
        return false;
    }

    /// <summary>
    /// Notes that nothing has the room's turn. Called by the room, at the end of the turn it entered. The start is
    /// cleared first, so a reader that still finds the name finds the start changed and takes the turn as over.
    /// </summary>
    public void LeaveTurn()
    {
        Volatile.Write(ref _turnStartedAt, 0);

        // A deadline's name can be long, and an idle room would otherwise keep it alive through its summary alone.
        Volatile.Write(ref _turnName, null);
    }

    /// <summary>
    /// Reads what has the room's turn. Any thread may call it. The start is read before and after the kind and the
    /// name: when it changed between the two, the turn ended or another began meanwhile, and that room is not stuck,
    /// so the answer is that nothing has it. Two turns that begin in the same tick of <see cref="Environment.TickCount64"/>
    /// (10 to 16 ms on Windows) note the same start, so a reader can get the kind of one and the name of the other: only
    /// for a turn younger than a tick, never for a stuck one.
    /// </summary>
    /// <param name="kind">What has the turn.</param>
    /// <param name="name">The command's or the deadline's name, or null.</param>
    /// <param name="startedAt">When the turn began, as <see cref="Environment.TickCount64"/>.</param>
    /// <returns>False when nothing has the turn; the out values are then default.</returns>
    public bool TryGetTurn(out TurnKind kind, out string? name, out long startedAt)
    {
        startedAt = Volatile.Read(ref _turnStartedAt);
        kind = (TurnKind)Volatile.Read(ref _turnKind);
        name = Volatile.Read(ref _turnName);
        if (startedAt != 0 && Volatile.Read(ref _turnStartedAt) == startedAt)
        {
            return true;
        }

        (kind, name, startedAt) = (default, null, 0);
        return false;
    }
}

/// <summary>What has a room's turn, as its summary notes it.</summary>
[GenerateSerializer]
internal enum TurnKind : byte
{
    /// <summary>A join that creates the room: <c>OnCreate</c> and the creator's <c>OnJoin</c> run in it.</summary>
    Create,

    /// <summary>A join to a room that exists.</summary>
    Join,

    /// <summary>A command; the name is the command's.</summary>
    Command,

    /// <summary>A sync of a client that came back.</summary>
    Sync,

    /// <summary>A connection that leaves.</summary>
    Leave,

    /// <summary>Connections that a gateway lost.</summary>
    Detach,

    /// <summary>A gateway's lease renewal.</summary>
    Renew,

    /// <summary>A read of a page of the room's history, which starts no operation.</summary>
    History,

    /// <summary>A member whose grace period ran out.</summary>
    Grace,

    /// <summary>The check for gateways whose leases ran out.</summary>
    Leases,

    /// <summary>A deadline; the name is the deadline's.</summary>
    Deadline,

    /// <summary>Work that the room's own code runs through <c>ExecuteAsync</c>.</summary>
    Execute,

    /// <summary>A look into the room from the live room view, which starts no operation.</summary>
    Inspect,
}
