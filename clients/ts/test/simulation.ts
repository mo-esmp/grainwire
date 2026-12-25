import { defaultOrderingOptions, OrderingEngine } from "../src/ordering.js";
import type { OrderingAction, SentSnapshot, StreamPosition } from "../src/ordering.js";
import type { EventEnvelope, SnapshotEnvelope } from "../src/protocol.js";

const room = "counter/r1";

/** What happens in the simulated room at one moment, and what the network does with the packet it sends. */
export interface SimulationStep {
  /** 0 = the room restarts, otherwise an event. In a room that keeps events, 1 to 5 are kept ones. */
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

type Packet =
  | { kind: "event"; event: EventEnvelope }
  | { kind: "snapshot"; snapshot: SnapshotEnvelope }
  | { kind: "resynced"; id: number; askedAt: number; sent: SentSnapshot }
  | { kind: "in-sync"; id: number; askedAt: number };

/** One thing the engine was told, or a tick, and what it gave. */
export type SimulationInput = { joined: true } | { event: EventEnvelope } | { snapshot: SnapshotEnvelope } | { resynced: SentSnapshot } | { inSync: true } | { tick: true };

export interface SimulationResult {
  delivered: { se: string; seq: number }[];
  baselines: { se: string; at: number; index: number }[];
  /** The history positions of the kept events the app was given, in order, live or replayed. */
  keptGiven: number[];
  /** The history position of the first snapshot: what was kept before it was never this client's to get. */
  keptBefore: number;
  /** The kept events that were sent. */
  keptSent: number;
  /** Whether the client told its app that kept events may be missing. */
  gap: boolean;
  finalClient: { se: string | undefined; seq: number };
  finalServer: { se: string; seq: number };
}

/**
 * Simulates a room that produces events (and sometimes restarts into a new epoch) and a network that may drop,
 * duplicate and delay anything. Syncs are answered as the server does it: with a snapshot and then "resynced", which
 * says which snapshot that was. Both travel the same network, and the snapshot can be lost on it while the reply
 * arrives. A room that `keeps` events answers "in-sync" when it can, sends the catch-up of a client that names its
 * place, and after a restart sends a snapshot nobody asked for, without a catch-up, as a gateway's renewal does.
 *
 * `observe` sees everything the engine is told, every tick, and what the engine gives for it.
 */
export function simulate(
  steps: SimulationStep[],
  keeps = false,
  observe: (now: number, input: SimulationInput, gives: OrderingAction[], current: StreamPosition) => void = () => undefined,
): SimulationResult {
  let now = 0;
  let epoch = 1;
  let position = 0;
  let history = 0;
  let syncs = 0;
  let current: SimulationStep = { op: 1, drop: false, duplicate: false, delay: 0, late: 0 };
  const engine = new OrderingEngine(defaultOrderingOptions, now);
  const inFlight: { at: number; packet: Packet }[] = [];
  const result: SimulationResult = {
    delivered: [],
    baselines: [],
    keptGiven: [],
    keptBefore: 0,
    keptSent: 0,
    gap: false,
    finalClient: { se: undefined, seq: 0 },
    finalServer: { se: "e1", seq: 0 },
  };

  const told = (input: SimulationInput, gives: OrderingAction[]): OrderingAction[] => {
    observe(now, input, gives, engine.current);
    return gives;
  };

  const event = (kept: boolean): EventEnvelope => {
    const sent: EventEnvelope = { t: "changed", room, ri: "i1", se: `e${epoch}`, seq: position, d: { seq: position } };
    return kept ? { ...sent, h: history } : sent;
  };

  /** The room's snapshot now. With `place`, it carries the kept events after it. */
  const snapshot = (place?: number): SnapshotEnvelope => {
    const made: SnapshotEnvelope = {
      t: "$snapshot",
      room,
      ri: "i1",
      se: `e${epoch}`,
      at: position,
      d: { at: position },
      members: [],
      you: { player: "p", status: "online" },
    };
    if (history > 0) made.h = history;
    if (place !== undefined) {
      made.after = place;
      made.missed = Array.from({ length: history - place }, (_, i) => ({ t: "said", h: place + i + 1 }));
    }

    return made;
  };

  const transmit = (packet: Packet, step: SimulationStep, delay: number): void => {
    if (step.drop) return;
    inFlight.push({ at: now + delay, packet });
    if (step.duplicate) inFlight.push({ at: now + delay + 7 + step.late, packet });
  };

  // Until the network calms down the answer to a sync may take seconds, or a copy of its snapshot may arrive seconds later.
  const answerSync = (reliable: boolean): void => {
    const asked = engine.current;
    const id = ++syncs;
    const delay = reliable ? 1 : current.duplicate ? 30 : 30 + current.late;
    if (keeps && asked.se === `e${epoch}` && asked.seq === position && engine.ready) {
      inFlight.push({ at: now + delay, packet: { kind: "in-sync", id, askedAt: now } });
      return;
    }

    const sent = snapshot(asked.h);
    const answer: Packet = { kind: "snapshot", snapshot: sent };
    if (reliable || !current.drop) inFlight.push({ at: now + delay, packet: answer });
    inFlight.push({ at: now + delay, packet: { kind: "resynced", id, askedAt: now, sent: { ri: sent.ri, se: sent.se, at: sent.at } } });
    if (!reliable && current.duplicate) inFlight.push({ at: now + delay + 7 + current.late, packet: answer });
  };

  const apply = (actions: OrderingAction[], reliable: boolean): void => {
    for (const action of actions) {
      if (action.kind === "event") {
        result.delivered.push({ se: action.event.se, seq: action.event.seq });
        if (action.event.h !== undefined) result.keptGiven.push(action.event.h);
      } else if (action.kind === "snapshot") {
        if (result.baselines.length === 0) result.keptBefore = action.snapshot.h ?? 0;
        result.baselines.push({ se: action.snapshot.se, at: action.snapshot.at, index: result.delivered.length });
        result.keptGiven.push(...action.replayed.map((kept) => kept.h));
        result.gap ||= action.historyGap;
      } else {
        answerSync(reliable);
      }
    }
  };

  const arrive = (packet: Packet): OrderingAction[] => {
    if (packet.kind === "event") return told({ event: packet.event }, engine.receiveEvent(packet.event, now));
    if (packet.kind === "snapshot") return told({ snapshot: packet.snapshot }, engine.receiveSnapshot(packet.snapshot, now));

    // Like the client, the simulation waits for one answer at a time, and not for longer than five seconds.
    if (packet.id !== syncs || now - packet.askedAt >= 5_000) return [];
    if (packet.kind === "in-sync") return told({ inSync: true }, engine.confirmInSync(now));
    return told({ resynced: packet.sent }, engine.confirmResynced(packet.sent, now));
  };

  const advance = (to: number, reliable: boolean): void => {
    while (now < to) {
      now += 10;
      inFlight.sort((a, b) => a.at - b.at);
      while (inFlight.length > 0 && inFlight[0]!.at <= now) {
        apply(arrive(inFlight.shift()!.packet), reliable);
      }

      apply(told({ tick: true }, engine.tick(now)), reliable);
    }
  };

  // The join: its snapshot may be lost like anything else.
  engine.expectBaseline(now);
  told({ joined: true }, []);
  transmit({ kind: "snapshot", snapshot: snapshot() }, steps[0] ?? current, 5);

  for (const step of steps) {
    current = step;
    if (step.op === 0) {
      // The room restarts: new epoch, positions start over. Clients learn of it through a later event or sync.
      epoch++;
      position = 0;
      if (keeps) transmit({ kind: "snapshot", snapshot: snapshot() }, step, step.delay);
    } else {
      position++;
      const kept = keeps && step.op <= 5;
      if (kept) history++;
      transmit({ kind: "event", event: event(kept) }, step, step.delay);
    }

    advance(now + 20, false);
  }

  // The network calms down; give the engine time to notice anything it missed (idle sync included).
  advance(now + 40_000, true);
  result.keptSent = history;
  result.finalClient = { se: engine.current.se, seq: engine.current.seq };
  result.finalServer = { se: `e${epoch}`, seq: position };
  return result;
}
