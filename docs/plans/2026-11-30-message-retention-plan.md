# Message retention (plan)

**Issue:** [#11](https://github.com/mo-esmp/grainwire/issues/11).
**Design:** [Message retention](../specs/2026-11-30-message-retention-design.md), approved by the owner on 2026-11-30.

**Goal:** a room keeps events with `keep: true`; a client that comes back gets the kept events it missed inside
its snapshot, and can page backwards; a room that keeps nothing pays nothing.

**Tech stack:** .NET 10, C# 14, Orleans 10.4.2 (`IGrainStorage` by keyed service for the sealed blocks), xunit;
TypeScript with Vitest. No new package.

## Constraints that every task carries

- A kept event is appended in `CommitAsync`, after the handler succeeded and before the save. Nothing is kept by a
  rejected, failed or unsaved command.
- A room that never keeps an event: `RoomRecord.History` stays null, no block store is created, and its events and
  snapshots are byte for byte what they are today. The existing golden files do not change.
- Every bound of design 5.4 is a constant or an option with the value written there.
- The two clients follow the same rules (design 5.8). Each rule gets a test in both.
- `.editorconfig` and AGENTS.md: no `var`, target-typed `new`, braces, `_`/`s_` fields, XML docs on public members,
  file-scoped namespaces, `internal` unless a consumer needs it.

## The builder's calls (the owner checks them in review)

| Question | Call | Why |
|---|---|---|
| Where the history logic lives | `Internal/RoomHistoryLog.cs`, not generic, working on the `RoomHistory` of the record. `RoomGrain` calls it from `CommitAsync`, the snapshot builder and the new `History` call. | `RoomGrain.cs` is 1,850 lines already, and the log can then be tested without a cluster. |
| The block store | `IHistoryBlockStore` (internal) with `StoredHistoryBlocks` over the room type's `IGrainStorage` and `MemoryHistoryBlocks` for rooms without storage. | The seam of design 3. |
| Positions inside a block | Not stored per entry: an entry's position is the block's first position plus its index. | Kept events have consecutive positions, so 8 bytes per entry are saved. |
| An entry's time | UTC ticks in a `long`. | Half the size of a `DateTimeOffset`; only `MaxAge` reads it. |
| A command that keeps more than a block | The whole open block is sealed as one block, however many events one command added. | One command commits in one save; splitting it would add writes for a case that should be rare. |
| `MaxBytes` and the open block | Only sealed blocks are dropped for bytes. | Design 5.4: storage can hold up to one block more than the limit. |
| Deleting a block | Read, then clear. | Storage providers check the version on a clear as on a write. |
| The client's place before any kept event | 0, sent as `h: 0` from the first rejoin on. | A client that joined before the first kept event must still be caught up; without a place the room cannot tell it from a new client. |
| A page that is empty although older events remain | The reply carries `next`, the position to page before, whenever `more` is true. | A member's page can be empty when the blocks read held only events sent to others. This adds one field to design 5.6; the design is updated in the same pull request. |
| The .NET actions | `SnapshotAction` carries the replayed events and the gap, so `Room` can decide once whether the snapshot and its replayed events fit the handler queue. | Design 5.8, rule 6. |

## Files

| File | Change |
|---|---|
| `src/GrainWire.Abstractions/Storage/RoomHistory.cs` (new) | `RoomHistory`, `HistoryEntry`, `HistoryBlockInfo`, `HistoryBlock`. |
| `src/GrainWire.Abstractions/Storage/RoomRecord.cs` | `History` (nullable). |
| `src/GrainWire.Abstractions/RoomApi/RoomHistoryOptions.cs` (new), `RoomOptions.cs` | The three limits. |
| `src/GrainWire.Abstractions/Internal/RoomHistoryLog.cs`, `HistoryBlockStores.cs` (new) | Append, seal, trim, read, delete. |
| `src/GrainWire.Abstractions/Protocol/Contracts.cs`, `Wire.cs` | `KeptEvent`, `HistoryRequest`, `IRoomGrain.History`, the new fields, `sys/history`, code `history`. |
| `src/GrainWire.Abstractions/RoomGrain.cs` | `keep`, the commit step, snapshots with a catch-up, `History`, the `seq` floor for returning members. |
| `src/GrainWire.Server/Internal/ClientMessage.cs`, `ClientTopic.cs`, `Gateway.cs`, `Envelopes.cs`, `WireFormat.cs` | Parse `h`, `before`, `limit`; route `sys/history`; render `h`, `after`, `missed`, `gap`, `events`, `more`, `next`. |
| `src/GrainWire.Client/Protocol/*`, `Internal/InboxParser.cs`, `Internal/ClientPayload.cs`, `Room.cs`, `EventMeta.cs`, `SnapshotInfo.cs`, `HistoryPage.cs` (new) | The place, rules 1 to 6, `GetHistoryAsync`. |
| `clients/ts/src/protocol.ts`, `ordering.ts`, `client.ts` | The same rules, `room.history()`. |
| `docs/protocol.md`, `docs/protocol-golden/*`, `docs/guarantees.md`, `docs/rooms.md`, `docs/api-reference.md`, `docs/security.md`, `README.md`, `clients/ts/README.md`, `CHANGELOG.md`, `AGENTS.md` | Kept in step, as AGENTS.md asks. |

## Tasks, in order

Each task ends with `dotnet build -c Release` at 0 warnings and its tests green, and one commit.

1. **The room keeps events.** Records, options, the log and its stores, `keep` on `Broadcast` and `SendTo`, the
   commit step, `h` on delivery items. Tests (`RoomHistoryLogTests`, no cluster): positions are consecutive;
   sealing at 64 events and at 16 KiB; each limit; a member reads only what was addressed to them; the page bounds;
   a block write that is refused is retried after a read; a block of another incarnation is not read. Tests
   (`RoomHistoryTests`, fake gateway): a kept event carries `h` and an unkept one does not; a rejected or failed
   command keeps nothing; a room that keeps nothing has no history.
2. **Catch-up and paging in the room.** `h` on join and sync, snapshots with `h`, `after`, `missed`, `gap`, the
   `History` call, the `seq` floor. Tests: catch-up on join and on sync; nothing below the place; `gap` after more
   than a page and after trimming; a private event stays private; paging to the end with `more` and `next`; a
   removed member who joins again gets a snapshot at or above their old position.
3. **Persistence.** Tests in `RoomPersistenceTests`: history survives a restart; a failed save keeps nothing and
   the next command keeps its own; a sealed block is read back after a restart; trimming and `CloseRoom` delete
   blocks; a failed block write gives `not-committed`.
4. **The gateway and the wire.** The golden files `event-kept.json`, `snapshot-missed.json`, `client-rejoin.json`,
   `client-history.json`, `reply-history.json`; `WireFormatTests`; a `GatewayTests` case over real MQTT: reconnect
   and get the missed events in the snapshot, then page back.
5. **The .NET client.** Engine tests for rules 1 to 5, the skipping rule 6 in `ClientProtocolTests`, the golden
   files, one integration test, and the test of a member who was removed and joins again.
6. **The TypeScript client.** The same tests in `ordering.test.ts`, `client.test.ts`, `golden.test.ts` and
   `integration.test.ts`.
7. **Docs and the changelog.**
8. **Measure.** `run --runs 3` of `origin/main` twice (the spread) and of this branch once, with the benchmark
   source of this branch on both sides, in one session; the figures go in the pull request.

## What to look at hardest in review

- A kept event read by a member it was not sent to.
- A position assigned and then lost by a failed save, leaving a hole or a duplicate.
- A client that applies a snapshot and silently skips kept events (rule 3), or replays one twice.
- A room that keeps nothing doing any work for history.
- A stored block left behind for good.
