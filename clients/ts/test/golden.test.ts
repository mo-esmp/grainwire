import { readFileSync } from "node:fs";
import { fileURLToPath } from "node:url";
import { describe, expect, it } from "vitest";
import { OrderingEngine, defaultOrderingOptions, keptEvents } from "../src/ordering.js";
import { isClosed, isReply, isSnapshot } from "../src/protocol.js";
import type { ClosedEnvelope, EventEnvelope, ReplyEnvelope, SnapshotEnvelope } from "../src/protocol.js";

// The same example messages the server's tests are checked against (docs/protocol-golden).
function golden<T>(name: string): T {
  const path = fileURLToPath(new URL(`../../../docs/protocol-golden/${name}`, import.meta.url));
  return JSON.parse(readFileSync(path, "utf8")) as T;
}

// Conformance: C34
describe("the protocol's example messages", () => {
  it("are recognised by type", () => {
    expect(isSnapshot(golden<SnapshotEnvelope>("snapshot.json"))).toBe(true);
    expect(isReply(golden<ReplyEnvelope>("reply-ok.json"))).toBe(true);
    expect(isClosed(golden<ClosedEnvelope>("closed.json"))).toBe(true);
    expect(isSnapshot(golden<EventEnvelope>("event.json"))).toBe(false);
  });

  it("flow through the ordering engine: snapshot at 41, then events 42, 43, 44", () => {
    const engine = new OrderingEngine(defaultOrderingOptions, 0);
    const snapshot = golden<SnapshotEnvelope>("snapshot.json");
    expect(engine.receiveSnapshot(snapshot, 0).map((a) => a.kind)).toEqual(["snapshot"]);
    expect(snapshot.you).toEqual({ player: "alice", role: "white", status: "online" });
    expect(snapshot.members).toHaveLength(2);

    for (const name of ["event.json", "event-no-data.json", "presence.json"]) {
      const actions = engine.receiveEvent(golden<EventEnvelope>(name), 1);
      expect(actions.map((a) => a.kind)).toEqual(["event"]);
    }

    expect(engine.current).toEqual({ ri: "c1a0", se: "7f30", seq: 44 });
  });

  it("carry the fields the client relies on", () => {
    expect(golden<ReplyEnvelope>("reply-ok.json")).toMatchObject({ cmd: "0b6e", status: "ok", d: { accepted: true } });
    expect(golden<ReplyEnvelope>("reply-rejected.json")).toMatchObject({ status: "rejected", code: "rejected", reason: "illegal move" });
    expect(golden<ReplyEnvelope>("reply-error.json")).toMatchObject({ status: "error", code: "room-not-found" });
    expect(golden<ReplyEnvelope>("reply-resynced.json")).toMatchObject({ status: "ok", code: "resynced", ri: "c1a0", se: "7f30", at: 41 });
    expect(golden<ClosedEnvelope>("closed.json").d).toEqual({ reason: "kicked", message: "bye" });
    expect(golden<EventEnvelope>("presence.json").d).toEqual({ player: "bob", status: "reconnecting", role: "black" });
  });

  it("carry a kept event's history position, a snapshot's catch-up and a page of history", () => {
    // A snapshot with a catch-up replays what the client does not have, and tells of the gap the room names.
    const engine = new OrderingEngine(defaultOrderingOptions, 0);
    const [action] = engine.receiveSnapshot(golden<SnapshotEnvelope>("snapshot-missed.json"), 0);
    expect(action).toMatchObject({
      kind: "snapshot",
      historyGap: true,
      replayed: [{ t: "said", h: 1005, d: { text: "a" } }, { t: "cleared", h: 1009 }],
      snapshot: { ri: "c1a0", se: "9b21", at: 0, h: 1010, after: 1004 },
    });
    expect(engine.current).toEqual({ ri: "c1a0", se: "9b21", seq: 0, h: 1010 });

    expect(golden<EventEnvelope>("event-kept.json")).toMatchObject({ t: "said", seq: 42, h: 1007, d: { text: "hi" } });
    const page = golden<ReplyEnvelope>("reply-history.json");
    expect(page).toMatchObject({ status: "ok", code: "history", ri: "c1a0", next: 998 });
    expect(keptEvents(page.events)).toEqual([{ t: "said", h: 998, d: { text: "a" } }, { t: "cleared", h: 1001 }]);
  });

  it("name the user channel $user/me, whoever the user is", () => {
    const event = golden<EventEnvelope>("event-user.json");
    expect(event).toMatchObject({ t: "invite", room: "$user/me", seq: 3, h: 12, d: { game: "abc123" } });
    expect(isSnapshot(event)).toBe(false);
  });

  it("show what the client sends when it joins again with a place, and when it asks for history", () => {
    expect(golden<Record<string, unknown>>("client-rejoin.json")).toEqual({ cmd: "0b6e", create: false, data: { role: "player" }, ri: "c1a0", h: 1004 });
    expect(golden<Record<string, unknown>>("client-history.json")).toEqual({ cmd: "0b6e", ri: "c1a0", before: 1005, limit: 50 });
  });
});
