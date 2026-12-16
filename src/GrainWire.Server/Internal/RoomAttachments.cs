using System.Collections.Concurrent;
using GrainWire.Protocol;

namespace GrainWire.Server.Internal;

/// <summary>
/// The connections this gateway holds in one room, by client id. Delivery reads it without a lock; a connection's
/// own list of rooms points at these objects, so a room's key exists once however many connections are in it.
/// <para>
/// A connection's membership is in two places: this table, and the connection's list. <see cref="TryAdd"/> and
/// <see cref="Remove"/> change both in one step under this table's lock, so the two never disagree: a join and a
/// drop of the same connection at the same moment end with the connection in both or in neither. The table's lock
/// is always taken before the connection's, never the other way round.
/// </para>
/// </summary>
/// <param name="key">The room's address as <c>type/id</c>.</param>
/// <param name="address">The room's address.</param>
internal sealed class RoomAttachments(string key, RoomAddress address)
{
    private readonly Lock _gate = new();
    private bool _retired;

    // The connections that a lease renewal found out of the room and that the room's own close notice has not
    // reached. Null when the gateway is not waiting for one, which is nearly always.
    private HashSet<GatewayConnection>? _awaitingNotice;

    // For connections the room let in again while a close notice from before may still be on its way: the last
    // batch the room had sent when it answered. Dropped once that batch has been published, so nearly always null.
    // Written under the lock; delivery reads it without one to skip the lock when it is null.
    private volatile Dictionary<GatewayConnection, BatchMark>? _joinedAfter;

    public string Key { get; } = key;

    public RoomAddress Address { get; } = address;

    /// <summary>
    /// The connections, by client id; change it only through <see cref="TryAdd"/> and <see cref="Remove"/>. One lock
    /// and a small table to start with: most rooms hold a few connections of one gateway, and the default is sized
    /// for many writers. Reads take no lock at any size.
    /// </summary>
    public ConcurrentDictionary<string, GatewayConnection> Connections { get; } = new(concurrencyLevel: 1, capacity: 2, StringComparer.Ordinal);

    /// <summary>
    /// Puts a connection in the room: in this table, in place of an older connection with the same client id, and
    /// in the connection's own list.
    /// <para>
    /// A connection is not put in the room when a newer one with its client id is already there. That is a join
    /// the older connection had under way when it was replaced, finishing after the replacement's own join. Were it
    /// to take the entry, the older connection's clean-up would then remove it, and the replacement would be in
    /// its own list and not in the table: joined, as far as it knows, with no events and no lease. The room
    /// decides the same way, by generation.
    /// </para>
    /// </summary>
    /// <param name="connection">The connection.</param>
    /// <param name="joining">
    /// True when the room has not answered the connection's join yet. The connection is put in the room all the
    /// same, so that nothing the room sends it from its join on finds it missing; what the room sends is held
    /// (<see cref="GatewayConnection.ReserveHeld"/>) until the join has ended. The caller ends the join, and takes the
    /// connection out again if the room refuses it.
    /// </param>
    /// <param name="joinedAfter">
    /// When the room has answered the connection's join: the last batch the room had sent this gateway then. A close
    /// notice for the connection in that batch or an earlier one is about a membership the join has replaced, and
    /// <see cref="TryTakeForNotice"/> leaves the connection in the room.
    /// </param>
    /// <returns>
    /// False when the table was retired, and nothing changed; the caller gets the room's new table from the
    /// directory and adds there. True when the table is in use, also when a newer connection kept its place and
    /// nothing changed.
    /// </returns>
    public bool TryAdd(GatewayConnection connection, bool joining = false, BatchMark? joinedAfter = null)
    {
        lock (_gate)
        {
            if (_retired)
            {
                return false;
            }

            if (Connections.TryGetValue(connection.ClientId, out GatewayConnection? listed) && listed.Generation > connection.Generation)
            {
                return true;
            }

            if (joining)
            {
                // Before the connection is in the table: delivery, which reads the table without a lock, then
                // never finds the connection without finding its join.
                connection.BeginJoin(this);
            }

            // A connection that joins, or joins again, is not one the room's earlier answer was about.
            _awaitingNotice?.Remove(connection);
            if (joinedAfter is { } mark)
            {
                Dictionary<GatewayConnection, BatchMark> marks = _joinedAfter ?? [];
                marks[connection] = mark;
                _joinedAfter = marks;
            }
            else if (!joining)
            {
                ForgetMark(connection);
            }

            Connections[connection.ClientId] = connection;
            connection.AddRoom(this);
            return true;
        }
    }

    /// <summary>
    /// Takes a connection out of the room: out of its own list, and out of this table unless a newer connection
    /// with its client id has taken its place there.
    /// </summary>
    public void Remove(GatewayConnection connection)
    {
        lock (_gate)
        {
            _awaitingNotice?.Remove(connection);
            ForgetMark(connection);
            connection.RemoveRoom(this);
            Connections.TryRemove(new KeyValuePair<string, GatewayConnection>(connection.ClientId, connection));
        }
    }

    /// <summary>
    /// Takes a connection out of the room for a close notice the room sent it, if the notice is still for it: the
    /// connection is in the table, and the notice was not sent before the room let it in again. Taking it out and
    /// deciding are one step under the lock that <see cref="TakeUntold"/> takes too, so the room's notice and the
    /// lease renewal's never both close the room for one connection.
    /// </summary>
    /// <param name="connection">The connection the notice names.</param>
    /// <param name="batch">The batch that carries the notice.</param>
    /// <returns>True when the connection was taken out, and the caller sends the notice; false when it is to be dropped.</returns>
    public bool TryTakeForNotice(GatewayConnection connection, DeliveryBatch batch)
    {
        lock (_gate)
        {
            if (!Connections.TryGetValue(connection.ClientId, out GatewayConnection? listed) || !ReferenceEquals(listed, connection))
            {
                return false;
            }

            if (_joinedAfter is { } marks && marks.TryGetValue(connection, out BatchMark mark) && !mark.IsBefore(batch))
            {
                return false;
            }

            Remove(connection);
            return true;
        }
    }

    /// <summary>
    /// Forgets the marks of joins whose last batch has now been published: no notice that was sent before those joins
    /// can come after it. Delivery calls it after every batch, and it takes no lock while there is no mark.
    /// </summary>
    public void Published(DeliveryBatch batch)
    {
        if (_joinedAfter is null)
        {
            return;
        }

        lock (_gate)
        {
            if (_joinedAfter is not { } marks)
            {
                return;
            }

            foreach (KeyValuePair<GatewayConnection, BatchMark> entry in marks)
            {
                if (entry.Value.IsPassedBy(batch))
                {
                    marks.Remove(entry.Key);
                }
            }

            if (marks.Count == 0)
            {
                _joinedAfter = null;
            }
        }
    }

    /// <summary>The mark of a connection, if any, for tests.</summary>
    internal bool HasMark(GatewayConnection connection) => _joinedAfter?.ContainsKey(connection) == true;

    /// <summary>Forgets a connection's mark. Call with the lock held.</summary>
    private void ForgetMark(GatewayConnection connection)
    {
        if (_joinedAfter is { } marks && marks.Remove(connection) && marks.Count == 0)
        {
            _joinedAfter = null;
        }
    }

    /// <summary>
    /// Notes the connections that a lease renewal found out of the room, so that the room's own close notice, which
    /// the renewal's answer can overtake, has time to arrive. A connection that is told, leaves, ends or joins again
    /// meanwhile is no longer waited for, and neither is one that a later renewal does not name.
    /// </summary>
    /// <param name="gone">
    /// Every connection the renewal found out of the room. One that is not in this table, or whose join is with the
    /// room now, is left out.
    /// </param>
    /// <returns>
    /// True when a wait starts: the caller ends it with <see cref="TakeUntold"/>. False when there is nobody to wait
    /// for, or when a wait is under way already; a connection that is new in <paramref name="gone"/> is then left to
    /// the next renewal, so that each one gets a whole wait.
    /// </returns>
    public bool AwaitNotices(IReadOnlyCollection<GatewayConnection> gone)
    {
        lock (_gate)
        {
            if (_awaitingNotice is not null)
            {
                _awaitingNotice.IntersectWith(gone);
                return false;
            }

            foreach (GatewayConnection connection in gone)
            {
                if (Connections.TryGetValue(connection.ClientId, out GatewayConnection? listed)
                    && ReferenceEquals(listed, connection)
                    && !connection.IsJoining(this))
                {
                    (_awaitingNotice ??= []).Add(connection);
                }
            }

            return _awaitingNotice is not null;
        }
    }

    /// <summary>Ends the wait <see cref="AwaitNotices"/> started, and takes the connections no notice has reached out of the room.</summary>
    /// <returns>Those connections, for the caller to tell; often none.</returns>
    public IReadOnlyCollection<GatewayConnection> TakeUntold()
    {
        lock (_gate)
        {
            HashSet<GatewayConnection>? untold = _awaitingNotice;
            _awaitingNotice = null;
            if (untold is null)
            {
                return [];
            }

            foreach (GatewayConnection connection in untold)
            {
                Remove(connection);
            }

            return untold;
        }
    }

    /// <summary>
    /// Retires the table if it is empty, so that it can leave the directory: nothing is added to it afterwards.
    /// Checking and retiring are one step, so a connection that joins at that moment is not left in a table nobody reads.
    /// </summary>
    /// <returns>True when the table is retired, now or earlier.</returns>
    public bool TryRetire()
    {
        lock (_gate)
        {
            if (_retired)
            {
                return true;
            }

            if (!Connections.IsEmpty)
            {
                return false;
            }

            _retired = true;
            return true;
        }
    }
}
