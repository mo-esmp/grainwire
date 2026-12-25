import 'dart:async';
import 'dart:convert';

import 'package:grainwire/grainwire.dart';
import 'package:test/test.dart';

import 'support/scripted_gateway.dart';

// The client against a gateway the test scripts, in time the test controls. What needs a real server is in
// live_test.dart.

const unavailable = {'status': 'error', 'code': 'unavailable'};
const joinedReply = {'status': 'ok', 'code': 'joined'};

void main() {
  group('a room whose server restarted', () {
    scripted('does not show the app a late snapshot of an epoch the room has left', (gateway) {
      final (client: _, :room) = gateway.joined();
      final seen = watch(room);
      gateway
        ..deliver(changed(1, 1))
        // The room restarted on the server, and the client follows the new epoch.
        ..deliver(snapshotAt(0, 10, se: 'e2'))
        ..deliver(changed(1, 11, se: 'e2'))
        // What was still on its way from the old epoch: its snapshot, and an event the app already has.
        ..deliver(snapshot)
        ..deliver(changed(1, 1))
        ..deliver(changed(2, 12, se: 'e2'));
      expect(seen, ['S0', 'E1#1', 'S10', 'E11#1', 'E12#2']);
      expect(room.view, {'value': 10});
    });

    scripted('returns from a late snapshot of an older epoch when the server answers its sync', (gateway) {
      // The client joins in epoch e2. A snapshot of e1, which it never saw, arrives late and looks like a restart.
      final (client: _, :room) = gateway.joined(snapshotAt(4, 4, se: 'e2'));
      final seen = watch(room);
      gateway.deliver(snapshotAt(7, 70));

      // The server answers a sync with the snapshot of e2, the epoch that is current, and says in its reply which
      // snapshot that was. The room follows e2 again.
      final syncing = room.sync();
      final sync = gateway.untilSent('sys/sync', 1);
      gateway
        ..deliver(snapshotAt(5, 5, se: 'e2'))
        ..reply(sync, {'status': 'ok', 'code': 'resynced', 'ri': 'i1', 'se': 'e2', 'at': 5})
        ..got(syncing)
        ..deliver(changed(6, 6, se: 'e2'));
      expect(seen, ['S4', 'S70', 'S5', 'E6#6']);
    });

    scripted("C32: stays on its epoch when a sync's own snapshot is lost and a late one of an older epoch comes", (
      gateway,
    ) {
      final (client: _, :room) = gateway.joined();
      final seen = watch(room);
      gateway
        ..deliver(changed(1, 1))
        ..deliver(snapshotAt(0, 10, se: 'e2'))
        ..deliver(changed(1, 11, se: 'e2'));

      // The server answers a sync with a snapshot of e2 (at 3), which is lost. What arrives between the request and the
      // reply is a snapshot of e1 that was still on its way.
      final syncing = room.sync();
      final sync = gateway.untilSent('sys/sync', 1);
      gateway
        ..deliver(snapshot)
        ..reply(sync, {'status': 'ok', 'code': 'resynced', 'ri': 'i1', 'se': 'e2', 'at': 3})
        ..got(syncing)
        // The room is still on e2: nothing of e1 is shown a second time.
        ..deliver(changed(1, 1));
      expect(seen, ['S0', 'E1#1', 'S10', 'E11#1']);
      expect(room.view, {'value': 10});
    });

    scripted('C39: a sync of an earlier connection is not sent on the next one, and does not end the sync made there', (
      gateway,
    ) {
      final (client: _, :room) = gateway.joined();
      final first = room.sync();
      gateway
        ..untilSent('sys/sync', 1)
        ..reconnected()
        ..got(first)
        ..deliver(snapshotAt(0, 0, se: 'e2'))
        ..reply(gateway.untilSent('sys/join', 2), joinedReply);

      var over = false;
      final second = room.sync().whenComplete(() => over = true);
      final sync = gateway.untilSent('sys/sync', 2);
      // Past the first one's time, and not past the second one's.
      gateway.pass(4500);
      expect(over, isFalse);
      expect([for (final sent in gateway.sent('sys/sync').skip(1)) sent.cmd], everyElement(sync.cmd));
      gateway
        ..reply(sync, {'status': 'ok', 'code': 'in-sync'})
        ..got(second);
    });

    scripted('asks for a snapshot once a missing event has had its time', (gateway) {
      final (client: _, :room) = gateway.joined();
      final seen = watch(room);
      gateway
        ..deliver(changed(2, 2))
        ..pass(200);
      expect(gateway.sent('sys/sync'), isEmpty);
      gateway.pass(200);
      expect(gateway.sent('sys/sync').single.body, containsPair('seq', 0));

      // The event comes after all.
      gateway.deliver(changed(1, 1));
      expect(seen, ['S0', 'E1#1', 'E2#2']);
    });
  });

  group('a room the server put the player out of', () {
    for (final (reason, message, code) in [
      (ClosedReason.kicked, 'bye', 'not-member'),
      (ClosedReason.closed, 'done', 'room-not-found'),
    ]) {
      scripted('keeps the reason ${reason.name} when the reply to a request comes behind the notice', (gateway) {
        final (client: _, :room) = gateway.joined();
        final closed = <ClosedInfo>[];
        room.onClosed(closed.add);
        final adding = Outcome(room.request('add', {'amount': 1}));
        final command = gateway.untilSent('cmd/add', 1);

        // The gateway holds a reply that says the player is out until the room's own notice has gone out ahead of it.
        gateway
          ..deliver({
            't': r'$closed',
            'room': roomKey,
            'ri': 'i1',
            'd': {'reason': reason.name, 'message': message},
          })
          ..reply(command, {'status': 'error', 'code': code});

        expect(adding.value, isA<RoomException>());
        expect(closed.single.reason, reason);
        expect(closed.single.message, message);
        expect(room.isClosed, isTrue);
        expect(() => room.send('add'), throwsA(isA<RoomClosedException>()));
      });
    }
  });

  group('a join that fails', () {
    scripted('C31: leaves the room again when the server accepted it and only the reply was lost', (gateway) {
      final client = gateway.connected(requestTimeout: 1000);
      final joining = Outcome(client.join('counter', 'r1'));
      gateway
        ..untilSent('sys/join', 1)
        // The snapshot shows that the server has this connection in the room. The reply never comes.
        ..deliver(snapshot)
        ..pass(1100);
      expect(joining.value, isA<OutcomeUnknownException>());
      expect(gateway.sent('sys/leave'), hasLength(1));
    });

    scripted('C31: leaves the room again when no snapshot follows the reply', (gateway) {
      final client = gateway.connected(requestTimeout: 1000);
      final joining = Outcome(client.join('counter', 'r1'));
      gateway
        ..reply(gateway.untilSent('sys/join', 1), joinedReply)
        ..pass(1100);
      expect(joining.value, isA<OutcomeUnknownException>());
      expect(gateway.sent('sys/leave'), hasLength(1));
    });

    scripted('sends its cleanup again while no reply to it arrives', (gateway) {
      final client = gateway.connected(requestTimeout: 1000);
      final joining = Outcome(client.join('counter', 'r1'));
      gateway.pass(1100);
      expect(joining.value, isA<OutcomeUnknownException>());
      final first = gateway.untilSent('sys/leave', 1);
      expect(gateway.untilSent('sys/leave', 2).cmd, first.cmd);
    });

    scripted('does not send its cleanup again once the app has joined the room anew', (gateway) {
      final client = gateway.connected(requestTimeout: 1000);
      final failed = Outcome(client.join('counter', 'r1'));
      gateway.pass(1100);
      expect(failed.value, isA<OutcomeUnknownException>());
      expect(gateway.sent('sys/leave'), hasLength(1));

      // The server did the cleanup, but its reply is lost too. The app joins again at once, and this time it works.
      final room = gateway.join(client);
      final seen = watch(room);

      // A second copy of the old cleanup would take the new membership with it. None is sent, and the room goes on.
      gateway
        ..pass(6000)
        ..deliver(changed(1, 1));
      expect(gateway.sent('sys/leave'), hasLength(1));
      expect(seen, ['S0', 'E1#1']);
    });

    scripted('C36: does not send a leave again once the app has joined the room anew', (gateway) {
      final (:client, :room) = gateway.joined();

      // The server let the player go, but its reply is lost. The app joins again at once.
      final leaving = Outcome(room.leave());
      expect(gateway.sent('sys/leave'), hasLength(1));
      final again = gateway.join(client);
      expect(leaving.value, 'done');
      final seen = watch(again);

      // A second copy of the leave would take the new membership with it. None is sent, and the room goes on.
      gateway
        ..pass(6000)
        ..deliver(changed(1, 1));
      expect(gateway.sent('sys/leave'), hasLength(1));
      expect(seen, ['S0', 'E1#1']);
    });

    scripted('has nothing to leave when the server refused it', (gateway) {
      final client = gateway.connected();
      final joining = Outcome(client.join('counter', 'r1'));
      gateway
        ..reply(gateway.untilSent('sys/join', 1), {'status': 'rejected', 'code': 'room-full'})
        ..pass(1000);
      expect(joining.value, isA<RejectedException>().having((e) => e.code, 'code', 'room-full'));
      expect(gateway.sent('sys/leave'), isEmpty);
    });

    scripted('is refused before anything is sent when a name is not one the server takes', (gateway) {
      final client = gateway.connected();
      for (final (type, id) in [
        ('', 'r1'),
        ('counter', 'a/b'),
        ('counter', 'a\n'),
        ('counter', 'x' * 129),
        (r'$user', 'me'),
      ]) {
        final joining = Outcome(client.join(type, id));
        gateway.pass(0);
        expect(joining.value, isA<ArgumentError>(), reason: '$type/$id');
      }

      expect(gateway.published, isEmpty);
    });
  });

  group('a command answered with not-joined', () {
    scripted('waits while the join it needs cannot be done yet, and goes out again once the room is back', (gateway) {
      final (client: _, :room) = gateway.joined();
      final adding = Outcome(room.request('add', {'amount': 5}));
      final first = gateway.untilSent('cmd/add', 1);
      gateway
        ..reply(first, {'status': 'error', 'code': 'not-joined'})
        // The join the command needs fails for a passing reason, twice.
        ..reply(gateway.untilSent('sys/join', 2), unavailable);
      expect(gateway.sent('cmd/add'), hasLength(1));
      gateway.reply(gateway.untilSent('sys/join', 3), unavailable);

      // The room keeps trying, a little later each time, and the command is not sent to a room that is not joined.
      final last = gateway.untilSent('sys/join', 4);
      expect(gateway.sent('cmd/add'), hasLength(1));
      expect(adding.value, isNull);
      final joins = [for (final join in gateway.sent('sys/join')) join.at];
      expect(joins[2] - joins[1], inInclusiveRange(500, 600));
      expect(joins[3] - joins[2], inInclusiveRange(1000, 1100));

      // Back in the room: the command goes out again at once, and not when its retry comes round, under its own id.
      gateway
        ..deliver(snapshot)
        ..reply(last, joinedReply);
      expect(gateway.sent('cmd/add'), hasLength(2));
      final second = gateway.sent('cmd/add')[1];
      expect(second.cmd, first.cmd);
      gateway.reply(second, {'status': 'ok', 'd': 5});
      expect(adding.value, 5);
      expect(gateway.sent('sys/join'), hasLength(4));
    });

    scripted('does not start a join before the one that is already waiting for its next try', (gateway) {
      final (client: _, :room) = gateway.joined();
      final adding = Outcome(room.request('add', {'amount': 5}));
      gateway
        ..reply(gateway.untilSent('cmd/add', 1), {'status': 'error', 'code': 'not-joined'})
        ..reply(gateway.untilSent('sys/join', 2), unavailable);

      // A second command, made while the room waits to join again, waits for that join.
      final subtracting = Outcome(room.request('subtract', {'amount': 1}));
      expect(gateway.sent('sys/join'), hasLength(2));

      // Both commands go out once the room is back, each once.
      final rejoin = gateway.untilSent('sys/join', 3);
      gateway
        ..deliver(snapshot)
        ..reply(rejoin, joinedReply);
      expect(gateway.sent('cmd/add'), hasLength(2));
      expect(gateway.sent('cmd/subtract'), hasLength(1));
      gateway
        ..reply(gateway.sent('cmd/add')[1], {'status': 'ok', 'd': 5})
        ..reply(gateway.sent('cmd/subtract').single, {'status': 'ok', 'd': 4});
      expect((adding.value, subtracting.value), (5, 4));
      expect(gateway.sent('sys/join'), hasLength(3));
    });

    scripted('is not sent again by its retry while the room is still waiting to join', (gateway) {
      final (client: _, :room) = gateway.joined();
      final adding = Outcome(room.request('add', {'amount': 5}));
      final first = gateway.untilSent('cmd/add', 1);
      gateway.reply(first, {'status': 'error', 'code': 'not-joined'});

      // The join keeps failing for longer than the retry interval (3 s): 0.5 s, 1 s, 2 s, then 4 s.
      for (var attempt = 2; attempt <= 5; attempt++) {
        gateway.reply(gateway.untilSent('sys/join', attempt), unavailable);
      }

      final last = gateway.untilSent('sys/join', 6);
      expect(last.at - first.at, greaterThan(3000));
      expect(gateway.sent('cmd/add'), hasLength(1));
      gateway
        ..deliver(snapshot)
        ..reply(last, joinedReply);
      expect(gateway.sent('cmd/add'), hasLength(2));
      gateway.reply(gateway.sent('cmd/add')[1], {'status': 'ok', 'd': 5});
      expect(adding.value, 5);
    });
  });

  group('a rejoin', () {
    scripted('that the room cannot read ends the room as removed and is not tried again', (gateway) {
      final (client: _, :room) = gateway.joined();
      final closed = <ClosedInfo>[];
      room.onClosed(closed.add);
      gateway
        ..reconnected()
        ..reply(gateway.untilSent('sys/join', 2), {
          'status': 'rejected',
          'code': 'bad-payload',
          'reason': 'The payload could not be read.',
        });
      expect(room.closedReason, ClosedReason.removed);
      expect(closed.single.message, 'The payload could not be read.');
      gateway.pass(60000);
      expect(gateway.sent('sys/join'), hasLength(2));
    });

    scripted('of a room that is gone ends it as lost', (gateway) {
      final (client: _, :room) = gateway.joined();
      gateway
        ..reconnected()
        ..reply(gateway.untilSent('sys/join', 2), {'status': 'error', 'code': 'room-not-found'})
        ..pass(30000);
      expect(room.closedReason, ClosedReason.lost);
      expect(gateway.sent('sys/join'), hasLength(2));
    });

    scripted('is tried less and less often while the room cannot be reached', (gateway) {
      final (client: _, :room) = gateway.joined();
      gateway.reconnected();
      for (var attempt = 2; attempt <= 9; attempt++) {
        gateway.reply(gateway.untilSent('sys/join', attempt), unavailable);
      }

      expect(room.isClosed, isFalse);
      final joins = [for (final join in gateway.sent('sys/join').skip(1)) join.at];
      expect(
        [for (var i = 1; i < joins.length; i++) joins[i] - joins[i - 1]],
        [500, 1000, 2000, 4000, 8000, 15000, 15000],
      );
    });
  });

  group('a command sent without waiting for its reply', () {
    final notJoinedYet = throwsA(isA<NotConnectedException>().having((e) => e.message, 'message', contains('joined')));

    scripted('C37: fails when the app sends it the moment the client is connected again, and works once the room is', (
      gateway,
    ) {
      final (:client, :room) = gateway.joined();
      var tried = 0;
      client.onStateChange((state) {
        if (state != ClientState.connected) return;
        tried++;
        expect(() => room.send('add'), notJoinedYet);
      });
      gateway.reconnected();
      expect(tried, 1);

      // The snapshot of the join comes before its reply: a handler that is given it can send.
      final rejoin = gateway.untilSent('sys/join', 2);
      room.onSnapshot((view, _) {
        if (view['value'] == 1) room.send('add');
      });
      gateway.deliver(snapshotAt(1, 1));
      expect(gateway.sent('cmd/add').single.body['noreply'], isTrue);
      gateway.reply(rejoin, joinedReply);
      room.send('add');
      expect(gateway.sent('cmd/add'), hasLength(2));
    });

    scripted('C37: fails while the room could not be joined again yet', (gateway) {
      final (:client, :room) = gateway.joined();
      gateway
        ..reconnected()
        ..reply(gateway.untilSent('sys/join', 2), unavailable)
        ..pass(100);
      expect(client.state, ClientState.connected);
      expect(() => room.send('add'), notJoinedYet);
      gateway
        ..reply(gateway.untilSent('sys/join', 3), joinedReply)
        ..deliver(snapshot);
      room.send('add');
      expect(gateway.sent('cmd/add'), hasLength(1));
    });
  });

  group('the reconnect back-off', () {
    /// The connection ends, or an attempt fails. Returns how long the client waits before it tries again.
    int waitAfterEnd(ScriptedGateway gateway, [int? reasonCode]) {
      final attempts = gateway.connections.length;
      final endedAt = gateway.now;
      gateway.connection.end(reasonCode);
      while (gateway.connections.length == attempts) {
        if (gateway.now - endedAt > 60000) fail('The client did not try to reconnect within 60 s.');
        gateway.pass(25);
      }

      return gateway.connection.at - endedAt;
    }

    scripted('C28: is kept when every connection ends soon after it was made', (gateway) {
      gateway.connected(reconnectDelay: 100, maxReconnectDelay: 2000);
      final waits = <int>[];
      for (var i = 0; i < 6; i++) {
        waits.add(waitAfterEnd(gateway));
        gateway.connection.accept();
      }

      expect(waits, [100, 200, 400, 800, 1600, 2000]);
    });

    scripted('C28: starts again once a connection has lasted as long as the longest wait', (gateway) {
      gateway.connected(reconnectDelay: 100, maxReconnectDelay: 2000);
      expect(waitAfterEnd(gateway), 100);
      gateway.connection.accept();
      expect(waitAfterEnd(gateway), 200);
      gateway
        ..connection.accept()
        ..pass(2000);
      expect(waitAfterEnd(gateway), 100);
    });

    scripted('starts again, and asks for a new token, when the token expired', (gateway) {
      var tokens = 0;
      gateway.connected(reconnectDelay: 100, maxReconnectDelay: 2000, token: () => 't${++tokens}');
      expect(waitAfterEnd(gateway), 100);
      gateway.connection.accept();
      expect(waitAfterEnd(gateway), 200);
      gateway.connection.accept();
      expect(waitAfterEnd(gateway, 0xa0), 100);
      expect(gateway.connection.password, 't4');
      expect(gateway.connection.username, 'token');
    });

    scripted('is kept when the server closed the connection for another reason', (gateway) {
      gateway.connected(reconnectDelay: 100, maxReconnectDelay: 2000);
      expect(waitAfterEnd(gateway, 0xa0), 100);
      gateway.connection.accept();
      expect(waitAfterEnd(gateway), 200);
      gateway.connection.accept();
      expect(waitAfterEnd(gateway, 0x8b), 400);
    });

    scripted('goes on while the server cannot be reached or the token provider fails', (gateway) {
      var tokens = 0;
      gateway
        ..connected(
          reconnectDelay: 100,
          maxReconnectDelay: 2000,
          token: () => ++tokens == 4 ? throw StateError('no token') : 't$tokens',
        )
        ..pass(5000);

      // The first wait is short, because the connection had lasted. No attempt after it connects.
      expect(waitAfterEnd(gateway), 100);
      final attempts = [gateway.connection.at];
      for (final passed in [200, 1200, 1600, 2000]) {
        final failedAt = gateway.now;
        gateway
          ..connection.refuse(const ConnectException('Nobody there.'))
          ..pass(passed);
        attempts.add(gateway.connection.at - failedAt);
      }

      // The attempt after 400 ms had no token, so it opened no connection: 400 and 800 make one wait of 1,200.
      expect(attempts.skip(1), [200, 1200, 1600, 2000]);
    });

    scripted('gives up an attempt that takes too long', (gateway) {
      final client = gateway.connected();
      gateway.connection.end();
      gateway.pass(500);
      final hanging = gateway.connection;
      gateway.pass(10000);
      expect(hanging.closedByClient, isTrue);
      gateway
        ..pass(1000)
        ..connection.accept();
      expect(gateway.connections, hasLength(3));
      expect(client.state, ClientState.connected);
    });

    scripted('gives up a token that does not come, and asks for another', (gateway) {
      final tokens = <Completer<String>>[];
      final client = gateway.connected(
        token: () {
          tokens.add(Completer());
          return tokens.length == 1 ? 't1' : tokens.last.future;
        },
      );
      gateway.connection.end();
      gateway.pass(500 + 10000 + 1000);
      expect(tokens, hasLength(3));
      tokens[1].complete('t2');
      gateway.pass(0);
      expect(gateway.connections, hasLength(1));
      tokens[2].complete('t3');
      gateway.pass(0);
      expect(gateway.connection.password, 't3');
      gateway.connection.accept();
      expect(client.state, ClientState.connected);
    });
  });

  group('a command that waits for its reply across a reconnect', () {
    scripted('C29: goes out again once its room is joined again', (gateway) {
      final (client: _, :room) = gateway.joined();
      final adding = Outcome(room.request('add', {'amount': 5}));
      final first = gateway.untilSent('cmd/add', 1);
      gateway.reconnected();
      final rejoin = gateway.untilSent('sys/join', 2);
      expect(gateway.sent('cmd/add'), hasLength(1));
      gateway
        ..deliver(snapshot)
        ..reply(rejoin, joinedReply);
      expect(gateway.sent('cmd/add'), hasLength(2));
      expect(gateway.sent('cmd/add')[1].cmd, first.cmd);
      gateway.reply(gateway.sent('cmd/add')[1], {'status': 'ok', 'd': 5});
      expect(adding.value, 5);
    });

    scripted('C30: waits for a room that could not be joined again yet', (gateway) {
      final (client: _, :room) = gateway.joined();
      final adding = Outcome(room.request('add', {'amount': 5}));
      final first = gateway.untilSent('cmd/add', 1);

      // The join after the reconnect fails for a passing reason: the room is not joined, so the command stays back.
      gateway
        ..reconnected()
        ..reply(gateway.untilSent('sys/join', 2), unavailable);
      final rejoin = gateway.untilSent('sys/join', 3);
      expect(gateway.sent('cmd/add'), hasLength(1));
      gateway
        ..deliver(snapshot)
        ..reply(rejoin, joinedReply);
      expect(gateway.sent('cmd/add'), hasLength(2));
      expect(gateway.sent('cmd/add')[1].cmd, first.cmd);
      gateway.reply(gateway.sent('cmd/add')[1], {'status': 'ok', 'd': 5});
      expect(adding.value, 5);
    });

    scripted('C30: waits too when it is made while its room could not be joined again yet', (gateway) {
      final (client: _, :room) = gateway.joined();
      gateway
        ..reconnected()
        ..reply(gateway.untilSent('sys/join', 2), unavailable);

      // The room waits to join again. A command made now would only be answered with "not-joined".
      final adding = Outcome(room.request('add', {'amount': 5}));
      final impatient = Outcome(room.request('add', null, const Duration(milliseconds: 200)));
      gateway.pass(300);
      expect(impatient.value, isA<OutcomeUnknownException>());
      gateway.reply(gateway.untilSent('sys/join', 3), unavailable);
      final rejoin = gateway.untilSent('sys/join', 4);
      expect(gateway.sent('cmd/add'), isEmpty);
      expect(adding.value, isNull);

      // It goes out once, as soon as the room is back. The one whose time was up does not.
      gateway
        ..deliver(snapshot)
        ..reply(rejoin, joinedReply)
        ..reply(gateway.sent('cmd/add').single, {'status': 'ok', 'd': 5});
      expect(adding.value, 5);
    });

    scripted('fails when the room it waits for turns out to be gone', (gateway) {
      final (client: _, :room) = gateway.joined();
      gateway
        ..reconnected()
        ..reply(gateway.untilSent('sys/join', 2), unavailable);
      final adding = Outcome(room.request('add'));
      gateway.reply(gateway.untilSent('sys/join', 3), {'status': 'error', 'code': 'room-not-found'});
      expect(adding.value, isA<RoomClosedException>());
      gateway.pass(20000);
      expect(gateway.sent('cmd/add'), isEmpty);
    });

    scripted('goes out at once from a handler of the snapshot that shows the room is joined again', (gateway) {
      final (client: _, :room) = gateway.joined();
      gateway.reconnected();
      final rejoin = gateway.untilSent('sys/join', 2);
      final adding = <Outcome>[];
      room.onSnapshot((view, _) {
        if (view['value'] == 1) adding.add(Outcome(room.request('add')));
      });
      gateway.deliver(snapshotAt(1, 1));
      final command = gateway.sent('cmd/add').single;
      gateway.reply(rejoin, joinedReply);
      expect(gateway.sent('cmd/add'), hasLength(1));
      gateway.reply(command, {'status': 'ok', 'd': 5});
      expect(adding.single.value, 5);
    });

    scripted('does not wait for the other rooms of the client', (gateway) {
      const other = 'counter/r2';
      final (:client, :room) = gateway.joined();
      final joining = Outcome(client.join('counter', 'r2'));
      gateway
        ..deliver({...snapshot, 'room': other})
        ..reply(gateway.untilSent('sys/join', 2), joinedReply, room: other);
      expect(joining.value, isA<Room>());
      final adding = Outcome(room.request('add'));
      gateway
        ..reconnected()
        ..untilSent('sys/join', 4);

      // The other room does not answer. This one is back, and its command goes out, once.
      final rejoins = gateway.sent('sys/join').sublist(2);
      gateway
        ..deliver(snapshot)
        ..reply(rejoins.singleWhere((join) => join.topic == 'rooms/${room.key}/sys/join'), joinedReply);
      expect(gateway.sent('cmd/add'), hasLength(2));
      gateway.reply(rejoins.singleWhere((join) => join.topic == 'rooms/$other/sys/join'), joinedReply, room: other);
      expect(gateway.sent('cmd/add'), hasLength(2));
      gateway.reply(gateway.sent('cmd/add')[1], {'status': 'ok', 'd': 5});
      expect(adding.value, 5);
    });

    scripted('goes out again when the server could not reach the room', (gateway) {
      final (client: _, :room) = gateway.joined();
      final adding = Outcome(room.request('add', {'amount': 5}));
      final first = gateway.untilSent('cmd/add', 1);
      gateway.reply(first, unavailable);
      final second = gateway.untilSent('cmd/add', 2);
      expect(second.cmd, first.cmd);
      expect(second.at - first.at, inInclusiveRange(3000, 3100));
      gateway.reply(second, {'status': 'ok', 'd': 5});
      expect(adding.value, 5);
    });

    scripted('C35: is not sent again when its time ran out while the device slept', (gateway) {
      final (client: _, :room) = gateway.joined();
      final adding = Outcome(room.request('add', {'amount': 5}));
      gateway
        ..untilSent('cmd/add', 1)
        ..pass(1000)
        ..connection.end()
        // The timers stand still meanwhile. The one for the reconnect is the first to go on.
        ..sleep(660000)
        ..pass(500)
        ..connection.accept()
        ..deliver(snapshot)
        ..reply(gateway.untilSent('sys/join', 2), joinedReply);
      expect(adding.value, isA<OutcomeUnknownException>());
      gateway.pass(20000);
      expect(gateway.sent('cmd/add'), hasLength(1));
    });

    scripted('reports an unknown outcome at its own deadline, with or without a connection', (gateway) {
      final (client: _, :room) = gateway.joined();
      final short = Outcome(room.request('add', null, const Duration(seconds: 1)));
      final long = Outcome(room.request('add'));
      gateway
        ..pass(500)
        ..connection.end()
        ..pass(600);
      expect(short.value, isA<OutcomeUnknownException>());
      expect(long.value, isNull);
      gateway.pass(14000);
      expect(long.value, isA<OutcomeUnknownException>());
    });
  });

  group('close()', () {
    scripted('C41: reports an unknown outcome for a request that was sent, and not for one that was held back', (
      gateway,
    ) {
      final (:client, :room) = gateway.joined();
      final wasSent = Outcome(room.request('add'));
      final request = gateway.untilSent('cmd/add', 1);
      gateway.reconnected();
      final heldBack = Outcome(room.request('add'));
      client.close();
      gateway.pass(0);
      expect(wasSent.value, isA<OutcomeUnknownException>().having((e) => e.commandId, 'commandId', request.cmd));
      expect(heldBack.value, isA<NotConnectedException>());
      expect(gateway.sent('cmd/add'), hasLength(1));
    });
  });

  group('the MQTT quality of service', () {
    scripted('is 1 for requests and 0 for the inbox unless the app chooses otherwise', (gateway) {
      final client = gateway.connected();
      expect(gateway.connection.subscribed, [(topic: 'clients/c1/inbox', qos: 0)]);
      final room = gateway.join(client);
      Outcome(room.request('add'));
      room.send('add');
      gateway.untilSent('cmd/add', 2);
      expect([for (final published in gateway.published) published.qos], [1, 1, 1]);
      expect(gateway.published.last.body['noreply'], isTrue);
    });

    scripted('is what commandQos and inboxQos say, for every request and for the inbox', (gateway) {
      final client = gateway.connected(commandQos: 2, inboxQos: 2);
      expect(gateway.connection.subscribed.single.qos, 2);
      final room = gateway.join(client);
      Outcome(room.request('add'));
      gateway.untilSent('cmd/add', 2);
      expect([for (final published in gateway.published) published.qos], [2, 2, 2]);
    });

    scripted('fails a request at once, and sends nothing, when the server takes no message at commandQos', (gateway) {
      final client = gateway.connected(commandQos: 2, maximumQos: 1);
      final joining = Outcome(client.join('counter', 'r1'));
      gateway.pass(0);
      expect(joining.value, isA<NotSentException>());
      expect(gateway.published, isEmpty);
    });

    scripted('keeps waiting for a request that an earlier connection may have delivered', (gateway) {
      final client = gateway.connected(commandQos: 2, requestTimeout: 5000);
      final room = gateway.join(client);
      final adding = Outcome(room.request('add'));
      gateway
        ..untilSent('cmd/add', 1)
        ..reconnected(maximumQos: 1)
        ..pass(3000);
      expect(adding.value, isNull);
      gateway.pass(3000);
      expect(adding.value, isA<OutcomeUnknownException>());
      expect(gateway.sent('cmd/add'), hasLength(1));
      expect(() => room.send('add'), throwsA(isA<NotSentException>()));

      // The room is not joined again and again on this connection; the next one takes the join.
      gateway.pass(30000);
      expect(gateway.sent('sys/join'), hasLength(1));
      gateway
        ..reconnected()
        ..untilSent('sys/join', 2);
    });

    test('and the other options are checked before anything is sent', () async {
      final url = Uri.parse('ws://127.0.0.1:1/mqtt');
      await expectLater(GrainWireClient.connect(url: url, commandQos: 0), throwsRangeError);
      await expectLater(GrainWireClient.connect(url: url, commandQos: 3), throwsRangeError);
      await expectLater(GrainWireClient.connect(url: url, inboxQos: 3), throwsRangeError);
      await expectLater(GrainWireClient.connect(url: url, maxIncomingMessageBytes: 4095), throwsRangeError);
      await expectLater(GrainWireClient.connect(url: url, maxIncomingMessageBytes: 268435461), throwsRangeError);
      await expectLater(GrainWireClient.connect(url: url, inboxQos: -1), throwsRangeError);
      await expectLater(GrainWireClient.connect(url: url, gapWait: Duration.zero), throwsArgumentError);
      const tooLong = Duration(minutes: 5, milliseconds: 1);
      await expectLater(GrainWireClient.connect(url: url, requestTimeout: tooLong), throwsArgumentError);
      await expectLater(GrainWireClient.connect(url: Uri.parse('https://example.com')), throwsArgumentError);
    });
  });

  group('the protocol version', () {
    for (final versions in [
      <String>[],
      ['1'],
      ['1', '1'],
    ]) {
      scripted('C25: goes on with a server that names $versions', (gateway) {
        final connecting = gateway.connecting();
        gateway.connection.accept(versions: versions);
        final client = gateway.got(connecting);
        expect(client.state, ClientState.connected);
        expect(client.playerId, 'alice');
        expect(gateway.connection.subscribed, hasLength(1));
      });
    }

    for (final versions in [
      ['2'],
      ['1', '2'],
      ['2', '1'],
    ]) {
      scripted('C26: fails a first connection to a server that names $versions, and names both versions', (gateway) {
        final connecting = Outcome(gateway.connecting());
        gateway.connection.accept(versions: versions);
        expect(
          connecting.value,
          isA<ConnectException>()
              .having((e) => e.reasonCode, 'reasonCode', isNull)
              .having(
                (e) => e.message,
                'message',
                'The server speaks version 2 of the GrainWire protocol, and this client speaks version 1.',
              ),
        );
        expect(gateway.connection.subscribed, isEmpty);
        expect(gateway.connection.closedByClient, isTrue);
        gateway.pass(60000);
        expect(gateway.connections, hasLength(1));
      });
    }

    scripted('C27: keeps trying after a reconnect until a server speaks its own version', (gateway) {
      final (:client, room: _) = gateway.joined();
      gateway.connection.end();

      // Servers are being updated: the next few connections reach one that speaks version 2 only.
      for (final wait in [500, 1000, 2000]) {
        final endedAt = gateway.now;
        gateway.pass(wait);
        expect(gateway.connection.at - endedAt, wait);
        gateway.connection.accept(versions: ['2']);
        expect(gateway.connection.closedByClient, isTrue);
        expect(gateway.connection.subscribed, isEmpty);
        expect(client.state, ClientState.reconnecting);
      }

      expect(gateway.sent('sys/join'), hasLength(1));
      gateway
        ..pass(4000)
        ..connection.accept(versions: ['1']);
      expect(client.state, ClientState.connected);
      gateway.untilSent('sys/join', 2);
    });
  });

  group('a first connection', () {
    scripted('that is refused fails with the reason of the server', (gateway) {
      final connecting = Outcome(gateway.connecting());
      gateway.connection.refuse(const ConnectException('Not authorized.', 0x87));
      expect(connecting.value, isA<ConnectException>().having((e) => e.reasonCode, 'reasonCode', 0x87));
    });

    scripted('that takes too long fails, and is not tried again', (gateway) {
      final connecting = Outcome(gateway.connecting(connectTimeout: 2000));
      gateway.pass(2000);
      expect(connecting.value, isA<ConnectException>());
      expect(gateway.connection.closedByClient, isTrue);
      gateway.pass(60000);
      expect(gateway.connections, hasLength(1));
    });

    scripted('waits for its token no longer than for the rest', (gateway) {
      final token = Completer<String>();
      final connecting = Outcome(gateway.connecting(connectTimeout: 2000, token: () => token.future));
      gateway.pass(2000);
      expect(connecting.value, isA<ConnectException>());
      token.complete('late');
      gateway.pass(1000);
      expect(gateway.connections, isEmpty);
    });

    scripted("fails with the token provider's own error", (gateway) {
      final connecting = Outcome(gateway.connecting(token: () => throw StateError('signed out')));
      gateway.pass(0);
      expect(connecting.value, isA<StateError>());
      expect(gateway.connections, isEmpty);
    });
  });

  group('a message', () {
    scripted('that cannot be read is dropped, and the next one is not', (gateway) {
      final (client: _, :room) = gateway.joined();
      final seen = watch(room);
      for (final text in [
        '',
        '{',
        'null',
        '[]',
        '{"t":"changed"}',
        '{"t":"changed","room":"$roomKey"}',
        '{"t":1,"room":"$roomKey"}',
        '{"t":"\$snapshot","room":"$roomKey","ri":"i1","se":"e1","at":3}',
        '{"t":"\$presence","room":"$roomKey","ri":"i1","se":"e1","seq":1,"d":null}',
        '{"t":"changed","room":"counter/other","ri":"i1","se":"e1","seq":1}',
      ]) {
        gateway.deliverBytes(utf8.encode(text));
      }

      // The presence event names no player: it is not shown, and the stream goes on behind it.
      gateway
        ..deliverBytes([0xff, 0xfe])
        ..deliver(changed(2, 2));
      expect(seen, ['S0', 'E2#2']);
    });

    scripted('with data that JSON has no form for fails, and sends nothing', (gateway) {
      final (client: _, :room) = gateway.joined();
      final before = gateway.published.length;
      final adding = Outcome(room.request('add', {'when': Object()}));
      gateway.pass(0);
      expect(adding.value, isA<JsonUnsupportedObjectError>());
      expect(() => room.send('add', double.nan), throwsA(isA<JsonUnsupportedObjectError>()));
      expect(gateway.published, hasLength(before));
    });

    scripted('is not sent when 1,000 requests are waiting already', (gateway) {
      final (client: _, :room) = gateway.joined();
      final waiting = [for (var i = 0; i < 1000; i++) Outcome(room.request('add'))];
      final tooMany = Outcome(room.request('add'));
      gateway.pass(0);
      expect(tooMany.value, isA<NotSentException>());
      gateway.reply(gateway.sent('cmd/add').first, {'status': 'ok'});
      expect(waiting.first.value, 'done');
      Outcome(room.request('last'));
      gateway.untilSent('cmd/last', 1);
    });

    scripted('is not sent when 1,000 messages wait for the network already', (gateway) {
      final (client: _, :room) = gateway.joined();
      final waiting = Outcome(room.request('add'));
      gateway.connection.end();
      gateway
        ..pass(500)
        ..unacknowledged = 1000
        ..connection.accept();

      // The client's own messages have places of their own: the room is joined again.
      gateway
        ..deliver(snapshot)
        ..reply(gateway.untilSent('sys/join', 2), {'status': 'ok', 'code': 'joined'});
      expect(() => room.send('add'), throwsA(isA<NotSentException>()));
      final tooMany = Outcome(room.request('add'));
      gateway.pass(0);
      expect(tooMany.value, isA<NotSentException>());

      // One that may have arrived already keeps waiting, and goes out when there is room again.
      expect(waiting.value, isNull);
      expect(gateway.sent('cmd/add'), hasLength(1));
      gateway.unacknowledged = 0;
      expect(gateway.untilSent('cmd/add', 2).cmd, gateway.sent('cmd/add').first.cmd);
    });

    scripted('lets the room be joined again later when the network has no place for the join either', (gateway) {
      final (client: _, :room) = gateway.joined();
      gateway.connection.end();
      gateway
        ..pass(500)
        ..unacknowledged = 2000
        ..connection.accept()
        ..pass(400);
      expect(gateway.sent('sys/join'), hasLength(1));
      gateway
        ..unacknowledged = 0
        ..untilSent('sys/join', 2);
      expect(room.isClosed, isFalse);
    });
  });

  group('what a server can make the client keep', () {
    scripted('is limited for the events that wait for a missing one by their size too', (gateway) {
      final room = gateway.join(gateway.connected(maxIncomingMessageBytes: 4096));
      final seen = watch(room);

      // 16 times 4,096 bytes may wait: 16 of these events. The first is pushed out by the 17th.
      for (var seq = 2; seq <= 18; seq++) {
        gateway.deliverSized(changed(seq, seq), 4000);
      }

      gateway.deliver(changed(1, 1));
      final sync = gateway.untilSent('sys/sync', 1);
      expect(sync.body['seq'], 1);
      gateway
        ..deliver(snapshotAt(2, 2))
        ..reply(sync, {'status': 'ok', 'code': 'resynced', 'ri': 'i1', 'se': 'e1', 'at': 2});
      expect(seen, ['S0', 'E1#1', 'S2', for (var seq = 3; seq <= 18; seq++) 'E$seq#$seq']);
    });

    scripted('C43: is not more members than a snapshot could list', (gateway) {
      final room = gateway.join(gateway.connected(maxIncomingMessageBytes: 4096));
      var told = 0;
      room.onPresence((_) => told++);
      var seq = 0;
      String player(int number) => 'p${'$number'.padLeft(2, '0')}${'x' * 97}';
      void present(int number, [String status = 'online']) => gateway.deliver({
        't': r'$presence',
        'room': roomKey,
        'ri': 'i1',
        'se': 'e1',
        'seq': ++seq,
        'd': {'player': player(number), 'status': status, 'role': 'abcdefgh'},
      });
      List<String> names() => [for (final member in room.members) member.player.substring(0, 3)];

      // Each takes 128 bytes at least, so 32 of them fill a message.
      for (var number = 0; number < 40; number++) {
        present(number);
      }

      expect(told, 40);
      expect(names(), [for (var number = 0; number < 32; number++) player(number).substring(0, 3)]);

      // One that is there changes, one leaves, and another one takes the place.
      present(5, 'reconnecting');
      present(0, 'left');
      present(50);
      present(51);
      expect(told, 44);
      expect(names(), hasLength(32));
      expect(names().skip(30), ['p05', 'p50']);

      // A snapshot counts anew.
      seq = 50;
      gateway.deliver({
        ...snapshotAt(50, 0),
        'members': [
          {'player': player(1), 'role': 'abcdefgh', 'status': 'online'},
        ],
      });
      for (var number = 1; number < 40; number++) {
        present(number);
      }

      expect(names(), [for (var number = 1; number <= 32; number++) player(number).substring(0, 3)]);
    });
  });

  group('a handler', () {
    scripted('that throws stops neither the others nor the client, and its error goes to its own zone', (gateway) {
      final (client: _, :room) = gateway.joined();
      final errors = <Object>[];
      runZonedGuarded(() => room.on('changed', (_, _) => throw StateError('app bug')), (error, _) => errors.add(error));
      final seen = watch(room);
      gateway
        ..deliver(changed(1, 1))
        ..deliver(changed(2, 2));
      expect(seen, ['S0', 'E1#1', 'E2#2']);
      expect(errors, [isA<StateError>(), isA<StateError>()]);
    });

    scripted('is not called any more once it is removed, also while handlers are being called', (gateway) {
      final (client: _, :room) = gateway.joined();
      var calls = 0;
      late final void Function() remove;
      remove = room.on('changed', (_, _) {
        calls++;
        remove();
      });
      gateway
        ..deliver(changed(1, 1))
        ..deliver(changed(2, 2));
      expect(calls, 1);
    });

    scripted('of presence is told of joins, drops, returns and leaves, and members follow', (gateway) {
      final (client: _, :room) = gateway.joined();
      final seen = <String>[];
      room.onPresence((member) => seen.add('${member.player} ${member.status.name} of ${room.members.length}'));
      var seq = 0;
      for (final status in ['online', 'reconnecting', 'online', 'left']) {
        gateway.deliver({
          't': r'$presence',
          'room': roomKey,
          'ri': 'i1',
          'se': 'e1',
          'seq': ++seq,
          'd': {'player': 'bob', 'status': status, 'role': 'black'},
        });
      }

      expect(seen, ['bob online of 1', 'bob reconnecting of 1', 'bob online of 1', 'bob left of 0']);
      expect(() => room.members.add(room.you!), throwsUnsupportedError);
    });
  });
}
