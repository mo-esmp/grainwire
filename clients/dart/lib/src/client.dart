import 'dart:async';
import 'dart:convert';
import 'dart:math';
import 'dart:typed_data';

import 'clock.dart';
import 'errors.dart';
import 'handlers.dart';
import 'model.dart';
import 'ordering.dart';
import 'protocol.dart';
import 'settings.dart';
import 'tab_id.dart' if (dart.library.js_interop) 'tab_id_web.dart';
import 'transport/mqtt_transport.dart';
import 'transport/transport.dart';

part 'room.dart';
part 'user_channel.dart';

/// "cleanup" is the leave that follows a join of unknown outcome; it is over once the room is joined anew.
enum _RequestKind { join, sync, leave, cleanup, command }

/// A request that waits for its reply.
final class _Pending {
  _Pending({
    required this.cmd,
    required this.kind,
    required this.roomKey,
    required this.topic,
    required this.payload,
    required this.deadline,
    required this.lastSentAt,
  });

  final String cmd;
  final _RequestKind kind;
  final String roomKey;
  final String topic;
  final String payload;
  final int deadline;
  final Completer<ReplyMessage> outcome = Completer();
  int lastSentAt;

  /// True once the request was handed to a connection: the server may have it, whatever happened to that connection.
  bool mayHaveArrived = false;

  /// The connection the request was last sent on. Null when it was not sent, or when the gateway said that it did nothing
  /// with it: it is then to be sent as soon as its room is joined.
  TransportConnection? sentOn;
}

/// MQTT 5's "maximum connect time": the reason code the gateway closes a connection with when its token expires.
const _tokenExpired = 0xa0;

/// The longest the gateway allows.
const _keepAlive = Duration(seconds: 60);

/// The most commands that may wait for a reply at the same time.
const _maxPendingCommands = 1000;

/// The most messages of the app that wait for a slow connection. The client's own, a join say, have as many places again,
/// so that the app cannot take all of them.
const _maxUnsent = 1000;

/// A timer this late (in milliseconds) means that the app was suspended or the device slept.
const _suspended = 5000;

/// How long the server may take to answer when the connection is checked after a time away, and how long an attempt to
/// connect may last before `resume()` gives it up for a new one.
const _checkTimeout = Duration(seconds: 3);

const _pingFailed = ConnectException('The server did not answer.');

final _namePattern = RegExp(r'^[A-Za-z0-9_.~-]{1,128}$');

final _random = Random.secure();

/// A client with a connection to a GrainWire gateway. Get one with [connect].
///
/// Everything runs on the isolate that made the client, and handlers are called directly when a message arrives. A
/// handler that throws does not stop the others: its error goes to the zone it was added in, as with a stream.
final class GrainWireClient {
  GrainWireClient._(this._settings, this._transport, this._clock, this._jitter)
    : clientId = _settings.clientId ?? tabId(_newId),
      _reconnectDelay = _settings.reconnectDelay {
    _userRoom = Room._(this, userChannelType, userChannelId, null, permanent: true);
    _user = UserChannel._(_userRoom);
  }

  /// The MQTT client id. In a browser it stays the same for the tab.
  final String clientId;

  final Settings _settings;
  final Transport _transport;
  final Clock _clock;
  final double Function() _jitter;
  final Map<String, Room> _rooms = {};
  final Map<String, Future<Room>> _joining = {};
  final Map<String, _Pending> _pending = {};
  final Handlers<void Function(ClientState)> _stateHandlers = Handlers();
  int _pendingCommands = 0;
  TransportConnection? _connection;

  /// Completed with an error when the connection ends while [connect] still waits. Null once that is over.
  Completer<void>? _starting = Completer();

  /// Stands for the attempt to connect that is under way; null when there is none. An attempt that finds another
  /// object here has been given up.
  Object? _attempt;
  int _attemptStartedAt = 0;
  Timer? _reconnectTimer;
  int _reconnectDelay;

  /// When the current connection was made; null while there is none.
  int? _connectedAt;
  bool _checking = false;

  /// The one timer for everything that waits (requests, rooms), and the moment it is set for.
  Timer? _wakeTimer;
  int _wakeAt = 0;

  /// The highest QoS the server of the current connection takes.
  int _serverMaxQos = 2;
  ClientState _state = ClientState.disconnected;
  String? _playerId;

  /// Whether the server of the current connection offers a user channel, and the channel. It exists from the start, so
  /// that the app can add its handlers before the first connection; it is in [_rooms] from the first connection whose
  /// server offers it.
  bool _userChannelOffered = false;
  late final Room _userRoom;
  late final UserChannel _user;

  /// Connects to a GrainWire gateway. Completes once the connection is up and the inbox is subscribed, and, when the
  /// server offers a user channel, once the channel's join is answered. Throws [ConnectException] when the server
  /// refuses, does not answer within [connectTimeout], or speaks another version of the protocol.
  ///
  /// [url] is the gateway's WebSocket endpoint, for example `wss://example.com/mqtt`.
  ///
  /// [token] returns the access token, which is sent as the MQTT password. It is called again before every reconnect. A
  /// server that closes the connection because its token has expired is reconnected to after [reconnectDelay], with the
  /// token the function returns then. What it throws ends this call; before a reconnect, it leads to another try later.
  ///
  /// [username] is the MQTT user name. What it means is up to the server's authenticator.
  ///
  /// [clientId] is the MQTT client id: by default a random one, which a browser keeps per tab, so that a reload is
  /// recognised as the same tab.
  ///
  /// [onUserChannel] adds the handlers of the user channel ([user]) before the client connects. It is called once,
  /// whether or not the server offers the channel. The notices of the channel's first join, those kept for the user
  /// while nothing was open, reach only handlers added here.
  ///
  /// A room that has been silent for [syncInterval] is checked against the server. For a missing event the client waits
  /// [gapWait] before it asks for a snapshot. `request()` waits [requestTimeout] for a reply before it fails with
  /// [OutcomeUnknownException], and sends the request again every [retryInterval] until then, with the same command id.
  ///
  /// The wait before a reconnect starts at [reconnectDelay] and doubles with every attempt, up to [maxReconnectDelay].
  /// It starts again once a connection has lasted as long as [maxReconnectDelay], and when the server closed it because
  /// its token expired. [connectTimeout] limits every attempt, [token] included; the answer to the login may take at most 5 seconds of it.
  ///
  /// [maxIncomingMessageBytes] is the largest MQTT packet the client accepts, which bounds the largest snapshot, event or
  /// reply: 1 MiB by default, from 4,096 to 268,435,460 bytes. The server is told the limit. A larger packet ends the
  /// connection, and the client reconnects. The WebSocket message it came in has been read by then. The events of a room
  /// that wait for a missing one have 16 times as many bytes at most.
  ///
  /// [commandQos] is the MQTT quality of service requests are published with, 1 or 2, and [inboxQos] the highest one the
  /// server may deliver at, 0 to 2. A level holds inside one connection only: a higher one costs more packets and adds
  /// no guarantee across reconnects, which come from command ids and sequence numbers.
  static Future<GrainWireClient> connect({
    required Uri url,
    FutureOr<String?> Function()? token,
    String username = 'token',
    String? clientId,
    void Function(UserChannel user)? onUserChannel,
    Duration syncInterval = const Duration(seconds: 15),
    Duration gapWait = const Duration(milliseconds: 250),
    Duration requestTimeout = const Duration(seconds: 15),
    Duration retryInterval = const Duration(seconds: 3),
    Duration reconnectDelay = const Duration(milliseconds: 500),
    Duration maxReconnectDelay = const Duration(seconds: 15),
    Duration connectTimeout = const Duration(seconds: 10),
    int maxIncomingMessageBytes = 1048576,
    int commandQos = 1,
    int inboxQos = 0,
  }) async => connectThrough(
    mqttTransport,
    Settings(
      url: url,
      token: token,
      username: username,
      clientId: clientId,
      syncInterval: syncInterval,
      gapWait: gapWait,
      requestTimeout: requestTimeout,
      retryInterval: retryInterval,
      reconnectDelay: reconnectDelay,
      maxReconnectDelay: maxReconnectDelay,
      connectTimeout: connectTimeout,
      maxIncomingMessageBytes: maxIncomingMessageBytes,
      commandQos: commandQos,
      inboxQos: inboxQos,
    ),
    onUserChannel: onUserChannel,
  );

  /// Whether the client has a connection.
  ClientState get state => _state;

  /// The player id the server took from the credentials.
  String? get playerId => _playerId;

  /// This user's channel: notices the server sends the user outside any room. Null when the server of the current
  /// connection does not offer one; the channel and its handlers stay, and come back with a connection to a server that
  /// offers it. The client joins it as part of every such connection. Handlers added here miss the notices of the first
  /// join; add them in `onUserChannel` of [connect] to get those too.
  UserChannel? get user => _userChannelOffered ? _user : null;

  /// Calls [handler] whenever [state] changes. Returns a function that removes the handler.
  void Function() onStateChange(void Function(ClientState state) handler) => _stateHandlers.add(handler);

  /// Joins a room, and creates it when [create] is set and it does not exist. Completes once the first snapshot has
  /// been processed, so the room has its `view`, `members` and `you`. Joining a room this client is already in returns
  /// the same [Room].
  ///
  /// [options] are the room's settings, used only when the room is created. [data] is what the app sends with the join,
  /// such as a role or an invite code. Both are anything `jsonEncode` takes.
  ///
  /// Throws [RejectedException] when the room refuses, [RoomException] when it cannot be joined, and
  /// [OutcomeUnknownException] when no reply arrived in time or no snapshot followed it: the player may then be a member
  /// of the room, and joining again is safe. Throws [NotSentException] when the server does not take requests at the QoS
  /// of `commandQos`, and [ArgumentError] when [type] or [id] is not 1 to 128 characters of `A-Z a-z 0-9 _ . ~ -`.
  Future<Room> join(String type, String id, {bool create = false, Object? options, Object? data}) async {
    // Checked first, so that a name the server would refuse, such as the user channel's, never finds a room here.
    _ensureName(type, 'type');
    _ensureName(id, 'id');
    final key = '$type/$id';

    // A second call while the first is still joining waits for the same outcome, so it never gets a half-joined room.
    final inFlight = _joining[key];
    if (inFlight != null) return inFlight;
    final existing = _rooms[key];
    if (existing != null) return existing;
    if (_state != ClientState.connected) throw const NotConnectedException();

    final joining = _joining[key] = _joinNew(key, type, id, create, options, data);
    try {
      return await joining;
    } finally {
      // The future itself, which this call has awaited.
      unawaited(_joining.remove(key));
    }
  }

  Future<Room> _joinNew(String key, String type, String id, bool create, Object? options, Object? data) async {
    final room = _rooms[key] = Room._(this, type, id, data);

    // A leave of this room must not go out again from here on, whether the app asked for it or it cleans up after an
    // earlier join. The server cannot tell which join a leave belongs to, so a second copy that arrives after this join
    // would end this membership, while the room here believes it is joined. The copy already sent is ahead of this join
    // and does no harm.
    for (final pending in [..._pending.values]) {
      final leaves = pending.kind == _RequestKind.leave || pending.kind == _RequestKind.cleanup;
      if (leaves && pending.roomKey == key) _fail(pending, OutcomeUnknownException(pending.cmd));
    }

    try {
      final reply = await _request(_RequestKind.join, key, 'sys/join', {
        'create': create,
        'options': ?options,
        'data': ?data,
      });
      _resultOf(reply);
      room._joined(_clock());

      // The reply and the snapshot can arrive in either order, and the snapshot can be lost. If it is, the room asks
      // for one with a sync (see OrderingEngine.expectBaseline); this waits for whichever arrives.
      await room._whenReady(reply.cmd ?? '');
      return room;
    } on Object catch (error) {
      if (identical(_rooms[key], room)) _rooms.remove(key);
      final outcomeUnknown = error is OutcomeUnknownException && !room.isClosed;
      room._close(const ClosedInfo(ClosedReason.removed), notify: false);

      // The server may have this connection in the room all the same: the reply was lost, or no snapshot followed it.
      // Stop the room's events from coming here. A gateway that never saw the join answers "left" as well.
      if (outcomeUnknown && _isConnected) {
        _request(_RequestKind.cleanup, key, 'sys/leave', const {}, timeout: _leaveTimeout).ignore();
      }

      rethrow;
    }
  }

  /// Closes the connection and stops all timers, for a time in which the app cannot or need not be connected: a phone
  /// app that leaves the screen, say. Rooms, their handlers and their positions stay, and other members see this player
  /// as reconnecting. Requests that wait for a reply keep waiting. Until [resume], new ones fail with
  /// [NotConnectedException].
  ///
  /// A player who stays away for longer than the room's grace period loses their seat.
  void pause() {
    if (_state == ClientState.paused || _state == ClientState.disconnected) return;
    _dropConnection();
    _stopTimers();
    _setState(ClientState.paused);
  }

  /// Connects again at once after [pause], with a new token, and joins every room again. A client that is waiting for
  /// its next try to reconnect tries now.
  ///
  /// On a client with a connection it checks that connection: it compares its rooms with the server, and connects anew
  /// when no answer comes within 3 seconds. So it is right to call this whenever the app comes back to the screen or
  /// the network has changed, paused or not. The client does the same by itself when it notices that it was suspended.
  void resume() {
    // Before anything is sent again: the time of a request may have run out while no timer ran.
    if (_state != ClientState.disconnected) _expire(_clock());
    switch (_state) {
      case ClientState.disconnected:
        return;
      case ClientState.connected:
        unawaited(_checkConnection());
      case ClientState.paused || ClientState.reconnecting:
        // An attempt that has just begun goes on. An older one may be waiting for a network that is gone.
        if (_attempt != null && _clock() - _attemptStartedAt < _checkTimeout.inMilliseconds) return;
        _dropConnection();
        _setState(ClientState.reconnecting);
        unawaited(_reconnect());
        _wakeBy(_clock());
    }
  }

  /// Closes the connection for good. Rooms stop receiving events. A request that was sent and has no reply yet fails with
  /// [OutcomeUnknownException], everything else that waits with [NotConnectedException].
  void close() {
    if (_state == ClientState.disconnected && _starting == null) return;
    _starting = null;
    _dropConnection();
    _stopTimers();
    for (final pending in [..._pending.values]) {
      // The server may have the command: "not sent" would invite the app to send it again under another id.
      final mayHaveRun = pending.kind == _RequestKind.command && pending.mayHaveArrived;
      _fail(pending, mayHaveRun ? OutcomeUnknownException(pending.cmd) : const NotConnectedException());
    }

    _setState(ClientState.disconnected);
    for (final room in _rooms.values) {
      room._failReadyWaiters(const NotConnectedException());
    }
  }

  // ---------------------------------------------------------------- used by Room

  bool get _isConnected => _state == ClientState.connected;

  void _forget(Room room, ClosedReason reason) {
    if (identical(_rooms[room.key], room)) _rooms.remove(room.key);
    // Commands in flight keep waiting for their own reply: the notice that closed the room can overtake the reply to
    // the very command that closed it. Only the room's housekeeping requests are abandoned, and the commands that were
    // still waiting to be sent.
    for (final pending in [..._pending.values]) {
      if (pending.roomKey != room.key) continue;
      final over = switch (pending.kind) {
        _RequestKind.sync || _RequestKind.join => true,
        _RequestKind.command => !pending.mayHaveArrived,
        _RequestKind.leave || _RequestKind.cleanup => false,
      };
      if (over) _fail(pending, RoomClosedException(reason));
    }
  }

  /// Sends a request. Completes with its reply, whatever its status.
  Future<ReplyMessage> _request(
    _RequestKind kind,
    String roomKey,
    String path,
    Map<String, Object?> body, {
    int? timeout,
  }) async {
    if (!_isConnected && kind != _RequestKind.join) throw const NotConnectedException();
    if (kind == _RequestKind.command && _pendingCommands >= _maxPendingCommands) {
      throw const NotSentException(
        '$_maxPendingCommands requests are waiting for a reply already. This one was not sent.',
      );
    }

    final cmd = _newId();
    final now = _clock();
    final pending = _Pending(
      cmd: cmd,
      kind: kind,
      roomKey: roomKey,
      topic: 'rooms/$roomKey/$path',
      payload: jsonEncode({...body, 'cmd': cmd}),
      deadline: now + (timeout ?? _settings.requestTimeout),
      lastSentAt: now,
    );
    _pending[cmd] = pending;
    if (kind == _RequestKind.command) _pendingCommands++;
    _wakeBy(pending.deadline);
    // A command this connection will never take is not kept waiting: publishing it says so.
    if (!_waitsForRoom(pending) || _neverSent() != null) _publish(pending);
    return pending.outcome.future;
  }

  /// Fire-and-forget.
  void _send(Room room, String path, Map<String, Object?> body) {
    if (!_isConnected) throw const NotConnectedException();
    final notSent = _neverSent();
    if (notSent != null) throw notSent;

    // The gateway would refuse it, and nobody would hear of that: there is no reply to a command sent this way.
    if (!room._takesCommands) throw const NotConnectedException('The room has not been joined again yet.');
    if (_unacknowledged >= _maxUnsent) throw _queueIsFull;
    final payload = jsonEncode({...body, 'cmd': _newId(), 'noreply': true});
    _connection?.publish('rooms/${room.key}/$path', payload, _settings.commandQos);
  }

  /// Sends the commands that wait for a reply and were not sent on this connection yet, under their original command ids:
  /// all of them, or only those of one room. Commands of a room that is not joined at the moment stay back (see
  /// [_waitsForRoom]).
  void _sendWaitingCommands([String? roomKey]) {
    if (!_isConnected) return;
    for (final pending in [..._pending.values]) {
      if (pending.kind != _RequestKind.command || identical(pending.sentOn, _connection)) continue;
      if ((roomKey == null || pending.roomKey == roomKey) && !_waitsForRoom(pending)) _publish(pending);
    }
  }

  /// True for a command whose room is not joined on the server just now, as far as the client knows. Sending it would
  /// only bring back "not-joined"; it is sent once the room is back (see [Room._joined]). A command of a room that has
  /// closed has no room to wait for and is sent, so that its own reply can still arrive.
  bool _waitsForRoom(_Pending pending) {
    if (pending.kind != _RequestKind.command) return false;
    final room = _rooms[pending.roomKey];
    return room != null && !room._takesCommands;
  }

  // ---------------------------------------------------------------- connection

  Future<void> _start() async {
    try {
      final ended = _starting!.future;
      ended.ignore();
      final work = _establish(_attempt = Object()).then((_) => _resumeRooms());
      // The first connection is ready once the user channel's join is answered, so that a notice sent from then on
      // reaches it. A join the server refuses ends the wait too: the channel tries again with its back-off.
      await Future.any(
        [work, ended],
      ).timeout(_settings.connectTimeout, onTimeout: () => throw const ConnectException('Timed out while connecting.'));
      _starting = null;
    } on Object {
      close();
      rethrow;
    }
  }

  /// Gets a token, opens a connection, checks that the server speaks this client's protocol, and subscribes to the inbox.
  /// The client is connected afterwards. Throws when [attempt] was given up meanwhile.
  Future<void> _establish(Object attempt) async {
    final password = await _settings.token?.call();
    if (!identical(attempt, _attempt)) throw const NotConnectedException();
    late final TransportConnection connection;
    connection = _transport(
      TransportRequest(
        url: _settings.url,
        clientId: clientId,
        keepAlive: _keepAlive,
        largestPacket: _settings.maxIncomingMessageBytes,
        onMessage: _receive,
        onClosed: (reasonCode) => _connectionEnded(connection, reasonCode),
      ),
    );
    _connection = connection;
    final (:properties, :maximumQos) = await connection.open(_settings.username, password);

    // Nothing is sent or read in a protocol this client does not know. After a first connection the client keeps trying,
    // with its back-off: while servers are being updated, the next one may speak this version.
    // A property can come more than once: every value counts, whatever their order.
    final unknown = properties[protocolProperty]?.where((version) => version != protocolVersion).firstOrNull;
    if (unknown != null) {
      throw ConnectException(
        'The server speaks version $unknown of the GrainWire protocol, and this client speaks version $protocolVersion.',
      );
    }

    await connection.subscribe(inboxTopic(clientId), _settings.inboxQos);
    if (!identical(connection, _connection)) throw const NotConnectedException();
    _attempt = null;
    _playerId = properties[playerProperty]?.first;
    _userChannelOffered = properties.containsKey(userChannelProperty);
    _serverMaxQos = maximumQos;

    // The back-off is not started again here: this connection has not shown yet that it lasts.
    _connectedAt = _clock();
    // From the first connection that offers it, the channel is one of the rooms the client follows.
    if (_userChannelOffered) _rooms[_userRoom.key] = _userRoom;
    _setState(ClientState.connected);
  }

  /// The connection ended without the client asking for it.
  void _connectionEnded(TransportConnection connection, int? reasonCode) {
    if (!identical(connection, _connection)) return;
    final starting = _starting;
    if (starting != null) {
      if (!starting.isCompleted) {
        starting.completeError(ConnectException('The connection ended while connecting.', reasonCode));
      }

      return;
    }

    if (!_isConnected) return; // still being made: the attempt fails by itself
    _lostConnection(startOver: reasonCode == _tokenExpired);
    _scheduleReconnect();
  }

  /// Starts the back-off again only when the connection that just ended lasted at least `maxReconnectDelay`, or when
  /// [startOver] says so: the server closed it because its token expired, a planned end, after which the client
  /// reconnects at once with a token from the provider. A connection can be made and still be of no use: the server may
  /// end it as soon as a room is joined again. Were the back-off started again on every connect, such a client would
  /// reconnect at the shortest delay for ever. An attempt that never connected changes nothing here.
  void _lostConnection({required bool startOver}) {
    final connectedAt = _connectedAt;
    final lasted = connectedAt != null && _clock() - connectedAt >= _settings.maxReconnectDelay;
    final delay = startOver || lasted ? _settings.reconnectDelay : _reconnectDelay;
    _dropConnection();
    _reconnectDelay = delay;
    _setState(ClientState.reconnecting);
  }

  /// Ends the connection and whatever was going to make a new one, and starts the back-off again.
  void _dropConnection() {
    final connection = _connection;
    _connection = null;
    _connectedAt = null;
    _attempt = null;
    _reconnectTimer?.cancel();
    _reconnectTimer = null;
    _reconnectDelay = _settings.reconnectDelay;
    connection?.close();
  }

  void _scheduleReconnect() {
    if (_state != ClientState.reconnecting || _reconnectTimer != null) return;
    final delay = _spread(_reconnectDelay);
    _reconnectDelay = min(_reconnectDelay * 2, _settings.maxReconnectDelay);
    _reconnectTimer = Timer(Duration(milliseconds: delay), () {
      _reconnectTimer = null;
      unawaited(_reconnect());
    });
  }

  Future<void> _reconnect() async {
    final attempt = _attempt = Object();
    _attemptStartedAt = _clock();
    try {
      // Every attempt is a new connection, so nothing of the one before is sent on it. Commands are sent again by
      // _resumeRooms alone, after the rejoin, once each.
      await _establish(attempt).timeout(_settings.connectTimeout);
    } on Object {
      // Whatever went wrong, the token provider's own errors included: another try, a little later.
      if (!identical(attempt, _attempt)) return;
      final delay = _reconnectDelay;
      _dropConnection();
      _reconnectDelay = delay;
      _scheduleReconnect();
      return;
    }

    await _resumeRooms();
  }

  /// After a (re)connect: joins every room again. Each sends what has no reply yet once it is back, with the original
  /// command ids. When all have tried, the commands of rooms that are closed go out too.
  Future<void> _resumeRooms() async {
    // Joins that were on their way when the last connection ended; the others are made anew here. That of the user
    // channel is given up when this server does not offer one.
    for (final pending in [..._pending.values]) {
      if (pending.kind != _RequestKind.join) continue;
      if (!_userChannelOffered && pending.roomKey == _userRoom.key) {
        _fail(pending, OutcomeUnknownException(pending.cmd));
      } else {
        _publish(pending);
      }
    }

    await Future.wait([
      for (final room in _rooms.values)
        if (room._needsRejoin) room._rejoin(),
    ]);
    _sendWaitingCommands();
  }

  /// Compares the rooms with the server, and connects anew when the server does not answer. For a connection that may
  /// have died unnoticed.
  Future<void> _checkConnection() async {
    final connection = _connection;
    if (_checking || connection == null) return;
    _checking = true;
    for (final room in [..._rooms.values]) {
      unawaited(room._runSync());
    }

    try {
      await connection.ping().timeout(_checkTimeout, onTimeout: () => throw _pingFailed);
    } on ConnectException {
      if (!identical(connection, _connection) || !_isConnected) return;
      _lostConnection(startOver: true);
      unawaited(_reconnect());
    } finally {
      _checking = false;
    }
  }

  void _setState(ClientState state) {
    if (_state == state) return;
    _state = state;
    if (state == ClientState.connected) {
      _wakeBy(_clock());
    } else {
      for (final room in _rooms.values) {
        room._disconnected();
      }
      // A sync says nothing about the next connection, and must not end one that is made there.
      for (final pending in [..._pending.values]) {
        if (pending.kind == _RequestKind.sync) _fail(pending, const NotConnectedException());
      }
    }

    _stateHandlers.call((handler) => handler(state));
  }

  // ---------------------------------------------------------------- time

  /// Makes sure the client looks at what waits at [at] at the latest. The moment is rounded up to a tenth of a second,
  /// so that things that wait for nearly the same moment wake the device once.
  void _wakeBy(int at) {
    if (_state == ClientState.paused || (_state == ClientState.disconnected && _starting == null)) return;
    final moment = (at + 99) ~/ 100 * 100;
    if (_wakeTimer != null) {
      // Timers stand still while the device sleeps: one that is overdue says so when it fires, which may be long after
      // the app is back. This notices it as soon as the app does something.
      final now = _clock();
      if (_wakeAt <= moment && now - _wakeAt <= _suspended) return;
      if (now - _wakeAt > _suspended) {
        _wakeTimer?.cancel();
        _wakeTimer = Timer(Duration.zero, _wake);
        return;
      }
    }

    _wakeTimer?.cancel();
    _wakeAt = moment;
    _wakeTimer = Timer(Duration(milliseconds: max(0, moment - _clock())), _wake);
  }

  void _wake() {
    _wakeTimer = null;
    // A timer can fire a moment early by this clock.
    final now = max(_clock(), _wakeAt);
    if (now - _wakeAt > _suspended) resume();
    _tick(now);
    final next = _nextDeadline();
    if (next != null) _wakeBy(max(next, now + 1));
  }

  /// Ends the requests whose time is up.
  void _expire(int now) {
    for (final pending in [..._pending.values]) {
      if (now >= pending.deadline) _fail(pending, OutcomeUnknownException(pending.cmd));
    }
  }

  void _tick(int now) {
    _expire(now);
    for (final pending in [..._pending.values]) {
      if (_isConnected && now >= pending.lastSentAt + _settings.retryInterval && !_waitsForRoom(pending)) {
        _publish(pending);
      }
    }

    for (final room in [..._rooms.values]) {
      room._tick(now, connected: _isConnected);
    }
  }

  int? _nextDeadline() {
    int? next;
    void consider(int? at) {
      if (at != null && (next == null || at < next!)) next = at;
    }

    for (final pending in _pending.values) {
      consider(pending.deadline);
      if (_isConnected && !_waitsForRoom(pending)) consider(pending.lastSentAt + _settings.retryInterval);
    }

    for (final room in _rooms.values) {
      consider(room._nextDeadline(connected: _isConnected));
    }

    return next;
  }

  void _stopTimers() {
    _wakeTimer?.cancel();
    _wakeTimer = null;
  }

  /// A delay with up to 25% more or less, so that many clients do not all return at once.
  int _spread(int delay) => (delay * (0.75 + _jitter() * 0.5)).round();

  // ---------------------------------------------------------------- messages

  void _publish(_Pending pending) {
    if (!_isConnected) return; // it stays pending and is sent after the reconnect
    final now = _clock();

    // Timers can be late, so this is checked here too. The server remembers a command id for 10 minutes only: a command
    // that is sent again long after its time was up could run twice.
    if (now >= pending.deadline) return _fail(pending, OutcomeUnknownException(pending.cmd));
    pending.lastSentAt = now;
    final places = pending.kind == _RequestKind.command ? _maxUnsent : 2 * _maxUnsent;
    final notSent = _neverSent() ?? (_unacknowledged >= places ? _queueIsFull : null);
    _wakeBy(pending.lastSentAt + _settings.retryInterval);
    if (notSent == null) {
      _connection?.publish(pending.topic, pending.payload, _settings.commandQos);
      pending
        ..mayHaveArrived = true
        ..sentOn = _connection;
      return;
    }

    // Nothing was sent. When no earlier attempt can have reached the server, the outcome is known: tell the caller now,
    // instead of sending in vain until the request times out. A request that may have arrived already still waits for its
    // reply or its deadline.
    if (!pending.mayHaveArrived) _fail(pending, notSent);
  }

  /// The messages of this connection that the server has not acknowledged yet.
  int get _unacknowledged => _connection?.unacknowledged ?? 0;

  static const _queueIsFull = NotSentException(
    '$_maxUnsent messages are waiting for the connection already. This one was not sent.',
  );

  /// The error for a message this connection will never take: the server said in its CONNACK that it takes no message at
  /// the QoS of `commandQos`. Publishing it all the same would only make the server close the connection.
  NotSentException? _neverSent() {
    final qos = _settings.commandQos;
    if (qos <= _serverMaxQos) return null;
    return NotSentException(
      'The server does not take messages at MQTT QoS $qos, which commandQos asks for. The request was not sent.',
    );
  }

  void _receive(Uint8List payload) {
    final message = readMessage(payload);
    if (message is ReplyMessage) {
      _receiveReply(message);
    } else if (message != null) {
      _rooms[message.room]?._receive(message, _clock());
    }
  }

  void _receiveReply(ReplyMessage reply) {
    final pending = _pending[reply.cmd];
    if (pending == null) return;

    if (reply.status == 'error' && pending.kind == _RequestKind.command) {
      // The room could not be reached: the outcome is unknown, so keep the request and let it be sent again.
      if (reply.code == 'unavailable') return;

      // This gateway does not know the connection is in the room (it reconnected elsewhere): join again, then send it
      // again. If the join fails for now, the room tries again later and sends its commands once it is back.
      final room = _rooms[pending.roomKey];
      if (reply.code == 'not-joined' && room != null) {
        pending.sentOn = null;
        room._notJoined();
        return;
      }
    }

    if (_forgetRequest(pending)) pending.outcome.complete(reply);
  }

  void _fail(_Pending pending, GrainWireException error) {
    if (_forgetRequest(pending)) pending.outcome.completeError(error, StackTrace.current);
  }

  bool _forgetRequest(_Pending pending) {
    if (_pending.remove(pending.cmd) == null) return false;
    if (pending.kind == _RequestKind.command) _pendingCommands--;
    return true;
  }
}

/// Connects through any [transport]: the way in for the tests, which stand in for the server and the clock. Not exported.
Future<GrainWireClient> connectThrough(
  Transport transport,
  Settings settings, {
  void Function(UserChannel user)? onUserChannel,
  Clock? clock,
  double Function()? jitter,
}) async {
  final client = GrainWireClient._(settings, transport, clock ?? systemClock(), jitter ?? _random.nextDouble);
  // Before anything can arrive: the handlers see the channel's first join.
  onUserChannel?.call(client._user);
  await client._start();
  return client;
}

Object? _resultOf(ReplyMessage reply) => switch (reply.status) {
  ReplyMessage.ok => reply.data,
  ReplyMessage.rejected => throw RejectedException(reply.code ?? 'rejected', reply.reason),
  _ => throw RoomException(reply.code ?? 'error', reply.reason),
};

/// Room types and ids follow the same rule as in the other clients; anything else the server would refuse.
void _ensureName(String value, String name) {
  if (!_namePattern.hasMatch(value)) {
    throw ArgumentError.value(value, name, "must be 1 to 128 characters of A-Z, a-z, 0-9, '_', '.', '~' or '-'");
  }
}

String _newId() {
  final id = StringBuffer();
  for (var i = 0; i < 16; i++) {
    id.write(_random.nextInt(256).toRadixString(16).padLeft(2, '0'));
  }

  return id.toString();
}
