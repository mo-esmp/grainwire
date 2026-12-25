import { decode as decodeMessagePack, encode as encodeMessagePack } from "@msgpack/msgpack";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { connect } from "../src/client.js";
import type { ConnectOptions, GrainWireClient, Room, RoomDefinition, UserChannel, WireFormat } from "../src/client.js";
import { ConnectError, NotConnectedError, NotSentError, OutcomeUnknownError, RejectedError, RoomClosedError } from "../src/errors.js";
import type { EventEnvelope, PresenceData, ReplyEnvelope, SnapshotEnvelope } from "../src/protocol.js";

const key = "counter/r1";

interface Counter {
  value: number;
}

function snapshotAt(at: number, value: number, se = "e1"): SnapshotEnvelope {
  return { t: "$snapshot", room: key, ri: "i1", se, at, d: { value }, members: [], you: { player: "alice", status: "online" } };
}

function changed(seq: number, value: number, se = "e1"): EventEnvelope {
  return { t: "changed", room: key, ri: "i1", se, seq, d: { value } };
}

const snapshot = snapshotAt(0, 0);

interface Published {
  topic: string;
  cmd: string;
  at: number;
  qos: number | undefined;
  /** The whole payload, as the client published it. */
  body: Record<string, unknown>;
  /** What the payload was: text is JSON, bytes are MessagePack. */
  format: WireFormat;
}

/** A gateway the test scripts: it records what the client publishes, and the test decides what comes back. */
const ended = vi.hoisted(() => vi.fn<(force?: boolean) => void>());
const gateway = vi.hoisted(() => {
  const handlers = new Map<string, (...args: unknown[]) => void>();
  const published: { topic: string; cmd: string; at: number; qos: number | undefined; body: Record<string, unknown>; format: "json" | "msgpack" }[] = [];
  const subscribed: { topic: string; qos: number | undefined }[] = [];
  const reconnects: number[] = [];
  const urls: string[] = [];
  /** The acknowledgements the client waits for, while the gateway gives none. */
  const network = { slow: false, unacknowledged: [] as (() => void)[] };
  const socket = {
    options: {},
    stream: { on: (): void => undefined },
    on(event: string, handler: (...args: unknown[]) => void): unknown {
      handlers.set(event, handler);
      return socket;
    },
    subscribe(topic: string, options: { qos?: number }, done: (error: Error | null, granted: { qos: number }[]) => void): void {
      subscribed.push({ topic, qos: options.qos });
      done(null, [{ qos: options.qos ?? 0 }]);
    },
    publish(topic: string, payload: string | Uint8Array, options: { qos?: number } | undefined, acknowledged: () => void): void {
      const text = typeof payload === "string";
      const body = (text ? JSON.parse(payload) : decodeMessagePack(payload)) as Record<string, unknown> & { cmd: string };
      published.push({ topic, cmd: body.cmd, at: Date.now(), qos: options?.qos, body, format: text ? "json" : "msgpack" });
      if (network.slow) network.unacknowledged.push(acknowledged);
      else acknowledged();
    },
    reconnect(): void {
      reconnects.push(Date.now());
    },
    end: ended,
    endAsync: (): Promise<void> => Promise.resolve(),
  };
  return { handlers, published, subscribed, reconnects, urls, network, socket };
});

vi.mock("mqtt", () => ({
  default: {
    connect: (url: string) => {
      gateway.urls.push(url);
      return gateway.socket;
    },
  },
}));

/** What the client has published to topics ending in `path`, oldest first. */
function sent(path: string): Published[] {
  return gateway.published.filter((p) => p.topic.endsWith(`/${path}`));
}

/** Delivers a message to the client's inbox and lets the client act on it. */
async function deliver(envelope: object): Promise<void> {
  gateway.handlers.get("message")?.("inbox", new TextEncoder().encode(JSON.stringify(envelope)));
  await vi.advanceTimersByTimeAsync(0);
}

function reply(to: Published, answer: Pick<ReplyEnvelope, "status" | "code" | "d" | "ri" | "se" | "at">): Promise<void> {
  return deliver({ t: "$reply", room: key, cmd: to.cmd, ...answer });
}

/** Lets time pass, 100 ms at a time (the client's tick), until the client has published `count` messages to `path`. */
async function untilSent(path: string, count: number): Promise<Published> {
  for (let elapsed = 0; sent(path).length < count; elapsed += 100) {
    if (elapsed >= 10_000) throw new Error(`The client did not publish ${path} number ${count} within 10 s.`);
    await vi.advanceTimersByTimeAsync(100);
  }

  return sent(path)[count - 1]!;
}

/** A connected client. Closed again after the test. `maximumQoS` is what the server's CONNACK announces, if anything. */
async function connected(options: Partial<ConnectOptions> = {}, maximumQoS?: number): Promise<GrainWireClient> {
  const connecting = connect({ url: "ws://gateway.test/mqtt", clientId: "c1", ...options });
  await vi.advanceTimersByTimeAsync(0);
  gateway.handlers.get("connect")?.({ properties: { userProperties: { "gw-player": "alice" }, maximumQoS } });
  client = await connecting;
  return client;
}

/** A connected client that has joined the room and has its first snapshot. */
async function joined(first: SnapshotEnvelope = snapshot): Promise<{ client: GrainWireClient; room: Room<Counter> }> {
  const client = await connected();
  const joining = client.join<Counter>("counter", "r1");
  await deliver(first);
  await reply(await untilSent("sys/join", 1), { status: "ok", code: "joined" });
  return { client, room: await joining };
}

/** Records what a room shows the app, in the order the app sees it: "S5" is a snapshot with value 5, "E6#2" an event. */
function watch(room: Room<Counter>): string[] {
  const seen: string[] = [];
  room.onSnapshot((view) => seen.push(`S${view.value}`));
  room.on<Counter>("changed", (data, meta) => seen.push(`E${data.value}#${meta.seq}`));
  return seen;
}

let client: GrainWireClient | undefined;

beforeEach(() => {
  vi.useFakeTimers();
  vi.setSystemTime(1_000_000);
  gateway.handlers.clear();
  gateway.published.length = 0;
  gateway.subscribed.length = 0;
  gateway.reconnects.length = 0;
  gateway.urls.length = 0;
  gateway.network.slow = false;
  gateway.network.unacknowledged.length = 0;
  ended.mockClear();
});

afterEach(async () => {
  await client?.close();
  client = undefined;
  vi.useRealTimers();
});

describe("a room whose server restarted", () => {
  it("does not show the app a late snapshot of an epoch the room has left", async () => {
    const { room } = await joined();
    const seen = watch(room);
    await deliver(changed(1, 1));

    // The room restarted on the server, and the client follows the new epoch.
    await deliver(snapshotAt(0, 10, "e2"));
    await deliver(changed(1, 11, "e2"));

    // What was still on its way from the old epoch: its snapshot, and an event the app already has.
    await deliver(snapshot);
    await deliver(changed(1, 1));
    await deliver(changed(2, 12, "e2"));
    expect(seen).toEqual(["S0", "E1#1", "S10", "E11#1", "E12#2"]);
    expect(room.view).toEqual({ value: 10 });
  });

  it("returns from a late snapshot of an older epoch when the server answers its sync", async () => {
    // The client joins in epoch e2. A snapshot of e1, which it never saw, arrives late and looks like a restart.
    const { room } = await joined(snapshotAt(4, 4, "e2"));
    const seen = watch(room);
    await deliver(snapshotAt(7, 70, "e1"));

    // The server answers a sync with the snapshot of e2, the epoch that is current, and says in its reply which
    // snapshot that was. The room follows e2 again.
    const syncing = room.sync();
    const sync = await untilSent("sys/sync", 1);
    await deliver(snapshotAt(5, 5, "e2"));
    await reply(sync, { status: "ok", code: "resynced", ri: "i1", se: "e2", at: 5 });
    await syncing;
    await deliver(changed(6, 6, "e2"));
    expect(seen).toEqual(["S4", "S70", "S5", "E6#6"]);
  });

  it("C32: stays on its epoch when a sync's own snapshot is lost and a late one of an older epoch arrives in its place", async () => {
    const { room } = await joined();
    const seen = watch(room);
    await deliver(changed(1, 1));
    await deliver(snapshotAt(0, 10, "e2"));
    await deliver(changed(1, 11, "e2"));

    // The server answers a sync with a snapshot of e2 (at 3), which is lost. What arrives between the request and
    // the reply is a snapshot of e1 that was still on its way.
    const syncing = room.sync();
    const sync = await untilSent("sys/sync", 1);
    await deliver(snapshot);
    await reply(sync, { status: "ok", code: "resynced", ri: "i1", se: "e2", at: 3 });
    await syncing;

    // The room is still on e2: nothing of e1 is shown a second time.
    await deliver(changed(1, 1));
    expect(seen).toEqual(["S0", "E1#1", "S10", "E11#1"]);
    expect(room.view).toEqual({ value: 10 });
  });
});

describe("a room the server put the player out of", () => {
  it.each([
    ["kicked", "bye", "not-member"],
    ["closed", "done", "room-not-found"],
  ] as const)("keeps the room's reason (%s) and message when the reply to a request comes behind the notice", async (reason, message, code) => {
    const opened = await joined();
    const closed: unknown[] = [];
    opened.room.onClosed((info) => closed.push(info));
    const adding = opened.room.request("add", { amount: 1 });
    void adding.catch(() => undefined);
    const command = await untilSent("cmd/add", 1);

    // The gateway holds a reply that says the player is out until the room's own notice has gone out ahead of it.
    await deliver({ t: "$closed", room: key, ri: "i1", d: { reason, message } });
    await reply(command, { status: "error", code });

    await expect(adding).rejects.toThrow();
    expect(closed).toEqual([{ reason, message }]);
    expect(opened.room.closed).toBe(true);
  });
});

describe("a join that fails", () => {
  it("C31: leaves the room again when the server accepted it and only the reply was lost", async () => {
    const client = await connected({ requestTimeoutMs: 1_000 });
    const failed = expect(client.join("counter", "r1")).rejects.toBeInstanceOf(OutcomeUnknownError);
    await untilSent("sys/join", 1);

    // The snapshot shows that the server has this connection in the room. The reply never comes.
    await deliver(snapshot);
    await vi.advanceTimersByTimeAsync(1_100);
    await failed;
    expect(sent("sys/leave").length).toBe(1);
  });

  it("C31: leaves the room again when no snapshot follows the reply", async () => {
    const client = await connected({ requestTimeoutMs: 1_000 });
    const failed = expect(client.join("counter", "r1")).rejects.toBeInstanceOf(OutcomeUnknownError);
    await reply(await untilSent("sys/join", 1), { status: "ok", code: "joined" });
    await vi.advanceTimersByTimeAsync(1_100);
    await failed;
    expect(sent("sys/leave").length).toBe(1);
  });

  it("sends its cleanup again while no reply to it arrives", async () => {
    const client = await connected({ requestTimeoutMs: 1_000 });
    const failed = expect(client.join("counter", "r1")).rejects.toBeInstanceOf(OutcomeUnknownError);
    await untilSent("sys/join", 1);
    await vi.advanceTimersByTimeAsync(1_100);
    await failed;

    const first = await untilSent("sys/leave", 1);
    const second = await untilSent("sys/leave", 2);
    expect(second.cmd).toBe(first.cmd);
  });

  it("does not send its cleanup again once the app has joined the room anew", async () => {
    const client = await connected({ requestTimeoutMs: 1_000 });
    const failed = expect(client.join("counter", "r1")).rejects.toBeInstanceOf(OutcomeUnknownError);
    await untilSent("sys/join", 1);
    await vi.advanceTimersByTimeAsync(1_100);
    await failed;
    expect(sent("sys/leave").length).toBe(1);

    // The server did the cleanup, but its reply is lost too. The app joins again at once, and this time it works.
    const before = sent("sys/join").length;
    const joining = client.join<Counter>("counter", "r1");
    await deliver(snapshot);
    await reply(await untilSent("sys/join", before + 1), { status: "ok", code: "joined" });
    const room = await joining;
    const seen = watch(room);

    // A second copy of the old cleanup would take the new membership with it. None is sent,
    await vi.advanceTimersByTimeAsync(6_000);
    expect(sent("sys/leave").length).toBe(1);

    // and the room goes on as joined.
    await deliver(changed(1, 1));
    expect(seen).toEqual(["S0", "E1#1"]);
  });

  it("C36: is not sent a leave of the app's again either, whose reply was lost, once the room is joined anew", async () => {
    const opened = await joined();
    const leaving = opened.room.leave();
    expect(sent("sys/leave").length).toBe(1);

    // The server let the player go, but its reply is lost. The app joins again at once.
    const joining = opened.client.join<Counter>("counter", "r1");
    await leaving;
    await deliver(snapshot);
    await reply(await untilSent("sys/join", 2), { status: "ok", code: "joined" });
    const seen = watch(await joining);

    // A second copy of the leave would take the new membership with it. None is sent, and the room goes on.
    await vi.advanceTimersByTimeAsync(6_000);
    expect(sent("sys/leave").length).toBe(1);
    await deliver(changed(1, 1));
    expect(seen).toEqual(["S0", "E1#1"]);
  });

  it("has nothing to leave when the server refused it", async () => {
    const client = await connected();
    const failed = expect(client.join("counter", "r1")).rejects.toBeInstanceOf(RejectedError);
    await reply(await untilSent("sys/join", 1), { status: "rejected", code: "room-full" });
    await failed;
    await vi.advanceTimersByTimeAsync(1_000);
    expect(sent("sys/leave").length).toBe(0);
  });
});

describe("a command answered with not-joined", () => {
  it("waits while the join it needs cannot be done yet, and goes out again once the room is back", async () => {
    const opened = await joined();

    let outcome: unknown = "pending";
    const adding = opened.room.request<number>("add", { amount: 5 });
    void adding.then((result) => (outcome = result), (error: unknown) => (outcome = error));
    const first = await untilSent("cmd/add", 1);
    await reply(first, { status: "error", code: "not-joined" });

    // The join the command needs fails for a passing reason, twice.
    await reply(await untilSent("sys/join", 2), { status: "error", code: "unavailable" });
    expect(sent("cmd/add").length).toBe(1);
    await reply(await untilSent("sys/join", 3), { status: "error", code: "unavailable" });

    // The room keeps trying, a little later each time, and the command is not sent to a room that is not joined.
    const last = await untilSent("sys/join", 4);
    expect(sent("cmd/add").length).toBe(1);
    expect(outcome).toBe("pending");

    // 0.5 s, then 1 s, each with up to 25% jitter and found by a tick that comes every 100 ms.
    const joins = sent("sys/join").map((join) => join.at);
    const afterFirst = joins[2]! - joins[1]!;
    const afterSecond = joins[3]! - joins[2]!;
    expect(afterFirst).toBeGreaterThanOrEqual(375);
    expect(afterFirst).toBeLessThanOrEqual(625 + 100);
    expect(afterSecond).toBeGreaterThanOrEqual(750);
    expect(afterSecond).toBeLessThanOrEqual(1_250 + 100);

    // Back in the room: the command goes out again at once (not when its retry timer comes round), under its original id.
    await deliver(snapshot);
    await reply(last, { status: "ok", code: "joined" });
    expect(sent("cmd/add").length).toBe(2);
    const second = sent("cmd/add")[1]!;
    expect(second.cmd).toBe(first.cmd);
    await reply(second, { status: "ok", d: 5 });
    expect(await adding).toBe(5);
    expect(sent("sys/join").length).toBe(4);
    expect(sent("cmd/add").length).toBe(2);
  });

  it("does not start a join before the one that is already waiting for its next try", async () => {
    const opened = await joined();

    const adding = opened.room.request<number>("add", { amount: 5 });
    void adding.catch(() => undefined);
    await reply(await untilSent("cmd/add", 1), { status: "error", code: "not-joined" });
    await reply(await untilSent("sys/join", 2), { status: "error", code: "unavailable" });

    // A second command, made while the room waits to join again, waits for that join.
    const subtracting = opened.room.request<number>("subtract", { amount: 1 });
    void subtracting.catch(() => undefined);
    expect(sent("sys/join").length).toBe(2);

    // Both commands go out once the room is back, each once.
    const rejoin = await untilSent("sys/join", 3);
    await deliver(snapshot);
    await reply(rejoin, { status: "ok", code: "joined" });
    expect(sent("cmd/add").length).toBe(2);
    expect(sent("cmd/subtract").length).toBe(1);
    await reply(sent("cmd/add")[1]!, { status: "ok", d: 5 });
    await reply(sent("cmd/subtract")[0]!, { status: "ok", d: 4 });
    expect(await adding).toBe(5);
    expect(await subtracting).toBe(4);
    expect(sent("sys/join").length).toBe(3);
  });

  it("is not sent again by its retry timer while the room is still waiting to join", async () => {
    const opened = await joined();

    const adding = opened.room.request<number>("add", { amount: 5 });
    void adding.catch(() => undefined);
    const first = await untilSent("cmd/add", 1);
    await reply(first, { status: "error", code: "not-joined" });

    // The join keeps failing for longer than the retry timer of the command (3 s): 0.5 s, 1 s, 2 s, then 4 s.
    for (let attempt = 2; attempt <= 5; attempt++) {
      await reply(await untilSent("sys/join", attempt), { status: "error", code: "unavailable" });
    }

    const last = await untilSent("sys/join", 6);
    expect(last.at - first.at).toBeGreaterThan(3_000);
    expect(sent("cmd/add").length).toBe(1);

    // Back in the room: now it goes out, under its original id.
    await deliver(snapshot);
    await reply(last, { status: "ok", code: "joined" });
    expect(sent("cmd/add").length).toBe(2);
    expect(sent("cmd/add")[1]!.cmd).toBe(first.cmd);
    await reply(sent("cmd/add")[1]!, { status: "ok", d: 5 });
    expect(await adding).toBe(5);
  });
});

describe("the reconnect back-off", () => {
  const accepted = { properties: { userProperties: { "gw-player": "alice" } } };

  /** The connection ends, or an attempt fails. Returns how long the client waits before it tries again. */
  async function waitAfterClose(): Promise<number> {
    const attempts = gateway.reconnects.length;
    const closedAt = Date.now();
    gateway.handlers.get("close")?.();
    for (let elapsed = 0; gateway.reconnects.length === attempts; elapsed += 25) {
      if (elapsed >= 60_000) throw new Error("The client did not try to reconnect within 60 s.");
      await vi.advanceTimersByTimeAsync(25);
    }

    return gateway.reconnects[attempts]! - closedAt;
  }

  /** The server accepts the attempt that is under way. */
  async function accept(): Promise<void> {
    gateway.handlers.get("connect")?.(accepted);
    await vi.advanceTimersByTimeAsync(0);
  }

  beforeEach(() => {
    // The middle of the random spread: every wait is exactly the delay.
    vi.spyOn(Math, "random").mockReturnValue(0.5);
  });

  afterEach(() => {
    vi.restoreAllMocks();
  });

  it("C28: is kept when every connection ends soon after it was made", async () => {
    await connected({ reconnectDelayMs: 100, maxReconnectDelayMs: 2_000 });

    // The server accepts every connection and ends it at once, as it does when a room's snapshot is too large.
    const waits: number[] = [];
    for (let i = 0; i < 6; i++) {
      waits.push(await waitAfterClose());
      await accept();
    }

    expect(waits).toEqual([100, 200, 400, 800, 1_600, 2_000]);
  });

  it("C28: starts again once a connection has lasted as long as the longest wait", async () => {
    await connected({ reconnectDelayMs: 100, maxReconnectDelayMs: 2_000 });
    expect(await waitAfterClose()).toBe(100);
    await accept();
    expect(await waitAfterClose()).toBe(200);
    await accept();

    await vi.advanceTimersByTimeAsync(2_000);
    expect(await waitAfterClose()).toBe(100);
  });

  it("starts again, and asks for a new token, when the server closed the connection because its token expired", async () => {
    let tokens = 0;
    await connected({ reconnectDelayMs: 100, maxReconnectDelayMs: 2_000, token: () => `t${++tokens}` });
    expect(await waitAfterClose()).toBe(100);
    await accept();
    expect(await waitAfterClose()).toBe(200);
    await accept();
    expect(tokens).toBe(3);

    // The token expires long before the connection has lasted as long as the longest wait.
    gateway.handlers.get("disconnect")?.({ cmd: "disconnect", reasonCode: 0xa0 });
    expect(await waitAfterClose()).toBe(100);
    expect(tokens).toBe(4);
    expect(gateway.socket.options).toMatchObject({ password: "t4" });
  });

  it("is kept when the server closed the connection for another reason", async () => {
    await connected({ reconnectDelayMs: 100, maxReconnectDelayMs: 2_000 });
    gateway.handlers.get("disconnect")?.({ cmd: "disconnect", reasonCode: 0xa0 });
    expect(await waitAfterClose()).toBe(100);
    await accept();

    // The reason of the connection before is not this one's: server shutting down.
    expect(await waitAfterClose()).toBe(200);
    await accept();
    gateway.handlers.get("disconnect")?.({ cmd: "disconnect", reasonCode: 0x8b });
    expect(await waitAfterClose()).toBe(400);
  });

  it("is kept while the server cannot be reached, however long that takes", async () => {
    await connected({ reconnectDelayMs: 100, maxReconnectDelayMs: 2_000 });
    await vi.advanceTimersByTimeAsync(5_000);

    // The first wait is short, because the connection had lasted. No attempt after it connects.
    const waits: number[] = [];
    for (let i = 0; i < 7; i++) waits.push(await waitAfterClose());

    expect(waits).toEqual([100, 200, 400, 800, 1_600, 2_000, 2_000]);
  });
});

/** The connection drops and comes back; the client then joins its rooms again. */
async function reconnected(): Promise<void> {
  gateway.handlers.get("close")?.();
  await vi.advanceTimersByTimeAsync(1_000);
  gateway.handlers.get("connect")?.({ properties: { userProperties: { "gw-player": "alice" } } });
  await vi.advanceTimersByTimeAsync(0);
}

describe("a sync that waits for its reply across a reconnect", () => {
  it("C39: is not sent on the next connection, and does not end the sync made there", async () => {
    const { room } = await joined();
    const first = room.sync();
    await untilSent("sys/sync", 1);
    await reconnected();
    await first;
    await deliver(snapshotAt(0, 0, "e2"));
    await reply(await untilSent("sys/join", 2), { status: "ok", code: "joined" });

    let over = false;
    const second = room.sync().then(() => (over = true));
    const sync = await untilSent("sys/sync", 2);
    // Past the first one's time, and not past the second one's.
    await vi.advanceTimersByTimeAsync(4_500);
    expect(over).toBe(false);
    expect(sent("sys/sync").slice(1).every((p) => p.cmd === sync.cmd)).toBe(true);
    await reply(sync, { status: "ok", code: "in-sync" });
    await second;
  });
});

describe("a command that waits for its reply across a reconnect", () => {
  it("C29: goes out again once its room is joined again", async () => {
    const opened = await joined();

    const adding = opened.room.request<number>("add", { amount: 5 });
    void adding.catch(() => undefined);
    const first = await untilSent("cmd/add", 1);

    await reconnected();
    const rejoin = await untilSent("sys/join", 2);
    expect(sent("cmd/add").length).toBe(1);
    await deliver(snapshot);
    await reply(rejoin, { status: "ok", code: "joined" });

    expect(sent("cmd/add").length).toBe(2);
    expect(sent("cmd/add")[1]!.cmd).toBe(first.cmd);
    await reply(sent("cmd/add")[1]!, { status: "ok", d: 5 });
    expect(await adding).toBe(5);
  });

  it("C30: waits for a room that could not be joined again yet", async () => {
    const opened = await joined();

    const adding = opened.room.request<number>("add", { amount: 5 });
    void adding.catch(() => undefined);
    const first = await untilSent("cmd/add", 1);

    // The join after the reconnect fails for a passing reason: the room is not joined, so the command stays back.
    await reconnected();
    await reply(await untilSent("sys/join", 2), { status: "error", code: "unavailable" });
    expect(sent("cmd/add").length).toBe(1);

    // The room tries again, and takes its command with it.
    const rejoin = await untilSent("sys/join", 3);
    expect(sent("cmd/add").length).toBe(1);
    await deliver(snapshot);
    await reply(rejoin, { status: "ok", code: "joined" });
    expect(sent("cmd/add").length).toBe(2);
    expect(sent("cmd/add")[1]!.cmd).toBe(first.cmd);
    await reply(sent("cmd/add")[1]!, { status: "ok", d: 5 });
    expect(await adding).toBe(5);
  });
});

describe("a command made while its room is not joined again yet", () => {
  it("C30: stays back until the room is, and then goes out once, unless its time is up", async () => {
    const opened = await joined();
    await reconnected();
    await reply(await untilSent("sys/join", 2), { status: "error", code: "unavailable" });

    // The room waits to join again. A command made now would only be answered with "not-joined".
    const adding = opened.room.request<number>("add", { amount: 5 });
    const impatient = opened.room.request("add", undefined, { timeoutMs: 200 }).catch((error: unknown) => error);
    await vi.advanceTimersByTimeAsync(300);
    expect(await impatient).toBeInstanceOf(OutcomeUnknownError);
    await reply(await untilSent("sys/join", 3), { status: "error", code: "unavailable" });
    const rejoin = await untilSent("sys/join", 4);
    expect(sent("cmd/add").length).toBe(0);

    await deliver(snapshot);
    await reply(rejoin, { status: "ok", code: "joined" });
    expect(sent("cmd/add").length).toBe(1);
    await reply(sent("cmd/add")[0]!, { status: "ok", d: 5 });
    expect(await adding).toBe(5);
  });

  it("is sent at once from a handler of the snapshot that shows the room is joined again", async () => {
    const opened = await joined();
    await reconnected();
    const adding: Promise<number>[] = [];
    opened.room.onSnapshot((view) => {
      if (view.value === 1) adding.push(opened.room.request<number>("add"));
    });
    await deliver(snapshotAt(1, 1));
    expect(sent("cmd/add").length).toBe(1);
    await reply(await untilSent("sys/join", 2), { status: "ok", code: "joined" });
    expect(sent("cmd/add").length).toBe(1);
    await reply(sent("cmd/add")[0]!, { status: "ok", d: 5 });
    expect(await adding[0]).toBe(5);
  });

  it("fails when the room turns out to be gone, and is not sent", async () => {
    const opened = await joined();
    await reconnected();
    await reply(await untilSent("sys/join", 2), { status: "error", code: "unavailable" });
    const outcome = opened.room.request("add").catch((error: unknown) => error);
    await reply(await untilSent("sys/join", 3), { status: "error", code: "room-not-found" });
    expect(await outcome).toBeInstanceOf(RoomClosedError);
    await vi.advanceTimersByTimeAsync(20_000);
    expect(sent("cmd/add").length).toBe(0);
  });

  it("does not wait for the other rooms of the client", async () => {
    const opened = await joined();
    const other = "counter/r2";
    const joining = opened.client.join("counter", "r2");
    await deliver({ ...snapshot, room: other });
    await deliver({ t: "$reply", room: other, cmd: (await untilSent("sys/join", 2)).cmd, status: "ok", code: "joined" });
    await joining;
    const adding = opened.room.request<number>("add");
    await reconnected();

    // The other room does not answer. This one is back, and its command goes out, once.
    await untilSent("sys/join", 4);
    const rejoins = sent("sys/join").slice(2);
    await deliver(snapshot);
    await reply(rejoins.find((join) => join.topic === `rooms/${key}/sys/join`)!, { status: "ok", code: "joined" });
    expect(sent("cmd/add").length).toBe(2);
    await deliver({ t: "$reply", room: other, cmd: rejoins.find((join) => join.topic === `rooms/${other}/sys/join`)!.cmd, status: "ok", code: "joined" });
    expect(sent("cmd/add").length).toBe(2);
    await reply(sent("cmd/add")[1]!, { status: "ok", d: 5 });
    expect(await adding).toBe(5);
  });
});

describe("a command whose time ran out while the device slept", () => {
  it("C35: is not sent again, and its outcome is unknown", async () => {
    const opened = await joined();
    const outcome = opened.room.request("add", { amount: 5 }).catch((error: unknown) => error);
    await untilSent("cmd/add", 1);
    gateway.handlers.get("close")?.();
    await vi.advanceTimersByTimeAsync(1_000);

    // No timer runs meanwhile. The connection and the join come back before the first one does.
    vi.setSystemTime(Date.now() + 660_000);
    gateway.handlers.get("connect")?.({ properties: { userProperties: { "gw-player": "alice" } } });
    for (let i = 0; i < 20; i++) await Promise.resolve();
    const rejoin = sent("sys/join")[1]!;
    for (const answer of [snapshot, { t: "$reply", room: key, cmd: rejoin.cmd, status: "ok", code: "joined" }]) {
      gateway.handlers.get("message")?.("inbox", new TextEncoder().encode(JSON.stringify(answer)));
    }

    for (let i = 0; i < 20; i++) await Promise.resolve();
    expect(await outcome).toBeInstanceOf(OutcomeUnknownError);
    await vi.advanceTimersByTimeAsync(20_000);
    expect(sent("cmd/add").length).toBe(1);
  });
});

describe("a request that waits for its reply", () => {
  it("C35: cannot wait until the server has forgotten the command", async () => {
    const { room } = await joined();
    for (const timeoutMs of [300_001, Infinity, NaN]) {
      await expect(room.request("add", undefined, { timeoutMs })).rejects.toThrow(new RangeError("timeoutMs must be at most 300000."));
    }
    expect(sent("cmd/add")).toEqual([]);

    // The longest it can wait ends well before.
    const outcome = room.request("add", undefined, { timeoutMs: 300_000 }).catch((error: unknown) => error);
    await vi.advanceTimersByTimeAsync(301_000);
    expect(await outcome).toBeInstanceOf(OutcomeUnknownError);
  });

  it("C41: has an unknown outcome when the client is closed after it was sent", async () => {
    const opened = await joined();
    const outcome = (request: Promise<unknown>): Promise<unknown> => request.catch((error: unknown) => error);
    const wasSent = outcome(opened.room.request("add"));
    await untilSent("cmd/add", 1);
    await reconnected();
    const heldBack = outcome(opened.room.request("add"));
    await opened.client.close();
    expect(await wasSent).toEqual(new OutcomeUnknownError(sent("cmd/add")[0]!.cmd));
    expect(await heldBack).toBeInstanceOf(NotConnectedError);
    expect(sent("cmd/add").length).toBe(1);
  });
});

describe("a command sent without waiting for its reply", () => {
  it("C37: fails when the app sends it the moment the client is connected again, and works once the room is", async () => {
    const opened = await joined();
    const errors: unknown[] = [];
    opened.client.onStateChange((state) => {
      if (state !== "connected") return;
      try {
        opened.room.send("add");
      } catch (error) {
        errors.push(error);
      }
    });
    await reconnected();
    expect(errors).toEqual([expect.any(NotConnectedError)]);
    expect(sent("cmd/add").length).toBe(0);

    // The snapshot of the join comes before its reply: a handler that is given it can send.
    opened.room.onSnapshot((view) => {
      if (view.value === 1) opened.room.send("add");
    });
    await deliver(snapshotAt(1, 1));
    expect(sent("cmd/add").length).toBe(1);
    await reply(sent("sys/join")[1]!, { status: "ok", code: "joined" });
    opened.room.send("add");
    expect(sent("cmd/add").map((command) => command.body.noreply)).toEqual([true, true]);
  });

  it("C37: fails while the room could not be joined again yet", async () => {
    const opened = await joined();
    await reconnected();
    await reply(await untilSent("sys/join", 2), { status: "error", code: "unavailable" });
    expect(opened.client.state).toBe("connected");
    expect(() => opened.room.send("add")).toThrow(NotConnectedError);
    const rejoin = await untilSent("sys/join", 3);
    expect(() => opened.room.send("add")).toThrow(NotConnectedError);
    await deliver(snapshotAt(1, 1));
    await reply(rejoin, { status: "ok", code: "joined" });
    opened.room.send("add");
    expect(sent("cmd/add").length).toBe(1);
  });

  it("fails after the gateway said that it does not know the connection is in the room", async () => {
    const opened = await joined();
    void opened.room.request("add").catch(() => undefined);
    await reply(await untilSent("cmd/add", 1), { status: "error", code: "not-joined" });
    expect(() => opened.room.send("add")).toThrow(NotConnectedError);
  });
});

describe("a network that takes nothing", () => {
  it("has 1000 messages of the app waiting for it at most", async () => {
    const { room } = await joined();
    gateway.network.slow = true;
    const waiting = room.request("add").catch((error: unknown) => error);
    for (let i = 1; i < 1_000; i++) room.send("fill");
    expect(() => room.send("add")).toThrow(NotSentError);
    await expect(room.request("add")).rejects.toThrow("1000 messages are waiting for the connection already. This one was not sent.");
    expect(sent("cmd/add").length).toBe(1);

    // One that may have arrived already keeps waiting, and goes out when there is room again.
    await vi.advanceTimersByTimeAsync(4_000);
    expect(sent("cmd/add").length).toBe(1);
    for (const acknowledge of gateway.network.unacknowledged.splice(0)) acknowledge();
    expect((await untilSent("cmd/add", 2)).cmd).toBe(sent("cmd/add")[0]!.cmd);
    await reply(sent("cmd/add")[1]!, { status: "ok", d: 3 });
    expect(await waiting).toBe(3);
    room.send("add");
  });

  it("leaves places for the messages of the client itself, and a new connection starts with none taken", async () => {
    const { client, room } = await joined();
    gateway.network.slow = true;
    for (let i = 0; i < 1_000; i++) room.send("fill");
    const syncing = room.sync();
    expect(sent("sys/sync").length).toBe(1);
    await reply(sent("sys/sync")[0]!, { status: "ok", code: "in-sync" });
    await syncing;

    // The acknowledgements of the old connection say nothing about the new one.
    gateway.handlers.get("close")?.();
    await vi.advanceTimersByTimeAsync(1_000);
    const old = gateway.network.unacknowledged.splice(0);
    gateway.handlers.get("connect")?.({ properties: { userProperties: { "gw-player": "alice" } } });
    await deliver(snapshot);
    await reply(await untilSent("sys/join", 2), { status: "ok", code: "joined" });
    expect(client.state).toBe("connected");
    for (const acknowledge of old) acknowledge();
    for (let i = 1; i < 1_000; i++) room.send("fill"); // the join is one that waits
    expect(() => room.send("fill")).toThrow(NotSentError);
  });

  it("has a room joined again as soon as there is a place", async () => {
    const { client, room } = await joined();
    gateway.network.slow = true;
    for (let i = 0; i < 1_000; i++) room.send("fill");
    const leaving = Array.from({ length: 1_000 }, (_, i) => client.request("leave", `counter/x${i}`, "sys/leave", {}));
    for (const leave of leaving) leave.catch(() => undefined);

    // The gateway does not know the connection is in the room, and the join finds no place.
    const adding = room.request("add").catch((error: unknown) => error);
    expect(await adding).toBeInstanceOf(NotSentError);
    room._notJoined();
    await vi.advanceTimersByTimeAsync(0);
    expect(sent("sys/join").length).toBe(1);
    for (const acknowledge of gateway.network.unacknowledged.splice(0)) acknowledge();
    await untilSent("sys/join", 2);
  });
});

describe("what a server can make the client keep", () => {
  /** Delivers a message that has this many bytes, with something in it that the client ignores. */
  function deliverSized(envelope: object, bytes: number): Promise<void> {
    const pad = "x".repeat(bytes - JSON.stringify({ ...envelope, pad: "" }).length);
    return deliver({ ...envelope, pad });
  }

  async function joinedWith(options: Partial<ConnectOptions>): Promise<Room<Counter>> {
    const client = await connected(options);
    const joining = client.join<Counter>("counter", "r1");
    await deliver(snapshot);
    await reply(await untilSent("sys/join", 1), { status: "ok", code: "joined" });
    return joining;
  }

  it("limits the events that wait for a missing one by their size too", async () => {
    const room = await joinedWith({ maxIncomingMessageBytes: 4_096 });
    const seen = watch(room);
    seen.length = 0;

    // 16 times 4,096 bytes may wait: 16 of these events. The first is pushed out by the 17th.
    for (let seq = 2; seq <= 18; seq++) await deliverSized(changed(seq, seq), 4_000);
    await deliver(changed(1, 1));
    const sync = await untilSent("sys/sync", 1);
    expect(sync.body.seq).toBe(1);
    await deliver(snapshotAt(2, 2));
    await reply(sync, { status: "ok", code: "resynced", ri: "i1", se: "e1", at: 2 });
    expect(seen).toEqual(["E1#1", "S2", ...Array.from({ length: 16 }, (_, i) => `E${i + 3}#${i + 3}`)]);
  });

  it("C43: keeps no more members than a snapshot could list", async () => {
    const room = await joinedWith({ maxIncomingMessageBytes: 4_096 });
    let told = 0;
    room.onPresence(() => told++);
    let seq = 0;
    const player = (number: number): string => `p${String(number).padStart(2, "0")}${"x".repeat(97)}`;
    const present = (number: number, status = "online"): Promise<void> =>
      deliver({ t: "$presence", room: key, ri: "i1", se: "e1", seq: ++seq, d: { player: player(number), status, role: "abcdefgh" } });
    const names = (): string[] => room.members.map((member) => member.player.slice(0, 3));

    // Each takes 128 bytes at least, so 32 of them fill a message.
    for (let number = 0; number < 40; number++) await present(number);
    expect(told).toBe(40);
    expect(names()).toEqual(Array.from({ length: 32 }, (_, i) => player(i).slice(0, 3)));

    // One that is there changes, one leaves, and another one takes the place.
    await present(5, "reconnecting");
    await present(0, "left");
    await present(50);
    await present(51);
    expect(told).toBe(44);
    expect(room.members.length).toBe(32);
    expect(names().slice(-2)).toEqual(["p05", "p50"]);

    // A snapshot counts anew.
    seq = 50;
    await deliver({ ...snapshotAt(50, 0), members: [{ player: player(1), role: "abcdefgh", status: "online" }] });
    for (let number = 1; number < 40; number++) await present(number);
    expect(names()).toEqual(Array.from({ length: 32 }, (_, i) => player(i + 1).slice(0, 3)));
  });

  it("does not list a member whose name or role is no text", async () => {
    const room = await joinedWith({});
    await deliver({ t: "$presence", room: key, ri: "i1", se: "e1", seq: 1, d: { player: { a: 1 }, status: "online" } });
    await deliver({ t: "$presence", room: key, ri: "i1", se: "e1", seq: 2, d: { player: "bob", role: { a: 1 }, status: "online" } });
    expect(room.members).toEqual([{ player: "bob", role: undefined, status: "online" }]);
  });

  it("C43: takes a member whose status it does not know for online, and keeps nothing else of what the server says", async () => {
    const room = await joinedWith({});
    const told: PresenceData[] = [];
    room.onPresence((presence) => told.push(presence));
    const large = "x".repeat(100_000);
    await deliver({ t: "$presence", room: key, ri: "i1", se: "e1", seq: 1, d: { player: "bob", status: large, more: large } });
    await deliver({ t: "$presence", room: key, ri: "i1", se: "e1", seq: 2, d: { player: "carol", status: { a: large } } });
    await deliver({ t: "$presence", room: key, ri: "i1", se: "e1", seq: 3, d: { player: "alice", status: large } });
    const online = ["bob", "carol", "alice"].map((player) => ({ player, role: undefined, status: "online" }));
    expect(room.members).toEqual(online);
    expect(told).toEqual(online);
    expect(room.you).toEqual({ player: "alice", role: undefined, status: "online" });
  });
});

describe("the MQTT quality of service", () => {
  it("is 1 for requests and 0 for the inbox unless the app chooses otherwise", async () => {
    const client = await connected();
    expect(gateway.subscribed).toEqual([{ topic: "clients/c1/inbox", qos: 0 }]);

    const joining = client.join<Counter>("counter", "r1");
    await deliver(snapshot);
    await reply(await untilSent("sys/join", 1), { status: "ok", code: "joined" });
    const room = await joining;
    void room.request("add", { amount: 1 }).catch(() => undefined);
    room.send("add", { amount: 1 });
    await untilSent("cmd/add", 2);

    expect(gateway.published.map((p) => p.qos)).toEqual([1, 1, 1]);
  });

  it("is what commandQos and inboxQos say, for every request and for the inbox", async () => {
    const client = await connected({ commandQos: 2, inboxQos: 2 });
    expect(gateway.subscribed).toEqual([{ topic: "clients/c1/inbox", qos: 2 }]);

    const joining = client.join<Counter>("counter", "r1");
    await deliver(snapshot);
    await reply(await untilSent("sys/join", 1), { status: "ok", code: "joined" });
    const room = await joining;
    void room.request("add", { amount: 1 }).catch(() => undefined);
    room.send("add", { amount: 1 });
    await untilSent("cmd/add", 2);

    // A request that is sent again keeps the level, as it keeps its command id.
    await untilSent("cmd/add", 3);
    expect(gateway.published.map((p) => p.qos)).toEqual([2, 2, 2, 2]);
  });

  it("fails a request at once, and sends nothing, when the server takes no message at commandQos", async () => {
    const client = await connected({ commandQos: 2 }, 1);

    await expect(client.join<Counter>("counter", "r1")).rejects.toThrow(NotSentError);
    expect(gateway.published).toEqual([]);

    // The same client is fine at the level the server takes.
    await client.close();
    const lower = await connected({ commandQos: 1 }, 1);
    const joining = lower.join<Counter>("counter", "r1");
    await deliver(snapshot);
    await reply(await untilSent("sys/join", 1), { status: "ok", code: "joined" });
    expect((await joining).view).toEqual({ value: 0 });
  });

  it("keeps waiting for a request that an earlier connection may have delivered, and sends nothing at a level the new server refuses", async () => {
    const client = await connected({ commandQos: 2, requestTimeoutMs: 5_000 });
    const joining = client.join<Counter>("counter", "r1");
    await deliver(snapshot);
    await reply(await untilSent("sys/join", 1), { status: "ok", code: "joined" });
    const room = await joining;

    const adding = room.request<number>("add", { amount: 5 });
    const outcome = adding.then(
      () => "resolved",
      (error: unknown) => error,
    );
    await untilSent("cmd/add", 1);

    // The connection drops, and the next server is capped at QoS 1. The command went out once, so its outcome is
    // not known: it is not reported as "not sent", and it is not published again at a level that would only get
    // the connection closed.
    gateway.handlers.get("close")?.();
    await vi.advanceTimersByTimeAsync(1_000);
    gateway.handlers.get("connect")?.({ properties: { userProperties: { "gw-player": "alice" }, maximumQoS: 1 } });
    await vi.advanceTimersByTimeAsync(6_000);

    expect(await outcome).toBeInstanceOf(OutcomeUnknownError);
    expect(sent("cmd/add").length).toBe(1);
    expect(() => room.send("add", { amount: 1 })).toThrow(NotSentError);
  });

  it("does not join a room again and again on a connection that takes no message at commandQos", async () => {
    const client = await connected({ commandQos: 2, reconnectDelayMs: 100, maxReconnectDelayMs: 1_000 });
    const joining = client.join<Counter>("counter", "r1");
    await deliver(snapshot);
    await reply(await untilSent("sys/join", 1), { status: "ok", code: "joined" });
    const room = await joining;
    const requests = vi.spyOn(client, "request");

    // The connection drops, and the next server is capped at QoS 1: the join after the reconnect is not sent.
    gateway.handlers.get("close")?.();
    await vi.advanceTimersByTimeAsync(1_000);
    gateway.handlers.get("connect")?.({ properties: { userProperties: { "gw-player": "alice" }, maximumQoS: 1 } });

    // Another try on this connection could not succeed either, and each one would make a new request only to fail
    // it. Half a minute is time for dozens of tries at these delays; there is the one, and no more.
    await vi.advanceTimersByTimeAsync(30_000);
    expect(requests.mock.calls.filter(([kind]) => kind === "join").length).toBe(1);
    expect(sent("sys/join").length).toBe(1);

    // The next connection's server takes the join, so the room is joined again there.
    gateway.handlers.get("close")?.();
    await vi.advanceTimersByTimeAsync(1_000);
    gateway.handlers.get("connect")?.({ properties: { userProperties: { "gw-player": "alice" } } });
    const rejoin = await untilSent("sys/join", 2);
    await deliver(snapshot);
    await reply(rejoin, { status: "ok", code: "joined" });
    room.send("add", { amount: 1 });
    expect(sent("cmd/add").length).toBe(1);
  });

  it("is checked when the client is created", async () => {
    const options = (overrides: object): ConnectOptions => ({ url: "ws://gateway.test/mqtt", clientId: "c1", ...overrides }) as ConnectOptions;
    await expect(connect(options({ commandQos: 0 }))).rejects.toThrow(new RangeError("commandQos must be 1 or 2."));
    await expect(connect(options({ commandQos: 3 }))).rejects.toThrow(RangeError);
    await expect(connect(options({ inboxQos: 3 }))).rejects.toThrow(new RangeError("inboxQos must be 0, 1 or 2."));
    await expect(connect(options({ inboxQos: -1 }))).rejects.toThrow(RangeError);
    await expect(connect(options({ requestTimeoutMs: 300_001 }))).rejects.toThrow(new RangeError("requestTimeoutMs must be at most 300000."));
    expect(gateway.subscribed).toEqual([]);
  });
});

// Mirrors tests/GrainWire.Tests/Client/ClientFormatTests.cs.
describe("the protocol version", () => {
  async function accept(version: string | string[] | undefined): Promise<void> {
    const named = version === undefined ? {} : { "gw-protocol": version };
    gateway.handlers.get("connect")?.({ properties: { userProperties: { "gw-player": "alice", ...named } } });
    await vi.advanceTimersByTimeAsync(0);
  }

  it.each([[undefined], ["1"], [["1"]], [["1", "1"]]])("C25: goes on with a server that names %j", async (version) => {
    const connecting = connect({ url: "ws://gateway.test/mqtt", clientId: "c1" });
    await vi.advanceTimersByTimeAsync(0);
    await accept(version);
    client = await connecting;
    expect(client.state).toBe("connected");
    expect(gateway.subscribed).toHaveLength(1);
  });

  it.each([["2"], [["1", "2"]], [["2", "1"]]])("C26: fails a first connection to a server that names %j, and names both versions", async (version) => {
    const connecting = connect({ url: "ws://gateway.test/mqtt", clientId: "c1" });
    const failed = expect(connecting).rejects.toMatchObject({
      name: "ConnectError",
      message: "The server speaks version 2 of the GrainWire protocol, and this client speaks version 1.",
      reasonCode: undefined,
    });
    await vi.advanceTimersByTimeAsync(0);
    await accept(version);
    await failed;
    expect(gateway.subscribed).toEqual([]);
    expect(ended).toHaveBeenCalledWith(true);
  });

  it("C27: keeps trying after a reconnect until a server speaks its own version", async () => {
    const { client } = await joined();
    gateway.handlers.get("close")?.();

    // Servers are being updated: the next few connections reach one that speaks version 2 only.
    for (let attempt = 1; attempt <= 3; attempt++) {
      for (let waited = 0; gateway.reconnects.length < attempt && waited < 60_000; waited += 100) await vi.advanceTimersByTimeAsync(100);
      expect(gateway.reconnects).toHaveLength(attempt);
      await accept("2");
      expect(ended).toHaveBeenCalledTimes(attempt);
      gateway.handlers.get("close")?.(); // as mqtt.js says once it has ended the connection
      expect(client.state).toBe("reconnecting");
    }

    expect(gateway.subscribed).toHaveLength(1);
    expect(sent("sys/join")).toHaveLength(1);

    await vi.advanceTimersByTimeAsync(20_000);
    await accept("1");
    expect(client.state).toBe("connected");
    await untilSent("sys/join", 2);
  });
});

describe("the wire format", () => {
  /** The connection's CONNACK. `format` is the value of its gw-format property; undefined for a server that sends none. */
  async function accept(format: string | string[] | undefined): Promise<void> {
    const granted = format === undefined ? {} : { "gw-format": format };
    gateway.handlers.get("connect")?.({ properties: { userProperties: { "gw-player": "alice", ...granted } } });
    await vi.advanceTimersByTimeAsync(0);
  }

  async function open(granted: string | string[] | undefined, options: Partial<ConnectOptions> = {}): Promise<GrainWireClient> {
    const connecting = connect({ url: "ws://gateway.test/mqtt", clientId: "c1", ...options });
    await vi.advanceTimersByTimeAsync(0);
    await accept(granted);
    client = await connecting;
    return client;
  }

  async function reconnect(granted: string | undefined): Promise<void> {
    gateway.handlers.get("close")?.();
    await vi.advanceTimersByTimeAsync(1_000);
    await accept(granted);
  }

  /** Delivers bytes to the inbox as they are. */
  async function deliverBytes(bytes: Uint8Array): Promise<void> {
    gateway.handlers.get("message")?.("inbox", bytes);
    await vi.advanceTimersByTimeAsync(0);
  }

  function bytesOf(envelope: unknown, format: WireFormat): Uint8Array {
    return format === "msgpack" ? encodeMessagePack(envelope) : new TextEncoder().encode(JSON.stringify(envelope));
  }

  async function joinedIn(format: WireFormat): Promise<{ client: GrainWireClient; room: Room<Counter> }> {
    const client = await open(format, { format });
    const joining = client.join<Counter>("counter", "r1");
    await deliverBytes(bytesOf(snapshot, format));
    const join = await untilSent("sys/join", 1);
    await deliverBytes(bytesOf({ t: "$reply", room: key, cmd: join.cmd, status: "ok", code: "joined" }, format));
    return { client, room: await joining };
  }

  it.each([
    ["ws://gateway.test/mqtt", "ws://gateway.test/mqtt?gw-format=msgpack"],
    ["ws://gateway.test/mqtt?", "ws://gateway.test/mqtt?gw-format=msgpack"],
    ["ws://gateway.test/mqtt?tenant=a%20b&x=1", "ws://gateway.test/mqtt?tenant=a%20b&x=1&gw-format=msgpack"],
    ["ws://gateway.test/mqtt?my-gw-format=1#top", "ws://gateway.test/mqtt?my-gw-format=1&gw-format=msgpack#top"],
    ["/mqtt", "/mqtt?gw-format=msgpack"],
    // An address that names a format is the app's own business: a server grants nothing to a client that names two.
    ["ws://gateway.test/mqtt?gw-format=json", "ws://gateway.test/mqtt?gw-format=json"],
    ["ws://gateway.test/mqtt?x=1&GW-Format=msgpack", "ws://gateway.test/mqtt?x=1&GW-Format=msgpack"],
    ["ws://gateway.test/mqtt?gw%2Dformat", "ws://gateway.test/mqtt?gw%2Dformat"],
  ])("is asked for in the address: %s", async (url, expected) => {
    await open(undefined, { url, format: "msgpack" });
    expect(gateway.urls).toEqual([expected]);
  });

  it("is not asked for unless the app chooses MessagePack", async () => {
    await open(undefined, { url: "ws://gateway.test/mqtt?x=1" });
    await client?.close();
    await open(undefined, { url: "ws://gateway.test/mqtt?x=1", format: "json" });
    expect(gateway.urls).toEqual(["ws://gateway.test/mqtt?x=1", "ws://gateway.test/mqtt?x=1"]);
  });

  it.each([
    [undefined, "json"],
    ["msgpack", "msgpack"],
    [["msgpack"], "msgpack"],
    [["other", "msgpack"], "msgpack"],
    ["MSGPACK", "json"],
    ["cbor", "json"],
    [["cbor", "json"], "json"],
  ] as const)("is what CONNACK says: %j gives %s", async (granted, expected) => {
    const client = await open(granted as string | string[] | undefined, { format: "msgpack" });
    expect(client.format).toBe(expected);
    void client.join("counter", "r1").catch(() => undefined);
    expect((await untilSent("sys/join", 1)).format).toBe(expected);
  });

  it("is what the server granted, also when the app did not ask for it", async () => {
    const client = await open("msgpack");
    expect(client.format).toBe("msgpack");
  });

  it("is json while the client is not connected, and may be another one after a reconnect", async () => {
    const client = await open("msgpack", { format: "msgpack" });
    gateway.handlers.get("close")?.();
    expect(client.format).toBe("json");
    await vi.advanceTimersByTimeAsync(1_000);
    await accept(undefined);
    expect(client.format).toBe("json");
    await reconnect("msgpack");
    expect(client.format).toBe("msgpack");
    await client.close();
    expect(client.format).toBe("json");
  });

  it.each(["json", "msgpack"] as const)("carries requests, commands without a reply, events and replies (%s)", async (format) => {
    const { room } = await joinedIn(format);
    const seen = watch(room);
    await deliverBytes(bytesOf(changed(1, 1), format));
    const adding = room.request<number>("add", { amount: 5, note: "Zürich 🎲", left: undefined, at: new Date(0) });
    const add = await untilSent("cmd/add", 1);
    expect(add.body).toEqual({ ri: "i1", d: { amount: 5, note: "Zürich 🎲", at: "1970-01-01T00:00:00.000Z" }, cmd: add.cmd });
    await deliverBytes(bytesOf({ t: "$reply", room: key, cmd: add.cmd, status: "ok", d: 5 }, format));
    expect(await adding).toBe(5);

    room.send("add", { amount: 1 });
    expect(sent("cmd/add")[1]!.body).toMatchObject({ noreply: true, d: { amount: 1 } });
    expect(new Set(gateway.published.map((p) => p.format))).toEqual(new Set([format]));
    expect(seen).toEqual(["S0", "E1#1"]);
  });

  it.each([
    ["json", "msgpack"],
    ["msgpack", "json"],
  ] as const)("changes from %s to %s under a request that waits, which goes out again as the same command", async (before, after) => {
    const { client, room } = await joinedIn(before);
    const data = { amount: 5, big: 2 ** 53, fraction: 0.1, text: "Zürich 🎲", list: [null, true, -7] };
    const adding = room.request<number>("add", data);
    const first = await untilSent("cmd/add", 1);
    expect(first.format).toBe(before);

    await reconnect(after === "msgpack" ? after : undefined);
    expect(client.format).toBe(after);
    const rejoin = await untilSent("sys/join", 2);
    expect(rejoin.format).toBe(after);
    await deliverBytes(bytesOf(snapshot, after));
    await deliverBytes(bytesOf({ t: "$reply", room: key, cmd: rejoin.cmd, status: "ok", code: "joined" }, after));

    const second = await untilSent("cmd/add", 2);
    expect(second.format).toBe(after);
    expect(second.cmd).toBe(first.cmd);
    expect(second.body).toEqual(first.body);

    // Back in the first format, it is still the same.
    await reconnect(before === "msgpack" ? before : undefined);
    const again = await untilSent("sys/join", 3);
    await deliverBytes(bytesOf({ t: "$reply", room: key, cmd: again.cmd, status: "ok", code: "joined" }, before));
    const third = await untilSent("cmd/add", 3);
    expect(third.format).toBe(before);
    expect(third.body).toEqual(first.body);
    await deliverBytes(bytesOf({ t: "$reply", room: key, cmd: third.cmd, status: "ok", d: 5 }, before));
    expect(await adding).toBe(5);
  });

  it("is the old connection's for a message of it that comes after it has ended", async () => {
    const { room } = await joinedIn("msgpack");
    const seen = watch(room);
    gateway.handlers.get("close")?.();
    await deliverBytes(bytesOf(changed(1, 1), "msgpack"));
    expect(seen).toEqual(["S0", "E1#1"]);

    // The next connection is in JSON, and nothing is read as MessagePack any more.
    await vi.advanceTimersByTimeAsync(1_000);
    await accept(undefined);
    await deliverBytes(bytesOf(changed(2, 2), "msgpack"));
    await deliverBytes(bytesOf(changed(2, 20), "json"));
    expect(seen).toEqual(["S0", "E1#1", "E20#2"]);
  });

  it.each(["json", "msgpack"] as const)("drops a message that cannot be read, and goes on with the next (%s)", async (format) => {
    const { room } = await joinedIn(format);
    const seen = watch(room);
    const event = bytesOf(changed(1, 1), format);
    const other = format === "json" ? "msgpack" : "json";
    const unreadable: Uint8Array[] = [
      new Uint8Array(0),
      event.subarray(0, event.length - 1),
      Uint8Array.of(...event, 0x7f),
      bytesOf(changed(1, 1), other),
      // Values that are no message: null, a number, a list.
      bytesOf(null, format),
      bytesOf(7, format),
      bytesOf([changed(1, 1)], format),
    ];
    if (format === "msgpack") {
      // Well-formed, and nothing JSON has a form for: binary data, a timestamp.
      unreadable.push(encodeMessagePack({ ...changed(1, 1), d: { value: Uint8Array.of(1) } }), encodeMessagePack({ ...changed(1, 1), d: { value: new Date(0) } }));
    }

    for (const bytes of unreadable) await deliverBytes(bytes);
    expect(seen).toEqual(["S0"]);
    await deliverBytes(event);
    expect(seen).toEqual(["S0", "E1#1"]);
  });

  it.each(["json", "msgpack"] as const)("refuses data that JSON has no form for with a TypeError, and sends nothing (%s)", async (format) => {
    const { client, room } = await joinedIn(format);
    const cycle: Record<string, unknown> = {};
    cycle.self = cycle;
    for (const data of [1n, { amount: 1n }, cycle]) {
      await expect(room.request("add", data)).rejects.toBeInstanceOf(TypeError);
      expect(() => room.send("add", data)).toThrow(TypeError);
      await expect(client.join("counter", "r2", { data })).rejects.toBeInstanceOf(TypeError);
    }

    // Nothing waits for a reply either, so nothing is sent later.
    await vi.advanceTimersByTimeAsync(4_000);
    expect(gateway.published.map((p) => p.topic)).toEqual([`rooms/${key}/sys/join`]);
  });

  it("is checked when the client is created", async () => {
    const options = { url: "ws://gateway.test/mqtt", clientId: "c1", format: "MessagePack" } as unknown as ConnectOptions;
    await expect(connect(options)).rejects.toThrow(new RangeError('format must be "json" or "msgpack".'));
    expect(gateway.urls).toEqual([]);
  });
});

// Mirrors the kept-event tests of tests/GrainWire.Tests/Client/ClientProtocolTests.cs.
describe("a room that keeps events", () => {
  /** A snapshot of a room that keeps events, with the catch-up when `after` is given. */
  function keptSnapshot(at: number, value: number, h: number, catchUp: { after?: number; missed?: [h: number, value: number][]; gap?: boolean; se?: string } = {}): SnapshotEnvelope {
    const envelope: SnapshotEnvelope = { ...snapshotAt(at, value, catchUp.se), h };
    if (catchUp.after !== undefined) envelope.after = catchUp.after;
    if (catchUp.missed) envelope.missed = catchUp.missed.map(([position, v]) => ({ t: "changed", h: position, d: { value: v } }));
    if (catchUp.gap) envelope.gap = true;
    return envelope;
  }

  function keptEvent(seq: number, value: number, h: number, se = "e1"): EventEnvelope {
    return { ...changed(seq, value, se), h };
  }

  /** Like watch, with the history side of things: "E4#0h5r" is a replayed event at history position 5, "S5!" a snapshot that tells of a gap. */
  function watchHistory(room: Room<Counter>): string[] {
    const seen: string[] = [];
    room.onSnapshot((view, info) => seen.push(`S${view.value}${info.historyGap ? "!" : ""}`));
    room.on<Counter>("changed", (data, meta) => seen.push(`E${data.value}#${meta.seq}h${meta.h}${meta.replayed ? "r" : ""}`));
    return seen;
  }

  async function reconnected(): Promise<void> {
    gateway.handlers.get("close")?.();
    await vi.advanceTimersByTimeAsync(1_000);
    gateway.handlers.get("connect")?.({ properties: { userProperties: { "gw-player": "alice" } } });
    await vi.advanceTimersByTimeAsync(0);
  }

  it("names its place after a reconnect, and gets the missed kept events before the snapshot", async () => {
    const { room } = await joined(keptSnapshot(0, 0, 2));
    const seen = watchHistory(room);
    await deliver(keptEvent(1, 1, 3));
    expect(seen).toEqual(["S0", "E1#1h3"]);

    // The join after the reconnect says which room the client followed and how far it got in its history.
    await reconnected();
    const rejoin = await untilSent("sys/join", 2);
    expect(rejoin.body).toEqual({ cmd: rejoin.cmd, create: false, ri: "i1", h: 3 });

    // The room restarted meanwhile. Its snapshot carries what was kept after position 3, and a copy of 3 itself,
    // which the app already has.
    await deliver(keptSnapshot(0, 5, 6, { after: 3, missed: [[3, 1], [5, 4], [6, 5]], se: "e2" }));
    await reply(rejoin, { status: "ok", code: "joined" });
    await deliver(keptEvent(1, 6, 7, "e2"));

    // The missed events in order, marked as replayed and without a sequence number; then the state now; then live.
    expect(seen).toEqual(["S0", "E1#1h3", "E4#0h5r", "E5#0h6r", "S5", "E6#1h7"]);
  });

  it("joins again with what it always sent when it has seen no kept event", async () => {
    await joined();
    await reconnected();
    const rejoin = await untilSent("sys/join", 2);
    expect(rejoin.body).toEqual({ cmd: rejoin.cmd, create: false });
  });

  it("names its place in a sync, and tells the app of a gap in the catch-up with the snapshot", async () => {
    const { room } = await joined(keptSnapshot(0, 0, 2));
    const seen = watchHistory(room);

    const syncing = room.sync();
    const sync = await untilSent("sys/sync", 1);
    expect(sync.body).toEqual({ cmd: sync.cmd, ri: "i1", se: "e1", seq: 0, h: 2 });
    await deliver(keptSnapshot(300, 300, 400, { after: 2, missed: [[399, 298], [400, 299]], gap: true }));
    await reply(sync, { status: "ok", code: "resynced" });
    await syncing;
    expect(seen).toEqual(["S0", "E298#0h399r", "E299#0h400r", "S300!"]);

    // A handler added afterwards gets the snapshot the room has, and is told of its gap too.
    const late: string[] = [];
    room.onSnapshot((view, info) => late.push(`S${view.value}${info.historyGap ? "!" : ""}`));
    expect(late).toEqual(["S300!"]);
  });

  it("holds back a snapshot that could hide kept events until the room has been asked", async () => {
    const { room } = await joined(keptSnapshot(0, 0, 2));
    const seen = watchHistory(room);
    await deliver(keptEvent(1, 1, 3));

    // The room restarted, and its gateway attached this connection again: the snapshot has no catch-up, because the
    // room was never told where this client is. The client does not apply it; it asks, from where it stands.
    await deliver(keptSnapshot(0, 9, 5, { se: "e2" }));
    const sync = await untilSent("sys/sync", 1);
    expect(sync.body).toEqual({ cmd: sync.cmd, ri: "i1", se: "e1", seq: 1, h: 3 });
    expect(seen).toEqual(["S0", "E1#1h3"]);
    expect(room.view).toEqual({ value: 0 });

    await deliver(keptSnapshot(0, 9, 5, { after: 3, missed: [[4, 7], [5, 9]], se: "e2" }));
    await reply(sync, { status: "ok", code: "resynced" });
    expect(seen).toEqual(["S0", "E1#1h3", "E7#0h4r", "E9#0h5r", "S9"]);
  });

  /** Answers a history request with a page of "changed" events at the given positions. */
  function page(to: Published, positions: number[], next?: number): Promise<void> {
    const events = positions.map((h) => ({ t: "changed", h, d: { value: h * 10 } }));
    return deliver({ t: "$reply", room: key, cmd: to.cmd, status: "ok", code: "history", ri: "i1", events, ...(next === undefined ? {} : { next }) });
  }

  it("lets pages asked for at the same time follow one another, so none is returned twice", async () => {
    const { room } = await joined(keptSnapshot(0, 0, 10));

    // Three calls at once, none naming a position. Only the first is sent: the others wait for where it ends.
    const first = room.history<Counter>({ limit: 1 });
    const second = room.history<Counter>({ limit: 1 });
    const named = room.history<Counter>({ limit: 1, before: 4 });
    const third = room.history<Counter>({ limit: 1 });
    await vi.advanceTimersByTimeAsync(0);

    // A call that names its position does not wait in that line.
    const firstRequest = sent("sys/history").find((p) => p.body.before === 11)!;
    const namedRequest = sent("sys/history").find((p) => p.body.before === 4)!;
    await vi.advanceTimersByTimeAsync(500);
    expect(sent("sys/history").length).toBe(2);

    await page(firstRequest, [10], 10);
    expect((await first).events.map((kept) => kept.h)).toEqual([10]);
    const secondRequest = await untilSent("sys/history", 3);
    expect(secondRequest.body.before).toBe(10);
    await page(secondRequest, [9], 9);
    expect((await second).events.map((kept) => kept.h)).toEqual([9]);

    // The named page did not move where the others continue.
    await page(namedRequest, [3], 3);
    expect((await named).events.map((kept) => kept.h)).toEqual([3]);
    const thirdRequest = await untilSent("sys/history", 4);
    expect(thirdRequest.body.before).toBe(9);
    await page(thirdRequest, [8]);
    expect(await third).toEqual({ events: [{ name: "changed", h: 8, data: { value: 80 } }], more: false });
  });

  it("lets the next page go when one fails, from where the pages stood", async () => {
    const { room } = await joined(keptSnapshot(0, 0, 10));
    const first = room.history<Counter>({ limit: 1 });
    void first.catch(() => undefined);
    const second = room.history<Counter>({ limit: 1 });
    await vi.advanceTimersByTimeAsync(0);
    expect(sent("sys/history").length).toBe(1);

    await reply(sent("sys/history")[0]!, { status: "rejected", code: "bad-payload" });
    await expect(first).rejects.toBeInstanceOf(RejectedError);
    const secondRequest = await untilSent("sys/history", 2);
    expect(secondRequest.body.before).toBe(11);
    await page(secondRequest, [10], 10);
    expect((await second).events.map((kept) => kept.h)).toEqual([10]);
  });

  it("does not move the starting point back when a page arrives after a gap set it anew", async () => {
    const { room } = await joined(keptSnapshot(0, 0, 10));
    const early = room.history<Counter>({ limit: 2 });
    const earlyRequest = await untilSent("sys/history", 1);
    expect(earlyRequest.body.before).toBe(11);

    // While that page is on its way the room falls behind and catches up with a gap: pages now start before 499.
    const syncing = room.sync();
    const sync = await untilSent("sys/sync", 1);
    await deliver(keptSnapshot(300, 300, 500, { after: 10, missed: [[499, 1], [500, 2]], gap: true }));
    await reply(sync, { status: "ok", code: "resynced" });
    await syncing;

    // The early page is returned as it is, and the next page still starts before the catch-up.
    await page(earlyRequest, [9, 10], 9);
    expect((await early).events.map((kept) => kept.h)).toEqual([9, 10]);
    const late = room.history<Counter>({ limit: 2 });
    const lateRequest = await untilSent("sys/history", 2);
    expect(lateRequest.body.before).toBe(499);
    await page(lateRequest, [497, 498], 497);
    expect((await late).events.map((kept) => kept.h)).toEqual([497, 498]);
  });

  it("pages history backwards from what the app has been given", async () => {
    const { room } = await joined(keptSnapshot(0, 0, 10));
    await deliver(keptEvent(1, 11, 11));

    // Without a position the first page ends just before the join: the live event after it is not asked for again.
    let paging = room.history<Counter>({ limit: 2 });
    const first = await untilSent("sys/history", 1);
    expect(first.body).toEqual({ cmd: first.cmd, ri: "i1", before: 11, limit: 2 });
    await deliver({ t: "$reply", room: key, cmd: first.cmd, status: "ok", code: "history", ri: "i1", events: [{ t: "changed", h: 8, d: { value: 80 } }, { t: "changed", h: 10, d: { value: 100 } }], next: 8 });
    expect(await paging).toEqual({ events: [{ name: "changed", h: 8, data: { value: 80 } }, { name: "changed", h: 10, data: { value: 100 } }], more: true });

    // A position the app names does not move where the pages without one continue.
    paging = room.history<Counter>({ before: 5 });
    const named = await untilSent("sys/history", 2);
    expect(named.body).toEqual({ cmd: named.cmd, ri: "i1", before: 5 });
    await deliver({ t: "$reply", room: key, cmd: named.cmd, status: "ok", code: "history", events: [] });
    expect(await paging).toEqual({ events: [], more: false });

    // The next page without a position ends where the first one began. It is the last: the reply names no next.
    paging = room.history<Counter>();
    const second = await untilSent("sys/history", 3);
    expect(second.body).toEqual({ cmd: second.cmd, ri: "i1", before: 8 });
    await deliver({ t: "$reply", room: key, cmd: second.cmd, status: "ok", code: "history", events: [{ t: "changed", h: 3, d: { value: 30 } }] });
    expect(await paging).toEqual({ events: [{ name: "changed", h: 3, data: { value: 30 } }], more: false });

    // A refusal is the same error as for a command, and arguments are checked before anything is sent.
    paging = room.history<Counter>();
    void paging.catch(() => undefined);
    const refused = await untilSent("sys/history", 4);
    expect(refused.body.before).toBe(3);
    await reply(refused, { status: "rejected", code: "bad-payload" });
    await expect(paging).rejects.toBeInstanceOf(RejectedError);
    await expect(room.history({ limit: 0 })).rejects.toBeInstanceOf(RangeError);
    await expect(room.history({ limit: 101 })).rejects.toBeInstanceOf(RangeError);
    await expect(room.history({ before: 0 })).rejects.toBeInstanceOf(RangeError);
    expect(sent("sys/history").length).toBe(4);
  });
});

describe("a rejoin the room cannot read", () => {
  it("ends the room as removed and is not tried again, however long the client waits", async () => {
    const { room } = await joined();
    expect(sent("sys/join").length).toBe(1);

    // The connection is cut and comes back: the client joins again with the data it first joined with.
    gateway.handlers.get("close")?.();
    await vi.advanceTimersByTimeAsync(1_000);
    gateway.handlers.get("connect")?.({ properties: { userProperties: { "gw-player": "alice" } } });
    await vi.advanceTimersByTimeAsync(0);
    const rejoin = await untilSent("sys/join", 2);
    await deliver({ t: "$reply", room: key, cmd: rejoin.cmd, status: "rejected", code: "bad-payload", reason: "The payload could not be read." });

    expect(room.closed).toBe(true);
    expect(room.closedReason).toBe("removed");

    // Several reconnect delays later, exactly one join was sent on the new connection: the one that was rejected.
    await vi.advanceTimersByTimeAsync(60_000);
    expect(sent("sys/join").length).toBe(2);
  });
});

describe("the user channel", () => {
  const channel = "$user/me";
  const you = { player: "alice", status: "online" } as const;
  const offer = { properties: { userProperties: { "gw-player": "alice", "gw-user-channel": "1" } } };

  function channelSnapshot(ri = "i1", se = "e1", h = 0, catchUp: { after?: number; missed?: [h: number, game: string][]; gap?: boolean } = {}): SnapshotEnvelope {
    const envelope: SnapshotEnvelope = { t: "$snapshot", room: channel, ri, se, at: 0, h, d: null, members: [you], you };
    if (catchUp.after !== undefined) envelope.after = catchUp.after;
    if (catchUp.missed) envelope.missed = catchUp.missed.map(([position, game]) => ({ t: "invite", h: position, d: { game } }));
    if (catchUp.gap) envelope.gap = true;
    return envelope;
  }

  function invite(seq: number, game: string, extra: { h?: number; ri?: string; se?: string } = {}): EventEnvelope {
    const event: EventEnvelope = { t: "invite", room: channel, ri: extra.ri ?? "i1", se: extra.se ?? "e1", seq, d: { game } };
    if (extra.h !== undefined) event.h = extra.h;
    return event;
  }

  /** Records what the channel shows the app: "g1#2" is a notice with sequence number 2, "g1r" a replayed one, "S!" a snapshot that tells of a gap. */
  function watchChannel(user: UserChannel, seen: string[] = []): string[] {
    user.onSnapshot((info) => seen.push(`S${info.historyGap ? "!" : ""}`));
    user.on<{ game: string }>("invite", (data, meta) => seen.push(meta.replayed ? `${data.game}r` : `${data.game}#${meta.seq}`));
    return seen;
  }

  function channelJoins(): Published[] {
    return gateway.published.filter((p) => p.topic === "rooms/$user/me/sys/join");
  }

  async function untilChannelJoin(count: number): Promise<Published> {
    for (let elapsed = 0; channelJoins().length < count; elapsed += 100) {
      if (elapsed >= 10_000) throw new Error(`The client did not join its channel ${count} times within 10 s.`);
      await vi.advanceTimersByTimeAsync(100);
    }

    return channelJoins()[count - 1]!;
  }

  /** Waits for join number `count` of the channel and answers it with a snapshot and a reply. */
  async function answerJoin(count: number, first = channelSnapshot()): Promise<Published> {
    const join = await untilChannelJoin(count);
    await deliver(first);
    await deliver({ t: "$reply", room: channel, cmd: join.cmd, status: "ok", code: count === 1 ? "created" : "joined", ri: first.ri });
    return join;
  }

  /** A client whose gateway offers the channel, as CONNACK says when UserChannels is on, with its first join answered. */
  async function offered(options: Partial<ConnectOptions> = {}, first = channelSnapshot()): Promise<GrainWireClient> {
    const connecting = connect({ url: "ws://gateway.test/mqtt", clientId: "c1", ...options });
    await vi.advanceTimersByTimeAsync(0);
    gateway.handlers.get("connect")?.(offer);
    await answerJoin(1, first);
    client = await connecting;
    return client;
  }

  async function reconnected(offers: boolean): Promise<void> {
    gateway.handlers.get("close")?.();
    await vi.advanceTimersByTimeAsync(1_000);
    gateway.handlers.get("connect")?.(offers ? offer : { properties: { userProperties: { "gw-player": "alice" } } });
    await vi.advanceTimersByTimeAsync(0);
  }

  it("is not there when the gateway offers none", async () => {
    let given: UserChannel | undefined;
    const plain = await connected({ onUserChannel: (user) => (given = user) });
    expect(given).toBeDefined();
    expect(plain.user).toBeUndefined();
    await vi.advanceTimersByTimeAsync(500);
    expect(gateway.published.filter((p) => p.topic.startsWith("rooms/$user"))).toEqual([]);
  });

  it("C38: fails a page of its history at once when the gateway offers none", async () => {
    let given: UserChannel | undefined;
    await connected({ onUserChannel: (user) => (given = user) });
    for (const options of [{}, { before: 5 }]) await expect(given!.history(options)).rejects.toBeInstanceOf(NotConnectedError);
    expect(gateway.published).toEqual([]);
  });

  it("C38: fails a page at once too when a later gateway offers none, and gets one again from one that does", async () => {
    const c = await offered();
    const user = c.user!;
    await reconnected(false);
    await expect(user.history()).rejects.toBeInstanceOf(NotConnectedError);
    expect(sent("sys/history")).toEqual([]);
    await reconnected(true);
    await answerJoin(2);
    const page = user.history();
    await deliver({ t: "$reply", room: channel, cmd: (await untilSent("sys/history", 1)).cmd, status: "ok", code: "history", ri: "i1" });
    expect((await page).events).toEqual([]);
  });

  it("fails a page that waits for the first snapshot when the client is closed", async () => {
    const connecting = connect({ url: "ws://gateway.test/mqtt", clientId: "c1" });
    await vi.advanceTimersByTimeAsync(0);
    gateway.handlers.get("connect")?.(offer);
    const join = await untilChannelJoin(1);
    await deliver({ t: "$reply", room: channel, cmd: join.cmd, status: "ok", code: "joined", ri: "i1" });
    client = await connecting;
    const page = client.user!.history();
    void client.close();
    await expect(page).rejects.toBeInstanceOf(NotConnectedError);
  });

  it("is joined as part of connecting, from the start of what it keeps, and handlers added in onUserChannel get the catch-up", async () => {
    let seen: string[] = [];
    let given: UserChannel | undefined;
    let connectedYet = false;
    const connecting = connect({
      url: "ws://gateway.test/mqtt",
      clientId: "c1",
      onUserChannel: (user) => {
        given = user;
        seen = watchChannel(user);
      },
    }).then((c) => {
      connectedYet = true;
      return c;
    });
    await vi.advanceTimersByTimeAsync(0);
    gateway.handlers.get("connect")?.(offer);

    // A new client names the start of the channel's history: every notice it still keeps.
    const join = await untilChannelJoin(1);
    expect(join.body).toEqual({ cmd: join.cmd, create: false, h: 0 });
    await vi.advanceTimersByTimeAsync(1_000);
    expect(connectedYet).toBe(false);

    // Two invites were kept while the user had nothing open: they come with the snapshot, before anything live.
    await deliver(channelSnapshot("i1", "e1", 2, { after: 0, missed: [[1, "g1"], [2, "g2"]] }));
    await deliver({ t: "$reply", room: channel, cmd: join.cmd, status: "ok", code: "joined", ri: "i1" });
    client = await connecting;
    expect(client.user).toBe(given);
    await deliver(invite(1, "g3", { h: 3 }));
    expect(seen).toEqual(["g1r", "g2r", "S", "g3#1"]);
    expect(channelJoins()).toHaveLength(1);
  });

  it("does not hold up connecting when its join is refused, and tries again", async () => {
    const connecting = connect({ url: "ws://gateway.test/mqtt", clientId: "c1" });
    await vi.advanceTimersByTimeAsync(0);
    gateway.handlers.get("connect")?.(offer);
    const join = await untilChannelJoin(1);
    await deliver({ t: "$reply", room: channel, cmd: join.cmd, status: "error", code: "unavailable" });
    client = await connecting;
    expect(client.state).toBe("connected");
    await answerJoin(2);
  });

  it("fails connecting when its join gets no answer in time", async () => {
    const connecting = connect({ url: "ws://gateway.test/mqtt", clientId: "c1", connectTimeoutMs: 2_000 });
    void connecting.catch(() => undefined);
    await vi.advanceTimersByTimeAsync(0);
    gateway.handlers.get("connect")?.(offer);
    await untilChannelJoin(1);
    await vi.advanceTimersByTimeAsync(2_000);
    await expect(connecting).rejects.toBeInstanceOf(ConnectError);
  });

  it("is joined again with its place after a reconnect", async () => {
    const c = await offered();
    const seen = watchChannel(c.user!);
    await deliver(invite(1, "g1", { h: 1 }));
    expect(seen).toEqual(["S", "g1#1"]);

    await reconnected(true);
    const rejoin = await answerJoin(2, channelSnapshot("i1", "e1", 1));
    expect(rejoin.body).toEqual({ cmd: rejoin.cmd, create: false, ri: "i1", h: 1 });
  });

  it("names the start of its history after a reconnect when it has seen no kept notice", async () => {
    await offered();
    await reconnected(true);
    const rejoin = await answerJoin(2);
    expect(rejoin.body).toEqual({ cmd: rejoin.cmd, create: false, ri: "i1", h: 0 });
  });

  it("is joined again from the start of what it keeps when it is taken away, and keeps its handlers", async () => {
    const c = await offered();
    const seen = watchChannel(c.user!);
    await deliver(invite(1, "g1", { h: 1 }));

    // The channel is lost (with its silo, say): the client does not give it up. Its place was in the channel that is
    // gone, so it asks the new one for everything it keeps.
    await deliver({ t: "$closed", room: channel, ri: "i1", d: { reason: "removed", message: "gone" } });
    const rejoin = await answerJoin(2, channelSnapshot("i2", "e2", 1, { after: 0, missed: [[1, "g2"]] }));
    expect(rejoin.body).toEqual({ cmd: rejoin.cmd, create: false, h: 0 });
    await deliver(invite(1, "g3", { ri: "i2", se: "e2", h: 2 }));
    expect(seen).toEqual(["S", "g1#1", "g2r", "S", "g3#1"]);
  });

  it("pages its history from where its first snapshot starts, however early the app asks", async () => {
    // The join's reply comes first; the snapshot is late.
    const connecting = connect({ url: "ws://gateway.test/mqtt", clientId: "c1" });
    await vi.advanceTimersByTimeAsync(0);
    gateway.handlers.get("connect")?.(offer);
    const join = await untilChannelJoin(1);
    await deliver({ t: "$reply", room: channel, cmd: join.cmd, status: "ok", code: "joined", ri: "i1" });
    client = await connecting;

    const first = client.user!.history<{ game: string }>({ limit: 1 });
    const second = client.user!.history<{ game: string }>({ limit: 1 });
    await vi.advanceTimersByTimeAsync(200);
    expect(sent("sys/history")).toEqual([]);

    // Three invites are kept; the catch-up carries the newest alone.
    await deliver(channelSnapshot("i1", "e1", 3, { after: 0, missed: [[3, "g3"]], gap: true }));
    const page1 = await untilSent("sys/history", 1);
    expect(page1.body).toEqual({ cmd: page1.cmd, ri: "i1", before: 3, limit: 1 });
    await deliver({ t: "$reply", room: channel, cmd: page1.cmd, status: "ok", code: "history", ri: "i1", events: [{ t: "invite", h: 2, d: { game: "g2" } }], next: 2 });
    expect((await first).events.map((e) => e.h)).toEqual([2]);

    const page2 = await untilSent("sys/history", 2);
    expect(page2.body).toEqual({ cmd: page2.cmd, ri: "i1", before: 2, limit: 1 });
    await deliver({ t: "$reply", room: channel, cmd: page2.cmd, status: "ok", code: "history", ri: "i1", events: [{ t: "invite", h: 1, d: { game: "g1" } }] });
    expect((await second).events.map((e) => e.h)).toEqual([1]);
  });

  it("C40: a join that was under way is not sent to a gateway that offers no channel", async () => {
    const c = await offered();
    const seen = watchChannel(c.user!);
    await deliver(invite(1, "g1", { h: 1 }));
    // The connection ends while the channel is being joined again.
    await reconnected(true);
    await untilChannelJoin(2);
    await reconnected(false);
    await vi.advanceTimersByTimeAsync(20_000);
    expect(c.user).toBeUndefined();
    expect(channelJoins()).toHaveLength(2);

    // The next gateway offers it: the channel catches up from its place.
    await reconnected(true);
    const rejoin = await answerJoin(3, channelSnapshot("i1", "e2", 2, { after: 1, missed: [[2, "g2"]] }));
    expect(rejoin.body).toEqual({ cmd: rejoin.cmd, create: false, ri: "i1", h: 1 });
    expect(seen).toEqual(["S", "g1#1", "g2r", "S"]);
  });

  it("follows the offer of the current connection, and keeps its handlers while it is not there", async () => {
    const c = await offered();
    const user = c.user!;
    const seen = watchChannel(user);
    await deliver(invite(1, "g1", { h: 1 }));

    // The next gateway does not offer the channel: there is none, and nothing tries to join it.
    await reconnected(false);
    expect(c.user).toBeUndefined();
    await vi.advanceTimersByTimeAsync(5_000);
    expect(channelJoins()).toHaveLength(1);

    // The one after it does: the same channel is back, joined with its place, and its handlers get what follows.
    await reconnected(true);
    expect(c.user).toBe(user);
    const rejoin = await answerJoin(2, channelSnapshot("i1", "e2", 2, { after: 1, missed: [[2, "g2"]] }));
    expect(rejoin.body).toEqual({ cmd: rejoin.cmd, create: false, ri: "i1", h: 1 });
    expect(seen).toEqual(["S", "g1#1", "g2r", "S"]);
  });

  it("cannot be joined as a room, whichever the app asks for first", async () => {
    const c = await offered();
    await expect(c.join("$user", "me")).rejects.toBeInstanceOf(RangeError);
    const user = c.user!;
    await expect(c.join("$user", "me")).rejects.toBeInstanceOf(RangeError);
    expect(c.user).toBe(user);

    // The same rule as the .NET client for any room.
    await expect(c.join("", "r1")).rejects.toBeInstanceOf(RangeError);
    await expect(c.join("counter", "a/b")).rejects.toBeInstanceOf(RangeError);
    await expect(c.join("counter", "x".repeat(129))).rejects.toBeInstanceOf(RangeError);
    expect(gateway.published.filter((p) => p.topic.endsWith("/sys/join"))).toEqual(channelJoins());

    // The channel was not touched: it is still joined, and its notices still arrive.
    const seen = watchChannel(user);
    await deliver(invite(1, "g1"));
    expect(seen).toEqual(["S", "g1#1"]);
  });
});

describe("a room joined through its definition", () => {
  interface CounterContract {
    view: Counter;
    commands: { add: { data: { amount: number }; result: number }; touch: { data: void; result: void } };
    events: { changed: Counter };
  }

  const counter: RoomDefinition<CounterContract> = { type: "counter" };

  it("is the room a join by name returns, and sends and reads what that room does", async () => {
    const c = await connected();
    const joining = c.join(counter, "r1");
    await deliver(snapshot);
    await reply(await untilSent("sys/join", 1), { status: "ok", code: "joined" });
    const room = await joining;
    expect(sent("sys/join")[0]!.topic).toBe("rooms/counter/r1/sys/join");
    expect(await c.join<Counter>("counter", "r1")).toBe(room);
    expect(await c.join(counter, "r1")).toBe(room);
    expect(room.view).toEqual({ value: 0 });

    // A command goes out under the contract's name with its payload, and its result comes back as it is.
    const adding = room.request("add", { amount: 2 });
    const add = await untilSent("cmd/add", 1);
    expect(add.topic).toBe("rooms/counter/r1/cmd/add");
    expect(add.body.d).toEqual({ amount: 2 });
    await reply(add, { status: "ok", d: 2 });
    expect(await adding).toBe(2);

    // A command without a payload, sent without waiting.
    room.send("touch");
    expect(sent("cmd/touch")[0]!.body.d).toBeUndefined();

    // An event arrives at the handler of its name.
    const values: number[] = [];
    room.on("changed", (data) => values.push(data.value));
    await deliver(changed(1, 2));
    expect(values).toEqual([2]);
  });

  it("is refused before anything is sent when the definition names no room type", async () => {
    const c = await connected();
    await expect(c.join({ type: "a/b" } as RoomDefinition<CounterContract>, "r1")).rejects.toBeInstanceOf(RangeError);
    await expect(c.join({} as RoomDefinition<CounterContract>, "r1")).rejects.toBeInstanceOf(RangeError);
    await expect(c.join(undefined as unknown as RoomDefinition<CounterContract>, "r1")).rejects.toBeInstanceOf(RangeError);
    expect(sent("sys/join")).toEqual([]);
  });
});
