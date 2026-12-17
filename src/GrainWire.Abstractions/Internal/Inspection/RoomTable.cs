using System.Collections.Concurrent;

namespace GrainWire.Internal;

/// <summary>
/// The rooms active on a silo, in memory. Rooms write to it in their own turns; the metrics and the live view read it
/// from other threads, and nothing takes a lock or a copy of the table to read.
/// </summary>
internal sealed class RoomTable
{
    private readonly ConcurrentDictionary<GrainId, RoomSummary> _rooms = new();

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
    /// Brings a room's entry in line with the room, at the end of one of its operations: listed while the record
    /// exists, and not otherwise, with the member counts copied into the summary. The table is touched only when
    /// the room enters or leaves it.
    /// </summary>
    /// <param name="summary">The room's summary.</param>
    /// <param name="exists">Whether the room's record exists.</param>
    /// <param name="members">How many members the room has.</param>
    /// <param name="online">How many of them are online.</param>
    public void Update(RoomSummary summary, bool exists, int members, int online)
    {
        if (exists)
        {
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
