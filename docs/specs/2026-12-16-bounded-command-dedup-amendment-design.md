# A bounded record for command de-duplication: amendment to the GrainWire design

Date: 2026-12-16
Status: accepted and built. The owner chose option 1 (section 7) on 2026-12-16; questions 2 to 4 of
section 12 take the design's own answers. Section 14 records where the build differs from the text.
Issue: [#36](https://github.com/mo-esmp/grainwire/issues/36). Options 1, 2 and 4 change
[the guarantees](../guarantees.md) ("A retry never runs twice"), so none of them was built before the owner decided
there, as AGENTS.md asks.
Builds on: [Why busy persistent rooms allocated megabytes per command](../kept-room-allocations.md) (pull request
33; the per-id costs below are from its sections 1 and 3), and the history's sealed
blocks in [message retention](2026-11-30-message-retention-design.md), section 5.5.
Amends: section 7.8 of [the GrainWire design](2026-11-15-grainwire-design.md) (step 2, step 5 and
the request contract's bullet on dedup records), section 7.10 (dedup records among what is durable) and
section 7.16 (dedup tests). It also changes "A retry never runs twice" in the guarantees, section 6 of
[the wire protocol](../protocol.md) (the text, not the format) and the options `DedupCapacity` and
`DedupWindow`. Section 9 lists the changes.

## 1. Intent

A persistent room writes its whole record on every commit. The record holds, for each member, the
command ids the room remembers so that a retried command returns its first outcome instead of running
again. Pull request 33 made each remembered id cheap, about 55 bytes written and 0.3 KB allocated per
save. How many ids the record holds is still open-ended. This design bounds what each commit writes for
de-duplication, whatever the command rate and however many members the room has, and says what that
costs the guarantee.

## 2. What the record carries today

`RoomRecord<TState>.Dedup` maps each player to a `DedupLog`: the ids, the time each was handled, and the
handler's result where it returned one. `CommandDedup.Remember` keeps, per player:

- **the newest `DedupCapacity` (256) ids, at any age**, for as long as the player is a member;
- **beyond those, every id younger than `DedupWindow` (10 minutes)**;
- **at most 16 × `DedupCapacity` (4,096)**. Past that the oldest go even inside the window.

A player's log is dropped when the player is removed. Every commit serializes all of it
(`RoomGrain.CommitAsync`, then `IPersistentState.WriteStateAsync`).

So the record grows in two ways. It grows with the rate, which the review found. It also grows with the
number of members, which the review did not measure: the 256 newest ids of every member stay at any
age. Three rooms, with the costs of pull request 33 (55 bytes written and 0.29 KB allocated per id per
save; the first row is measured, the others are worked out from those two figures):

| Room | Ids in the record | Written per save | Allocated per save |
|---|---:|---:|---:|
| **Busy sender**: 50 members, one sends 25 commands a second for 10 minutes (the `drops` busy setting, run longer) | 4,096 (the cap) | 225 KB | 1.3 MB |
| **Busy room**: 50 members, each sends 1 command a second | 30,000 | 1.6 MB | 8.7 MB |
| **Big quiet room**: 1,000 members (the target of design 7.17), each has sent 256 commands or more since joining, little traffic now | 256,000 | 14 MB | 74 MB |

Each of these is written again by every commit: a command, a join, a deadline. The same bytes are read
back whenever the room activates.

**What this breaks.** A store that limits the size of one state refuses the save, and the room then commits
nothing at all: every command gets `not-committed`. Azure Table storage takes at most 1 MiB per entity, which
is about 19,000 ids, so the big quiet room cannot be saved there once about 75 members have each sent 256
commands. Azure Cosmos DB takes at most 2 MB per item, which the busy room nearly reaches.

**The guarantee is already inexact.** [The guarantees](../guarantees.md), [the protocol](../protocol.md),
section 6, and design 7.8 say "at least the last 256 per player, and everything from the last 10 minutes".
The 4,096 cap is in none of them. A player who sends more than 6.8 commands a second has fewer than
10 minutes remembered today. Whatever the owner decides, the text has to say what the code does.

## 3. How long a client retries an id

The window has to cover the longest time between a command's first send and its last retry, plus the time
a call can wait before the room runs it.

- **Both GrainWire clients** re-send a request that has no reply every `RetryInterval` (3 s), and after
  every reconnect, with the same id, until `RequestTimeout` (15 s). Then they report
  `OutcomeUnknown` and never send that id again. A per-call timeout can be longer, and has no upper limit.
- **`send()`** gets a new id on every call and is never retried. MQTT redelivers a QoS 1 publish only
  within one connection, since every connection starts clean (design 7.4).
- **A queued call.** The gateway calls the room once per request and answers `unavailable` when the call
  fails. Orleans gives up on a call after its response timeout (30 s by default) and, by default, drops
  a message that has expired before it runs.
- **Clients others write** from `docs/protocol.md` may retry for as long as they like. The protocol only
  says a retry must reuse the id.

With the default clients, an id is never sent more than 15 s after it was first sent, and does not run
more than about 30 s after that. The 10-minute window is about 13 times that. The 256-id floor covers a
case no GrainWire client produces: a retry many minutes later of a command from a player who sends rarely.
[The chat sample's design](2026-11-19-chat-sample-design.md) relies on dedup only for the client's own
automatic retries.

## 4. Goals, non-goals, anti-goals

**Goals**

- Each commit writes a bounded amount for de-duplication, whatever the command rate and the number of
  members. The bound is small next to the rest of the record: a few KB, not hundreds.
- A retry from a GrainWire client never runs twice, as today.
- No change to the wire format, to either client or to the room API beyond the two options.

**Non-goals**

- Making the rest of the record smaller. Members and the history's open block are bounded already, by
  `MaxMembers` and by the size of a block.
- Changing the serializer. A host can give its provider Orleans' binary serializer today (the review's
  section 5). That makes every write smaller, but it does not stop the growth.
- Remembering rejected commands. Only successful ones are remembered, as today.

**Anti-goals**

- A retry answered `ok` for a command that never committed. A bound may make the room forget a command;
  it must never make it remember one that did not happen.
- A failure of the new storage that turns into an exception reaching the host, or that leaves the room
  unable to activate.
- A commit that has to read storage before it can decide. Reads happen when an activation's first command
  needs them, or when a retry needs an old result.

## 5. The options

### Option 1: seal older entries into blocks

The record keeps the newest entries of the room, up to one block. When the block is full it is written once
as a stored state of its own, as the history's blocks are (`RoomHistoryLog`, `HistoryBlockStores.cs`). The
record keeps an index of the sealed blocks. Blocks leave the index when they have aged out of the window, or
when there are too many. Section 7 has the design.

- **Per save:** the open block (at most 128 ids, about 3.5 KB on average and 7 KB at most, plus any handler
  results, at most 16 KiB) and the index (about 45 bytes per sealed block, at most 128 blocks, 5.8 KB). That
  is at most about 13 KB without results, whatever the rate and the number of members. One commit in 128
  also writes one block (7 KB plus results). Each block that ages out costs one read and one delete, after
  the commit has sent its events.
- **At activation:** nothing more is loaded with the record, which is smaller than today. An activation's
  first command reads every sealed block in the index, so that it knows every id the room remembers. That
  is up to 128 reads, 0.9 MB at most, or none for a room that has been quiet for 10 minutes. A retry of a
  sealed id that returned a result reads its block once more, for the result.
- **How it fails:** the failure cases of the history's blocks, all handled the same way (section 7.6). The
  new one is a block that cannot be read when the index is built: its ids are unknown, so commands are
  answered `unavailable` until it can be read. A block that storage has lost is logged and forgotten.
- **What it does to the guarantee:** every id from the last 10 minutes is remembered, up to 16,384 per room
  (128 full blocks). The per-player floor of 256 at any age goes: it would keep blocks forever. A player
  sending alone is remembered for longer than today (10 minutes at any rate below 27 a second, where today
  the cap bites at 6.8). A busy room as a whole is remembered for less (the busy room above: 5.5 minutes
  instead of 10). Both stay far above the 45 s a GrainWire client needs (section 3). It needs an issue.

### Option 2: shorten the window

`DedupWindow` goes from 10 minutes to 2 minutes, about four times what a GrainWire client needs.

- **Per save:** still the rate times the window per player. The busy sender drops to 3,000 ids (165 KB
  written, 0.9 MB allocated). The floor is not touched, so the busy room still holds 256 per player
  (12,800 ids, 700 KB) and the big quiet room still holds 14 MB. Shrinking the floor to 16 as well brings
  those to 6,000 ids (330 KB) and 16,000 ids (880 KB). That is still not bounded: it grows with the rate
  up to the gateway's rate limit (20 commands a second per connection) and with the members up to
  `MaxMembers`.
- **At activation:** nothing new.
- **How it fails:** nothing new. A retry later than 2 minutes runs twice. No GrainWire client sends one
  unless an app gives a request a timeout over 2 minutes.
- **What it does to the guarantee:** "10 minutes" becomes "2 minutes", and the floor shrinks if it is part
  of the change. It needs an issue. It does not meet the goal on its own.

### Option 3: keep it

- **Per save:** 55 bytes and 0.3 KB allocated per id, the table of section 2. It is bounded only by
  `MaxMembers` × 4,096 ids: 225 MB for a full room.
- **At activation:** the whole record, at the same size, is read and deserialized.
- **How it fails:** a room whose record grows past its store's limit for one state can commit nothing
  until members leave (section 2). Below that, the cost is CPU and I/O on every commit: at 25 commands a
  second the busy sender writes 5.6 MB a second to the store.
- **What it does to the guarantee:** nothing, but the text has to gain the 4,096 cap (section 2).

### Option 4: one cap for the whole room, all in the record

Not one of the three in the brief, but the simplest option that is bounded, so it is the one option 1 has
to beat. The per-player floor goes. The record keeps every id from the last 10 minutes, up to 2,048 per
room, oldest out first.

- **Per save:** at most 2,048 ids: 113 KB written and 0.6 MB allocated, whatever the rate and the members.
- **At activation:** nothing new.
- **How it fails:** nothing new.
- **What it does to the guarantee:** it becomes a count. At the busy sender's 25 commands a second, 2,048
  ids are 82 s; at 50 a second, 41 s, which is about what a GrainWire client needs. A busier room forgets
  ids that a client may still retry. It needs an issue.

### Side by side

Per save is the de-duplication part of the record only. The record of 50 members without it is 8.9 KB
written and 123 KB allocated.

| | 1: blocks | 2: 2-minute window | 3: keep | 4: room cap 2,048 |
|---|---|---|---|---|
| Busy sender, written / allocated per save | 9 KB / about 40 KB | 165 KB / 0.9 MB | 225 KB / 1.3 MB | 113 KB / 0.6 MB |
| Busy room | 9 KB / about 40 KB | 700 KB / 3.7 MB | 1.6 MB / 8.7 MB | 113 KB / 0.6 MB |
| Big quiet room | under 7 KB | 14 MB / 74 MB | 14 MB / 74 MB | under 113 KB |
| Bounded whatever the rate and the members | yes | no | no | yes |
| Extra storage calls | 1 write per 128 commands; 1 read and 1 delete per block aging out | none | none | none |
| At activation | up to 128 block reads at the first command | none | the whole record | none |
| How long a busy room is remembered | 10 min, or 16,384 ids | 2 min, at most 4,096 ids per player | 10 min, at most 4,096 ids per player | 10 min, or 2,048 ids |
| New way to fail | an unreadable block (`unavailable`); a lost block (forgotten) | none | records past a store's limit (already today) | none |
| Guarantee | changes; needs an issue | changes; needs an issue | unchanged, text corrected | changes; needs an issue |

The "about 40 KB" allocated for option 1 is an estimate: 64 open ids at 0.29 KB and 117 index entries at
about 0.15 KB. The build measures it (section 10).

## 6. Approaches considered inside option 1

| | Approach | Trade-offs |
|---|---|---|
| **A** | **One open block for the whole room, sealed by count or bytes; an index with a seal per block; the ids of the live blocks in memory, read at the activation's first command.** | Bounded record. Reuses the history's machinery and its failure handling. Costs reads once per activation. |
| B | One log per player, each with blocks of its own. | Keeps today's shape, but the index grows with the members, and a player who sends rarely holds a block open forever. |
| C | Find a sealed id by reading blocks on a miss. | No reads at activation. But every new command is a miss, and a miss has to read every block. |
| D | A Bloom filter of each block's ids in the index, so that a miss reads nothing. | No reads at activation, but the index grows by about 200 bytes per block, and a false positive costs a read. More code than A for a cost A pays once. |
| E | No seal per block: each block carries the seal of the one before, and the record only the newest seal. | A constant index. But one unreadable block makes every older one unverifiable. The index of A is 5.8 KB at most, so it is not worth it. |

Chosen: **A**.

## 7. Recommendation: option 1, with the per-player floor removed

Options 2 and 3 do not meet the goal. Option 4 meets it, but its bound is ten times option 1's per save, and
it covers less than a minute in a room busier than 50 commands a second. Option 1 writes a few KB per save
whatever happens, and remembers 10 minutes up to 27 commands a second, room-wide. It costs reads once per
activation, and code that already exists for the history.

### 7.1 The record

- `RoomRecord<TState>.Dedup` keeps its type, `Dictionary<string, DedupLog>`, but holds only the **open
  block**: the entries not yet sealed, at most 128 in the whole room, grouped by player as today.
- A new nullable field, `DedupBlocks`, holds the index of the sealed blocks: for each block its seal, the
  time of its newest entry, and how many entries and result bytes it holds, oldest first. Like the
  history's index it also holds `NextBlock` and `StoredFrom`. A room that has never sealed a block has
  none. These are compact lists, in the style of pull request 33, not an object per block.
- A sealed block, `DedupBlock`, is stored under `grainwire-dedup-{number}`, with the same grain id and
  provider as the record. It holds the incarnation, the seal, and the entries grouped by player, in the
  shape of `DedupLog`.

No version of GrainWire has been published, so no stored record has to be migrated. The change goes in
`CHANGELOG.md`.

### 7.2 Sealing

In `CommitAsync`, after the handler has succeeded and its id has been remembered, and before the record is
saved: when the open block holds 128 entries or 16 KiB of results, all of it is written as the next block,
and the index gains the block. This happens in the same place as the history's seal, and the same way. A
commit that fills both seals both, then saves the record once.

### 7.3 The ids in memory

The activation keeps a table of every id in the sealed blocks that the index names: for each player, each id,
the number of its block, and whether its command returned a result. It is built by the **first command of the activation**, before step 2. A
join, a sync or a renewal do not need it. It is not built while the record loads, because a failure there
would fail the activation. The build reads the blocks 8 at a time. That is allowed inside a grain turn,
since only I/O runs concurrently and the results are taken on the grain's scheduler. Blocks whose newest
entry is already past the window leave the index first, without being read; the next commit saves that,
and deletes them after it.

The table is kept in step afterwards. A seal adds the block's ids. A block that leaves the index takes its
ids out. After a failed save the room reloads, and the table drops the block that the reloaded index does
not name (the one `_unsavedSeal` records for the history). Its ids are back in the reloaded open block,
apart from the one of the command that failed.

Memory: about 130 bytes per id, 2.1 MB at the cap of 16,384. Today the same ids are held in the record,
4,096 per player, and the big quiet room holds 256,000 of them.

### 7.4 Step 2: is this a retry?

1. The open block, as today.
2. Otherwise the table: an id that is not there was never run, so the command runs.
3. An id that is there is a retry. If its command returned no result, the reply is `ok` with no data,
   and nothing is read. If it returned a result, the room reads the block, keeping the last one it read,
   as the history does, and answers `ok` with that result. If the read fails, the answer is
   `unavailable`: the outcome is not lost, and the client retries.

### 7.5 Trimming and deletes

At each seal, blocks leave the index oldest first while their newest entry is older than `DedupWindow`, or
while there are more than 128 of them. A block leaves only when all of its entries have aged out, so an
id is remembered for at least the window, unless the cap pushes its block out. Blocks that left are deleted
after the commit has sent its events, at most 16 per commit, through `StoredFrom`, exactly as
`RoomHistoryLog.DeleteDroppedAsync` does. A player who is removed leaves the open block, as today. Their
entries in sealed blocks stay until they age out: a player who leaves and joins again within the window
still gets their earlier commands' outcomes, which is right.

### 7.6 How it fails

| Case | What happens |
|---|---|
| The block cannot be written | The entries stay in the open block and the commit goes on. The next commit tries the seal again. A failed seal is housekeeping, and must not fail a room that keeps no events. While storage keeps refusing, the open block grows to at most 4 blocks' worth (512 entries, 28 KB). Past that, the command fails with `not-committed`, as a failed history seal does. |
| The block was written, then the record's save failed | As for the history (`DiscardSealAsync`): the room reloads. If the reloaded index names the block, the save happened after all and the block stays. If it does not, the block is deleted. If the record cannot be read, the block is left alone and the activation ends. A block that is left behind is written over by the next seal of the same number, which reads it first to learn its version (`StoredHistoryBlocks.WriteAsync`). |
| The save reported a failure but happened | The reloaded record names the block, so it stays. The reply was `not-committed`, but the command is remembered, so its retry gets `ok`. That is the outcome the retry exists for. |
| A block cannot be read while the table is built | The command gets `unavailable` and nothing runs. The next command tries the build again. While it fails, the room takes no commands, which is what a room does today whose record cannot be read. |
| A block is missing, or is not the one the index names (another incarnation, another seal, another count) | Logged as an error, and treated as empty: its ids are forgotten, and a retry of one would run again. Only a store that has lost data, or a second activation of the room writing over the block, gets here. The seal makes sure a block another activation wrote is never read as this room's, so a command that never committed is never answered `ok`. |
| A delete fails | The block stays reachable through `StoredFrom` and is tried again at the next commit. |
| The room closes | The record is cleared first, as today. Then every block from `StoredFrom` up to and including `NextBlock` is deleted, the last one in case a failed save left it behind (`DeleteAllAsync`). A failed delete is logged. |
| The room is created again under the same id | A new incarnation, an empty index, and block numbers that start over. A block left by the earlier room names the earlier incarnation and seal, so it is never read. A new seal writes over it. |

### 7.7 Rooms without storage

An in-memory room uses the same log over the in-memory block store (`MemoryHistoryBlocks`). It saves
nothing, but its memory is bounded the same way and its guarantee reads the same.

### 7.8 The options

- `DedupWindow` stays at 10 minutes.
- `DedupCapacity` changes meaning: from the newest ids kept per player at any age (256) to the most ids
  the room remembers in all, 16,384. A block holds 128 ids, so the index holds at most
  `DedupCapacity / 128` blocks. Nothing is published yet, so the name can be kept. Renaming it is a
  question for the owner (section 12).
- The block's 128 ids and 16 KiB stay internal constants, as the history's 64 events and 16 KiB do. 128
  makes the open block's average and the index's maximum about equal at the default cap, which gives the
  smallest record.

### 7.9 What it shares with the history

`IHistoryBlockStore`, its two implementations, the seal and discard of `RoomHistoryLog`, its deletes
through `StoredFrom` and its delete of everything at close are what option 1 needs. The build makes them
generic over the block type and the name of its stored state, so that both logs use one piece of code.
The history behaves as before. The test of message retention 5.5 covers this.

## 8. The guarantee

Today, in [the guarantees](../guarantees.md):

> **A retry never runs twice.** The client re-sends a request that has no reply with the same command id.
> The room remembers the outcome of each command id (at least the last 256 per player, and everything from
> the last 10 minutes) and returns it instead of running the command again. In a persistent room this memory
> is saved with the room.

Proposed:

> **A retry never runs twice.** The client re-sends a request that has no reply with the same command id.
> The room remembers the outcome of every command id from the last 10 minutes, up to 16,384 in a room
> (fewer when its handlers return large results: 2 MiB of results in all), and returns it instead of running the command again. Both clients stop retrying when the request times out,
> 15 s by default, well inside that. In a persistent room this memory is saved with the room. If the room
> cannot read it back, the request gets `unavailable` and is not run.

What is weaker:

- a retry more than 10 minutes late, of one of a player's last 256 commands;
- a room that runs more than 16,384 commands in 10 minutes (27 a second), where no player alone reaches
  today's cap of 4,096;
- a block that storage has lost.

The first two are cases no GrainWire client produces with its default timeout.

What is stronger:

- a player who sends more than 6.8 commands a second, remembered for 10 minutes instead of until 4,096;
- a player who leaves and joins again;
- the text, which now states the cap that exists.

The same change goes into section 6 of the protocol and into design 7.8.

## 9. What changes where

| Where | Change |
|---|---|
| Design 7.8, step 2 | "if this command id was already processed for this player" also looks in the sealed blocks, read at the activation's first command; an unreadable block answers `unavailable`. |
| Design 7.8, step 5 | "write state + framework metadata + the dedup record" becomes the open block of the dedup log and its index, after sealing a full block. |
| Design 7.8, request contract | "Dedup records are kept per player for the last 256 command ids or 10 minutes, whichever is larger" becomes the text of section 8. |
| Design 7.10, "Durable" | Dedup records: the open block and the index in the record, sealed blocks as stored states of their own. |
| Design 7.16 | Dedup tests add the cases of this design's section 7.6. Failure test 2 ("success reply lost, request retried → applied exactly once") keeps passing, and gains a run where the command's id is in a sealed block. |
| Message retention 5.5 | The block store and its seal, discard and deletes are shared with the dedup log; the history's behaviour does not change. |
| `docs/guarantees.md` | Section 8. |
| `docs/protocol.md`, section 6 | The same text. The wire format and `docs/protocol-golden` do not change. |
| `docs/api-reference.md`, `docs/rooms.md` | `DedupCapacity` and `DedupWindow` in the options tables. |
| `docs/security.md` | The bound on what a room holds for de-duplication. |
| `CHANGELOG.md` | `GrainWire.Abstractions`: the new meaning and default of `DedupCapacity`, the stored record's new shape. |
| Both clients | Nothing. |

## 10. Tests and measurement

- **`CommandDedupTests`**: sealing at 128 entries and at 16 KiB of results; trimming by age and by the cap;
  a block leaves only when its newest entry has aged out.
- **`RoomCoreTests`, through the fake gateway**: a retry of a sealed id with and without a result; the same
  id from another player runs; a player removed and back within the window; the in-memory room's bound.
- **`RoomPersistenceTests`**: a retry after a restart finds an id in a sealed block; the index is built at
  the first command and not at a join; each row of section 7.6, with a storage provider that fails on cue
  (a refused block, a save that fails after the block, a save that reports failure but happened, an
  unreadable block, a missing block, a block of another incarnation, a failed delete, close);
  `A_remembered_command_id_adds_little_to_the_record_each_commit_writes` becomes a test that the record
  stays under a fixed size at any number of commands.
- **The failure tests of design 7.16** keep passing unchanged.
- **Measurement**, as AGENTS.md asks: the record measured as in section 3 of the review; `drops --members 50
  --rooms-per-player 1 --period-ms 40 --runs 3 --drop-fraction 0`, before and after, the older one first
  against itself, bytes with `--gc-adaptation-off`, CPU and latencies with the default collector. A run of
  at least 10 minutes, so that the window fills. And the time the first command after a reactivation
  takes, with a full index.

## 11. Left for later

- **The client says how old a retry is.** If a request carried the time since its first send, the room
  could tell a retry older than what it remembers from a new command, and refuse it (`unavailable`)
  instead of running it. Then no window could ever make a command run twice. It is a change to the wire
  format and to both clients, and option 1 does not need it.
- **The binary serializer** for hosts that do not need a readable record (the review's section 5).

## 12. Questions for the owner

Answered on 2026-12-16: option 1, with the per-player floor removed, and the design's answers to questions 2 to
4 (a cap of 16,384, the name `DedupCapacity` kept, a failed seal commits up to 4 blocks' worth).

1. **Which option?** The recommendation is option 1 with the per-player floor removed. The change to the
   guarantee is decided in [#36](https://github.com/mo-esmp/grainwire/issues/36) before anything is built.
2. **The cap.** 16,384 ids per room, which covers 10 minutes up to 27 commands a second room-wide, at a
   cost of at most 128 block reads when a room reactivates. Larger covers busier rooms and reads more.
3. **The option's name.** Keep `DedupCapacity` with its new meaning (per room), or rename it, since its
   meaning changes?
4. **A failed seal.** Commit anyway up to 4 blocks' worth (section 7.6), or fail the command at once, as the
   history does?

## 13. What was checked

- `CommandDedup`, `DedupLog` and `RoomRecord<TState>` on `fix/kept-room-allocations` (pull request 33), and
  `RoomGrain.Command`, `CommitAsync` and `ReloadAsync`, for what is remembered, when, and what a failed save
  does.
- `RoomHistoryLog` and `HistoryBlockStores.cs` on `main`, for the seal, the discard after a failed save, the
  deletes, close and incarnations that option 1 reuses.
- The retry rules of both clients (`client.ts` and `GrainWireClient.cs`: 3 s, 15 s, per-call timeouts with
  no upper limit, `send()` never retried) and the gateway's single call per request (`Gateway.CallAsync`).
- The per-id costs are those measured in [the review](../kept-room-allocations.md), section 3. The rows of
  section 2 other than the first, and every figure for options 1, 2 and 4, are worked out from them and not
  measured. The 1 MiB of Azure Table storage is from the review's section 5. The 2 MB item limit of Azure
  Cosmos DB and Orleans' 30 s response timeout are their documented defaults.

## 14. As built

The build follows sections 7 to 9, with these differences.

- **The index.** `DedupIndex` holds, per block, its seal, its count and the time of its newest command, in
  three lists, with `NextBlock` and `StoredFrom`. It does not hold the result bytes of 7.1: nothing reads them.
  Nor does it hold block numbers, since the blocks it names are the ones just below `NextBlock`.
- **`DedupLog.First` is gone.** The open block never forgets an id, so a log's results are keyed by the id's
  index in `CommandIds`.
- **When blocks leave the index.** At every commit that saves, not only at a seal (7.5). The first look of an
  activation leaves an aged-out block in the index and skips it, rather than dropping it then (7.3): a drop must
  be saved before its block is deleted, and that look is not part of a commit.
- **After a failed save.** The table of ids is dropped and read again at the next look from the reloaded index,
  rather than reconciled with it block by block (7.3). A failed save is rare, and the rebuild cannot disagree with
  the record.
- **When the table is built.** At the first command that has an id and is not found in the open block, not at
  every first command (7.3). A command without an id never needs it.
- **The cap.** `DedupCapacity` is rounded up to whole blocks of 128, and is at least one block. A block sealed after
  failed seals holds up to 512 ids, so a room can then remember somewhat more than the cap for a while.
- **Shared code (7.9).** `IBlockStore<TBlock>`, `MemoryBlocks<TBlock>`, `StoredBlocks<TBlock>` and
  `SealedBlocks<TBlock>` (the write before the save, the discard after a failed one, the deletes through
  `StoredFrom` and the delete of everything at close), in `Internal/BlockStores.cs`. `RoomHistoryLog` and
  `CommandDedupLog` both use them; the history's tests pass unchanged.
- **Measurement (section 10)** is not part of this change. The bound on what each commit writes is checked by
  `The_record_each_commit_writes_stays_small_however_many_commands_the_room_remembers`, in Orleans' default storage
  format; the benchmark runs before and after are left to a change of their own.
