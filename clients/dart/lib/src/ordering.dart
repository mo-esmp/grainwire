// ignore_for_file: public_member_api_docs, not part of the package's API

import 'dart:math';

import 'protocol.dart';

/// The times and limits of an [OrderingEngine]. All times are in milliseconds.
final class OrderingOptions {
  const OrderingOptions({
    this.gapWait = 250,
    this.syncInterval = 15000,
    this.syncRetry = 2000,
    this.maxBuffered = 2000,
    this.maxBufferedBytes = 16 * 1048576,
  });

  /// How long to wait for a missing event before asking the server for a snapshot.
  final int gapWait;

  /// A room that has been silent this long is checked against the server.
  final int syncInterval;

  /// Minimum time between two sync requests while the client is still behind.
  final int syncRetry;

  /// Events held while waiting for a missing one.
  final int maxBuffered;

  /// The most bytes those events may have. One event is held whatever its size.
  final int maxBufferedBytes;
}

/// What the client does with something that arrived, or because time has passed.
sealed class OrderingAction {
  const OrderingAction();
}

/// Gives the app a snapshot.
final class ApplySnapshot extends OrderingAction {
  const ApplySnapshot(this.snapshot, this.replayed, {required this.historyGap});

  final SnapshotMessage snapshot;

  /// The kept events of the snapshot's catch-up that the app has not been given, oldest first. They come before the
  /// snapshot.
  final List<KeptEvent> replayed;

  /// True when kept events may have been missed that are not in [replayed].
  final bool historyGap;
}

/// Gives the app an event.
final class ApplyEvent extends OrderingAction {
  const ApplyEvent(this.event);

  final EventMessage event;
}

/// Asks the server whether the client is where the room is.
final class SendSync extends OrderingAction {
  const SendSync();
}

/// How far a client has got in a room's stream, as a sync request names it.
///
/// `h` is the client's place in the room's history: the position of the last kept event the app was given. It is null
/// when there is nothing to tell the room: the client has seen no kept event and is not asking for a catch-up.
typedef StreamPosition = ({String? ri, String? se, int seq, int? h});

/// Which snapshot the server sent just before a reply, as that reply names it. Fields the reply lacks are null.
typedef SentSnapshot = ({String? ri, String? se, int? at});

/// Turns what arrives from the network (possibly late, twice, out of order, or not at all) into what the app may see:
/// a snapshot, then that player's events in order, each exactly once. It does no I/O and owns no timers: callers pass
/// in the current time and act on the returned actions. That keeps it testable against any network behaviour.
///
/// A port of `clients/ts/src/ordering.ts`; the traces in `docs/protocol-golden/ordering` hold both to the same rules.
final class OrderingEngine {
  OrderingEngine(this._options, int now) : _lastActivityAt = now;

  static const _maxRetired = 16;

  /// Long before any moment. Written out, because `1 << 52` is 0 in a browser.
  static const _never = -0x10000000000000;
  static const List<OrderingAction> _nothing = [];

  final OrderingOptions _options;
  List<({String ri, String se})> _retired = [];
  SnapshotMessage? _refused;
  String? _ri;
  String? _se;
  int _position = 0;
  bool _hasBaseline = false;
  List<EventMessage> _buffer = [];
  int _bufferedBytes = 0;
  int? _waitingSince;
  int _lastSyncAt = _never;
  int _lastActivityAt;

  /// The client's place in the room's history: the position of the newest kept event applied, or of the newest snapshot
  /// applied, whichever is later. It belongs to the incarnation the client follows.
  int _history = 0;

  /// A snapshot that was held back because applying it could have skipped kept events (see [receiveSnapshot]).
  SnapshotMessage? _held;

  /// What the client has processed so far; sent with a sync request.
  // A room that keeps nothing never sees a place: the client then sends what it sent before rooms kept events.
  StreamPosition get current => (ri: _ri, se: _se, seq: _position, h: _history > 0 || _held != null ? _history : null);

  /// True once the client has a snapshot of the room.
  bool get ready => _hasBaseline;

  /// The first moment at which [tick] asks for a sync if nothing arrives before, or null when it will not ask.
  int? get nextTick {
    final waitingSince = _waitingSince;
    final waitsUntil = _held != null ? _never : (waitingSince == null ? null : waitingSince + _options.gapWait);
    final behind = waitsUntil == null ? null : max(waitsUntil, _lastSyncAt + _options.syncRetry);
    final idle = _hasBaseline ? max(_lastActivityAt, _lastSyncAt) + _options.syncInterval : null;
    if (behind == null || idle == null) return behind ?? idle;
    return min(behind, idle);
  }

  /// Call when a snapshot should have arrived (after a successful join) but may have been lost.
  void expectBaseline(int now) {
    if (!_hasBaseline) _waitingSince ??= now;
  }

  List<OrderingAction> receiveSnapshot(SnapshotMessage snapshot, int now) {
    _lastActivityAt = now;
    _refused = null;
    if (_hasBaseline) {
      if (snapshot.ri == _ri && snapshot.se == _se) {
        // An older baseline of the stream we are already following would move the app backwards.
        if (snapshot.at < _position) return _nothing;
      } else if (_retired.any((left) => left.ri == snapshot.ri && left.se == snapshot.se)) {
        // A stream the client has left does not come back, so this snapshot was on its way for a long time. Following
        // it would show the app an old state, and events it already has a second time. It is kept for the one case in
        // which the server says otherwise (see confirmResynced).
        _refused = snapshot;
        return _nothing;
      }

      if (_couldHideKeptEvents(snapshot)) {
        // Held back, and the room is asked with the place; its answer carries the catch-up (see confirmInSync for the
        // other answer).
        _held = snapshot;
        _lastSyncAt = now;
        return const [SendSync()];
      }
    }

    return _accept(snapshot, now);
  }

  List<OrderingAction> receiveEvent(EventMessage event, int now) {
    _lastActivityAt = now;

    // Before any snapshot, or from another epoch or incarnation: it can only be placed once a snapshot arrives.
    if (!_hasBaseline || event.ri != _ri || event.se != _se) {
      _hold(event);
      _waitingSince ??= now;
      return _nothing;
    }

    if (event.seq <= _position) return _nothing;

    if (event.seq == _position + 1) {
      _position = event.seq;
      _reached(event);
      final actions = <OrderingAction>[ApplyEvent(event)];
      _drain(actions);
      _updateWaiting(now);
      return actions;
    }

    // A gap. Hold the event and give the missing ones a moment to arrive.
    _hold(event);
    _waitingSince ??= now;
    return _nothing;
  }

  /// The server answered a sync with "in-sync": this stream is the current one and nothing up to `seq` is missing.
  /// Returns what to apply: nothing, unless a snapshot was held back for the answer to this sync and can be applied now.
  List<OrderingAction> confirmInSync(int now) {
    _lastActivityAt = now;

    // Anything held from another epoch or incarnation is stale, because the server just confirmed which stream is
    // current. Keeping it would make the client ask for a sync again and again. Later events of this stream were sent
    // after the server answered, so they stay: the ones before them arrive, or the next sync brings a snapshot.
    _dropStale();

    // A snapshot was held back because kept events might have been missed. The server says the client has every event
    // sent to it, so none was: the events in between arrived while the sync was on its way. The snapshot's history
    // position is then the client's place, and the snapshot is applied unless it is older than where the client is by
    // now.
    final held = _held;
    _held = null;
    if (held != null && held.ri == _ri && held.se == _se) {
      if (held.at >= _position) return _accept(held, now);
      _history = max(_history, held.h ?? 0);
    }

    _updateWaiting(now);
    return _nothing;
  }

  /// The server answered a sync with "resynced": just before, it sent a snapshot of the stream that is current, and the
  /// reply says which one ([sent]). If that very snapshot was refused because it belongs to a stream the client had
  /// left, the client was wrong about which of the two streams is over (it had followed a late snapshot of an epoch it
  /// had never seen), and the snapshot is applied after all.
  List<OrderingAction> confirmResynced(SentSnapshot sent, int now) {
    // That a refused snapshot arrived after the sync was sent does not make it the answer: the answer can be lost, and
    // a late snapshot of the stream that really is over can arrive in its place. So it has to be the snapshot the reply
    // names, and a reply that names none (an older server) overrides nothing. Only the last snapshot to arrive is kept.
    final refused = _refused;
    if (refused == null || refused.ri != sent.ri || refused.se != sent.se || refused.at != sent.at) return _nothing;
    if (_couldHideKeptEvents(refused)) {
      // The sync named no place, since the client has seen no kept event. The next one does, and tick sends it.
      _held = refused;
      _refused = null;
      return _nothing;
    }

    return _accept(refused, now);
  }

  /// Call when [nextTick] has come. Returns a sync action when the client should check itself against the server.
  List<OrderingAction> tick(int now) {
    final next = nextTick;
    if (next == null || now < next) return _nothing;
    _lastSyncAt = now;
    return const [SendSync()];
  }

  /// True for a snapshot without a catch-up whose history has moved past the client's place: the room did not know that
  /// place. Kept events may have been missed, unless the snapshot is of the stream the client follows, at the very
  /// position the client has reached: then every event sent to this player is here already.
  bool _couldHideKeptEvents(SnapshotMessage snapshot) =>
      snapshot.ri == _ri &&
      snapshot.after == null &&
      (snapshot.h ?? 0) > _history &&
      !(snapshot.se == _se && snapshot.at == _position);

  void _reached(EventMessage event) {
    final h = event.h;
    if (h != null && h > _history) _history = h;
  }

  List<OrderingAction> _accept(SnapshotMessage snapshot, int now) {
    // The place belongs to an incarnation: a room created again under the same id starts its history over.
    final place = _hasBaseline && snapshot.ri == _ri ? _history : 0;

    // Of the catch-up, the app gets what it does not have yet. Events may be missing between the place and the catch-up
    // when the room says so, or when the catch-up was computed from a later place than the client's.
    var replayed = const <KeptEvent>[];
    var historyGap = false;
    final after = snapshot.after;
    if (after != null) {
      historyGap = snapshot.gap || after > place;
      replayed = [
        for (final kept in snapshot.missed)
          if (kept.h > place) kept,
      ];
    }

    _history = max(place, snapshot.h ?? 0);
    _held = null;

    if (_hasBaseline && (snapshot.ri != _ri || snapshot.se != _se)) {
      // The stream the client leaves here is over. Only the last few are remembered: a snapshot is not on its way for
      // as long as it takes a room to restart that often.
      _retired.add((ri: _ri!, se: _se!));
      if (_retired.length > _maxRetired) _retired.removeAt(0);
    }

    if (_retired.isNotEmpty) {
      _retired = [
        for (final left in _retired)
          if (left.ri != snapshot.ri || left.se != snapshot.se) left,
      ];
    }

    _refused = null;
    _ri = snapshot.ri;
    _se = snapshot.se;
    _position = snapshot.at;
    _hasBaseline = true;
    _dropStale();

    final actions = <OrderingAction>[ApplySnapshot(snapshot, replayed, historyGap: historyGap)];
    _drain(actions);
    _updateWaiting(now);
    return actions;
  }

  /// Keeps only the held events that can still follow in the current stream.
  void _dropStale() {
    if (_buffer.isEmpty) return;
    _buffer = [
      for (final event in _buffer)
        if (event.ri == _ri && event.se == _se && event.seq > _position) event,
    ];
    _bufferedBytes = _buffer.fold(0, (bytes, event) => bytes + event.size);
  }

  /// Takes one event out of the buffer.
  EventMessage _take(int index) {
    final event = _buffer.removeAt(index);
    _bufferedBytes -= event.size;
    return event;
  }

  void _hold(EventMessage event) {
    if (_buffer.any((held) => held.ri == event.ri && held.se == event.se && held.seq == event.seq)) return;
    _buffer.add(event);
    _bufferedBytes += event.size;
    while (_buffer.length > _options.maxBuffered ||
        (_bufferedBytes > _options.maxBufferedBytes && _buffer.length > 1)) {
      _take(0);
    }
  }

  void _drain(List<OrderingAction> actions) {
    while (_buffer.isNotEmpty) {
      final index = _buffer.indexWhere((e) => e.ri == _ri && e.se == _se && e.seq == _position + 1);
      if (index < 0) return;
      final event = _take(index);
      _position = event.seq;
      _reached(event);
      actions.add(ApplyEvent(event));
    }
  }

  void _updateWaiting(int now) {
    if (_buffer.isEmpty) {
      _waitingSince = null;
    } else {
      _waitingSince ??= now;
    }
  }
}
