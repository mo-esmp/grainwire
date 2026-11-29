using System.Diagnostics.CodeAnalysis;
using GrainWire.Protocol;
using MqttWire;
using MqttWire.Server;

namespace GrainWire.Server.Internal;

/// <summary>
/// One live MQTT connection (one browser tab) held by this gateway: the object MqttWire carries in the connection's
/// state slot. A connection that is idle holds no queue, no worker and no timer. Its rooms are a list made on the first
/// join, its rate limit is two numbers, and the requests that wait for it are linked to each other.
/// </summary>
/// <param name="clientId">The MQTT client id.</param>
/// <param name="player">Who the authenticator says the client is.</param>
/// <param name="claims">The claims the authenticator returned.</param>
/// <param name="requests">The pump that handles this connection's requests when the thread pool runs it.</param>
/// <param name="commandBurst">The commands the connection may send before the rate limit applies.</param>
internal sealed class GatewayConnection(
    string clientId,
    PlayerId player,
    IReadOnlyDictionary<string, string> claims,
    RequestPump requests,
    int commandBurst) : IThreadPoolWorkItem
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

    /// <summary>MqttWire's side of the connection. Set when the connection is admitted, before anything can be sent to it.</summary>
    public MqttWireConnection? Transport { get; set; }

    /// <summary>
    /// True while this connection holds one of its player's connection slots. Read and written under the gateway's
    /// slot lock only: a takeover by the same player moves the slot from the old connection to the new one.
    /// </summary>
    public bool HoldsSlot { get; set; }

    /// <summary>True once the connection has ended. No request is accepted after that.</summary>
    public bool IsClosed => _closed;

    /// <summary>How many rooms this connection has joined through this gateway.</summary>
    public int RoomCount
    {
        get
        {
            lock (_gate)
            {
                return _rooms?.Count ?? 0;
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
