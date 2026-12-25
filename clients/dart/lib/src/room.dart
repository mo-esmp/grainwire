part of 'client.dart';

/// Handles an event: its payload as decoded JSON (null when it has none), and what else there is to know about it.
typedef EventHandler = void Function(dynamic data, EventMeta meta);

typedef _ReadyWaiter = ({Completer<void> ready, int deadline, String commandId});

/// How long a leave waits for its reply, and a sync for its answer, in milliseconds.
const _leaveTimeout = 5000;
const _syncTimeout = 5000;

/// A room this client has joined. Events arrive in order, each exactly once; after a reconnect or a lost message the
/// room catches up through a fresh snapshot.
final class Room {
  Room._(this._client, this.type, this.id, this._joinData, {this._permanent = false})
    : key = '$type/$id',
      _rejoinDelay = _client._settings.reconnectDelay,
      _engine = OrderingEngine(
        OrderingOptions(
          gapWait: _client._settings.gapWait,
          syncInterval: _client._settings.syncInterval,
          maxBufferedBytes: 16 * _client._settings.maxIncomingMessageBytes,
        ),
        _client._clock(),
      );

  /// The room's type, as in `[RoomType("chess")]` on the server.
  final String type;

  /// The room's id among the rooms of its type.
  final String id;

  /// Type and id together: `type/id`.
  final String key;

  final GrainWireClient _client;
  final Object? _joinData;

  /// True for the user channel: a room that never ends for the client. Whatever takes it away on the server, the client
  /// joins it again, and the server creates it anew if it has to.
  final bool _permanent;
  final OrderingEngine _engine;
  final Map<String, Handlers<EventHandler>> _eventHandlers = {};
  final Handlers<void Function(String, dynamic, EventMeta)> _anyHandlers = Handlers();
  final Handlers<void Function(dynamic, SnapshotInfo)> _snapshotHandlers = Handlers();
  final Handlers<void Function(Member)> _presenceHandlers = Handlers();
  final Handlers<void Function(ClosedInfo)> _closedHandlers = Handlers();
  Object? _view;
  List<Member> _members = const [];

  /// The least those members take in a message.
  int _membersSize = 0;
  Member? _you;
  ClosedReason? _closedReason;

  /// True while this connection is joined to the room on the server, as far as the client knows.
  bool _attached = false;

  /// A snapshot came while the connection was not joined yet: the server has accepted the join, and its reply is next.
  bool _accepted = false;
  bool _joinedOnce = false;

  /// The user channel was taken away on the server: its place is no use in the channel that replaces it.
  bool _placeLost = false;
  bool _syncing = false;
  Future<void>? _rejoining;
  int _rejoinDelay;
  int? _nextRejoinAt;

  /// Where [history] continues without a position: the page ends before this history position. It is the oldest kept
  /// event the app has been given in the incarnation named beside it.
  int _pageBefore = 0;
  String? _pageIncarnation;

  /// Counts the times a snapshot set [_pageBefore] anew. A page asked for before such a reset does not move it
  /// afterwards.
  int _pageResets = 0;

  /// The end of the line of [history] calls that page without a position. Each one waits for the one before it, so that
  /// it reads [_pageBefore] after that one has moved it: two at once would ask for the same page.
  Future<void> _paging = Future.value();
  int _pagesInLine = 0;

  /// Whether the last snapshot applied told of a gap in the kept events. A handler added later is told too.
  bool _historyGap = false;

  /// The engine asked for a sync while this connection was not joined (a snapshot was held back in the middle of a
  /// join). The sync goes out as soon as the join is over.
  bool _syncOnceJoined = false;
  List<_ReadyWaiter> _readyWaiters = [];

  /// The latest snapshot of the room as this player may see it, as decoded JSON. Events are not applied to it: that is
  /// the app's job.
  dynamic get view => _view;

  /// The members of the room, kept up to date from presence events. The list cannot be changed.
  List<Member> get members => _members;

  /// This player's own membership (role, status).
  Member? get you => _you;

  /// True once the room has ended for this client.
  bool get isClosed => _closedReason != null;

  /// Why the room ended for this client; null while it has not.
  ClosedReason? get closedReason => _closedReason;

  /// Calls [handler] with every snapshot: after joining, after a reconnect, and whenever the room had to catch up. If
  /// the room has a snapshot already, the handler is called with it at once. Returns a function that removes the handler.
  void Function() onSnapshot(void Function(dynamic view, SnapshotInfo info) handler) {
    final remove = _snapshotHandlers.add(handler);
    final you = _you;
    if (you != null) handler(_view, SnapshotInfo(members: _members, you: you, historyGap: _historyGap));
    return remove;
  }

  /// Calls [handler] for every app event with this name, in order. Returns a function that removes the handler.
  void Function() on(String name, EventHandler handler) => (_eventHandlers[name] ??= Handlers()).add(handler);

  /// Calls [handler] for every app event, in order. Returns a function that removes the handler.
  void Function() onAny(void Function(String name, dynamic data, EventMeta meta) handler) => _anyHandlers.add(handler);

  /// Calls [handler] when a member joins, drops ([PresenceStatus.reconnecting]), comes back ([PresenceStatus.online]),
  /// leaves, or changes role. Returns a function that removes the handler.
  void Function() onPresence(void Function(Member member) handler) => _presenceHandlers.add(handler);

  /// Calls [handler] once when the room ends for this client: closed, kicked, removed, or lost on the server. Returns a
  /// function that removes the handler.
  void Function() onClosed(void Function(ClosedInfo info) handler) => _closedHandlers.add(handler);

  /// Sends a command and waits for the outcome. [data] is anything `jsonEncode` takes, an object with `toJson()`
  /// included. Completes with the handler's return value, as decoded JSON, once the command has committed.
  ///
  /// Throws [RejectedException] when the room refused it, [RoomException] when it could not be processed, and
  /// [OutcomeUnknownException] when no reply arrived within [timeout] (`requestTimeout` of the client by default, 5
  /// minutes at most), or before the client was closed. It is sent again with the same command id until then, so it
  /// cannot run twice.
  Future<dynamic> request(String name, [Object? data, Duration? timeout]) async {
    _ensureOpen();
    return _interpret(
      await _client._request(_RequestKind.command, key, 'cmd/$name', {
        'ri': ?_engine.current.ri,
        'd': ?data,
      }, timeout: timeout == null ? null : Settings.patience(timeout, 'timeout')),
    );
  }

  /// Sends a command without waiting for a reply. Throws [NotConnectedException] when it was not sent: there is no
  /// connection, or there is a new one and the room has not been joined again on it yet. That can be so while [members]
  /// and [view] are there and [GrainWireClient.state] is [ClientState.connected], also in a handler of
  /// [GrainWireClient.onStateChange]. A [request] waits for the room instead.
  void send(String name, [Object? data]) {
    _ensureOpen();
    _client._send(this, 'cmd/$name', {'ri': ?_engine.current.ri, 'd': ?data});
  }

  /// Reads a page of the events the room keeps (`keep: true` on the server), backwards. A page holds the kept events
  /// that were sent to this player, oldest first; they are returned, not passed to the event handlers.
  ///
  /// Without [before] the pages follow one another: the first call returns the kept events just before the ones this
  /// room has given the app since it joined, and each further call the page before that, so nothing is returned twice.
  /// After a snapshot with `historyGap` the calls start again just before the events that were replayed with it.
  ///
  /// [limit] is the most events to return, 1 to 100. The server returns 50 when it is left out, and fewer when their
  /// payloads are large. Fails like [request], and with [RangeError] when an argument is out of its range.
  Future<HistoryPage> history({int? limit, int? before}) async {
    if (limit != null) RangeError.checkValueInInterval(limit, 1, 100, 'limit');
    if (before != null && before < 1) throw RangeError.range(before, 1, null, 'before');
    _ensureOpen();

    // A page from a position the app names depends on no other page.
    if (before != null) return _readPage(limit, before);
    if (_pagesInLine >= _maxPendingCommands) {
      throw const NotSentException('$_maxPendingCommands pages are waiting already. This one was not asked for.');
    }

    // Pages without a position follow one another, so the calls take turns: each starts when the one before it is over,
    // whatever its outcome.
    _pagesInLine++;
    final turn = _paging.then((_) => _readPage(limit, null));
    _paging = turn.then((_) {}, onError: (_) {}).whenComplete(() => _pagesInLine--);
    return turn;
  }

  Future<HistoryPage> _readPage(int? limit, int? before) async {
    _ensureOpen();

    // Sent like a command: again under the same id until it is answered, and held back while the room is not joined.
    final ri = _engine.current.ri;
    final continues = before == null && ri != null && _pageIncarnation == ri;
    final resets = _pageResets;
    final reply = await _client._request(_RequestKind.command, key, 'sys/history', {
      'ri': ?ri,
      'before': ?(continues ? _pageBefore : before),
      'limit': ?limit,
    });
    _interpret(reply);
    final ReplyMessage(:events, :next) = reply;

    // A snapshot that set the starting point anew while this page was on its way wins: the page is returned, and does
    // not move where the next ones continue.
    if (continues && _pageResets == resets) _pageBefore = next ?? events.firstOrNull?.h ?? _pageBefore;
    return HistoryPage(
      events: [for (final kept in events) HistoryEvent(name: kept.name, position: kept.h, data: kept.data)],
      more: next != null,
    );
  }

  /// Checks this room against the server now, instead of waiting for the next automatic check.
  Future<void> sync() async {
    _ensureOpen();
    await _runSync();
  }

  /// Stops following the room on this connection. The player stays a member until the server's grace period ends.
  Future<void> leave() async {
    if (isClosed) return;
    _close(const ClosedInfo(ClosedReason.left), notify: false);
    if (!_client._isConnected) return;
    try {
      await _client._request(_RequestKind.leave, key, 'sys/leave', const {}, timeout: _leaveTimeout);
    } on GrainWireException {
      // The connection may be gone, and the seat goes with the grace period then.
    }
  }

  // ---------------------------------------------------------------- driven by the client

  /// True once the server has accepted a join, also while the first snapshot is still on its way. The user channel is
  /// joined on every connection.
  bool get _needsRejoin => !isClosed && !_attached && (_joinedOnce || _permanent);

  /// True when the server takes a command from this connection now, as far as the client knows. A handler that is given
  /// the snapshot of a join can send at once: the snapshot comes before the reply.
  bool get _takesCommands => _attached || _accepted;

  void _joined(int now) {
    _attached = true;
    _placeLost = false;
    _joinedOnce = true;
    _rejoinDelay = _client._settings.reconnectDelay;
    _nextRejoinAt = null;
    _engine.expectBaseline(now);
    _watchEngine();
    // What waited for the room goes out now, under its original command ids.
    _client._sendWaitingCommands(key);
    if (_syncOnceJoined) {
      _syncOnceJoined = false;
      unawaited(_runSync());
    }
  }

  /// Completes once the first snapshot has been processed. Throws [RoomClosedException] when the room closes first, and
  /// [OutcomeUnknownException] when no snapshot arrives within the request timeout.
  Future<void> _whenReady(String commandId) async {
    if (_engine.ready) return;
    final closedReason = _closedReason;
    if (closedReason != null) throw RoomClosedException(closedReason);
    final deadline = _client._clock() + _client._settings.requestTimeout;
    final ready = Completer<void>();
    _readyWaiters.add((ready: ready, deadline: deadline, commandId: commandId));
    _client._wakeBy(deadline);
    return ready.future;
  }

  void _failReadyWaiters(GrainWireException error) {
    final waiters = _readyWaiters;
    _readyWaiters = [];
    for (final waiter in waiters) {
      waiter.ready.completeError(error, StackTrace.current);
    }
  }

  void _detach() {
    _attached = false;
    _accepted = false;
  }

  void _disconnected() {
    _detach();
    _nextRejoinAt = null; // the reconnect joins again
    _syncOnceJoined = false; // and that join names the place
  }

  /// Joins again after a reconnect. The server keeps the seat and sends a fresh snapshot. Never throws.
  Future<void> _rejoin() {
    // A server that does not offer the user channel would refuse its join: the channel waits for one that does.
    if (isClosed || (_permanent && !_client._userChannelOffered)) return Future.value();
    return _rejoining ??= _rejoinOnce().whenComplete(() => _rejoining = null);
  }

  /// The gateway answered a command with "not-joined": it does not know this connection is in the room. Joins again,
  /// unless a join is already waiting for its next try. The room's commands are sent again once it is back.
  void _notJoined() {
    if (!isClosed) {
      // Detached, so that a join which fails for a passing reason is tried again (see _retryRejoinLater).
      _detach();
      if (_nextRejoinAt != null) return;
    }

    unawaited(_rejoin());
  }

  Future<void> _rejoinOnce() async {
    // The room is told where this client is in its history, so that the snapshot of the join carries the kept events it
    // missed. A client that has seen no kept event names no place.
    final position = _engine.current;
    var (ri, h) = position.h == null ? (null, null) : (position.ri, position.h);
    if (_permanent) {
      // The user channel always names a place, so that it gets every notice kept while it was away. Without one (a new
      // client, or a channel that was taken away) it is 0: everything the channel still keeps.
      (ri, h) = _placeLost || position.ri == null ? (null, 0) : (position.ri, position.h ?? 0);
    }

    try {
      final reply = await _client._request(_RequestKind.join, key, 'sys/join', {
        'create': false,
        'data': ?_joinData,
        'ri': ?ri,
        'h': ?h,
      });
      if (reply.status == ReplyMessage.ok) {
        _joined(_client._clock());
      } else if (reply.code == 'room-not-found') {
        _close(const ClosedInfo(ClosedReason.lost));
      } else if (reply.status == ReplyMessage.rejected || reply.code == 'not-member') {
        _close(ClosedInfo(ClosedReason.removed, reply.reason));
      } else {
        // "unavailable" and the like: the room could not be reached just now (a silo is recovering, say).
        _retryRejoinLater();
      }
    } on GrainWireException {
      // This connection will never take the join: its QoS is more than the server accepts. Another try on it could not
      // succeed, and each one would make a new request only to fail it. The room stays as it is, and the next
      // connection, whose server may accept more, joins again.
      if (_client._neverSent() != null) return;

      // No reply in time. If the connection is gone, the reconnect joins again; if it is up, the room tries again later.
      _retryRejoinLater();
    }
  }

  void _receive(InboxMessage message, int now) {
    if (isClosed) return;
    switch (message) {
      case final EventMessage event:
        _apply(_engine.receiveEvent(event, now));
      case final SnapshotMessage snapshot:
        if (_client._isConnected) _accepted = true;
        _apply(_engine.receiveSnapshot(snapshot, now));
      case ClosedMessage(:final info):
        _close(info);
      case ReplyMessage():
        break; // the client's
    }
  }

  void _tick(int now, {required bool connected}) {
    if (_readyWaiters.isNotEmpty) {
      final late = [..._readyWaiters.where((waiter) => now >= waiter.deadline)];
      _readyWaiters.removeWhere((waiter) => now >= waiter.deadline);
      for (final waiter in late) {
        waiter.ready.completeError(OutcomeUnknownException(waiter.commandId), StackTrace.current);
      }
    }

    if (isClosed || !connected) return;
    if (_attached) {
      _apply(_engine.tick(now));
      return;
    }

    // A join that failed for a passing reason is tried again while the connection stays up. Without this the room would
    // stay detached, and silently stale, until the connection happened to drop.
    final nextRejoinAt = _nextRejoinAt;
    if (nextRejoinAt == null || now < nextRejoinAt) return;
    _nextRejoinAt = null;
    unawaited(_rejoin());
  }

  /// When [_tick] has something to do next, if nothing arrives before.
  int? _nextDeadline({required bool connected}) {
    int? next;
    for (final waiter in _readyWaiters) {
      if (next == null || waiter.deadline < next) next = waiter.deadline;
    }

    if (isClosed || !connected) return next;
    final own = _attached ? _engine.nextTick : _nextRejoinAt;
    return own == null || (next != null && next < own) ? next : own;
  }

  void _close(ClosedInfo info, {bool notify = true}) {
    if (isClosed) return;
    if (_permanent) {
      // Every player has a channel, so one that is gone (lost with its silo, say) is joined again, which creates it anew.
      // Its handlers stay. Its place belonged to the channel that is gone: the next join asks for the new one's kept
      // notices from the start.
      _detach();
      _placeLost = true;
      _retryRejoinLater();
      return;
    }

    _closedReason = info.reason;
    _detach();
    _client._forget(this, info.reason);
    _failReadyWaiters(RoomClosedException(info.reason));
    if (notify) _closedHandlers.call((handler) => handler(info));
  }

  /// Schedules another join, a little later each time.
  void _retryRejoinLater() {
    if (isClosed || _attached || !_client._isConnected) return;
    final at = _nextRejoinAt = _client._clock() + _client._spread(_rejoinDelay);
    _rejoinDelay = min(_rejoinDelay * 2, _client._settings.maxReconnectDelay);
    _client._wakeBy(at);
  }

  Future<void> _runSync() async {
    if (_syncing || isClosed || !_attached) return;
    _syncing = true;
    try {
      final position = _engine.current;
      final reply = await _client._request(_RequestKind.sync, key, 'sys/sync', {
        'ri': ?position.ri,
        'se': ?position.se,
        'seq': _engine.ready ? position.seq : -1,
        'h': ?position.h,
      }, timeout: _syncTimeout);
      switch (reply.code) {
        case 'in-sync' when reply.status == ReplyMessage.ok:
          _apply(_engine.confirmInSync(_client._clock()));
        case 'resynced' when reply.status == ReplyMessage.ok:
          _apply(_engine.confirmResynced((ri: reply.ri, se: reply.se, at: reply.at), _client._clock()));
        case 'room-not-found':
          _close(const ClosedInfo(ClosedReason.lost));
        case 'not-member':
          _close(const ClosedInfo(ClosedReason.removed));
        case 'not-joined':
          _detach();
          unawaited(_rejoin());
      }
    } on GrainWireException {
      // No reply: the engine asks again.
    } finally {
      _syncing = false;
    }
  }

  void _apply(List<OrderingAction> actions) {
    for (final action in actions) {
      switch (action) {
        case ApplyEvent(:final event):
          _deliver(event);
        case final ApplySnapshot applied:
          _show(applied);
        case SendSync():
          // The engine wants the room asked now. If a sync is already on its way, it asks again on a later tick. In the
          // middle of a join the gateway would refuse a sync, so it waits for the join to end.
          if (_attached) {
            unawaited(_runSync());
          } else {
            _syncOnceJoined = true;
          }
      }
    }

    _watchEngine();
  }

  /// The engine may want to be asked sooner than before.
  void _watchEngine() {
    final next = _attached ? _engine.nextTick : null;
    if (next != null) _client._wakeBy(next);
  }

  void _show(ApplySnapshot applied) {
    final ApplySnapshot(:snapshot, :replayed, :historyGap) = applied;
    _view = snapshot.view;
    _members = snapshot.members;
    _membersSize = _members.fold(0, (size, member) => size + _sizeOf(member));
    _you = snapshot.you;
    final waiters = _readyWaiters;
    _readyWaiters = [];
    for (final waiter in waiters) {
      waiter.ready.complete();
    }

    // Pages of history asked for without a position end before what the app has been given: after a first snapshot, a
    // new incarnation or a gap, that is where this snapshot's events begin.
    if (_pageIncarnation != snapshot.ri || historyGap) {
      _pageResets++;
      _pageIncarnation = snapshot.ri;
      _pageBefore = replayed.firstOrNull?.h ?? (snapshot.h ?? 0) + 1;
    }

    _historyGap = historyGap;

    // The kept events the app missed come first, then the state as it is now.
    for (final kept in replayed) {
      _dispatch(kept.name, kept.data, EventMeta(seq: 0, historyPosition: kept.h, replayed: true));
    }

    final info = SnapshotInfo(members: _members, you: snapshot.you, historyGap: historyGap);
    _snapshotHandlers.call((handler) => handler(_view, info));
  }

  void _deliver(EventMessage event) {
    if (event.name == presenceType) {
      final member = memberOf(event.data);
      if (member == null) return;
      _keepMember(member);
      if (_you?.player == member.player) _you = member;
      _presenceHandlers.call((handler) => handler(member));
    } else if (!event.name.startsWith(r'$')) {
      _dispatch(event.name, event.data, EventMeta(seq: event.seq, historyPosition: event.h));
    }
  }

  /// Takes a member's new state into the list. A snapshot lists every member, so a list that would not fit in the largest
  /// message the client accepts is none that a room can have: the member is left out of it then, until a snapshot has
  /// them.
  void _keepMember(Member changed) {
    final members = <Member>[];
    for (final member in _members) {
      if (member.player == changed.player) {
        _membersSize -= _sizeOf(member);
      } else {
        members.add(member);
      }
    }

    final size = _sizeOf(changed);
    if (changed.status != PresenceStatus.left && _membersSize + size <= _client._settings.maxIncomingMessageBytes) {
      _membersSize += size;
      members.add(changed);
    }

    _members = List.unmodifiable(members);
  }

  /// The least a member takes in a message: 20 bytes and the texts, in any format.
  static int _sizeOf(Member member) => 20 + member.player.length + (member.role?.length ?? 0);

  void _dispatch(String name, Object? data, EventMeta meta) {
    _eventHandlers[name]?.call((handler) => handler(data, meta));
    _anyHandlers.call((handler) => handler(name, data, meta));
  }

  Object? _interpret(ReplyMessage reply) {
    if (reply.status != ReplyMessage.ok && reply.status != ReplyMessage.rejected) {
      switch (reply.code) {
        case 'room-not-found' || 'stale-room':
          _close(const ClosedInfo(ClosedReason.lost));
        case 'not-member':
          _close(const ClosedInfo(ClosedReason.removed));
      }
    }

    return _resultOf(reply);
  }

  void _ensureOpen() {
    final closedReason = _closedReason;
    if (closedReason != null) throw RoomClosedException(closedReason);
    if (!_client._isConnected) throw const NotConnectedException();
  }
}
