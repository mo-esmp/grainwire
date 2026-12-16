# The `drops` benchmark (plan)

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or
> superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** a `drops` mode in `bench/GrainWire.Bench` that measures what a dropped connection costs today, and a first
pass of it written up in `docs/drops-benchmark.md`.

**Architecture:** the `run` topology (one silo, two gateways, fresh processes per run) with players in several rooms
of a new kept-events room type. A fraction of them abort their link, wait, reconnect with the same client id and
rejoin with their place in the history. Each setting runs as a pair, with drops and a control without, and the
per-drop cost is the pair's difference divided by the drops. A silo-side grain call filter counts room calls.

**Tech stack:** .NET 10, C# 14, Orleans 10, MQTTnet 5.2 (the bench's client), xUnit. No new package.

**Spec:** [docs/specs/2026-12-16-drops-benchmark-design.md](../specs/2026-12-16-drops-benchmark-design.md), approved
by the owner on 2026-12-16. Read it before any task; section numbers below are its own.

## Global Constraints

- Everything is in `bench/GrainWire.Bench` and `tests/GrainWire.Bench.Tests`. No change to `src/`, `clients/` or the
  packages; no new package reference.
- The bench names no type of the MQTT server (it also builds against the last gateway on MQTTnet).
- `BenchRoom`, `BenchMessage` and what `run`, `idle` and `floor-run` do are unchanged, figures included: the grain
  call filter is on only for `drops`.
- Defaults: `--players 2000`, `--members 2`, `--rooms-per-player 1`, `--drop-seconds 5`, `--drop-fraction 0.1`,
  `--seconds 60`, `--period-ms 5000`, `--runs 3`, inbox QoS 0, 64-byte pad, 256-byte snapshot blob.
- Drops happen in the window from `max(5 s, period + 1 s)` after the start to `seconds - drop-seconds - 10 s`.
- Style per AGENTS.md and `.editorconfig`: file-scoped namespaces, no `var`, target-typed `new`, braces always,
  `_`/`s_` fields, `sealed`, XML docs on public members, test names are sentences, every wait bounded.
- `dotnet build -c Release` with 0 warnings and `dotnet test tests/GrainWire.Bench.Tests -c Release` green before each
  commit. Commit messages: one imperative sentence ending in a period, no co-author line.

## Review Focus

1. **A snapshot's `missed` items carry their own `t` and `h`.** The inbox parser must read `t`, `h`, `ri`, `after`,
   `gap` at depth 1 only; a snapshot with `missed` must not be taken for a "said" event. (Task 3 test.)
2. **A player whose place is 0 at its drop** rejoins without `h` and gets no catch-up; its missed events would be
   counted as lost. The window start makes it rare; it is counted (`Rejoins without a place`, expected 0) rather
   than hidden. (Task 3 and Task 5.)
3. **An intentional abort counted as a server-ended connection.** `BenchClient.Dropped` must stay 0 in a quiet run.
   (Task 4 test.)
4. **The same event received live and in a catch-up** (a live event that arrives while the join is in flight) is one
   delivery, not two: kept events are de-duplicated by `(room, ri, h)`. (Task 3 test.)
5. **Options that do not divide** (`players × rooms-per-player` not a multiple of `members`, odd players, a window
   that is empty) are refused with a message, not run. (Task 1 test.)

---

### Task 1: Options, room placement and the drop schedule

**Files:**
- Create: `bench/GrainWire.Bench/DropsOptions.cs`, `bench/GrainWire.Bench/RoomPlacement.cs`,
  `bench/GrainWire.Bench/DropSchedule.cs`
- Test: `tests/GrainWire.Bench.Tests/DropsOptionsTests.cs`, `RoomPlacementTests.cs`, `DropScheduleTests.cs`

**Interfaces:**
- Produces:
  - `public sealed record DropsOptions(int Players = 2000, int Members = 2, int RoomsPerPlayer = 1, int DropSeconds = 5, double DropFraction = 0.1, int Seconds = 60, int PeriodMs = 5000, int Runs = 3, bool GcAdaptationOff = false, string? Out = null)`
    with `int Rooms` (players × M / S), `int Drops` (`(int)Math.Round(Players * DropFraction)`),
    `TimeSpan WindowStart`, `TimeSpan WindowEnd` (Global Constraints), `int Connections` (players + drops, for
    `PortBudget`), and `string? Problem()` in the style of `LoadOptions.Problem()`.
  - `public static class RoomPlacement` — `int[][] Place(int players, int members, int roomsPerPlayer)`: element
    `r` holds the player indices of room `r`. A player's gateway is `player % 2`.
  - `public static class DropSchedule` — `IReadOnlyList<PlannedDrop> Plan(int players, int drops, TimeSpan start, TimeSpan end, int seed)`
    and `public readonly record struct PlannedDrop(int Player, TimeSpan At)`, ordered by `At`.

- [ ] **Step 1: Write the failing tests**
  - `The_defaults_have_no_problem_and_make_1000_rooms_and_200_drops`
  - `Players_that_do_not_fill_whole_rooms_are_refused` (`Players 2000, Members 3` → `Problem()` not null)
  - `An_odd_number_of_players_is_refused`, `A_drop_fraction_outside_0_to_1_is_refused`,
    `A_run_too_short_for_its_drops_is_refused` (`Seconds 20, DropSeconds 5` → window empty → refused)
  - `The_window_starts_a_second_after_the_first_period_and_never_before_five_seconds` (`PeriodMs 5000` → 6 s;
    `PeriodMs 40` → 5 s)
  - `Every_player_is_in_exactly_M_rooms_and_every_room_has_S_distinct_members`, as a `[Theory]` over (2000, 2, 1),
    (2000, 2, 5), (2000, 50, 1), (2000, 50, 5)
  - `Every_room_has_members_on_both_gateways` for the same cases
  - `The_placement_is_the_same_every_time`
  - `A_schedule_drops_distinct_players_inside_the_window_in_time_order`
  - `The_same_seed_gives_the_same_schedule` (the control replays the drop run's mark moments from it)

- [ ] **Step 2: Run them and see them fail** — `dotnet test tests/GrainWire.Bench.Tests -c Release --filter "FullyQualifiedName~Drops|FullyQualifiedName~RoomPlacement|FullyQualifiedName~DropSchedule"`; expected: build errors for the missing types.

- [ ] **Step 3: Implement the three types.** Placement: layer `k` (0 ≤ k < M) cuts an ordering of the players into
  rooms of S; layer 0 is the identity, and layer `k` interleaves the even players rotated by `k` with the odd
  players rotated by `k × S / 2`, so that every room alternates gateways. Any arrangement that passes the tests will do.
  The schedule picks distinct players with `new Random(seed)` and spreads their times uniformly over the window.

- [ ] **Step 4: Run them and see them pass** — same command; expected: all pass.

- [ ] **Step 5: Commit** — `Add the drops benchmark's options, room placement and drop schedule.`

### Task 2: Counting grain calls in the silo

**Files:**
- Create: `bench/GrainWire.Bench/GrainCalls.cs`
- Modify: `bench/GrainWire.Bench/Program.cs` (`RunSilo`, the `silo` mode's arguments)
- Test: `tests/GrainWire.Bench.Tests/GrainCallsTests.cs`

**Interfaces:**
- Produces:
  - `public sealed class GrainCallCounter : IIncomingGrainCallFilter` — counts every call whose
    `context.InterfaceType == typeof(IRoomGrain)` by `context.MethodName`, then `await context.Invoke()`; exposes
    `IReadOnlyDictionary<string, long> Read()`.
  - `public sealed record GrainCalls(IReadOnlyDictionary<string, long> ByMethod)` with `long Total`,
    `long this[string method]` (0 when absent), `static GrainCalls operator -(GrainCalls after, GrainCalls before)`
    and `static Task<GrainCalls> ReadAsync(int port)` reading `GET /grain-calls`.
  - The `silo` mode takes `--count-grain-calls`. With it, `RunSilo` registers the counter as a singleton and with
    `silo.AddIncomingGrainCallFilter<GrainCallCounter>()`, and maps `/grain-calls`. Without it, nothing changes.
  - `RunSilo` also registers `ConfigureRoom("bench-kept", room => room.StorageProvider = "bench")` (the room type of
    Task 3).

- [ ] **Step 1: Write the failing tests** — `The_difference_of_two_readings_is_the_calls_between_them`
  (`{Join:5, Detach:2} - {Join:3}` → `Join 2, Detach 2, Total 4`), `A_method_never_called_counts_zero`,
  `Calls_to_other_grain_interfaces_are_not_counted` (a counter fed through a minimal hand-written fake
  `IIncomingGrainCallContext` whose `InterfaceType` is another interface).
- [ ] **Step 2: Run them and see them fail** (`--filter FullyQualifiedName~GrainCalls`).
- [ ] **Step 3: Implement**, with `ConcurrentDictionary<string, long>` and `AddOrUpdate`.
- [ ] **Step 4: Run them and see them pass.**
- [ ] **Step 5: Commit** — `Count the silo's room grain calls in the drops benchmark.`

### Task 3: The kept room and reading the inbox

**Files:**
- Create: `bench/GrainWire.Bench/KeptBenchRoom.cs`, `bench/GrainWire.Bench/InboxMessage.cs`
- Modify: `bench/GrainWire.Bench/BenchClient.cs` (the receive handler calls `InboxMessage.Parse`; behaviour for
  `bench` rooms unchanged)
- Test: `tests/GrainWire.Bench.Tests/InboxMessageTests.cs`, `DeliveryLedgerTests.cs` (one case added)

**Interfaces:**
- Produces:
  - `[RoomType("bench-kept")] public sealed class KeptBenchRoom : RoomGrain<BenchState>`: `OnCreate` as `BenchRoom`;
    `[OnMessage("say")] Say(PlayerId player, KeptMessage message)` broadcasts `"said"` with `keep: true`.
  - `public sealed record KeptMessage(long Ts, string? Pad, string? Mark)`; `Mark` is the dropped player's name or null.
  - `public readonly record struct InboxMessage(string? Type, string? Room, string? Command, bool Ok, long Ts, long Seq, string? Epoch, string? Ri, long H, long After, bool Gap, int MissedCount, IReadOnlyList<long> MissedH, string? Mark, bool MarkInMissed)`
    with `static InboxMessage Parse(ReadOnlySpan<byte> payload)`. `t`, `room`, `cmd`, `status`, `seq`, `se`, `ri`,
    `h`, `after`, `gap` are read at depth 1 only; `missed` items are counted and their `h` collected; a `mark` found
    in a live event's `d` or in a `missed` item's `d` is reported, with `MarkInMissed` saying which.
- Consumes: `DeliveryLedger.Observe(room, epoch, seq)`, used for kept events as `Observe(room, ri, h)`.

- [ ] **Step 1: Write the failing tests**, with payloads shaped like `docs/protocol-golden/snapshot-missed.json` and
  the "said" example of `docs/protocol.md` 4.1:
  - `A_snapshot_with_missed_events_stays_a_snapshot` (`Type == "$snapshot"`, `H == 1010`, `After == 1004`,
    `MissedCount == 2`, `MissedH == [1005, 1009]`, `Gap == true`)
  - `A_kept_event_carries_its_history_position_and_incarnation` (`Type == "said"`, `H == 1007`, `Ri == "c1a0"`, `Seq == 42`)
  - `A_mark_is_found_live_and_in_a_catch_up` (two payloads; `MarkInMissed` false then true)
  - `A_reply_reads_its_command_and_status` (`$reply`, `Ok`)
  - In `DeliveryLedgerTests`: `A_kept_event_seen_live_and_again_in_a_catch_up_counts_once`.
- [ ] **Step 2: Run them and see them fail.**
- [ ] **Step 3: Implement `InboxMessage.Parse` and `KeptBenchRoom`, and switch `BenchClient`'s handler to the parser**
  with no change in what it counts for `bench` rooms.
- [ ] **Step 4: Run all bench tests and see them pass.**
- [ ] **Step 5: Commit** — `Add the drops benchmark's kept room and an inbox parser that reads catch-ups.`

### Task 4: Dropping, reconnecting and rejoining in `BenchClient`

**Files:**
- Modify: `bench/GrainWire.Bench/BenchClient.cs`
- Test: `tests/GrainWire.Bench.Tests/BenchClientAbortTests.cs`

**Interfaces:**
- Consumes: `InboxMessage`, `KeptMessage`, `DeliveryLedger` (Task 3).
- Produces, on `BenchClient`:
  - The MQTT client is no longer `readonly`: one `IMqttClient` per connection, all with the same client id, Clean
    Start 1, the same handlers attached to each.
  - `Task AbortAsync()` — ends the link without a DISCONNECT and without counting in `Dropped`. First try: dispose
    the `IMqttClient` without `DisconnectAsync`. If Step 2's test shows MQTTnet 5.2 sends DISCONNECT then, close the
    transport underneath instead (the client's private channel adapter, found by type `IMqttChannelAdapter`, disposed),
    and say so in a comment.
  - `Task ReconnectAsync(string url)` — a new `IMqttClient`, connect, subscribe the inbox.
  - `Task JoinAsync(string room, bool create, int snapshotBytes)` keeps its signature; a join to a room this client
    has a place in (place above 0) sends `h` and `ri` (protocol 5.1 rule 2). Snapshot waits are per room
    (`ConcurrentDictionary<string, TaskCompletionSource>`), so joins to several rooms can run at once.
  - `Task<bool> SayKeptAsync(string room, string pad, string? mark)` — a `say` with a `KeptMessage` body.
  - Per room, the place: the `ri` and `h` of the last snapshot or the highest kept event received (rules 1, 3, 5);
    no rule 4 sync (a rejoin without a place is counted instead).
  - Per client: `long KeptDistinct` (kept events received, live or caught up, once each), `long CaughtUp` (of those,
    the ones that came in a `missed`), `int RejoinsWithoutPlace`, and `Task<MarkArrival> WaitForMarkAsync(string room, TimeSpan limit)` with
    `public readonly record struct MarkArrival(long Timestamp, bool CaughtUp, bool TimedOut)`: it completes when a
    kept event marked with this client's player arrives in that room, live or in a `missed`. The wait is registered
    before the marked commands are sent (call it before `ReconnectAsync`'s marks go out), so an early arrival is not lost.
  - Static totals over all clients: `SnapshotsReceived`, `SnapshotBytesReceived`, `SnapshotGaps`; `Dropped` unchanged.

- [ ] **Step 1: Write the failing test** `Aborting_a_link_sends_no_DISCONNECT`: a `TcpListener` on a free port
  accepts one connection, reads the CONNECT, writes an MQTT 5 CONNACK (`0x20 0x03 0x00 0x00 0x00`), then reads to the
  end of the stream; the test connects an MQTTnet client over TCP (`WithTcpServer`), calls the same abort routine
  `BenchClient.AbortAsync` uses (expose it as `internal static Task AbortLinkAsync(IMqttClient client)`, visible to the
  tests), and asserts that no packet after the CONNECT starts with `0xE0`. Every wait is bounded at 10 s.
- [ ] **Step 2: Run it.** If it fails with a DISCONNECT seen, apply the fallback of `AbortAsync` above and run it
  again until it passes.
- [ ] **Step 3: Implement the rest** (reconnect, per-room places and waits, kept counts, marks, totals).
- [ ] **Step 4: Run all bench tests and see them pass**; `dotnet build -c Release` with 0 warnings.
- [ ] **Step 5: Commit** — `Let the benchmark's client drop its link and rejoin its rooms from its place.`

### Task 5: The `drops` mode

**Files:**
- Create: `bench/GrainWire.Bench/DropsWorkload.cs`, `bench/GrainWire.Bench/DropCost.cs`
- Modify: `bench/GrainWire.Bench/Program.cs` (the `drops` mode, `Spawn` gains `bool gcAdaptationOff = false`
  which sets `DOTNET_GCDynamicAdaptationMode=0` in the child's environment, the remarks at the top)
- Test: `tests/GrainWire.Bench.Tests/DropCostTests.cs`

**Interfaces:**
- Consumes: everything above.
- Produces:
  - `public readonly record struct PairReading(int Drops, GrainCalls Calls, long Presence, long Snapshots, long SnapshotBytes, long CaughtUp, long Lost, ProcessCounters Silo, ProcessCounters Gateways)`
    — what one run of a pair measured over its window.
  - `public static class DropCost` — `IReadOnlyList<Figure> PerDrop(PairReading withDrops, PairReading control, int roomsPerPlayer)`:
    for each of grain calls by method (`Join`, `Detach`, `Sync`, `Renew`, the total), presence events, snapshots,
    snapshot bytes, caught-up events, lost events, silo and gateways CPU ms and bytes allocated: `(with − control) / drops`;
    grain calls and presence also divided by M, "per room left". With 0 drops it returns no figure.
  - `DropsWorkload.RunPairAsync(DropsOptions options, bool drops, IReadOnlyList<PlannedDrop> schedule, Action<string> line)`
    returning `IReadOnlyList<Figure>` for that run plus its `PairReading`. It spawns the silo with
    `--count-grain-calls` and two gateways (the GC variable on all three when `GcAdaptationOff`), places players with
    `RoomPlacement`, connects each to gateway `player % 2`, joins its rooms (the first member creates each, with a
    256-byte blob), starts one command loop per room at `PeriodMs` (sender: a connected member, round robin),
    executes the schedule, and reads `/counters` and `/grain-calls` at the start and at the declared end.
  - A drop: `AbortAsync`; wait `DropSeconds`; note the time; `ReconnectAsync` to the same gateway; at once, per room,
    one connected member on the other gateway (else any connected member) sends `SayKeptAsync(room, pad, mark: player)`;
    rejoin all rooms at once; record rejoin time (to the last snapshot) and mark time (to the last room's mark, live
    or caught up). The control does the same marked sends at the schedule's moments plus `DropSeconds`, with no
    abort and no rejoin.
  - Reported per pair and as medians over `--runs` with `FigureTable`: the figures of spec 4.5, the rejoin and mark
    times (p50, p95, p99, max), the share of marks that came in a catch-up, `Rejoins without a place`, rejoins
    failed, `Connections ended` (`BenchClient.Dropped`), and the control's commands per second and latencies. After
    all runs, the CPU noise line: the spread (max − min) of the control runs' silo CPU divided by the median drops,
    beside the median silo CPU per drop.
  - The mode: `drops [--players] [--members] [--rooms-per-player] [--drop-seconds] [--drop-fraction] [--seconds]
    [--period-ms] [--runs] [--gc-adaptation-off] [--out <file>]`; the report header names the machine (`Machine()`),
    the commit (`Code()`), the options and the GC mode.

- [ ] **Step 1: Write the failing tests** — `A_drops_cost_is_the_difference_from_the_control_divided_by_the_drops`
  (`with` Join 300, Detach 300, control Join 0, Detach 0, 100 drops, M 3 → `Join per drop 3`, `Join per room left 1`),
  `CPU_per_drop_subtracts_the_controls_CPU`, `A_run_without_drops_reports_no_per_drop_figure`.
- [ ] **Step 2: Run them and see them fail.**
- [ ] **Step 3: Implement `DropCost`, `DropsWorkload` and the mode.**
- [ ] **Step 4: Run the bench tests and see them pass**; `dotnet build -c Release` with 0 warnings.
- [ ] **Step 5: Smoke run** — `dotnet run -c Release --project bench/GrainWire.Bench -- drops --players 200 --members 2 --rooms-per-player 5 --seconds 40 --runs 1`.
  Expected, in the per-drop figures: `Join` and `Detach` per room left about 1 each; presence events per room left
  about 2 × (S − 1); snapshots per drop about 5; lost events 0 and caught-up events above 0; `Rejoins without a place`
  0; `Connections ended` 0; marks all arrived. Then the same with `--members 50 --players 200 --rooms-per-player 1`.
  A figure far off is a bug to find before Task 6, not a result.
- [ ] **Step 6: Commit** — `Add the drops mode to the benchmark.`

### Task 6: The first pass and the report

**Files:**
- Create: `docs/drops-benchmark.md`
- Modify: `docs/benchmarks.md` (a link to the new report)

- [ ] **Step 1: Run the grid of spec 4.6**, each with `--runs 3 --out <scratch>/<name>.md`, one at a time, nothing
  else heavy on the machine: (2, 1), (2, 5), (50, 1), (50, 5) at `--period-ms 5000`; (50, 1) and (50, 5) at
  `--period-ms 40`. If a busy control's commands per second fall more than 5 % short of 25 per room, rerun that
  setting at the highest period that holds and note it.
- [ ] **Step 2: The quiet settings again with `--gc-adaptation-off`**, for bytes allocated only.
- [ ] **Step 3: Item 3** — `run --runs 3 --inbox-qos 0` and `run --runs 3 --inbox-qos 1`, both `--only small`.
- [ ] **Step 4: Write `docs/drops-benchmark.md`**: the commit, the machine, the method (spec 4.4 and 4.5, the GC split),
  the run counts, every run's figures and the medians, the CPU noise against the per-drop CPU, the QoS 0 and 1 runs,
  and the reading of spec 4.6: absolute costs per drop and per room left, what a session would have removed, no
  judgement of the bar. Link it from `docs/benchmarks.md`.
- [ ] **Step 5: Commit** — `Measure what a dropped connection costs today.`

The link from section 8 of the sessions design lives on PR #30's branch, which another session owns; it is added
there, not here.
