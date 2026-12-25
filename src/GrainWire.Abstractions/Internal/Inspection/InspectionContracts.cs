namespace GrainWire.Internal;

/// <summary>
/// The grain of one silo that answers for the rooms active on it and the problems it keeps: one per silo, keyed by the
/// silo's address (<see cref="SiloAddress.ToParsableString"/>) and placed on that silo alone, so that one silo that
/// hangs or is gone holds up only the question to it. It only reads, so questions to it interleave.
/// </summary>
internal interface ISiloInspectorGrain : IGrainWithStringKey
{
    /// <summary>The silo's rooms by type, how many need attention, and the silo's totals.</summary>
    /// <returns>The overview of this silo.</returns>
    /// <exception cref="OrleansException">The silo the key names is not an active silo of the cluster.</exception>
    [ResponseTimeout("00:00:05")]
    Task<SiloOverview> Overview();

    /// <summary>
    /// The rooms of this silo that match <paramref name="query"/>, the best <see cref="RoomQuery.Limit"/> of them in its
    /// order, and how many matched in all.
    /// </summary>
    /// <param name="query">The filter, the order and the limit; the limit is taken as 1 to <see cref="RoomOrder.MaxLimit"/>.</param>
    /// <returns>The rows, best first.</returns>
    /// <exception cref="OrleansException">The silo the key names is not an active silo of the cluster.</exception>
    [ResponseTimeout("00:00:05")]
    Task<SiloRooms> Rooms(RoomQuery query);

    /// <summary>The latest problems this silo keeps, newest first, and how many of those it keeps matched.</summary>
    /// <param name="type">Only the problems of this room type; null for all.</param>
    /// <param name="limit">The most to return, taken as 1 to <see cref="RoomOrder.MaxProblems"/>.</param>
    /// <returns>The problems.</returns>
    /// <exception cref="OrleansException">The silo the key names is not an active silo of the cluster.</exception>
    [ResponseTimeout("00:00:05")]
    Task<SiloProblems> Problems(string? type, int limit);

    /// <summary>
    /// Looks into one room of this silo, in a turn of its own, without waking it or keeping it awake (design 6.5). A room
    /// that does not answer within <see cref="RoomLook.Wait"/> is shown by its summary alone, as
    /// <see cref="LookOutcome.NoAnswer"/>.
    /// </summary>
    /// <param name="type">The room type name.</param>
    /// <param name="id">The room's id.</param>
    /// <returns>
    /// The room, or an answer without <see cref="SiloRoom.Details"/> when it is not active here, or closes or goes to
    /// sleep while it is asked. A type or id that cannot name a room is not active anywhere.
    /// </returns>
    /// <exception cref="OrleansException">The silo the key names is not an active silo of the cluster.</exception>
    [ResponseTimeout("00:00:05")]
    Task<SiloRoom> Room(string type, string id);
}

/// <summary>What every answer of a silo's inspector says besides its content: who answered, when, and whom it knows.</summary>
[GenerateSerializer, Immutable]
internal abstract record SiloAnswer
{
    /// <summary>The silo that answered.</summary>
    [Id(0)] public SiloAddress Silo { get; init; } = SiloAddress.Zero;

    /// <summary>When it answered, by its clock.</summary>
    [Id(1)] public DateTimeOffset At { get; init; }

    /// <summary>
    /// The silos this silo knows to be active, itself included, as it follows the cluster's membership: a host whose
    /// own view is older learns of new silos and of gone ones from these.
    /// </summary>
    [Id(2)] public IReadOnlyList<PeerSilo> Peers { get; init; } = [];
}

/// <summary>An active silo as another silo knows it, by the grain types of its manifest.</summary>
/// <param name="Silo">The silo's address.</param>
/// <param name="HasRooms">Whether the silo hosts any room type; false when <paramref name="Unknown"/>.</param>
/// <param name="HasInspector">
/// Whether the silo has the inspector grain. One with rooms and no inspector runs an older version of GrainWire. False
/// when <paramref name="Unknown"/>.
/// </param>
/// <param name="Unknown">
/// Whether the manifest of the silo had not reached the one that knows it, as for a moment after it joined: then what it
/// has is not known, and the two above say nothing. A silo with no room is not unknown.
/// </param>
[GenerateSerializer, Immutable]
internal sealed record PeerSilo(
    [property: Id(0)] SiloAddress Silo,
    [property: Id(1)] bool HasRooms,
    [property: Id(2)] bool HasInspector,
    [property: Id(3)] bool Unknown = false);

/// <summary>The rooms of one type on a silo.</summary>
/// <param name="Type">The room type name.</param>
/// <param name="Rooms">How many rooms of the type are in the silo's table, those being created included.</param>
/// <param name="Online">How many members of those rooms are online.</param>
[GenerateSerializer, Immutable]
internal sealed record TypeCount([property: Id(0)] string Type, [property: Id(1)] int Rooms, [property: Id(2)] int Online);

/// <summary>
/// What a silo's rooms of one type did with one command since the silo started. Counted are the commands that ran, as the
/// metric <c>grainwire.room.command.duration</c> counts them: one that was refused before it ran is not among them.
/// </summary>
/// <param name="Type">The room type name.</param>
/// <param name="Name">The command's name if the room class declares it, otherwise <see cref="RoomMetrics.Other"/>.</param>
/// <param name="Count">How many times it ran.</param>
/// <param name="Rejections">How many of those the room refused.</param>
/// <param name="Failures">How many of those failed on the server.</param>
/// <param name="Milliseconds">How long all of them took together, each from the start of its operation to its commit.</param>
[GenerateSerializer, Immutable]
internal sealed record CommandCount(
    [property: Id(0)] string Type,
    [property: Id(1)] string Name,
    [property: Id(2)] long Count,
    [property: Id(3)] long Rejections,
    [property: Id(4)] long Failures,
    [property: Id(5)] double Milliseconds);

/// <summary>A silo's rooms at a glance.</summary>
[GenerateSerializer, Immutable]
internal sealed record SiloOverview : SiloAnswer
{
    /// <summary>The rooms by type, in the order of the type names.</summary>
    [Id(0)] public IReadOnlyList<TypeCount> Types { get; init; } = [];

    /// <summary>The rooms that need attention: those that are stuck and those with problems.</summary>
    [Id(1)] public int Attention { get; init; }

    /// <summary>The commands that reached the silo's rooms; never goes down while the silo runs.</summary>
    [Id(2)] public long Commands { get; init; }

    /// <summary>The commands of the silo's rooms that were refused; never goes down while the silo runs.</summary>
    [Id(3)] public long Rejections { get; init; }

    /// <summary>The problems of the silo's rooms; never goes down while the silo runs. The silo keeps fewer of them.</summary>
    [Id(4)] public long Problems { get; init; }

    /// <summary>
    /// What the rooms did with each command that ran, in the order of the type names and then of the commands' names. Its
    /// length is bounded by the commands the room classes of the silo declare. No count goes down while the silo runs.
    /// </summary>
    [Id(5)] public IReadOnlyList<CommandCount> ByCommand { get; init; } = [];
}

/// <summary>A silo's part of the list of rooms.</summary>
[GenerateSerializer, Immutable]
internal sealed record SiloRooms : SiloAnswer
{
    /// <summary>The best rooms of those that matched, best first, at most as many as were asked for.</summary>
    [Id(0)] public IReadOnlyList<RoomRow> Rooms { get; init; } = [];

    /// <summary>How many rooms of the silo matched, of which <see cref="Rooms"/> are the best.</summary>
    [Id(1)] public int Matched { get; init; }
}

/// <summary>A silo's latest problems.</summary>
[GenerateSerializer, Immutable]
internal sealed record SiloProblems : SiloAnswer
{
    /// <summary>The latest problems, newest first, at most as many as were asked for.</summary>
    [Id(0)] public IReadOnlyList<RoomProblem> Problems { get; init; } = [];

    /// <summary>How many of the problems the silo keeps matched, of which <see cref="Problems"/> are the latest.</summary>
    [Id(1)] public int Matched { get; init; }
}

/// <summary>
/// One room in a list: its summary as the silo had it when asked, with the latest problem's kind, name and time but no
/// message or stack trace. Every text is at most <see cref="RoomOrder.MaxText"/> characters.
/// </summary>
[GenerateSerializer, Immutable]
internal sealed record RoomRow
{
    /// <summary>The room type name.</summary>
    [Id(0)] public string Type { get; init; } = "";

    /// <summary>The room's id.</summary>
    [Id(1)] public string Id { get; init; } = "";

    /// <summary>The silo the room is active on.</summary>
    [Id(2)] public SiloAddress Silo { get; init; } = SiloAddress.Zero;

    /// <summary>The room's incarnation, or null while it is being created.</summary>
    [Id(3)] public string? Incarnation { get; init; }

    /// <summary>When the room was created, or null while it is being created.</summary>
    [Id(4)] public DateTimeOffset? CreatedAt { get; init; }

    /// <summary>When this activation of the room began.</summary>
    [Id(5)] public DateTimeOffset ActiveSince { get; init; }

    /// <summary>Whether the room keeps its record in storage, and not in memory.</summary>
    [Id(6)] public bool Stored { get; init; }

    /// <summary>Whether the room is being created.</summary>
    [Id(7)] public bool Creating { get; init; }

    /// <summary>The number of members, online or not.</summary>
    [Id(8)] public int Members { get; init; }

    /// <summary>The number of members who are online.</summary>
    [Id(9)] public int Online { get; init; }

    /// <summary>The commands that reached the room in this activation.</summary>
    [Id(10)] public long Commands { get; init; }

    /// <summary>The commands of the room that were refused in this activation.</summary>
    [Id(11)] public long Rejections { get; init; }

    /// <summary>The problems of the room in this activation.</summary>
    [Id(12)] public long Problems { get; init; }

    /// <summary>When the room last had a command, a join or a departure, or null if it had none in this activation.</summary>
    [Id(13)] public DateTimeOffset? LastActivity { get; init; }

    /// <summary>What has the room's turn, or null when nothing has.</summary>
    [Id(14)] public TurnKind? Running { get; init; }

    /// <summary>The name of the command or deadline that has the room's turn, or null.</summary>
    [Id(15)] public string? RunningName { get; init; }

    /// <summary>How long what has the room's turn has had it, in milliseconds; 0 when nothing has.</summary>
    [Id(16)] public long RunningMs { get; init; }

    /// <summary>
    /// Whether one call has had the room's turn for more than <see cref="RoomOrder.StuckAfterMs"/>. The row is made
    /// after the room was filtered and ranked, each reading the turn again, so a row ranked as stuck can say false
    /// here when the turn ended in between. A silo's answer is in the order of the ranks it took, which the ranks of
    /// its rows (<see cref="RoomOrder.Rank(RoomRow, RoomSort)"/>) may then not quite follow.
    /// </summary>
    [Id(17)] public bool Stuck { get; init; }

    /// <summary>The kind of the latest problem, or null when there was none.</summary>
    [Id(18)] public ProblemKind? LatestProblemKind { get; init; }

    /// <summary>The command, hook or call of the latest problem, or null when there was none.</summary>
    [Id(19)] public string? LatestProblemName { get; init; }

    /// <summary>When the latest problem happened, or null when there was none.</summary>
    [Id(20)] public DateTimeOffset? LatestProblemAt { get; init; }
}

/// <summary>A question for a silo's list of rooms.</summary>
/// <param name="Type">Only the rooms of this type; null for all.</param>
/// <param name="Search">
/// Only the rooms whose id contains this, in any case; null or empty for all. A search longer than any room id
/// (<see cref="UserChannel.MaxPlayerLength"/>) matches nothing.
/// </param>
/// <param name="Attention">Only the rooms that need attention: those that are stuck and those with problems.</param>
/// <param name="Sort">The order.</param>
/// <param name="Limit">The most rooms to return; taken as 1 to <see cref="RoomOrder.MaxLimit"/>.</param>
[GenerateSerializer, Immutable]
internal sealed record RoomQuery(
    [property: Id(0)] string? Type,
    [property: Id(1)] string? Search,
    [property: Id(2)] bool Attention,
    [property: Id(3)] RoomSort Sort,
    [property: Id(4)] int Limit);

/// <summary>The orders of a list of rooms.</summary>
[GenerateSerializer]
internal enum RoomSort
{
    /// <summary>Stuck rooms first, longest first; then rooms with problems, the latest first; then the rest, the last active first.</summary>
    Attention,

    /// <summary>The most members first.</summary>
    Members,

    /// <summary>The most commands in this activation first.</summary>
    Commands,

    /// <summary>The latest created first; a room being created is as new as its activation.</summary>
    Newest,
}

/// <summary>A silo's look into one room.</summary>
[GenerateSerializer, Immutable]
internal sealed record SiloRoom : SiloAnswer
{
    /// <summary>The room, or null when it is not active on this silo.</summary>
    [Id(0)] public RoomDetails? Details { get; init; }
}

/// <summary>
/// One room as a look found it: its row, made in the same turn as the rest, the problems the silo keeps of it, and what
/// came of the look. The answer is bounded whatever the room holds: state over <see cref="RoomLook.MaxStateBytes"/> is
/// not sent, the lists take at most <see cref="RoomLook.MaxListBytes"/> of text, and the counts are always the full ones.
/// </summary>
[GenerateSerializer, Immutable]
internal sealed record RoomDetails
{
    /// <summary>The room's summary. When the room did not answer, as the silo had it after the wait.</summary>
    [Id(0)] public RoomRow Room { get; init; } = new();

    /// <summary>The problems the silo keeps of the room, newest first; at most <see cref="ProblemLog.PerRoom"/>.</summary>
    [Id(1)] public IReadOnlyList<RoomProblem> Problems { get; init; } = [];

    /// <summary>What came of the look; anything but <see cref="LookOutcome.NoAnswer"/> means the lists below are the room's.</summary>
    [Id(2)] public LookOutcome Outcome { get; init; }

    /// <summary>The state the room shows, serialized by its serializer; null unless <see cref="Outcome"/> is <see cref="LookOutcome.Ok"/>.</summary>
    [Id(3)] public byte[]? State { get; init; }

    /// <summary>The size of the serialized state, also of one too large to be sent; 0 when there is none.</summary>
    [Id(4)] public int StateBytes { get; init; }

    /// <summary>Why the state could not be shown, at most <see cref="RoomLook.MaxStateError"/> characters; null otherwise.</summary>
    [Id(5)] public string? StateError { get; init; }

    /// <summary>The first members, at most <see cref="RoomLook.MaxMembers"/>, in the room's order.</summary>
    [Id(6)] public IReadOnlyList<MemberRow> Members { get; init; } = [];

    /// <summary>How many members the room has.</summary>
    [Id(7)] public int MemberCount { get; init; }

    /// <summary>The deadlines that are due first, at most <see cref="RoomLook.MaxDeadlines"/>, the soonest first.</summary>
    [Id(8)] public IReadOnlyList<DeadlineRow> Deadlines { get; init; } = [];

    /// <summary>How many deadlines the room has.</summary>
    [Id(9)] public int DeadlineCount { get; init; }

    /// <summary>Whether a member or a deadline was left out, or a text in one of them was cut.</summary>
    [Id(10)] public bool Truncated { get; init; }

    /// <summary>
    /// How many kept events the room's record holds. A look reads no storage, and the times of the events of a sealed
    /// block are in the block alone, so this also counts events past <see cref="RoomHistoryOptions.MaxAge"/> that the
    /// room has not let go of yet, which a read of its history leaves out. It is never fewer than those it can give.
    /// </summary>
    [Id(11)] public long KeptEvents { get; init; }
}

/// <summary>A member of a room, as a look shows it. Each text is at most <see cref="RoomOrder.MaxText"/> characters.</summary>
/// <param name="Player">The player id.</param>
/// <param name="Role">The member's role, or null.</param>
/// <param name="Presence">Whether the member is online.</param>
/// <param name="JoinedAt">When the member joined.</param>
/// <param name="Connections">How many connections the member has attached in this activation.</param>
[GenerateSerializer, Immutable]
internal sealed record MemberRow(
    [property: Id(0)] string Player,
    [property: Id(1)] string? Role,
    [property: Id(2)] PresenceStatus Presence,
    [property: Id(3)] DateTimeOffset JoinedAt,
    [property: Id(4)] int Connections);

/// <summary>A deadline of a room, as a look shows it.</summary>
/// <param name="Name">The deadline's name, at most <see cref="RoomOrder.MaxText"/> characters.</param>
/// <param name="DueAt">When it is due.</param>
[GenerateSerializer, Immutable]
internal sealed record DeadlineRow([property: Id(0)] string Name, [property: Id(1)] DateTimeOffset DueAt);

/// <summary>What came of a look into a room.</summary>
[GenerateSerializer]
internal enum LookOutcome
{
    /// <summary>The room answered, with its state.</summary>
    Ok,

    /// <summary>The room did not get to the look in time: something has its turn. Only the summary is shown.</summary>
    NoAnswer,

    /// <summary>The room answered, but its state could not be read or serialized; <see cref="RoomDetails.StateError"/> says why.</summary>
    StateFailed,

    /// <summary>The room answered, but its serialized state is too large to send; only its size is shown.</summary>
    StateTooLarge,

    /// <summary>The room answered, and shows no state.</summary>
    StateHidden,
}
