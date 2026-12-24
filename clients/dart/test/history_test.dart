import 'package:grainwire/grainwire.dart';
import 'package:test/test.dart';

import 'support/scripted_gateway.dart';

// Kept events, pages of history and the user channel, against a gateway the test scripts.

/// A snapshot of a room that keeps events, with the catch-up when [after] is given.
Json keptSnapshot(
  int at,
  int value,
  int h, {
  String se = 'e1',
  int? after,
  List<(int, int)>? missed,
  bool gap = false,
}) => {
  ...snapshotAt(at, value, se: se),
  'h': h,
  'after': ?after,
  if (missed != null)
    'missed': [
      for (final (position, value) in missed)
        {
          't': 'changed',
          'h': position,
          'd': {'value': value},
        },
    ],
  if (gap) 'gap': true,
};

Json keptEvent(int seq, int value, int h, {String se = 'e1'}) => {...changed(seq, value, se: se), 'h': h};

const joinedReply = {'status': 'ok', 'code': 'joined'};
const resynced = {'status': 'ok', 'code': 'resynced'};

void main() {
  group('a room that keeps events', () {
    scripted('names its place after a reconnect, and gets the missed kept events before the snapshot', (gateway) {
      final (client: _, :room) = gateway.joined(keptSnapshot(0, 0, 2));
      final seen = watch(room);
      gateway
        ..deliver(keptEvent(1, 1, 3))
        ..reconnected();

      // The join after the reconnect says which room the client followed and how far it got in its history.
      final rejoin = gateway.untilSent('sys/join', 2);
      expect(rejoin.body, {'cmd': rejoin.cmd, 'create': false, 'ri': 'i1', 'h': 3});

      // The room restarted meanwhile. Its snapshot carries what was kept after position 3, and a copy of 3 itself, which
      // the app already has.
      gateway
        ..deliver(keptSnapshot(0, 5, 6, after: 3, missed: [(3, 1), (5, 4), (6, 5)], se: 'e2'))
        ..reply(rejoin, joinedReply)
        ..deliver(keptEvent(1, 6, 7, se: 'e2'));
      expect(seen, ['S0', 'E1#1h3', 'E4h5r', 'E5h6r', 'S5', 'E6#1h7']);
    });

    scripted('joins again with what it always sent when it has seen no kept event', (gateway) {
      gateway
        ..joined()
        ..reconnected();
      final rejoin = gateway.untilSent('sys/join', 2);
      expect(rejoin.body, {'cmd': rejoin.cmd, 'create': false});
    });

    scripted('names its place in a sync, and tells the app of a gap in the catch-up with the snapshot', (gateway) {
      final (client: _, :room) = gateway.joined(keptSnapshot(0, 0, 2));
      final seen = watch(room);
      final syncing = room.sync();
      final sync = gateway.untilSent('sys/sync', 1);
      expect(sync.body, {'cmd': sync.cmd, 'ri': 'i1', 'se': 'e1', 'seq': 0, 'h': 2});
      gateway
        ..deliver(keptSnapshot(300, 300, 400, after: 2, missed: [(399, 298), (400, 299)], gap: true))
        ..reply(sync, resynced)
        ..got(syncing);
      expect(seen, ['S0', 'E298h399r', 'E299h400r', 'S300!']);

      // A handler added afterwards gets the snapshot the room has, and is told of its gap too.
      expect(watch(room), ['S300!']);
    });

    scripted('holds back a snapshot that could hide kept events until the room has been asked', (gateway) {
      final (client: _, :room) = gateway.joined(keptSnapshot(0, 0, 2));
      final seen = watch(room);

      // The room restarted, and its gateway attached this connection again: the snapshot has no catch-up, because the
      // room was never told where this client is. The client does not apply it; it asks, from where it stands.
      gateway
        ..deliver(keptEvent(1, 1, 3))
        ..deliver(keptSnapshot(0, 9, 5, se: 'e2'));
      final sync = gateway.untilSent('sys/sync', 1);
      expect(sync.body, {'cmd': sync.cmd, 'ri': 'i1', 'se': 'e1', 'seq': 1, 'h': 3});
      expect(seen, ['S0', 'E1#1h3']);
      expect(room.view, {'value': 0});
      gateway
        ..deliver(keptSnapshot(0, 9, 5, after: 3, missed: [(4, 7), (5, 9)], se: 'e2'))
        ..reply(sync, resynced);
      expect(seen, ['S0', 'E1#1h3', 'E7h4r', 'E9h5r', 'S9']);
    });

    scripted('asks once its join is over when a snapshot is held back in the middle of it', (gateway) {
      gateway
        ..joined(keptSnapshot(0, 0, 2))
        ..reconnected();
      final rejoin = gateway.untilSent('sys/join', 2);
      gateway
        ..deliver(keptSnapshot(0, 9, 5, se: 'e2'))
        ..pass(1000);
      expect(gateway.sent('sys/sync'), isEmpty);
      gateway.reply(rejoin, joinedReply);
      expect(gateway.sent('sys/sync').single.body, containsPair('h', 2));
    });
  });

  group('pages of history', () {
    /// Answers a history request with a page of "changed" events at the given positions.
    void page(ScriptedGateway gateway, Published to, List<int> positions, [int? next]) => gateway.reply(to, {
      'status': 'ok',
      'code': 'history',
      'ri': 'i1',
      'events': [
        for (final h in positions)
          {
            't': 'changed',
            'h': h,
            'd': {'value': h * 10},
          },
      ],
      'next': ?next,
    });

    List<int> positions(HistoryPage page) => [for (final event in page.events) event.position];

    scripted('go backwards from what the app has been given', (gateway) {
      final (client: _, :room) = gateway.joined(keptSnapshot(0, 0, 10));
      gateway.deliver(keptEvent(1, 11, 11));

      // Without a position the first page ends just before the join: the live event after it is not asked for again.
      var paging = room.history(limit: 2);
      final first = gateway.untilSent('sys/history', 1);
      expect(first.body, {'cmd': first.cmd, 'ri': 'i1', 'before': 11, 'limit': 2});
      page(gateway, first, [8, 10], 8);
      var got = gateway.got(paging);
      expect(positions(got), [8, 10]);
      expect((got.events.first.name, got.more), ('changed', true));
      expect(got.events.first.data, {'value': 80});

      // A position the app names does not move where the pages without one continue.
      paging = room.history(before: 5);
      final named = gateway.untilSent('sys/history', 2);
      expect(named.body, {'cmd': named.cmd, 'ri': 'i1', 'before': 5});
      page(gateway, named, []);
      got = gateway.got(paging);
      expect(got.events, isEmpty);
      expect(got.more, isFalse);

      // The next page without a position ends where the first one began. It is the last: the reply names no next.
      paging = room.history();
      final second = gateway.untilSent('sys/history', 3);
      expect(second.body, {'cmd': second.cmd, 'ri': 'i1', 'before': 8});
      page(gateway, second, [3]);
      expect(positions(gateway.got(paging)), [3]);

      // Arguments are checked before anything is sent.
      for (final (limit, before) in [(0, null), (101, null), (null, 0)]) {
        final outcome = Outcome(room.history(limit: limit, before: before));
        gateway.pass(0);
        expect(outcome.value, isA<RangeError>());
      }

      expect(gateway.sent('sys/history'), hasLength(3));
    });

    scripted('asked for at the same time follow one another, so none is returned twice', (gateway) {
      final (client: _, :room) = gateway.joined(keptSnapshot(0, 0, 10));
      final first = room.history(limit: 1);
      final second = room.history(limit: 1);
      final named = room.history(limit: 1, before: 4);
      final third = room.history(limit: 1);

      // Only the first is sent, and the one that names its position, which does not wait in that line.
      gateway.pass(500);
      final sent = gateway.sent('sys/history');
      expect({for (final request in sent) request.body['before']}, {11, 4});
      page(gateway, sent.firstWhere((request) => request.body['before'] == 11), [10], 10);
      expect(positions(gateway.got(first)), [10]);
      final secondRequest = gateway.untilSent('sys/history', 3);
      expect(secondRequest.body['before'], 10);
      page(gateway, secondRequest, [9], 9);
      expect(positions(gateway.got(second)), [9]);
      page(gateway, sent.firstWhere((request) => request.body['before'] == 4), [3], 3);
      expect(positions(gateway.got(named)), [3]);
      final thirdRequest = gateway.untilSent('sys/history', 4);
      expect(thirdRequest.body['before'], 9);
      page(gateway, thirdRequest, [8]);
      expect(positions(gateway.got(third)), [8]);
    });

    scripted('go on when one fails, from where the pages stood', (gateway) {
      final (client: _, :room) = gateway.joined(keptSnapshot(0, 0, 10));
      final first = Outcome(room.history(limit: 1));
      final second = room.history(limit: 1);
      gateway.reply(gateway.untilSent('sys/history', 1), {'status': 'rejected', 'code': 'bad-payload'});
      expect(first.value, isA<RejectedException>());
      final request = gateway.untilSent('sys/history', 2);
      expect(request.body['before'], 11);
      page(gateway, request, [10], 10);
      expect(positions(gateway.got(second)), [10]);
    });

    scripted('do not move back when a page arrives after a gap set the starting point anew', (gateway) {
      final (client: _, :room) = gateway.joined(keptSnapshot(0, 0, 10));
      final early = room.history(limit: 2);
      final earlyRequest = gateway.untilSent('sys/history', 1);

      // While that page is on its way the room falls behind and catches up with a gap: pages now start before 499.
      final syncing = room.sync();
      final sync = gateway.untilSent('sys/sync', 1);
      gateway
        ..deliver(keptSnapshot(300, 300, 500, after: 10, missed: [(499, 1), (500, 2)], gap: true))
        ..reply(sync, resynced)
        ..got(syncing);
      page(gateway, earlyRequest, [9, 10], 9);
      expect(positions(gateway.got(early)), [9, 10]);
      final late = room.history(limit: 2);
      final lateRequest = gateway.untilSent('sys/history', 2);
      expect(lateRequest.body['before'], 499);
      page(gateway, lateRequest, [497, 498], 497);
      expect(positions(gateway.got(late)), [497, 498]);
    });
  });

  group('the user channel', () {
    const channel = r'$user/me';
    const offer = {'gw-player': 'alice', 'gw-user-channel': '1'};

    Json channelSnapshot({
      String ri = 'i1',
      String se = 'e1',
      int h = 0,
      int? after,
      List<(int, String)>? missed,
      bool gap = false,
    }) => {
      ...snapshotAt(0, 0, se: se),
      'room': channel,
      'ri': ri,
      'h': h,
      'd': null,
      'after': ?after,
      if (missed != null)
        'missed': [
          for (final (position, game) in missed)
            {
              't': 'invite',
              'h': position,
              'd': {'game': game},
            },
        ],
      if (gap) 'gap': true,
    };

    Json invite(int seq, String game, {int? h, String ri = 'i1', String se = 'e1'}) => {
      't': 'invite',
      'room': channel,
      'ri': ri,
      'se': se,
      'seq': seq,
      'h': ?h,
      'd': {'game': game},
    };

    /// Records what the channel shows the app: "g1#2" is a notice with sequence number 2, "g1r" a replayed one, "S!" a
    /// snapshot that tells of a gap.
    List<String> watchChannel(UserChannel user, [List<String>? into]) {
      final seen = into ?? [];
      user
        ..onSnapshot((info) => seen.add('S${info.historyGap ? '!' : ''}'))
        ..on('invite', (data, meta) => seen.add(meta.replayed ? '${data['game']}r' : '${data['game']}#${meta.seq}'));
      return seen;
    }

    /// Waits for join number [count] of the channel and answers it with a snapshot and a reply.
    Published answerJoin(ScriptedGateway gateway, int count, [Json? first]) {
      final join = gateway.untilSent('me/sys/join', count);
      gateway
        ..deliver(first ?? channelSnapshot())
        ..reply(join, joinedReply, room: channel);
      return join;
    }

    /// A client whose gateway offers the channel, with its first join answered.
    GrainWireClient offered(ScriptedGateway gateway, {void Function(UserChannel)? onUserChannel}) {
      final connecting = gateway.connecting(onUserChannel: onUserChannel);
      gateway.connection.accept(properties: offer);
      answerJoin(gateway, 1);
      return gateway.got(connecting);
    }

    scripted('is not there when the gateway offers none', (gateway) {
      UserChannel? given;
      final connecting = gateway.connecting(onUserChannel: (user) => given = user);
      gateway.connection.accept();
      final client = gateway.got(connecting);
      expect(given, isNotNull);
      expect(client.user, isNull);
      gateway.pass(500);
      expect(gateway.published, isEmpty);
    });

    scripted('C38: fails a page of its history at once when the gateway offers none', (gateway) {
      UserChannel? given;
      final connecting = gateway.connecting(onUserChannel: (user) => given = user);
      gateway.connection.accept();
      gateway.got(connecting);
      final pages = [Outcome(given!.history()), Outcome(given!.history(before: 5))];
      gateway.pass(0);
      expect([for (final page in pages) page.value], everyElement(isA<NotConnectedException>()));
      expect(gateway.published, isEmpty);
    });

    scripted('C38: fails a page at once too when a later gateway offers none, and gets one from one that does', (
      gateway,
    ) {
      final user = offered(gateway).user!;
      gateway.reconnected();
      final refused = Outcome(user.history());
      gateway.pass(0);
      expect(refused.value, isA<NotConnectedException>());
      expect(gateway.sent('sys/history'), isEmpty);
      gateway.reconnected(properties: offer);
      answerJoin(gateway, 2);
      final page = user.history();
      gateway.reply(gateway.untilSent('sys/history', 1), {
        'status': 'ok',
        'code': 'history',
        'ri': 'i1',
      }, room: channel);
      expect(gateway.got(page).events, isEmpty);
    });

    scripted('is joined as part of connecting, and early handlers get what was kept', (gateway) {
      final seen = <String>[];
      UserChannel? given;
      final connecting = gateway.connecting(
        onUserChannel: (user) {
          given = user;
          watchChannel(user, seen);
        },
      );
      final connected = Outcome(connecting);
      gateway.connection.accept(properties: offer);

      // A new client names the start of the channel's history: every notice it still keeps.
      final join = gateway.untilSent('me/sys/join', 1);
      expect(join.body, {'cmd': join.cmd, 'create': false, 'h': 0});
      gateway.pass(1000);
      expect(connected.value, isNull);

      // Two invites were kept while the user had nothing open: they come with the snapshot, before anything live.
      gateway
        ..deliver(channelSnapshot(h: 2, after: 0, missed: [(1, 'g1'), (2, 'g2')]))
        ..reply(join, joinedReply, room: channel);
      expect(gateway.got(connecting).user, same(given));
      gateway.deliver(invite(1, 'g3', h: 3));
      expect(seen, ['g1r', 'g2r', 'S', 'g3#1']);
      expect(gateway.sent('me/sys/join'), hasLength(1));
    });

    scripted('does not hold up connecting when its join is refused, and tries again', (gateway) {
      final connecting = gateway.connecting();
      gateway.connection.accept(properties: offer);
      gateway.reply(gateway.untilSent('me/sys/join', 1), {'status': 'error', 'code': 'unavailable'}, room: channel);
      expect(gateway.got(connecting).state, ClientState.connected);
      answerJoin(gateway, 2);
    });

    scripted('fails connecting when its join gets no answer in time', (gateway) {
      final connecting = Outcome(gateway.connecting(connectTimeout: 2000));
      gateway.connection.accept(properties: offer);
      gateway
        ..untilSent('me/sys/join', 1)
        ..pass(2000);
      expect(connecting.value, isA<ConnectException>());
      expect(gateway.connection.closedByClient, isTrue);
    });

    scripted('fails connecting when the connection ends before its join is answered', (gateway) {
      final connecting = Outcome(gateway.connecting());
      gateway
        ..connection.accept(properties: offer)
        ..connection.end(0x8b);
      expect(connecting.value, isA<ConnectException>().having((e) => e.reasonCode, 'reasonCode', 0x8b));
    });

    scripted('is joined again with its place after a reconnect', (gateway) {
      final client = offered(gateway);
      final seen = watchChannel(client.user!);
      gateway
        ..deliver(invite(1, 'g1', h: 1))
        ..reconnected(properties: offer);
      expect(seen, ['S', 'g1#1']);
      final rejoin = answerJoin(gateway, 2, channelSnapshot(h: 1));
      expect(rejoin.body, {'cmd': rejoin.cmd, 'create': false, 'ri': 'i1', 'h': 1});
    });

    scripted('names the start of its history after a reconnect when it has seen no kept notice', (gateway) {
      offered(gateway);
      gateway.reconnected(properties: offer);
      final rejoin = answerJoin(gateway, 2);
      expect(rejoin.body, {'cmd': rejoin.cmd, 'create': false, 'ri': 'i1', 'h': 0});
    });

    scripted('is joined again from the start when it is taken away, and keeps its handlers', (gateway) {
      final client = offered(gateway);
      final seen = watchChannel(client.user!);
      gateway
        ..deliver(invite(1, 'g1', h: 1))
        // The channel is lost (with its silo, say). Its place was in the channel that is gone.
        ..deliver({
          't': r'$closed',
          'room': channel,
          'ri': 'i1',
          'd': {'reason': 'removed'},
        });
      final rejoin = answerJoin(gateway, 2, channelSnapshot(ri: 'i2', se: 'e2', h: 1, after: 0, missed: [(1, 'g2')]));
      expect(rejoin.body, {'cmd': rejoin.cmd, 'create': false, 'h': 0});
      gateway.deliver(invite(1, 'g3', ri: 'i2', se: 'e2', h: 2));
      expect(seen, ['S', 'g1#1', 'g2r', 'S', 'g3#1']);
    });

    scripted('pages its history from where its first snapshot starts, however early the app asks', (gateway) {
      // The join's reply comes first; the snapshot is late.
      final connecting = gateway.connecting();
      gateway.connection.accept(properties: offer);
      gateway.reply(gateway.untilSent('me/sys/join', 1), joinedReply, room: channel);
      final client = gateway.got(connecting);
      final first = client.user!.history(limit: 1);
      final second = client.user!.history(limit: 1);
      gateway.pass(200);
      expect(gateway.sent('sys/history'), isEmpty);

      // Three invites are kept; the catch-up carries the newest alone.
      gateway.deliver(channelSnapshot(h: 3, after: 0, missed: [(3, 'g3')], gap: true));
      for (final (index, page) in [first, second].indexed) {
        final request = gateway.untilSent('sys/history', index + 1);
        expect(request.body, {'cmd': request.cmd, 'ri': 'i1', 'before': 3 - index, 'limit': 1});
        gateway.reply(request, {
          'status': 'ok',
          'code': 'history',
          'ri': 'i1',
          'events': [
            {'t': 'invite', 'h': 2 - index},
          ],
          if (index == 0) 'next': 2,
        }, room: channel);
        expect(gateway.got(page).events.single.position, 2 - index);
      }
    });

    scripted('C40: a join that was under way is not sent to a gateway that offers no channel', (gateway) {
      final client = offered(gateway);
      final seen = watchChannel(client.user!);
      gateway
        ..deliver(invite(1, 'g1', h: 1))
        // The connection ends while the channel is being joined again.
        ..reconnected(properties: offer);
      expect(gateway.sent('me/sys/join'), hasLength(2));
      gateway
        ..reconnected()
        ..pass(20000);
      expect(client.user, isNull);
      expect(gateway.sent('me/sys/join'), hasLength(2));

      // The next gateway offers it: the channel catches up from its place.
      gateway.reconnected(properties: offer);
      final rejoin = answerJoin(gateway, 3, channelSnapshot(se: 'e2', h: 2, after: 1, missed: [(2, 'g2')]));
      expect(rejoin.body, {'cmd': rejoin.cmd, 'create': false, 'ri': 'i1', 'h': 1});
      expect(seen, ['S', 'g1#1', 'g2r', 'S']);
    });

    scripted('follows the offer of the current connection, and keeps its handlers while it is not there', (gateway) {
      final client = offered(gateway);
      final user = client.user!;
      final seen = watchChannel(user);
      gateway
        ..deliver(invite(1, 'g1', h: 1))
        ..reconnected();
      expect(client.user, isNull);
      gateway.pass(5000);
      expect(gateway.sent('me/sys/join'), hasLength(1));

      // The next gateway offers it: the same channel is back, joined with its place, and its handlers get what follows.
      gateway.reconnected(properties: offer);
      expect(client.user, same(user));
      final rejoin = answerJoin(gateway, 2, channelSnapshot(se: 'e2', h: 2, after: 1, missed: [(2, 'g2')]));
      expect(rejoin.body, {'cmd': rejoin.cmd, 'create': false, 'ri': 'i1', 'h': 1});
      expect(seen, ['S', 'g1#1', 'g2r', 'S']);
    });
  });
}
