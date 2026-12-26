using System.Collections.Concurrent;

namespace GrainWire.Internal;

/// <summary>
/// The rooms active on a silo, in memory. Rooms write to it in their own turns; the metrics and the live view read it
/// from other threads, and nothing takes a lock or a copy of the table to read.
/// </summary>
internal sealed class RoomTable
{
    private readonly ConcurrentDictionary<GrainId, RoomSummary> _rooms = new();
    private readonly ConcurrentDictionary<string, CommandCounts> _byCommand = new(StringComparer.Ordinal);
    private long _commands;
    private long _rejections;
    private long _problems;

    /// <summary>The commands that reached the rooms of this silo, as <see cref="RoomSummary.Commands"/> counts them. Never goes down.</summary>
    public long Commands => Interlocked.Read(ref _commands);

    /// <summary>The commands of the rooms of this silo that were refused. Never goes down.</summary>
    public long Rejections => Interlocked.Read(ref _rejections);

    /// <summary>The problems of the rooms of this silo. Never goes down.</summary>
    public long Problems => Interlocked.Read(ref _problems);

    /// <summary>What the rooms of this silo did with each command that ran, by room type, in no order.</summary>
    public IEnumerable<CommandCount> ByCommand => _byCommand.SelectMany(static type => type.Value.Read());

    /// <summary>
    /// The counters of a room type's commands on this silo, which all its rooms share. The first room of the type makes them.
    /// </summary>
    /// <param name="roomType">The room type name.</param>
    /// <param name="commands">The names of the commands the room class declares a handler for.</param>
    /// <returns>The counters; they stay when the type has no rooms.</returns>
    public CommandCounts CommandsOf(string roomType, IReadOnlyCollection<string> commands) =>
        _byCommand.GetOrAdd(roomType, static (type, names) => new CommandCounts(type, names), commands);

    /// <summary>All the summaries now in the table. Each one is read whole; the set may change while it is read.</summary>
    public IEnumerable<RoomSummary> Rooms
    {
        get
        {
            // Not Values: that takes every lock of the dictionary, which rooms need to enter and leave, and copies it.
            foreach (KeyValuePair<GrainId, RoomSummary> entry in _rooms)
            {
                yield return entry.Value;
            }
        }
    }

    /// <summary>
    /// Lists a room, replacing a summary with the same id: a room that moved to a new activation is listed by its new one.
    /// </summary>
    /// <param name="summary">The summary to list.</param>
    public void Add(RoomSummary summary)
    {
        ArgumentNullException.ThrowIfNull(summary);
        _rooms[summary.Id] = summary;
        summary.Listed = true;
    }

    /// <summary>
    /// Takes a room off the list, but only this very summary: a newer one with the same id stays.
    /// </summary>
    /// <param name="summary">The summary to take off.</param>
    public void Remove(RoomSummary summary)
    {
        ArgumentNullException.ThrowIfNull(summary);
        _rooms.TryRemove(new KeyValuePair<GrainId, RoomSummary>(summary.Id, summary));
        summary.Listed = false;
    }

    /// <summary>
    /// Counts a command that reached a room, in its summary and in the silo's totals. Called in the room's turn.
    /// </summary>
    /// <param name="summary">The room's summary.</param>
    /// <param name="rejected">Whether the command was refused.</param>
    /// <param name="at">When, in UTC ticks: the room's last activity.</param>
    public void CountCommand(RoomSummary summary, bool rejected, long at)
    {
        summary.CountCommand(rejected, at);
        Interlocked.Increment(ref _commands);
        if (rejected)
        {
            Interlocked.Increment(ref _rejections);
        }
    }

    /// <summary>
    /// Counts a problem of a room, in its summary and in the silo's totals. Called in the room's turn. The problem
    /// itself goes to the silo's <see cref="ProblemLog"/>.
    /// </summary>
    /// <param name="summary">The room's summary.</param>
    /// <param name="kind">What went wrong.</param>
    /// <param name="name">The command, hook or call that failed.</param>
    /// <param name="at">When, in UTC ticks.</param>
    public void CountProblem(RoomSummary summary, ProblemKind kind, string name, long at)
    {
        summary.CountProblem(kind, name, at);
        Interlocked.Increment(ref _problems);
    }

    /// <summary>
    /// Brings a room's entry in line with the room, at the end of one of its operations: listed while the record
    /// exists, and not otherwise, with the incarnation, the time of creation and the member counts copied into the
    /// summary. The table is touched only when the room enters or leaves it.
    /// </summary>
    /// <param name="summary">The room's summary.</param>
    /// <param name="exists">Whether the room's record exists.</param>
    /// <param name="incarnation">The room's incarnation, or null while it is being created.</param>
    /// <param name="createdAt">When the room was created, in UTC ticks, or 0 while it is being created.</param>
    /// <param name="members">How many members the room has.</param>
    /// <param name="online">How many of them are online.</param>
    public void Update(RoomSummary summary, bool exists, string? incarnation, long createdAt, int members, int online)
    {
        if (exists)
        {
            summary.Incarnation = incarnation;
            summary.CreatedAt = createdAt;
            summary.Members = members;
            summary.Online = online;
            if (!summary.Listed)
            {
                Add(summary);
            }
        }
        else
        {
            summary.Creating = false;
            summary.Members = 0;
            summary.Online = 0;
            if (summary.Listed)
            {
                Remove(summary);
            }
        }
    }

    /// <summary>
    /// Looks up the summary of a room.
    /// </summary>
    /// <param name="id">The room's grain id.</param>
    /// <param name="summary">The summary, or null when the room is not in the table.</param>
    /// <returns>Whether the room is in the table.</returns>
    public bool TryGet(GrainId id, out RoomSummary? summary) => _rooms.TryGetValue(id, out summary);
}
