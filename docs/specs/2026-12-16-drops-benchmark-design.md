# The `drops` benchmark: what a dropped connection costs today

Date: 2026-12-16. Status: approved by the owner.

## 1. Why

[MQTT sessions](2026-12-15-mqtt-sessions-design.md) (PR #30) would let a client whose link drops
for a few seconds resume on the same gateway, with no detach, no presence change and no snapshot.
Its section 3 says what a drop costs today by reading the code: per room, a `Detach` and a `Join`
grain call, a `reconnecting` and an `online` presence event to every member, and a snapshot
rendered and sent. Nothing has measured it, and `bench/GrainWire.Bench run` keeps its players
connected. The owner decided to measure first (its question 1): this scenario is items 1 and 3 of
its section 8, and its numbers decide whether sessions are worth building.

## 2. Goals, non-goals, anti-goals

Goals:

- A new benchmark mode, `drops`, that measures per drop: grain calls to rooms by method,
  presence events delivered, snapshots and their bytes, the events a member missed while away,
  the CPU of the silo and of the gateways, the gateways' bytes allocated, the time a dropped
  player takes to be back in all its rooms, and the time to its first live event.
- A first pass over a smaller grid than section 8 asks for (section 5), with three runs of each
  setting, written up with the commit, the machine, the method and every number used.
- Item 3: `run --runs 3` at inbox QoS 0 and at QoS 1, written up in the same report. This needs no
  new code.

Non-goals:

- Sessions themselves, and section 8's items 2, 4, 5 and 6, which need them.
- Rooms of 1,000 members, 20 rooms per player and drops of 1 or 20 seconds. Whether to run them
  is the owner's call after reading the first pass's report. Today's figures cannot be "near" the
  bar of section 8 on their own, since that bar compares sessions with today.
- The real clients' timing (back-off, re-sent commands). The scenario measures the protocol's cost
  on the servers, as section 3 describes it.
- A drop that the gateway does not see, ended by a takeover. It costs the same or less: when the
  new join wins the race, nobody sees `reconnecting`.

Anti-goals:

- A per-drop figure that is really noise. A figure smaller than the spread between control runs
  is reported as such, not as a cost.
- Changes to the packages. Everything is in `bench/` and `tests/GrainWire.Bench.Tests`; the bench
  still names no type of the MQTT server, so that it builds against the last gateway on MQTTnet.

## 3. Approaches

- **A. Extend `BenchClient`** (chosen by the owner). The benchmark's own MQTTnet client learns to
  drop its link and come back; a call filter in the silo counts grain calls. It measures what the
  servers do, with no change to the packages.
- B. Drive the real `GrainWire.Client`. It measures what users get, but needs a new reference, a
  hook in the product to hold a link down for d seconds, and mixes the client's back-off into the
  timing.
- C. No new counters: infer the grain calls from what clients see. Cheaper, but it assumes what
  the scenario is there to confirm.

## 4. The design

### 4.1 Processes

As `run`: one silo and two gateways in separate processes, fresh for every run, and the load
generator. The silo gains one thing: an Orleans incoming grain call filter that counts calls to
`IRoomGrain` by method name (`Join`, `Detach`, `Command`, `Renew`, and the rest), without changing
them. It is exposed beside `/counters`, e.g. as `/grain-calls`, a map from method name to a count
that only grows; a phase's figure is the difference between two readings, as with
`ProcessCounters`.

### 4.2 Players and rooms

- `--players` connections (default 2,000), half on each gateway.
- Every player is in exactly `--rooms-per-player` (M) distinct rooms of `--members` (S) players,
  so there are players × M / S rooms. The two gateways each hold some members of every room of
  more than one member. The options must divide evenly, or the mode refuses them.
- Every room is created with a 256-byte snapshot, as in "many small rooms".
- The rooms keep their events (the owner's decision), as a chat room does, so that a rejoin costs
  what section 3 of the sessions design counts: a snapshot with a catch-up of up to 100 kept
  events (32 KiB). They are of a new room type, `bench-kept`, used by `drops` alone: a `say`
  command broadcasts "said" with `keep: true`. `BenchRoom` is unchanged, so `run` and its earlier
  figures are too. The default history options apply.
- The room traffic is fixed across a setting's paired runs, at a rate and a payload the report
  states (section 8 of the sessions design): each room gets one `say` command every
  `--period-ms`, with a 64-byte pad, sent by one of its members that is connected at that moment;
  a room with none connected skips its turn. Two cases:
  - **Quiet**: one command every 5 s per room. A 5 s drop misses about one event per room.
  - **Busy**: rooms of 50 only, 25 commands per second per room, so that a 5 s drop misses more
    than a catch-up carries (100 events) and the snapshot says there is a gap. If the control
    cannot keep that rate (its commands per second fall short of it by more than 5 %), the
    builder lowers it to what the machine sustains and the report says so.

### 4.3 The drop

- `--drop-fraction` of the players (default 0.1) drop once each, at a random time in the window
  between 5 s after the start and `--drop-seconds` + 10 s before the end of `--seconds` (default
  60).
- A drop aborts the link without a DISCONNECT packet: the gateway sees the socket end at once, as
  when a browser kills a suspended tab's WebSocket. How to abort is left to the builder (4.7); it
  must not be counted in `BenchClient.Dropped`, which counts connections the server ended.
- After `--drop-seconds` (default 5) the player reconnects to the same gateway with the same
  client id, Clean Start 1, subscribes to its inbox, and joins each of its rooms again with
  `create:false` and its place in the history (`h`: the history position of the last kept event
  it received in that room, live or in a catch-up), as section 5 of `docs/protocol.md` says a
  client does. It joins all its rooms at once, as both real clients do, and is back when every
  snapshot has arrived; `BenchClient`'s single snapshot wait becomes one per room. A drop whose
  rejoin fails is counted and reported, not retried.

### 4.4 The control

Each run measures the same setting twice, each time in fresh processes: once with drops and once
without (`--drop-fraction 0`). What the drops cost is the difference between the two, divided by
the number of drops in the run with drops. The counters of both are read over the same window
(the declared `--seconds`), as `ManySmallRooms` does.

### 4.5 What is reported

Per run, and as medians over `--runs` (default 3) with `FigureTable`:

- Drops made, rejoins that failed, connections the server ended.
- Grain calls to rooms per drop, by method; and the same divided by M, per room left.
- `$presence` events delivered per drop (`BenchClient.PresenceReceived` over the window); the
  control has none after its joins.
- Snapshots per drop and their bytes per drop: `BenchClient` counts every snapshot and its bytes,
  not only the last one's size.
- "said" events missed per drop, in two parts: those that came back in a snapshot's catch-up, and
  those lost (neither delivered live nor caught up), less the control's (expected 0). Both are
  what a session would park and send live instead.
- CPU per drop of the silo and of the two gateways together, in milliseconds, and the
  difference's size against the spread of the control runs' CPU.
- Rejoin time: from the start of the reconnect to the last snapshot of the player's rooms; p50,
  p95, p99 and max over all drops.
- Time to the first live event: when a dropped player's reconnect is accepted (its CONNACK), one
  connected member of each of its rooms, on the other gateway where there is one, sends a marked
  `say`. The time from the start of the reconnect to that marked event's arrival at the player,
  the latest over its rooms; p50, p95, p99 and max. The mark tells live traffic from what a
  catch-up replays, and the same measure applies unchanged once sessions exist. The control
  sends the same marked commands at the same moments, so that both runs carry the same traffic.
- The steady figures of the control as context: commands per second, request to reply and
  command to event latencies.

- Bytes allocated per drop by the gateways and the silo, from separate runs with
  `DOTNET_GCDynamicAdaptationMode=0` in the servers' environment, as AGENTS.md requires: the
  temporary allocations of a reconnect beside what stays. Latencies and CPU come only from the
  runs with the default collector.

### 4.6 The grid and the report

The first pass, at inbox QoS 0, drops of 5 s, 2,000 players and three runs of each, each run a
pair (with drops and the control):

| Members | Rooms per player | Rooms | Traffic |
|---|---|---|---|
| 2 | 1 | 1,000 | quiet |
| 2 | 5 | 5,000 | quiet |
| 50 | 1 | 40 | quiet and busy |
| 50 | 5 | 200 | quiet and busy |

That is 6 settings × 3 pairs = 36 runs for CPU and latencies, and the quiet settings again with
`DOTNET_GCDynamicAdaptationMode=0` for bytes allocated, 24 more: about 60 runs of 90 s or so,
some 90 minutes. A `--gc-adaptation-off` option (or similar) passes the variable to the server
processes, so one command line runs each half.

Then item 3: `run --runs 3 --inbox-qos 0` and `--inbox-qos 1`, with the same benchmark source.

The report is a new file, `docs/drops-benchmark.md`, linked from `docs/benchmarks.md` and from
section 8 of the sessions design: the commit measured, the machine, the method (this section,
4.4's control), the run counts, every run's figures and their medians. Its reading states what a
drop costs in absolute terms (grain calls and presence events per room left, snapshot bytes, the
silo's and the gateways' CPU per drop, also as a number of steady commands' worth of CPU) and
what a session would have removed of it; it does not judge the bar, which needs sessions to
measure.

### 4.7 Left to the builder

- How to abort the MQTTnet client's link without a DISCONNECT (for example, disposing the client
  without disconnecting, if MQTTnet 5.2 sends nothing then, or a WebSocket the bench owns), and
  checking once that the gateway does not receive a DISCONNECT.
- `BenchClient`'s shape for reconnecting: its MQTT client is `readonly` today; a new
  `IMqttClient` per connection with the same client id is fine.
- How the players are placed in rooms (any arrangement that meets 4.2), and the command loop.
- How `BenchClient` tracks `h` per room and counts the events of a catch-up.
- Option names beyond those above, the remarks at the top of `Program.cs`, and tests in
  `tests/GrainWire.Bench.Tests` for the parts that compute: the placement, the per-drop
  arithmetic against the control, and the option checks.
