import { describe, expect, it } from "vitest";
import type { EventMeta, Room, RoomDefinition, TypedRoom } from "../src/index.js";
import { Medal, ScoreboardRoom } from "./generated/contracts.js";
import type { PlayerScore, ScoreChange, ScoreboardView } from "./generated/contracts.js";

// generated/contracts.ts is written by the build of tests/GrainWire.TestHost from the contract of its scoreboard
// room (tests/GrainWire.Tests/Support/ContractRooms.cs). What these tests say about types is checked by
// `npm run typecheck`: a line under @ts-expect-error that compiles after all is an error there.

/** True when the two types are the same. */
type Same<A, B> = (<T>() => T extends A ? 1 : 2) extends <T>() => T extends B ? 1 : 2 ? true : false;

function same<A, B>(_: Same<A, B>): void {}

/** Never called: it only has to compile, or not. */
export async function typesOfATypedRoom(room: TypedRoom<ScoreboardRoom>): Promise<void> {
  // The view, a command's result and an event's data have the contract's types.
  same<typeof room.view, ScoreboardView | undefined>(true);
  const change = await room.request("add-points", { points: 3 });
  same<typeof change, ScoreChange>(true);
  const found = await room.request("find", "alice");
  same<typeof found, PlayerScore | undefined>(true);
  const nothing = await room.request("reset");
  same<typeof nothing, void>(true);
  room.on("points-added", (data, meta) => {
    same<typeof data, ScoreChange>(true);
    same<typeof meta, EventMeta>(true);
  });
  room.on("reset", (data) => same<typeof data, void>(true));
  room.onSnapshot((view) => same<typeof view, ScoreboardView>(true));

  // What a room has apart from its contract is still there.
  same<typeof room.closed, boolean>(true);
  await room.sync();
  await room.leave();

  // A member that may be left out, and the options after the payload.
  await room.request("add-points", { points: 3, note: null }, { timeoutMs: 1_000 });
  await room.request("reset", undefined, { timeoutMs: 1_000 });
  room.send("cheer", { mood: "Wild", times: 2 });

  // @ts-expect-error The contract declares no command of this name.
  await room.request("add-point", { points: 3 });
  // @ts-expect-error The payload has no such member, and misses the one it needs.
  await room.request("add-points", { amount: 3 });
  // @ts-expect-error The command needs its payload.
  await room.request("add-points");
  // @ts-expect-error The command takes no payload.
  await room.request("reset", { all: true });
  // @ts-expect-error The payload is a player's name.
  await room.request("find", 7);
  // @ts-expect-error Mood is sent by name, and this is not one of its names.
  room.send("cheer", { mood: "Sad", times: 1 });
  // @ts-expect-error An event is not a command.
  room.send("points-added", { points: 3 });
  // @ts-expect-error The contract declares no event of this name.
  room.on("points-aded", () => undefined);
  // @ts-expect-error The event's data has no such member.
  room.on("points-added", (data) => data.points);
  // @ts-expect-error The result has no such member.
  change.points.toFixed();

  // A name that may be one of two commands goes with no payload: each payload fits only one of them.
  const either = "find" as "find" | "add-points";
  // @ts-expect-error "find" takes a player's name.
  await room.request(either, { points: 3 });
  // @ts-expect-error "add-points" takes its request.
  await room.request(either, "alice");
  // @ts-expect-error "add-points" takes its request.
  room.send(either, "alice");
  // @ts-expect-error "find" takes a player's name.
  room.send(either, { points: 3 });

  // A call that is put together elsewhere keeps its name and its payload together, and the result follows the name.
  const call = ["find", "alice"] as ["find", string] | ["add-points", { points: number }];
  const eitherResult = await room.request(...call);
  same<typeof eitherResult, PlayerScore | ScoreChange | undefined>(true);
  room.send(...call);

  // An enum that is sent as a number is an object of its names and a type of its values.
  const medal: Medal = change.score.medal;
  same<typeof medal, 0 | 1 | 2 | 3>(true);

  // The untyped room is one cast away, for a name the contract does not declare.
  const untyped = room as unknown as Room<ScoreboardView>;
  await untyped.request("anything", { at: "all" });
}

describe("a generated contract", () => {
  it("carries the room type for join, and an enum's values by name", () => {
    const definition: RoomDefinition<ScoreboardRoom> = ScoreboardRoom;
    expect(definition).toEqual({ type: "scoreboard" });
    expect(Medal.Gold).toBe(3);
  });
});
