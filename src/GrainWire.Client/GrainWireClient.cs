using System.Text.Json;
using GrainWire.Client.Internal;
using GrainWire.Client.Protocol;
using MqttWire;

namespace GrainWire.Client;

/// <summary>
/// A connection to a GrainWire gateway: MQTT 5 over WebSockets, subscribed to this client's inbox only. It reconnects
/// by itself with back-off, joins its rooms again afterwards, and re-sends requests that have no reply yet with their
/// original command ids.
/// </summary>
/// <remarks>
/// All members are thread-safe. Handlers and <see cref="StateChanged"/> are called one at a time, in order, and never
/// while the client holds a lock.
/// </remarks>
public sealed class GrainWireClient : IAsyncDisposable
{
    private static readonly TimeSpan s_tickInterval = TimeSpan.FromMilliseconds(100);
    private static readonly TimeSpan s_housekeepingTimeout = TimeSpan.FromSeconds(5);

    // Guarded by Gate. Methods named ...Locked expect the caller to hold it. Nothing is awaited and no app code is
    // called while it is held: handlers go through Callbacks, which runs them after the lock is released.
    private readonly Dictionary<string, Room> _rooms = new(StringComparer.Ordinal);
    private readonly Dictionary<string, JoinOperation> _joining = new(StringComparer.Ordinal);
    private readonly Dictionary<string, PendingRequest> _pending = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _shutdown = new();
    private readonly Uri _endpoint;
    private readonly MqttQoS _commandQoS;
    private readonly MqttQoS _inboxQoS;
    private MqttWireClient? _mqtt;

    // The format of _mqtt's connection, which changes with it.
    private WireFormat _format;
    private Task _ticker = Task.CompletedTask;
    private Task _reconnector = Task.CompletedTask;
    private Action<ConnectionState>? _stateChanged;
    private ConnectionState _state = ConnectionState.Disconnected;
    private string? _playerId;

    // Whether the server of the current connection offers a user channel, and the channel. It exists from the start,
    // so that the app can add its handlers before the first connection; it is in _rooms from the first connection
    // whose server offers it.
    private bool _userChannelOffered;
    private readonly UserChannel _user;
    private readonly Room<JsonElement> _userRoom;
    private TimeSpan _reconnectDelay;
    private long _connectedAt;
    private bool _reconnecting;

    // Ends the wait of the reconnect loop early, while it waits; null otherwise. See ConnectionLost.
    private CancellationTokenSource? _reconnectWait;
    private bool _disposed;

    private GrainWireClient(GrainWireClientOptions options)
    {
        Options = options.Validated();
        ClientId = Options.ClientId!;
        Callbacks = new CallbackQueue(Options.MaxPendingHandlerCalls, Options.MaxWaitingBytes, Options.OnHandlerError);
        _reconnectDelay = Options.ReconnectDelay;

        _endpoint = Wire.Endpoint(Options.Url, Options.Format);

        // A QosLevel has MQTT's own value, as MqttWire's levels do.
        _commandQoS = (MqttQoS)(byte)Options.CommandQoS;
        _inboxQoS = (MqttQoS)(byte)Options.InboxQoS;
        _userRoom = new Room<JsonElement>(this, Wire.UserChannelType, Wire.UserChannelId, null) { IsUserChannel = true };
        _user = new UserChannel(_userRoom);
    }

    /// <summary>Called whenever <see cref="State"/> changes.</summary>
    public event Action<ConnectionState>? StateChanged
    {
        add
        {
            lock (Gate)
            {
                _stateChanged += value;
            }
        }

        remove
        {
            lock (Gate)
            {
                _stateChanged -= value;
            }
        }
    }

    /// <summary>The MQTT client id of this client. It names the inbox and stays the same across reconnects.</summary>
    public string ClientId { get; }

    public ConnectionState State
    {
        get
        {
            lock (Gate)
            {
                return _state;
            }
        }
    }

    /// <summary>The player id the server derived from the credentials.</summary>
    public string? PlayerId
    {
        get
        {
            lock (Gate)
            {
                return _playerId;
            }
        }
    }

    /// <summary>
    /// The format the server granted the current connection, which can differ from the one asked for in
    /// <see cref="GrainWireClientOptions.Format"/>, and from one connection to the next.
    /// <see cref="WireFormat.Json"/> while the client is not connected.
    /// </summary>
    public WireFormat Format
    {
        get
        {
            lock (Gate)
            {
                return _state == ConnectionState.Connected ? _format : WireFormat.Json;
            }
        }
    }

    /// <summary>
    /// This user's channel: notices the server sends the user outside any room. Null when the server of the current
    /// connection does not offer one (<c>GrainWireGatewayOptions.UserChannels</c> is off there); the channel and its
    /// handlers stay, and come back with a connection to a server that offers it. The client joins the channel as part
    /// of every such connection: <see cref="ConnectAsync"/> completes once it is joined. Handlers added here miss the
    /// notices of the first join, those kept while the user had nothing open; add them in
    /// <see cref="GrainWireClientOptions.OnUserChannel"/> to get those too.
    /// </summary>
    public UserChannel? User
    {
        get
        {
            lock (Gate)
            {
                return _userChannelOffered ? _user : null;
            }
        }
    }

    /// <summary>Whether there is a connection, and its server offers a user channel.</summary>
    internal bool HasUserChannelLocked => _state == ConnectionState.Connected && _userChannelOffered;

    /// <summary>The client's clock: milliseconds that never go backwards.</summary>
    internal static long Now => Environment.TickCount64;

    internal Lock Gate { get; } = new();

    /// <summary>
    /// The error for every message on this connection, once a first one has shown that the server does not take them at
    /// <see cref="GrainWireClientOptions.CommandQoS"/>. No room can be joined again on such a connection.
    /// </summary>
    internal NotSentException? QoSRefusedLocked { get; private set; }

    internal GrainWireClientOptions Options { get; }

    internal CallbackQueue Callbacks { get; }

    internal bool IsConnectedLocked => _state == ConnectionState.Connected;

    /// <summary>The wait before the next reconnect attempt, before its random spread. Read, and set, by tests.</summary>
    internal TimeSpan NextReconnectDelay
    {
        get
        {
            lock (Gate)
            {
                return _reconnectDelay;
            }
        }

        set
        {
            lock (Gate)
            {
                _reconnectDelay = value;
            }
        }
    }

    /// <summary>
    /// Called when a connection that had connected has ended, before the client handles it. For the tests, which
    /// hold it to let the ticker find the connection gone first; null otherwise.
    /// </summary>
    internal Action? BeforeConnectionLost { get; set; }

    /// <summary>
    /// Connects to a GrainWire gateway. Completes once the connection is up and the inbox is subscribed, and, when the
    /// server offers a user channel, once the channel's join is answered.
    /// </summary>
    /// <exception cref="ConnectException">The server refused the connection, could not be reached, or did not answer in time.</exception>
    public static async Task<GrainWireClient> ConnectAsync(GrainWireClientOptions options, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        GrainWireClient client = new(options);
        try
        {
            // Before anything can arrive: the handlers see the channel's first join.
            client.Options.OnUserChannel?.Invoke(client._user);
            await client.StartAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            await client.DisposeAsync().ConfigureAwait(false);
            throw;
        }

        return client;
    }

    /// <summary>
    /// Joins a room (creating it when <see cref="JoinOptions.Create"/> is set). Completes once the first snapshot has
    /// been processed, so the returned room has its view, members and <see cref="Room.You"/>. Joining a room this client
    /// is already in returns the same room.
    /// </summary>
    /// <param name="type">The room type, as in <c>[RoomType("chess")]</c> on the server.</param>
    /// <param name="id">The room id.</param>
    /// <param name="options">How to join. By default the room must exist.</param>
    /// <param name="cancellationToken">Stops waiting. It does not undo a join the server has already accepted.</param>
    /// <exception cref="RejectedException">The room refused the join.</exception>
    /// <exception cref="RoomException">The join could not be processed, for example because the room does not exist.</exception>
    /// <exception cref="OutcomeUnknownException">
    /// No reply arrived in time, or the server accepted the join but no snapshot arrived. The player may then be a
    /// member of the room; joining again is safe.
    /// </exception>
    /// <exception cref="NotConnectedException">There is no connection right now.</exception>
    /// <exception cref="NotSentException">
    /// The server does not take the join as it is: its MQTT QoS, its size, or data that the connection's format cannot
    /// carry. It was not sent, and nothing changed.
    /// </exception>
    public async Task<Room<TView>> JoinAsync<TView>(string type, string id, JoinOptions? options = null, CancellationToken cancellationToken = default)
    {
        Wire.EnsureName(type, nameof(type));
        Wire.EnsureName(id, nameof(id));
        cancellationToken.ThrowIfCancellationRequested();
        string key = $"{type}/{id}";
        byte[]? optionsJson = Payloads.Serialize(options?.Options, Options.SerializerOptions!);
        byte[]? dataJson = Payloads.Serialize(options?.Data, Options.SerializerOptions!);
        Task<Room> joining;
        lock (Gate)
        {
            // A second call while the first is still joining waits for the same outcome, so it never gets a half-joined room.
            if (_joining.TryGetValue(key, out JoinOperation? inFlight))
            {
                joining = inFlight.Completion.Task;
            }
            else if (_rooms.TryGetValue(key, out Room? existing))
            {
                return As<TView>(existing);
            }
            else if (_state != ConnectionState.Connected)
            {
                throw new NotConnectedException();
            }
            else
            {
                joining = StartJoinLocked(new Room<TView>(this, type, id, dataJson), options?.Create == true, optionsJson, dataJson);
            }
        }

        return As<TView>(await joining.WaitAsync(cancellationToken).ConfigureAwait(false));
    }

    /// <summary>Joins a room and leaves its view as raw JSON. See <see cref="JoinAsync{TView}"/>.</summary>
    public Task<Room<JsonElement>> JoinAsync(string type, string id, JoinOptions? options = null, CancellationToken cancellationToken = default) =>
        JoinAsync<JsonElement>(type, id, options, cancellationToken);

    /// <summary>
    /// Closes the connection. Rooms stop receiving events. A request that was sent and has no reply yet fails with
    /// <see cref="OutcomeUnknownException"/>, everything else that waits with <see cref="NotConnectedException"/>.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        MqttWireClient? mqtt;
        Task ticker;
        Task reconnector;
        lock (Gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            SetStateLocked(ConnectionState.Disconnected);
            NotConnectedException error = new();
            foreach (PendingRequest pending in _pending.Values.ToArray())
            {
                // The server may have the command: "not sent" would invite the app to send it again under another id.
                bool mayHaveRun = pending.Kind == RequestKind.Command && pending.MayHaveArrived;
                SettleLocked(pending, null, mayHaveRun ? new OutcomeUnknownException(pending.CommandId) : error);
            }

            foreach (Room room in _rooms.Values.ToArray())
            {
                room.FailWaitersLocked(error);
            }

            mqtt = _mqtt;
            ticker = _ticker;
            reconnector = _reconnector;
        }

        await _shutdown.CancelAsync().ConfigureAwait(false);
        await Task.WhenAll(ticker, reconnector).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        if (mqtt is not null)
        {
            // Says goodbye to the server when the connection is still up, and waits at most two seconds for it to end.
            await mqtt.DisposeAsync().ConfigureAwait(false);
        }

        _shutdown.Dispose();
    }

    // ---------------------------------------------------------------- used by Room

    internal static string NewCommandId() => Guid.NewGuid().ToString("N");

    /// <summary>The error a reply stands for, or null when it reports success.</summary>
    internal static Exception? ToException(ReplyEnvelope reply) => reply.Status switch
    {
        ReplyStatus.Ok => null,
        ReplyStatus.Rejected => new RejectedException(reply.Code ?? "rejected", reply.Reason),
        _ => new RoomException(reply.Code ?? "error", reply.Reason),
    };

    internal void ForgetLocked(Room room)
    {
        if (_rooms.TryGetValue(room.Key, out Room? known) && ReferenceEquals(known, room))
        {
            _rooms.Remove(room.Key);
        }

        // Commands in flight keep waiting for their own reply: the notice that closed the room can overtake the reply
        // to the very command that closed it. Only the room's housekeeping requests are abandoned, and the commands that
        // were still waiting to be sent.
        foreach (PendingRequest pending in _pending.Values.ToArray())
        {
            bool housekeeping = pending.RoomKey == room.Key && pending.Kind is RequestKind.Sync or RequestKind.Join;
            if (housekeeping || (ReferenceEquals(pending.Room, room) && !pending.MayHaveArrived))
            {
                SettleLocked(pending, null, new RoomClosedException(room.ClosedReasonLocked ?? RoomClosedReason.Left));
            }
        }
    }

    /// <summary>
    /// Sends a request. <paramref name="settled"/> is called once, under the lock, with the reply (whatever its status)
    /// or with the reason there is none. That can be before this returns: a request the connection will never take
    /// is settled at once with a <see cref="NotSentException"/>. Returns null, without calling it, when the request
    /// cannot be sent because there is no connection. A command names the room it is sent through in
    /// <paramref name="room"/>, and is held back until that room is joined.
    /// </summary>
    internal PendingRequest? RequestLocked(RequestKind kind, string roomKey, string path, Func<string, byte[]> payload, TimeSpan? timeout, Action<ReplyEnvelope?, Exception?> settled, Room? room = null)
    {
        // A join may be registered while the connection is down: it is sent once the connection is back.
        if (_disposed || (_state != ConnectionState.Connected && kind != RequestKind.Join))
        {
            return null;
        }

        string commandId = NewCommandId();
        long now = Now;
        TimeSpan patience = timeout ?? Options.RequestTimeout;
        long deadline = now + (long)patience.TotalMilliseconds;
        PendingRequest pending = new(commandId, kind, roomKey, Wire.RoomTopic(roomKey, path), payload(commandId), deadline, settled)
        {
            Room = room,
            ExpiresAt = Later(Options.TimeOfDay.GetUtcNow(), patience),
        };
        _pending.Add(commandId, pending);

        // A command this connection will never take is not kept waiting: publishing it says so.
        if (!WaitsForRoomLocked(pending) || QoSRefusedLocked is not null)
        {
            PublishLocked(pending);
        }

        return pending;
    }

    /// <summary>
    /// Hands a message to the connection, in the connection's format, without waiting for its acknowledgement.
    /// </summary>
    /// <param name="topic">The topic.</param>
    /// <param name="json">
    /// The message as JSON, which it stays inside the client: a request can be sent again on a connection with another
    /// format than the one it was first sent on.
    /// </param>
    /// <param name="never">
    /// When the result is false: the error for a message that this connection will never take, or null when nothing was
    /// sent for a passing reason, such as a full send queue, after which a later try may succeed.
    /// </param>
    /// <returns>
    /// True when the connection took it: the server may then have it, whatever happens to the connection next. False
    /// when nothing was sent.
    /// </returns>
    internal bool TryPublishLocked(string topic, byte[] json, out NotSentException? never)
    {
        never = null;
        if (_mqtt is not { } mqtt)
        {
            return false;
        }

        MqttRequestStatus? refused;
        if (_format == WireFormat.Json)
        {
            refused = PublishLocked(mqtt, topic, json);
        }
        else
        {
            PooledBytes messagePack = new(json.Length);
            try
            {
                JsonToMessagePack.Convert(json, ref messagePack);

                // The buffer goes back to the pool below: MqttWire has copied it into its packet when the call returns.
                refused = PublishLocked(mqtt, topic, messagePack.WrittenMemory);
            }
            catch (JsonException exception)
            {
                // Only the app's own data can do this. It must not escape: the retry timer publishes too.
                never = new NotSentException($"The request cannot be sent in MessagePack, the format of this connection: {exception.Message} It was not sent.");
                return false;
            }
            finally
            {
                messagePack.Dispose();
            }
        }

        never = refused is { } status ? NeverSent(status) : null;
        if (refused == MqttRequestStatus.QoSNotSupported)
        {
            QoSRefusedLocked = never;
        }

        return refused is null;
    }

    /// <summary>Publishes bytes as they are. Returns null when the connection took them, and otherwise why nothing was sent.</summary>
    private MqttRequestStatus? PublishLocked(MqttWireClient mqtt, string topic, ReadOnlyMemory<byte> payload)
    {
        // The message is encoded and queued before the call returns, and nothing waits for the network. Calling
        // under the lock therefore keeps the order: messages reach the connection as they were sent here.
        ValueTask<MqttRequestResult> publish = mqtt.PublishAsync(topic, payload, _commandQoS);

        // A publish that is refused before anything is sent has its result at once. One that is on its way has none
        // yet, and its acknowledgement is not waited for: the reply from the room is what a request waits for.
        if (!publish.IsCompletedSuccessfully)
        {
            return null;
        }

        return publish.Result.Status switch
        {
            // Acknowledged already, or lost with the connection: either way it was sent.
            MqttRequestStatus.Completed or MqttRequestStatus.ConnectionLost => null,
            MqttRequestStatus refused => refused,
        };
    }

    /// <summary>
    /// The error for a message that was not sent and that this connection will never take, or null when
    /// <paramref name="refused"/> is a passing state, such as a full send queue, after which a later try may succeed.
    /// </summary>
    private NotSentException? NeverSent(MqttRequestStatus refused) => refused switch
    {
        MqttRequestStatus.QoSNotSupported => new NotSentException(
            $"The server does not take messages at MQTT QoS {(int)_commandQoS}, which CommandQoS asks for. The request was not sent."),
        MqttRequestStatus.PacketTooLarge => new NotSentException("The request is larger than the server accepts. It was not sent."),
        _ => null,
    };

    /// <summary>Gives up a request the caller no longer waits for.</summary>
    internal void Abandon(PendingRequest pending, Exception reason)
    {
        lock (Gate)
        {
            SettleLocked(pending, null, reason);
        }
    }

    // ---------------------------------------------------------------- joining

    private static Room<TView> As<TView>(Room room) =>
        room as Room<TView> ?? throw new InvalidOperationException($"This client is already in room '{room.Key}' with another view type ({room.GetType().GenericTypeArguments[0].Name}).");

    private Task<Room> StartJoinLocked(Room room, bool create, byte[]? optionsJson, byte[]? dataJson)
    {
        // The room is known before the request is sent: the reply and the snapshot can arrive in either order.
        JoinOperation operation = new(room);
        _rooms[room.Key] = room;
        _joining[room.Key] = operation;

        // A leave of this room must not go out again from here on, whether the app asked for it or it cleans up after an
        // earlier join. The server cannot tell which join a leave belongs to, so a second copy that arrives after this
        // join would end this membership, while the room here believes it is joined. The copy already sent is ahead of
        // this join and does no harm.
        foreach (PendingRequest pending in _pending.Values.ToArray())
        {
            if (pending.Kind == RequestKind.Leave && pending.RoomKey == room.Key)
            {
                SettleLocked(pending, null, null);
            }
        }

        RequestLocked(RequestKind.Join, room.Key, Wire.Join, commandId => ClientPayload.Join(commandId, create, optionsJson, dataJson), null, (reply, error) =>
        {
            Exception? failure = reply is null ? error : ToException(reply);
            if (failure is not null)
            {
                FailJoinLocked(operation, failure);
                return;
            }

            // The snapshot can be lost. If it is, the room asks for one with a sync (see OrderingEngine.ExpectBaseline);
            // this waits for whichever arrives.
            long now = Now;
            room.JoinedLocked(now);
            room.WhenReadyLocked(now + (long)Options.RequestTimeout.TotalMilliseconds, reply!.CommandId ?? string.Empty, notReady =>
            {
                if (notReady is null)
                {
                    _joining.Remove(room.Key);
                    operation.Completion.TrySetResult(room);
                }
                else
                {
                    FailJoinLocked(operation, notReady);
                }
            });
        });

        return operation.Completion.Task;
    }

    private void FailJoinLocked(JoinOperation operation, Exception error)
    {
        Room room = operation.Room;
        _joining.Remove(room.Key);
        bool outcomeUnknown = error is OutcomeUnknownException && room.ClosedReasonLocked is null;
        room.CloseLocked(RoomClosedReason.Removed, null, notify: false);

        // The server may have this connection in the room all the same: the reply was lost, or no snapshot followed
        // it. Stop the room's events from coming here. A gateway that never saw the join answers "left" as well.
        if (outcomeUnknown)
        {
            RequestLocked(RequestKind.Leave, room.Key, Wire.Leave, ClientPayload.Leave, s_housekeepingTimeout, static (_, _) => { });
        }

        operation.Completion.TrySetException(error);
    }

    // ---------------------------------------------------------------- connection

    private async Task StartAsync(CancellationToken cancellationToken)
    {
        using CancellationTokenSource attempt = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _shutdown.Token);
        attempt.CancelAfter(Options.ConnectTimeout);
        try
        {
            await OpenConnectionAsync(attempt.Token).ConfigureAwait(false);
            await UserChannelJoinedAsync(attempt.Token).ConfigureAwait(false);
        }
        catch (Exception) when (cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            throw new ConnectException("Timed out while connecting.", null);
        }
        catch (Exception exception) when (exception is not GrainWireClientException)
        {
            throw new ConnectException(exception.Message, null, exception);
        }

        lock (Gate)
        {
            _ticker = Task.Run(TickLoopAsync);
        }
    }

    /// <summary>
    /// Waits for the first join of the user channel, when the server offers it, so that a notice sent once the client
    /// is connected reaches it. A join the server refuses ends the wait: the channel tries again with its back-off, as
    /// after any failed join.
    /// </summary>
    private Task UserChannelJoinedAsync(CancellationToken cancellationToken)
    {
        TaskCompletionSource joined = new(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (Gate)
        {
            if (!_userChannelOffered || _userRoom.IsAttachedLocked)
            {
                return Task.CompletedTask;
            }

            _userRoom.RejoinLocked(() => joined.TrySetResult());
        }

        return joined.Task.WaitAsync(cancellationToken);
    }

    /// <summary>One connection attempt: connect, subscribe to the inbox, then become the client's connection.</summary>
    private async Task OpenConnectionAsync(CancellationToken cancellationToken)
    {
        string? token = Options.AccessTokenProvider is { } provider
            ? await provider(cancellationToken).ConfigureAwait(false)
            : Options.AccessToken;

        // Every attempt gets a new MQTT client, so nothing a broken connection leaves behind can affect the next one.
        // MqttWire always connects with a clean start and no session expiry: the server keeps no session state.
        // Nor does it share the message handler, which reads messages in the format of its own connection.
        ConnectionInbox inbox = new(Options.MaxIncomingMessageBytes, Receive);
        MqttWireClient? opened = null;
        MqttWireClient mqtt = opened = new MqttWireClient(new MqttWireClientOptions
        {
            Uri = _endpoint,
            ClientId = ClientId,
            UserName = Options.Username,
            Password = token,
            KeepAlive = Options.KeepAlive,
            MaxIncomingPacketBytes = Options.MaxIncomingMessageBytes,
            ConfigureWebSocket = Options.ConfigureWebSocket,
            OnMessage = inbox.Receive,
            OnClosed = closed =>
            {
                BeforeConnectionLost?.Invoke();
                ConnectionLost(opened, closed);
            },
        });
        MqttWireClient? previous;
        try
        {
            MqttConnectAck connected = await mqtt.ConnectAsync(cancellationToken).ConfigureAwait(false);
            if (!connected.IsConnected)
            {
                throw ConnectFailure(connected);
            }

            string? player = null;
            string? unknownProtocol = null;
            bool userChannel = false;
            WireFormat format = WireFormat.Json;
            IReadOnlyList<MqttWireUserProperty> properties = connected.UserProperties;
            for (int i = 0; i < properties.Count; i++)
            {
                if (properties[i].Name == Wire.PlayerProperty)
                {
                    player ??= properties[i].Value;
                }
                else if (properties[i].Name == Wire.ProtocolProperty)
                {
                    // A property can come more than once: every value counts, whatever their order.
                    if (properties[i].Value != Wire.ProtocolVersion)
                    {
                        unknownProtocol ??= properties[i].Value;
                    }
                }
                else if (properties[i].Name == Wire.UserChannelProperty)
                {
                    userChannel = true;
                }
                else if (properties[i].Name == Wire.FormatName && properties[i].Value == Wire.MessagePackFormat)
                {
                    // Whatever was asked: the server has decided, and writes and reads this connection so.
                    format = WireFormat.MessagePack;
                }
            }

            // Nothing is sent or read in a protocol this client does not know. After a first connection the client keeps
            // trying, with its back-off: while servers are being updated, the next one may speak this version.
            if (unknownProtocol is not null)
            {
                throw new ConnectException(
                    $"The server speaks version {unknownProtocol} of the GrainWire protocol, and this client speaks version {Wire.ProtocolVersion}.",
                    null);
            }

            inbox.Format = format;

            // The server may grant a lower level than was asked for. Nothing here depends on the level: an event that
            // does not arrive is found by its sequence number, at every level.
            MqttRequestResult subscribed = await mqtt.SubscribeAsync(Wire.InboxTopic(ClientId), _inboxQoS, cancellationToken).ConfigureAwait(false);
            if (!subscribed.IsSuccess)
            {
                throw new ConnectException(
                    subscribed.Status == MqttRequestStatus.Completed
                        ? "The server refused the inbox subscription."
                        : "The connection was lost while it was being set up.",
                    null);
            }

            lock (Gate)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (_disposed || !mqtt.IsConnected)
                {
                    throw new ConnectException("The connection was lost while it was being set up.", null);
                }

                // The back-off is not started again here: this connection has not shown yet that it lasts (see
                // LoseConnectionLocked).
                previous = _mqtt;
                _mqtt = mqtt;
                QoSRefusedLocked = null;
                _format = format;
                _playerId = player;
                _userChannelOffered = userChannel;
                if (userChannel)
                {
                    // From the first connection that offers it, the channel is one of the rooms the client follows.
                    _rooms.TryAdd(_userRoom.Key, _userRoom);
                }

                _connectedAt = Now;
                _reconnecting = false;
                SetStateLocked(ConnectionState.Connected);
                ResumeLocked();
            }
        }
        catch
        {
            // Ends the attempt, whatever state it is in. When it had connected, ConnectionLost is told "disposed",
            // which it ignores.
            await mqtt.DisposeAsync().ConfigureAwait(false);
            throw;
        }

        if (previous is not null)
        {
            // The connection this one replaces has ended already; this gives back what it still holds.
            await previous.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>The error for a connection attempt that got no accepting CONNACK.</summary>
    private static ConnectException ConnectFailure(MqttConnectAck failed) => failed.Failure switch
    {
        MqttClientCloseReason.ConnectRefused => new ConnectException(
            failed.ReasonString ?? $"The server refused the connection ({failed.ReasonCode}).",
            (int)failed.ReasonCode),
        MqttClientCloseReason.ConnectTimedOut => new ConnectException("Timed out while connecting.", null),
        MqttClientCloseReason.Unreachable => new ConnectException(
            failed.Exception?.Message ?? "The server could not be reached.",
            null,
            failed.Exception),
        _ => new ConnectException("The server did not answer the connection request with a valid MQTT 5 CONNACK.", null, failed.Exception),
    };

    /// <summary>
    /// Called once when a connection that had connected ends, in whatever way. <paramref name="mqtt"/> is the
    /// connection that ended.
    /// </summary>
    private void ConnectionLost(MqttWireClient? mqtt, MqttClientCloseInfo closed)
    {
        // The client ended this connection itself: it is shutting down, or the attempt was abandoned or replaced.
        if (closed.Reason == MqttClientCloseReason.Disposed)
        {
            return;
        }

        lock (Gate)
        {
            // An attempt that never became the client's connection reports its failure to whoever made it.
            if (_disposed || !ReferenceEquals(mqtt, _mqtt))
            {
                return;
            }

            // The server closed the connection because its token expired: a planned end, not a fault. However long the
            // connection lasted, the next attempt comes after the first delay, with a token from the provider. Before
            // the state is checked, since the ticker may have found the connection gone first: MqttWire says it is not
            // connected before it calls this. The reconnect loop may then be waiting already, for a delay taken from
            // the old back-off; that wait ends here, and the loop takes its delay again from the first one.
            if (closed is { Reason: MqttClientCloseReason.ServerDisconnected, ReasonCode: MqttReasonCode.MaximumConnectTime })
            {
                _reconnectDelay = Options.ReconnectDelay;
                _reconnectWait?.Cancel();
            }

            if (_state != ConnectionState.Connected)
            {
                return;
            }

            LoseConnectionLocked();
        }
    }

    /// <summary>
    /// The client's connection has ended: reconnect, and decide how long to wait first. The back-off starts again
    /// only when the connection lasted at least <see cref="GrainWireClientOptions.MaxReconnectDelay"/>, or when the
    /// server closed it because its token expired (see <see cref="ConnectionLost"/>). A connection
    /// can be made and still be of no use: the server may end it as soon as a room is joined again, for example
    /// because that room's snapshot is larger than this client accepts. Were the back-off started again on every
    /// connect, such a client would reconnect at the shortest delay for ever. As it is, connections that keep ending
    /// early are made no more often than about once per MaxReconnectDelay.
    /// </summary>
    private void LoseConnectionLocked()
    {
        if (Now - _connectedAt >= (long)Options.MaxReconnectDelay.TotalMilliseconds)
        {
            _reconnectDelay = Options.ReconnectDelay;
        }

        SetStateLocked(ConnectionState.Reconnecting);
        StartReconnectLocked();
    }

    private void StartReconnectLocked()
    {
        if (_reconnecting || _disposed)
        {
            return;
        }

        _reconnecting = true;
        _reconnector = Task.Run(ReconnectLoopAsync);
    }

    private async Task ReconnectLoopAsync()
    {
        CancellationToken shutdown = _shutdown.Token;
        while (true)
        {
            TimeSpan delay;
            CancellationTokenSource wait;
            lock (Gate)
            {
                if (_disposed)
                {
                    return;
                }

                // One for each wait, so that ending one early never reaches the next.
                wait = CancellationTokenSource.CreateLinkedTokenSource(shutdown);

                // Back off, with some spread so that many clients do not return in the same instant.
                delay = _reconnectDelay * (0.75 + (Random.Shared.NextDouble() * 0.5));
                _reconnectDelay = _reconnectDelay * 2 < Options.MaxReconnectDelay ? _reconnectDelay * 2 : Options.MaxReconnectDelay;
                _reconnectWait = wait;
            }

            // ForceYielding: the wait can be ended inside ConnectionLost, under the lock, and what follows it must
            // not run there. SuppressThrowing: an early end is told apart from the shutdown below.
            await Task.Delay(delay, wait.Token).ConfigureAwait(ConfigureAwaitOptions.ForceYielding | ConfigureAwaitOptions.SuppressThrowing);
            bool woken;
            lock (Gate)
            {
                _reconnectWait = null;
                woken = wait.IsCancellationRequested;
            }

            wait.Dispose();
            if (shutdown.IsCancellationRequested)
            {
                return;
            }

            if (woken)
            {
                // The server closed the connection for its token's expiry while this waited: wait again, from the
                // first delay.
                continue;
            }

            try
            {
                using CancellationTokenSource attempt = CancellationTokenSource.CreateLinkedTokenSource(shutdown);
                attempt.CancelAfter(Options.ConnectTimeout);
                await OpenConnectionAsync(attempt.Token).ConfigureAwait(false);
            }
            catch (Exception) when (shutdown.IsCancellationRequested)
            {
                return;
            }
            catch (Exception)
            {
                // Refused, unreachable or too slow: try again after a longer delay.
                continue;
            }

            // Outside the try: only a failure to connect may make the loop connect again.
            ClientMetrics.Reconnected();
            return;
        }
    }

    /// <summary>
    /// After a (re)connect: join every room again. Each sends what has no reply yet once it is back, with the original
    /// command ids. When all have tried, the commands of rooms that are closed go out too.
    /// </summary>
    private void ResumeLocked()
    {
        // A join of the user channel that was on its way when the last connection ended is given up when this server does
        // not offer the channel. The other joins go out again on this connection.
        if (!_userChannelOffered)
        {
            foreach (PendingRequest pending in _pending.Values.Where(pending => pending.Kind == RequestKind.Join && pending.RoomKey == _userRoom.Key).ToArray())
            {
                SettleLocked(pending, null, new OutcomeUnknownException(pending.CommandId));
            }
        }

        Room[] rooms = [.. _rooms.Values.Where(room => room.NeedsRejoinLocked)];
        int waiting = rooms.Length;
        if (waiting == 0)
        {
            SendWaitingCommandsLocked();
            return;
        }

        foreach (Room room in rooms)
        {
            room.RejoinLocked(() =>
            {
                if (--waiting == 0)
                {
                    SendWaitingCommandsLocked();
                }
            });
        }
    }

    /// <summary>
    /// Sends the commands that wait for a reply and were not sent on this connection yet, under their original command
    /// ids: all of them, or only those of one room. Commands of a room that is not joined at the moment stay back (see
    /// WaitsForRoomLocked).
    /// </summary>
    internal void SendWaitingCommandsLocked(string? roomKey = null)
    {
        if (_state != ConnectionState.Connected)
        {
            return;
        }

        foreach (PendingRequest pending in _pending.Values.ToArray())
        {
            if (pending.Kind == RequestKind.Command && !ReferenceEquals(pending.SentOn, _mqtt)
                && (roomKey is null || pending.RoomKey == roomKey) && !WaitsForRoomLocked(pending))
            {
                PublishLocked(pending);
            }
        }
    }

    /// <summary>
    /// True for a command whose room is not joined on the server just now, as far as the client knows. Sending it would
    /// only bring back "not-joined"; it is sent once the room is back (see Room.JoinedLocked). A command of a room that
    /// has closed has no room to wait for and is sent, so that its own reply can still arrive: also when the same room has been joined anew
    /// since, because that is another room object, which the command was not sent through.
    /// </summary>
    private bool WaitsForRoomLocked(PendingRequest pending) =>
        pending.Room is { TakesCommandsLocked: false } room && _rooms.TryGetValue(room.Key, out Room? known) && ReferenceEquals(known, room);

    private void SetStateLocked(ConnectionState state)
    {
        if (_state == state)
        {
            return;
        }

        _state = state;
        if (state != ConnectionState.Connected)
        {
            foreach (Room room in _rooms.Values)
            {
                room.DisconnectedLocked();
            }

            // A sync says nothing about the next connection, and must not end one that is made there.
            foreach (PendingRequest pending in _pending.Values.Where(pending => pending.Kind == RequestKind.Sync).ToArray())
            {
                SettleLocked(pending, null, new NotConnectedException());
            }
        }

        if (_stateChanged is { } handlers)
        {
            foreach (Action<ConnectionState> handler in handlers.GetInvocationList().Cast<Action<ConnectionState>>())
            {
                Callbacks.Enqueue(() => handler(state));
            }
        }
    }

    // ---------------------------------------------------------------- messages

    private void PublishLocked(PendingRequest pending)
    {
        // While there is no connection it stays pending, and is sent after the reconnect.
        if (_state != ConnectionState.Connected)
        {
            return;
        }

        // The ticker can be late: it stands still while the device sleeps. The server remembers a command id for 10
        // minutes only, so a command that is sent again long after its time was up could run twice.
        long now = Now;
        if (pending.IsOverdue(now, Options.TimeOfDay.GetUtcNow()))
        {
            SettleLocked(pending, null, new OutcomeUnknownException(pending.CommandId));
            return;
        }

        pending.LastSentAt = now;

        if (TryPublishLocked(pending.Topic, pending.Payload, out NotSentException? never))
        {
            // An earlier publish may have reached the server: this one is the command sent again.
            if (pending.MayHaveArrived && pending.Kind == RequestKind.Command)
            {
                ClientMetrics.CommandResent();
            }

            pending.MayHaveArrived = true;
            pending.SentOn = _mqtt;
            return;
        }

        // Nothing was sent. When this connection will never take the request and no earlier attempt can have reached
        // the server, the outcome is known: tell the caller now, instead of re-sending in vain until the request times
        // out. In every other case the request stays pending: a passing refusal is tried again by the retry timer, and
        // a request that may have arrived earlier still waits for its reply or its deadline.
        if (!pending.MayHaveArrived && never is not null)
        {
            SettleLocked(pending, null, never);
        }
    }

    /// <summary>
    /// Handles a message from the server. It runs on the connection's read loop, so it never waits: the app's
    /// handlers are queued here, not called.
    /// </summary>
    private void Receive(InboxEnvelope envelope)
    {
        lock (Gate)
        {
            if (_disposed)
            {
                return;
            }

            if (envelope is ReplyEnvelope reply)
            {
                ReceiveReplyLocked(reply);
            }
            else if (_rooms.TryGetValue(envelope.Room, out Room? room))
            {
                room.ReceiveLocked(envelope, Now);
            }
        }
    }

    private void ReceiveReplyLocked(ReplyEnvelope reply)
    {
        if (reply.CommandId is null || !_pending.TryGetValue(reply.CommandId, out PendingRequest? pending))
        {
            return;
        }

        if (reply.Status == ReplyStatus.Error && pending.Kind == RequestKind.Command)
        {
            // The room could not be reached: the outcome is unknown, so keep the request and let the retry timer re-send it.
            if (reply.Code == Wire.Unavailable)
            {
                return;
            }

            // This gateway does not know the connection is in the room (it reconnected elsewhere): join again, then
            // re-send. If the join fails for now, the room tries again later and sends its commands once it is back.
            if (reply.Code == Wire.NotJoined && _rooms.TryGetValue(pending.RoomKey, out Room? room))
            {
                pending.SentOn = null;
                room.NotJoinedLocked();
                return;
            }
        }

        SettleLocked(pending, reply, null);
    }

    /// <summary>The moment <paramref name="patience"/> from now, or the last one there is when that is too far away.</summary>
    private static DateTimeOffset Later(DateTimeOffset now, TimeSpan patience) =>
        patience < DateTimeOffset.MaxValue - now ? now + patience : DateTimeOffset.MaxValue;

    private void SettleLocked(PendingRequest pending, ReplyEnvelope? reply, Exception? error)
    {
        if (!_pending.Remove(pending.CommandId))
        {
            return;
        }

        pending.Settled(reply, reply is null ? error ?? new OutcomeUnknownException(pending.CommandId) : null);
    }

    private async Task TickLoopAsync()
    {
        using PeriodicTimer timer = new(s_tickInterval);
        try
        {
            while (await timer.WaitForNextTickAsync(_shutdown.Token).ConfigureAwait(false))
            {
                lock (Gate)
                {
                    TickLocked(Now);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // The client was disposed.
        }
    }

    private void TickLocked(long now)
    {
        if (_disposed)
        {
            return;
        }

        // The connection can end without the MQTT client saying so; do not wait for the next publish to find out.
        if (_state == ConnectionState.Connected && _mqtt is { IsConnected: false })
        {
            LoseConnectionLocked();
        }

        long retryAfter = (long)Options.RetryInterval.TotalMilliseconds;
        DateTimeOffset timeOfDay = _pending.Count == 0 ? default : Options.TimeOfDay.GetUtcNow();
        foreach (PendingRequest pending in _pending.Values.ToArray())
        {
            if (!_pending.ContainsKey(pending.CommandId))
            {
                continue;
            }

            if (pending.IsOverdue(now, timeOfDay))
            {
                SettleLocked(pending, null, new OutcomeUnknownException(pending.CommandId));
            }
            else if (_state == ConnectionState.Connected && now - pending.LastSentAt >= retryAfter && !WaitsForRoomLocked(pending))
            {
                PublishLocked(pending);
            }
        }

        Room[] rooms = [.. _rooms.Values];
        foreach (Room room in rooms)
        {
            room.ExpireWaitersLocked(now);
        }

        if (_state != ConnectionState.Connected)
        {
            return;
        }

        foreach (Room room in rooms)
        {
            room.TickLocked(now);
        }
    }
}
