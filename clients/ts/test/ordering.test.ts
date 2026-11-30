import fc from "fast-check";
import { describe, expect, it } from "vitest";
import { OrderingEngine } from "../src/ordering.js";
import type { OrderingAction, OrderingOptions } from "../src/ordering.js";
import type { EventEnvelope, SnapshotEnvelope } from "../src/protocol.js";

const options: OrderingOptions = { gapWaitMs: 250, syncIntervalMs: 15_000, syncRetryMs: 2_000, maxBuffered: 2_000 };
const room = "counter/r1";

function event(seq: number, se = "e1", ri = "i1"): EventEnvelope {
  return { t: "changed", room, ri, se, seq, d: { seq } };
}

function snapshot(at: number, se = "e1", ri = "i1"): SnapshotEnvelope {
  return { t: "$snapshot", room, ri, se, at, d: { at }, members: [], you: { player: "p", status: "online" } };
}

/** An event the room keeps: one with a history position. */
function kept(seq: number, h: number, se = "e1"): EventEnvelope {
  return { ...event(seq, se), h };
}

/** A snapshot of a room that keeps events: its history position, and the catch-up when `after` is given. */
function keptSnapshot(at: number, h: number, catchUp: { after?: number; missed?: number[]; gap?: boolean; se?: string; ri?: string } = {}): SnapshotEnvelope {
  const base: SnapshotEnvelope = { ...snapshot(at, catchUp.se, catchUp.ri), h };
  if (catchUp.after !== undefined) base.after = catchUp.after;
  if (catchUp.missed) base.missed = catchUp.missed.map((position) => ({ t: "said", h: position }));
  if (catchUp.gap) base.gap = true;
  return base;
}

/** Like seqs, with what a snapshot replays before it: ["R3", "R4", "S9!"] replays 3 and 4 before a snapshot at 9 that tells of a gap. */
function replays(actions: OrderingAction[]): (number | string)[] {
  const shown: (number | string)[] = [];
  for (const a of actions) {
    if (a.kind === "event") shown.push(a.event.seq);
    else if (a.kind === "snapshot") shown.push(...a.replayed.map((r) => `R${r.h}`), `S${a.snapshot.at}${a.historyGap ? "!" : ""}`);
    else shown.push("sync");
  }

  return shown;
}

function seqs(actions: OrderingAction[]): (number | string)[] {
  return actions.map((a) => (a.kind === "event" ? a.event.seq : a.kind === "snapshot" ? `S${a.snapshot.at}` : "sync"));
}

describe("OrderingEngine", () => {
  it("delivers events in order after the snapshot and drops duplicates", () => {
    const engine = new OrderingEngine(options, 0);
    expect(seqs(engine.receiveSnapshot(snapshot(0), 0))).toEqual(["S0"]);
    expect(seqs(engine.receiveEvent(event(1), 1))).toEqual([1]);
    expect(seqs(engine.receiveEvent(event(1), 2))).toEqual([]);
    expect(seqs(engine.receiveEvent(event(2), 3))).toEqual([2]);
    expect(engine.current).toEqual({ ri: "i1", se: "e1", seq: 2 });
  });

  it("holds events that arrive before the snapshot and drops the ones the snapshot already covers", () => {
    const engine = new OrderingEngine(options, 0);
    expect(engine.receiveEvent(event(41), 0)).toEqual([]);
    expect(engine.receiveEvent(event(42), 0)).toEqual([]);
    expect(engine.receiveEvent(event(43), 0)).toEqual([]);
    expect(seqs(engine.receiveSnapshot(snapshot(41), 1))).toEqual(["S41", 42, 43]);
  });

  it("puts reordered events back in order without asking the server", () => {
    const engine = new OrderingEngine(options, 0);
    engine.receiveSnapshot(snapshot(0), 0);
    expect(seqs(engine.receiveEvent(event(2), 10))).toEqual([]);
    expect(seqs(engine.receiveEvent(event(3), 20))).toEqual([]);
    expect(engine.tick(100)).toEqual([]); // still within the gap wait
    expect(seqs(engine.receiveEvent(event(1), 120))).toEqual([1, 2, 3]);
    expect(engine.tick(1_000)).toEqual([]);
  });

  it("asks for a sync when a gap does not close, and not more often than the retry interval", () => {
    const engine = new OrderingEngine(options, 0);
    engine.receiveSnapshot(snapshot(0), 0);
    engine.receiveEvent(event(2), 10);
    expect(engine.tick(200)).toEqual([]);
    expect(seqs(engine.tick(260))).toEqual(["sync"]);
    expect(engine.tick(300)).toEqual([]);
    expect(seqs(engine.tick(2_300))).toEqual(["sync"]);

    // The snapshot that answers the sync covers the hole.
    expect(seqs(engine.receiveSnapshot(snapshot(2), 2_400))).toEqual(["S2"]);
    expect(engine.tick(10_000)).toEqual([]);
    expect(seqs(engine.receiveEvent(event(3), 10_001))).toEqual([3]);
  });

  it("checks a silent room against the server (a lost final event)", () => {
    const engine = new OrderingEngine(options, 0);
    engine.receiveSnapshot(snapshot(41), 0);
    expect(engine.tick(14_999)).toEqual([]);
    expect(seqs(engine.tick(15_000))).toEqual(["sync"]);
    engine.confirmInSync(15_050);
    expect(engine.tick(20_000)).toEqual([]);
    expect(seqs(engine.tick(30_050))).toEqual(["sync"]);
  });

  it("asks for a sync when the first snapshot never arrives", () => {
    const engine = new OrderingEngine(options, 0);
    engine.expectBaseline(0);
    expect(engine.tick(100)).toEqual([]);
    expect(seqs(engine.tick(300))).toEqual(["sync"]);
    expect(engine.ready).toBe(false);
  });

  it("switches to a new stream epoch only through a snapshot", () => {
    const engine = new OrderingEngine(options, 0);
    engine.receiveSnapshot(snapshot(5), 0);
    expect(engine.receiveEvent(event(1, "e2"), 10)).toEqual([]);
    expect(engine.receiveEvent(event(2, "e2"), 11)).toEqual([]);
    expect(seqs(engine.tick(300))).toEqual(["sync"]);
    expect(seqs(engine.receiveSnapshot(snapshot(0, "e2"), 320))).toEqual(["S0", 1, 2]);

    // A late event of the old epoch is no longer deliverable.
    expect(engine.receiveEvent(event(6, "e1"), 330)).toEqual([]);
    expect(engine.current).toEqual({ ri: "i1", se: "e2", seq: 2 });
  });

  it("ignores an older snapshot of the stream it is already following", () => {
    const engine = new OrderingEngine(options, 0);
    engine.receiveSnapshot(snapshot(0), 0);
    engine.receiveEvent(event(1), 1);
    engine.receiveEvent(event(2), 2);
    expect(engine.receiveSnapshot(snapshot(1), 3)).toEqual([]);
    expect(engine.current.seq).toBe(2);
    expect(seqs(engine.receiveSnapshot(snapshot(2), 4))).toEqual(["S2"]);
  });

  it.each([
    ["e2", "i1"], // the room restarted: a new stream epoch
    ["e9", "i2"], // the room was closed and created again: a new incarnation
  ])("refuses a late snapshot of a stream it has left (%s, %s)", (se, ri) => {
    const engine = new OrderingEngine(options, 0);
    engine.receiveSnapshot(snapshot(0), 0);
    expect(seqs(engine.receiveEvent(event(1), 1))).toEqual([1]);
    expect(seqs(engine.receiveSnapshot(snapshot(0, se, ri), 10))).toEqual(["S0"]);
    expect(seqs(engine.receiveEvent(event(1, se, ri), 11))).toEqual([1]);

    // A snapshot of the old stream that was still on its way does not bring that stream back,
    expect(engine.receiveSnapshot(snapshot(0), 20)).toEqual([]);

    // so a late copy of an event the app already has cannot be delivered a second time.
    expect(engine.receiveEvent(event(1), 21)).toEqual([]);
    expect(engine.current).toEqual({ ri, se, seq: 1 });
    expect(seqs(engine.receiveEvent(event(2, se, ri), 22))).toEqual([2]);
  });

  it("returns to a stream it left when the server answers a sync with a snapshot of it", () => {
    // The client followed e2 and then took a late snapshot of e1, an epoch it had never seen, for a restart.
    const engine = new OrderingEngine(options, 0);
    engine.receiveSnapshot(snapshot(4, "e2"), 0);
    expect(seqs(engine.receiveSnapshot(snapshot(7, "e1"), 10))).toEqual(["S7"]);

    // An event of e2 shows that something is wrong. The server answers the sync with e2's snapshot and "resynced".
    expect(engine.receiveEvent(event(6, "e2"), 20)).toEqual([]);
    expect(seqs(engine.tick(300))).toEqual(["sync"]);
    expect(engine.receiveSnapshot(snapshot(5, "e2"), 320)).toEqual([]);
    expect(seqs(engine.confirmResynced({ ri: "i1", se: "e2", at: 5 }, 321))).toEqual(["S5", 6]);
    expect(engine.current).toEqual({ ri: "i1", se: "e2", seq: 6 });

    // Now e1 is the stream that was left.
    expect(engine.receiveSnapshot(snapshot(7, "e1"), 330)).toEqual([]);
    expect(engine.tick(5_000)).toEqual([]);
  });

  it("stays away from a stream it left unless the server names the very snapshot that was refused", () => {
    const engine = new OrderingEngine(options, 0);
    engine.receiveSnapshot(snapshot(0), 0);
    engine.receiveSnapshot(snapshot(0, "e2"), 10);
    expect(seqs(engine.receiveEvent(event(1, "e2"), 11))).toEqual([1]);

    // The snapshot the server sent with its answer (e2, at 3) was lost. A late one of e1 arrived in its place.
    expect(engine.receiveSnapshot(snapshot(0), 20)).toEqual([]);
    expect(engine.confirmResynced({ ri: "i1", se: "e2", at: 3 }, 21)).toEqual([]);

    // The same stream is not enough: it has to be the same snapshot.
    expect(engine.confirmResynced({ ri: "i1", se: "e1", at: 4 }, 22)).toEqual([]);
    expect(engine.confirmResynced({ ri: "i2", se: "e1", at: 0 }, 23)).toEqual([]);

    // A server that does not say which snapshot it sent is not taken at its word either.
    expect(engine.confirmResynced({ ri: "i1" }, 24)).toEqual([]);
    expect(engine.confirmResynced({}, 25)).toEqual([]);
    expect(engine.current).toEqual({ ri: "i1", se: "e2", seq: 1 });

    // The answer was a snapshot of the stream the client follows; a late one of the old stream came right after it.
    expect(seqs(engine.receiveSnapshot(snapshot(3, "e2"), 220))).toEqual(["S3"]);
    expect(engine.receiveSnapshot(snapshot(0), 225)).toEqual([]);
    expect(engine.confirmResynced({ ri: "i1", se: "e2", at: 3 }, 230)).toEqual([]);
    expect(engine.current).toEqual({ ri: "i1", se: "e2", seq: 3 });
  });

  it("forgets held events of an older stream when the server says the client is in sync", () => {
    const engine = new OrderingEngine(options, 0);
    engine.receiveSnapshot(snapshot(3, "e2"), 0);
    engine.receiveEvent(event(9, "e1"), 10); // a late event of the epoch before
    expect(seqs(engine.tick(300))).toEqual(["sync"]);
    engine.confirmInSync(320);

    // The stale event is gone, so the client does not keep asking.
    expect(engine.tick(5_000)).toEqual([]);
    expect(engine.tick(10_000)).toEqual([]);
  });

  it("stops asking after a failover, however often the server answers in-sync", () => {
    const engine = new OrderingEngine(options, 0);
    engine.receiveSnapshot(snapshot(5, "e1"), 0);
    engine.receiveSnapshot(snapshot(2, "e2"), 10); // the room restarted
    engine.receiveEvent(event(6, "e1"), 20); // a late event of the old epoch

    // One minute of ticks, every sync answered with "in-sync".
    let syncs = 0;
    for (let now = 100; now <= 60_000; now += 100) {
      if (engine.tick(now).length > 0) {
        syncs++;
        engine.confirmInSync(now + 10);
      }
    }

    // One sync to find out about the held event, and then only the regular check of a silent room (every 15 s).
    expect(syncs).toBeLessThanOrEqual(4);
    expect(engine.current).toEqual({ ri: "i1", se: "e2", seq: 2 });
  });

  it("keeps later events of the current stream when the server says the client is in sync", () => {
    const engine = new OrderingEngine(options, 0);
    engine.receiveSnapshot(snapshot(3), 0);
    engine.receiveEvent(event(5), 10); // sent after the server answered the sync
    engine.confirmInSync(20);
    expect(seqs(engine.receiveEvent(event(4), 30))).toEqual([4, 5]);
    expect(engine.tick(5_000)).toEqual([]);
  });
});

// ---------------------------------------------------------------- randomized network behaviour

type Packet =
  | { kind: "event"; event: EventEnvelope }
  | { kind: "snapshot"; snapshot: SnapshotEnvelope }
  | { kind: "resynced"; id: number; askedAt: number; se: string; at: number };

interface Step {
  /** 0 = the room restarts, otherwise an event. */
  op: number;
  /** The packet is lost. */
  drop: boolean;
  /** A copy of the packet arrives after it. */
  duplicate: boolean;
  /** How long the packet takes, in milliseconds. */
  delay: number;
  /** How much longer than a few milliseconds the copy takes. Mostly 0. */
  late: number;
}

/**
 * Simulates a room that produces events (and sometimes restarts into a new epoch) and a network that may drop,
 * duplicate and delay anything. Sync requests are answered with a snapshot and then "resynced", which says which
 * snapshot that was. Both travel the same network, and the snapshot can be lost on it while the reply arrives.
 */
function simulate(steps: Step[]): {
  delivered: { se: string; seq: number }[];
  baselines: { se: string; at: number; index: number }[];
  finalClient: { se: string | undefined; seq: number };
  finalServer: { se: string; seq: number };
} {
  let now = 0;
  let epoch = 1;
  let position = 0;
  let syncs = 0;
  let current: Step = { op: 1, drop: false, duplicate: false, delay: 0, late: 0 };
  const engine = new OrderingEngine(options, now);
  const inFlight: { at: number; packet: Packet }[] = [];
  const delivered: { se: string; seq: number }[] = [];
  const baselines: { se: string; at: number; index: number }[] = [];

  const transmit = (packet: Packet, step: Step, delay: number): void => {
    if (step.drop) return;
    inFlight.push({ at: now + delay, packet });
    if (step.duplicate) inFlight.push({ at: now + delay + 7 + step.late, packet });
  };

  // The server answers a sync with a snapshot and then "resynced". Until the network calms down the answer may take
  // seconds, or a copy of its snapshot may arrive seconds later.
  const answerSync = (reliable: boolean): void => {
    const sent = snapshot(position, `e${epoch}`);
    const answer: Packet = { kind: "snapshot", snapshot: sent };
    const delay = reliable ? 1 : current.duplicate ? 30 : 30 + current.late;
    if (reliable || !current.drop) inFlight.push({ at: now + delay, packet: answer });
    inFlight.push({ at: now + delay, packet: { kind: "resynced", id: ++syncs, askedAt: now, se: sent.se, at: sent.at } });
    if (!reliable && current.duplicate) inFlight.push({ at: now + delay + 7 + current.late, packet: answer });
  };

  const apply = (actions: OrderingAction[], reliable: boolean): void => {
    for (const action of actions) {
      if (action.kind === "event") delivered.push({ se: action.event.se, seq: action.event.seq });
      else if (action.kind === "snapshot") baselines.push({ se: action.snapshot.se, at: action.snapshot.at, index: delivered.length });
      else answerSync(reliable);
    }
  };

  const arrive = (packet: Packet): OrderingAction[] => {
    if (packet.kind === "event") return engine.receiveEvent(packet.event, now);
    if (packet.kind === "snapshot") return engine.receiveSnapshot(packet.snapshot, now);

    // Like the client, the simulation waits for one answer at a time, and not for longer than five seconds.
    return packet.id === syncs && now - packet.askedAt < 5_000 ? engine.confirmResynced({ ri: "i1", se: packet.se, at: packet.at }, now) : [];
  };

  const advance = (to: number, reliable: boolean): void => {
    while (now < to) {
      now += 10;
      inFlight.sort((a, b) => a.at - b.at);
      while (inFlight.length > 0 && inFlight[0]!.at <= now) {
        apply(arrive(inFlight.shift()!.packet), reliable);
      }

      apply(engine.tick(now), reliable);
    }
  };

  // The join: its snapshot may be lost like anything else.
  engine.expectBaseline(now);
  transmit({ kind: "snapshot", snapshot: snapshot(0, "e1") }, steps[0] ?? current, 5);

  for (const step of steps) {
    current = step;
    if (step.op === 0) {
      // The room restarts: new epoch, positions start over. Clients learn of it through a later event or sync.
      epoch++;
      position = 0;
    } else {
      position++;
      transmit({ kind: "event", event: event(position, `e${epoch}`) }, step, step.delay);
    }

    advance(now + 20, false);
  }

  // The network calms down; give the engine time to notice anything it missed (idle sync included).
  advance(now + 40_000, true);
  return { delivered, baselines, finalClient: { se: engine.current.se, seq: engine.current.seq }, finalServer: { se: `e${epoch}`, seq: position } };
}

describe("OrderingEngine under an unreliable network", () => {
  it("never delivers an event twice or out of order, and always converges", () => {
    fc.assert(
      fc.property(
        fc.array(
          fc.record({
            op: fc.integer({ min: 0, max: 14 }), // 0 = the room restarts, otherwise an event
            drop: fc.integer({ min: 0, max: 3 }).map((n) => n === 0),
            duplicate: fc.boolean(),
            delay: fc.integer({ min: 0, max: 400 }),
            // One step in four is late by up to six seconds.
            late: fc.tuple(fc.integer({ min: 0, max: 3 }), fc.integer({ min: 1, max: 6_000 })).map(([n, ms]) => (n === 0 ? ms : 0)),
          }),
          { minLength: 1, maxLength: 80 },
        ),
        (steps) => {
          const { delivered, baselines, finalClient, finalServer } = simulate(steps);

          // Between two baselines, events are consecutive, starting right after the baseline.
          for (let b = 0; b < baselines.length; b++) {
            const from = baselines[b]!.index;
            const to = b + 1 < baselines.length ? baselines[b + 1]!.index : delivered.length;
            let expected = baselines[b]!.at + 1;
            for (let i = from; i < to; i++) {
              expect(delivered[i]!.se).toBe(baselines[b]!.se);
              expect(delivered[i]!.seq).toBe(expected);
              expected++;
            }
          }

          // Across baselines too: no event reaches the app a second time.
          expect(new Set(delivered.map((d) => `${d.se}:${d.seq}`)).size).toBe(delivered.length);

          // Nothing is delivered before the first baseline.
          if (baselines.length > 0) expect(baselines[0]!.index).toBe(0);
          else expect(delivered).toEqual([]);

          // Eventual convergence: the client ends where the room is.
          expect(finalClient).toEqual(finalServer);
        },
      ),
      { numRuns: 300 },
    );
  });
});

// Mirrors the kept-event tests of tests/GrainWire.Tests/Client/OrderingEngineTests.cs (docs/protocol.md, section 5).
describe("OrderingEngine and kept events", () => {
  it("names no place in history until it has seen a kept event", () => {
    // A room that keeps nothing never sees a place: the client sends what it sent before rooms kept events.
    const engine = new OrderingEngine(options, 0);
    expect(engine.current.h).toBeUndefined();
    engine.receiveSnapshot(snapshot(0), 0);
    engine.receiveEvent(event(1), 1);
    expect(engine.current.h).toBeUndefined();

    engine.receiveEvent(kept(2, 7), 2);
    expect(engine.current.h).toBe(7);

    // An event that is not kept leaves the place where it was, and a snapshot moves it to the room's.
    engine.receiveEvent(event(3), 3);
    expect(engine.current.h).toBe(7);
    engine.receiveSnapshot(keptSnapshot(3, 9, { after: 7 }), 4);
    expect(engine.current.h).toBe(9);
  });

  it("gives the missed kept events before the snapshot that carries them, and none twice", () => {
    const engine = new OrderingEngine(options, 0);
    engine.receiveSnapshot(keptSnapshot(0, 2), 0);
    expect(replays(engine.receiveEvent(kept(1, 3), 1))).toEqual([1]);

    // The catch-up of a new epoch was computed from an older place than the client has reached: 3 is not given again.
    expect(replays(engine.receiveSnapshot(keptSnapshot(0, 6, { after: 2, missed: [3, 4, 6], se: "e2" }), 10))).toEqual(["R4", "R6", "S0"]);
    expect(engine.current.h).toBe(6);

    // A copy of the same snapshot is an older baseline by now and replays nothing.
    engine.receiveEvent(kept(1, 7, "e2"), 11);
    expect(engine.receiveSnapshot(keptSnapshot(0, 6, { after: 2, missed: [3, 4, 6], se: "e2" }), 12)).toEqual([]);
    expect(engine.current.h).toBe(7);
  });

  it("tells of a gap when the room says so, or the catch-up starts after the client's place", () => {
    const engine = new OrderingEngine(options, 0);
    engine.receiveSnapshot(keptSnapshot(0, 2), 0);
    expect(replays(engine.receiveSnapshot(keptSnapshot(0, 9, { after: 2, missed: [8, 9], gap: true, se: "e2" }), 1))).toEqual(["R8", "R9", "S0!"]);

    // An answer that names a later place than the client's: what lies between was not sent.
    expect(replays(engine.receiveSnapshot(keptSnapshot(0, 15, { after: 12, missed: [15], se: "e3" }), 2))).toEqual(["R15", "S0!"]);
    expect(replays(engine.receiveSnapshot(keptSnapshot(0, 15, { after: 15, se: "e4" }), 3))).toEqual(["S0"]);
  });

  it("holds back a snapshot that could hide kept events, and asks with its place", () => {
    // The room restarted and a gateway's renewal attached this connection: the snapshot knows nothing of the client's place.
    const engine = new OrderingEngine(options, 0);
    engine.receiveSnapshot(keptSnapshot(0, 2), 0);
    engine.receiveEvent(kept(1, 3), 1);
    expect(replays(engine.receiveSnapshot(keptSnapshot(0, 5, { se: "e2" }), 10))).toEqual(["sync"]);

    // The client still stands where it stood, so the room finds it behind and answers with a catch-up.
    expect(engine.current).toEqual({ ri: "i1", se: "e1", seq: 1, h: 3 });
    expect(engine.tick(1_000)).toEqual([]);
    expect(replays(engine.tick(2_010))).toEqual(["sync"]); // no answer: asked again, like any sync that is waited for
    expect(replays(engine.receiveSnapshot(keptSnapshot(0, 5, { after: 3, missed: [4, 5], se: "e2" }), 2_020))).toEqual(["R4", "R5", "S0"]);
    expect(engine.current).toEqual({ ri: "i1", se: "e2", seq: 0, h: 5 });
    expect(engine.tick(5_000)).toEqual([]);
  });

  it("holds back a snapshot of its own stream that is ahead of it", () => {
    // A gateway that lost its lease attaches the connection again: same epoch, and events were missed meanwhile.
    const engine = new OrderingEngine(options, 0);
    engine.receiveSnapshot(keptSnapshot(0, 2), 0);
    expect(replays(engine.receiveSnapshot(keptSnapshot(3, 4), 10))).toEqual(["sync"]);
    expect(engine.current).toEqual({ ri: "i1", se: "e1", seq: 0, h: 2 });
    expect(replays(engine.receiveSnapshot(keptSnapshot(3, 4, { after: 2, missed: [4] }), 20))).toEqual(["R4", "S3"]);
  });

  it("applies a snapshot without a catch-up when it cannot hide a kept event", () => {
    // At the client's own position in its own stream: every event sent to this player is here. The history position
    // moved for events that were sent to others.
    const engine = new OrderingEngine(options, 0);
    engine.receiveSnapshot(keptSnapshot(0, 2), 0);
    engine.receiveEvent(kept(1, 3), 1);
    expect(replays(engine.receiveSnapshot(keptSnapshot(1, 8), 2))).toEqual(["S1"]);
    expect(engine.current.h).toBe(8);

    // A room created again under the same id starts its history over; the old place says nothing about it.
    expect(replays(engine.receiveSnapshot(keptSnapshot(0, 1, { se: "e9", ri: "i2" }), 3))).toEqual(["S0"]);
    expect(engine.current.h).toBe(1);

    // And a first snapshot is never held back.
    const fresh = new OrderingEngine(options, 0);
    expect(replays(fresh.receiveSnapshot(keptSnapshot(4, 100), 0))).toEqual(["S4"]);
    expect(fresh.current.h).toBe(100);
  });

  it("takes the held snapshot when the server says the client is in sync", () => {
    // The snapshot was ahead of the client, and the events in between arrived while the sync was on its way.
    const engine = new OrderingEngine(options, 0);
    engine.receiveSnapshot(keptSnapshot(0, 2), 0);
    expect(replays(engine.receiveSnapshot(keptSnapshot(2, 5), 10))).toEqual(["sync"]);
    expect(replays(engine.receiveEvent(kept(1, 4), 11))).toEqual([1]);
    expect(replays(engine.receiveEvent(event(2), 12))).toEqual([2]);
    expect(replays(engine.confirmInSync(20))).toEqual(["S2"]);
    expect(engine.current).toEqual({ ri: "i1", se: "e1", seq: 2, h: 5 });
    expect(engine.tick(5_000)).toEqual([]);

    // When the client is past the held snapshot by then, only its history position is taken.
    expect(replays(engine.receiveSnapshot(keptSnapshot(3, 9), 6_000))).toEqual(["sync"]);
    engine.receiveEvent(event(3), 6_001);
    engine.receiveEvent(event(4), 6_002);
    expect(engine.confirmInSync(6_010)).toEqual([]);
    expect(engine.current).toEqual({ ri: "i1", se: "e1", seq: 4, h: 9 });
    expect(engine.confirmInSync(6_020)).toEqual([]);
  });

  it("leaves out kept events it cannot place, and ignores history fields that are not numbers", () => {
    const engine = new OrderingEngine(options, 0);
    engine.receiveSnapshot(keptSnapshot(0, 2), 0);
    const odd = { ...snapshot(0, "e2"), h: 9, after: 2, missed: [{ t: "said" }, { h: 3 }, 7, null, { t: "said", h: 4 }, { t: 5, h: 5 }, { t: "said", h: 1.5 }] } as unknown as SnapshotEnvelope;
    expect(replays(engine.receiveSnapshot(odd, 1))).toEqual(["R4", "S0"]);

    const notNumbers = { ...snapshot(0, "e3"), h: "12", after: "9", missed: { t: "said", h: 11 }, gap: "yes" } as unknown as SnapshotEnvelope;
    expect(replays(engine.receiveSnapshot(notNumbers, 2))).toEqual(["S0"]);
    expect(engine.current.h).toBe(9);
  });
});
