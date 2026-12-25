import 'package:grainwire/grainwire.dart';
import 'package:test/test.dart';

import 'support/scripted_gateway.dart';

// A phone: the app leaves the screen, the device sleeps, the network changes.

const joinedReply = {'status': 'ok', 'code': 'joined'};

void main() {
  group('pause()', () {
    scripted('closes the connection, stops every timer and tells the app', (gateway) {
      final (:client, room: _) = gateway.joined();
      final states = <ClientState>[];
      client.onStateChange(states.add);
      client.pause();
      expect(gateway.connection.closedByClient, isTrue);
      expect(states, [ClientState.paused]);
      expect(gateway.async.pendingTimers, isEmpty);
      gateway.pass(3600000);
      expect(gateway.connections, hasLength(1));
      client.pause();
      expect(states, hasLength(1));
    });

    scripted('fails new requests, and keeps the ones that wait', (gateway) {
      final (:client, :room) = gateway.joined();
      final adding = Outcome(room.request('add', {'amount': 1}));
      final first = gateway.untilSent('cmd/add', 1);
      client.pause();
      final late = Outcome(room.request('add'));
      final joining = Outcome(client.join('counter', 'r2'));
      gateway.pass(2000);
      expect(late.value, isA<NotConnectedException>());
      expect(joining.value, isA<NotConnectedException>());
      expect(adding.value, isNull);

      // It goes out again under its own id once the room is back.
      gateway.resume(client);
      gateway.connection.accept();
      final rejoin = gateway.untilSent('sys/join', 2);
      expect(gateway.sent('cmd/add'), hasLength(1));
      gateway
        ..deliver(snapshot)
        ..reply(rejoin, joinedReply);
      expect(gateway.sent('cmd/add').last.cmd, first.cmd);
      gateway.reply(gateway.sent('cmd/add').last, {'status': 'ok', 'd': 1});
      expect(adding.value, 1);
    });

    scripted('stops an attempt to reconnect', (gateway) {
      final (:client, room: _) = gateway.joined();
      gateway.connection.end();
      client.pause();
      gateway.pass(60000);
      expect(gateway.connections, hasLength(1));
      gateway.resume(client);
      expect(gateway.connections, hasLength(2));
      gateway.pass(100);
      client.pause();
      expect(gateway.connection.closedByClient, isTrue);
      gateway.pass(60000);
      expect(gateway.connections, hasLength(2));
      expect(client.state, ClientState.paused);
    });
  });

  group('resume()', () {
    scripted('connects at once with a new token, and the rooms catch up', (gateway) {
      var tokens = 0;
      final client = gateway.connected(token: () => 't${++tokens}');
      final room = gateway.join(client);
      final seen = watch(room);
      client.pause();
      gateway.pass(20000);
      gateway.resume(client);
      expect(client.state, ClientState.reconnecting);
      gateway.pass(0);
      expect(gateway.connection.password, 't2');
      gateway.connection.accept();
      expect(client.state, ClientState.connected);
      final rejoin = gateway.untilSent('sys/join', 2);
      gateway
        ..deliver(snapshotAt(7, 7))
        ..reply(rejoin, joinedReply)
        ..deliver(changed(8, 8));
      expect(seen, ['S0', 'S7', 'E8#8']);
      expect(room.isClosed, isFalse);
    });

    scripted('C35: reports an unknown outcome for a request whose time ran out meanwhile, and never sends it again', (
      gateway,
    ) {
      final (:client, :room) = gateway.joined();
      final adding = Outcome(room.request('add'));
      gateway.untilSent('cmd/add', 1);
      client.pause();
      gateway.pass(60000);
      expect(adding.value, isNull);
      gateway.resume(client);
      expect(adding.value, isA<OutcomeUnknownException>());

      // The room is joined again before any timer runs. By now the server may have forgotten the command's id: sent again,
      // the command could run twice.
      gateway
        ..connection.accept()
        ..deliver(snapshot)
        ..reply(gateway.untilSent('sys/join', 2), joinedReply)
        ..pass(20000);
      expect(gateway.sent('cmd/add'), hasLength(1));
    });

    scripted('C35: reports an unknown outcome before the server forgets the command, however long the app would wait', (
      gateway,
    ) {
      final (:client, :room) = gateway.joined();
      final tooLong = Outcome(room.request('add', null, const Duration(minutes: 15)));
      gateway.pass(0);
      expect(tooLong.value, isA<ArgumentError>());
      final adding = Outcome(room.request('add', null, const Duration(minutes: 5)));
      gateway.untilSent('cmd/add', 1);
      client.pause();
      gateway
        ..pass(660000)
        ..resume(client)
        ..connection.accept()
        ..deliver(snapshot)
        ..reply(gateway.untilSent('sys/join', 2), joinedReply)
        ..pass(20000);
      expect(adding.value, isA<OutcomeUnknownException>());
      expect(gateway.sent('cmd/add'), hasLength(1));
    });

    scripted('does not wait for the back-off', (gateway) {
      final (:client, room: _) = gateway.joined();
      gateway.connection.end();
      gateway.resume(client);
      expect(gateway.connections, hasLength(2));

      // Called again while that attempt is young, it leaves it alone; an attempt that hangs is given up for a new one.
      gateway.resume(client);
      expect(gateway.connections, hasLength(2));
      final hanging = gateway.connection;
      gateway.pass(3000);
      gateway.resume(client);
      expect(hanging.closedByClient, isTrue);
      expect(gateway.connections, hasLength(3));
      gateway.connection.accept();
      expect(client.state, ClientState.connected);
    });

    scripted('goes on with the back-off when it cannot connect', (gateway) {
      final (:client, room: _) = gateway.joined();
      client.pause();
      gateway.resume(client);
      gateway
        ..connection.refuse(const ConnectException('No network.'))
        ..pass(500);
      expect(gateway.connections, hasLength(3));
      expect(client.state, ClientState.reconnecting);
    });

    scripted('checks a connection that is there, and keeps it when the server answers', (gateway) {
      final (:client, room: _) = gateway.joined();
      gateway.resume(client);
      expect(gateway.connection.pings, hasLength(1));
      final sync = gateway.sent('sys/sync').single;
      gateway
        ..reply(sync, {'status': 'ok', 'code': 'in-sync'})
        ..pass(10000);
      expect(gateway.connections, hasLength(1));
      expect(client.state, ClientState.connected);
    });

    scripted('replaces a connection on which no answer comes within 3 seconds', (gateway) {
      final (:client, room: _) = gateway.joined();
      final states = <ClientState>[];
      client.onStateChange(states.add);
      gateway.answersPings = false;
      final dead = gateway.connection;
      client
        ..resume()
        ..resume();
      expect(dead.pings, hasLength(1));
      gateway.pass(2900);
      expect(gateway.connections, hasLength(1));
      gateway.pass(100);
      expect(dead.closedByClient, isTrue);
      expect(gateway.connections, hasLength(2));
      gateway.connection.accept();
      gateway.untilSent('sys/join', 2);
      expect(states, [ClientState.reconnecting, ClientState.connected]);
    });

    scripted('does nothing on a closed client', (gateway) {
      final (:client, :room) = gateway.joined();
      final adding = Outcome(room.request('add'));
      client
        ..close()
        ..resume()
        ..pause()
        ..close();
      gateway.pass(60000);
      expect(client.state, ClientState.disconnected);
      expect(adding.value, isA<OutcomeUnknownException>());
      expect(gateway.connections, hasLength(1));
    });
  });

  group('a device that slept without the app saying so', () {
    scripted('checks the connection when its timer comes late', (gateway) {
      gateway.joined();
      gateway
        ..answersPings = false
        ..pass(1000)
        ..sleep(600000);
      expect(gateway.connection.pings, isEmpty);
      gateway.pass(15000);
      expect(gateway.connections.first.pings, hasLength(1));
      gateway.pass(3000);
      expect(gateway.connections, hasLength(2));
    });

    scripted('checks the connection as soon as the app does something', (gateway) {
      final (client: _, :room) = gateway.joined();
      gateway
        ..pass(1000)
        ..sleep(600000);
      Outcome(room.request('add'));
      gateway.pass(10);
      expect(gateway.connection.pings, hasLength(1));
      expect(gateway.sent('sys/sync'), hasLength(1));
    });

    scripted('does not check after a short sleep', (gateway) {
      gateway.joined();
      gateway
        ..pass(1000)
        ..sleep(3000)
        ..pass(20000);
      expect(gateway.connection.pings, isEmpty);
    });
  });

  group('a quiet client', () {
    scripted('wakes once per sync interval for all of its rooms', (gateway) {
      final client = gateway.connected();
      for (var i = 0; i < 20; i++) {
        final joining = client.join('counter', 'q$i');
        final key = 'counter/q$i';
        gateway
          ..deliver({...snapshot, 'room': key})
          ..reply(gateway.untilSent('sys/join', i + 1), joinedReply, room: key)
          ..got(joining);
      }

      final wakes = <int>{};
      var answered = 0;
      for (var passed = 0; passed < 60000; passed += 10) {
        gateway.pass(10);
        for (final sync in gateway.sent('sys/sync').skip(answered).toList()) {
          answered++;
          wakes.add(sync.at);
          gateway.reply(sync, {
            'status': 'ok',
            'code': 'in-sync',
          }, room: sync.topic.substring(6, sync.topic.length - 9));
        }
      }

      expect(answered, inInclusiveRange(60, 80));
      expect(wakes.length, lessThanOrEqualTo(4));
    });
  });
}
