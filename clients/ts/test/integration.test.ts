import { spawn, spawnSync } from "node:child_process";
import type { ChildProcess } from "node:child_process";
import { randomBytes } from "node:crypto";
import { existsSync } from "node:fs";
import { createServer } from "node:net";
import { fileURLToPath } from "node:url";
import { afterAll, afterEach, beforeAll, describe, expect, it } from "vitest";
import { connect, ConnectError, NotConnectedError, OutcomeUnknownError, RejectedError, RoomClosedError, RoomError } from "../src/index.js";
import type { MqttClient, Packet } from "mqtt";
import type { ConnectOptions, GrainWireClient, PresenceData, Room, WireFormat } from "../src/index.js";
import { Medal, ScoreboardRoom } from "./generated/contracts.js";
import type { Cheered, ScoreChange } from "./generated/contracts.js";

// These tests run the real client against a real GrainWire server (tests/GrainWire.TestHost), which also offers
// HTTP endpoints to lose messages and cut connections on purpose.

interface CounterView {
  value: number;
  viewer: string;
  log: string[];
}

const repoRoot = fileURLToPath(new URL("../../../", import.meta.url));
const hostProject = `${repoRoot}tests/GrainWire.TestHost`;
/** The runtime the server runs on: the test host is built for net10.0 and net11.0. */
const framework = process.env.GRAINWIRE_TEST_FRAMEWORK ?? "net11.0";
const hostDll = `${hostProject}/bin/Debug/${framework}/GrainWire.TestHost.dll`;

let server: ChildProcess;
let port: number;
const opened: GrainWireClient[] = [];

function freePort(): Promise<number> {
  return new Promise((resolve, reject) => {
    const probe = createServer();
    probe.once("error", reject);
    probe.listen(0, "127.0.0.1", () => {
      const address = probe.address();
      probe.close(() => resolve(typeof address === "object" && address ? address.port : 0));
    });
  });
}

async function control(path: string): Promise<void> {
  const response = await fetch(`http://127.0.0.1:${port}/control/${path}`, { method: "POST" });
  if (!response.ok) throw new Error(`control/${path} failed: ${response.status}`);
}

function newId(): string {
  return randomBytes(16).toString("hex");
}

/** A client that asks for the format, and gets it: the test host offers MessagePack. */
async function openIn(format: WireFormat, player: string, overrides: Partial<ConnectOptions> = {}): Promise<GrainWireClient> {
  const client = await connect({
    url: `ws://127.0.0.1:${port}/mqtt`,
    username: player,
    clientId: newId(),
    reconnectDelayMs: 100,
    maxReconnectDelayMs: 500,
    format,
    ...overrides,
  });
  opened.push(client);
  expect(client.format).toBe(format);
  return client;
}

async function until(condition: () => boolean, what: string, timeoutMs = 10_000): Promise<void> {
  const deadline = Date.now() + timeoutMs;
  while (!condition()) {
    if (Date.now() > deadline) throw new Error(`Timed out waiting for: ${what}`);
    await new Promise((r) => setTimeout(r, 20));
  }
}

/** Records what a room shows the app, to check ordering. */
function watch(room: Room<CounterView>): { values: number[]; seqs: number[]; snapshots: number[]; presence: PresenceData[] } {
  const seen = { values: [] as number[], seqs: [] as number[], snapshots: [] as number[], presence: [] as PresenceData[] };
  room.onSnapshot((view) => {
    seen.snapshots.push(view.value);
    seen.values.push(view.value);
  });
  room.on<{ value: number }>("changed", (data, meta) => {
    seen.values.push(data.value);
    seen.seqs.push(meta.seq);
  });
  room.onPresence((p) => seen.presence.push(p));
  return seen;
}

beforeAll(async () => {
  if (!existsSync(hostDll)) {
    const build = spawnSync("dotnet", ["build", hostProject, "-f", framework, "-v", "q"], { stdio: "inherit" });
    if (build.status !== 0) throw new Error("Could not build tests/GrainWire.TestHost");
  }

  port = await freePort();
  server = spawn("dotnet", [hostDll, "--port", String(port)], { stdio: ["ignore", "ignore", "inherit"] });
  const deadline = Date.now() + 90_000;
  for (;;) {
    try {
      if ((await fetch(`http://127.0.0.1:${port}/health`)).ok) break;
    } catch {
      // not up yet
    }

    if (Date.now() > deadline) throw new Error("The test server did not start.");
    await new Promise((r) => setTimeout(r, 250));
  }
}, 120_000);

afterEach(async () => {
  await Promise.all(opened.splice(0).map((client) => client.close().catch(() => undefined)));
});

afterAll(() => {
  server?.kill();
});

// Four of these tests run twice: with the client's defaults (commands at QoS 1, the inbox at QoS 0), and with both
// at QoS 2, which the gateway honours in both directions.
const qosRuns: { name: string; qos: Partial<ConnectOptions> }[] = [
  { name: "the default QoS", qos: {} },
  { name: "QoS 2 both ways", qos: { commandQos: 2, inboxQos: 2 } },
];

// Every test here runs in both formats. In MessagePack, that shows as well that the parameter which asks for it goes
// through MQTT.js to the server, and that MQTT.js publishes bytes: openIn checks what the server granted.
describe.each(["json", "msgpack"] as const)("GrainWire client against a real server (%s)", (format) => {
  const open = (player: string, overrides: Partial<ConnectOptions> = {}): Promise<GrainWireClient> => openIn(format, player, overrides);

  it.each(qosRuns)("C01: joins, sends commands and receives events in order ($name)", async ({ qos }) => {
    const id = newId();
    const alice = await open("alice", qos);
    const bob = await open("bob", qos);
    expect(alice.playerId).toBe("alice");

    const aliceRoom = await alice.join<CounterView>("counter", id, { create: true, options: { start: 10 } });
    expect(aliceRoom.view).toMatchObject({ value: 10, viewer: "alice" });
    expect(aliceRoom.you).toMatchObject({ player: "alice", role: "owner", status: "online" });

    const bobRoom = await bob.join<CounterView>("counter", id, { data: { role: "spectator" } });
    expect(bobRoom.you?.role).toBe("spectator");
    expect(bobRoom.members.map((m) => m.player).sort()).toEqual(["alice", "bob"]);
    await until(() => aliceRoom.members.length === 2, "alice sees bob join");

    const seen = watch(bobRoom);
    for (let i = 1; i <= 20; i++) expect(await aliceRoom.request<number>("add", { amount: 1 })).toBe(10 + i);
    await until(() => seen.seqs.length === 20, "bob receives 20 events");
    expect(seen.seqs).toEqual(Array.from({ length: 20 }, (_, i) => i + 1));
    expect(seen.values.slice(1)).toEqual(Array.from({ length: 20 }, (_, i) => 11 + i));

    // Joining again returns the same room object.
    expect(await bob.join("counter", id)).toBe(bobRoom);
  });

  it("sends a whole number beyond 2^53 that a handler reads as a long", async () => {
    const alice = await open("alice");
    const room = await alice.join<CounterView>("counter", newId(), { create: true });
    // Nanoseconds since 1970. JSON.stringify writes digits, and the handler takes nothing else.
    for (const at of [1_700_000_000_000_000_000, -1_700_000_000_000_000_000, 2 ** 53, 0]) {
      expect(await room.request<number>("stamp", { at })).toBe(at);
    }
  });

  it("C02: resolves join() only once the room has its first snapshot, even when that snapshot is lost", async () => {
    const id = newId();
    const alice = await open("alice");
    await control(`drop?clientId=${alice.clientId}&type=$snapshot&count=1`);

    // Two callers at once share the join and get the same, ready room.
    const [room, same] = await Promise.all([
      alice.join<CounterView>("counter", id, { create: true, options: { start: 4 } }),
      alice.join<CounterView>("counter", id, { create: true, options: { start: 4 } }),
    ]);
    expect(same).toBe(room);
    expect(room.view).toMatchObject({ value: 4, viewer: "alice" });
    expect(room.you).toMatchObject({ player: "alice", role: "owner" });
    expect(await room.request<number>("add", { amount: 1 })).toBe(5);
  });

  it("C03: reports refusals and failures as different errors", async () => {
    const alice = await open("alice");
    await expect(alice.join("counter", newId())).rejects.toMatchObject({ name: "RoomError", code: "room-not-found" });
    await expect(alice.join("no-such-type", newId(), { create: true })).rejects.toBeInstanceOf(RoomError);
    await expect(alice.join("counter", newId(), { create: true, options: { deny: true } })).rejects.toMatchObject({ name: "RejectedError", code: "create-denied" });

    const room = await alice.join<CounterView>("counter", newId(), { create: true });
    const rejected = await room.request("add-then-reject", { amount: 5 }).catch((e: unknown) => e);
    expect(rejected).toBeInstanceOf(RejectedError);
    expect(rejected).toMatchObject({ code: "custom-code", reason: "nope" });
    await expect(room.request("add-then-throw", { amount: 5 })).rejects.toMatchObject({ name: "RoomError", code: "handler-error" });
    await expect(room.request("no-such-command")).rejects.toMatchObject({ code: "unknown-command" });
    expect(await room.request<number>("add", { amount: 1 })).toBe(1); // none of the above changed anything

    await expect(connect({ url: `ws://127.0.0.1:${port}/mqtt`, username: "x", clientId: "short" })).rejects.toBeInstanceOf(ConnectError);
  });

  it("C04: follows presence: reconnecting, back online, and leaving", async () => {
    const id = newId();
    const alice = await open("alice");
    const bob = await open("bob");
    const aliceRoom = await alice.join<CounterView>("short-grace", id, { create: true });
    const seen = watch(aliceRoom);
    await bob.join("short-grace", id);
    await until(() => seen.presence.some((p) => p.player === "bob" && p.status === "online"), "bob online");

    await bob.close();
    await until(() => seen.presence.some((p) => p.player === "bob" && p.status === "reconnecting"), "bob reconnecting");
    expect(aliceRoom.members.find((m) => m.player === "bob")?.status).toBe("reconnecting");
    await until(() => seen.presence.some((p) => p.player === "bob" && p.status === "left"), "bob left");
    expect(aliceRoom.members.map((m) => m.player)).toEqual(["alice"]);
  });

  it.each(qosRuns)("C05: reconnects by itself, gets the state back, and continues without duplicates ($name)", async ({ qos }) => {
    const id = newId();
    const alice = await open("alice", qos);
    const bob = await open("bob", qos);
    const aliceRoom = await alice.join<CounterView>("counter", id, { create: true });
    const bobRoom = await bob.join<CounterView>("counter", id);
    const bobSees = watch(bobRoom);
    const aliceSees = watch(aliceRoom);
    const states: string[] = [];
    bob.onStateChange((s) => states.push(s));

    await aliceRoom.request("add", { amount: 1 });
    await control(`disconnect?clientId=${bob.clientId}`);
    await until(() => states.includes("reconnecting"), "bob notices the drop");
    await aliceRoom.request("add", { amount: 1 }); // bob misses this one, or gets it right after he is back
    await until(() => states.at(-1) === "connected", "bob reconnects");

    await until(() => bobSees.snapshots.length >= 2, "bob gets a new snapshot");
    await until(() => bobSees.values.at(-1) === 2, "bob has the missed change");
    await until(() => aliceSees.presence.some((p) => p.player === "bob" && p.status === "online"), "alice sees bob back");
    await aliceRoom.request("add", { amount: 1 });
    await until(() => bobSees.values.at(-1) === 3, "bob receives the next event");

    // What the app saw never went backwards and never repeated an event.
    expect(bobSees.values).toEqual([...bobSees.values].sort((a, b) => a - b));
    expect(new Set(bobSees.seqs).size).toBe(bobSees.seqs.length);
    expect(aliceSees.presence.some((p) => p.status === "left")).toBe(false);
  });

  // Failure test #3 of the design.
  it("C06: converges when the last event is lost and the room goes quiet", async () => {
    const id = newId();
    const alice = await open("alice");
    const bob = await open("bob", { syncIntervalMs: 800 });
    const aliceRoom = await alice.join<CounterView>("counter", id, { create: true });
    const bobRoom = await bob.join<CounterView>("counter", id);
    const seen = watch(bobRoom);

    await control(`drop?clientId=${bob.clientId}&type=changed&count=1`);
    await aliceRoom.request("add", { amount: 7 });

    await until(() => seen.snapshots.includes(7), "bob catches up through a sync", 6_000);
    expect(seen.seqs).toEqual([]); // the event itself was never delivered; its effect arrived with the snapshot
    await aliceRoom.request("add", { amount: 1 });
    await until(() => seen.values.at(-1) === 8, "events continue after the snapshot");
  });

  it("C07: repairs a gap in the middle of the stream", async () => {
    const id = newId();
    const alice = await open("alice");
    const bob = await open("bob");
    const aliceRoom = await alice.join<CounterView>("counter", id, { create: true });
    const bobRoom = await bob.join<CounterView>("counter", id);
    const seen = watch(bobRoom);

    await aliceRoom.request("add", { amount: 1 });
    await control(`drop?clientId=${bob.clientId}&type=changed&count=1`);
    await aliceRoom.request("add", { amount: 1 }); // lost
    await aliceRoom.request("add", { amount: 1 }); // arrives, but cannot be placed yet
    await until(() => seen.values.at(-1) === 3, "bob ends on the right value");

    expect(seen.values).toEqual([...seen.values].sort((a, b) => a - b));
    expect(seen.snapshots.length).toBeGreaterThanOrEqual(2); // the first one, and the one that closed the gap
    await aliceRoom.request("add", { amount: 1 });
    await until(() => seen.values.at(-1) === 4, "and keeps following");
  });

  // Failure test #2 of the design.
  it.each(qosRuns)("C08: re-sends a request whose reply was lost, and the command still runs once ($name)", async ({ qos }) => {
    const alice = await open("alice", { retryIntervalMs: 300, ...qos });
    const room = await alice.join<CounterView>("pcounter", newId(), { create: true });
    await control(`drop?clientId=${alice.clientId}&type=$reply&count=1`);
    expect(await room.request<number>("add", { amount: 5 })).toBe(5);
    expect(await room.request<number>("add", { amount: 0 })).toBe(5);
  });

  it("C09: reports an unknown outcome, not a rejection, when no reply ever arrives", async () => {
    const alice = await open("alice", { retryIntervalMs: 200, requestTimeoutMs: 1_000 });
    const room = await alice.join<CounterView>("counter", newId(), { create: true });
    await control(`drop?clientId=${alice.clientId}&type=$reply&count=1000`);
    await expect(room.request("add", { amount: 5 })).rejects.toBeInstanceOf(OutcomeUnknownError);
    await control(`drop?clientId=${alice.clientId}&type=$reply&count=0`);
    expect(await room.request<number>("add", { amount: 0 })).toBe(5); // it was applied, exactly once
  });

  it("C10: finishes a request that was in flight when the connection dropped", async () => {
    const id = newId();
    const [alice, bob] = [await open("alice"), await open("bob")];
    const room = await alice.join<CounterView>("counter", id, { create: true });
    const bobSees = watch(await bob.join<CounterView>("counter", id));

    // The command is applied, but its reply is lost and then the connection goes too.
    await control(`drop?clientId=${alice.clientId}&type=$reply&count=1`);
    const inFlight = room.request<number>("add-async", { amount: 3 });
    await until(() => bobSees.values.at(-1) === 3, "the command to be applied");
    await control(`disconnect?clientId=${alice.clientId}`);

    // After the reconnect it is sent again under the same command id, and the room answers from its memory.
    expect(await inFlight).toBe(3);
    expect(await room.request<number>("add", { amount: 0 })).toBe(3);
  });

  it.each(qosRuns)("sends a command that had no acknowledgement once after a reconnect ($name)", async ({ qos }) => {
    const alice = await open("alice", qos);
    const room = await alice.join<CounterView>("counter", newId(), { create: true });
    const mqtt = (alice as unknown as { mqtt: MqttClient }).mqtt;

    // mqtt.js keeps a publish that has no acknowledgement and sends it again on connect, unless its stores are new;
    // the client re-sends the command itself after the rejoin. Only one of the two may send it, as in the .NET
    // client. The command is written and the stream is cut in the same tick, so no acknowledgement can arrive for it.
    const inFlight = room.request<number>("add", { amount: 1 });
    const sent: string[] = [];
    let reconnected = false;
    mqtt.on("packetsend", (packet: Packet) => {
      if (packet.cmd === "connect") reconnected = true;
      if (reconnected && packet.cmd === "publish" && packet.topic.endsWith("/add")) sent.push(packet.payload.toString());
    });
    mqtt.stream.destroy();

    expect(await inFlight).toBe(1);
    expect(sent).toHaveLength(1);
    expect(await room.request<number>("add", { amount: 0 })).toBe(1); // applied once
  });

  it("C11: fails fast instead of queueing while there is no connection", async () => {
    const alice = await open("alice", { reconnectDelayMs: 2_000, maxReconnectDelayMs: 2_000 });
    const room = await alice.join<CounterView>("counter", newId(), { create: true });
    await control(`disconnect?clientId=${alice.clientId}`);
    await until(() => alice.state === "reconnecting", "alice notices the drop");
    await expect(room.request("add", { amount: 1 })).rejects.toBeInstanceOf(NotConnectedError);
    expect(() => room.send("add", { amount: 1 })).toThrow(NotConnectedError);
    await until(() => alice.state === "connected", "alice reconnects", 8_000);
    expect(await room.request<number>("add", { amount: 1 })).toBe(1);
  });

  // Failure test #5 of the design.
  it("C12: keeps a player with two tabs online while both tabs reconnect", async () => {
    const id = newId();
    const watcher = await open("watcher");
    const watcherRoom = await watcher.join<CounterView>("seconds-grace", id, { create: true });
    const watcherSees = watch(watcherRoom);
    const tab1 = await open("alice");
    const tab2 = await open("alice");
    const room1 = await tab1.join<CounterView>("seconds-grace", id);
    const room2 = await tab2.join<CounterView>("seconds-grace", id);
    const sees1 = watch(room1);
    const sees2 = watch(room2);

    await Promise.all([control(`disconnect?clientId=${tab1.clientId}`), control(`disconnect?clientId=${tab2.clientId}`)]);
    await until(() => tab1.state === "connected" && tab2.state === "connected", "both tabs reconnect");
    await new Promise((r) => setTimeout(r, 3_500)); // longer than this room type's grace period

    await watcherRoom.request("add", { amount: 4 });
    await until(() => sees1.values.at(-1) === 4 && sees2.values.at(-1) === 4, "both tabs receive the event");
    expect(sees1.seqs.at(-1)).toBe(sees2.seqs.at(-1));
    expect(watcherSees.presence.filter((p) => p.player === "alice").some((p) => p.status === "left")).toBe(false);
    expect(watcherRoom.members.find((m) => m.player === "alice")?.status).toBe("online");
  });

  it("C13: reconnects with a new token when the server closes for an expired one, and keeps its seat", async () => {
    const id = newId();
    let tokens = 0;
    const bob = await open("bob");
    const alice = await open("alice", {
      // Shorter than this, a connection does not start the back-off again by lasting.
      maxReconnectDelayMs: 10_000,
      // The test server's tokens: "expires-in-ms:N" expires N ms after the client connects with it.
      token: () => `expires-in-ms:${++tokens <= 2 ? 1_500 : 60_000}`,
    });
    const aliceRoom = await alice.join<CounterView>("counter", id, { create: true });
    const bobRoom = await bob.join<CounterView>("counter", id);
    const aliceSees = watch(aliceRoom);
    const bobSees = watch(bobRoom);
    const states: string[] = [];
    alice.onStateChange((s) => states.push(s));

    await until(() => tokens === 3 && alice.state === "connected", "alice's token expires twice, and she comes back with a new one each time");
    expect(states).toEqual(["reconnecting", "connected", "reconnecting", "connected"]);

    await until(() => aliceSees.snapshots.length >= 2, "alice joins her room again after each reconnect");
    expect(await aliceRoom.request<number>("add", { amount: 1 })).toBe(1);
    await until(() => bobSees.values.at(-1) === 1, "bob receives alice's change");
    expect(aliceRoom.you?.role).toBe("owner");
    expect(bobSees.presence.some((p) => p.player === "alice" && p.status === "left")).toBe(false);
    expect(bobRoom.members.find((m) => m.player === "alice")?.status).toBe("online");
  });

  it("C14: closes a room whose rejoin cannot be read, and does not try again", async () => {
    const alice = await open("alice");
    const room = await alice.join<CounterView>("strict-return", newId(), { create: true, data: "nonsense" });
    const closed: { reason: string; message?: string }[] = [];
    room.onClosed((info) => closed.push(info));

    await control(`disconnect?clientId=${alice.clientId}`);
    await until(() => closed.length === 1, "the room closes because its rejoin cannot be read");

    expect(closed[0]?.reason).toBe("removed");
    expect(closed[0]?.message).toMatch(/^The payload could not be read/);
    expect(room.closed).toBe(true);
    await until(() => alice.state === "connected", "alice is connected again");

    // A rejoin tried again would come within a few reconnect delays.
    await new Promise((r) => setTimeout(r, 300));
    expect(closed).toHaveLength(1);
    expect(alice.state).toBe("connected");
  });

  it("C15: tells the app when it is kicked, when the room closes, and when the room is lost", async () => {
    const id = newId();
    const alice = await open("alice");
    const bob = await open("bob");
    const aliceRoom = await alice.join<CounterView>("counter", id, { create: true });
    const bobRoom = await bob.join<CounterView>("counter", id);
    const bobClosed: unknown[] = [];
    bobRoom.onClosed((info) => bobClosed.push(info));

    await aliceRoom.request("kick", { player: "bob" });
    await until(() => bobClosed.length === 1, "bob is told");
    expect(bobClosed[0]).toEqual({ reason: "kicked", message: "bye" });
    expect(bobRoom.closed).toBe(true);
    await expect(bobRoom.request("add", { amount: 1 })).rejects.toBeInstanceOf(RoomClosedError);

    const aliceClosed: unknown[] = [];
    aliceRoom.onClosed((info) => aliceClosed.push(info));
    await aliceRoom.request("close");
    await until(() => aliceClosed.length === 1, "alice is told");
    expect(aliceClosed[0]).toEqual({ reason: "closed", message: "done" });

    // An in-memory room whose server-side state disappears.
    const lostRoom = await alice.join<CounterView>("counter", newId(), { create: true });
    const lost: unknown[] = [];
    lostRoom.onClosed((info) => lost.push(info));
    await lostRoom.request("deactivate");
    await until(() => lost.length === 1, "alice learns the room is lost");
    expect(lost[0]).toMatchObject({ reason: "lost" });
  });

  it("C16: recovers a persistent room that restarted, without the app doing anything", async () => {
    const alice = await open("alice");
    const room = await alice.join<CounterView>("pcounter", newId(), { create: true });
    const seen = watch(room);
    await room.request("add", { amount: 9 });
    await room.request("deactivate");
    await until(() => seen.snapshots.filter((v) => v === 9).length >= 1, "a snapshot from the restarted room");
    expect(await room.request<number>("add", { amount: 1 })).toBe(10);
    await until(() => seen.values.at(-1) === 10, "events flow in the new epoch");
    expect(room.closed).toBe(false);
  });

  // ---------------------------------------------------------------- kept events (message retention)

  // A client that stays away for longer than it takes the "quick" and "quiet" rooms to remove a member. That is half a
  // second of grace after the room hears of the lost connection, which it does at once or, when that call is lost,
  // when the gateway's lease runs out 0.9 s later. The first reconnect comes after 0.75 to 1.25 times the delay.
  const awayForLong = { reconnectDelayMs: 3_000, maxReconnectDelayMs: 4_000 };

  /** What a room's "said" events told the app, in order: the text, with "(replayed)" behind one that came in a catch-up. */
  function watchSaid(room: Room<CounterView>): { said: string[]; positions: number[] } {
    const seen = { said: [] as string[], positions: [] as number[] };
    room.on<{ text: string }>("said", (data, meta) => {
      seen.said.push(meta.replayed ? `${data.text} (replayed)` : data.text);
      seen.positions.push(meta.h ?? 0);
    });
    return seen;
  }

  it("C18: gets every kept event once and in order across a reconnect, and pages back to older ones", async () => {
    const id = newId();
    const alice = await open("alice");
    const bob = await open("bob");
    const aliceRoom = await alice.join<CounterView>("counter", id, { create: true });
    await aliceRoom.request("say", { text: "before bob" });
    const bobRoom = await bob.join<CounterView>("counter", id);
    const seen = watchSaid(bobRoom);
    const states: string[] = [];
    bob.onStateChange((s) => states.push(s));

    await aliceRoom.request("say", { text: "one" });
    await until(() => seen.said.length === 1, "bob receives the first kept event");
    await control(`disconnect?clientId=${bob.clientId}`);
    await until(() => states.includes("reconnecting"), "bob notices the drop");
    await aliceRoom.request("say", { text: "two" }); // bob misses these, or gets them right after rejoining
    await aliceRoom.request("typing");
    await aliceRoom.request("say", { text: "three" });
    await until(() => states.at(-1) === "connected", "bob reconnects");
    // The client is connected before it is back in its rooms. "four" is live only when it is sent after that.
    await until(() => seen.said.length === 3, "bob has the kept events he missed");
    await aliceRoom.request("say", { text: "four" });
    await until(() => seen.said.length === 4, "bob has every kept event");

    // Each one once and in order, whether it arrived live or with the snapshot of the rejoin.
    expect(seen.said.map((text) => text.replace(" (replayed)", ""))).toEqual(["one", "two", "three", "four"]);
    expect(seen.positions).toEqual([2, 3, 4, 5]);
    expect(seen.said.at(-1)).toBe("four");

    // What was kept before bob joined is one page back. It was sent to every member, so he can read it.
    const page = await bobRoom.history<{ text: string }>();
    expect(page.events.map((kept) => [kept.name, kept.h, kept.data.text])).toEqual([["said", 1, "before bob"]]);
    expect(page.more).toBe(false);
    expect((await bobRoom.history()).events).toEqual([]);

    // A named position reads from there, however often.
    const named = await bobRoom.history({ limit: 2, before: 5 });
    expect(named.events.map((kept) => kept.h)).toEqual([3, 4]);
    expect(named.more).toBe(true);
  });

  it("C19: replays kept events that were lost on the way before the snapshot that repairs the gap", async () => {
    const id = newId();
    const alice = await open("alice");
    const bob = await open("bob");
    const aliceRoom = await alice.join<CounterView>("counter", id, { create: true });
    const bobRoom = await bob.join<CounterView>("counter", id);
    const seen: string[] = [];
    bobRoom.onSnapshot((_, info) => seen.push(info.historyGap ? "snapshot with a gap" : "snapshot"));
    bobRoom.on<{ text: string }>("said", (data, meta) => seen.push(meta.replayed ? `${data.text} (replayed)` : data.text));

    // The first two never arrive. The third shows the gap; the sync that follows it brings a snapshot, and the room's
    // answer to bob's place brings the two that were lost, and the third again, which is not given twice.
    await control(`drop?clientId=${bob.clientId}&type=said&count=2`);
    await aliceRoom.request("say", { text: "one" });
    await aliceRoom.request("say", { text: "two" });
    await aliceRoom.request("say", { text: "three" });
    await until(() => seen.filter((entry) => entry.endsWith("(replayed)")).length === 3, "bob has the kept events that were lost");
    await aliceRoom.request("say", { text: "four" });
    await until(() => seen.includes("four"), "bob receives the next kept event");

    // The replayed events come before the snapshot that carries them, and live events after it.
    expect(seen).toEqual(["snapshot", "one (replayed)", "two (replayed)", "three (replayed)", "snapshot", "four"]);
  });

  // The same fault, when the client has seen no kept event and so names no place: a snapshot at exactly its old
  // position would pass for proof that it missed nothing.
  it("C20: gets what was kept while it was out, after it was removed before anything was kept", async () => {
    const id = newId();
    const alice = await open("alice");
    const bob = await open("bob", awayForLong);

    // In this room type nothing is sent when a member is removed, so bob's stream ends where his client stands.
    const aliceRoom = await alice.join<CounterView>("quiet", id, { create: true });
    const aliceSees = watch(aliceRoom);
    const bobRoom = await bob.join<CounterView>("quiet", id);
    const bobSees = watch(bobRoom);
    const said = watchSaid(bobRoom);
    await aliceRoom.request("add", { amount: 1 });
    await until(() => bobSees.values.at(-1) === 1, "bob receives an event");

    await control(`disconnect?clientId=${bob.clientId}`);
    await until(() => aliceSees.presence.some((p) => p.player === "bob" && p.status === "left"), "bob is removed");
    await aliceRoom.request("say", { text: "one" });
    await aliceRoom.request("say", { text: "two" });

    await until(() => said.said.length === 2, "bob has what was kept while he was out", 15_000);
    expect(said.said).toEqual(["one (replayed)", "two (replayed)"]);
    await aliceRoom.request("say", { text: "three" });
    await until(() => said.said.length === 3, "bob receives the next kept event");
    expect(said.said.at(-1)).toBe("three");
  });

  // The fault of design 5.7, seen from the client: its snapshot after the new join must not be older than where it is.
  it("C21: follows the room again after it was removed while away", async () => {
    const id = newId();
    const alice = await open("alice");

    const bob = await open("bob", awayForLong);
    const aliceRoom = await alice.join<CounterView>("quick", id, { create: true });
    const aliceSees = watch(aliceRoom);
    const bobRoom = await bob.join<CounterView>("quick", id);
    const bobSees = watch(bobRoom);
    const said = watchSaid(bobRoom);
    for (let i = 1; i <= 3; i++) await aliceRoom.request("add", { amount: 1 });
    await until(() => bobSees.values.at(-1) === 3, "bob receives three events");

    await control(`disconnect?clientId=${bob.clientId}`);
    await until(() => aliceSees.presence.some((p) => p.player === "bob" && p.status === "left"), "bob is removed");
    await aliceRoom.request("add", { amount: 10 });
    await aliceRoom.request("say", { text: "while bob was out" });

    // Bob joins anew in the room's same stream. He gets the state as it is now and what was kept meanwhile,
    await until(() => aliceSees.presence.filter((p) => p.player === "bob" && p.status === "online").length === 2, "bob is back", 15_000);
    await until(() => bobSees.snapshots.at(-1) === 13, "bob has the state as it is now");
    await until(() => said.said.length === 1, "bob has what was kept while he was out");
    expect(said.said).toEqual(["while bob was out (replayed)"]);

    // and the events after it, none of them dropped as one he already has.
    await aliceRoom.request("add", { amount: 1 });
    await until(() => bobSees.values.at(-1) === 14, "bob receives the next event");
    expect(bobRoom.closed).toBe(false);
  });

  it("sends the commands and reads the events of a room's contract through a typed room", async () => {
    // The scoreboard room is checked against its contract when the test host is built, and that build writes the
    // types used here. Mirrors A_room_proxy_sends_the_commands_and_reads_the_events_of_its_contract in the .NET tests.
    const id = newId();
    const alice = await (await open("alice")).join(ScoreboardRoom, id, { create: true });
    expect(alice.view).toEqual({ scores: {}, ranking: [], lastChange: null, viewer: "alice" });

    // A command with a payload and a result.
    const first = await alice.request("add-points", { points: 12, note: "first" });
    expect(first.score).toEqual({ player: "alice", points: 12, medal: Medal.Bronze });
    expect(first.added).toBe(12);
    expect(first.note).toBe("first");
    expect(Number.isNaN(Date.parse(first.at))).toBe(false);

    // The view of a member who joins now.
    const bob = await (await open("bob")).join(ScoreboardRoom, id);
    expect(bob.view).toEqual({ scores: { alice: 12 }, ranking: [first.score], lastChange: first.at, viewer: "bob" });

    const changes: ScoreChange[] = [];
    const cheers: Cheered[] = [];
    const resets: unknown[] = [];
    bob.on("points-added", (change) => changes.push(change));
    alice.on("cheered", (cheered) => cheers.push(cheered));
    bob.on("reset", (data) => resets.push(data));

    // The event a command causes, with the data of the command's result.
    const second = await alice.request("add-points", { points: 9 });
    expect(second.score).toEqual({ player: "alice", points: 21, medal: Medal.Silver });
    expect(second.note).toBeNull();
    await until(() => changes.length === 1, "bob to get the change");
    expect(changes[0]).toEqual(second);

    // A payload that is a plain value, and a result that may be absent.
    expect(await bob.request("find", "alice")).toEqual(second.score);
    expect(await bob.request("find", "nobody")).toBeUndefined();

    // A command without a reply. An enum sent by name, and a member the contract renames.
    bob.send("cheer", { mood: "Wild", times: 2 });
    await until(() => cheers.length === 1, "alice to get the cheer");
    expect(cheers[0]).toEqual({ from: "bob", mood: "Wild", times: 2 });

    // A rejection is the room's, as with any command.
    await expect(alice.request("add-points", { points: 0 })).rejects.toMatchObject({ code: "no-points" });

    // A command and an event without data.
    await alice.request("reset");
    await until(() => resets.length === 1, "bob to get the reset");
    expect(resets).toEqual([undefined]);
    expect(await bob.request("find", "alice")).toBeUndefined();
  });

  it("C17: stops following a room after leave()", async () => {
    const id = newId();
    const alice = await open("alice");
    const bob = await open("bob");
    const aliceRoom = await alice.join<CounterView>("counter", id, { create: true });
    const bobRoom = await bob.join<CounterView>("counter", id);
    const seen = watch(bobRoom);
    await bobRoom.leave();
    await aliceRoom.request("add", { amount: 1 });
    await new Promise((r) => setTimeout(r, 300));
    expect(seen.seqs).toEqual([]);
    await expect(bobRoom.request("add", { amount: 1 })).rejects.toBeInstanceOf(RoomClosedError);
  });

  /** Sends a notice from server code, as the test host's control endpoint does; returns the outcome's name. */
  async function notify(player: string, game: string, keep: boolean, pad = 0): Promise<string> {
    const response = await fetch(`http://127.0.0.1:${port}/control/notify?player=${player}&name=invite&game=${game}&keep=${keep}&pad=${pad}`, { method: "POST" });
    return response.text();
  }

  it("C42: reconnects and goes on after a message larger than it accepts", async () => {
    const player = `user-${newId()}`;
    const client = await open(player, { maxIncomingMessageBytes: 4_096 });
    const room = await client.join<CounterView>("counter", newId(), { create: true });
    const states: string[] = [];
    client.onStateChange((state) => states.push(state));

    // The server does not keep it. One that it keeps would come again with every snapshot.
    expect(await notify(player, "g1", false, 5_000)).toBe("Sent");
    await until(() => states.length === 2, "a new connection");
    expect(states).toEqual(["reconnecting", "connected"]);
    expect(await room.request<number>("add", { amount: 1 })).toBe(1);
  });

  it("C22: gets notices from server code on every tab of its user from the moment it is connected", async () => {
    const player = `user-${newId()}`;
    const seen1: string[] = [];
    const seen2: string[] = [];
    const tab1 = await open(player, { onUserChannel: (user) => user.on<{ game: string }>("invite", (data) => seen1.push(data.game)) });

    // Right after connecting, without waiting for anything: the channel is joined, so the notice is sent.
    expect(await notify(player, "g1", false)).toBe("Sent");
    const tab2 = await open(player, { onUserChannel: (user) => user.on<{ game: string }>("invite", (data) => seen2.push(data.game)) });
    expect(await notify(player, "g2", true)).toBe("Sent");
    await until(() => seen1.length === 2 && seen2.length === 1, "both tabs get the notices");
    expect(seen1).toEqual(["g1", "g2"]);
    expect(seen2).toEqual(["g2"]);
    expect(tab1.user).toBeDefined();
    expect(tab2.user).toBeDefined();
  });

  it("C23: gets, on a brand-new client, the notices kept while the user had nothing open, before live ones", async () => {
    const player = `user-${newId()}`;

    // The user has never connected: a notice to keep waits in the channel's storage, the other one is dropped.
    expect(await notify(player, "g1", true)).toBe("Kept");
    expect(await notify(player, "lost", false)).toBe("Dropped");

    const seen: string[] = [];
    await open(player, { onUserChannel: (user) => user.on<{ game: string }>("invite", (data, meta) => seen.push(meta.replayed ? `${data.game} (replayed)` : data.game)) });
    await until(() => seen.length === 1, "the kept notice");
    expect(await notify(player, "g2", false)).toBe("Sent");
    await until(() => seen.length === 2, "the live notice");
    expect(seen).toEqual(["g1 (replayed)", "g2"]);
  });

  it("C24: pages the history of a new client on from its catch-up, however early the app asks", async () => {
    const player = `user-${newId()}`;

    // Three notices of 20 KB. One catch-up holds 32 KB, or one notice that is larger: it carries the newest alone.
    for (const game of ["g1", "g2", "g3"]) expect(await notify(player, game, true, 20_000)).toBe("Kept");

    const later = await open(player);
    const first = await later.user!.history<{ game: string }>({ limit: 1 });
    const second = await later.user!.history<{ game: string }>({ limit: 1 });
    expect(first.events.map((e) => e.h)).toEqual([2]);
    expect(second.events.map((e) => e.h)).toEqual([1]);
    expect(second.events[0]!.data.game).toBe("g1");
  });
});

describe("clients of both formats in one room", () => {
  it("see the same events, replies, kept events and pages of history", async () => {
    const id = newId();
    const alice = await openIn("json", "alice");
    const bob = await openIn("msgpack", "bob");
    const rooms = [await alice.join<CounterView>("counter", id, { create: true, options: { start: 10 } }), await bob.join<CounterView>("counter", id)] as const;
    const seen = rooms.map((room) => {
      const events: unknown[] = [];
      room.onAny((name, data, meta) => events.push([name, data, meta.h]));
      return events;
    });

    // Each of them sends, and both get everything, in the room's order.
    for (let i = 1; i <= 5; i++) {
      expect(await rooms[0].request<number>("add", { amount: 1 })).toBe(9 + 2 * i);
      expect(await rooms[1].request<number>("add", { amount: 1 })).toBe(10 + 2 * i);
    }

    await rooms[0].request("say", { text: "Zürich 🎲" });
    await rooms[1].request("say", { text: "\u0000 \"quoted\"" });
    await until(() => seen.every((events) => events.length === 12), "both have the 12 events");
    expect(seen[1]).toEqual(seen[0]);
    expect(seen[0]!.slice(-2)).toMatchObject([
      ["said", { text: "Zürich 🎲" }, 1],
      ["said", { text: "\u0000 \"quoted\"" }, 2],
    ]);

    const pages = await Promise.all(rooms.map((room) => room.history({ before: 3 })));
    expect(pages[0]!.events).toHaveLength(2);
    expect(pages[1]).toEqual(pages[0]);
    expect(rooms[1].members).toEqual(rooms[0].members);
  });

  it("fall back to JSON when the server is asked for a format it does not know", async () => {
    const alice = await openIn("json", "alice", { url: `ws://127.0.0.1:${port}/mqtt?gw-format=cbor`, format: "json" });
    const room = await alice.join<CounterView>("counter", newId(), { create: true });
    expect(await room.request<number>("add", { amount: 1 })).toBe(1);
  });
});
