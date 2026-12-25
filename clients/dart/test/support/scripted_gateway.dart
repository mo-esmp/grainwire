// ignore_for_file: discarded_futures, a scripted test looks at a future after letting time pass

import 'dart:async';
import 'dart:convert';
import 'dart:typed_data';

import 'package:fake_async/fake_async.dart';
import 'package:grainwire/grainwire.dart';
import 'package:grainwire/src/client.dart' show connectThrough;
import 'package:grainwire/src/settings.dart';
import 'package:grainwire/src/transport/transport.dart';
import 'package:test/test.dart';

typedef Json = Map<String, dynamic>;

/// The room of most tests here.
const roomKey = 'counter/r1';

Json snapshotAt(int at, int value, {String se = 'e1'}) => {
  't': r'$snapshot',
  'room': roomKey,
  'ri': 'i1',
  'se': se,
  'at': at,
  'd': {'value': value},
  'members': <Json>[],
  'you': {'player': 'alice', 'status': 'online'},
};

Json changed(int seq, int value, {String se = 'e1'}) => {
  't': 'changed',
  'room': roomKey,
  'ri': 'i1',
  'se': se,
  'seq': seq,
  'd': {'value': value},
};

final snapshot = snapshotAt(0, 0);

/// What the client has published.
final class Published {
  Published(this.topic, this.body, this.qos, this.at);

  final String topic;
  final Json body;
  final int qos;
  final int at;

  String get cmd => body['cmd'] as String;
}

/// A connection the client asked for. The test decides what comes of it.
final class ScriptedConnection implements TransportConnection {
  ScriptedConnection(this.gateway, this.request, this.at);

  final ScriptedGateway gateway;
  final TransportRequest request;

  /// When the client asked for it.
  final int at;
  final Completer<Accepted> _opened = Completer();
  final List<Completer<void>> pings = [];
  final List<({String topic, int qos})> subscribed = [];
  String? username;
  String? password;
  bool closedByClient = false;

  /// The server accepts the connection. It names each of [versions] as its protocol version, in a property of its own.
  void accept({
    Map<String, String> properties = const {'gw-player': 'alice'},
    List<String> versions = const [],
    int maximumQos = 2,
  }) {
    _opened.complete((
      properties: {
        for (final MapEntry(:key, :value) in properties.entries) key: [value],
        if (versions.isNotEmpty) 'gw-protocol': versions,
      },
      maximumQos: maximumQos,
    ));
    gateway.async.flushMicrotasks();
  }

  void refuse(ConnectException error) {
    _opened.completeError(error);
    gateway.async.flushMicrotasks();
  }

  /// The connection ends, as the server's DISCONNECT says when it has a [reasonCode].
  void end([int? reasonCode]) {
    request.onClosed(reasonCode);
    gateway.async.flushMicrotasks();
  }

  @override
  Future<Accepted> open(String username, String? password) {
    this.username = username;
    this.password = password;
    return _opened.future;
  }

  @override
  int get unacknowledged => gateway.unacknowledged;

  @override
  Future<void> subscribe(String topic, int qos) async => subscribed.add((topic: topic, qos: qos));

  @override
  void publish(String topic, String payload, int qos) =>
      gateway.published.add(Published(topic, jsonDecode(payload) as Json, qos, gateway.now));

  @override
  Future<void> ping() {
    final answered = Completer<void>();
    pings.add(answered);
    if (gateway.answersPings) answered.complete();
    return answered.future;
  }

  @override
  void close() {
    closedByClient = true;
    if (!_opened.isCompleted) _opened.completeError(const ConnectException('Closed.'));
  }
}

/// A gateway the test scripts: it records what the client does, and the test decides what comes back. Time stands
/// still until the test lets it pass.
final class ScriptedGateway {
  ScriptedGateway(this.async);

  final FakeAsync async;
  final List<ScriptedConnection> connections = [];
  final List<Published> published = [];
  bool answersPings = true;

  /// How many of the client's messages wait for an acknowledgement, as the connection says.
  int unacknowledged = 0;
  GrainWireClient? _client;

  /// How long the device has slept: the client's clock goes on then, and its timers do not.
  int _asleep = 0;

  /// What the client's clock says.
  int get now => async.elapsed.inMilliseconds + _asleep;

  ScriptedConnection get connection => connections.last;

  TransportConnection _open(TransportRequest request) {
    final connection = ScriptedConnection(this, request, now);
    connections.add(connection);
    return connection;
  }

  /// Starts to connect. The random spread of the back-off is in its middle: every wait is exactly the delay.
  Future<GrainWireClient> connecting({
    FutureOr<String?> Function()? token,
    void Function(UserChannel)? onUserChannel,
    int requestTimeout = 15000,
    int reconnectDelay = 500,
    int maxReconnectDelay = 15000,
    int connectTimeout = 10000,
    int maxIncomingMessageBytes = 1048576,
    int commandQos = 1,
    int inboxQos = 0,
  }) {
    final client = connectThrough(
      _open,
      Settings(
        url: Uri.parse('ws://gateway.test/mqtt'),
        clientId: 'c1',
        token: token,
        requestTimeout: Duration(milliseconds: requestTimeout),
        reconnectDelay: Duration(milliseconds: reconnectDelay),
        maxReconnectDelay: Duration(milliseconds: maxReconnectDelay),
        connectTimeout: Duration(milliseconds: connectTimeout),
        maxIncomingMessageBytes: maxIncomingMessageBytes,
        commandQos: commandQos,
        inboxQos: inboxQos,
      ),
      onUserChannel: onUserChannel,
      clock: () => now,
      jitter: () => 0.5,
    );
    client.then((client) => _client = client).ignore();
    async.flushMicrotasks();
    return client;
  }

  /// A connected client.
  GrainWireClient connected({
    FutureOr<String?> Function()? token,
    int requestTimeout = 15000,
    int reconnectDelay = 500,
    int maxReconnectDelay = 15000,
    int maxIncomingMessageBytes = 1048576,
    int commandQos = 1,
    int inboxQos = 0,
    int maximumQos = 2,
  }) {
    final client = connecting(
      token: token,
      requestTimeout: requestTimeout,
      reconnectDelay: reconnectDelay,
      maxReconnectDelay: maxReconnectDelay,
      maxIncomingMessageBytes: maxIncomingMessageBytes,
      commandQos: commandQos,
      inboxQos: inboxQos,
    );
    connection.accept(maximumQos: maximumQos);
    return got(client);
  }

  /// A client that has joined the room and has its first snapshot.
  ({GrainWireClient client, Room room}) joined([Json? first]) {
    final client = connected();
    return (client: client, room: join(client, first));
  }

  Room join(GrainWireClient client, [Json? first]) {
    final joins = sent('sys/join').length;
    final joining = client.join('counter', 'r1');
    deliver(first ?? snapshot);
    reply(untilSent('sys/join', joins + 1), {'status': 'ok', 'code': 'joined'});
    return got(joining);
  }

  /// The connection drops and the next one is accepted. The client then joins its rooms again.
  void reconnected({Map<String, String> properties = const {'gw-player': 'alice'}, int maximumQos = 2}) {
    final before = connections.length;
    connection.end();
    pass(1000);
    expect(connections, hasLength(before + 1), reason: 'the client reconnects within a second');
    connection.accept(properties: properties, maximumQos: maximumQos);
  }

  /// What the client has published to topics ending in `path`, oldest first.
  List<Published> sent(String path) => [
    for (final published in published)
      if (published.topic.endsWith('/$path')) published,
  ];

  void deliver(Json message) {
    connection.request.onMessage(utf8.encode(jsonEncode(message)));
    async.flushMicrotasks();
  }

  /// Delivers a message that has this many bytes, with something in it that the client ignores.
  void deliverSized(Json message, int bytes) {
    final pad = 'x' * (bytes - jsonEncode({...message, 'pad': ''}).length);
    deliver({...message, 'pad': pad});
  }

  void deliverBytes(List<int> payload) {
    connection.request.onMessage(Uint8List.fromList(payload));
    async.flushMicrotasks();
  }

  void reply(Published to, Json answer, {String room = roomKey}) =>
      deliver({'t': r'$reply', 'room': room, 'cmd': to.cmd, ...answer});

  void resume(GrainWireClient client) {
    client.resume();
    async.flushMicrotasks();
  }

  void pass(int milliseconds) => async.elapse(Duration(milliseconds: milliseconds));

  /// The device sleeps: the clock goes on, the timers do not.
  void sleep(int milliseconds) => _asleep += milliseconds;

  /// Lets time pass until the client has published `count` messages to `path`.
  Published untilSent(String path, int count) {
    for (var passed = 0; sent(path).length < count; passed += 10) {
      if (passed >= 20000) fail('The client did not publish $path number $count within 20 s.');
      pass(10);
    }

    return sent(path)[count - 1];
  }

  /// The value of a future that is complete by now.
  T got<T>(Future<T> future) {
    late T value;
    var done = false;
    future.then((v) {
      value = v;
      done = true;
    }, onError: (Object error, StackTrace trace) => fail('failed with $error\n$trace'));
    async.flushMicrotasks();
    expect(done, isTrue, reason: 'the future is complete');
    return value;
  }
}

/// Keeps what a future comes to, for a look at it later: null while it is pending.
final class Outcome {
  Outcome(Future<Object?> future) {
    future.then((value) => this.value = value ?? 'done', onError: (Object error) => value = error);
  }

  Object? value;
}

/// Runs a test against a scripted gateway, in time that the test controls.
void scripted(String description, void Function(ScriptedGateway gateway) body) => test(description, () {
  fakeAsync((async) {
    final gateway = ScriptedGateway(async);
    body(gateway);
    gateway._client?.close();
    async.flushMicrotasks();
    expect(async.pendingTimers, isEmpty, reason: 'a closed client leaves no timer behind');
  });
});

/// Records what a room shows the app: "S5" is a snapshot with value 5, "E6#2" an event with sequence number 2, "E6h9r" a
/// replayed one at history position 9, and "S5!" a snapshot that tells of a gap.
List<String> watch(Room room) {
  final seen = <String>[];
  room
    ..onSnapshot((view, info) => seen.add('S${view['value']}${info.historyGap ? '!' : ''}'))
    ..on('changed', (data, meta) {
      final position = meta.historyPosition == null ? '' : 'h${meta.historyPosition}';
      seen.add('E${data['value']}${meta.replayed ? '' : '#${meta.seq}'}$position${meta.replayed ? 'r' : ''}');
    });
  return seen;
}
