# Message retention: kept room events for clients that come back (design)

Date: 2026-11-30
Status: approved by the owner on 2026-11-30. Section 13 lists what the build changed.
Plan: [Message retention](../plans/2026-11-30-message-retention-plan.md)
Issue: [#11](https://github.com/mo-esmp/grainwire/issues/11)
Builds on: [the GrainWire design](2026-11-15-grainwire-design.md), [the wire protocol](../protocol.md),
[the guarantees](../guarantees.md)
Amends: sections 1, 3 and 7.6 of the GrainWire design, which say that events are not stored and that an
app that needs every message puts it in room state. Section 11 lists what changes there.

## 1. Intent

A room's events are steps towards its current state, and a client that was away gets the state
(a snapshot), not the steps. That is right for a game. In a messaging app (chat, notifications,
a feed) the events are the content: people read them later. Today each such app stores its
history itself, pages it in through its own API, and stitches it to the live stream, as
`samples/Chat` does.

With this work a room can **keep** events. A client that comes back gets the kept events it
missed, in order, then the snapshot, then the live stream, with no gap and no duplicate. It can
also page backwards through older kept events.

## 2. Goals

1. A handler keeps an event with one argument: `Broadcast("message", message, keep: true)`.
2. A client that rejoins or resyncs gets the kept events it missed, in order and once each,
   before the snapshot and before anything newer.
3. A client can page backwards through kept events, and the pages join the live stream with no
   gap and no duplicate.
4. When more was missed than one catch-up carries, or than is still kept, the client gets the
   snapshot as today and is told that there is a gap.
5. **A room that keeps nothing pays nothing**: no allocation, no stored byte, no byte on the
   wire, no extra storage write.
6. Kept events obey commit, then publish: an event of a command that was rejected, threw or
   could not be saved is never in history.
7. Both clients behave the same.

## 3. Non-goals

- **An unbounded log.** History is bounded by count, bytes and age, per room type.
- **A pluggable history store.** History is stored with the room (owner's decision). The store
  is an internal seam, so a public interface can be added later without a change on the wire.
- **Search**, read receipts, unread counts, and a per-member read position kept on the server.
- **History that outlives the room.** `CloseRoom` deletes it. An in-memory room's history ends
  with the room, which is when its last member is gone.
- **Moving `samples/Chat` onto retention** (owner's decision). It needs search and its own rule
  for who sees which message.
- **A rule for who may read which kept event beyond who it was addressed to** (section 5.3).
- MQTT retained messages, which keep one message per topic and are MqttWire's
  ([mo-esmp/mqttwire#37](https://github.com/mo-esmp/mqttwire/issues/37)).

## 4. Anti-goals (failures even if it works)

- A client reads from history an event of a command that the room rolled back.
- A client sees a kept event twice, or out of order, or a newer one before an older one.
- A member reads a kept event that was sent only to another member.
- A room that keeps nothing gets slower, larger in memory or larger in storage.
- A room that keeps events rewrites its whole history on every save.
- A queue, a page or a history without a bound.

## 5. Design

### 5.1 The history position `h`

`seq` cannot place an event in history. It counts per player, it restarts with every stream
epoch (each activation of the room), and it is not saved.

Each kept event gets a **history position** `h`: one counter per room, starting at 1, saved with
the room, never reused within a room incarnation (`ri`). A kept event has the same `h` for every
member, whether it arrives live, in a catch-up or in a page. `h` only grows, but a member does
not see every value: an event sent to someone else has an `h` too.

A client's place in history is `(ri, h)`. It needs no state on the server: the client says where
it is, and the room answers from there. Several tabs of one player each have their own place.

### 5.2 Keeping an event

```csharp
[OnMessage("send")]
public MessageDto Send(PlayerId player, SendRequest request)
{
    MessageDto message = new(player.Value, request.Text, Now);
    Broadcast("message", message, keep: true);   // kept
    Broadcast("typing-stopped", player.Value);    // not kept
    return message;
}
```

- `Broadcast(name, data, except, keep)` and `SendTo(player, name, data, keep)` get the new
  optional parameter `keep`, `false` by default. Nothing else in a room changes.
- History exists from the first kept event. There is no switch: a room that never passes
  `keep: true` has no history object, in memory or in storage.
- Framework events (`$presence`, `$closed`) are never kept. They describe the present.
- The event's position is assigned in `CommitAsync`, after the handler has succeeded and before
  the save, so a rejected or failed command leaves no hole and no entry.
- A kept event keeps the bytes the serializer produced. The same array is used for the
  delivery, so keeping costs no copy of the payload.

### 5.3 Who can read a kept event

A member can read a kept event when it was addressed to them: a `Broadcast` that did not
except them, or a `SendTo` to them. Each entry stores the `only` or `except` player id it was
sent with. Two consequences, both stated in the docs:

- A member who joins later can read public events kept before they joined. A room that must
  not allow that does not use history for those events. A hook for a finer rule is left out of
  this work (section 9).
- A `Broadcast(..., except: sender, keep: true)` is not in the sender's history. A chat that
  wants the sender's own messages in their pages broadcasts to everyone.

A player who was removed and joins again is a member again and reads by the same rule. That is
how a long absence works: the grace period runs out and the member is removed; when they come
back their client joins again (`OnJoin` runs, the others see them arrive) and sends its place, so
the catch-up holds what was kept while they were out. A long `GracePeriod` is not needed for
history, and would keep the room active for nothing.

### 5.4 Limits

`RoomOptions.History`, per room type:

| Option | Default | Meaning |
|---|---|---|
| `MaxEvents` | 1,000 | The newest this many kept events can be read. |
| `MaxBytes` | 1 MiB | Payload bytes kept. The oldest stored block goes when the total is above it. |
| `MaxAge` | none | A kept event older than this is not readable, and is deleted with its block. |

`MaxEvents` is exact. `MaxBytes` and deletion by `MaxAge` work block by block (5.5), so storage
can hold up to one block more than the limit; a read never returns an event past `MaxAge`.
Each of the three is checked when an event is kept; none needs a timer.

Fixed, not options:

| Bound | Value | At the bound |
|---|---|---|
| Events in one catch-up or page | 100 | The catch-up says `gap`; the page says `more`. |
| Payload bytes in one catch-up or page | 32 KiB (at least one event) | The same. |
| Stored blocks read for one request | 4 | The same. |

### 5.5 Storage

History is stored with the room, through the room type's own Orleans storage provider (owner's
decision). It has two parts.

**The open block is in the room record.** `RoomRecord<TState>` gets one nullable field,
`History`, with the head position, the position of the oldest readable event, the entries of the
open block, and an index of the sealed blocks (number, first position, count, bytes, time of the
newest entry). A command that keeps an event is saved by the same single write as today: the
record, now with one more entry in the open block. Because the entry and the state are in one
write, they commit together or not at all, with no second write to order against the first.

**A full block is sealed.** When the open block holds 64 events or 16 KiB of payload, it is
written once as a stored state of its own (`grainwire-history-{number}`, same grain id, same
provider), then the record is written with the block in its index and an empty open block. A
sealed block is never written again. So one command in 64 costs a second, bounded write, and no
command rewrites more than one block.

A block write can leave a block that no record names: the record write after it failed (the
record is reloaded and still holds the entries in its open block), or an earlier incarnation's
block outlived a failed delete. Storage providers refuse a write over a state they hold when the
writer has not read it. So when a block write is refused, the room reads the state under that
number, to learn its version, and writes again: one more read and write, only after a failure.
If the block still cannot be written, the command fails with `not-committed` like any failed
save, the record is reloaded, and the next command that keeps an event tries the seal again. A
room whose storage refuses blocks can commit nothing that keeps an event, as a room whose storage
refuses the record can commit nothing at all.

**Reading.** A catch-up after a short gap is answered from the open block, in memory, with no
I/O. A longer gap or a page reads sealed blocks from storage, newest first, at most 4 per
request. The room holds the last sealed block it read (one, at most 16 KiB of payload), so
paging through one block reads storage once.

**Trimming.** When a limit is passed the oldest sealed blocks leave the index in the same save.
Their stored states are deleted after the events of the operation have been sent; a block whose
delete failed stays on a list in the record and is tried again at the next trim. `CloseRoom`
deletes the record first, as today, then every block. A block left behind by a failed delete
names its incarnation, so a later room with the same id never reads it.

**In-memory rooms** (no storage provider) hold the same structure in memory: the record, and the
sealed blocks in a table of the activation. Their history is bounded by the same limits and ends
with the room.

**After a restart** nothing is loaded for history: the index and the open block came with the
record. Sealed blocks are read when a client asks for them.

What it costs a persistent room that keeps events: each save carries the open block, at most
16 KiB and half of that on average, and every 64th kept event costs one more write of one block.
What a room that keeps nothing pays: a null field in the record.

### 5.6 On the wire

A live kept event carries `h` beside `seq`:

```json
{"t":"message","room":"chat/general","ri":"c1a0","se":"7f30","seq":42,"h":1007,"d":{"text":"hi"}}
```

The gateway renders an event once per batch and adds each member's `seq`; `h` is the same for
every member, so it is rendered once.

A client says where it is in history with `h` on `sys/join` and `sys/sync`, together with `ri`:

```json
{"cmd":"…","ri":"c1a0","h":1004}
```

A snapshot of a room with history carries `h`, the head position at the moment of the snapshot.
When the request carried `h` for this incarnation, the snapshot also carries the catch-up:

```json
{"t":"$snapshot","room":"chat/general","ri":"c1a0","se":"9b21","at":0,"h":1010,"after":1004,
 "missed":[{"t":"message","h":1005,"d":{"text":"a"}},{"t":"message","h":1009,"d":{"text":"b"}}],
 "d":{…},"members":[…],"you":{…}}
```

| Field | Meaning |
|---|---|
| `h` | The newest history position at the snapshot. The next kept event has a higher one. Absent when the room has kept nothing. |
| `after` | The client's `h` that the catch-up was computed from. Present whenever the request carried `h` for this incarnation. |
| `missed` | The kept events addressed to this player with `after < h <= snapshot.h`, oldest first: at most the newest 100 and 32 KiB of them. Absent when there are none. |
| `gap` | `true` when kept events between `after` and the first of `missed` (or `h`, when `missed` is absent) may exist and are not in this snapshot: more were missed than a catch-up carries, or they are no longer kept. |

The catch-up travels inside the snapshot, not beside it, so the two arrive together or not at
all. A lost snapshot is recovered as today (the reply names it; sync), and the next one carries
the catch-up again. No new message can be lost on its own.

Paging backwards is a new framework request, `rooms/{type}/{id}/sys/history`:

```json
{"cmd":"…","ri":"c1a0","before":1005,"limit":50}
```

`before` is exclusive; without it the page ends at the head. `limit` is 1 to 100, 50 by default.
The reply is not part of the `seq` stream:

```json
{"t":"$reply","room":"chat/general","cmd":"…","status":"ok","code":"history","ri":"c1a0",
 "events":[{"t":"message","h":998,"d":{…}},{"t":"message","h":1001,"d":{…}}],"more":true}
```

`events` are oldest first. `more` is `true` when older kept events may still be readable. The
request is a read: it changes nothing, needs no de-duplication, and counts against the gateway's
command rate and pending-request limits like any request. It gets `not-member`, `stale-room`,
`room-not-found` and `not-joined` as a command does.

Fields a client does not know are ignored today by both clients, so an older client keeps
working against a room that keeps events; it gets no catch-up because it never sends `h`.

### 5.7 What the room does

- **Join and sync.** When the request carries `h` and its `ri` is the room's, the snapshot of
  the reply is built with the catch-up from that `h`. `in-sync` is decided as today, by the
  `seq` position alone: a client whose `seq` is current has missed no kept event addressed to
  it, since every such event advanced its `seq`.
- **Snapshots without a request** (a gateway's renewal attaches the connections of a room that
  restarted; a command is the first thing the room hears from a connection) carry `h` and no
  `after`: the room does not know where the client is.
- **`sys/history`** runs as a turn of the room like any call, checks the room, the incarnation
  and the membership, and reads. It does not attach the connection and starts no operation.
- A failed read of a sealed block never fails a join or a sync: the snapshot goes out with
  `gap`, and the failure is logged. A failed read fails a `sys/history` request with
  `unavailable`.

**A fault this work has to fix first.** The review of this design found a fault in today's
code that the catch-up would inherit. A member whose grace period ran out is removed, and their
`seq` counter with them. If they join again while the room is still active (others kept it so),
their new counter starts at 0 in the same stream epoch, and the snapshot of the join says
`at: 0`. Their client still holds its old position in that stream, and both clients ignore a
snapshot of the stream they follow that is older than their position (`protocol.md`, section 5,
rule 1), then drop the next events as duplicates until the new counter passes the old position.
With the default grace period of 30 s this is the ordinary way back into a busy room.

The fix is in the room, and one number: the room remembers the highest `seq` any removed member
had reached in this activation, and a new member's counter starts there. A returning player's
snapshot then has an `at` at or above anything their client holds, so it is applied; a player
who was never in the room starts at a number that is not 0, which the protocol allows (`at` is
whatever the snapshot says). No table of departed players is kept. The fix comes with a test in
the room and in each client, as AGENTS.md asks for a fault.

### 5.8 What a client does

Both clients, the same rules, added to section 5 of `protocol.md`:

1. **Remember the place.** Keep `h` per room: the `h` of the last kept event applied, or of the
   last snapshot applied, whichever is later. Send it, with `ri`, on every `sys/join` after the
   first and on every `sys/sync`.
2. **A snapshot with `after`.** Apply the events of `missed` whose `h` is above the client's
   place, in order, marked as replayed; then apply the snapshot; then set the place to the
   snapshot's `h`. The app sees the missed events, then the state now, then live events.
3. **A snapshot without `after`, of the incarnation the client follows, whose `h` is above the
   client's place.** The room did not know the client's place.
   - If the snapshot is of the stream the client follows and its `at` is the client's `seq`
     position, the client has every event addressed to it, so no kept event was missed: apply
     it and set the place to its `h`.
   - Otherwise (another stream epoch, or an `at` ahead of the client) kept events may have been
     missed. Hold the snapshot back, unapplied, and publish `sys/sync` with the position the
     client still has and its place. The room finds the client behind and answers `resynced`
     with a snapshot that has `after`; that one is applied and the held one is dropped. Until an
     answer comes the sync is repeated like any sync the client is waiting on.
   - If the answer is `in-sync`, the events in between arrived by themselves while the sync was
     on its way, and nothing was missed: set the place to the held snapshot's `h`, and apply the
     held snapshot if it is not older than the client's position.

   Only the last snapshot held back is kept. A snapshot that leaves no hole in `h` is applied
   as today.
4. **A live event with `h`.** Apply it in `seq` order as today and move the place to its `h`.
5. **`gap`.** Tell the app with the snapshot.
6. **The place is what the app was given.** The .NET client stops calling handlers when the app
   has fallen too far behind, and carries on from a fresh snapshot (`Room.cs`, "skipping"). A
   kept event whose handlers were skipped does not move the place, so the sync that asks for
   that snapshot carries the place from before the skipped events, and they arrive in its
   `missed`. The handler calls of `missed` count against `MaxPendingHandlerCalls` together
   with those of their snapshot: when they do not fit, the room stays skipping, the place stays
   where it was, and the next fresh snapshot brings them again. The queue takes any one message
   once it is empty, so this ends. The TypeScript client never skips.

App-facing API, the same in both clients:

| | TypeScript | .NET |
|---|---|---|
| A kept event's position | `meta.h` | `EventMeta.History` |
| The event came in a catch-up | `meta.replayed` | `EventMeta.Replayed` |
| Kept events may have been missed | `info.historyGap` in `onSnapshot` | `SnapshotInfo.HistoryGap` |
| Page backwards | `room.history({ before, limit })` | `room.GetHistoryAsync(limit, before, cancellationToken)` |

Replayed events go to the same `on(name)` handlers as live ones. A replayed event has no `seq`
(`meta.seq` is 0). A page is returned to the caller and is not dispatched to handlers.

`history()` without `before` pages back from the oldest kept event this client has given the
app in the stream it follows: the first call returns the events just before the join, and each
further call the page before that. So an app shows the recent past and loads more with the same
call, and nothing is returned twice. After a snapshot with `historyGap` the starting point moves
to the first event of that catch-up, because the events before it were not given.

### 5.9 The guarantees

`docs/guarantees.md` gains a fourth event guarantee and loses nothing:

> 4. **Kept events are caught up.** An event that a room keeps reaches every member it was
>    addressed to who is attached, or who comes back while it is still kept: in order, once,
>    and before any newer event. If more was missed than is kept, or than one catch-up carries,
>    the client is told (`historyGap`) and can page back.

Guarantee 3 stays, and its advice changes from "put it in room state" to "keep it". Under "What
GrainWire is not for", "A durable message log. Events are not stored." becomes "An unbounded
message log. A room keeps a bounded history; in a room without storage it ends with the room."
The row "The server crashes after saving a command but before sending its events" gains "kept
events arrive with the snapshot".

### 5.10 Security and limits

- A kept event is read only by a member it was addressed to (5.3). The room checks membership
  and incarnation on every `sys/history`, as on every command.
- Every bound is in 5.4. `docs/security.md` lists them with the other limits.
- `h`, `before` and `limit` from a client are numbers within range or the request is
  `bad-payload`. A place above the head is treated as the head.

## 6. Approaches considered

**Where history is stored**

| | Approach | Trade-offs |
|---|---|---|
| **A** | **With the room, in blocks.** The open block in the record, full blocks sealed as their own stored states. | No new dependency or public type. One write per command as today, a second for one command in 64. Old blocks cost no memory. History ends with the room. |
| B | A public `IRoomHistoryStore`, with A as its default. | An app can keep history in its own database. A public interface to freeze before anyone has used the feature, and a store outside the room's save cannot commit together with the room's state. |
| C | The whole history in the room record. | The least code. Every save rewrites all of it, so it suits a few dozen events only. |

Chosen: **A** (owner's decision). Its store is internal, behind one small interface, so B stays
possible.

**Which events are kept**

| | Approach | Trade-offs |
|---|---|---|
| **A** | **`keep: true` on the call.** | The handler decides, event by event. Nothing to configure. |
| B | Event names in `RoomOptions`. | Handlers unchanged, but what is kept becomes deployment configuration, apart from the code that relies on it. |
| C | Every app event of a room type. | No choice per event; typing notices are stored too. |

Chosen: **A** (owner's decision).

**How the catch-up reaches the client** (my call)

| | Approach | Trade-offs |
|---|---|---|
| **A** | **Inside the snapshot.** | One message, so no new way to lose a part. One page at most; a longer gap is flagged. |
| B | A `$history` message before the snapshot. | Smaller snapshots, but either message can be lost alone, and both clients need rules for each case. |
| C | The client pulls after the snapshot. | No change to snapshots, but the app gets the state now before the events that led to it, and live events must be held back meanwhile. |

Chosen: **A**. A client that was away for long gets the newest page and loads older ones on
demand, which is what a messaging app shows anyway.

## 7. Testing

- **Room pipeline, through the fake gateway** (`RoomHistoryTests`): positions are assigned in
  order at commit; a rejected, failed or unsaved command keeps nothing; catch-up on join and on
  sync; nothing replayed twice; a private event is not in another member's catch-up or page;
  `except` is honoured; `gap` when more than a page was missed and when events were trimmed;
  each of the three limits; paging to the end; a room that keeps nothing has a null `History`.
- **Persistence** (`RoomPersistenceTests`): history survives a restart; a failed save leaves
  history as it was; a block is sealed once and read back; trimming and `CloseRoom` delete
  blocks; a block left by an earlier incarnation is not read.
- **Wire format**: the new golden files (`event-kept.json`, `snapshot-missed.json`,
  `client-history.json`, `reply-history.json`), read by the server tests and by the tests of
  both clients.
- **Gateway, on a test cluster**: a client that reconnects gets the missed events inside its
  snapshot; `sys/history` end to end; a room that restarts while the client stays connected
  (snapshot without `after`, then sync).
- **Both clients**: the ordering rules of 5.8 in the engine tests, the API in the protocol
  tests, and one integration test each against the real gateway.
- The five failure tests of design 7.16 keep passing unchanged.

**Measuring "pays nothing".** The claim is checked in two ways. A test asserts that a room that
keeps nothing has no history object and that its events and snapshots are byte for byte what
they are today (the existing golden files do not change). And `bench/GrainWire.Bench`
`run --runs 3` is run before and after on the same machine in one session, as AGENTS.md asks;
the report goes in the pull request.

## 8. Decided by the owner

- Message retention is wanted, for messaging apps (GrainWire on MqttWire, section 9; issue #11).
- History is stored with the room, through its Orleans storage provider, in blocks (2026-11-30).
- A handler chooses what is kept, per call, with `keep: true` (2026-11-30).
- `samples/Chat` is not moved onto retention in this work (2026-11-30).
- A private event is kept for its player also while they are out of the room (2026-11-30, in the
  review of the pull request; section 13, item 14).
- `HistoryEvent.data` in the TypeScript client stays typed as `TData`, like the payload of an
  `on()` handler (2026-11-30, in the review of the pull request).
- A commit deletes at most 16 stored blocks that have left the index (2026-11-30, in the review
  of the pull request; section 13, item 15). A delete that fails no longer holds back the ones
  after it: its number goes on a list of at most 16 to retry, and past that the oldest is given
  up and logged (2026-12-16, [bounded command dedup](2026-12-16-bounded-command-dedup-amendment-design.md),
  section 7.5).

## 9. Proposed by Claude (owner to check)

1. The position `h`: per room, saved, separate from `seq` (5.1).
2. No server-side read position: the client says where it is (5.1).
3. A member reads what was addressed to them, including public events kept before they joined;
   no hook for a finer rule in this work (5.3). A hook can be added later without a change on
   the wire.
4. The limits and their defaults: 1,000 events, 1 MiB, no age limit; 100 events and 32 KiB per
   catch-up or page; blocks of 64 events or 16 KiB (5.4, 5.5).
5. The catch-up is inside the snapshot, is one page at most, and a longer gap is flagged rather
   than paged forward (5.6).
6. Replayed events go to the app's ordinary event handlers, before the snapshot (5.8).
7. A snapshot that would leave a hole in `h` is held back and the client syncs instead (5.8,
   rule 3).
8. `history()` without `before` continues from the oldest event the client has given (5.8).
9. The wording of the fourth guarantee and of the changed lines in `guarantees.md` (5.9).
10. An in-memory room's history ends with the room, and the docs say that history which
    outlives the people in a room needs a storage provider (5.5).
11. The fault of a removed member who joins again in the same activation is fixed in this work,
    by letting a new member's `seq` start where the highest removed member's ended (5.7). It
    is a fault of today's code and could be a pull request of its own; it is here because goal 2
    does not hold without it.
12. A long absence is a removal and a new join, not a long grace period (5.3).
13. A block that cannot be sealed fails the command with `not-committed` (5.5).

## 10. Left to the builder

- The names and layout of the internal types (the history part of the record, the block, the
  store interface and its two implementations).
- How the gateway renders `missed` and `events`.
- How the ordering engines hold the place, within the rules of 5.8.
- The test rooms, and which existing test files the new tests join.

## 11. What changes in the GrainWire design

- **Section 1**, product claim: "chat rooms whose history lives in room state" becomes "chat
  rooms, whose messages a room can keep", and "not a durable message log" becomes "not an
  unbounded message log".
- **Section 3**, non-goals: "Guaranteed delivery of every individual event, and durable
  unbounded message logs" keeps its first half for events that are not kept; "Apps that need
  history keep it in room state (bounded) or their own store" gains "or keep the events".
- **Section 7.6**, guarantee 3: the advice becomes "keep it (`keep: true`)", and the fourth
  guarantee of 5.9 is added.
- **Section 7.10**, durable data: the room's history is added to the list.

The GrainWire design itself is not edited; this document is the dated amendment that AGENTS.md
asks for.

## 12. What was checked

A builder check on 2026-11-30: a reviewer with no part in writing this read the draft against
the room pipeline, the gateway and both clients. It confirmed that the four paths that make a
snapshot (join, command, sync, renewal) are all covered, that no commit path keeps an event
without a save, that snapshots and pages fit the default size limits, and that both clients
ignore fields they do not know. Its four findings changed the draft:

1. A removed member who joins again in the same activation gets a snapshot that both clients
   ignore. This is a fault of today's code; 5.7 fixes it.
2. The .NET client's skipping would lose kept events. Rule 6 of 5.8 was added.
3. Rule 3 of 5.8 assumed that the sync after a held snapshot is always answered with a
   snapshot. It can be `in-sync`; the rule now says what the client does then, and no longer
   holds back a snapshot that cannot hide a missed event.
4. A stored block that no record names cannot simply be overwritten, because storage providers
   check versions. 5.5 now says how a block write is retried and what a failed one does.

## 13. What the build changed

Five things were settled while this was built, and a review of the finished branch changed six more
(items 6 to 11). Items 12 to 14 come from the review of the pull request,
and items 15 to 20 from the owner's review of it; where they differ from earlier items, they hold. Where they differ from sections 5.6 and 5.8, this
section holds, and `docs/protocol.md` says the same.

1. **`next` instead of `more` (amends 5.6).** A page of history says where the page before it
   ends: `"next": 998`, to be sent as `before`. Without `next` there is no older page. A page
   holds only events that were sent to the player, so it can be empty although older events
   remain (the blocks read held only events sent to others); `more` alone would have left such
   a client with no position to continue from. The clients' APIs still say `more`.
2. **A client whose place is 0 sends no `h` (amends 5.8, rule 1).** A client that has seen no
   kept event names no place on a rejoin or a sync, so that what it sends to a room that keeps
   nothing is byte for byte what it sent before (goal 5). The case this could miss, a client
   that joined before the room's first kept event and was away for it, is caught by rule 3: the
   snapshot it gets has an `h` above 0 and no `after`, so it is held back, and the sync that
   follows names the place, also when it is 0.
3. **A snapshot with `after` can tell of a gap the room did not name (amends 5.8, rule 2).**
   When `after` is above the client's place, the events between were not sent, and the client
   reports the gap itself. This happens when the answer was computed for an earlier question:
   the .NET client's place can go back when it drops handler calls (rule 6).
4. **A block can hold more than 64 events (amends 5.5).** A command that keeps more than a
   block's worth in one go commits in one save, so the whole open block is sealed as one block.
   Deleting a block reads it first, because storage providers check the version on a clear as
   on a write: a trimmed block costs a read and a clear.
5. **What a room that keeps nothing pays, measured (goal 5).** It stores nothing more, sends
   nothing more, and makes no extra storage call. In memory it is not quite nothing: the objects
   made for every request and delivery each grew by one reference or one number (the history
   position of a delivered event, the page of a reply, the catch-up of a snapshot, the history
   numbers of a client message). `bench/GrainWire.Bench run --runs 3` on 2026-11-30, on one
   machine in one session, `origin/main` twice and then this work: in "many small rooms" the
   gateways allocated 415.3 MB against 413.2 MB and 413.4 MB, which is 0.5% more and more than
   the 0.2 MB between the two baseline medians. A first version that added the fields one by
   one measured 418.9 MB; packing them behind single references took most of it back. Every
   other figure (latency at p50 and p95, CPU time, silo allocation, memory per room and per
   connection, the big room) is inside the spread of the two baseline sets. The runs used the
   default collector, so by the rule in AGENTS.md the allocation figure is an indication and
   not a comparison; the pull request has the tables.
6. **A new member's `seq` starts one above the highest removed member's (amends 5.7).** 5.7
   let it start at that number. A returning player's snapshot could then be at exactly the
   position their client held, and rule 3 of 5.8 takes such a snapshot for proof that nothing
   was missed. A client that had seen no kept event, and so named no place, lost what was kept
   while its player was out. One above, the snapshot is ahead of the client, is held back, and
   the sync that follows names the place.
7. **A sync that waits for a join (5.8, rule 3).** A snapshot can be held back in the middle of
   a join, before the join's reply. The gateway refuses a sync from a connection that has not
   joined, so both clients send that sync when the join is over, not at once.
8. **The newest sealed block is never dropped for bytes (amends 5.4).** With `MaxBytes` below
   the size of a block, or one event larger than it, every seal would have emptied the history.
9. **A stored block carries a seal (5.5).** A random number, held in the record's index too. A
   block under the right number with another seal was written by something else, for example
   an activation that should no longer exist, and is not read: its events were never committed
   by this room. Closing a room also deletes the number the next block would have had, where a
   block that no record names can be left.
10. **`in-sync` does not write off what the app is owed (5.8, rules 3 and 6).** In the .NET
    client a snapshot held back while kept events were skipped is dropped on `in-sync`, not
    applied; the snapshot the room then asks for with its place brings them. And a snapshot that
    could not be given to the app leaves a debt only when it replayed something or told of a gap.
11. **Known limit: a save that storage applied and reported as failed.** The room reloads, finds
    the kept event in its history, and has told the caller `not-committed`; the event is never
    sent live. A client that was attached throughout is in sync by `seq`, so it does not get it
    in a catch-up either, though `sys/history` returns it. The same holds today for the state
    change of such a command: the room cannot tell this from a save that failed. Telling them
    apart needs a version on the record, and is left for its own issue.
12. **A block whose record was not saved is deleted at once (5.5).** When the save of the record
    fails after a block was stored, the room deletes that block before it reloads. Item 9's
    delete at close cannot find a block left by the room's first commit that kept anything: the
    reloaded record has no history to find it by.
13. **A handler added late learns of the gap (5.8, rule 5).** `onSnapshot` calls a handler
    that is added after a snapshot at once with that snapshot. It now also says whether that
    snapshot told of a gap, in both clients.
14. **A private event is kept for its player also while they are out of the room (5.3).** A
    `SendTo` to a player who is not a member sends nothing, and with `keep: true` it is still
    kept for them: they read it when they join. This follows from 5.3 (a long absence is a
    removal and a new join, and the catch-up holds what was kept meanwhile) and is now said in
    the docs and pinned by a test. The reviewer of the pull request proposed not to keep such
    an event; that would lose a member's private kept events whenever they are away for longer
    than the grace period. The owner decided on 2026-11-30 that it stays as built.
15. **Blocks that left the index stay on record until they are deleted (amends 5.5 and item 4).**
    The record held a list of block numbers waiting for their delete, capped at 256; a limit
    that pushed more than that out at once (300 blocks past `MaxAge`, say) lost the rest without
    one failed delete. Block numbers are consecutive and blocks leave the index oldest first, so
    the record now holds one number, the oldest block that may still be stored. Everything from
    it up to the first block of the index waits for its delete, and the number moves up only
    when a delete has succeeded. A commit deletes at most 16 blocks, since each delete is a read
    and a clear in the room's turn; the rest follow with the next commits, and closing the room
    deletes them all.
16. **A block is deleted after a failed save only when the stored record does not name it
    (amends item 12).** Item 12 deleted the block before the reload. A provider can save the
    record and still report a failure; the stored record then names the block for every event in
    it, and the delete lost up to 64 committed events. The room now reloads first and compares
    the block's number and seal with the reloaded index. When the record cannot be reloaded
    either, nothing is known and the block is left alone.
17. **A catch-up and a page are cut to what the connection takes (amends 5.4 and 5.6).** A
    snapshot and a kept event can each fit a connection while the snapshot with that event in
    its catch-up does not. The connection was closed, and the join after the reconnect, from the
    same place, closed the next one. The gateway now leaves the oldest events of a catch-up out
    until the snapshot fits its `MaxOutgoingBytes`, and sets `gap`. It cuts a page of history
    the same way and sets `next` to the first event that is still in it; an event that can never
    fit is passed over. A client that announces a smaller Maximum Packet Size than the gateway's
    limit is known only to MqttWire, so a catch-up over that size still closes its connection.
18. **A page ends when its last slot is filled (amends 5.4).** The read went on to the next
    event for the reader before it stopped, which could cost the whole allowance of four block
    reads for a page that was already full. `next` then names the first position not looked at.
19. **The first block of a page is found by its position.** The read walked the index back from
    its end to the block that holds `before`; paging through a long history a block at a time
    was quadratic in the number of blocks, on the room's turn.
20. **Pages without a position take turns in a client (amends 5.8).** Two calls at once both
    read the starting point before either reply moved it, and returned the same page. In both
    clients such a call now waits for the one before it. A call that names `before` does not
    wait. A page that arrives after a snapshot set the starting point anew (a gap, another
    incarnation) is returned and does not move it.
