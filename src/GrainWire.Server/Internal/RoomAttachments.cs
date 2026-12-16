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

    // The replies to requests that the room answered as from a connection out of it, held until the room's own close
    // notice has gone out to the connection ahead of them. Null when none is held, which is nearly always.
    private Dictionary<GatewayConnection, HeldReplies>? _holds;

    // The connection the room's close notice is being sent to, from when the notice took it out of the room until
    // the notice and the replies held behind it have gone out (TakeTold). A room publishes one batch at a time, so
    // there is at most one; null nearly always. The replies and the signal for a join waiting behind the notice
    // are made only when one is needed.
    private GatewayConnection? _telling;
    private List<byte[]>? _toldReplies;
    private TaskCompletionSource? _told;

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
            return TryAddLocked(connection, joining, joinedAfter);
        }
    }

    /// <summary>
    /// Puts a connection the room has let in into the room, as <see cref="TryAdd"/> does, and ends in the same step a
    /// hold on its replies from before (<see cref="TryHoldReply"/>): the end of that hold's wait must not take out
    /// the connection the join has just put in.
    /// </summary>
    /// <param name="connection">The connection.</param>
    /// <param name="joinedAfter">See <see cref="TryAdd"/>.</param>
    /// <param name="released">
    /// The replies that were held, which speak of the time before the join: the caller sends them ahead of the join's
    /// own. Nearly always none.
    /// </param>
    /// <returns>See <see cref="TryAdd"/>.</returns>
    public bool TryAddJoined(GatewayConnection connection, BatchMark? joinedAfter, out IReadOnlyList<byte[]> released)
    {
        lock (_gate)
        {
            released = [];
            if (!TryAddLocked(connection, joining: false, joinedAfter))
            {
                return false;
            }

            if (_holds is not null && _holds.Remove(connection, out HeldReplies? held))
            {
                ForgetHoldsIfEmpty();
                released = held.Detach();
            }

            return true;
        }
    }

    /// <summary>The work of <see cref="TryAdd"/>. Call with the lock held.</summary>
    private bool TryAddLocked(GatewayConnection connection, bool joining, BatchMark? joinedAfter)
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
    /// <returns>
    /// True when the connection was taken out, and the caller sends the notice and then <see cref="TakeTold"/>'s
    /// replies; false when the notice is to be dropped.
    /// </returns>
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

            // Until the notice has gone out, every reply for the room to this connection is held behind it, and the
            // ones held already go with it. The slot is free: the notice before was told in full before this batch.
            _telling = connection;
            if (_holds is not null && _holds.Remove(connection, out HeldReplies? held))
            {
                ForgetHoldsIfEmpty();
                _toldReplies = held.DetachList();
            }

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
    /// Holds the reply to a request so that it does not reach the client ahead of the room's own close notice. A room
    /// that kicks a member or closes sends a notice with the reason and the message in a one-way batch, and its answer
    /// to a request it handles afterwards can overtake that batch. Sent at once, that answer, <c>room-not-found</c> or
    /// <c>not-member</c>, would end the room for the client without either, and the connection, taken out of the
    /// room, would never get the notice. Held, it goes out behind the notice (<see cref="TakeTold"/>), or when the
    /// wait for the notice ends (<see cref="EndHold"/>). While the notice is being sent, any reply for the room is held
    /// behind it, the gateway's own <c>not-joined</c> among them.
    /// </summary>
    /// <param name="connection">The connection that made the request.</param>
    /// <param name="reply">The reply, or null when the client wants none: a hold then only keeps the connection in the room for the notice.</param>
    /// <param name="outOfRoom">True when the room answered that the connection is out of it; false for another reply, which is held only behind a notice being sent.</param>
    /// <param name="started">
    /// The hold this call started, for the caller to end with <see cref="EndHold"/> when the wait for the notice is
    /// over; null when none started.
    /// </param>
    /// <returns>
    /// True when the reply is held. False when the caller sends it now: no notice is being sent to the connection, and
    /// either the reply does not say the connection is out, or the connection is not in the room any more (it is
    /// then also taken out of its own list, in case a newer connection with its client id holds its place here).
    /// False too at <see cref="MaxHeldReplies"/> replies, as before replies were held.
    /// </returns>
    public bool TryHoldReply(GatewayConnection connection, byte[]? reply, bool outOfRoom, out HeldReplies? started)
    {
        started = null;
        lock (_gate)
        {
            if (ReferenceEquals(_telling, connection))
            {
                if (reply is null)
                {
                    return true;
                }

                _toldReplies ??= [];
                if (_toldReplies.Count >= MaxHeldReplies)
                {
                    return false;
                }

                _toldReplies.Add(reply);
                return true;
            }

            if (!outOfRoom)
            {
                return false;
            }

            if (!Connections.TryGetValue(connection.ClientId, out GatewayConnection? listed) || !ReferenceEquals(listed, connection))
            {
                Remove(connection);
                return false;
            }

            if (_holds is not null && _holds.TryGetValue(connection, out HeldReplies? held))
            {
                return reply is null || held.TryAdd(reply);
            }

            started = new HeldReplies();
            if (reply is not null)
            {
                started.TryAdd(reply);
            }

            (_holds ??= [])[connection] = started;
            return true;
        }
    }

    /// <summary>
    /// The room's close notice, for which <see cref="TryTakeForNotice"/> took the connection out, has gone out: takes
    /// the replies held behind it for the caller to send. A reply can come while the caller sends them, so the caller
    /// asks again until <paramref name="told"/> is true: the notice is then over, and a join waiting behind it
    /// (<see cref="WhenTold"/>) goes on.
    /// </summary>
    /// <param name="connection">The connection the notice was for.</param>
    /// <param name="told">True when no reply was held, and the notice is over.</param>
    /// <returns>The replies to send now, behind the notice; nearly always none.</returns>
    public IReadOnlyList<byte[]> TakeTold(GatewayConnection connection, out bool told)
    {
        lock (_gate)
        {
            if (!ReferenceEquals(_telling, connection))
            {
                told = true;
                return [];
            }

            if (_toldReplies is { Count: > 0 } replies)
            {
                _toldReplies = null;
                told = false;
                return replies;
            }

            _telling = null;
            _toldReplies = null;
            _told?.TrySetResult();
            _told = null;
            told = true;
            return [];
        }
    }

    /// <summary>
    /// Completes when the room's close notice that is being sent to the connection, and the replies held behind it,
    /// have gone out: a join the room has accepted meanwhile sends its snapshot and reply behind them, so that the
    /// old notice does not close the room the client has just joined again.
    /// </summary>
    /// <returns>Null when no notice is being sent to the connection, which is nearly always.</returns>
    public Task? WhenTold(GatewayConnection connection)
    {
        lock (_gate)
        {
            return ReferenceEquals(_telling, connection) ? (_told ??= new(TaskCreationOptions.RunContinuationsAsynchronously)).Task : null;
        }
    }

    /// <summary>
    /// The wait for the room's close notice is over and the notice has not come: takes the connection out of the
    /// room, as the reply says it is, and ends the hold. Nothing changes when the hold has ended already: the notice
    /// came and took the replies with it, or the room let the connection in again.
    /// </summary>
    /// <param name="connection">The connection.</param>
    /// <param name="hold">The hold that <see cref="TryHoldReply"/> started.</param>
    /// <returns>The replies that were held, for the caller to send now; none when the hold had ended already.</returns>
    public IReadOnlyList<byte[]> EndHold(GatewayConnection connection, HeldReplies hold)
    {
        lock (_gate)
        {
            if (_holds is null || !_holds.TryGetValue(connection, out HeldReplies? held) || !ReferenceEquals(held, hold))
            {
                return [];
            }

            _holds.Remove(connection);
            ForgetHoldsIfEmpty();
            Remove(connection);
            return held.Detach();
        }
    }

    /// <summary>Drops the table of holds once it is empty. Call with the lock held.</summary>
    private void ForgetHoldsIfEmpty()
    {
        if (_holds is { Count: 0 })
        {
            _holds = null;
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

            // A table whose notice is still being sent stays where a reply for the room can find it and wait behind it.
            if (!Connections.IsEmpty || _telling is not null)
            {
                return false;
            }

            _retired = true;
            return true;
        }
    }

    /// <summary>
    /// The replies of one connection that <see cref="TryHoldReply"/> holds until the room's notice or the end of the
    /// wait for it. Its identity tells one hold from the next, so the wait keeps it after the replies have gone; the
    /// replies themselves are let go as soon as they are taken.
    /// </summary>
    internal sealed class HeldReplies
    {
        private List<byte[]>? _replies;

        /// <summary>Adds a reply, in the order the requests were answered.</summary>
        /// <returns>False at <see cref="MaxHeldReplies"/>: the reply is not held.</returns>
        public bool TryAdd(byte[] reply)
        {
            _replies ??= [];
            if (_replies.Count >= MaxHeldReplies)
            {
                return false;
            }

            _replies.Add(reply);
            return true;
        }

        /// <summary>Takes the replies out; the hold keeps none afterwards.</summary>
        public IReadOnlyList<byte[]> Detach() => DetachList() ?? (IReadOnlyList<byte[]>)[];

        /// <summary>Takes the list of replies out, or null when none was held; the hold keeps none afterwards.</summary>
        public List<byte[]>? DetachList()
        {
            List<byte[]>? replies = _replies;
            _replies = null;
            return replies;
        }
    }
}
