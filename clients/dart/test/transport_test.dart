@TestOn('vm')
@Timeout(Duration(minutes: 1))
library;

import 'dart:async';
import 'dart:io';
import 'dart:typed_data';

import 'package:grainwire/grainwire.dart';
import 'package:grainwire/src/transport/mqtt_transport.dart';
import 'package:grainwire/src/transport/transport.dart';
import 'package:test/test.dart';

// The MQTT library behind the client, against tests/GrainWire.TestHost: what the scripted tests take for granted.

/// Passes TCP connections on to the test server, and can go silent like a network that is gone.
final class Network {
  Network._(this._listener, this._server) {
    _listener.listen(_pass);
  }

  static Future<Network> open(int server) async =>
      Network._(await ServerSocket.bind(InternetAddress.loopbackIPv4, 0), server);

  final ServerSocket _listener;
  final int _server;
  final List<Socket> _sockets = [];

  /// Connections made so far, and how many of them the client has closed.
  int opened = 0;
  int closed = 0;

  /// The connections that are there pass nothing on any more. New ones work.
  void loseConnections() => _silent = opened;
  int _silent = 0;

  int get port => _listener.port;

  Future<void> _pass(Socket client) async {
    final number = ++opened;
    final server = await Socket.connect(InternetAddress.loopbackIPv4, _server);
    _sockets.addAll([client, server]);
    void ended(Object? _) {
      closed++;
      server.destroy();
    }

    client.listen(
      (data) {
        if (number > _silent) server.add(data);
      },
      onDone: () => ended(null),
      onError: ended,
    );
    server.listen(
      (data) {
        if (number > _silent) client.add(data);
      },
      onDone: client.destroy,
      onError: (_) => client.destroy(),
    );
    unawaited(client.done.then((_) {}, onError: (_) {}));
    unawaited(server.done.then((_) {}, onError: (_) {}));
  }

  Future<void> close() async {
    await _listener.close();
    for (final socket in _sockets) {
      socket.destroy();
    }
  }
}

/// One connection to a server that the test plays itself: the MQTT packets the client sent, and a way to send it bytes.
final class PlayedConnection {
  PlayedConnection(this._socket) {
    _socket.listen((data) {
      _bytes.addAll(data as List<int>);
      // All the packets here are short, with a length of one byte.
      while (_bytes.length >= 2 && _bytes.length >= 2 + _bytes[1]) {
        packets.add(_bytes.sublist(0, 2 + _bytes[1]));
        _bytes.removeRange(0, 2 + _bytes[1]);
      }
    }, onDone: closed.complete);
  }

  final WebSocket _socket;
  final List<int> _bytes = [];
  final List<List<int>> packets = [];
  final Completer<void> closed = Completer();

  void send(List<int> bytes) => _socket.add(bytes);

  /// Accepts the connection and the subscription to the inbox.
  Future<void> accept() async {
    send([0x20, 3, 0, 0, 0]);
    await until(() => packets.length > 1, 'the subscription');
    send([0x90, 4, packets[1][2], packets[1][3], 0, 0]);
  }

  Future<void> close() => _socket.close();
}

/// A message of this many bytes in all, for a topic "a", at QoS 1 with packet id 9.
Uint8List message(int size) {
  final length = size - 4;
  return Uint8List(size)
    ..setAll(0, [0x32, length & 0x7f | 0x80, (length >> 7) & 0x7f | 0x80, length >> 14])
    ..setAll(4, [0, 1, 0x61, 0, 9, 0]);
}

/// Whether [part] is somewhere in [whole].
bool holds(List<int> whole, List<int> part) =>
    [for (var at = 0; at + part.length <= whole.length; at++) whole.sublist(at, at + part.length).join(',')]
        .contains(part.join(','));

Future<void> until(bool Function() condition, String what) async {
  final waited = Stopwatch()..start();
  while (!condition()) {
    if (waited.elapsed.inSeconds >= 10) fail('Timed out waiting for: $what');
    await Future<void>.delayed(const Duration(milliseconds: 5));
  }
}

void main() {
  late final int server;

  setUpAll(() async {
    final host = spawnHybridUri('support/test_host.dart');
    final messages = StreamIterator(host.stream);
    await messages.moveNext();
    server = (messages.current as num).toInt();
    // Runs after the last test, and before the runner ends the host's isolate, which a tearDownAll() would not.
    addTearDown(() {
      host.sink.add([0, 'stop']);
      return messages.moveNext();
    });
  });

  test('a network that went silent is found by resume(), and its socket is closed', () async {
    final network = await Network.open(server);
    addTearDown(network.close);
    final client = await GrainWireClient.connect(
      url: Uri.parse('ws://127.0.0.1:${network.port}/mqtt'),
      username: 'alice',
      reconnectDelay: const Duration(milliseconds: 100),
    );
    addTearDown(client.close);
    final room = await client.join('counter', 'silent-${DateTime.now().microsecondsSinceEpoch}', create: true);
    expect(await room.request('add', {'amount': 1}), 1);

    network.loseConnections();
    final states = <ClientState>[];
    final back = Completer<void>();
    client.onStateChange((state) {
      states.add(state);
      if (state == ClientState.connected) back.complete();
    });
    final waited = Stopwatch()..start();
    client.resume();
    final inFlight = room.request('add', {'amount': 1});
    await back.future.timeout(const Duration(seconds: 10));
    expect(waited.elapsedMilliseconds, inInclusiveRange(2900, 5000));
    expect(states, [ClientState.reconnecting, ClientState.connected]);
    expect(await inFlight, 2);
    expect((network.opened, network.closed), (2, 1));
  });

  group('the largest message a client accepts', () {
    late HttpServer played;
    late List<PlayedConnection> connections;

    setUp(() async {
      connections = [];
      played = await HttpServer.bind(InternetAddress.loopbackIPv4, 0);
      played.listen((request) async {
        final socket = await WebSocketTransformer.upgrade(request, protocolSelector: (_) => 'mqtt');
        connections.add(PlayedConnection(socket));
      });
    });

    tearDown(() async {
      for (final connection in connections) {
        await connection.close();
      }

      await played.close(force: true);
    });

    Future<GrainWireClient> connect(int largest) => GrainWireClient.connect(
      url: Uri.parse('ws://127.0.0.1:${played.port}/mqtt'),
      clientId: 'c1',
      reconnectDelay: const Duration(milliseconds: 10),
      maxIncomingMessageBytes: largest,
    );

    Future<PlayedConnection> arrived(int number) async {
      await until(
        () => connections.length >= number && connections[number - 1].packets.isNotEmpty,
        'connection $number',
      );
      return connections[number - 1];
    }

    test('C42: is announced, and a larger one ends the connection as soon as its length is there', () async {
      final connecting = connect(20000);
      final first = await arrived(1);
      // The Maximum Packet Size property of the CONNECT.
      expect(holds(first.packets[0], [0x27, 0, 0, 0x4e, 0x20]), isTrue);
      await first.accept();
      final client = await connecting;
      addTearDown(client.close);
      final states = <ClientState>[];
      client.onStateChange(states.add);

      // One of exactly that size, in two parts, which the client acknowledges.
      final exact = message(20000);
      first
        ..send(exact.sublist(0, 7000))
        ..send(exact.sublist(7000));
      await until(() => first.packets.any((packet) => packet[0] == 0x40 && packet[3] == 9), 'the acknowledgement');

      // Of a larger one only the start arrives.
      first.send(message(20001).sublist(0, 10));
      await (await arrived(2)).accept();
      await until(() => states.length == 2, 'the new connection');
      expect(states, [ClientState.reconnecting, ClientState.connected]);
      await first.closed.future.timeout(const Duration(seconds: 10));
    });

    test('C42: cannot be exceeded while connecting either', () async {
      final connecting = connect(20000);
      final refused = expectLater(
        connecting,
        throwsA(
          isA<ConnectException>().having(
            (error) => error.message,
            'message',
            'The server sent a message of 20001 bytes, and maxIncomingMessageBytes is 20000.',
          ),
        ),
      );
      (await arrived(1)).send(message(20001));
      await refused;
    });
  });

  test('messages count as waiting for the network until the server acknowledges them', () async {
    final played = await HttpServer.bind(InternetAddress.loopbackIPv4, 0);
    addTearDown(() => played.close(force: true));
    final arriving = played.first.then(WebSocketTransformer.upgrade).then(PlayedConnection.new);
    final connection = mqttTransport(
      TransportRequest(
        url: Uri.parse('ws://127.0.0.1:${played.port}/mqtt'),
        clientId: 'c1',
        keepAlive: const Duration(seconds: 60),
        largestPacket: 1048576,
        onMessage: (_) {},
        onClosed: (_) {},
      ),
    );
    addTearDown(connection.close);
    final opening = connection.open('alice', null);
    final server = await arriving;
    await until(() => server.packets.isNotEmpty, 'the CONNECT');
    server.send([0x20, 3, 0, 0, 0]);
    await opening;
    connection
      ..publish('a', '{}', 1)
      ..publish('a', '{}', 1);
    expect(connection.unacknowledged, 2);
    await until(() => server.packets.length == 3, 'both messages');
    final sent = server.packets[1];
    server.send([0x40, 2, sent[5], sent[6]]);
    await until(() => connection.unacknowledged == 1, 'the acknowledgement of one');
  });

  test('the reason the server gives for closing arrives', () async {
    final closed = Completer<int?>();
    final connection = mqttTransport(
      TransportRequest(
        url: Uri.parse('ws://127.0.0.1:$server/mqtt'),
        clientId: '0123456789abcdef0123456789abcdef',
        keepAlive: const Duration(seconds: 60),
        largestPacket: 1048576,
        onMessage: (_) {},
        onClosed: closed.complete,
      ),
    );
    final accepted = await connection.open('alice', 'expires-in-ms:500');
    expect(accepted.properties, containsPair('gw-protocol', ['1']));
    expect(accepted.maximumQos, 2);
    await connection.ping().timeout(const Duration(seconds: 2));
    expect(await closed.future.timeout(const Duration(seconds: 10)), 0xA0);
  });
}
