import { readFileSync } from "node:fs";
import { fileURLToPath } from "node:url";
import { describe, expect, it } from "vitest";
import { defaultOrderingOptions, OrderingEngine } from "../src/ordering.js";
import type { OrderingAction, OrderingOptions, SentSnapshot, StreamPosition } from "../src/ordering.js";
import type { EventEnvelope, SnapshotEnvelope } from "../src/protocol.js";
import { simulate } from "./simulation.js";
import type { SimulationStep } from "./simulation.js";

// The ordering traces that every client's tests run (docs/client-conformance.md says how to read them). random.json is
// written from the simulation of ordering.test.ts: `npm run traces` after a change to either.

interface Trace {
  name: string;
  options?: Partial<OrderingOptions>;
  steps: TraceStep[];
}

interface TraceStep {
  ms: number;
  joined?: true;
  event?: { ri: string; se: string; seq: number; h?: number; bytes?: number };
  snapshot?: { ri: string; se: string; at: number; h?: number; after?: number; missed?: number[]; gap?: true };
  inSync?: true;
  resynced?: SentSnapshot;
  gives?: string[];
  current?: StreamPosition;
}

const directory = new URL("../../../docs/protocol-golden/ordering/", import.meta.url);
const tickMs = 10;

function read(name: string): Trace[] {
  return (JSON.parse(readFileSync(new URL(name, directory), "utf8")) as { traces: Trace[] }).traces;
}

function shown(actions: OrderingAction[]): string[] {
  return actions.flatMap((action) => {
    if (action.kind === "sync") return ["sync"];
    if (action.kind === "event") return [`event ${action.event.ri}/${action.event.se}/${action.event.seq}`];
    const { ri, se, at } = action.snapshot;
    return [...action.replayed.map((kept) => `replayed ${kept.h}`), `snapshot ${ri}/${se}/${at}${action.historyGap ? " gap" : ""}`];
  });
}

function eventOf({ ri, se, seq, h }: NonNullable<TraceStep["event"]>): EventEnvelope {
  return { t: "changed", room: "counter/r1", ri, se, seq, ...(h === undefined ? {} : { h }) };
}

function snapshotOf({ missed, ...fields }: NonNullable<TraceStep["snapshot"]>): SnapshotEnvelope {
  const catchUp = missed ? { missed: missed.map((h) => ({ t: "said", h })) } : {};
  return { t: "$snapshot", room: "counter/r1", ...fields, ...catchUp, d: null, members: [], you: { player: "p", status: "online" } };
}

function run(trace: Trace): void {
  const engine = new OrderingEngine({ ...defaultOrderingOptions, ...trace.options }, 0);
  let ticked = 0;

  const apply = (step: TraceStep): OrderingAction[] => {
    if (step.event) return engine.receiveEvent(eventOf(step.event), step.ms, step.event.bytes);
    if (step.snapshot) return engine.receiveSnapshot(snapshotOf(step.snapshot), step.ms);
    if (step.resynced) return engine.confirmResynced(step.resynced, step.ms);
    if (step.inSync) return engine.confirmInSync(step.ms);
    if (step.joined) {
      engine.expectBaseline(step.ms);
      return [];
    }

    ticked = step.ms;
    return engine.tick(step.ms);
  };

  // Every tick the trace does not mention gives nothing.
  const silentUntil = (ms: number, where: string): void => {
    while (ticked + tickMs <= ms) {
      ticked += tickMs;
      const gives = shown(engine.tick(ticked));
      if (gives.length > 0) expect.fail(`${trace.name}: the tick at ${ticked} ms, ${where}, gave ${gives.join(", ")}.`);
    }
  };

  for (const [index, step] of trace.steps.entries()) {
    // What arrives at a moment comes before the tick of that moment, which may be a step of its own.
    silentUntil(step.ms - 1, `before step ${index}`);

    expect(shown(apply(step)), `${trace.name}: step ${index}, at ${step.ms} ms`).toEqual(step.gives ?? []);
    if (step.current) expect(engine.current, `${trace.name}: after step ${index}, at ${step.ms} ms`).toEqual(step.current);
  }

  // The tick of the last moment, when the last step is something that arrives.
  silentUntil(trace.steps.at(-1)!.ms, "after the last step");
}

describe.each(["stream.json", "history.json"])("C33: the ordering traces of %s", (file) => {
  it.each(read(file))("$name", (trace) => run(trace));
});

describe("a trace that ends when something arrives", () => {
  // Event 1 is missing from 10 ms on, so the tick at 260 ms asks for it.
  const steps: TraceStep[] = [
    { ms: 0, snapshot: { ri: "i1", se: "e1", at: 0 }, gives: ["snapshot i1/e1/0"] },
    { ms: 10, event: { ri: "i1", se: "e1", seq: 2 } },
    { ms: 260, event: { ri: "i1", se: "e1", seq: 3 } },
  ];

  it("fails when it leaves out what the tick of that moment gives", () => {
    expect(() => run({ name: "short", steps })).toThrow("short: the tick at 260 ms, after the last step, gave sync.");
  });

  it("passes when a step names that tick, which is not made twice", () => {
    run({ name: "whole", steps: [...steps, { ms: 260, gives: ["sync"] }] });
  });
});

describe("C33: the ordering traces of random.json", () => {
  it("are what the simulation writes", async () => {
    await expect(randomTraces()).toMatchFileSnapshot(fileURLToPath(new URL("random.json", directory)));
  });

  // From the text and not from the file, which is not there yet when it is written for the first time.
  it("all pass", () => {
    const { traces } = JSON.parse(randomTraces()) as { traces: Trace[] };
    expect(traces).toHaveLength(plain + keeping);
    for (const trace of traces) run(trace);
  });
});

// ---------------------------------------------------------------- writing random.json

/** How many random traces are of a room that keeps no events, and of one that does. */
const plain = 100;
const keeping = 200;

function randomTraces(): string {
  const lines: string[] = [];
  for (let seed = 1; seed <= plain + keeping; seed++) {
    lines.push(JSON.stringify(randomTrace(seed, seed > plain)));
  }

  const about = `Written by clients/ts/test/simulation.ts: a room that sends events and restarts, over a network that loses, repeats and delays messages. The first ${plain} rooms keep no events, the other ${keeping} do.`;
  return `{\n  "about": ${JSON.stringify(about)},\n  "traces": [\n${lines.join(",\n")}\n  ]\n}\n`;
}

function randomTrace(seed: number, keeps: boolean): Trace {
  const steps: TraceStep[] = [];
  let end = 0;
  let last: StreamPosition | undefined;
  simulate(randomSteps(seed), keeps, (ms, input, actions, current) => {
    end = ms;
    last = current;
    const gives = actions.length > 0 ? { gives: shown(actions) } : {};
    if ("tick" in input) {
      if (actions.length > 0) steps.push({ ms, ...gives });
    } else if ("event" in input) {
      const { ri, se, seq, h } = input.event;
      steps.push({ ms, event: { ri, se, seq, ...(h === undefined ? {} : { h }) }, ...gives });
    } else if ("snapshot" in input) {
      const { ri, se, at, h, after, missed } = input.snapshot;
      const history = { ...(h === undefined ? {} : { h }), ...(after === undefined ? {} : { after }), ...(missed ? { missed: missed.map((kept) => kept.h) } : {}) };
      steps.push({ ms, snapshot: { ri, se, at, ...history }, ...gives });
    } else {
      steps.push({ ms, ...input, ...gives });
    }
  });

  // The last tick says where the client has ended.
  if (steps.at(-1)!.ms !== end) steps.push({ ms: end });
  steps.at(-1)!.current = JSON.parse(JSON.stringify(last)) as StreamPosition;
  return { name: `random ${seed}`, steps };
}

/** Like the steps ordering.test.ts draws with fast-check, from a generator of our own: the same traces from every version of it. */
function randomSteps(seed: number): SimulationStep[] {
  let state = seed;
  // mulberry32
  const below = (limit: number): number => {
    state = (state + 0x6d2b79f5) | 0;
    let t = Math.imul(state ^ (state >>> 15), 1 | state);
    t = (t + Math.imul(t ^ (t >>> 7), 61 | t)) ^ t;
    return ((t ^ (t >>> 14)) >>> 0) % limit;
  };

  return Array.from({ length: 1 + below(40) }, () => ({
    op: below(15),
    drop: below(4) === 0,
    duplicate: below(2) === 0,
    delay: below(401),
    late: below(4) === 0 ? 1 + below(6_000) : 0,
  }));
}
