# Why busy persistent rooms allocated megabytes per command

Date: 2026-12-16. Follows section 6 of [What a dropped connection costs today](drops-benchmark.md), which found that
rooms keeping their events made the silo allocate in proportion to what they hold: about 104 KB per command in
rooms of 2, 243 KB in rooms of 50, and 3.2 MB in rooms of 50 at 25 commands a second.

## 1. The result

**The cause is the de-duplication log in the room record, not the history.** A persistent room writes its whole
record on every commit. The record holds, for each player, every command id the room remembers so that a retry does
not run twice: at least the last 256, and everything from the last 10 minutes, up to 4,096
([guarantees](guarantees.md), "A retry never runs twice"). In `drops`, one member of each room sends 25 commands a
second, so its list grows by 1,500 in 60 s, and every save writes all of it again.

Orleans' storage providers write a state with `JsonGrainStorageSerializer` by default: Newtonsoft.Json, with a type
name and a reference id on every object. A remembered command was a `DedupEntry` object holding a `RoomReply`
object, so each one was about 245 bytes of JSON and cost about 3.4 KB allocated on every save. 750 of them, the
average over a busy run, are 2.6 MB a save.

The history is bounded in the record: the open block holds at most 64 events or 16 KB, and a sealed block is written
once. Kept events looked like the cause only because they grow with the same commands.

**The fix** (this change) stores each player's log as two lists, the ids and their times, and keeps a handler's
result only for commands that returned one, as a base64 string under the command's number in the log rather than
under its id. A remembered command costs about 55 bytes and 0.3 KB allocated a save, and a result about 16 bytes
more besides its own. In the busy setting (section 4) the silo now allocates 756 KB per command instead of 2.9 MB,
3.8 to 3.9 times less by the medians, uses about 1 core instead of 3, and processes every command inside the
window, which it did not before; the request to reply fell from 7.7 to 3.1 ms at p50 and from 96 to 19 ms at p99.

**What remains.** The record still grows with the log, now 4 to 12 times more slowly. The cap of 4,096 is per
player, and every save writes every player's log (section 3):

- one player at the cap makes every save write 225 KB and allocate 1.3 MB;
- five players at the cap make it write 1.1 MB, above what Azure Table storage takes in one entity;
- fifty make it write 10.8 MB;
- and since each player's newest 256 stay at any age, a room of 1,000 members who have each sent 256 commands writes
  14 MB on every save, however slowly they sent them.

Taking the old part of the log out of the record is in section 5; it needs the owner's decision.

## 2. The trace

`dotnet-trace collect --profile gc-verbose` on the silo for 20 s of busy (50, 1) at commit `84cb976`, the head of
`bench/drops-scenario`, whose GrainWire is the one `drops-benchmark.md` measured. Of the sampled allocations (by inclusive frame):

| Frame | Share |
|---|---:|
| `MemoryGrainStorage.WriteStateAsync` | 99.6 % |
| `JsonGrainStorageSerializer.Serialize` | 92.4 % |
| `JsonSerializerInternalWriter.SerializeDictionary` and, under it, `SerializeList` | 68.0 % |
| `ReflectionUtils.RemoveAssemblyDetails` (type names) | 16.5 % |
| `IMemoryStorageGrain.WriteStateAsync` (the copy of the serialized bytes into the storage grain) | 7.1 % |
| Everything under `RoomGrain<TState>` itself (the handler, stamping, fan-out) | under 0.5 % |

By type: `String` 36 %, `Char[]` 29 %, `Byte[]` 14 %, `StringBuilder` 12 %. The only dictionary of lists in
`RoomRecord<TState>` was `Dedup`, a `Dictionary<string, List<DedupEntry>>`.

## 3. The record, measured

The record serialized with the silo's own `IGrainStorageSerializer` (the `JsonGrainStorageSerializer` that
`AddMemoryGrainStorage` and Orleans' other providers use by default), with the bytes allocated by one save, 20 saves
each after a warm-up. The state is 256 characters, as in `drops`; the history's events carry 90 bytes, as a 64-character
`said` does; the command ids are 32-character GUIDs, as both clients make them.

With one player's log:

| Record | Before: written | Before: allocated | After: written | After: allocated |
|---|---:|---:|---:|---:|
| 2 members | 1.4 KB | 21 KB | 1.4 KB | 21 KB |
| 50 members | 9.0 KB | 124 KB | 8.9 KB | 123 KB |
| 50 members, history: 64 open events and 23 sealed blocks | 32.6 KB | 399 KB | 32.5 KB | 398 KB |
| 50 members, 256 remembered commands | 71.6 KB | 1,000 KB | 22.8 KB | 190 KB |
| 50 members, 750 remembered commands | 192.7 KB | 2,639 KB | 48.8 KB | 343 KB |
| 50 members, 1,500 remembered commands | 377.1 KB | 5,208 KB | 88.4 KB | 558 KB |
| 50 members, 4,096 remembered commands (the cap) | 1,015.8 KB | 13,780 KB | 225.3 KB | 1,296 KB |
| The end of a busy run: 50 members, 1,500 commands, 32 open events, 23 blocks | 391.2 KB | 5,372 KB | 102.4 KB | 730 KB |
| 50 members, 4,096 remembered commands, each with a result of 1 to 3 digits | | | 289.5 KB | 1,889 KB |

With the logs of several players, after the fix, measured to size the storage a room needs:

| Record | Written | Allocated |
|---|---:|---:|
| 50 members, 5 of them at the cap of 4,096 | 1,090.7 KB | 6,035 KB |
| 50 members, all 50 at the cap | 10,826.8 KB | 59,308 KB |
| 50 members, each with 256 remembered commands | 701.8 KB | 4,085 KB |
| 1,000 members, each with 256 remembered commands | 14,022.0 KB | 81,470 KB |

Two tests measure the record a room in the test cluster writes, in the same format, over 200 commands, and read the
command ids and results back from it. In `A_remembered_command_id_adds_little_to_the_record_each_commit_writes`, each
remembered command id added 298 bytes before the fix (its reply carried the room's incarnation too), and may add at
most 64. In `A_remembered_result_adds_little_more_than_itself_to_the_record_each_commit_writes`, a command with a
result may add at most 88 bytes. It added 155 when results were kept under their command id as `byte[]`, as the
first version of this change did: the id was written twice, and the serializer wraps every `byte[]` in an object with
a type name of 51 bytes.

## 4. Before and after: the busy setting

`drops --members 50 --rooms-per-player 1 --period-ms 40 --runs 3 --drop-fraction 0`: 2,000 players in 40 rooms of
50, one command per room every 40 ms, 60 s. With no drops, both runs of a pair are controls, so each set is 6 runs.
The base commit `84cb976` ran first against itself (two sets), then the fix (`0e8a330`), with the same benchmark
source. Bytes come from the runs with `--gc-adaptation-off`; CPU time and latencies from the runs with the default
collector, as AGENTS.md asks.

| Medians of 6 runs | Before (`84cb976`) | Before, again | After (`0e8a330`) |
|---|---:|---:|---:|
| Commands the rooms processed in the 60 s window, of 60,000 | 51,527 | 53,045 | 60,000 |
| Silo allocated, adaptation off | 145.3 GB | 152.9 GB | 44.3 GB |
| Silo allocated per command, adaptation off | 2,888 KB | 2,951 KB | 756 KB |
| Silo allocated per command, default collector | 3,259 KB | | 757 KB |
| Silo CPU time in the window, default collector | 180.9 s | | 64.1 s |
| Request to reply, p50 and p99, default collector | 7.7 and 96.2 ms | | 3.1 and 19.3 ms |

Every run, silo allocated per command (KB), in run order:

| Set | Runs |
|---|---|
| Before, adaptation off | 2,590, 2,875, 2,858, 2,900, 2,968, 2,924 |
| Before again, adaptation off | 2,954, 2,813, 2,938, 2,967, 2,948, 3,293 |
| After, adaptation off | 756, 756, 756, 756, 756, 756 |
| Before, default collector | 2,870, 2,973, 3,298, 3,295, 3,248, 3,271 |
| After, default collector | 757, 757, 757, 757, 757, 757 |

Reading it:

- **Before, the silo did not keep up.** In 11 of the 12 adaptation-off runs before the fix, the rooms processed 45,700
  to 53,200 of the 60,000 commands inside the window; the rest waited. The base against itself differs by 2 % in its
  median per command, and by up to 700 KB between runs, mostly with how many commands got through: a room that
  processed fewer had shorter lists.
- **After, every run processed every command**, and allocated 756 KB per command with no spread to speak of: by the
  medians, 2,888 / 756 = 3.8 and 2,951 / 756 = 3.9 times less. The silo's CPU time fell from about 3 cores to about
  1, and the request to reply from 7.7 ms to 3.1 ms at p50 and from 96 to 19 ms at p99.
- **The runs before that processed (nearly) every command** allocated more, since their lists were longer: the one
  adaptation-off run of the twelve that did (59,994 commands) 3,293 KB, and the four of the six default-collector
  runs that processed 59,000 or more 3,248 to 3,298 KB, the figure in `drops-benchmark.md`. That is a sample of one
  where bytes may be compared, so it is not a result; comparing the two versions at the same throughput would need
  repeated adaptation-off runs at a rate both sustain.
- **The 756 KB are mostly the rest of the record** (section 3): about 120 KB for 50 members and up to 280 KB for the
  history's open block and index, written again on every save, and about 0.3 KB for each command id, 750 of them on
  average over the minute. Those first two are bounded, by `MaxMembers` and by the size of a block.

## 5. What a real storage provider does, and what is left

**A real provider pays the same.** Orleans' Azure Table, Azure Blob, ADO.NET and Redis providers serialize
the state with the same `IGrainStorageSerializer` unless the host sets another, and write all of it on every
`WriteStateAsync`. The in-memory provider adds only a copy of the bytes (7 % above). A real provider adds the I/O: at
25 commands a second, a record of 390 KB is 10 MB a second to the database from one room, and a record near 1 MB is
above what some stores take in one write (Azure Table storage takes at most 1 MiB per entity). After the fix, with one
busy player, that is 100 KB per write at the end of a busy minute, and 225 KB at the cap. But the cap is per player:
with five players at it a write is 1.1 MB, already above that limit, and with fifty 10.8 MB (section 3).

A host can make every write smaller by giving its provider Orleans' binary `OrleansGrainStorageSerializer` as its
`GrainStorageSerializer`, at the cost of a state that is no longer readable JSON. That is the host's choice, and it does not change what grows.

**What is left.** The record still grows with the number of commands each player sent in the last 10 minutes, and
with the number of players, each of whom keeps their newest 256 at any age. Three ways to bound it, for the owner to
choose:

1. **Seal old entries into blocks**, as the history does: the record keeps the newest entries of each player, and
   older ones are written once into blocks of their own. A retry of an old command reads its block; a new command id
   is checked against an index the activation builds when it loads. Every save then writes a bounded record, whatever
   the rate. It is the history's machinery again, with its failure cases (a block stored by a commit whose record was
   not saved, and deletes), so it needs a design.
2. **Shorten the window.** A client retries a command for as long as its request timeout, 15 s in the chat sample.
   Remembering 10 minutes covers a client that comes back after a long drop with a command it never got a reply for.
   A shorter window is a change to [guarantees](guarantees.md), which needs an issue and the owner's decision.
3. **Leave it**, with the fix: about 55 bytes per command id written, 225 KB for each player at the cap.

[A design](specs/2026-12-16-bounded-command-dedup-amendment-design.md) (#35) weighs these, with a fourth: one cap for
the whole room.

## 6. The method

- **The machine.** Windows 11 (10.0.26300), 10 logical cores, 31 GB RAM, .NET 10.0.16, as for `drops-benchmark.md`.
- **The trace.** `dotnet-trace` 10.0.750501, `--profile gc-verbose`, attached to the silo of the first run of
  `drops --members 50 --rooms-per-player 1 --period-ms 40 --runs 1 --gc-adaptation-off --drop-fraction 0`, read with
  `Microsoft.Diagnostics.Tracing.TraceEvent` (the allocation-tick events, by type and by inclusive frame).
- **The record.** A console program that builds `RoomRecord<TState>` values as above and serializes each with the
  `IGrainStorageSerializer` of a silo configured with `AddMemoryGrainStorage`, measuring
  `GC.GetAllocatedBytesForCurrentThread()` around 20 saves after 3 warm-up saves: the figures before the fix at
  `84cb976`, those after it at this change's head.
- **The benchmark.** `GrainWire.Bench drops` from the `bench/drops-scenario` branch, at `84cb976` and at the fix on
  top of it (`0e8a330`), built in Release. The review changes after it (results under a number, trimming before
  adding) touch nothing the benchmark's room does but add one number to each log: its handler returns no result,
  and no log reaches the cap in 60 s. They ran from 11:05 to 11:43 on 2026-12-16 with nothing else heavy running on the
  machine. The sets ran in this order: before twice and after with `--gc-adaptation-off`, then before and after with
  the default collector. "Silo allocated per command" is the silo's bytes allocated in the window divided by the
  `Command` calls the rooms processed in it.
