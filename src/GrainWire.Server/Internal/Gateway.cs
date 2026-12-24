using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using GrainWire.Internal;
using GrainWire.Protocol;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Primitives;
using MqttWire;
using MqttWire.Server;
using Orleans.Metadata;

namespace GrainWire.Server.Internal;

/// <summary>
/// The gateway component: MqttWire's handler. It enforces the MQTT policy, routes client publishes to room grains,
/// delivers room events to inboxes, and keeps a lease with every room it holds connections in. It depends only on
/// <see cref="IGrainFactory"/>, so the same code runs inside a silo or in an Orleans client process.
/// </summary>
internal sealed partial class Gateway : IGatewayObserver, IMqttWireHandler
{
    private const string TooManyConnections = "Too many connections for this player.";

    // A client asks for a format with this parameter in the endpoint's query, and CONNACK answers with a user property
    // of the same name and value. See docs/protocol.md.
    private const string FormatName = "gw-format";
    private const string MessagePackFormat = "msgpack";

    // Refusals with a fixed text, made once: a refused publish or subscription allocates nothing.
    private static readonly MqttPublishResult s_notConnected = MqttPublishResult.Refuse(MqttReasonCode.NotAuthorized, "Not connected.");
    private static readonly MqttPublishResult s_retained = MqttPublishResult.Refuse(MqttReasonCode.NotAuthorized, "Retained messages are not allowed.");
    private static readonly MqttPublishResult s_badTopic = MqttPublishResult.Refuse(MqttReasonCode.NotAuthorized, "Clients may only publish to rooms/{type}/{id}/cmd/{name} or rooms/{type}/{id}/sys/{name}.");
    private static readonly MqttPublishResult s_rateLimited = MqttPublishResult.Refuse(MqttReasonCode.QuotaExceeded, Wire.Codes.RateLimited);
    private static readonly MqttPublishResult s_tooManyRequests = MqttPublishResult.Refuse(MqttReasonCode.QuotaExceeded, Wire.Codes.TooManyRequests);
    // Tells a client, in CONNACK, which version of docs/protocol.md this gateway speaks. The client decides whether it can
    // go on; a client that finds no such property takes it for version 1.
    private static readonly MqttWireUserProperty s_protocolVersion = new("gw-protocol", "1");
    // Tells a client, in CONNACK, that it may join its user channel.
    private static readonly MqttWireUserProperty s_userChannelOffered = new("gw-user-channel", "1");
    // Tells a client, in CONNACK, that the connection is in MessagePack.
    private static readonly MqttWireUserProperty s_messagePackGranted = new(FormatName, MessagePackFormat);
    private static readonly MqttSubscribeResult s_notOwnInbox = MqttSubscribeResult.Refuse(MqttReasonCode.NotAuthorized, "A connection may only subscribe to its own inbox.");

    // How long a room's own close notice may be behind a lease renewal, or the reply to a request, that shows the
    // connection is out of the room.
    // Well over the 250 ms the sequencer gives a missing batch, since the notice can be waiting behind one.
    private static readonly TimeSpan s_noticeWait = TimeSpan.FromSeconds(1);

    private readonly IGrainFactory _grains;
    private readonly IClusterManifestProvider _manifest;
    private readonly IConnectionAuthenticator _authenticator;
    private readonly GrainWireGatewayOptions _options;
    private readonly MqttWireServer _server;
    private readonly ILogger<Gateway> _log;

    // How log lines name rooms: by a value that stands for the id, unless the app asks for ids (GrainWireLogOptions).
    private readonly LogIds _logIds;
    private readonly GatewayMetrics _metrics;
    private readonly PerMinuteLimiter _creations;
    private readonly BatchSequencer _sequencer;
    private readonly RequestPump _requests;
    private readonly MqttQoS _maxQoS;

    // The clock that token expiries are read against, and the one timer that closes connections when they expire.
    private readonly TimeProvider _time;
    private readonly long _expirySpread;
    private readonly ConnectionExpiries _expiries;

    // What one join may take of its room's messages from its start to its end: a quarter of what may wait to be
    // sent to the connection. That bounds the memory of a join. Whether what is held may also be sent, behind a
    // snapshot of any size, is decided when it is sent (see SendHeld).
    private readonly int _maxHeldMessages;
    private readonly int _maxHeldBytes;

    // Open connections per player. The lock is held for a lookup and an update, never across a call into the server.
    private readonly Dictionary<string, int> _connectionsPerPlayer = new(StringComparer.Ordinal);
    private readonly Lock _slotGate = new();

    private readonly ConcurrentDictionary<string, RoomAttachments> _directory = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, bool> _knownRoomTypes = new(StringComparer.Ordinal);
    private readonly DetachRetryQueue _detachRetries;
    private readonly Lock _refGate = new();

    /// <summary>Creates the gateway. MqttWire's server creates it, as its handler, when the host starts.</summary>
    /// <param name="grains">Reaches the room grains.</param>
    /// <param name="manifest">Says which room types exist in the cluster.</param>
    /// <param name="authenticator">Decides who a connecting client is.</param>
    /// <param name="options">The gateway's options.</param>
    /// <param name="server">MqttWire's server, for the connection a reply goes to.</param>
    /// <param name="log">The gateway's log.</param>
    /// <param name="metrics">The gateway's instruments.</param>
    /// <param name="logIds">How the gateway's log lines name rooms.</param>
    /// <param name="time">The host's clock, for token expiries; <see cref="TimeProvider.System"/> when the host registers none.</param>
    /// <exception cref="ArgumentException">An option has a value the gateway cannot run with, so the host does not start.</exception>
    public Gateway(IGrainFactory grains, IClusterManifestProvider manifest, IConnectionAuthenticator authenticator, GrainWireGatewayOptions options, MqttWireServer server, ILogger<Gateway> log, GatewayMetrics metrics, LogIds logIds, TimeProvider? time = null)
    {
        options.Validate();
        _grains = grains;
        _manifest = manifest;
        _authenticator = authenticator;
        _options = options;
        _server = server;
        _log = log;
        _logIds = logIds;
        _metrics = metrics;
        _maxQoS = (MqttQoS)options.MaxQoS;
        _maxHeldMessages = Math.Max(1, options.MaxOutgoingQueue / 4);
        _maxHeldBytes = options.MaxOutgoingBytes / 4;
        _creations = new PerMinuteLimiter(options.RoomCreationsPerMinute);
        _sequencer = new BatchSequencer(PublishBatchAsync, TimeSpan.FromMilliseconds(250), BatchSequencer.DefaultMaxBacklog, room =>
            _log.LogWarning("Dropping batches from room {RoomType}/{Room}: they arrive faster than they can be published. Its clients catch up with a sync.",
                LogIds.TypeOf(room), _logIds.Room(room)),
            CountDropped);
        _detachRetries = new DetachRetryQueue(SendDetachAsync, TimeSpan.FromSeconds(5));
        _requests = new RequestPump(HandleAsync, CleanUpAsync, options.MaxPendingRequests, log);
        _time = time ?? TimeProvider.System;
        _expirySpread = options.ExpirySpread.Ticks;
        _expiries = new ConnectionExpiries(_time, QueueExpiredClose);
    }

    public GatewayId Id { get; } = new(Guid.NewGuid().ToString("N"));

    // ---------------------------------------------------------------- MQTT policy (MqttWire's handler)

    /// <inheritdoc />
    public async ValueTask<MqttConnectResult> OnConnectAsync(MqttConnectRequest request, CancellationToken cancellationToken)
    {
        // Before anything is awaited: the HTTP context is the request's own, and MqttWire may have stopped waiting for
        // this call, and the request may have ended, by the time the authenticator has answered.
        WireFormat format = _options.MessagePack && AsksForMessagePack(request.HttpContext.Request.Query)
            ? WireFormat.MessagePack
            : WireFormat.Json;
        if (!ClientIdRegex().IsMatch(request.ClientId))
        {
            _metrics.ConnectionRefused(RefusalReasons.BadClientId);
            return MqttConnectResult.Refuse(MqttReasonCode.ClientIdentifierNotValid, "The client id must be 16 to 128 characters of A-Z, a-z, 0-9, '-' or '_'.");
        }

        ConnectionAuthContext context = new()
        {
            ClientId = request.ClientId,
            UserName = request.UserName,
            Token = Encoding.UTF8.GetString(request.Password.Span),
            RemoteEndPoint = request.RemoteEndPoint,
            IsSecureConnection = request.IsSecure,
            HttpContext = request.HttpContext,

            // MqttWire stops waiting for this call when the token is cancelled, and the request can end while
            // the authenticator still runs: from the cancellation on the context must not give the request out.
            Cancellation = cancellationToken,
        };
        AuthenticationResult result;
        try
        {
            result = await _authenticator.AuthenticateAsync(context, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // The client went away, the deadline passed or the server is stopping: nobody waits for the answer.
            return MqttConnectResult.Refuse(MqttReasonCode.ServerUnavailable);
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "The connection authenticator failed.");
            if (!cancellationToken.IsCancellationRequested)
            {
                _metrics.ConnectionRefused(RefusalReasons.AuthenticatorError);
            }

            return MqttConnectResult.Refuse(MqttReasonCode.ServerUnavailable);
        }
        finally
        {
            // The HTTP context is the request's own and is used again for another request once this one has
            // ended: an authenticator that kept the context must not be able to read it then.
            context.ReleaseHttpContext();
        }

        if (cancellationToken.IsCancellationRequested)
        {
            // An authenticator that did not take the token answers after MqttWire stopped waiting. MqttWire has
            // decided by then (a timeout, which it counts; a client that went; a stop) and discards this answer: it is
            // no decision of the gateway's, so nothing is counted for it and no connection is made from it. The same
            // goes for an exception above.
            return MqttConnectResult.Refuse(MqttReasonCode.ServerUnavailable);
        }

        if (!result.Succeeded || result.Player.Value is not { Length: > 0 and <= 256 })
        {
            _metrics.ConnectionRefused(RefusalReasons.AuthenticationFailed);
            return MqttConnectResult.Refuse(MqttReasonCode.BadUserNameOrPassword, result.FailureReason ?? "Authentication failed.");
        }

        if (result.Player.IsServer)
        {
            // Reserved for commands from server code (IRoomCommands): a connection that carried it could pass for the
            // server in a room. The authenticator should never return it, so this is the app's mistake.
            _log.LogWarning("The connection authenticator returned the reserved player id {Player}; the connection is refused.", result.Player.Value);
            _metrics.ConnectionRefused(RefusalReasons.AuthenticationFailed);
            return MqttConnectResult.Refuse(MqttReasonCode.BadUserNameOrPassword, "This player id is reserved.");
        }

        long closesAt = 0;
        if (result.ExpiresAt is { } expiresAt)
        {
            // Accepted, it would only be closed again at once, and its client would reconnect with the same token.
            long expires = expiresAt.UtcTicks;
            if (expires <= _time.GetUtcNow().UtcTicks)
            {
                _metrics.ConnectionRefused(RefusalReasons.TokenExpired);
                return MqttConnectResult.Refuse(MqttReasonCode.BadUserNameOrPassword, ConnectionExpiries.Expired);
            }

            // Never before the expiry: a token provider that keeps its token until then would hand the same one back.
            closesAt = _expirySpread == 0 ? expires : expires + Random.Shared.NextInt64(_expirySpread + 1);
        }

        GatewayConnection connection = new(request.ClientId, result.Player, result.Claims, _requests, _options.CommandBurst, closesAt, format);
        MqttWireUserProperty player = new("gw-player", result.Player.Value);
        return MqttConnectResult.Accept(connection, (_options.UserChannels, format) switch
        {
            (false, WireFormat.Json) => [player, s_protocolVersion],
            (true, WireFormat.Json) => [player, s_protocolVersion, s_userChannelOffered],
            (false, _) => [player, s_protocolVersion, s_messagePackGranted],
            (true, _) => [player, s_protocolVersion, s_userChannelOffered, s_messagePackGranted],
        });
    }

    /// <summary>
    /// True when the client names one format and it is MessagePack. A client that names several, or one this gateway
    /// does not know, gets JSON and is told nothing: it goes by CONNACK, so a connect is never refused over the format.
    /// </summary>
    private static bool AsksForMessagePack(IQueryCollection query)
    {
        StringValues asked = query[FormatName];
        return asked.Count == 1 && string.Equals(asked[0], MessagePackFormat, StringComparison.Ordinal);
    }

    /// <summary>
    /// The player's connection slot, taken inside MqttWire's admission step, which lets one connection per client id
    /// in at a time. Every admitted connection holds exactly one slot, and <see cref="OnClosed"/> gives it back once.
    /// </summary>
    public MqttAdmitResult OnAdmit(MqttWireConnection connection, MqttWireConnection? replaces)
    {
        // OnConnectAsync accepts only with a GatewayConnection as the state.
        GatewayConnection admitted = (GatewayConnection)connection.State!;
        GatewayConnection? old = replaces?.State as GatewayConnection;
        if (replaces is not null && (old is null || !string.Equals(old.Player.Value, admitted.Player.Value, StringComparison.Ordinal)))
        {
            // A client id names an inbox: another player must not be able to cut it off.
            _metrics.ConnectionRefusedAtAdmission(RefusalReasons.ClientIdInUse);
            return MqttAdmitResult.Refuse(MqttReasonCode.ClientIdentifierNotValid, "The client id is in use.");
        }

        lock (_slotGate)
        {
            if (old is { HoldsSlot: true })
            {
                // The same player's tab reconnects while its old connection is still open: the new connection
                // inherits the slot, so a player at the limit is not refused. The old connection may already be
                // closing for another reason, which is why the slot follows this flag and not the close reason.
                old.HoldsSlot = false;
            }
            else
            {
                string player = admitted.Player.Value;
                _connectionsPerPlayer.TryGetValue(player, out int open);
                if (open >= _options.MaxConnectionsPerPlayer)
                {
                    _metrics.ConnectionRefusedAtAdmission(RefusalReasons.TooManyConnections);
                    return MqttAdmitResult.Refuse(MqttReasonCode.QuotaExceeded, TooManyConnections);
                }

                _connectionsPerPlayer[player] = open + 1;
            }

            admitted.HoldsSlot = true;
        }

        admitted.Transport = connection;
        if (admitted.ClosesAt != 0)
        {
            // After Transport is set: the timer may close the connection as soon as it is queued.
            _expiries.Add(admitted);
        }

        return MqttAdmitResult.Accepted;
    }

    /// <summary>A connection may subscribe to exactly one topic: its own inbox. No wildcards, no shared subscriptions.</summary>
    public MqttSubscribeResult OnSubscribe(MqttWireConnection connection, string topicFilter, MqttSubscribeOptions options)
    {
        if (connection.State is not GatewayConnection state || !state.IsInbox(topicFilter))
        {
            return s_notOwnInbox;
        }

        // What the client is told is what is remembered: deliveries go out at this QoS. The other options (No Local,
        // Retain As Published, Retain Handling) mean nothing for an inbox only the gateway publishes to.
        MqttQoS requested = options.QoS;
        MqttQoS granted = requested > _maxQoS ? _maxQoS : requested;
        state.Subscribe(granted);
        return MqttSubscribeResult.Granted(granted);
    }

    /// <inheritdoc />
    public void OnUnsubscribe(MqttWireConnection connection, string topicFilter)
    {
        if (connection.State is GatewayConnection state && state.IsInbox(topicFilter))
        {
            state.Unsubscribe();
        }
    }

    /// <summary>
    /// Nothing a client publishes is ever routed to another client: it goes to a room grain or nowhere. MqttWire has
    /// already refused a payload over <see cref="GrainWireGatewayOptions.MaxPayloadBytes"/>.
    /// </summary>
    public MqttPublishResult OnPublish(MqttWireConnection connection, in MqttPublish publish)
    {
        if (connection.State is not GatewayConnection state || state.IsClosed)
        {
            return s_notConnected;
        }

        if (publish.Retain)
        {
            _metrics.RequestRefused(RefusalReasons.Retained);
            return s_retained;
        }

        if (!ClientTopic.TryParse(publish.Topic, out ClientTopic topic))
        {
            _metrics.RequestRefused(RefusalReasons.BadTopic);
            return s_badTopic;
        }

        if (!state.TryTakeToken(_options.CommandsPerSecond, _options.CommandBurst))
        {
            // Read from the packet's own bytes: a client that floods costs no copy of what it sends.
            _metrics.RequestRefused(RefusalReasons.RateLimited);
            ReplyWithoutRoom(state, topic, ClientMessage.ReplyTarget(publish.Payload, state.Format), RoomReply.Rejected(Wire.Codes.RateLimited, "Too many commands; slow down."));
            return s_rateLimited;
        }

        // Asked before the payload is copied: while a room is slow, every request over the limit would otherwise
        // cost a copy of up to MaxPayloadBytes only to be refused. Only this read path adds requests, so room that
        // is found here is still there below.
        if (_requests.IsFull(state))
        {
            return RefuseAsOneTooMany(state, topic, publish.Payload);
        }

        // The payload is valid only during this call, and the request outlives it. The clock is read, and the request
        // has room for what is reported about it, only while someone listens to the durations.
        long arrivedAt = _metrics.TimesRequests ? Stopwatch.GetTimestamp() : 0;
        byte[] payload = publish.Payload.ToArray();
        InboundRequest request = arrivedAt != 0
            ? new TimedInboundRequest(topic, payload, arrivedAt)
            : new InboundRequest(topic, payload);
        return _requests.Accept(state, request) switch
        {
            RequestAdmission.Full => RefuseAsOneTooMany(state, topic, payload),
            RequestAdmission.Closed => s_notConnected,
            _ => MqttPublishResult.Accepted,
        };
    }

    /// <summary>Refuses a request because too many of its connection's requests wait, and says so in a reply when the request asks for one.</summary>
    private MqttPublishResult RefuseAsOneTooMany(GatewayConnection connection, ClientTopic topic, ReadOnlySpan<byte> payload)
    {
        _metrics.RequestRefused(RefusalReasons.TooManyRequests);
        ReplyWithoutRoom(connection, topic, ClientMessage.ReplyTarget(payload, connection.Format), RoomReply.Rejected(Wire.Codes.TooManyRequests, "Too many requests are waiting."));
        return s_tooManyRequests;
    }

    /// <summary>
    /// The clean-up, once: the player's slot is given back, no new request is accepted, the requests that were
    /// accepted finish, and then the connection is detached from every room.
    /// </summary>
    public void OnClosed(MqttWireConnection connection, MqttCloseReason reason)
    {
        if (connection.State is not GatewayConnection state)
        {
            return;
        }

        lock (_slotGate)
        {
            // A connection that its player's new connection took over has handed its slot on already.
            if (state.HoldsSlot)
            {
                state.HoldsSlot = false;
                string player = state.Player.Value;
                if (_connectionsPerPlayer.TryGetValue(player, out int open) && open > 1)
                {
                    _connectionsPerPlayer[player] = open - 1;
                }
                else
                {
                    _connectionsPerPlayer.Remove(player);
                }
            }
        }

        if (reason == MqttCloseReason.OutgoingLimitPassed)
        {
            // The connection could not keep up. Dropped events would only show up as gaps, so it was cut loose: it reconnects and gets a snapshot.
            _log.LogWarning("Disconnected {ClientId}: its outgoing queue overflowed.", state.ClientId);
        }

        _requests.Close(state);
        if (state.ClosesAt != 0)
        {
            // After Close above: the queue may be rebuilt here, and it keeps only connections that are not closed.
            _expiries.Closed();

            // The timer's Close changes nothing on a connection that was already ending, for instance one whose client
            // sent DISCONNECT in the meantime: MqttWire then reports that other reason, and it is not an expiry.
            if (state.ClosingForExpiry && reason == MqttCloseReason.ClosedByHost)
            {
                _metrics.ConnectionExpired();
            }
        }
    }

    /// <summary>
    /// Hands a connection whose token has expired to the thread pool to be closed (<see cref="CloseExpired"/>). The
    /// timer of <see cref="ConnectionExpiries"/> calls it for each connection of a round, one after the other.
    /// <para>
    /// The close itself is not made on the timer: MqttWire records the end of a connection in its meter inside
    /// <c>Close</c>, and a listener runs inside the call that records. On the one timer that closes every connection,
    /// a slow listener would hold up every expiry behind the first. On a work item of its own it holds up only the
    /// connection it is measuring, as it does for any other end, which MqttWire records on the thread that ends the
    /// connection. What waits is one work item for each connection that is due and still open, so never more than the
    /// open connections.
    /// </para>
    /// </summary>
    private void QueueExpiredClose(GatewayConnection connection) =>
        ThreadPool.UnsafeQueueUserWorkItem(
            static due => due.Gateway.CloseExpired(due.Connection), (Gateway: this, Connection: connection), preferLocal: false);

    /// <summary>
    /// Closes a connection whose token has expired, with 0xA0 (maximum connect time), which tells the client to
    /// reconnect with a fresh token. <see cref="OnClosed"/> then detaches it from its rooms as for any other end, so
    /// its seats are kept for the rooms' grace periods, and counts it as expired. It runs on the thread pool, once for
    /// each connection that came due (<see cref="QueueExpiredClose"/>); the tests call it to play one connection's turn.
    /// </summary>
    internal void CloseExpired(GatewayConnection connection)
    {
        // The round took the connection while it was open, and it may have ended since, before its turn came. The
        // transport is set before the connection is queued.
        if (connection.IsClosed || connection.Transport is not { } transport)
        {
            return;
        }

        // Counted in OnClosed, not here: this Close may change nothing if the connection is ending already.
        connection.ClosingForExpiry = true;
        try
        {
            transport.Close(MqttReasonCode.MaximumConnectTime, ConnectionExpiries.Expired);
        }
        catch (Exception ex)
        {
            // Called from a work item of the thread pool, which has nobody to throw to.
            _log.LogError(ex, "Could not close {ClientId}, whose token has expired.", connection.ClientId);
        }
    }

    /// <summary>Stops closing connections for their expiry. Called when the gateway stops.</summary>
    internal void StopExpiries() => _expiries.Dispose();

    /// <summary>Closes a client's connection from the server side, like a network failure. For the tests' fault injection.</summary>
    /// <returns>True when a connection with this client id was found.</returns>
    internal bool Disconnect(string clientId)
    {
        if (!_server.TryGetConnection(clientId, out MqttWireConnection? connection))
        {
            return false;
        }

        connection.Close(MqttReasonCode.UnspecifiedError);
        return true;
    }

    /// <summary>
    /// Lets the requests that were accepted before the gateway stopped finish, for at most <paramref name="limit"/>
    /// in total. After that their answers are dropped, and what the rooms were not told is repaired by the rooms'
    /// leases, as when a gateway dies. A room handler that never returns does not keep the process from stopping.
    /// </summary>
    internal async Task WaitForRequestsAsync(TimeSpan limit, CancellationToken cancellationToken)
    {
        try
        {
            await _requests.WhenIdleAsync().WaitAsync(limit, cancellationToken);
        }
        catch (TimeoutException)
        {
            _log.LogWarning("The gateway stopped while the requests of {Count} connection(s) were still running. Their answers are dropped; the rooms' leases repair what the rooms were not told.", _requests.InFlight);
        }
        catch (OperationCanceledException)
        {
            // The host no longer waits for the shutdown.
        }
    }

    // ---------------------------------------------------------------- routing client requests to rooms

    private async Task HandleAsync(GatewayConnection connection, InboundRequest inbound)
    {
        // What is reported about a request is kept in the request and never in a local: a local that is still needed
        // when the room has answered would cost every request its bytes, also while nobody listens.
        (inbound as TimedInboundRequest)?.Start();
        ClientTopic topic = inbound.Topic;
        RoomAddress room = topic.Room;
        bool userChannel = topic.IsUserChannel;
        if (userChannel)
        {
            // The client names "$user/me": its own channel, keyed by its player. Every message of the channel says
            // "$user/me" again (Envelopes), so the player id never travels.
            room = UserChannel.For(connection.Player.Value);
        }

        string roomKey = room.ToString();
        if (!ClientMessage.TryParse(inbound.Payload, connection.Format, _options.MaxPayloadBytes, out ClientMessage message))
        {
            _metrics.RequestRefused(RefusalReasons.BadPayload);
            _log.LogDebug("Dropping a message from {ClientId}: the payload is not an object in {Format}, the format of its connection.", connection.ClientId, connection.Format);
            return;
        }

        // What this request has handed over for the connection, and may all still be waiting for the client when the
        // events held for a join are sent behind it.
        int sentMessages = 0;
        long sentBytes = 0;
        try
        {
            RoomReply reply;
            bool typeExists = userChannel ? _options.UserChannels : RoomTypeExists(room.Type);
            if (typeExists && inbound is TimedInboundRequest named)
            {
                named.RoomType = room.Type;
            }

            if (!typeExists)
            {
                reply = Refused(RefusalReasons.UnknownRoomType, RoomReply.Error(Wire.Codes.UnknownRoomType, $"There is no room type '{room.Type}'."));
            }
            else if (message.BadData is { } badData)
            {
                // No room is asked, whatever the request was: it would act on a message with a part missing.
                reply = Refused(RefusalReasons.BadPayload, RoomReply.Rejected(Wire.Codes.BadPayload, badData));
            }
            else if (topic.Kind == TopicKind.System && message.BadHistoryNumber)
            {
                reply = Refused(RefusalReasons.BadPayload, RoomReply.Rejected(Wire.Codes.BadPayload, "h, before and limit must be whole numbers in range."));
            }
            else if (topic.Kind == TopicKind.System)
            {
                reply = topic.Name switch
                {
                    Wire.Sys.Join => await JoinAsync(connection, room, roomKey, message),
                    Wire.Sys.Leave => await LeaveAsync(connection, room, roomKey),
                    Wire.Sys.Sync => await SyncAsync(connection, room, roomKey, message),
                    Wire.Sys.History => await HistoryAsync(connection, room, roomKey, message),
                    _ => Refused(RefusalReasons.UnknownCommand, RoomReply.Error(Wire.Codes.UnknownCommand, $"There is no system command '{topic.Name}'.")),
                };
            }
            else if (!connection.IsIn(roomKey))
            {
                reply = Refused(RefusalReasons.NotJoined, RoomReply.Error(Wire.Codes.NotJoined, "Join the room before sending commands."));
            }
            else
            {
                reply = await CallAsync(room, grain => grain.Command(new CommandRequest
                {
                    Gateway = Ref,
                    Connection = connection.Id,
                    Player = connection.Player,
                    Name = topic.Name,
                    CommandId = message.CommandId,
                    Incarnation = message.Incarnation,
                    Data = message.Data,
                }));
            }

            // A catch-up or a page of history is cut to what one message to this connection may hold, by the gateway's
            // own limit. A client that accepts less than that is known only to MqttWire, which refuses the message.
            int budget = _options.MaxOutgoingBytes - connection.InboxTopicLength;
            if (reply.Snapshot is not null && SnapshotFor(connection, roomKey, reply.Snapshot, budget) is { } snapshot)
            {
                SendToClient(connection, snapshot, roomKey);
                sentMessages++;
                sentBytes += (long)connection.InboxTopicLength + snapshot.Length;
            }

            // A reply held for a close notice is the request's answer all the same: the hold is not part of its
            // duration. One that could not be made is treated as one the client did not want: it takes the connection
            // out of the room as any other does.
            byte[]? answer = message.NoReply ? null : ReplyFor(connection, roomKey, message.CommandId, reply, budget);
            if (!HoldForNotice(connection, roomKey, topic, reply, answer) && answer is not null)
            {
                SendToClient(connection, answer, roomKey);
                sentMessages++;
                sentBytes += (long)connection.InboxTopicLength + answer.Length;
            }

            if (inbound is TimedInboundRequest answered)
            {
                answered.Outcome = Outcomes.Of(reply);
            }
        }
        finally
        {
            // Once, before the held events go out, whichever way the request ended: answered, held, or thrown.
            if (inbound is TimedInboundRequest timed)
            {
                _metrics.Request(timed.RoomType, GatewayMetrics.KindOf(topic), timed.Outcome, timed.ArrivedAt, timed.StartedAt);
            }

            // Only a join the room accepted leaves anything to do here: what the room sent the connection while the
            // join was answered goes out now, behind the snapshot those events continue from. In a finally, because
            // a join that stayed open would hold the room's events back from this connection for good.
            SendHeld(connection, roomKey, topic.Room.Type, _options.MaxOutgoingQueue - sentMessages, _options.MaxOutgoingBytes - sentBytes);
        }
    }

    /// <summary>
    /// Asks the room to let the connection in. A connection that is not in the room yet is put in the room's table
    /// before the room is asked, as one that is joining. The room may send to a member from the moment it has
    /// handled the join, which is before its answer is back here: the join of the next member, with that member's
    /// presence event, can overtake the answer. With the connection in the table, such an event is held for it,
    /// and <see cref="HandleAsync"/> sends it behind the snapshot. Were the connection put in the table only when
    /// the answer is back, the event would find nobody to go to, and the client would have to notice the gap and
    /// ask for a snapshot.
    /// </summary>
    private async Task<RoomReply> JoinAsync(GatewayConnection connection, RoomAddress room, string roomKey, ClientMessage message)
    {
        // The user channel is the framework's: it counts against neither limit, and the join creates it whatever the
        // client asked, since every player has one.
        bool userChannel = room.Type is UserChannel.RoomType;
        bool alreadyIn = connection.IsIn(roomKey);
        if (!alreadyIn && !userChannel && connection.RoomCount >= _options.MaxRoomsPerConnection)
        {
            return Refused(RefusalReasons.TooManyRooms, RoomReply.Rejected(Wire.Codes.TooManyRooms, "This connection is in too many rooms."));
        }

        // A player who has used up their creation budget can still join rooms that exist. The slot is taken before
        // the room is asked, so requests that arrive together cannot all pass, and given back below if nothing was created.
        long creationTicket = 0;
        bool reserved = !userChannel && message.Create && _creations.TryReserve(connection.Player.Value, out creationTicket);
        bool mayCreate = userChannel || reserved;

        // A connection that is in the room already gets the room's events as they come, and goes on getting them.
        RoomAttachments? joining = alreadyIn ? null : Attach(connection, roomKey, room, joining: true);
        bool joined = false;
        try
        {
            RoomReply reply = await CallAsync(room, grain => grain.Join(new JoinRequest
            {
                Gateway = Ref,
                Connection = connection.Id,
                Player = connection.Player,
                Claims = connection.Claims.Count == 0 ? null : new Dictionary<string, string>(connection.Claims),
                Create = mayCreate,
                Options = message.Options,
                Data = message.JoinData,
                Known = _sequencer.Known(roomKey),
                Incarnation = message.Incarnation,
                History = message.History,
            }));

            // Keep the slot when the room was created, and also when the call failed without an answer: the room may
            // have been created all the same.
            if (reserved && reply.Code is not (Wire.Codes.Created or Wire.Codes.Unavailable))
            {
                _creations.Release(connection.Player.Value, creationTicket);
            }

            if (reply.Status == ReplyStatus.Ok)
            {
                joined = true;

                // Into the room with the room's mark in one step, also for a connection that is in it already: a
                // close notice from before the join, still on its way, must not take it out again. Replies held from
                // before the join go out ahead of its own, and their wait no longer takes the connection out.
                RoomAttachments attachments = AttachJoined(connection, roomKey, room, BatchMark.Of(reply), out IReadOnlyList<byte[]> released);
                SendReplies(connection, released, roomKey);

                // A notice from before the join that is being sent now goes out ahead of the join's snapshot and reply,
                // so that it does not close the room the client has just joined again. Sending it does not wait.
                if (attachments.WhenTold(connection) is { } told)
                {
                    JoinWaitsForNotice?.Invoke();
                    await told;
                }

                if (connection.IsClosed)
                {
                    // The join completed after the connection ended: undo it.
                    await DropRoomAsync(connection, attachments, detach: true);
                }
            }
            else if (message.Create && !mayCreate && reply.Code == Wire.Codes.RoomNotFound)
            {
                reply = Refused(RefusalReasons.CreationLimited, RoomReply.Rejected(Wire.Codes.RateLimited, "You are creating rooms too quickly."));
            }

            return reply;
        }
        finally
        {
            if (joining is not null && !joined)
            {
                // The room did not let the connection in. Out of the table first and only then the end of the join:
                // the lease renewal must never find the connection in the table as one the room knows.
                DropRoom(connection, joining);
                connection.EndJoin();

                // A table made for this join alone would otherwise stay, empty, until the next lease renewal: one
                // for every room id a client asks for and is refused.
                RetireIfEmpty(joining);
            }
        }
    }

    private async Task<RoomReply> LeaveAsync(GatewayConnection connection, RoomAddress room, string roomKey)
    {
        if (!connection.TryGetRoom(roomKey, out RoomAttachments? attachments))
        {
            return RoomReply.Ok(Wire.Codes.Left);
        }

        DropRoom(connection, attachments);
        return await CallAsync(room, grain => grain.Leave(new LeaveRequest { Gateway = Id, Connection = connection.Id, Player = connection.Player }));
    }

    private async Task<RoomReply> SyncAsync(GatewayConnection connection, RoomAddress room, string roomKey, ClientMessage message)
    {
        if (!connection.IsIn(roomKey))
        {
            return Refused(RefusalReasons.NotJoined, RoomReply.Error(Wire.Codes.NotJoined, "Join the room first."));
        }

        return await CallAsync(room, grain => grain.Sync(new SyncRequest
        {
            Gateway = Ref,
            Connection = connection.Id,
            Player = connection.Player,
            Incarnation = message.Incarnation,
            Epoch = message.Epoch,
            Seq = message.Seq,
            Known = _sequencer.Known(roomKey),
            History = message.History,
        }));
    }

    /// <summary>A page of the room's kept events. A read: the room changes nothing and the connection's state stays as it is.</summary>
    private async Task<RoomReply> HistoryAsync(GatewayConnection connection, RoomAddress room, string roomKey, ClientMessage message)
    {
        if (!connection.IsIn(roomKey))
        {
            return Refused(RefusalReasons.NotJoined, RoomReply.Error(Wire.Codes.NotJoined, "Join the room first."));
        }

        return await CallAsync(room, grain => grain.History(new HistoryRequest
        {
            Player = connection.Player,
            Incarnation = message.Incarnation,
            Before = message.Before,
            Limit = message.Limit,
        }));
    }

    /// <summary>Counts the batches of a room that the sequencer dropped in one step.</summary>
    /// <param name="room">The room's address as <c>type/id</c>. Only its type is reported, never the id.</param>
    /// <param name="batches">How many were dropped.</param>
    private void CountDropped(string room, int batches)
    {
        if (!_metrics.CountsDroppedBatches)
        {
            return;
        }

        // The table of a room with connections here has the type at hand. Without one it is cut out of the address:
        // the batch comes from the room, so its type exists.
        if (_directory.TryGetValue(room, out RoomAttachments? attachments))
        {
            _metrics.BatchesDropped(attachments.Address.Type, batches);
            return;
        }

        int slash = room.IndexOf('/', StringComparison.Ordinal);
        _metrics.BatchesDropped(slash > 0 ? room[..slash] : RoomMetrics.Other, batches);
    }

    /// <summary>Counts a request the gateway refuses by a rule of its own, and gives the reply that says so.</summary>
    private RoomReply Refused(string reason, RoomReply reply)
    {
        _metrics.RequestRefused(reason);
        return reply;
    }

    private async Task<RoomReply> CallAsync(RoomAddress room, Func<IRoomGrain, Task<RoomReply>> call)
    {
        try
        {
            return await call(_grains.GetGrain<IRoomGrain>(room.ToGrainId()));
        }
        catch (Exception ex)
        {
            _log.LogWarning(_logIds.Exception(ex, room), "A call to room {RoomType}/{Room} failed.", room.Type, _logIds.Room(room));
            return RoomReply.Error(Wire.Codes.Unavailable, "The room is temporarily unavailable.");
        }
    }

    /// <summary>
    /// True when the room answered a command, a sync or a page of history as if the connection were out of it: the
    /// room is gone, or the player is no longer a member. A join and a leave take care of the room's table themselves.
    /// </summary>
    private static bool SaysOutOfRoom(ClientTopic topic, RoomReply reply) =>
        reply.Status == ReplyStatus.Error
        && reply.Code is Wire.Codes.RoomNotFound or Wire.Codes.NotMember
        && (topic.Kind != TopicKind.System || topic.Name is Wire.Sys.Sync or Wire.Sys.History);

    /// <summary>
    /// Holds a reply that says the connection is out of the room until the room's own close notice has gone out ahead
    /// of it, for at most <see cref="NoticeWait"/>; the connection stays in the room's table meanwhile, so the notice
    /// still finds it. A <c>not-joined</c> reply, which the gateway gives when the notice has taken the connection out
    /// already, is held only while that notice is being sent. The connection's other requests go on: nothing here waits.
    /// </summary>
    /// <param name="connection">The connection that made the request.</param>
    /// <param name="roomKey">The room's address as <c>type/id</c>.</param>
    /// <param name="topic">What the request was.</param>
    /// <param name="reply">What it was answered.</param>
    /// <param name="answer">The reply as it goes to the client, or null when the client wants none.</param>
    /// <returns>False when the caller sends the reply now: see <see cref="RoomAttachments.TryHoldReply"/>.</returns>
    private bool HoldForNotice(GatewayConnection connection, string roomKey, ClientTopic topic, RoomReply reply, byte[]? answer)
    {
        bool outOfRoom = SaysOutOfRoom(topic, reply);
        if (!outOfRoom && reply.Code != Wire.Codes.NotJoined)
        {
            return false;
        }

        // A notice being sent has taken the room out of the connection's list already; the table stays in the
        // directory until the notice is over.
        if (!connection.TryGetRoom(roomKey, out RoomAttachments? attachments) && !_directory.TryGetValue(roomKey, out attachments))
        {
            return false;
        }

        if (!attachments.TryHoldReply(connection, answer, outOfRoom, out RoomAttachments.HeldReplies? started))
        {
            return false;
        }

        if (started is not null)
        {
            _ = EndHoldAsync(connection, attachments, started);
        }

        return true;
    }

    /// <summary>Test hook: called when a join the room accepted waits for a close notice from before it to go out.</summary>
    internal Action? JoinWaitsForNotice { get; set; }

    private async Task EndHoldAsync(GatewayConnection connection, RoomAttachments attachments, RoomAttachments.HeldReplies hold)
    {
        try
        {
            await NoticeWait();
            SendReplies(connection, attachments.EndHold(connection, hold), attachments.Key);
        }
        catch (Exception ex)
        {
            _log.LogError(_logIds.Exception(ex, attachments.Address), "Could not send the replies held for the close notice of room {RoomType}/{Room}.",
                attachments.Address.Type, _logIds.Room(attachments.Address));
        }
    }

    private void SendReplies(GatewayConnection connection, IReadOnlyList<byte[]> replies, string room)
    {
        foreach (byte[] reply in replies)
        {
            SendToClient(connection, reply, room);
        }
    }

    /// <summary>Answers a request the gateway refused itself, when the client gave a command id and wants a reply.</summary>
    private void ReplyWithoutRoom(GatewayConnection connection, ClientTopic topic, string? commandId, RoomReply reply)
    {
        if (commandId is null)
        {
            return;
        }

        string roomKey = topic.Room.ToString();
        SendToClient(connection, Envelopes.Reply(roomKey, commandId, reply, connection.Format), roomKey);
    }

    /// <summary>
    /// Makes a reply in the connection's format, or gives null, with an error logged, when the room's result cannot be
    /// put into it: the room's serializer wrote what is not JSON, or a number no double holds, and the connection is in
    /// MessagePack. The command has been done. The client gets no reply, as when one is lost on the way, and sends the
    /// request again with the same command id; the room answers with the recorded outcome and does nothing twice; and
    /// in the end the client reports the outcome as unknown, which is what is true for it. An error in the reply's
    /// place would say that the command had failed. A page of history is made without the events that cannot be put into
    /// the format, with an error logged.
    /// </summary>
    private byte[]? ReplyFor(GatewayConnection connection, string roomKey, string? commandId, RoomReply reply, int budget)
    {
        try
        {
            byte[] message = Envelopes.Reply(roomKey, commandId, reply, connection.Format, budget, out UnconvertibleEvents leftOut);
            LogLeftOut(leftOut, Wire.Types.Reply, roomKey);
            return message;
        }
        catch (JsonException ex)
        {
            LogUnconvertible(ex, Wire.Types.Reply, roomKey);
            return null;
        }
    }

    /// <summary>
    /// Makes a snapshot in the connection's format, or gives null, with an error logged, when the room's view cannot
    /// be put into it: see <see cref="ReplyFor"/>. For the client the snapshot is lost: the reply names it all the same,
    /// and the client asks for another with a sync. When it is an event of the catch-up that cannot be, the snapshot is
    /// made without that one and the older ones, with an error logged.
    /// </summary>
    private byte[]? SnapshotFor(GatewayConnection connection, string roomKey, SnapshotData snapshot, int budget = int.MaxValue)
    {
        try
        {
            byte[] message = Envelopes.Snapshot(roomKey, snapshot, connection.Format, budget, out UnconvertibleEvents leftOut);
            LogLeftOut(leftOut, Wire.Types.Snapshot, roomKey);
            return message;
        }
        catch (JsonException ex)
        {
            LogUnconvertible(ex, Wire.Types.Snapshot, roomKey);
            return null;
        }
    }

    /// <summary>What the room's serializer wrote is JSON's to carry and not MessagePack's. The app has to change it, and this says where.</summary>
    private void LogUnconvertible(JsonException exception, string type, string room) =>
        _log.LogError(
            _logIds.Exception(exception, room),
            "A message of type {Type} from room {RoomType}/{Room} was not sent to the connections that use MessagePack: the room's serializer wrote a payload that is not valid JSON, or that MessagePack cannot carry.",
            type, LogIds.TypeOf(room), _logIds.Room(room));

    /// <summary>
    /// Says which kept event a message had to go without. Nothing is logged when there was none. It stays in the room's
    /// history, so this comes again for each client that asks for it.
    /// </summary>
    private void LogLeftOut(UnconvertibleEvents leftOut, string type, string room)
    {
        if (leftOut.Count > 0)
        {
            _log.LogError(
                _logIds.Exception(leftOut.Exception, room),
                "A message of type {Type} from room {RoomType}/{Room} was sent to a connection that uses MessagePack without {Count} of its kept events: the room's serializer wrote a payload for the event {Event} at history position {History} that is not valid JSON, or that MessagePack cannot carry.",
                type, LogIds.TypeOf(room), _logIds.Room(room), leftOut.Count, leftOut.Newest.Type, leftOut.Newest.History);
        }
    }

    private bool RoomTypeExists(string roomType)
    {
        if (_knownRoomTypes.ContainsKey(roomType))
        {
            return true;
        }

        GrainType grainType = RoomAddress.GrainTypeFor(roomType);
        foreach (GrainManifest manifest in _manifest.Current.AllGrainManifests)
        {
            if (!manifest.Grains.ContainsKey(grainType))
            {
                continue;
            }

            _knownRoomTypes[roomType] = true;
            return true;
        }

        return false;
    }

    // ---------------------------------------------------------------- delivery from rooms

    /// <summary>Called by room grains (one-way). Batches are put back in order, then published to the inboxes they name.</summary>
    public Task Deliver(DeliveryBatch batch)
    {
        _sequencer.Accept(batch);
        return Task.CompletedTask;
    }

    /// <summary>
    /// Hands every event of a batch to the connections it names. Nothing here waits: MqttWire takes a message or
    /// says why not, so one member that has stopped reading never holds up the others.
    /// </summary>
    private Task PublishBatchAsync(DeliveryBatch batch)
    {
        try
        {
            // The room's own table says which of this gateway's connections are in it: no lookup across all connections.
            if (!_directory.TryGetValue(batch.Room, out RoomAttachments? attachments))
            {
                return Task.CompletedTask;
            }

            ConcurrentDictionary<string, GatewayConnection> members = attachments.Connections;
            foreach (DeliveryItem item in batch.Items)
            {
                if (!item.Sequenced)
                {
                    byte[]? jsonNotice = null;
                    byte[]? messagePackNotice = null;
                    bool messagePackFailed = false;
                    int noticeCopies = 0;
                    foreach (DeliveryTarget target in item.Targets)
                    {
                        // A notice has no sequence number to place it behind the join's snapshot by. One that
                        // arrives while the room is asked is not held for the join and the connection stays,
                        // as when it was not in the table yet: a client whose room is gone, or that the room put
                        // out again at once, is told by the next lease renewal.
                        if (!TryGetMember(members, target, out GatewayConnection? connection) || connection.IsJoining(attachments))
                        {
                            continue;
                        }

                        // Null when it cannot be put into the connection's format. A close notice still takes the
                        // connection out of the room then, and lets go the replies that wait for it, as when the
                        // notice is lost on the way: the client hears "not-joined" to its next request.
                        byte[]? notice = NoticeFor(connection, batch, item, ref jsonNotice, ref messagePackNotice, ref messagePackFailed);
                        if (item.Type != Wire.Types.Closed)
                        {
                            if (notice is not null && SendToConnection(connection, notice, batch.Room))
                            {
                                noticeCopies++;
                            }

                            continue;
                        }

                        // Out of the room first, and sent only by the path that took it out: a lease renewal's
                        // own close notice for the connection may be due at the same moment (CloseUntoldAsync).
                        if (!attachments.TryTakeForNotice(connection, batch))
                        {
                            continue;
                        }

                        try
                        {
                            if (notice is not null && SendToConnection(connection, notice, batch.Room))
                            {
                                noticeCopies++;
                            }
                        }
                        finally
                        {
                            // Replies held for this notice go out behind it, with any that come while they are sent;
                            // then a join waiting behind the notice goes on, so the notice must end whatever happens.
                            bool told;
                            do
                            {
                                IReadOnlyList<byte[]> replies = attachments.TakeTold(connection, out told);
                                try
                                {
                                    SendReplies(connection, replies, batch.Room);
                                }
                                catch (Exception ex)
                                {
                                    _log.LogError(_logIds.Exception(ex, batch.Room), "Could not send the replies held behind the close notice of room {RoomType}/{Room}.",
                                        LogIds.TypeOf(batch.Room), _logIds.Room(batch.Room));
                                }
                            }
                            while (!told);
                        }
                    }

                    _metrics.Delivered(attachments.Address.Type, noticeCopies);
                    continue;
                }

                _metrics.Delivered(attachments.Address.Type, PublishEvent(batch, item, attachments));
            }

            attachments.Published(batch);
        }
        catch (Exception ex)
        {
            _log.LogError(_logIds.Exception(ex, batch.Room), "Could not deliver a batch from room {RoomType}/{Room}.", LogIds.TypeOf(batch.Room),
                _logIds.Room(batch.Room));
        }

        return Task.CompletedTask;
    }

    /// <summary>
    /// Sends an event to the connections it names. Each format's template is made for the first connection that needs
    /// it, so a room whose members here all have the same format pays for that one only.
    /// </summary>
    /// <returns>How many copies MqttWire took.</returns>
    private int PublishEvent(DeliveryBatch batch, DeliveryItem item, RoomAttachments attachments)
    {
        EventTemplate json = default;
        EventTemplate messagePack = default;
        bool messagePackFailed = false;
        int copies = 0;
        foreach (DeliveryTarget target in item.Targets)
        {
            if (!TryGetMember(attachments.Connections, target, out GatewayConnection? connection))
            {
                continue;
            }

            if (connection.Format == WireFormat.Json)
            {
                if (!json.IsMade)
                {
                    json = new EventTemplate(batch, item, WireFormat.Json);
                }

                copies += SendEvent(connection, json, target.Seq, attachments);
                continue;
            }

            if (!messagePack.IsMade && !messagePackFailed)
            {
                try
                {
                    messagePack = new EventTemplate(batch, item, WireFormat.MessagePack);
                }
                catch (JsonException ex)
                {
                    // The loss of these connections only, and of this event only: each sees a gap in its sequence and
                    // asks for a snapshot, as after any lost event.
                    messagePackFailed = true;
                    LogUnconvertible(ex, item.Type, batch.Room);
                }
            }

            if (messagePack.IsMade)
            {
                copies += SendEvent(connection, messagePack, target.Seq, attachments);
            }
        }

        return copies;
    }

    /// <summary>
    /// The notice in the connection's format, made for the first connection that needs it and kept in the caller's
    /// variables for the next. Null when the room's payload cannot be put into the format, which is logged once.
    /// </summary>
    private byte[]? NoticeFor(GatewayConnection connection, DeliveryBatch batch, DeliveryItem item, ref byte[]? json, ref byte[]? messagePack, ref bool messagePackFailed)
    {
        if (connection.Format == WireFormat.Json)
        {
            return json ??= Envelopes.Notice(batch, item, WireFormat.Json);
        }

        if (messagePack is null && !messagePackFailed)
        {
            try
            {
                messagePack = Envelopes.Notice(batch, item, WireFormat.MessagePack);
            }
            catch (JsonException ex)
            {
                messagePackFailed = true;
                LogUnconvertible(ex, item.Type, batch.Room);
            }
        }

        return messagePack;
    }

    /// <summary>
    /// Finds the connection a delivery is for: the one in the room's table with the target's client id and its
    /// generation. A client id passes to a newer connection of the same tab, and to another player once its
    /// connection has ended, and such a connection is in the table from the moment it asks to join. What the room
    /// sent the connection before it, a private event included, is not for the one that has the id now.
    /// </summary>
    /// <returns>False when the table has no connection with the client id, or has another generation of it: the delivery is dropped.</returns>
    private static bool TryGetMember(ConcurrentDictionary<string, GatewayConnection> members, in DeliveryTarget target, [NotNullWhen(true)] out GatewayConnection? connection) =>
        members.TryGetValue(target.ClientId, out connection) && connection.Generation == target.Generation;

    /// <summary>Test hook: return false to drop a message before it is sent (simulates loss).</summary>
    internal Func<string, byte[], bool>? OutboundFilter { get; set; }

    /// <summary>
    /// Sends a reply or a snapshot. These are addressed by client id: when the connection the request came from has
    /// ended, the same player's new connection with that client id gets the answer if it has subscribed and has the
    /// format the answer was made in; otherwise the answer is dropped, and the client's re-sent request gets the
    /// recorded outcome.
    /// </summary>
    private void SendToClient(GatewayConnection connection, byte[] payload, string room)
    {
        if (OutboundFilter is { } filter && !filter(connection.ClientId, payload))
        {
            return;
        }

        // The connection that asked is nearly always still open, and reaching it takes no lock of the server.
        // A client id is kept from other players only while its connection is open. Once that has ended, another
        // player may hold the id, and the answer was made for the player who asked: nobody else gets it.
        if (!TrySend(connection, payload, room, out _)
            && _server.TryGetConnection(connection.ClientId, out MqttWireConnection? current)
            && current.State is GatewayConnection replacement
            && !ReferenceEquals(replacement, connection)
            && string.Equals(replacement.Player.Value, connection.Player.Value, StringComparison.Ordinal)
            && replacement.Format == connection.Format)
        {
            TrySend(replacement, payload, room, out _);
        }
    }

    /// <summary>
    /// Sends one member its copy of an event. An event that is over the gateway's limit is not copied first:
    /// MqttWire would refuse every copy, one for each member, after it was made. What the member sees is the same
    /// as when MqttWire refuses: its connection is closed with 0x95, and an error is logged. A copy that fits the
    /// gateway's limit and not the client's own is still refused by MqttWire, which knows what the client accepts.
    /// <para>
    /// The copy of a member whose join is still being answered is the join's to decide on, from its length and
    /// before anything else: held, and sent behind the join's snapshot (<see cref="SendHeld"/>), or dropped at the
    /// join's bound without being made. That goes for an event over the gateway's limit too. It is over the join's
    /// bound, so it is dropped with the rest of the join, and the connection, which may be in other rooms and has
    /// not had its snapshot yet, stays open. For every other member the join costs one read.
    /// </para>
    /// </summary>
    /// <returns>1 when MqttWire took the copy; 0 when it was held for the join, dropped, or not taken. A held copy is counted when it is sent.</returns>
    private int SendEvent(GatewayConnection connection, in EventTemplate template, long seq, RoomAttachments attachments)
    {
        string room = attachments.Key;
        int length = template.Length(seq);
        if (connection.IsJoining(attachments))
        {
            HoldDecision decision = connection.ReserveHeld(attachments, length, _maxHeldMessages, _maxHeldBytes);
            if (decision == HoldDecision.Drop)
            {
                return 0;
            }

            if (decision == HoldDecision.Hold)
            {
                byte[] held = template.Render(seq);
                if (!connection.TryAddHeld(attachments, held))
                {
                    // The join ended in between and has sent all it held: this one follows. It is within the
                    // gateway's limit, as nothing over a quarter of that limit is held.
                    return SendToConnection(connection, held, room) ? 1 : 0;
                }

                return 0;
            }
        }

        if ((long)connection.InboxTopicLength + length <= _options.MaxOutgoingBytes)
        {
            return SendToConnection(connection, template.Render(seq), room) ? 1 : 0;
        }

        // As when a message is sent: a connection that has not subscribed to its inbox gets nothing and stays.
        if (connection.Transport is { } transport && !connection.IsClosed && connection.TryGetInbox(out _, out _))
        {
            transport.Close(MqttReasonCode.PacketTooLarge);
            LogTooLarge(connection, length, room);
        }

        return 0;
    }

    /// <summary>
    /// Ends the connection's join, if it has one, by sending what was held for it, oldest first. Events that arrive
    /// while these are sent are still held, and the next round sends them, so the order the room gave them is kept.
    /// The join ends in the round that finds nothing; from then on delivery sends to the connection itself.
    /// <para>
    /// A message that would pass <see cref="GrainWireGatewayOptions.MaxOutgoingQueue"/> or
    /// <see cref="GrainWireGatewayOptions.MaxOutgoingBytes"/> disconnects the client it is for, and what is sent
    /// here goes out at once, behind a snapshot that may still be waiting whole. So the held events are sent only
    /// as far as they fit in those limits together with the join's snapshot and reply; the first that does not
    /// fit and every later one of the join are dropped, and the client catches up with a sync. What else waits for
    /// the connection, from its other rooms, is known to MqttWire only: a client that far behind is disconnected
    /// by the next message for it, held or not.
    /// </para>
    /// </summary>
    /// <param name="connection">The connection whose request has been answered.</param>
    /// <param name="room">The room's address as <c>type/id</c>.</param>
    /// <param name="roomType">The room's type. It exists when anything is held: the room has answered a join.</param>
    /// <param name="messagesLeft">The messages the connection's limit leaves after what the request sent.</param>
    /// <param name="bytesLeft">The bytes the connection's limit leaves after what the request sent.</param>
    private void SendHeld(GatewayConnection connection, string room, string roomType, int messagesLeft, long bytesLeft)
    {
        while (connection.TakeHeld(ref messagesLeft, ref bytesLeft) is { } held)
        {
            // One measurement for each round, with the copies MqttWire took.
            int copies = 0;
            foreach (byte[] payload in held)
            {
                if (SendToConnection(connection, payload, room))
                {
                    copies++;
                }
            }

            _metrics.Delivered(roomType, copies);
        }
    }

    /// <summary>Sends a room's event or notice to one connection the room's table names.</summary>
    /// <returns>True when MqttWire took a copy for the connection: a delivery to count.</returns>
    private bool SendToConnection(GatewayConnection connection, byte[] payload, string room)
    {
        if (OutboundFilter is { } filter && !filter(connection.ClientId, payload))
        {
            return false;
        }

        TrySend(connection, payload, room, out bool taken);
        return taken;
    }

    /// <summary>
    /// Hands a message to MqttWire for a connection's inbox, at the QoS the inbox was granted. It returns at once.
    /// A connection that has not subscribed to its inbox gets nothing.
    /// </summary>
    /// <param name="connection">The connection.</param>
    /// <param name="payload">The message.</param>
    /// <param name="room">The room's address as <c>type/id</c>, for the log.</param>
    /// <param name="taken">True when MqttWire took a copy of the message for the connection, which is not what the result says.</param>
    /// <returns>False when the connection is no longer open, so that a reply can go to its replacement.</returns>
    private bool TrySend(GatewayConnection connection, byte[] payload, string room, out bool taken)
    {
        taken = false;
        if (connection.Transport is not { } transport)
        {
            return false;
        }

        if (!connection.TryGetInbox(out MqttTopic inbox, out MqttQoS qos))
        {
            return !connection.IsClosed;
        }

        switch (transport.TrySend(inbox, payload, qos))
        {
            case MqttSendResult.NotOpen:
            // The connection could not keep up, by its own limits or by the gateway's total, and is being closed with
            // 0x97: as for one that has ended, a reply goes to the player's next connection with the client id.
            case MqttSendResult.Evicted:
                return false;
            case MqttSendResult.TooLarge:
                // MqttWire closes the connection (0x95).
                LogTooLarge(connection, payload.Length, room);
                return true;
            default:
                taken = true;
                return true;
        }
    }

    /// <summary>A room whose messages outgrow the limit must fail visibly: its members are disconnected, and this says why.</summary>
    private void LogTooLarge(GatewayConnection connection, int bytes, string room) =>
        _log.LogError(
            "A message of {Bytes} bytes from room {RoomType}/{Room} was not sent to {ClientId}, and the connection was closed: it is larger than MaxOutgoingBytes ({Limit} bytes) or than the client accepts.",
            bytes, LogIds.TypeOf(room), _logIds.Room(room), connection.ClientId, _options.MaxOutgoingBytes);

    // ---------------------------------------------------------------- leases and clean-up

    private GatewayRef Ref
    {
        get
        {
            if (field is not null)
            {
                return field;
            }

            lock (_refGate)
            {
                return field ??= new GatewayRef { Id = Id, Observer = _grains.CreateObjectReference<IGatewayObserver>(this) };
            }
        }
    }

    /// <summary>
    /// Renews this gateway's lease with every room it holds connections in. This refreshes the observer reference,
    /// proves the gateway is alive, and re-attaches connections to rooms that were re-activated on another silo.
    /// </summary>
    public async Task RenewLeasesAsync(CancellationToken cancellationToken)
    {
        // Disconnects a room could not be told about earlier are retried on their own, not awaited here: a room that
        // is slow or unreachable must not hold up the renewals of healthy rooms past their lease timeout.
        _ = _detachRetries.Start(cancellationToken);

        _sequencer.Prune(TimeSpan.FromMinutes(10));
        _creations.Sweep();
        List<RoomAttachments> rooms = [];
        foreach (KeyValuePair<string, RoomAttachments> entry in _directory)
        {
            // Retiring an empty table and removing it are safe against a join at the same moment: see Attach.
            if (entry.Value.TryRetire())
            {
                _directory.TryRemove(entry);
            }
            else
            {
                rooms.Add(entry.Value);
            }
        }

        await Parallel.ForEachAsync(rooms, new ParallelOptions { MaxDegreeOfParallelism = 32, CancellationToken = cancellationToken }, async (attachments, token) => await RenewRoomAsync(attachments, token));
    }

    /// <summary>Test hook: the wait for a close notice that a lease renewal, or the reply to a request, may have overtaken.</summary>
    internal Func<Task> NoticeWait { get; set; } = static () => Task.Delay(s_noticeWait);

    private async Task RenewRoomAsync(RoomAttachments attachments, CancellationToken cancellationToken)
    {
        // A connection whose join is still with the room is not the room's yet. Listed, a new member would be
        // answered as "not a member" and closed here while the room lets it in.
        List<GatewayConnection> listed = new(attachments.Connections.Count);
        foreach (KeyValuePair<string, GatewayConnection> entry in attachments.Connections)
        {
            if (!entry.Value.IsJoining(attachments))
            {
                listed.Add(entry.Value);
            }
        }

        if (listed.Count == 0)
        {
            return;
        }

        string roomKey = attachments.Key;
        RenewReply reply;
        try
        {
            reply = await _grains.GetGrain<IRoomGrain>(attachments.Address.ToGrainId()).Renew(new RenewRequest
            {
                Gateway = Ref,
                Connections = listed.ConvertAll(c => new RenewEntry { Connection = c.Id, Player = c.Player }),
                Known = _sequencer.Known(roomKey),
            }).WaitAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // The gateway is stopping. A room that does not answer must not hold the stop up; its lease runs out.
            return;
        }
        catch (Exception ex)
        {
            _log.LogWarning(_logIds.Exception(ex, attachments.Address), "Could not renew the lease with room {RoomType}/{Room}; trying again on the next round.",
                attachments.Address.Type, _logIds.Room(attachments.Address));
            return;
        }

        try
        {
            if (!reply.RoomExists)
            {
                CloseUnlessTold(listed, attachments, Wire.ClosedReasons.Lost);
                return;
            }

            // Called with none too, so that a renewal that finds everyone in the room ends a wait for those who were
            // not. The list the request was made from is free by now, and is reused for the few that are not.
            ConcurrentDictionary<string, GatewayConnection> members = attachments.Connections;
            IReadOnlyCollection<GatewayConnection> gone = [];
            if (reply.NotMembers.Count > 0)
            {
                listed.Clear();
                foreach (ConnectionId notMember in reply.NotMembers)
                {
                    if (members.TryGetValue(notMember.ClientId, out GatewayConnection? connection) && connection.Generation == notMember.Generation)
                    {
                        listed.Add(connection);
                    }
                }

                gone = listed;
            }

            CloseUnlessTold(gone, attachments, Wire.ClosedReasons.Removed);

            foreach (ConnectionSnapshot snapshot in reply.Snapshots)
            {
                if (members.TryGetValue(snapshot.Connection.ClientId, out GatewayConnection? connection)
                    && connection.Generation == snapshot.Connection.Generation
                    && SnapshotFor(connection, roomKey, snapshot.Snapshot) is { } message)
                {
                    SendToConnection(connection, message, roomKey);
                }
            }
        }
        catch (Exception ex)
        {
            _log.LogError(_logIds.Exception(ex, attachments.Address), "Could not apply the lease renewal of room {RoomType}/{Room}.",
                attachments.Address.Type, _logIds.Room(attachments.Address));
        }
    }

    /// <summary>
    /// Closes the room for connections that a lease renewal found out of it, unless the room's own notice does so
    /// first. A room that kicks a member or closes sends a notice with the reason and the message in a one-way batch,
    /// and the answer to a renewal it handles afterwards can overtake that batch. The renewal knows neither, so it
    /// speaks only for a notice that has not come within <see cref="NoticeWait"/>: one that was lost, or that was
    /// never sent because the room's server failed.
    /// </summary>
    /// <param name="gone">Every connection the renewal found out of the room; empty when it found none.</param>
    /// <param name="attachments">The room's table.</param>
    /// <param name="reason">What to tell a connection the room's notice does not reach.</param>
    private void CloseUnlessTold(IReadOnlyCollection<GatewayConnection> gone, RoomAttachments attachments, string reason)
    {
        if (attachments.AwaitNotices(gone))
        {
            // Not awaited: the renewals of other rooms must not be held up by it. One wait per room at most.
            _ = CloseUntoldAsync(attachments, reason);
        }
    }

    private async Task CloseUntoldAsync(RoomAttachments attachments, string reason)
    {
        try
        {
            await NoticeWait();

            // The same bytes for each of a format, made only when someone is left to tell.
            byte[]? json = null;
            byte[]? messagePack = null;
            int copies = 0;
            foreach (GatewayConnection connection in attachments.TakeUntold())
            {
                byte[] notice = connection.Format == WireFormat.MessagePack
                    ? messagePack ??= Envelopes.Closed(attachments.Key, null, reason, null, WireFormat.MessagePack)
                    : json ??= Envelopes.Closed(attachments.Key, null, reason, null, WireFormat.Json);
                if (SendToConnection(connection, notice, attachments.Key))
                {
                    copies++;
                }
            }

            _metrics.Delivered(attachments.Address.Type, copies);
        }
        catch (Exception ex)
        {
            _log.LogError(_logIds.Exception(ex, attachments.Address), "Could not close room {RoomType}/{Room} for the connections that are no longer in it.",
                attachments.Address.Type, _logIds.Room(attachments.Address));
        }
    }

    /// <summary>
    /// Puts a connection in a room's table, and the table in the connection's list. The lease renewal removes a
    /// table that is empty; a table it has retired takes no connection, so a join at that moment starts a new one
    /// instead of landing in a table nobody reads.
    /// </summary>
    /// <param name="connection">The connection.</param>
    /// <param name="roomKey">The room's address as <c>type/id</c>.</param>
    /// <param name="room">The room's address.</param>
    /// <param name="joining">True when the room has not answered the connection's join yet: see <see cref="RoomAttachments.TryAdd"/>.</param>
    private RoomAttachments Attach(GatewayConnection connection, string roomKey, RoomAddress room, bool joining = false)
    {
        while (true)
        {
            RoomAttachments attachments = _directory.GetOrAdd(roomKey, static (key, address) => new RoomAttachments(key, address), room);
            if (attachments.TryAdd(connection, joining))
            {
                return attachments;
            }

            _directory.TryRemove(new KeyValuePair<string, RoomAttachments>(roomKey, attachments));
        }
    }

    /// <summary>
    /// Puts a connection the room has let in into the room's table, as <see cref="Attach"/> does, and ends a hold on
    /// its replies from before in the same step: see <see cref="RoomAttachments.TryAddJoined"/>.
    /// </summary>
    private RoomAttachments AttachJoined(GatewayConnection connection, string roomKey, RoomAddress room, BatchMark? joinedAfter, out IReadOnlyList<byte[]> released)
    {
        while (true)
        {
            RoomAttachments attachments = _directory.GetOrAdd(roomKey, static (key, address) => new RoomAttachments(key, address), room);
            if (attachments.TryAddJoined(connection, joinedAfter, out released))
            {
                return attachments;
            }

            _directory.TryRemove(new KeyValuePair<string, RoomAttachments>(roomKey, attachments));
        }
    }

    /// <summary>
    /// Takes a room's table out of the directory if it holds no connection, as the lease renewal does. Retiring
    /// comes first and only that very table is removed, so a join at the same moment is kept: it either finds the
    /// table in use, or finds it retired and starts a new one (see <see cref="Attach"/>).
    /// </summary>
    private void RetireIfEmpty(RoomAttachments attachments)
    {
        if (attachments.TryRetire())
        {
            _directory.TryRemove(new KeyValuePair<string, RoomAttachments>(attachments.Key, attachments));
        }
    }

    /// <summary>True when the gateway keeps a table of connections for the room. For the tests.</summary>
    internal bool HoldsRoom(string roomKey) => _directory.ContainsKey(roomKey);

    /// <summary>Takes a connection out of a room, in the room's table and in the connection's list as one step.</summary>
    private static void DropRoom(GatewayConnection connection, RoomAttachments attachments) => attachments.Remove(connection);

    private async Task DropRoomAsync(GatewayConnection connection, RoomAttachments attachments, bool detach)
    {
        DropRoom(connection, attachments);
        if (detach)
        {
            await DetachAsync(attachments.Address, connection.Id);
        }
    }

    /// <summary>
    /// Detaches a connection that ended from every room it was in. The request pump calls it once, after the last
    /// request the connection had accepted, so a join cannot attach the connection after it was detached.
    /// </summary>
    private async Task CleanUpAsync(GatewayConnection connection)
    {
        foreach (RoomAttachments attachments in connection.Rooms())
        {
            await DropRoomAsync(connection, attachments, detach: true);
        }
    }

    private async Task DetachAsync(RoomAddress room, ConnectionId connection)
    {
        try
        {
            await SendDetachAsync(room, connection);
        }
        catch (Exception ex)
        {
            // Keep it and try again later, otherwise the room would show this player as online forever.
            // Checked first: while a silo is down every detach fails, and the room's name is not worked out for a level
            // nobody writes.
            if (_log.IsEnabled(LogLevel.Debug))
            {
                _log.LogDebug(_logIds.Exception(ex, room), "Could not tell room {RoomType}/{Room} about a disconnect; will retry.", room.Type,
                    _logIds.Room(room));
            }

            _detachRetries.Add(room, connection);
        }
    }

    private Task SendDetachAsync(RoomAddress room, ConnectionId connection) =>
        _grains.GetGrain<IRoomGrain>(room.ToGrainId()).Detach(new DetachRequest { Gateway = Id, Connections = [connection] });

    [GeneratedRegex("^[A-Za-z0-9_-]{16,128}$")]
    private static partial Regex ClientIdRegex();
}
