import 'dart:convert';

import 'package:grainwire/src/model.dart';
import 'package:grainwire/src/ordering.dart';
import 'package:grainwire/src/protocol.dart';
import 'package:test/test.dart';

import 'support/golden.dart';

// The ordering traces that every client's tests run (docs/client-conformance.md says how to read them).
// handler-queue.json is left out: this client calls the app's handlers at once and has no queue.

typedef Json = Map<String, dynamic>;

const tickMs = 10;

List<String> shown(List<OrderingAction> actions) => [
  for (final action in actions)
    ...switch (action) {
      SendSync() => ['sync'],
      ApplyEvent(:final event) => ['event ${event.ri}/${event.se}/${event.seq}'],
      ApplySnapshot(:final snapshot, :final replayed, :final historyGap) => [
        for (final kept in replayed) 'replayed ${kept.h}',
        'snapshot ${snapshot.ri}/${snapshot.se}/${snapshot.at}${historyGap ? ' gap' : ''}',
      ],
    },
];

EventMessage eventOf(Json event) => EventMessage(
  room: 'counter/r1',
  name: 'changed',
  ri: event['ri'] as String,
  se: event['se'] as String,
  seq: event['seq'] as int,
  h: event['h'] as int?,
  size: event['bytes'] as int? ?? 0,
);

SnapshotMessage snapshotOf(Json snapshot) => SnapshotMessage(
  room: 'counter/r1',
  ri: snapshot['ri'] as String,
  se: snapshot['se'] as String,
  at: snapshot['at'] as int,
  h: snapshot['h'] as int?,
  after: snapshot['after'] as int?,
  missed: [for (final h in (snapshot['missed'] as List?) ?? const <int>[]) KeptEvent('said', h as int)],
  gap: snapshot['gap'] == true,
  members: const [],
  you: const Member(player: 'p', status: PresenceStatus.online),
);

StreamPosition positionOf(Json position) => (
  ri: position['ri'] as String?,
  se: position['se'] as String?,
  seq: position['seq'] as int,
  h: position['h'] as int?,
);

void run(Json trace) {
  final options = (trace['options'] ?? const <String, dynamic>{}) as Json;
  final engine = OrderingEngine(
    OrderingOptions(
      gapWait: options['gapWaitMs'] as int? ?? 250,
      syncInterval: options['syncIntervalMs'] as int? ?? 15000,
      syncRetry: options['syncRetryMs'] as int? ?? 2000,
      maxBuffered: options['maxBuffered'] as int? ?? 2000,
      maxBufferedBytes: options['maxBufferedBytes'] as int? ?? 16777216,
    ),
    0,
  );
  final name = trace['name'];
  var ticked = 0;

  // The client sleeps until nextTick, so that has to be the very moment at which a tick asks for a sync.
  List<OrderingAction> tick(int now) {
    final next = engine.nextTick;
    final actions = engine.tick(now);
    expect(actions.isNotEmpty, next != null && now >= next, reason: '$name: nextTick is $next at $now ms');
    return actions;
  }

  List<OrderingAction> apply(Json step, int ms) {
    switch (step) {
      case {'event': final Json event}:
        return engine.receiveEvent(eventOf(event), ms);
      case {'snapshot': final Json snapshot}:
        return engine.receiveSnapshot(snapshotOf(snapshot), ms);
      case {'resynced': final Json sent}:
        return engine.confirmResynced((
          ri: sent['ri'] as String?,
          se: sent['se'] as String?,
          at: sent['at'] as int?,
        ), ms);
      case {'inSync': true}:
        return engine.confirmInSync(ms);
      case {'joined': true}:
        engine.expectBaseline(ms);
        return const [];
      default:
        ticked = ms;
        return tick(ms);
    }
  }

  // Every tick the trace does not mention gives nothing.
  void silentUntil(int ms, String where) {
    while (ticked + tickMs <= ms) {
      ticked += tickMs;
      expect(shown(tick(ticked)), isEmpty, reason: '$name: the tick at $ticked ms, $where');
    }
  }

  final steps = (trace['steps'] as List).cast<Json>();
  for (final (index, step) in steps.indexed) {
    final ms = step['ms'] as int;

    // What arrives at a moment comes before the tick of that moment, which may be a step of its own.
    silentUntil(ms - 1, 'before step $index');

    expect(shown(apply(step, ms)), step['gives'] ?? const <String>[], reason: '$name: step $index, at $ms ms');
    if (step['current'] case final Json current) {
      expect(engine.current, positionOf(current), reason: '$name: after step $index, at $ms ms');
    }
  }

  // The tick of the last moment, when the last step is something that arrives.
  silentUntil(steps.last['ms'] as int, 'after the last step');
}

void main() {
  late final Map<String, String> files;
  setUpAll(() async => files = await goldenFiles());

  List<Json> read(String name) => ((jsonDecode(files['ordering/$name']!) as Json)['traces'] as List).cast<Json>();

  for (final file in ['stream.json', 'history.json']) {
    test('C33: the ordering traces of $file all pass', () {
      final traces = read(file);
      expect(traces, isNotEmpty);
      traces.forEach(run);
    });
  }

  test('a trace that ends when something arrives is checked for the tick of that moment', () {
    // Event 1 is missing from 10 ms on, so the tick at 260 ms asks for it.
    final steps = <Json>[
      {
        'ms': 0,
        'snapshot': {'ri': 'i1', 'se': 'e1', 'at': 0},
        'gives': ['snapshot i1/e1/0'],
      },
      {
        'ms': 10,
        'event': {'ri': 'i1', 'se': 'e1', 'seq': 2},
      },
      {
        'ms': 260,
        'event': {'ri': 'i1', 'se': 'e1', 'seq': 3},
      },
    ];
    expect(
      () => run({'name': 'short', 'steps': steps}),
      throwsA(
        isA<TestFailure>().having(
          (e) => e.message,
          'message',
          contains('short: the tick at 260 ms, after the last step'),
        ),
      ),
    );
    run({
      'name': 'whole',
      'steps': <Json>[
        ...steps,
        {
          'ms': 260,
          'gives': ['sync'],
        },
      ],
    });
  });

  test('C33: the ordering traces of random.json all pass', () {
    final traces = read('random.json');
    expect(traces, hasLength(300));
    traces.forEach(run);
  });
}
