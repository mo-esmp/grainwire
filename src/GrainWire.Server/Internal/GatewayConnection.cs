using System.Diagnostics.CodeAnalysis;
using GrainWire.Internal;
using GrainWire.Protocol;
using MqttWire;
using MqttWire.Server;

namespace GrainWire.Server.Internal;

/// <summary>
/// One live MQTT connection (one browser tab) held by this gateway: the object MqttWire carries in the connection's
/// state slot. A connection that is idle holds no queue, no worker and no timer. Its rooms are a list made on the first
/// join, its rate limit is two numbers, the requests that wait for it are linked to each other, and the time its token
/// expires is one number, which the gateway's one timer for all connections reads (<see cref="ConnectionExpiries"/>).
/// </summary>
/// <param name="clientId">The MQTT client id.</param>
/// <param name="player">Who the authenticator says the client is.</param>
/// <param name="claims">The claims the authenticator returned.</param>
/// <param name="requests">The pump that handles this connection's requests when the thread pool runs it.</param>
/// <param name="commandBurst">The commands the connection may send before the rate limit applies.</param>
/// <param name="closesAt">See <see cref="ClosesAt"/>.</param>
/// <param name="format">See <see cref="Format"/>.</param>
internal sealed class GatewayConnection(
    string clientId,
    PlayerId player,
    IReadOnlyDictionary<string, string> claims,
    RequestPump requests,
    int commandBurst,
    long closesAt = 0,
    WireFormat format = WireFormat.Json) : IThreadPoolWorkItem
{
    private const int NotSubscribed = -1;
    private const string InboxPrefix = "clients/";
    private const string InboxSuffix = "/inbox";

    private static long s_lastGeneration;

    // Guards the rooms and the waiting requests. Held for a few field updates, never across a call.
    private readonly Lock _gate = new();
    private List<RoomAttachments>? _rooms;
    private InboundRequest? _firstWaiting;
    private InboundRequest? _lastWaiting;
    private int _waiting;
    private bool _draining;
    private volatile bool _closed;
    private volatile bool _closingForExpiry;

    // The join that is with its room now, if any. A connection's requests are handled one at a time, so there is
    // at most one. Written under the gate; delivery reads it without, for every event it sends.
    private volatile JoinHold? _join;

    // The rate limit. Only the connection's read path takes from it, one call at a time, so it needs no lock.
    private double _tokens = commandBurst;
    private long _lastRefill = Environment.TickCount64;

    // The inbox. The topic is written once, before the QoS that makes it visible to the threads that deliver.
    private MqttTopic _inbox;
    private bool _inboxMade;
    private volatile int _inboxQoS = NotSubscribed;

    public string ClientId { get; } = clientId;

    public long Generation { get; } = NextGeneration();

    public PlayerId Player { get; } = player;

    public IReadOnlyDictionary<string, string> Claims { get; } = claims;

    public ConnectionId Id => new(ClientId, Generation);

    /// <summary>
    /// The format of every message to and from the client, granted when it connected and fixed from then on. One byte
    /// beside the flags of the connection, so an idle connection is no larger for it.
    /// </summary>
    public WireFormat Format { get; } = format;

    /// <summary>
    /// When the gateway closes the connection because its token has expired, in UTC ticks of the gateway's clock,
    /// the spread already added; 0 when the token does not expire.
    /// </summary>
    public long ClosesAt { get; } = closesAt;

    /// <summary>
    /// True once the gateway's expiry timer closes the connection: set just before it calls MqttWire's
    /// <c>Close</c>, never cleared. The gateway counts the connection as expired only when this is set and MqttWire
    /// says the host ended it, since that <c>Close</c> changes nothing on a connection that is already ending.
    /// </summary>
    public bool ClosingForExpiry
    {
        get => _closingForExpiry;
        set => _closingForExpiry = value;
    }

    /// <summary>MqttWire's side of the connection. Set when the connection is admitted, before anything can be sent to it.</summary>
    public MqttWireConnection? Transport { get; set; }

    /// <summary>
    /// True while this connection holds one of its player's connection slots. Read and written under the gateway's
    /// slot lock only: a takeover by the same player moves the slot from the old connection to the new one.
    /// </summary>
    public bool HoldsSlot { get; set; }

    /// <summary>True once the connection has ended. No request is accepted after that.</summary>
    public bool IsClosed => _closed;

    /// <summary>
    /// How many rooms this connection has joined through this gateway, not counting its user channel, which
    /// <see cref="GrainWireGatewayOptions.MaxRoomsPerConnection"/> does not limit.
    /// </summary>
    public int RoomCount
    {
        get
        {
            lock (_gate)
            {
                if (_rooms is null)
                {
                    return 0;
                }

                int count = _rooms.Count;
                foreach (RoomAttachments room in _rooms)
                {
                    if (room.Address.Type is UserChannel.RoomType)
                    {
                        count--;
                    }
                }

                return count;
            }
        }
    }

    // ---------------------------------------------------------------- rooms

    public bool IsIn(string roomKey) => TryGetRoom(roomKey, out _);

    public bool TryGetRoom(string roomKey, [NotNullWhen(true)] out RoomAttachments? room)
    {
        lock (_gate)
        {
            if (_rooms is not null)
            {
                foreach (RoomAttachments candidate in _rooms)
                {
                    if (candidate.Key == roomKey)
                    {
                        room = candidate;
                        return true;
                    }
                }
            }
        }

        room = null;
        return false;
    }

    /// <summary>
    /// Lists a room. Only <see cref="RoomAttachments.TryAdd"/> calls it, inside the room table's lock, so that the
    /// list and the table change together.
    /// </summary>
    internal void AddRoom(RoomAttachments room)
    {
        lock (_gate)
        {
            // Most connections are in one room.
            _rooms ??= new List<RoomAttachments>(1);
            for (int i = 0; i < _rooms.Count; i++)
            {
                if (_rooms[i].Key == room.Key)
                {
                    _rooms[i] = room;
                    return;
                }
            }

            _rooms.Add(room);
        }
    }

    /// <summary>Unlists a room. Only <see cref="RoomAttachments.Remove"/> calls it, inside the room table's lock.</summary>
    internal void RemoveRoom(RoomAttachments room)
    {
        lock (_gate)
        {
            if (_rooms is not null && _rooms.Remove(room) && _rooms.Count == 0)
            {
                _rooms = null;
            }
        }
    }

    /// <summary>The rooms the connection is in now, as a copy.</summary>
    public RoomAttachments[] Rooms()
    {
        lock (_gate)
        {
            return _rooms is null ? [] : [.. _rooms];
        }
    }

    // ---------------------------------------------------------------- a join that is with its room

    /// <summary>
    /// True from <see cref="BeginJoin"/> until the join has ended: the room is being asked, or its answer is on the
    /// way to the client. Until then the room's events for this connection are held (<see cref="ReserveHeld"/>), and
    /// the connection is not yet one the room's lease is renewed for. Read without a lock.
    /// </summary>
    public bool IsJoining(RoomAttachments room) => ReferenceEquals(_join?.Room, room);

    /// <summary>
    /// Starts a join: from here on what the room sends is held. Only <see cref="RoomAttachments.TryAdd"/> calls it,
    /// inside the room table's lock and before the connection is in the table, so that delivery never finds the
    /// connection there without finding the join.
    /// </summary>
    internal void BeginJoin(RoomAttachments room)
    {
        lock (_gate)
        {
            _join = new JoinHold(room);
        }
    }

    /// <summary>
    /// Decides what becomes of a message of <paramref name="room"/> for this connection, from its length alone:
    /// the caller makes the message only when it will be held or sent. A message a join takes is sent once the
    /// join's snapshot has gone out.
    /// <para>
    /// One join takes at most <paramref name="maxMessages"/> messages and <paramref name="maxBytes"/> bytes in
    /// all, counted from its start to its end: what has been taken out to be sent stays counted, since the sender
    /// still holds it. The message that does not fit is dropped, and so is every later one until the join has
    /// ended: what the client gets is what came first, without a hole in it, and the sequence numbers show it what
    /// is missing, as for a batch lost on the way.
    /// </para>
    /// </summary>
    /// <param name="room">The room the message is from.</param>
    /// <param name="length">The length the message will have, in bytes.</param>
    /// <param name="maxMessages">How many messages one join may hold.</param>
    /// <param name="maxBytes">How many bytes of messages one join may hold.</param>
    /// <returns>
    /// <see cref="HoldDecision.Send"/> when no join of <paramref name="room"/> is under way: the caller sends the
    /// message itself, and everything held before it has been sent by then. <see cref="HoldDecision.Hold"/> when
    /// the join has kept room for the message: the caller makes it and hands it to <see cref="TryAddHeld"/>.
    /// <see cref="HoldDecision.Drop"/> when the join is at its bound: the message is not to be made or sent.
    /// </returns>
    public HoldDecision ReserveHeld(RoomAttachments room, int length, int maxMessages, int maxBytes)
    {
        lock (_gate)
        {
            JoinHold? join = _join;
            if (join is null || !ReferenceEquals(join.Room, room))
            {
                return HoldDecision.Send;
            }

            if (join.Full)
            {
                return HoldDecision.Drop;
            }

            if (join.Count >= maxMessages || length > maxBytes - join.Bytes)
            {
                join.Full = true;
                return HoldDecision.Drop;
            }

            join.Count++;
            join.Bytes += length;
            join.Reserved = true;
            return HoldDecision.Hold;
        }
    }

    /// <summary>
    /// Holds the message <see cref="ReserveHeld"/> kept room for. A room's messages are delivered one at a time, so
    /// one message at most is between the two calls.
    /// </summary>
    /// <param name="room">The room the message is from.</param>
    /// <param name="message">The message, as it would be sent.</param>
    /// <returns>
    /// True when the join took the message: held, or dropped because the join reached its bound in between. False
    /// when the join ended in between: the caller sends the message itself, and everything held has been sent by then.
    /// </returns>
    public bool TryAddHeld(RoomAttachments room, byte[] message)
    {
        lock (_gate)
        {
            // A join of the same room that began since has kept no room: the message is not one of its own.
            JoinHold? join = _join;
            if (join is null || !ReferenceEquals(join.Room, room) || !join.Reserved)
            {
                return false;
            }

            join.Reserved = false;
            if (!join.Full)
            {
                (join.Messages ??= []).Add(message);
            }

            return true;
        }
    }

    /// <summary>
    /// Takes the messages held for the join, oldest first, for the caller to send. Finding none and ending the join
    /// are one step under the lock, so a message that arrives at that moment is either held and returned by the next
    /// call, or sent by delivery after everything that was held: never before it, and never lost between the two.
    /// <para>
    /// The caller sends what it takes at once, behind the join's snapshot and reply, and all of that may still be
    /// waiting for the client then. So only what fits in the room the caller has left is returned. The first message
    /// that does not fit is dropped with every later one, held already or still to come before the join ends, as
    /// at the bound of <see cref="ReserveHeld"/>; the join then ends at the next call.
    /// </para>
    /// </summary>
    /// <param name="messagesLeft">How many messages the caller may still send for this join; lowered by those returned.</param>
    /// <param name="bytesLeft">
    /// How many bytes the caller may still send for this join, a message counting with its payload and the inbox
    /// topic, as the server counts what waits; lowered by those returned.
    /// </param>
    /// <returns>
    /// The held messages to send, which can be none of those held, or <see langword="null"/> when none is held and
    /// the join, if there was one, has ended.
    /// </returns>
    public List<byte[]>? TakeHeld(ref int messagesLeft, ref long bytesLeft)
    {
        // Every request ends by asking, and nearly none is a join. Only the connection's own requests start a join,
        // one at a time, so none can start between this read and the return.
        if (_join is null)
        {
            return null;
        }

        lock (_gate)
        {
            JoinHold? join = _join;
            if (join is null)
            {
                return null;
            }

            List<byte[]>? held = join.Messages;
            if (held is null)
            {
                _join = null;
                return null;
            }

            // What is taken stays counted against the join's bound: the caller holds it until it is sent.
            join.Messages = null;
            int fit = 0;
            while (fit < held.Count && messagesLeft > 0 && (long)InboxTopicLength + held[fit].Length <= bytesLeft)
            {
                messagesLeft--;
                bytesLeft -= (long)InboxTopicLength + held[fit].Length;
                fit++;
            }

            if (fit < held.Count)
            {
                held.RemoveRange(fit, held.Count - fit);
                join.Full = true;
            }

            return held;
        }
    }

    /// <summary>Ends a join the room did not accept: what was held is dropped.</summary>
    public void EndJoin()
    {
        lock (_gate)
        {
            _join = null;
        }
    }

    // ---------------------------------------------------------------- requests

    /// <summary>
    /// True when a request that arrived now would be refused as one too many. The read path asks before it copies
    /// a request's payload. Only the read path adds requests, so room that is found here is still there when
    /// <see cref="TryAccept"/> is called for the same request; <see cref="TryAccept"/> decides all the same.
    /// False for a connection that has ended: <see cref="TryAccept"/> says that it is closed.
    /// </summary>
    /// <param name="maxWaiting">How many requests may wait behind the one being handled.</param>
    internal bool IsFull(int maxWaiting)
    {
        lock (_gate)
        {
            return !_closed && _draining && _waiting >= maxWaiting;
        }
    }

    /// <summary>
    /// Takes a request the connection published. <see cref="RequestAdmission.Started"/> means nothing was running
    /// for the connection and the caller must start the drain; no other caller gets that answer until the drain has
    /// found the list empty.
    /// </summary>
    /// <param name="request">The request.</param>
    /// <param name="maxWaiting">How many requests may wait behind the one being handled.</param>
    /// <returns>What became of the request. A request that is not accepted is not kept.</returns>
    internal RequestAdmission TryAccept(InboundRequest request, int maxWaiting)
    {
        lock (_gate)
        {
            if (_closed)
            {
                return RequestAdmission.Closed;
            }

            if (_draining && _waiting >= maxWaiting)
            {
                return RequestAdmission.Full;
            }

            if (_lastWaiting is null)
            {
                _firstWaiting = request;
            }
            else
            {
                _lastWaiting.Next = request;
            }

            _lastWaiting = request;
            _waiting++;
            if (_draining)
            {
                return RequestAdmission.Queued;
            }

            _draining = true;
            return RequestAdmission.Started;
        }
    }

    /// <summary>
    /// Takes the request that has waited longest; only the drain calls it. Finding none and ceasing to be the drain
    /// are one step under the lock, so a request that arrives at that moment is either found by this drain or
    /// starts the next one, never neither and never both.
    /// </summary>
    /// <param name="cleanUp">
    /// When the result is <see langword="null"/>: true if the connection ended while this drain ran, so the drain
    /// must now do the clean-up; nothing else will.
    /// </param>
    /// <returns>The next request, or <see langword="null"/> when none waits and the drain has ended.</returns>
    internal InboundRequest? TakeNext(out bool cleanUp)
    {
        lock (_gate)
        {
            InboundRequest? request = _firstWaiting;
            if (request is null)
            {
                // A connection that has ended keeps the mark: the clean-up is this drain's, and nobody else may claim it.
                cleanUp = _closed;
                _draining = _closed;
                return null;
            }

            _firstWaiting = request.Next;
            if (_firstWaiting is null)
            {
                _lastWaiting = null;
            }

            request.Next = null;
            _waiting--;
            cleanUp = false;
            return request;
        }
    }

    /// <summary>Marks the connection as ended: from here on no request is accepted. Every request accepted before still runs.</summary>
    /// <returns>
    /// True when no drain is running, so the caller must do the clean-up now. False when a drain is running, which
    /// then does the clean-up after its last request, or when the connection was already closed.
    /// </returns>
    internal bool Close()
    {
        lock (_gate)
        {
            if (_closed)
            {
                return false;
            }

            _closed = true;
            if (_draining)
            {
                return false;
            }

            _draining = true;
            return true;
        }
    }

    /// <summary>Runs on a thread-pool thread: handles the connection's waiting requests, one at a time.</summary>
    void IThreadPoolWorkItem.Execute() => requests.Drain(this);

    // ---------------------------------------------------------------- rate limit

    /// <summary>Takes one command from the connection's allowance: a burst, then a steady rate. Call it from the connection's read path only.</summary>
    public bool TryTakeToken(double perSecond, int burst)
    {
        long now = Environment.TickCount64;
        _tokens = Math.Min(burst, _tokens + ((now - _lastRefill) / 1000.0 * perSecond));
        _lastRefill = now;
        if (_tokens < 1)
        {
            return false;
        }

        _tokens -= 1;
        return true;
    }

    // ---------------------------------------------------------------- inbox

    /// <summary>
    /// The length of the inbox topic in UTF-8 bytes, which MqttWire counts with a message's payload against the
    /// limit on what may be sent. A client id is ASCII (the gateway refuses any other), so it is one byte a character.
    /// </summary>
    public int InboxTopicLength => InboxPrefix.Length + ClientId.Length + InboxSuffix.Length;

    /// <summary>True when <paramref name="topicFilter"/> is exactly this connection's inbox.</summary>
    public bool IsInbox(ReadOnlySpan<char> topicFilter) =>
        topicFilter.Length == InboxPrefix.Length + ClientId.Length + InboxSuffix.Length
        && topicFilter.StartsWith(InboxPrefix, StringComparison.Ordinal)
        && topicFilter.EndsWith(InboxSuffix, StringComparison.Ordinal)
        && topicFilter.Slice(InboxPrefix.Length, ClientId.Length).SequenceEqual(ClientId);

    /// <summary>Remembers that the client subscribed to its inbox, and the QoS it was granted. Call it from the connection's read path only.</summary>
    public void Subscribe(MqttQoS granted)
    {
        if (!_inboxMade)
        {
            _inbox = MqttTopic.Create(Wire.InboxTopic(ClientId));
            _inboxMade = true;
        }

        _inboxQoS = (int)granted;
    }

    /// <summary>The client unsubscribed from its inbox: nothing more is sent to this connection.</summary>
    public void Unsubscribe() => _inboxQoS = NotSubscribed;

    /// <summary>Gets the inbox topic and the QoS to deliver at; false while the client has not subscribed to its inbox.</summary>
    public bool TryGetInbox(out MqttTopic inbox, out MqttQoS qos)
    {
        int granted = _inboxQoS;
        if (granted == NotSubscribed)
        {
            inbox = default;
            qos = default;
            return false;
        }

        inbox = _inbox;
        qos = (MqttQoS)granted;
        return true;
    }

    /// <summary>
    /// A join that is with its room: the room's table, and what the room has sent the connection since. Made for
    /// the join and dropped with it, so a connection that is not joining pays one reference for it.
    /// </summary>
    private sealed class JoinHold(RoomAttachments room)
    {
        public readonly RoomAttachments Room = room;

        /// <summary>The held messages not yet taken to be sent, oldest first; made when the first one arrives, which for most joins is never.</summary>
        public List<byte[]>? Messages;

        /// <summary>The messages the join has taken since it began, and their bytes: those held and those taken out to be sent.</summary>
        public int Count;
        public int Bytes;

        /// <summary>True once a message did not fit: nothing more is held.</summary>
        public bool Full;

        /// <summary>True while room is kept for a message that has not been handed over yet.</summary>
        public bool Reserved;
    }

    /// <summary>Generations grow with time so that a newer connection of the same tab always wins, on any gateway.</summary>
    private static long NextGeneration()
    {
        while (true)
        {
            long last = Volatile.Read(ref s_lastGeneration);
            long next = Math.Max(last + 1, DateTime.UtcNow.Ticks);
            if (Interlocked.CompareExchange(ref s_lastGeneration, next, last) == last)
            {
                return next;
            }
        }
    }
}
