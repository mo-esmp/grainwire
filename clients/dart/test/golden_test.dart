import 'dart:convert';

import 'package:grainwire/grainwire.dart';
import 'package:grainwire/src/ordering.dart';
import 'package:grainwire/src/protocol.dart';
import 'package:test/test.dart';

import 'support/golden.dart';
import 'support/scripted_gateway.dart';

// The same example messages the server's tests are checked against (docs/protocol-golden).

late final Map<String, String> files;

String text(String name) => files['$name.json']!;

T golden<T extends InboxMessage>(String name) => readMessage(utf8.encode(text(name)))! as T;

Json written(String name) => jsonDecode(text(name)) as Json;

void main() {
  setUpAll(() async => files = await goldenFiles());

  test('C34: the messages of a stream flow through the ordering engine', () {
    final engine = OrderingEngine(const OrderingOptions(), 0);
    final first = golden<SnapshotMessage>('snapshot');
    expect(engine.receiveSnapshot(first, 0).single, isA<ApplySnapshot>());
    expect(first.you, const Member(player: 'alice', role: 'white', status: PresenceStatus.online));
    expect(first.members, hasLength(2));
    for (final name in ['event', 'event-no-data', 'presence']) {
      expect(engine.receiveEvent(golden<EventMessage>(name), 1).single, isA<ApplyEvent>());
    }

    expect(engine.current, (ri: 'c1a0', se: '7f30', seq: 44, h: null));
    expect(
      memberOf(golden<EventMessage>('presence').data),
      const Member(player: 'bob', role: 'black', status: PresenceStatus.reconnecting),
    );
  });

  test('C34: the replies carry the fields the client relies on', () {
    final ok = golden<ReplyMessage>('reply-ok');
    expect((ok.cmd, ok.status), ('0b6e', 'ok'));
    expect(ok.data, {'accepted': true});
    final rejected = golden<ReplyMessage>('reply-rejected');
    expect((rejected.status, rejected.code, rejected.reason), ('rejected', 'rejected', 'illegal move'));
    final error = golden<ReplyMessage>('reply-error');
    expect((error.status, error.code), ('error', 'room-not-found'));
    final resynced = golden<ReplyMessage>('reply-resynced');
    expect((resynced.status, resynced.code), ('ok', 'resynced'));
    expect((resynced.ri, resynced.se, resynced.at), ('c1a0', '7f30', 41));
    final closed = golden<ClosedMessage>('closed').info;
    expect((closed.reason, closed.message), (ClosedReason.kicked, 'bye'));
  });

  test("C34: a kept event's position, a snapshot's catch-up and a page of history are read", () {
    final engine = OrderingEngine(const OrderingOptions(), 0);
    final snapshot = golden<SnapshotMessage>('snapshot-missed');
    final action = engine.receiveSnapshot(snapshot, 0).single as ApplySnapshot;
    expect(action.historyGap, isTrue);
    expect([for (final kept in action.replayed) (kept.name, kept.h)], [('said', 1005), ('cleared', 1009)]);
    expect(action.replayed.first.data, {'text': 'a'});
    expect((snapshot.at, snapshot.h, snapshot.after), (0, 1010, 1004));
    expect(engine.current, (ri: 'c1a0', se: '9b21', seq: 0, h: 1010));

    final kept = golden<EventMessage>('event-kept');
    expect((kept.name, kept.seq, kept.h), ('said', 42, 1007));
    expect(kept.data, {'text': 'hi'});
    final page = golden<ReplyMessage>('reply-history');
    expect((page.status, page.ri, page.next), ('ok', 'c1a0', 998));
    expect([for (final kept in page.events) (kept.name, kept.h)], [('said', 998), ('cleared', 1001)]);
  });

  test(r'the user channel is named $user/me, whoever the user is', () {
    final event = golden<EventMessage>('event-user');
    expect((event.name, event.room, event.seq, event.h), ('invite', '$userChannelType/$userChannelId', 3, 12));
  });

  /// The body the client wrote, with the command id of the example in place of its random one.
  Json shown(Published published) => {...published.body, 'cmd': '0b6e'};

  Json snapshotOf({required String se, required int at, int? h}) => {
    ...snapshotAt(at, 0, se: se),
    'room': 'chess/r1',
    'ri': 'c1a0',
    'h': ?h,
  };

  scripted('the client writes a join, a command, a sync and a request for history as the examples show', (gateway) {
    final client = gateway.connected();
    final joining = client.join('chess', 'r1', create: true, options: {'minutes': 10}, data: {'role': 'player'});
    final join = gateway.untilSent('sys/join', 1);
    expect(shown(join), written('client-join'));
    gateway
      ..deliver(snapshotOf(se: '7f30', at: 42))
      ..reply(join, {'status': 'ok', 'code': 'created'}, room: 'chess/r1');
    final room = gateway.got(joining);

    Outcome(room.request('move', {'from': 'e2', 'to': 'e4'}));
    expect(shown(gateway.untilSent('cmd/move', 1)), written('client-command'));
    Outcome(room.sync());
    expect(shown(gateway.untilSent('sys/sync', 1)), written('client-sync'));
    Outcome(room.history(before: 1005, limit: 50));
    expect(shown(gateway.untilSent('sys/history', 1)), written('client-history'));

    // It has seen the event at 1004 when it joins again.
    gateway
      ..deliver({'t': 'said', 'room': 'chess/r1', 'ri': 'c1a0', 'se': '7f30', 'seq': 43, 'h': 1004})
      ..reconnected();
    expect(shown(gateway.untilSent('sys/join', 2)), written('client-rejoin'));
  });
}
