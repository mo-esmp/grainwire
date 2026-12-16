using System.Collections.Concurrent;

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

    // The replies to requests that the room answered as from a connection out of it, held until the room's own close
    // notice has gone out to the connection ahead of them. Null when none is held, which is nearly always.
    private Dictionary<GatewayConnection, HeldReplies>? _heldReplies;

    /// <summary>How many replies one connection may have held in the room. A reply past it goes out at once.</summary>
    public const int MaxHeldReplies = 32;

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
    /// <returns>
    /// False when the table was retired, and nothing changed; the caller gets the room's new table from the
    /// directory and adds there. True when the table is in use, also when a newer connection kept its place and
    /// nothing changed.
    /// </returns>
    public bool TryAdd(GatewayConnection connection, bool joining = false)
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
            connection.RemoveRoom(this);
            Connections.TryRemove(new KeyValuePair<string, GatewayConnection>(connection.ClientId, connection));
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
    /// Holds the reply to a request of a connection that the room answered as out of it, with <c>room-not-found</c> or
    /// <c>not-member</c>. A room that kicks a member or closes sends a notice with the reason and the message in a
    /// one-way batch, and its answer to a request it handles afterwards can overtake that batch. Sent at once, the
    /// reply would end the room for the client without either, and the connection, taken out of the room, would
    /// never get the notice. Held, it goes out behind the notice (<see cref="RemoveTold"/>), or when the wait for the
    /// notice ends (<see cref="EndHold"/>).
    /// </summary>
    /// <param name="connection">The connection that made the request.</param>
    /// <param name="reply">The reply, or null when the client wants none: the hold then only keeps the connection in the room for the notice.</param>
    /// <param name="started">
    /// The hold this call started, for the caller to end with <see cref="EndHold"/> when the wait for the notice is
    /// over; null when the connection had replies held already, whose wait ends them all.
    /// </param>
    /// <returns>
    /// False when the connection is not in the room: it has been told, or has left, and the caller sends the reply
    /// now. The room is also taken out of the connection's own list, in case a newer connection with its client id
    /// holds its place here. False too when the connection has <see cref="MaxHeldReplies"/> replies held: the caller
    /// sends this one at once, as it did before replies were held. True when the reply is held.
    /// </returns>
    public bool TryHoldReply(GatewayConnection connection, byte[]? reply, out HeldReplies? started)
    {
        started = null;
        lock (_gate)
        {
            if (!Connections.TryGetValue(connection.ClientId, out GatewayConnection? listed) || !ReferenceEquals(listed, connection))
            {
                Remove(connection);
                return false;
            }

            if (_heldReplies is not null && _heldReplies.TryGetValue(connection, out HeldReplies? held))
            {
                if (reply is null)
                {
                    return true;
                }

                if (held.Replies.Count >= MaxHeldReplies)
                {
                    return false;
                }

                held.Replies.Add(reply);
                return true;
            }

            started = new HeldReplies();
            if (reply is not null)
            {
                started.Replies.Add(reply);
            }

            (_heldReplies ??= [])[connection] = started;
            return true;
        }
    }

    /// <summary>
    /// The room's close notice has gone out to the connection: takes the connection out of the room, and ends the
    /// hold on its replies, which the caller sends now, behind the notice.
    /// </summary>
    /// <returns>The replies that were held; often none.</returns>
    public IReadOnlyList<byte[]> RemoveTold(GatewayConnection connection)
    {
        lock (_gate)
        {
            Remove(connection);
            return TakeHeld(connection, null);
        }
    }

    /// <summary>
    /// The wait for the room's close notice is over and the notice has not come: takes the connection out of the
    /// room, as the reply says it is, and ends the hold. Nothing changes when the hold has ended already: the notice
    /// came, or the room let the connection in again.
    /// </summary>
    /// <param name="connection">The connection.</param>
    /// <param name="hold">The hold that <see cref="TryHoldReply"/> started.</param>
    /// <returns>The replies that were held, for the caller to send now; none when the hold had ended already.</returns>
    public IReadOnlyList<byte[]> EndHold(GatewayConnection connection, HeldReplies hold)
    {
        lock (_gate)
        {
            if (_heldReplies is null || !_heldReplies.TryGetValue(connection, out HeldReplies? held) || !ReferenceEquals(held, hold))
            {
                return [];
            }

            Remove(connection);
            return TakeHeld(connection, hold);
        }
    }

    /// <summary>
    /// The room let the connection in again while its replies were held: ends the hold and keeps the connection in
    /// the room. The replies, which speak of the time before, are the caller's to send ahead of the join's own.
    /// </summary>
    /// <returns>The replies that were held; nearly always none.</returns>
    public IReadOnlyList<byte[]> ReleaseHeld(GatewayConnection connection)
    {
        lock (_gate)
        {
            return TakeHeld(connection, null);
        }
    }

    /// <summary>Takes the connection's hold out, if it is <paramref name="hold"/> or, with null, any hold. Called under the lock.</summary>
    private List<byte[]> TakeHeld(GatewayConnection connection, HeldReplies? hold)
    {
        if (_heldReplies is null || !_heldReplies.TryGetValue(connection, out HeldReplies? held) || (hold is not null && !ReferenceEquals(held, hold)))
        {
            return [];
        }

        _heldReplies.Remove(connection);
        if (_heldReplies.Count == 0)
        {
            _heldReplies = null;
        }

        return held.Replies;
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

    /// <summary>The replies of one connection that <see cref="TryHoldReply"/> holds; its identity tells one hold from the next.</summary>
    internal sealed class HeldReplies
    {
        /// <summary>The replies, in the order the requests were answered.</summary>
        public List<byte[]> Replies { get; } = [];
    }
}
