@Timeout(Duration(minutes: 2))
library;

import 'dart:async';
import 'dart:math';

import 'package:grainwire/grainwire.dart';
import 'package:test/test.dart';

// These tests run the real client against a real GrainWire server (tests/GrainWire.TestHost), which also loses messages
// and cuts connections on purpose. They run on the Dart VM and in a browser: `dart test -p vm,chrome`.

late final int port;
late final void Function(Object?) _ask;
final Map<int, Completer<String>> _answers = {};
final List<GrainWireClient> _opened = [];
final _random = Random();

/// A control request to the test server. Returns its answer.
Future<String> control(String path) {
  final id = _answers.length;
  final answer = _answers[id] = Completer();
  _ask([id, path]);
  return answer.future;
}

Future<void> drop(GrainWireClient client, String type, int count) =>
    control('drop?clientId=${client.clientId}&type=${Uri.encodeQueryComponent(type)}&count=$count');

Future<void> disconnect(GrainWireClient client) => control('disconnect?clientId=${client.clientId}');

Future<String> notify(String player, String game, {required bool keep, int pad = 0}) =>
    control('notify?player=$player&name=invite&game=$game&keep=$keep&pad=$pad');

String newId() => [for (var i = 0; i < 32; i++) _random.nextInt(16).toRadixString(16)].join();

Future<GrainWireClient> open(
  String player, {
  FutureOr<String?> Function()? token,
  void Function(UserChannel)? onUserChannel,
  int syncInterval = 15000,
  int requestTimeout = 15000,
  int retryInterval = 3000,
  int reconnectDelay = 100,
  int maxReconnectDelay = 500,
  int maxIncomingMessageBytes = 1048576,
  int qos = -1,
}) async {
  final client = await GrainWireClient.connect(
    url: Uri.parse('ws://127.0.0.1:$port/mqtt'),
    username: player,
    token: token,
    clientId: newId(),
    onUserChannel: onUserChannel,
    syncInterval: Duration(milliseconds: syncInterval),
    requestTimeout: Duration(milliseconds: requestTimeout),
    retryInterval: Duration(milliseconds: retryInterval),
    reconnectDelay: Duration(milliseconds: reconnectDelay),
    maxReconnectDelay: Duration(milliseconds: maxReconnectDelay),
    maxIncomingMessageBytes: maxIncomingMessageBytes,
    commandQos: qos < 0 ? 1 : qos,
    inboxQos: qos < 0 ? 0 : qos,
  );
  _opened.add(client);
  return client;
}

Future<void> until(bool Function() condition, String what, {int seconds = 10}) async {
  final waited = Stopwatch()..start();
  while (!condition()) {
    if (waited.elapsed.inSeconds >= seconds) fail('Timed out waiting for: $what');
    await pause(20);
  }
}

Future<void> pause(int milliseconds) => Future.delayed(Duration(milliseconds: milliseconds));

/// What a room of the test server shows the app.
final class Seen {
  Seen(Room room) {
    room
      ..onSnapshot((view, _) {
        snapshots.add(view['value'] as int);
        values.add(view['value'] as int);
      })
      ..on('changed', (data, meta) {
        values.add(data['value'] as int);
        seqs.add(meta.seq);
      })
      ..on('said', (data, meta) {
        said.add(meta.replayed ? '${data['text']} (replayed)' : data['text'] as String);
        positions.add(meta.historyPosition ?? 0);
      })
      ..onPresence(presence.add);
  }

  final List<int> values = [];
  final List<int> seqs = [];
  final List<int> snapshots = [];
  final List<String> said = [];
  final List<int> positions = [];
  final List<Member> presence = [];

  bool saw(String player, PresenceStatus status) => count(player, status) > 0;

  int count(String player, PresenceStatus status) =>
      presence.where((member) => member.player == player && member.status == status).length;
}

const one = {'amount': 1};

/// A client that stays away for longer than it takes the "quick" and "quiet" rooms to remove a member. That is half a
/// second of grace after the room hears of the lost connection, which it does at once or, when that call is lost, when
/// the gateway's lease runs out 0.9 s later. The first reconnect comes after 0.75 to 1.25 times the delay.
Future<GrainWireClient> openAwayForLong(String player) => open(player, reconnectDelay: 3000, maxReconnectDelay: 4000);

void main() {
  setUpAll(() async {
    final host = spawnHybridUri('support/test_host.dart');
    _ask = host.sink.add;
    // Runs after the last test, and before the runner ends the host's isolate, which a tearDownAll() would not.
    addTearDown(() => control('stop'));
    final started = Completer<int>();
    host.stream.listen((message) {
      switch (message) {
        case final num ready:
          started.complete(ready.toInt());
        case [final num id, final String text]:
          _answers[id.toInt()]!.complete(text);
      }
    });
    port = await started.future;
  });

  tearDown(() {
    for (final client in _opened) {
      client.close();
    }

    _opened.clear();
  });

  // Some of these tests run twice: with the client's defaults (commands at QoS 1, the inbox at QoS 0), and with both at
  // QoS 2, which the gateway honours in both directions.
  for (final (name, qos) in [('the default QoS', -1), ('QoS 2 both ways', 2)]) {
    test('C01: joins, sends commands and receives events in order ($name)', () async {
      final id = newId();
      final alice = await open('alice', qos: qos);
      final bob = await open('bob', qos: qos);
      expect(alice.playerId, 'alice');

      final aliceRoom = await alice.join('counter', id, create: true, options: {'start': 10});
      expect(aliceRoom.view, allOf(containsPair('value', 10), containsPair('viewer', 'alice')));
      expect(aliceRoom.you, const Member(player: 'alice', role: 'owner', status: PresenceStatus.online));
      final bobRoom = await bob.join('counter', id, data: {'role': 'spectator'});
      expect(bobRoom.you?.role, 'spectator');
      expect({for (final member in bobRoom.members) member.player}, {'alice', 'bob'});
      await until(() => aliceRoom.members.length == 2, 'alice sees bob join');

      final seen = Seen(bobRoom);
      for (var i = 1; i <= 20; i++) {
        expect(await aliceRoom.request('add', one), 10 + i);
      }

      await until(() => seen.seqs.length == 20, 'bob receives 20 events');
      expect(seen.seqs, [for (var i = 1; i <= 20; i++) i]);
      expect(seen.values.skip(1), [for (var i = 1; i <= 20; i++) 10 + i]);

      // Joining again returns the same room object.
      expect(await bob.join('counter', id), same(bobRoom));
    });

    test('C05: reconnects by itself, gets the state back, and goes on without duplicates ($name)', () async {
      final id = newId();
      final alice = await open('alice', qos: qos);
      final bob = await open('bob', qos: qos);
      final aliceRoom = await alice.join('counter', id, create: true);
      final bobRoom = await bob.join('counter', id);
      final bobSees = Seen(bobRoom);
      final aliceSees = Seen(aliceRoom);
      final states = <ClientState>[];
      bob.onStateChange(states.add);

      await aliceRoom.request('add', one);
      await disconnect(bob);
      await until(() => states.contains(ClientState.reconnecting), 'bob notices the drop');
      await aliceRoom.request('add', one); // bob misses this one, or gets it right after he is back
      await until(() => states.last == ClientState.connected, 'bob reconnects');
      await until(() => bobSees.snapshots.length >= 2, 'bob gets a new snapshot');
      await until(() => bobSees.values.last == 2, 'bob has the missed change');
      await until(() => aliceSees.saw('bob', PresenceStatus.online), 'alice sees bob back');
      await aliceRoom.request('add', one);
      await until(() => bobSees.values.last == 3, 'bob receives the next event');

      // What the app saw never went backwards and never repeated an event.
      expect(bobSees.values, [...bobSees.values]..sort());
      expect(bobSees.seqs.toSet(), hasLength(bobSees.seqs.length));
      expect(aliceSees.saw('bob', PresenceStatus.left), isFalse);
    });

    test('C08: sends a request again whose reply was lost, and the command still runs once ($name)', () async {
      final alice = await open('alice', retryInterval: 300, qos: qos);
      final room = await alice.join('pcounter', newId(), create: true);
      await drop(alice, r'$reply', 1);
      expect(await room.request('add', {'amount': 5}), 5);
      expect(await room.request('add', {'amount': 0}), 5);
    });
  }

  test('C02: completes a join only once the room has its first snapshot, even when that snapshot is lost', () async {
    final id = newId();
    final alice = await open('alice');
    await drop(alice, r'$snapshot', 1);

    // Two callers at once share the join and get the same, ready room.
    final [room, other] = await Future.wait([
      for (var i = 0; i < 2; i++) alice.join('counter', id, create: true, options: {'start': 4}),
    ]);
    expect(other, same(room));
    expect(room.view, containsPair('value', 4));
    expect(room.you?.role, 'owner');
    expect(await room.request('add', one), 5);
  });

  test('C03: reports refusals and failures as different errors', () async {
    Matcher rejected(String code) => throwsA(isA<RejectedException>().having((e) => e.code, 'code', code));
    Matcher failed(String code) => throwsA(isA<RoomException>().having((e) => e.code, 'code', code));
    final alice = await open('alice');
    await expectLater(alice.join('counter', newId()), failed('room-not-found'));
    await expectLater(alice.join('no-such-type', newId(), create: true), throwsA(isA<RoomException>()));
    await expectLater(alice.join('counter', newId(), create: true, options: {'deny': true}), rejected('create-denied'));

    final room = await alice.join('counter', newId(), create: true);
    await expectLater(
      room.request('add-then-reject', {'amount': 5}),
      throwsA(isA<RejectedException>().having((e) => (e.code, e.reason), 'code and reason', ('custom-code', 'nope'))),
    );
    await expectLater(room.request('add-then-throw', {'amount': 5}), failed('handler-error'));
    await expectLater(room.request('no-such-command'), throwsA(anything));
    expect(await room.request('add', one), 1); // none of the above changed anything

    final url = Uri.parse('ws://127.0.0.1:$port/mqtt');
    await expectLater(
      GrainWireClient.connect(url: url, username: 'x', clientId: 'short'),
      throwsA(isA<ConnectException>().having((e) => e.reasonCode, 'reasonCode', 0x85)),
    );
  });

  test('fails to connect with an error of its own when nobody answers', () async {
    await expectLater(
      GrainWireClient.connect(url: Uri.parse('ws://127.0.0.1:1/mqtt')),
      throwsA(isA<ConnectException>().having((e) => e.reasonCode, 'reasonCode', isNull)),
    );
  });

  test('C04: follows presence: reconnecting, and leaving', () async {
    final id = newId();
    final alice = await open('alice');
    final bob = await open('bob');
    final aliceRoom = await alice.join('short-grace', id, create: true);
    final seen = Seen(aliceRoom);
    await bob.join('short-grace', id);
    await until(() => seen.saw('bob', PresenceStatus.online), 'bob online');

    bob.close();
    await until(() => seen.saw('bob', PresenceStatus.reconnecting), 'bob reconnecting');
    expect(aliceRoom.members.firstWhere((m) => m.player == 'bob').status, PresenceStatus.reconnecting);
    await until(() => seen.saw('bob', PresenceStatus.left), 'bob left');
    expect([for (final member in aliceRoom.members) member.player], ['alice']);
  });

  test('C06: converges when the last event is lost and the room goes quiet', () async {
    final id = newId();
    final alice = await open('alice');
    final bob = await open('bob', syncInterval: 800);
    final aliceRoom = await alice.join('counter', id, create: true);
    final seen = Seen(await bob.join('counter', id));
    await drop(bob, 'changed', 1);
    await aliceRoom.request('add', {'amount': 7});
    await until(() => seen.snapshots.contains(7), 'bob catches up through a sync', seconds: 6);
    expect(seen.seqs, isEmpty); // the event itself was never delivered; its effect arrived with the snapshot
    await aliceRoom.request('add', one);
    await until(() => seen.values.last == 8, 'events continue after the snapshot');
  });

  test('C07: repairs a gap in the middle of the stream', () async {
    final id = newId();
    final alice = await open('alice');
    final bob = await open('bob');
    final aliceRoom = await alice.join('counter', id, create: true);
    final seen = Seen(await bob.join('counter', id));
    await aliceRoom.request('add', one);
    await drop(bob, 'changed', 1);
    await aliceRoom.request('add', one); // lost
    await aliceRoom.request('add', one); // arrives, but cannot be placed yet
    await until(() => seen.values.last == 3, 'bob ends on the right value');
    expect(seen.values, [...seen.values]..sort());
    expect(seen.snapshots.length, greaterThanOrEqualTo(2)); // the first one, and the one that closed the gap
    await aliceRoom.request('add', one);
    await until(() => seen.values.last == 4, 'and keeps following');
  });

  test('C09: reports an unknown outcome, not a rejection, when no reply ever arrives', () async {
    final alice = await open('alice', retryInterval: 200, requestTimeout: 1000);
    final room = await alice.join('counter', newId(), create: true);
    await drop(alice, r'$reply', 1000);
    await expectLater(room.request('add', {'amount': 5}), throwsA(isA<OutcomeUnknownException>()));
    await drop(alice, r'$reply', 0);
    expect(await room.request('add', {'amount': 0}), 5); // it was applied, exactly once
  });

  test('C10: finishes a request that was in flight when the connection dropped', () async {
    final id = newId();
    final [alice, bob] = [await open('alice'), await open('bob')];
    final room = await alice.join('counter', id, create: true);
    final bobSees = Seen(await bob.join('counter', id));

    // The command is applied, but its reply is lost and then the connection goes too.
    await drop(alice, r'$reply', 1);
    final inFlight = room.request('add-async', {'amount': 3});
    await until(() => bobSees.values.lastOrNull == 3, 'the command to be applied');
    await disconnect(alice);

    // After the reconnect it is sent again under the same command id, and the room answers from its memory.
    expect(await inFlight, 3);
    expect(await room.request('add', {'amount': 0}), 3);
  });

  test('C11: fails fast instead of queueing while there is no connection', () async {
    final alice = await open('alice', reconnectDelay: 2000, maxReconnectDelay: 2000);
    final room = await alice.join('counter', newId(), create: true);
    await disconnect(alice);
    await until(() => alice.state == ClientState.reconnecting, 'alice notices the drop');
    await expectLater(room.request('add', one), throwsA(isA<NotConnectedException>()));
    expect(() => room.send('add', one), throwsA(isA<NotConnectedException>()));
    await until(() => alice.state == ClientState.connected, 'alice reconnects', seconds: 8);
    expect(await room.request('add', one), 1);
  });

  test('C12: keeps a player with two clients online while both reconnect', () async {
    final id = newId();
    final watcher = await open('watcher');
    final watcherRoom = await watcher.join('seconds-grace', id, create: true);
    final watcherSees = Seen(watcherRoom);
    final clients = [await open('alice'), await open('alice')];
    final sees = [for (final client in clients) Seen(await client.join('seconds-grace', id))];
    await Future.wait(clients.map(disconnect));
    await until(() => clients.every((c) => c.state == ClientState.connected), 'both reconnect');
    await pause(3500); // longer than this room type's grace period

    await watcherRoom.request('add', {'amount': 4});
    await until(() => sees.every((seen) => seen.values.last == 4), 'both receive the event');
    expect(sees[0].seqs.last, sees[1].seqs.last);
    expect(watcherSees.saw('alice', PresenceStatus.left), isFalse);
    expect(watcherRoom.members.firstWhere((m) => m.player == 'alice').status, PresenceStatus.online);
  });

  test('C13: reconnects with a new token when the server closes for an expired one, and keeps its seat', () async {
    final id = newId();
    var tokens = 0;
    final bob = await open('bob');
    final alice = await open(
      'alice',
      // Longer than a connection lasts here, so that lasting does not start the back-off again.
      maxReconnectDelay: 10000,
      token: () => 'expires-in-ms:${++tokens <= 2 ? 1500 : 60000}',
    );
    final aliceRoom = await alice.join('counter', id, create: true);
    final bobRoom = await bob.join('counter', id);
    final aliceSees = Seen(aliceRoom);
    final bobSees = Seen(bobRoom);
    final states = <ClientState>[];
    final reconnectedAfter = <int>[];
    final sinceDrop = Stopwatch();
    alice.onStateChange((state) {
      states.add(state);
      if (state == ClientState.reconnecting) {
        sinceDrop
          ..reset()
          ..start();
      } else {
        reconnectedAfter.add(sinceDrop.elapsedMilliseconds);
      }
    });

    await until(() => tokens == 3 && alice.state == ClientState.connected, "alice's token expires twice");
    expect(states, [
      for (var i = 0; i < 2; i++) ...[ClientState.reconnecting, ClientState.connected],
    ]);
    await until(() => aliceSees.snapshots.length >= 2, 'alice joins her room again');
    expect(await aliceRoom.request('add', one), 1);
    await until(() => bobSees.values.last == 1, "bob receives alice's change");
    expect(aliceRoom.you?.role, 'owner');
    expect(bobSees.saw('alice', PresenceStatus.left), isFalse);
  });

  test('C14: closes a room whose rejoin cannot be read, and does not try again', () async {
    final alice = await open('alice');
    final room = await alice.join('strict-return', newId(), create: true, data: 'nonsense');
    final closed = <ClosedInfo>[];
    room.onClosed(closed.add);
    await disconnect(alice);
    await until(() => closed.isNotEmpty, 'the room closes because its rejoin cannot be read');
    expect(closed.single.reason, ClosedReason.removed);
    expect(closed.single.message, startsWith('The payload could not be read'));
    await until(() => alice.state == ClientState.connected, 'alice is connected again');
    await pause(300); // a rejoin tried again would come within a few reconnect delays
    expect(closed, hasLength(1));
    expect(alice.state, ClientState.connected);
  });

  test('C15: tells the app when it is kicked, when the room closes, and when the room is lost', () async {
    final id = newId();
    final alice = await open('alice');
    final bob = await open('bob');
    final aliceRoom = await alice.join('counter', id, create: true);
    final bobRoom = await bob.join('counter', id);
    final closed = <String>[];
    void record(Room room, String who) =>
        room.onClosed((info) => closed.add('$who: ${info.reason.name}, ${info.message}'));
    record(aliceRoom, 'alice');
    record(bobRoom, 'bob');
    await aliceRoom.request('kick', {'player': 'bob'});
    await until(() => closed.length == 1, 'bob is told');
    await expectLater(bobRoom.request('add', one), throwsA(isA<RoomClosedException>()));
    await aliceRoom.request('close');
    await until(() => closed.length == 2, 'alice is told');
    expect(closed, ['bob: kicked, bye', 'alice: closed, done']);

    // An in-memory room whose server-side state disappears.
    final lost = await alice.join('counter', newId(), create: true);
    await lost.request('deactivate');
    await until(() => lost.isClosed, 'alice learns the room is lost');
    expect(lost.closedReason, ClosedReason.lost);
  });

  test('C16: follows a room with storage that restarted, without the app doing anything', () async {
    final alice = await open('alice');
    final room = await alice.join('pcounter', newId(), create: true);
    final seen = Seen(room);
    await room.request('add', {'amount': 9});
    await room.request('deactivate');
    await until(() => seen.snapshots.contains(9), 'a snapshot from the restarted room');
    expect(await room.request('add', one), 10);
    await until(() => seen.values.last == 10, 'events flow in the new epoch');
    expect(room.isClosed, isFalse);
  });

  test('C17: stops following a room after leave()', () async {
    final id = newId();
    final alice = await open('alice');
    final bob = await open('bob');
    final aliceRoom = await alice.join('counter', id, create: true);
    final bobRoom = await bob.join('counter', id);
    final seen = Seen(bobRoom);
    await bobRoom.leave();
    await aliceRoom.request('add', one);
    await pause(300);
    expect(seen.seqs, isEmpty);
    expect(bobRoom.closedReason, ClosedReason.left);
    await expectLater(bobRoom.request('add', one), throwsA(isA<RoomClosedException>()));
  });

  test('C18: gets every kept event once and in order across a reconnect, and pages back to older ones', () async {
    final id = newId();
    final alice = await open('alice');
    final bob = await open('bob');
    final aliceRoom = await alice.join('counter', id, create: true);
    Future<void> say(String text) => aliceRoom.request('say', {'text': text});
    await say('before bob');
    final bobRoom = await bob.join('counter', id);
    final seen = Seen(bobRoom);
    await say('one');
    await until(() => seen.said.length == 1, 'bob receives the first kept event');
    await disconnect(bob);
    await until(() => bob.state == ClientState.reconnecting, 'bob notices the drop');
    await say('two'); // bob misses these, or gets them right after joining again
    await aliceRoom.request('typing');
    await say('three');
    await until(() => seen.said.length == 3, 'bob has the kept events he missed');
    await say('four');
    await until(() => seen.said.length == 4, 'bob has every kept event');

    // Each one once and in order, whether it arrived live or with the snapshot of the rejoin.
    expect([for (final text in seen.said) text.split(' (').first], ['one', 'two', 'three', 'four']);
    expect(seen.positions, [2, 3, 4, 5]);

    // What was kept before bob joined is one page back. It was sent to every member, so he can read it.
    final page = await bobRoom.history();
    expect(
      [for (final kept in page.events) (kept.name, kept.position, kept.data['text'])],
      [('said', 1, 'before bob')],
    );
    expect(page.more, isFalse);
    expect((await bobRoom.history()).events, isEmpty);

    // A named position reads from there, however often.
    final named = await bobRoom.history(limit: 2, before: 5);
    expect([for (final kept in named.events) kept.position], [3, 4]);
    expect(named.more, isTrue);
  });

  test('C19: replays kept events that were lost on the way before the snapshot that repairs the gap', () async {
    final id = newId();
    final alice = await open('alice');
    final bob = await open('bob');
    final aliceRoom = await alice.join('counter', id, create: true);
    final bobRoom = await bob.join('counter', id);
    final seen = <String>[];
    bobRoom
      ..onSnapshot((_, info) => seen.add(info.historyGap ? 'snapshot with a gap' : 'snapshot'))
      ..on('said', (data, meta) => seen.add(meta.replayed ? '${data['text']} (replayed)' : data['text'] as String));

    // The first two never arrive. The third shows the gap; the sync that follows it brings a snapshot, and the room's
    // answer to bob's place brings the two that were lost, and the third again, which is not given twice.
    await drop(bob, 'said', 2);
    for (final text in ['one', 'two', 'three']) {
      await aliceRoom.request('say', {'text': text});
    }

    await until(() => seen.length == 5, 'bob has the kept events that were lost');
    await aliceRoom.request('say', {'text': 'four'});
    await until(() => seen.contains('four'), 'bob receives the next kept event');
    expect(seen, ['snapshot', 'one (replayed)', 'two (replayed)', 'three (replayed)', 'snapshot', 'four']);
  });

  test('C20: gets what was kept while it was out, after it was removed before anything was kept', () async {
    final id = newId();
    final alice = await open('alice');
    final bob = await openAwayForLong('bob');

    // In this room type nothing is sent when a member is removed, so bob's stream ends where his client stands.
    final aliceRoom = await alice.join('quiet', id, create: true);
    final aliceSees = Seen(aliceRoom);
    final seen = Seen(await bob.join('quiet', id));
    await aliceRoom.request('add', one);
    await until(() => seen.values.last == 1, 'bob receives an event');
    await disconnect(bob);
    await until(() => aliceSees.saw('bob', PresenceStatus.left), 'bob is removed');
    await aliceRoom.request('say', {'text': 'one'});
    await aliceRoom.request('say', {'text': 'two'});
    await until(() => seen.said.length == 2, 'bob has what was kept while he was out', seconds: 15);
    expect(seen.said, ['one (replayed)', 'two (replayed)']);
    await aliceRoom.request('say', {'text': 'three'});
    await until(() => seen.said.length == 3, 'bob receives the next kept event');
    expect(seen.said.last, 'three');
  });

  test('C21: follows the room again after it was removed while away', () async {
    final id = newId();
    final alice = await open('alice');
    final bob = await openAwayForLong('bob');
    final aliceRoom = await alice.join('quick', id, create: true);
    final aliceSees = Seen(aliceRoom);
    final bobRoom = await bob.join('quick', id);
    final seen = Seen(bobRoom);
    for (var i = 1; i <= 3; i++) {
      await aliceRoom.request('add', one);
    }

    await until(() => seen.values.last == 3, 'bob receives three events');
    await disconnect(bob);
    await until(() => aliceSees.saw('bob', PresenceStatus.left), 'bob is removed');
    await aliceRoom.request('add', {'amount': 10});
    await aliceRoom.request('say', {'text': 'while bob was out'});

    // Bob joins anew in the room's same stream. He gets the state as it is now and what was kept meanwhile,
    await until(() => aliceSees.count('bob', PresenceStatus.online) == 2, 'bob is back', seconds: 15);
    await until(() => seen.snapshots.last == 13, 'bob has the state as it is now');
    expect(seen.said, ['while bob was out (replayed)']);

    // and the events after it, none of them dropped as one he already has.
    await aliceRoom.request('add', one);
    await until(() => seen.values.last == 14, 'bob receives the next event');
    expect(bobRoom.isClosed, isFalse);
  });

  test('C22: gets notices from server code on every client of its user from the moment it is connected', () async {
    final player = 'user-${newId()}';
    final seen = [<String>[], <String>[]];
    Future<GrainWireClient> next(List<String> seen) =>
        open(player, onUserChannel: (user) => user.on('invite', (data, _) => seen.add(data['game'] as String)));
    final first = await next(seen[0]);

    // Right after connecting, without waiting for anything: the channel is joined, so the notice is sent.
    expect(await notify(player, 'g1', keep: false), 'Sent');
    final second = await next(seen[1]);
    expect(await notify(player, 'g2', keep: true), 'Sent');
    await until(() => seen[0].length == 2 && seen[1].length == 1, 'both get the notices');
    expect(seen, [
      ['g1', 'g2'],
      ['g2'],
    ]);
    expect(first.user, isNotNull);
    expect(second.user, isNotNull);
  });

  test('C42: reconnects and goes on after a message larger than it accepts', () async {
    final player = 'user-${newId()}';
    final client = await open(player, maxIncomingMessageBytes: 4096);
    final room = await client.join('counter', newId(), create: true);
    final states = <ClientState>[];
    client.onStateChange(states.add);

    // The server does not keep it. One that it keeps would come again with every snapshot.
    expect(await notify(player, 'g1', keep: false, pad: 5000), 'Sent');
    await until(() => states.length == 2, 'a new connection');
    expect(states, [ClientState.reconnecting, ClientState.connected]);
    expect(await room.request('add', {'amount': 1}), 1);
  });

  test('C23: gives a new client the notices kept while the user had nothing open, before live ones', () async {
    final player = 'user-${newId()}';
    expect(await notify(player, 'g1', keep: true), 'Kept');
    expect(await notify(player, 'lost', keep: false), 'Dropped');
    final seen = <String>[];
    await open(
      player,
      onUserChannel: (user) =>
          user.on('invite', (data, meta) => seen.add('${data['game']}${meta.replayed ? ' (replayed)' : ''}')),
    );
    await until(() => seen.length == 1, 'the kept notice');
    expect(await notify(player, 'g2', keep: false), 'Sent');
    await until(() => seen.length == 2, 'the live notice');
    expect(seen, ['g1 (replayed)', 'g2']);
  });

  test('C24: pages the history of a new client on from its catch-up, however early the app asks', () async {
    final player = 'user-${newId()}';

    // Three notices of 20 KB. One catch-up holds 32 KB, or one notice that is larger: it carries the newest alone.
    for (final game in ['g1', 'g2', 'g3']) {
      expect(await notify(player, game, keep: true, pad: 20000), 'Kept');
    }

    final user = (await open(player)).user!;
    expect((await user.history(limit: 1)).events.single.position, 2);
    final second = (await user.history(limit: 1)).events.single;
    expect((second.position, second.data['game']), (1, 'g1'));
  });

  test('comes back with its rooms after pause() and resume(), and keeps its seat', () async {
    final id = newId();
    final alice = await open('alice');
    final bob = await open('bob', reconnectDelay: 5000, maxReconnectDelay: 5000);
    final aliceRoom = await alice.join('counter', id, create: true);
    final aliceSees = Seen(aliceRoom);
    final bobRoom = await bob.join('counter', id);
    final seen = Seen(bobRoom);
    bob.pause();
    expect(bob.state, ClientState.paused);
    await until(() => aliceSees.saw('bob', PresenceStatus.reconnecting), 'alice sees bob away');
    await aliceRoom.request('add', one);
    await aliceRoom.request('say', {'text': 'hello'});
    await expectLater(bobRoom.request('add', one), throwsA(isA<NotConnectedException>()));

    final waited = Stopwatch()..start();
    bob.resume();
    await until(() => seen.said.isNotEmpty && seen.snapshots.last == 1, 'bob has caught up');
    expect(waited.elapsedMilliseconds, lessThan(3000)); // not after the back-off of 5 s
    expect(seen.said, ['hello (replayed)']);
    expect(await bobRoom.request('add', one), 2);
    expect(aliceSees.saw('bob', PresenceStatus.left), isFalse);

    // On a connection that is there, resume() only looks.
    final states = <ClientState>[];
    bob
      ..onStateChange(states.add)
      ..resume();
    await pause(500);
    expect(states, isEmpty);
    expect(await bobRoom.request('add', one), 3);
  });

  test('sends and reads text and numbers as they are', () async {
    final alice = await open('alice');
    final room = await alice.join('counter', newId(), create: true);
    final seen = Seen(room);
    const text = 'Zürich 🎲 \u0000 "quoted"';
    await room.request('say', {'text': text});
    await until(() => seen.said.isNotEmpty, 'the text comes back');
    expect(seen.said, [text]);
    expect(await room.request('stamp', {'at': 9007199254740991}), 9007199254740991);
  });
}
