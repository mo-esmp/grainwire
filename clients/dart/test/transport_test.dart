@TestOn('vm')
@Timeout(Duration(minutes: 1))
library;

import 'dart:async';
import 'dart:io';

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

  test('the reason the server gives for closing arrives', () async {
    final closed = Completer<int?>();
    final connection = mqttTransport(
      TransportRequest(
        url: Uri.parse('ws://127.0.0.1:$server/mqtt'),
        clientId: '0123456789abcdef0123456789abcdef',
        keepAlive: const Duration(seconds: 60),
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
