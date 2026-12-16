# A bounded record for command de-duplication: amendment to the GrainWire design

Date: 2026-12-16
Status: built in pull request 37, option 1 as section 7 recommends. Section 14 says where the build differs.
Section 12 holds the questions and the owner's answers. Revised on 2026-12-16 after the owner's review of pull request 35:
results are kept apart from ids, ids in lists shared by the whole block, byte ceilings checked before an
entry is added, table changes applied after the save, reads backed off, an unknown block refused rather
than forgotten, deletes that do not strand the ones after them, and the guarantee's text says what the
caps cost. The owner answered all seven questions of section 12 on 2026-12-16: option 1, and this
design's proposals and recommendations for questions 2 to 7.
Issue: [#36](https://github.com/mo-esmp/grainwire/issues/36). Options 1, 2 and 4 change
[the guarantees](../guarantees.md) ("A retry never runs twice"), so none of them is built before the owner decides
there, as AGENTS.md asks.
Builds on: [Why busy persistent rooms allocated megabytes per command](../kept-room-allocations.md) (pull request
33, open at the time of writing; the per-id costs below are from its sections 1 and 3), and the history's sealed
blocks in [message retention](2026-11-30-message-retention-design.md), section 5.5.
Amends, if it is built: section 7.8 of [the GrainWire design](2026-11-15-grainwire-design.md) (step 2, step 5 and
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

- **Per save:** the open block of ids (at most 128 ids and 16 KiB of ids and player keys, in lists shared by
  the whole block, so a sender's key is written once), the open chunk of handler results (at most 16 KiB,
  only in rooms whose handlers return results) and the two indexes (about 45 bytes per sealed block or chunk,
  at most 128 of each, 5.8 KB each). That is about 13 KB for 32-character ids without results, 26 KB at most
  without results, and 57 KB at most with them, whatever the rate and the number of members (section 7.1).
  One commit in 128 also writes one block of ids; results are written in chunks of 16 KiB. Each block that
  ages out costs one delete, after the commit has sent its events.
- **At activation:** nothing more is loaded with the record, which is smaller than today. An activation's
  first command reads every sealed block of ids in the index, so that it knows every id the room remembers.
  That is up to 128 reads, about 0.9 MB for 32-character ids and 2.6 MB at most, or none for a room that has
  been quiet for 10 minutes. Results are not read then: a retry whose command returned one reads its chunk.
- **How it fails:** the failure cases of the history's blocks, all handled the same way (section 7.6). The
  new one is a block of ids that cannot be read, or that storage has lost: its ids are unknown, so commands
  are answered `unavailable` until it can be read or has aged out of the window.
- **What it does to the guarantee:** every id from the last 10 minutes is remembered, up to 16,384 per room
  (128 full blocks). The per-player floor of 256 at any age goes: it would keep blocks forever. A player
  sending alone is remembered for longer than today (10 minutes at any rate below 27 a second, where today
  the cap bites at 6.8). A busy room as a whole is remembered for less (the busy room above: 5.5 minutes
  instead of 10). Both stay far above the 45 s a GrainWire client needs (section 3). Results are kept for
  less, up to 2 MiB in a room: a retry whose result is no longer kept gets `unavailable` and is not run. It
  needs an issue.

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
| Busy sender, written / allocated per save | about 13 KB / about 40 KB | 165 KB / 0.9 MB | 225 KB / 1.3 MB | 113 KB / 0.6 MB |
| Busy room | about 14 KB / about 40 KB | 700 KB / 3.7 MB | 1.6 MB / 8.7 MB | 113 KB / 0.6 MB |
| Big quiet room | at most 26 KB | 14 MB / 74 MB | 14 MB / 74 MB | under 113 KB |
| Bounded whatever the rate and the members | yes | no | no | yes |
| Extra storage calls | 1 write per 128 commands, and per 16 KiB of results; 1 delete per block aging out | none | none | none |
| At activation | up to 128 block reads at the first command, ids only | none | the whole record | none |
| How long a busy room is remembered | 10 min, or 16,384 ids; results 10 min, or 2 MiB | 2 min, at most 4,096 ids per player | 10 min, at most 4,096 ids per player | 10 min, or 2,048 ids |
| New way to fail | an unreadable or lost block of ids (`unavailable` until it is read or ages out) | none | records past a store's limit (already today) | none |
| Guarantee | changes; needs an issue | changes; needs an issue | unchanged, text corrected | changes; needs an issue |

The figures for option 1 are estimates without results, worked out in section 7.1. The "about 40 KB"
allocated is 64 open ids at 0.29 KB and 117 index entries at about 0.15 KB. A room whose handlers return
results adds its open chunk, at most 16 KiB before base64. The build measures all of it, with one sender and
with many (section 10).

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

The log keeps two kinds of sealed state: **blocks of ids**, which say which commands the room has run, and
**chunks of results**, which hold what their handlers returned. They are sealed and dropped apart, so that a
large result never shortens how long an id is remembered, and so that an activation reads ids without
reading results.

- `RoomRecord<TState>.Dedup` holds the **open block of ids**: the entries not yet sealed, in lists shared by
  the whole block rather than a `DedupLog` per player. A table of the block's distinct player keys, and for
  each entry its id, the time it was handled, the ordinal of its player in that table, and where its result
  is: none, the number of the chunk that holds it, or "not kept" (section 7.2). Each sender's key is written
  once, whatever the number of senders.
- The record also holds the **open chunk of results**: the results not yet sealed, each with its player key
  and id, at most 16 KiB of results before base64.
- A new nullable field, `DedupBlocks`, holds the two indexes: for each sealed block of ids, and for each
  sealed chunk of results, its seal, the time of its newest entry and how many entries or bytes it holds,
  oldest first. Like the history's index, each also holds `NextBlock` and `StoredFrom`, and the short list of
  deletes still to retry (section 7.5). A room that has never sealed anything has none. These are compact
  lists, in the style of pull request 33, not an object per block.
- A sealed block of ids is stored under `grainwire-dedup-{number}`, a sealed chunk of results under
  `grainwire-dedup-results-{number}`, with the same grain id and provider as the record. Each holds the
  incarnation, its seal, and its entries in the shape of the open one.

What a save carries for de-duplication, worked out from the costs measured on pull request 33 and in the
review of this design (127 ids of 32 characters from one sender add 7.2 KB to the record; from 127 senders
in a log per player, as today, 50.6 KB):

| | Without results | With results |
|---|---:|---:|
| 128 ids of 32 characters, one sender, full index | about 13 KB | about 41 KB |
| 128 ids of 32 characters, 50 senders with short keys, full index | about 14 KB | about 42 KB |
| At most: ids and keys filling the 16 KiB ceiling, full indexes | about 26 KB | about 57 KB |

The open block of ids has 16 KiB of ids and keys, about 3 KB of times and ordinals, and JSON's quotes. The
index is 5.8 KB. The open chunk of results is 16 KiB before base64, about 22 KB after, and the index of
chunks another 5.8 KB. The build measures these with one sender and with 128 (section 10). If the shared
lists do not bring the many-sender case near the single-sender one, the design is not done.

No version of GrainWire has been published, so no stored record has to be migrated. The change goes in
`CHANGELOG.md`.

### 7.2 Sealing

Both are checked **before** an entry is added, so neither ever passes its ceiling:

- **Ids.** If the new entry would take the open block past 128 entries or 16 KiB of ids and player keys, the
  open block is sealed first. A command id is at most 128 characters (`ClientMessage.MaxCommandIdLength`).
  An entry is never split, so a block holds at least one, whatever the length of its player's key.
- **Results.** If the new result would take the open chunk past 16 KiB, the open chunk is sealed first. A
  result larger than 16 KiB on its own is **not kept**: the entry marks it so, and a retry of that command
  gets `unavailable` and is not run (section 7.4). Its id is remembered like any other.

This happens in `CommitAsync`, after the handler has succeeded and before the record is saved, in the same
place as the history's seal, and the same way. A commit can seal a block of ids, a chunk of results and a
block of the history, then saves the record once.

### 7.3 The ids in memory

The activation keeps a table of every id in the sealed blocks that the index names: for each player, each
id, the number of its block, and where its result is. It is built by the **first command of the
activation**, before step 2. A join, a sync or a renewal do not need it. It is not built while the record
loads, because a failure there would fail the activation. Blocks whose newest entry is already past the
window leave the index first, without being read; the next commit saves that, and deletes them after it.

**Reading.** The build reads the blocks of ids 8 at a time, never the chunks of results. That is allowed
inside a grain turn, since only I/O runs concurrently and the results are taken on the grain's scheduler.
A block that has been read stays in the table, tied to its number and seal, so a build that failed part way
reads only the blocks it lacks the next time.

**Backing off.** After a read fails, the build is not tried again until a delay has passed: 1 s, doubling
after every failure up to 30 s, and back to none after a success. A command that arrives during the delay
gets `unavailable` without a read. So while one block stays unreadable, the room makes at most one read of
it per delay, however many commands arrive, and the blocks it has read are not read again.

**Keeping the table in step.** The table always describes the index of the **last record saved**. A seal
adds the block's ids, and a block that leaves the index takes its ids out, but neither is applied until
the record's save succeeds. After a failed save the room reloads. If the reloaded index is the new one (the
save happened after all), the pending change is applied; if it is the old one, it is dropped, and the table
still describes it: the ids of a block that trimming would have removed are still there, and the ids of the
block that was being sealed are back in the reloaded open block, apart from the one of the command that
failed.

Memory: about 130 bytes per id, 2.1 MB at the cap of 16,384. Today the same ids are held in the record,
4,096 per player, and the big quiet room holds 256,000 of them.

### 7.4 Step 2: is this a retry?

1. The open block, as today.
2. Otherwise the table. If the table is incomplete, because a block named by the index has not been read or
   is unknown (section 7.6), the answer is `unavailable` and nothing runs: the id could be in that block.
3. An id that is in neither was never run, so the command runs.
4. An id that is there is a retry. If its command returned no result, the reply is `ok` with no data, and
   nothing is read. If its result is in the open chunk, the reply is `ok` with it. If it is in a sealed
   chunk, the room reads the chunk, keeping the last one it read, as the history does, and answers `ok`
   with that result. If the read fails, or the chunk has left the index, or the result was not kept, the
   answer is `unavailable`: the command ran, so it must not run again, and its result cannot be returned.
   A GrainWire client retries until its request times out and then reports `OutcomeUnknown`.

### 7.5 Trimming and deletes

**Trimming.** At each seal, blocks of ids leave the index oldest first while their newest entry is older
than `DedupWindow`, or while there are more than 128 of them. A block leaves only when all of its entries
have aged out, so an id is remembered for at least the window, unless the cap pushes its block out (section
8 says what that costs). Chunks of results leave the same way, by age or past 128 chunks (2 MiB). A chunk
can leave before the blocks that name its results; a retry of one of those then gets `unavailable`.

**Players who leave.** A player who is removed keeps their entries in the open block until it is sealed,
like everyone else's. So a player who leaves and joins again within the window gets their earlier commands'
outcomes, whether or not the block holding them has been sealed yet.

**Deletes.** Blocks and chunks that left are deleted after the commit has sent its events, at most 16
delete calls per commit in all, through `StoredFrom`, as `RoomHistoryLog.DeleteDroppedAsync` does, with one
change: **a delete that fails no longer holds back the ones after it.** `StoredFrom` moves past it, and its
number goes into a list of deletes to retry, in the record, at most 16 long. Each commit retries that list
first, within the same 16 calls. When the list is full, the oldest is dropped, logged as an error and left in
storage; it names its incarnation and seal, so nothing ever reads it as live. So the numbers that may still
be stored are at most the 128 the index names, the 16 in the list, and `NextBlock`, however long a delete
keeps failing.

### 7.6 How it fails

| Case | What happens |
|---|---|
| A block or chunk cannot be written | Its entries stay open and the commit goes on. The next commit tries the seal again. A failed seal is housekeeping, and must not fail a room that keeps no events. While storage keeps refusing, the open block of ids grows to at most 4 blocks' worth (512 entries, 64 KiB of ids and keys) and the open chunk of results to at most 64 KiB before base64; the record then carries at most about 180 KB for de-duplication. A command that would pass either ceiling fails with `not-committed`, as a failed history seal does. When storage comes back, the backlog is sealed in order as blocks and chunks of the usual size, at most 4 of each per commit, and later commits seal the rest. |
| A block was written, then the record's save failed | As for the history (`DiscardSealAsync`): the room reloads. If the reloaded index names the block, the save happened after all and the block stays. If it does not, the block is deleted. If the record cannot be read, the block is left alone and the activation ends. A block that is left behind is written over by the next seal of the same number, which reads it first to learn its version (`StoredHistoryBlocks.WriteAsync`). The table follows the reloaded index (section 7.3). |
| The save reported a failure but happened | The reloaded record names the block, so it stays, and the table applies the seal. The reply was `not-committed`, but the command is remembered, so its retry gets `ok`. That is the outcome the retry exists for. |
| A block of ids cannot be read while the table is built | The command gets `unavailable` and nothing runs. The blocks already read are kept, and the build is tried again after the delay of section 7.3. While it fails, the room takes no commands, which is what a room does today whose record cannot be read. |
| A block of ids is missing, or is not the one the index names (another incarnation, another seal, another count) | Logged as an error. The block is **unknown**: any id could be in it, so every command is answered `unavailable` and nothing runs, until the block leaves the index by age, at most `DedupWindow` after its newest entry. Joins, syncs and events go on. Only a store that has lost data, or a second activation of the room writing over the block, gets here. The seal makes sure a block another activation wrote is never read as this room's. |
| A chunk of results is missing, or is not the one the index names | Logged as an error. Retries of the results it held get `unavailable` and do not run. New commands are not affected. |
| A delete fails | The number goes into the list of deletes to retry and later ones go on (section 7.5). |
| The room closes | The record is cleared first, as today. Then every number that may still be stored is deleted, 8 at a time: those from `StoredFrom` up to and including `NextBlock`, the last one in case a failed save left it behind (`DeleteAllAsync`), and those in the list of deletes to retry. That is at most 145 per log. A failed delete is logged, and the block is left in storage under its incarnation. |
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
- The block's 128 ids and 16 KiB of ids and keys, the chunk's 16 KiB of results, and the 128 chunks of
  results a room keeps stay internal constants, as the history's 64 events and 16 KiB do. 128 makes the
  open block's average and the index's maximum about equal at the default cap, which gives the smallest
  record.

### 7.9 What it shares with the history

`IHistoryBlockStore`, its two implementations, the seal and discard of `RoomHistoryLog`, its deletes
through `StoredFrom` and its delete of everything at close are what option 1 needs. The build makes them
generic over the block type and the name of its stored state, so that the history, the blocks of ids and
the chunks of results use one piece of code. The history behaves as before, with one exception: its deletes
gain the list of deletes to retry (section 7.5), so a delete that keeps failing no longer strands every
later block of kept events, and a close no longer walks a backlog of any length. The test of message
retention 5.5 covers the rest.

## 8. The guarantee

Today, in [the guarantees](../guarantees.md):

> **A retry never runs twice.** The client re-sends a request that has no reply with the same command id.
> The room remembers the outcome of each command id (at least the last 256 per player, and everything from
> the last 10 minutes) and returns it instead of running the command again. In a persistent room this memory
> is saved with the room.

Proposed:

> **A retry never runs twice.** The client re-sends a request that has no reply with the same command id.
> The room remembers every command id from the last 10 minutes, up to the newest 16,384 in a room, and
> the results its handlers returned, up to 2 MiB in a room. A retry of a command it remembers gets the
> first outcome instead of running again. If that result is no longer kept, or the room cannot read back
> what it remembers, the retry gets `unavailable` and is not run. Both clients stop retrying when the
> request times out, 15 s by default, well inside 10 minutes. A room that runs more than 16,384 commands
> while a request is still being retried (more than about 1,000 a second, for the default timeout) forgets
> the oldest of them, and a retry of one of those runs again. In a persistent room this memory is saved
> with the room.

What is weaker:

- a retry more than 10 minutes late, of one of a player's last 256 commands;
- a room that runs more than 16,384 commands in 10 minutes (27 a second), where no player alone reaches
  today's cap of 4,096; within a GrainWire client's 15 s, only above about 1,000 commands a second;
- **a result that is no longer kept.** Results leave after 2 MiB in a room, and one over 16 KiB is never
  kept. The command does not run again, but its retry gets `unavailable` until the client gives up and
  reports `OutcomeUnknown`, where today it would get the result. At the review's 50 commands a second,
  each returning 16 KiB, a result is kept for 2.56 s, less than a client's first retry at 3 s;
- a block of ids that storage has lost: the room answers every command `unavailable` until it ages out,
  at most 10 minutes.

The first two are cases no GrainWire client produces with its default timeout below 1,000 commands a
second.

What is stronger:

- a player who sends more than 6.8 commands a second, remembered for 10 minutes instead of until 4,096;
- a player who leaves and joins again, whether or not their commands have been sealed into a block;
- the text, which now states the caps that exist.

The same change goes into section 6 of the protocol and into design 7.8.

## 9. What changes where

| Where | Change |
|---|---|
| Design 7.8, step 2 | "if this command id was already processed for this player" also looks in the sealed blocks, read at the activation's first command. An unreadable or unknown block, and a result that is no longer kept, answer `unavailable`, and the command does not run. |
| Design 7.8, step 5 | "write state + framework metadata + the dedup record" becomes the open block of ids, the open chunk of results and their indexes, after sealing any that would pass their ceiling. |
| Design 7.8, request contract | "Dedup records are kept per player for the last 256 command ids or 10 minutes, whichever is larger" becomes the text of section 8. |
| Design 7.10, "Durable" | Dedup records: the open block and the index in the record, sealed blocks as stored states of their own. |
| Design 7.16 | Dedup tests add the cases of this design's section 7.6. Failure test 2 ("success reply lost, request retried → applied exactly once") keeps passing, and gains a run where the command's id is in a sealed block. |
| Message retention 5.5 | The block store and its seal, discard and deletes are shared with the dedup log. The history's behaviour does not change, except that a failed delete goes into the list of deletes to retry instead of stopping every later one (section 7.9). |
| `docs/guarantees.md` | Section 8. |
| `docs/protocol.md`, section 6 | The same text. The wire format and `docs/protocol-golden` do not change. |
| `docs/api-reference.md`, `docs/rooms.md` | `DedupCapacity` and `DedupWindow` in the options tables. |
| `docs/security.md` | The bound on what a room holds for de-duplication. |
| `CHANGELOG.md` | `GrainWire.Abstractions`: the new meaning and default of `DedupCapacity`, the stored record's new shape. |
| Both clients | Nothing. |

## 10. Tests and measurement

- **`CommandDedupTests`**: a block of ids seals before the entry that would pass 128 entries or 16 KiB of
  ids and keys; a chunk seals before the result that would pass 16 KiB, so two results of 15 KiB make two
  chunks; a result over 16 KiB is marked not kept; trimming by age and by the cap; a block leaves only when
  its newest entry has aged out; chunks leave apart from blocks.
- **`RoomCoreTests`, through the fake gateway**: a retry of a sealed id with and without a result; the same
  id from another player runs; the in-memory room's bound. **A lost reply across each boundary**: the
  retry of a command whose id is in the open block, in a sealed block, whose result is in a sealed chunk,
  whose chunk has left, and whose result was too large to keep. In every case the handler runs once; the
  last two answer `unavailable`. One of them at the review's rate: 50 commands a second each returning
  16 KiB, the reply of the first lost, its retry at 3 s. **Leaving and joining again**: a player removed
  and back within the window retries a command just before its block is sealed and just after, with the
  same outcome both times.
- **`RoomPersistenceTests`**: a retry after a restart finds an id in a sealed block; the index is built at
  the first command and not at a join; each row of section 7.6, with a storage provider that fails on cue
  and counts its calls:
  - a refused block, then storage back: the backlog is sealed as blocks of the usual size, and the record
    never passes its ceiling while it waits;
  - a save that fails after the block, and one that reports failure but happened;
  - **a failed save at the cap**: 128 sealed blocks, a commit that seals one more and trims the oldest, a
    save that fails, then a retry of an id from the oldest block, which must not run;
  - **a block that stays unreadable** while several commands arrive: every command answers `unavailable`,
    and the store sees at most one read of that block per delay, and no second read of the others;
  - a missing block and a block of another incarnation: neither a retry nor a new command runs until the
    block ages out;
  - **a delete that keeps failing** across many seals, then close: the commits go on deleting the blocks
    after it, and the close makes at most 145 delete calls per log;
  - close.

  `A_remembered_command_id_adds_little_to_the_record_each_commit_writes` becomes a test that the record
  stays under a fixed size at any number of commands, with one sender and with a new sender for every
  command.
- **The failure tests of design 7.16** keep passing unchanged.
- **Measurement**, as AGENTS.md asks:
  - the record's bytes written and allocated per save, measured as in section 3 of the review, with 1, 50
    and 128 senders, ids of 32 and of 128 characters, with and without results;
  - `drops --members 50 --rooms-per-player 1 --period-ms 40 --runs 3 --drop-fraction 0`, before and after,
    the older one first against itself, bytes with `--gc-adaptation-off`, CPU and latencies with the
    default collector, and a run with many senders as well as the busy single sender. A run of at least
    10 minutes, so that the window fills;
  - the first command after a reactivation with a full index: bytes read, bytes allocated and its latency,
    in a room whose handlers return no results and in one whose handlers return 16 KiB each.

## 11. Left for later

- **The client says how old a retry is.** If a request carried the time since its first send, the room
  could tell a retry older than what it remembers from a new command, and refuse it (`unavailable`)
  instead of running it. Then no window could ever make a command run twice. It is a change to the wire
  format and to both clients, and option 1 does not need it.
- **The binary serializer** for hosts that do not need a readable record (the review's section 5).

## 12. Questions for the owner

1. **Which option?** The recommendation is option 1 with the per-player floor removed. The change to the
   guarantee is decided in [#36](https://github.com/mo-esmp/grainwire/issues/36) before anything is built.
   **Decided (2026-12-16): option 1.** The guarantee's new text is in pull request 37, for the owner to
   accept with it.
2. **The cap.** 16,384 ids per room, which covers 10 minutes up to 27 commands a second room-wide, at a
   cost of at most 128 block reads when a room reactivates. Larger covers busier rooms and reads more.
   **Decided (2026-12-16): as proposed,** 16,384 ids per room.
3. **The option's name.** Keep `DedupCapacity` with its new meaning (per room), or rename it, since its
   meaning changes? **Decided (2026-12-16): the name is kept,** with its new per-room meaning.
4. **A failed seal.** Commit anyway up to 4 blocks' worth (section 7.6), or fail the command at once, as the
   history does? **Decided (2026-12-16): as proposed.** A failed seal keeps committing up to 4 blocks'
   worth, then the command fails with `not-committed`.
5. **The cap on ids within a retry.** A room that runs more than 16,384 commands while a request is still
   retried (above about 1,000 a second) can run a late retry twice. The recommendation is to say so in the
   guarantee (section 8). The other way is to refuse new commands with `unavailable` while the cap would
   push out a block younger than the clients' 15 s, which keeps the promise whole but limits such a room
   to about 1,000 commands a second.
   **Decided (2026-12-16): as recommended.** The cap is not enforced by refusing commands; the guarantee
   says what it costs.
6. **Results.** 2 MiB of results per room, and none over 16 KiB, or larger? A retry of a result no longer
   kept gets `unavailable` and ends as `OutcomeUnknown`. Larger keeps more results, and makes the open
   chunk in the record, and storage, bigger.
   **Decided (2026-12-16): as proposed,** 2 MiB of results per room, and none over 16 KiB.
7. **A lost block of ids.** Refuse every command for up to 10 minutes, as section 7.6 proposes, which keeps
   the promise; or log it and forget its ids, as the first draft did, which keeps the room available and
   lets a retry of one of them run again.
   **Decided (2026-12-16): as recommended.** A lost or mismatched block of ids refuses commands until it
   ages out.

## 13. What was checked

- `CommandDedup`, `DedupLog` and `RoomRecord<TState>` on `fix/kept-room-allocations` (pull request 33), and
  `RoomGrain.Command`, `CommitAsync` and `ReloadAsync`, for what is remembered, when, and what a failed save
  does.
- `RoomHistoryLog` and `HistoryBlockStores.cs` on `main`, for the seal, the discard after a failed save, the
  deletes, close and incarnations that option 1 reuses.
- The retry rules of both clients (`client.ts` and `GrainWireClient.cs`: 3 s, 15 s, per-call timeouts with
  no upper limit, `send()` never retried) and the gateway's single call per request (`Gateway.CallAsync`).
- The owner's review of pull request 35, which serialized a 127-member record with #33's code (one sender:
  7,201 bytes over an empty dedup dictionary; 50 senders: 24,048; 127 senders: 50,563), and
  `RoomHistoryLog.DeleteDroppedAsync` and `DeleteAllAsync` on `main`, for how a failed delete holds back the
  rest. The limit of 128 characters on a command id is `ClientMessage.MaxCommandIdLength`. Nothing in the
  room limits the size of a handler's result or the length of a player key today.
- The per-id costs are those measured in [the review](../kept-room-allocations.md), section 3. The rows of
  section 2 other than the first, and every figure for options 1, 2 and 4, are worked out from them and not
  measured. The 1 MiB of Azure Table storage is from the review's section 5. The 2 MB item limit of Azure
  Cosmos DB and Orleans' 30 s response timeout are their documented defaults.

## 14. As built

Pull request 37 builds sections 7.1 to 7.9, with the owner's answers to the questions of section 12. It differs from the text above in these points.

- **Where a result is.** An entry of a block of ids holds the result's *position* rather than the number of
  its chunk: results are numbered 1, 2, 3 and so on as they are kept, like the history's events, 0 means none
  and -1 not kept. A chunk holds a run of consecutive results, `First` and the results in base64, and the open
  chunk in the record holds the results alone, without the player key and id 7.1 gives them: the entry that
  points at a result says whose it is. `DedupIndex.ResultsFirst` is the position of the oldest result still
  indexed, so a result below it has left. This lets a backlog of results be cut into chunks of the usual size
  without rewriting the entries that point at them.
- **The size of a chunk** is counted as stored: each result in base64 with its quotes and separator, which
  is 7 bytes for a result of one byte. The ceiling is what one result of 16 KiB takes, 21,851 bytes, so a
  chunk holds that result or about 3,100 of one byte; counting the raw bytes let 16,384 one-byte results add
  115 KB to every save (review of #37). The open chunk's count is kept as results are added and sealed, and
  counted afresh once for a reloaded record.
- **The index of chunks** counts results, not bytes, and gives each chunk the time it was sealed as its
  newest time, since results carry no time of their own. A chunk can so outlive its newest result by up to
  the time it took to fill; the cap of 128 chunks still bounds it. The two indexes are `SealedIndex`, with
  seals, counts and newest times in three lists, `NextBlock`, `StoredFrom` and `RetryDeletes`; they hold no
  block numbers, since the blocks they name are the ones just below `NextBlock`.
- **The table** is a dictionary from player and id to the block number and the result's position, with the
  seal of each block read. An entry counts only while the index names its block with that seal, so the table
  can hold ids of a block that a commit trimmed and whose save then failed (7.3). After a save, the table
  takes the blocks the commit sealed and lets go of those below the saved index; after a failed save, it
  takes them only if the reloaded index names them. If the record cannot be read back either, the table is
  emptied and read again at the next look. Once a look finds every block of the index read, aged out or sealed
  here, the table is complete for that index, and a look scans no block until a reload; the blocks a saved
  commit seals keep it complete.
- **When the table is read.** At the first command that has an id and is not found in the open block, not
  at every first command (7.3): a command without an id never needs it. Each look checks every block whose
  newest entry is inside the window, so an aged-out block is skipped rather than read, and leaves the index
  at the next commit that saves; its delete must wait for that save.
- **What a look reads.** Blocks are read 8 at a time. Each one read is kept, even when another in its batch
  fails. A block that is missing, of another incarnation, of another seal or of another count is *unknown*:
  every look answers `unavailable` until it ages out, and it is not read again (7.6, question 7). A chunk is
  read only for a result in it, and the last one written or read is kept for the next retry; a chunk that is
  missing or not the one indexed is remembered as lost. The wait after a failed read starts from the room's
  clock when the failure comes back, not when the look began, so a slow store is not read again at once.
- **Deletes.** A commit makes at most 16 delete calls per log. The dedup log's two kinds share them: first
  the blocks and chunks that left and were not tried yet, then those to try again, and at each step each kind
  gets half of what is left, the other taking what it does not use. So the list never stops a block from being
  tried once, and deletes of ids that keep failing do not hold back the chunks of results (review of #37). A
  delete that fails in a commit is tried again at the next one. When the list is full, the oldest in it is logged as an error and given up; its block
  keeps its incarnation and seal, and nothing reads it. A delete reads the state first and clears only what is
  stored, so a close looks under the numbers from `StoredFrom` to `NextBlock` and those in the list, 8 at a
  time, and clears what it finds. The history's deletes are the same code, and its record gains
  `RetryDeletes`.
- **When the entry is added.** The command handler no longer adds its entry to the record; the commit does,
  after any seal it needs (7.2). A command that fails to commit therefore never touches the open block.
- **The cap.** A block of ids leaves when the newer blocks hold `DedupCapacity` ids without it, so the room
  keeps at least that many however full its blocks are. Blocks sealed by their characters hold fewer than 128:
  56 with keys of 256 characters and ids of 32, where a cap of `DedupCapacity` / 128 blocks kept 7,216 ids of
  16,384 (review of #37). The index also names at most `DedupCapacity` / 32 blocks, at least one: a block
  sealed by its characters holds at least 32 ids when each id and key come to at most 512 characters, and
  the gateway allows 384. With 512 blocks named, the indexes and the open block and chunk come to about
  75 KB per save at most.
- **The index** stays null until the first seal, and the first result position is 1 until then, so a room
  that never seals writes none and a commit before then makes none.
- **Measurement (section 10).** The record is measured in Orleans' default storage format by
  `What_the_record_carries_for_remembered_commands_stays_under_a_fixed_size_with_one_sender_or_many`: with ids
  of 32 characters, one sender stays under 9 KiB and 150 senders took at most 9,344 bytes, where a log per
  player took 50.6 KB for 127. `What_the_record_carries_for_remembered_results_stays_under_a_fixed_size`
  bounds the record with results at that plus the open chunk. The benchmark runs before and after, and the
  first command after a reactivation with a full index, are not part of this change.
