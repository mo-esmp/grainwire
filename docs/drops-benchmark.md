# What a dropped connection costs today

Date: 2026-12-16. The first pass of [the `drops` benchmark](specs/2026-12-16-drops-benchmark-design.md), which
measures items 1 and 3 of section 8 of [the MQTT sessions design](specs/2026-12-15-mqtt-sessions-design.md). Its
numbers are what a session would be weighed against. This report states what a drop costs; it does not judge the
sessions design's bar, which needs sessions to measure.

## 1. The result

A player whose link fails for 5 seconds comes back to every one of its rooms with its place in their history, and
loses nothing it is owed while the room's catch-up holds what it missed. In each room it left, that costs:

- **Two grain calls:** a `Detach` when the gateway sees the link end, and a `Join` when the player comes back. Every
  setting, every run, exactly 1.00 of each per room left.
- **Two presence events to every other member:** 2.0 per room left in rooms of 2, 96.7 to 96.8 in rooms of 50.
- **One snapshot:** 0.8 KB in rooms of 2, 3.0 KB in quiet rooms of 50, and 9.4 to 15.6 KB in busy ones, which
  carry 52 to 100 missed events.
- **The events missed, sent again in the snapshot rather than live:** 1.6 to 12.8 per drop in quiet rooms, and about
  52 per room at 10 commands a second. At 25 commands a second, a drop misses about 127 events per room: the
  catch-up brings back 100, and **27.3 are lost**. The snapshot then reports a gap; the player can see it, but not
  get those events back.
- **Time:** the player is back in all its rooms 6 to 12 ms (p50) after it starts to reconnect in quiet rooms, and
  16 to 18 ms in busy ones. The first event sent after its reconnect reaches it 2 to 4 ms (p50) later than the same
  event reaches a player that never dropped, and 5 to 10 ms later in busy rooms.

CPU and bytes:

- **The gateways' CPU time** is the largest cost: 13 ms per drop in one room of 50 and 33 ms in five, against
  noise of 7 and 9 ms (32 ms against 12 ms in busy rooms, five per player). That is about 10 and 24 commands' worth of the gateways' CPU time in rooms of 50. In
  rooms of 2 it is about 10 ms, close to the noise.
- **The silo's CPU time** is lost in the noise in every setting: a few milliseconds at most.
- **Bytes allocated per drop** (collector's adaptation off): at the gateways 25 KB in rooms of 2 and 87 KB per room
  left in rooms of 50; at the silo nothing measurable in one room of 2, and 31 KB per room left in rooms of 50.

A session would remove the two grain calls, the presence events, the snapshot and the catch-up, and would send the
missed events live. In busy rooms it would also keep the 27 events a drop loses today, as far as its own queue
holds them. The reconnect itself would stay. Section 4 has the figures.

**A finding that is not about drops** (section 6). Persistent rooms allocate in the silo in proportion to the
commands they remember. That is about 104 KB per command in rooms of 2, 243 KB in rooms of 50, and about 3.2 MB in
rooms of 50 that have handled 1,500 commands. At 25 commands a second in 200 rooms, the machine could not keep up,
and that setting ran at 10 commands a second per room instead. The cause, found afterwards, is the command
deduplication log that every save rewrites, not the kept history ([#33](https://github.com/mo-esmp/grainwire/pull/33)).

## 2. What was measured

`drops` starts one Orleans silo and two standalone gateways in separate processes, as `run` does, and connects
2,000 players over MQTT 5 on WebSockets: even players to one gateway, odd ones to the other. The players form
rooms of S members, M rooms per player. Each room is a `bench-kept` room, whose events join its history
(`keep: true`), in Orleans in-memory storage. A member of each room, on the other gateway where there is one, sends
a 64-character command every `--period-ms`. Each run lasts 60 s.

**A drop.** 10 % of the players (200) drop once, at times spread over the run and the same in every pair. A drop
ends the player's link with no DISCONNECT, as a network that fails does. The benchmark's MQTTnet client is disposed
without disconnecting, and a test checks that the server receives no DISCONNECT. After 5 s the player reconnects
with the same client id and rejoins all its rooms at once. Each rejoin carries its place in the room's history (`ri`
and `h`, as [the protocol](protocol.md) section 5 says), so the snapshot carries what it missed.

**The mark.** When the reconnect is accepted, one connected member of each of the player's rooms sends a command
marked with that player's name. The time from the start of the reconnect to that event's arrival, the latest over
its rooms, is the time to the first live event. The mark also tells the two paths apart: it arrives live, or in the
snapshot's catch-up when the room committed it before the rejoin.

**The control.** Each pair is two runs in fresh processes: one with the drops, and a control with none. The
control's players send the same marked commands at the same moments. A drop's cost is the difference between the
two, over the same 60 s window, divided by the number of drops. The control's spread of CPU time and bytes across
the three pairs, divided by the drops, is the noise each per-drop figure is set against. A per-drop figure smaller
than that is reported as noise, not as a cost.

**Warm-up.** Both runs of a pair first drop and rejoin 10 players that the schedule does not drop, so neither run is
charged for compiling the reconnect path. Each of those players first sends one command to each of its rooms and
waits for it, so each rejoins with a place.

**Counting.** A call filter in the silo (`--count-grain-calls`) counts the calls to room grains by method. Each
client counts presence events, snapshots and their bytes, and the kept events it received. It counts each kept
event once, whether it came live, in a catch-up or both. An event a member was owed (it was a member when its
command committed) and never received is lost. The run reads the servers' CPU time and bytes allocated at the start
and the end of the window.

**Collector.** CPU time and latencies come from runs with the default collector. Bytes allocated come only from a
separate set of runs with `DOTNET_GCDynamicAdaptationMode=0` in the servers' environment (`--gc-adaptation-off`), as
AGENTS.md requires. Those runs were made for the quiet settings, as the design asks. The bytes the default runs
report are shown in section 8 for completeness, not read.

**The grid.** Inbox at QoS 0, drops of 5 s, 2,000 players, 3 pairs of each setting:

| Setting | Members | Rooms per player | Rooms | Command period | Commands a second |
|---|---:|---:|---:|---:|---:|
| Quiet (2, 1) | 2 | 1 | 1,000 | 5 s | 200 |
| Quiet (2, 5) | 2 | 5 | 5,000 | 5 s | 1,000 |
| Quiet (50, 1) | 50 | 1 | 40 | 5 s | 8 |
| Quiet (50, 5) | 50 | 5 | 200 | 5 s | 40 |
| Busy (50, 1) | 50 | 1 | 40 | 40 ms | 1,000 |
| Busy (50, 5) | 50 | 5 | 200 | 100 ms (see below) | 2,000 |

The "Commands per second" the runs report is a little higher than the last column: it includes the marked commands.

**Busy (50, 5)** was to run at 40 ms, 5,000 commands a second. The first pair stopped on a timeout after setup.
As the plan asks, it ran at the fastest rate that holds, judged by the commands the silo processed inside the
60 s window:

- At 50 ms, 4,000 a second, the rooms processed about 180,000 of 241,000 commands in the window, 25 % short. The
  rest drained after it, and the control's request to reply took 58 ms at p50. The benchmark's own "Commands per
  second" said 4,016 there, because it counts every command accepted, including those after the window.
- At 100 ms, 2,000 a second, every control processed 121,000 of 121,000 in the window.

So busy (50, 5) is at 100 ms. A drop there misses about 52 events per room, which the catch-up holds, so this
setting shows large catch-ups without losses, and busy (50, 1) shows the losses. The pairs at 50 ms and at 200 ms
are in section 8 as extras.

**The commit and the machine.** Commit `1988192` on `bench/drops-scenario` (GrainWire.Server 0.1.0-preview.1, on
MqttWire 0.1.0-preview.6). Windows 11 (10.0.26300), 10 logical cores, 31 GB RAM, .NET 10.0.16. The silo, both
gateways and the load generator ran on this machine, one setting at a time, with nothing else heavy running. The
whole grid ran from 08:47 to 09:58 on 2026-12-16.

## 3. Every setting's medians

Medians of the three pairs. A bracket holds the noise: the spread of the three controls divided by the drops.

| Per drop, median of 3 | Quiet (2, 1) | Quiet (2, 5) | Quiet (50, 1) | Quiet (50, 5) | Busy (50, 1) | Busy (50, 5) |
|---|---:|---:|---:|---:|---:|---:|
| Rooms left | 1 | 5 | 1 | 5 | 1 | 5 |
| `Join` calls | 1.00 | 5.00 | 1.00 | 5.00 | 1.00 | 5.00 |
| `Detach` calls | 1.00 | 5.00 | 1.00 | 5.00 | 1.00 | 5.00 |
| `Renew` calls | −0.49 | −2.47 | 0.00 | 0.00 | 0.00 | 0.00 |
| All grain calls | 1.48 | 7.41 | 2.00 | 10.00 | 2.00 | 10.00 |
| Presence events delivered | 2.0 | 9.9 | 96.8 | 483.6 | 96.8 | 483.8 |
| Snapshots | 1.00 | 5.00 | 1.00 | 5.00 | 1.00 | 5.00 |
| Snapshot KB | 0.8 | 4.1 | 3.0 | 15.3 | 15.6 | 46.8 |
| Events caught up | 1.6 | 8.9 | 2.2 | 12.8 | 100.0 | 258.5 |
| Events lost | 0.0 | 0.0 | 0.0 | 0.0 | 27.3 | 0.0 |
| Gateways CPU (ms) [noise] | 11.41 [3.20] | 2.11 [9.77] | 13.12 [6.88] | 33.05 [9.22] | 4.53 [2.73] | 32.03 [11.80] |
| Silo CPU (ms) [noise] | 0.23 [0.62] | −1.72 [9.69] | 2.58 [1.02] | −1.64 [5.00] | −1.80 [55.78] | −20.23 [22.34] |
| Gateways KB allocated, adaptation off [noise] | 25 [19] | 64 [7] | 87 [3] | 355 [3] | | |
| Silo KB allocated, adaptation off [noise] | 0 [1] | 25 [12] | 31 [4] | 154 [8] | | |

| Time, median of 3 (ms) | Quiet (2, 1) | Quiet (2, 5) | Quiet (50, 1) | Quiet (50, 5) | Busy (50, 1) | Busy (50, 5) |
|---|---:|---:|---:|---:|---:|---:|
| Back in all rooms, p50 / p95 | 6.1 / 12.0 | 9.2 / 18.5 | 7.4 / 12.2 | 11.8 / 19.4 | 18.4 / 63.1 | 15.8 / 107.7 |
| Back in all rooms, p99 / max | 15.4 / 17 | 25.3 / 28 | 16.9 / 19 | 29.0 / 30 | 102.3 / 118 | 177.1 / 210 |
| Marked event, p50 / p95 | 6.2 / 12.0 | 9.3 / 19.6 | 7.6 / 12.2 | 11.7 / 19.4 | 21.1 / 67.7 | 16.0 / 107.6 |
| Marked event in the control, p50 / p95 | 4.4 / 9.4 | 5.3 / 15.4 | 5.1 / 10.2 | 8.0 / 13.3 | 11.6 / 40.6 | 10.9 / 122.7 |
| Marks that came in a catch-up | 67.5 % | 78.8 % | 64.0 % | 90.5 % | 48.5 % | 75.1 % |

| Steady figures of the control, median of 3 | Quiet (2, 1) | Quiet (2, 5) | Quiet (50, 1) | Quiet (50, 5) | Busy (50, 1) | Busy (50, 5) |
|---|---:|---:|---:|---:|---:|---:|
| Commands per second | 203 | 1,017 | 11 | 57 | 1,003 | 2,017 |
| Request to reply, p50 / p99 (ms) | 3.8 / 12.7 | 4.5 / 20.1 | 4.4 / 11.9 | 5.6 / 15.0 | 12.0 / 92.4 | 8.4 / 191.1 |
| Command to event, p50 / p99 (ms) | 3.9 / 13.0 | 4.8 / 20.8 | 4.8 / 16.7 | 6.0 / 20.8 | 12.4 / 92.7 | 8.8 / 191.9 |
| Silo CPU over 60 s (s) | 9.06 | 18.38 | 3.34 | 6.02 | 180.59 | 168.78 |
| Gateways CPU over 60 s (s) | 13.03 | 22.53 | 8.14 | 16.22 | 81.75 | 135.02 |

Across every run (with drops and controls, 60 runs in all):

- **No rejoin failed, and none went without a place.** The server ended no connection, and no mark timed out.
- **Commands failed:** 1 in quiet (2, 5), 4 in busy (50, 1) and 1 in busy (50, 5) (median; 10, 0 and 1), each in a
  run with drops and none in the controls. Each
  is a command whose sender was chosen just before its own drop: its publish raced the abort, and the request went
  with the link. It is the benchmark's sender choice, not the server.
- **Marks not sent:** 2 per run in quiet (2, 1) and 15 in quiet (2, 5). In a room of 2 whose other member was away at
  the same moment, no one could send the mark, and none was waited for.

## 4. Reading it

**Grain calls.** Every room left costs exactly one `Detach` and one `Join`, and nothing else: no `Sync`, and no
command. In rooms of 2 the drop also saves half a `Renew` per room left. The gateway renews each room it serves
every 10 s, and while the player is away, its gateway serves no member of that room. The total per room left is
therefore 1.48 in rooms of 2 and 2.00 in rooms of 50.

**Presence.** The `reconnecting` and the `online` reach every other connected member: 2.0 per room left in rooms of 2.
In rooms of 50 it is 96.8 rather than 98, because some members are away themselves. This is the cost that grows
with the room: in rooms of 1,000 it would be about 2,000 per room left.

**Snapshots.** One per room left, carrying the room's state (here a 256-byte blob), its roster, and what the player
missed: 0.8 KB in rooms of 2, 3.0 KB in quiet rooms of 50, 9.4 KB in busy (50, 5), which carry about 52 events each, and
15.6 KB in busy (50, 1), which carry the full 100.

**What was missed.** A quiet room sends one command every 5 s, so a 5 s drop misses about one event per room. It
comes back in the snapshot: 1.6 per drop in (2, 1) and 2.2 in (50, 1). The share of marks that came in a catch-up
(64 to 91 % in quiet rooms) shows how the catch-up absorbs even the events sent after the reconnect. The mark is
sent as soon as the reconnect is accepted, and in most rooms it commits before the rejoin's `Join`, so the snapshot
carries it. In busy (50, 5), at 10 commands a second, a drop misses about 52 events per room, and all of them
come back: 258.5 per drop over its five rooms, none lost.

**Busy rooms lose events when the catch-up overflows.** In busy (50, 1), at 25 commands a second, a 5 s drop misses about 125 events per room, plus the ones sent
while the rejoin is in flight. The snapshot's catch-up holds at most 100 events or 32 KiB ([the
protocol](protocol.md) 5.1). The rest is a gap: 27.3 events per drop, the same in all three pairs (27.2, 27.5,
27.3). The control loses none. This is the protocol's documented limit, not a fault, but it is the clearest
difference a session would make: the events would be parked and sent live, as far as the session's own queue holds
them.

**Time.** In quiet rooms the player is back in all its rooms in 6 to 12 ms (p50) and 12 to 20 ms (p95) from the
start of its reconnect. That includes the WebSocket and MQTT handshakes, the rejoins and the snapshots. The marked
event arrives with the last snapshot, since most marks come in its catch-up. It arrives 2 to 4 ms (p50) and 3 to
6 ms (p95) later than the same event at a player in the control, whose time is only the command's own path.
In busy rooms the player is back in 16 to 18 ms (p50), and the gap is 5 to 10 ms (p50), on a machine with the
silo alone at about 3 of its 10 cores. The tails there are long and uneven: busy (50, 5)'s p95 back in all rooms
was 640, 108 and 44 ms in its three pairs, and its controls' p99 request to reply 191, 220 and 24 ms.
A session would keep the handshake and drop the rest.

**CPU.** Most of a drop's CPU time is at the gateways, which deliver the presence events. In rooms of 50 it is 13 ms
per drop in one room and 33 ms in five, both above their noise (7 and 9 ms). At the gateways' steady cost per
command in rooms of 50 (busy (50, 1)'s control: 81.75 s for 60,180 commands, 1.36 ms each), that is about 10
commands' worth per room left in one room, and 5 per room left in five. In rooms of 2 the figure is near the noise:
11 ms against 3 ms in (2, 1), but 2 ms against 10 ms in (2, 5). The runs with the collector's adaptation off, which
are not used for CPU, show 9 and 11 ms. At most it is about 30 commands' worth of rooms of 2 (0.37 ms each, from
(2, 5)'s control). In busy (50, 5) it is 32 ms against 12 ms of noise, as in quiet (50, 5). In busy (50, 1) the gateways' cost per drop is only 4.5 ms: for 5 s they also deliver about 127
fewer events, to the player who is away. The silo's CPU per drop is within its noise in every setting but quiet
(50, 1), where it is 2.6 ms against 1.0 ms.

**Bytes.** With the collector's adaptation off, a drop allocates 25 KB at the gateways in one room of 2, and about
13 KB per room left in five. In rooms of 50 it allocates 87 KB in one room and 71 KB per room left in five, with
noise of 3 KB. At the silo it allocates nothing measurable in one room of 2, 5 KB per room left in five rooms of 2,
and 31 KB per room left in rooms of 50.

**What a session would remove**, per room left: the `Detach` and the `Join`, the presence events (2, or about 97 in
rooms of 50), the snapshot, and the catch-up. It would also remove most of the gateways' per-drop CPU time and
bytes, since those come from the presence events and the snapshot. It would keep the reconnect's handshakes, and it
would add what parking the events and sending them later costs, which this pass cannot measure. Whether that is
worth building is the owner's call.

## 5. Item 3: the inbox at QoS 0 and at QoS 1

`run --runs 3 --only small` (5,000 rooms of 2, one command per room every 5 s, 30 s), at `--inbox-qos 0` and
`--inbox-qos 1`, the same commit and machine, right after the grid:

| Median of three runs (range) | QoS 0 | QoS 1 |
|---|---:|---:|
| Commands per second | 985 (984–996) | 993 (990–994) |
| Commands failed, deliveries missing or duplicated | 0, 0, 0 | 0, 0, 0 |
| Request to reply p50 (ms) | 4.7 (4.1–4.7) | 5.7 (5.6–5.8) |
| Request to reply p95 (ms) | 11.7 (10.8–12.3) | 13.8 (13.5–15.5) |
| Request to reply p99 (ms) | 16.7 (15.8–21.9) | 20.7 (18.3–24.7) |
| Command to event p50 (ms) | 5.0 (4.4–5.0) | 6.0 (5.9–6.1) |
| Command to event p95 (ms) | 12.0 (11.0–12.8) | 14.4 (14.3–16.1) |
| Command to event p99 (ms) | 17.6 (15.4–23.3) | 23.5 (18.7–24.2) |
| Gateways CPU over 30 s (s) | 11.9 (11.2–13.5) | 13.1 (13.0–13.8) |
| Silo CPU over 30 s (s) | 7.7 (7.5–7.8) | 7.2 (6.6–7.3) |

- **Every delivery arrived at both QoS, and none twice.**
- **QoS 1 adds about 1 ms at p50 and 2 ms at p95**, in both request to reply and command to event. The three runs of
  each do not overlap there. No run compared QoS 0 with itself (an A/A pair), so this is a direction, not a
  measured difference.
- **The gateways' CPU time** is 1.2 s higher at QoS 1, but the ranges overlap: within the noise of three runs.
- Bytes allocated are not compared: these runs used the default collector.

**These QoS 0 latencies are higher than [the 2026-11-29 report](benchmarks.md)'s**: request to reply p50 was 1.3 ms
there, against 4.7 ms here, for the same workload and similar gateway CPU time (13.0 s there, 11.9 s here). A later
check on the same day found no regression. It ran `run --runs 3 --only small` seven times, alternating `962ae71`
(the commit of 2026-11-29) and `main` at `ce81f0d`, with the same benchmark source. Both gave a p50 of 1.1 to
1.4 ms on a quiet machine. Each run is either fast (1.1 to 1.6 ms) or slow (4.5 to 12.7 ms): the old code had
slow runs too, while the machine was busy, most of them with longer setups and less CPU time used. This
section's runs are most likely in that slow mode, though nothing recorded what else ran then. So the latencies
of this report may be higher than the code's on a quiet machine. The counts (grain calls, presence events,
snapshots, events caught up and lost) and the noise-checked CPU and bytes per drop do not depend on it.

## 6. Persistent rooms allocate in proportion to the commands they remember

Not a cost of drops, but the grid shows it plainly. The silo's bytes allocated per command in the controls:

| Control, median of 3 | Commands in 60 s | Commands per room by the end | Silo allocated | Per command |
|---|---:|---:|---:|---:|
| Quiet (2, 1), adaptation off | 12,200 | about 12 | 1,266 MB | about 104 KB |
| Quiet (2, 5), adaptation off | 61,000 | about 12 | 6,320 MB | about 104 KB |
| Quiet (50, 1), adaptation off | 680 | about 17 | 166 MB | about 244 KB |
| Quiet (50, 5), adaptation off | 3,400 | about 17 | 822 MB | about 242 KB |
| Busy (50, 1), default collector | 60,180 | about 1,500 | about 194 GB | about 3.2 MB |
| Busy (50, 1), adaptation off | 60,200 | about 1,500 | about 194 GB | about 3.2 MB |

The figures include the `Renew` calls, which happen in every setting. The same workload without kept events
(`run --only small` above, rooms of 2, 30 s) allocates about 54 KB per command, with the default collector. The
silo allocates more per command as the room has handled more commands and has more members. Busy (50, 1)
allocated 3.2 GB a second and kept the silo at about 3 cores. Busy (50, 5) could not run at 5,000 commands a
second, and at 4,000 its rooms fell 25 % behind.

The grid alone could not tell the kept history from the other things that grow with the commands. A trace of the
silo, made afterwards for [#33](https://github.com/mo-esmp/grainwire/pull/33), found the cause: every save of a
persistent room rewrites its command deduplication log, the ids of each member's commands of the last 10 minutes,
up to 4,096, as JSON with a type name on every object. The kept history's part of the record is capped at 64
events or 16 KB. #33 compacts the log. In busy (50, 1) the silo then allocates 756 KB per command, and uses about
1 core instead of 3. The figures of this report are from before that change.

## 7. What this does not show

- **Rooms of 1,000, 20 rooms per player, and drops of 1 s or 20 s** are not in this first pass (the design's
  non-goals). The presence cost grows with the room: about 2,000 events per room left in a room of 1,000.
- **The real clients' timing.** The benchmark's client reconnects as soon as the 5 s are up, with no back-off, and
  re-sends nothing.
- **A drop the gateway does not see**, ended by a takeover. The design argues it costs the same or less.
- **What a session would cost.** That needs sessions.
- **One machine.** The silo, the gateways and 2,000 players share 10 cores, so the busy settings measure a machine
  near its limit as much as the protocol.
- **Latencies on a quiet machine.** Section 5 says why the latencies here may sit in the machine's slow mode. The
  differences between a run with drops and its control, made minutes apart, are less exposed than the absolute
  values.

## 8. Every run

The tables below are the benchmark's own output for each setting, unchanged. Columns Run 1 to 3 are the three
pairs, and the last column is the median. "Control:" rows are the runs without drops. Under each table is the noise
the per-drop figures are set against. The KB-allocated rows of the default-collector settings are printed by the
benchmark but not read (section 2).

### Quiet (2, 1), default collector

| Figure | Run 1 | Run 2 | Run 3 | Median |
|---|---|---|---|---|
| Join per drop | 1.00 | 1.00 | 1.00 | 1.00 |
| Detach per drop | 1.00 | 1.00 | 1.00 | 1.00 |
| Sync per drop | 0.00 | 0.00 | 0.00 | 0.00 |
| Renew per drop | -0.49 | -0.51 | -0.49 | -0.49 |
| Command per drop | -0.01 | -0.02 | -0.05 | -0.02 |
| Grain calls per drop | 1.50 | 1.48 | 1.46 | 1.48 |
| Join per room left | 1.00 | 1.00 | 1.00 | 1.00 |
| Detach per room left | 1.00 | 1.00 | 1.00 | 1.00 |
| Grain calls per room left | 1.50 | 1.48 | 1.46 | 1.48 |
| Presence events per drop | 2.0 | 2.0 | 1.9 | 2.0 |
| Presence events per room left | 2.0 | 2.0 | 1.9 | 2.0 |
| Snapshots per drop | 1.00 | 1.00 | 1.00 | 1.00 |
| Snapshot KB per drop | 0.8 | 0.8 | 0.8 | 0.8 |
| Caught-up events per drop | 1.7 | 1.6 | 1.6 | 1.6 |
| Lost events per drop | 0.0 | 0.0 | 0.0 | 0.0 |
| Silo CPU per drop (ms) | -1.72 | 0.23 | 2.11 | 0.23 |
| Gateways CPU per drop (ms) | 11.41 | 6.09 | 11.95 | 11.41 |
| Silo KB allocated per drop | 1874 | 6 | 1874 | 1874 |
| Gateways KB allocated per drop | 19 | 35 | 11 | 19 |
| Drops made | 200 | 200 | 200 | 200 |
| Commands per second | 203 | 203 | 203 | 203 |
| Commands failed | 0 | 0 | 0 | 0 |
| Rejoins failed | 0 | 0 | 0 | 0 |
| Rejoins without a place | 0 | 0 | 0 | 0 |
| Connections ended | 0 | 0 | 0 | 0 |
| Marks timed out | 0 | 0 | 0 | 0 |
| Marks not sent | 1 | 2 | 6 | 2 |
| Marks in a catch-up (%) | 68.3 | 66.2 | 67.5 | 67.5 |
| Request to reply p50 (ms) | 3.1 | 3.6 | 3.4 | 3.4 |
| Request to reply p95 (ms) | 8.4 | 8.2 | 8.4 | 8.4 |
| Request to reply p99 (ms) | 11.7 | 11.1 | 11.9 | 11.7 |
| Request to reply max (ms) | 30 | 46 | 24 | 30 |
| Command to event p50 (ms) | 3.1 | 3.7 | 3.4 | 3.4 |
| Command to event p95 (ms) | 8.5 | 8.1 | 8.4 | 8.4 |
| Command to event p99 (ms) | 12.1 | 11.1 | 11.9 | 11.9 |
| Command to event max (ms) | 46 | 46 | 34 | 46 |
| Reconnect to rejoined p50 (ms) | 5.9 | 6.1 | 6.1 | 6.1 |
| Reconnect to rejoined p95 (ms) | 11.1 | 12.0 | 12.1 | 12.0 |
| Reconnect to rejoined p99 (ms) | 15.1 | 15.4 | 16.2 | 15.4 |
| Reconnect to rejoined max (ms) | 19 | 16 | 17 | 17 |
| Reconnect to marked event p50 (ms) | 5.8 | 6.2 | 6.4 | 6.2 |
| Reconnect to marked event p95 (ms) | 11.1 | 12.0 | 12.1 | 12.0 |
| Reconnect to marked event p99 (ms) | 15.1 | 15.4 | 16.2 | 15.4 |
| Reconnect to marked event max (ms) | 19 | 16 | 17 | 17 |
| Silo CPU (s) | 8.80 | 9.11 | 9.44 | 9.11 |
| Gateways CPU (s) | 15.02 | 14.59 | 15.42 | 15.02 |
| Control: Drops made | 0 | 0 | 0 | 0 |
| Control: Commands per second | 203 | 203 | 203 | 203 |
| Control: Commands failed | 0 | 0 | 0 | 0 |
| Control: Rejoins failed | 0 | 0 | 0 | 0 |
| Control: Rejoins without a place | 0 | 0 | 0 | 0 |
| Control: Connections ended | 0 | 0 | 0 | 0 |
| Control: Marks timed out | 0 | 0 | 0 | 0 |
| Control: Marks not sent | 0 | 0 | 0 | 0 |
| Control: Marks in a catch-up (%) | 0.0 | 0.0 | 0.0 | 0.0 |
| Control: Request to reply p50 (ms) | 3.9 | 3.7 | 3.8 | 3.8 |
| Control: Request to reply p95 (ms) | 8.1 | 8.2 | 8.3 | 8.2 |
| Control: Request to reply p99 (ms) | 12.0 | 12.7 | 13.0 | 12.7 |
| Control: Request to reply max (ms) | 72 | 80 | 54 | 72 |
| Control: Command to event p50 (ms) | 3.9 | 3.8 | 3.9 | 3.9 |
| Control: Command to event p95 (ms) | 8.2 | 8.3 | 8.3 | 8.3 |
| Control: Command to event p99 (ms) | 12.3 | 13.0 | 13.0 | 13.0 |
| Control: Command to event max (ms) | 72 | 80 | 54 | 72 |
| Control: Reconnect to marked event p50 (ms) | 4.2 | 4.4 | 4.4 | 4.4 |
| Control: Reconnect to marked event p95 (ms) | 9.4 | 9.4 | 8.9 | 9.4 |
| Control: Reconnect to marked event p99 (ms) | 13.5 | 29.1 | 26.6 | 26.6 |
| Control: Reconnect to marked event max (ms) | 16 | 78 | 40 | 40 |
| Control: Silo CPU (s) | 9.14 | 9.06 | 9.02 | 9.06 |
| Control: Gateways CPU (s) | 12.73 | 13.38 | 13.03 | 13.03 |

- Silo CPU per drop (ms): median 0.23 ms; the controls' spread divided by the drops: 0.62 ms.
- Gateways CPU per drop (ms): median 11.41 ms; the controls' spread divided by the drops: 3.20 ms.
- Silo KB allocated per drop: median 1874.26 KB; the controls' spread divided by the drops: 1879.32 KB.
- Gateways KB allocated per drop: median 18.96 KB; the controls' spread divided by the drops: 18.84 KB.
Bytes allocated are compared only between runs with --gc-adaptation-off (AGENTS.md); these runs had the default collector.

### Quiet (2, 5), default collector

| Figure | Run 1 | Run 2 | Run 3 | Median |
|---|---|---|---|---|
| Join per drop | 5.00 | 5.00 | 5.00 | 5.00 |
| Detach per drop | 5.00 | 5.00 | 5.00 | 5.00 |
| Sync per drop | 0.00 | 0.00 | 0.00 | 0.00 |
| Renew per drop | -2.45 | -2.47 | -2.62 | -2.47 |
| Command per drop | -0.09 | -0.12 | -0.12 | -0.12 |
| Grain calls per drop | 7.46 | 7.41 | 7.25 | 7.41 |
| Join per room left | 1.00 | 1.00 | 1.00 | 1.00 |
| Detach per room left | 1.00 | 1.00 | 1.00 | 1.00 |
| Grain calls per room left | 1.49 | 1.48 | 1.45 | 1.48 |
| Presence events per drop | 9.9 | 9.8 | 9.9 | 9.9 |
| Presence events per room left | 2.0 | 2.0 | 2.0 | 2.0 |
| Snapshots per drop | 5.00 | 5.00 | 5.00 | 5.00 |
| Snapshot KB per drop | 4.1 | 4.1 | 4.1 | 4.1 |
| Caught-up events per drop | 9.1 | 8.8 | 8.9 | 8.9 |
| Lost events per drop | 0.0 | 0.0 | 0.0 | 0.0 |
| Silo CPU per drop (ms) | -3.36 | -1.72 | 7.50 | -1.72 |
| Gateways CPU per drop (ms) | 2.11 | -1.48 | 10.94 | 2.11 |
| Silo KB allocated per drop | -248 | 1240 | 835 | 835 |
| Gateways KB allocated per drop | 67 | 1113 | 70 | 70 |
| Drops made | 200 | 200 | 200 | 200 |
| Commands per second | 1016 | 1016 | 1016 | 1016 |
| Commands failed | 0 | 1 | 1 | 1 |
| Rejoins failed | 0 | 0 | 0 | 0 |
| Rejoins without a place | 0 | 0 | 0 | 0 |
| Connections ended | 0 | 0 | 0 | 0 |
| Marks timed out | 0 | 0 | 0 | 0 |
| Marks not sent | 13 | 15 | 15 | 15 |
| Marks in a catch-up (%) | 81.9 | 77.7 | 78.8 | 78.8 |
| Request to reply p50 (ms) | 4.7 | 4.5 | 4.7 | 4.7 |
| Request to reply p95 (ms) | 11.7 | 11.6 | 11.8 | 11.7 |
| Request to reply p99 (ms) | 17.7 | 17.2 | 19.3 | 17.7 |
| Request to reply max (ms) | 54 | 45 | 74 | 54 |
| Command to event p50 (ms) | 4.9 | 4.7 | 4.8 | 4.8 |
| Command to event p95 (ms) | 11.8 | 11.7 | 12.3 | 11.8 |
| Command to event p99 (ms) | 17.8 | 17.8 | 19.6 | 17.8 |
| Command to event max (ms) | 54 | 45 | 75 | 54 |
| Reconnect to rejoined p50 (ms) | 9.2 | 8.7 | 9.2 | 9.2 |
| Reconnect to rejoined p95 (ms) | 15.9 | 18.7 | 18.5 | 18.5 |
| Reconnect to rejoined p99 (ms) | 26.1 | 23.2 | 25.3 | 25.3 |
| Reconnect to rejoined max (ms) | 28 | 33 | 26 | 28 |
| Reconnect to marked event p50 (ms) | 9.3 | 9.3 | 9.3 | 9.3 |
| Reconnect to marked event p95 (ms) | 15.9 | 20.4 | 19.6 | 19.6 |
| Reconnect to marked event p99 (ms) | 26.0 | 24.4 | 25.5 | 25.5 |
| Reconnect to marked event max (ms) | 28 | 33 | 29 | 29 |
| Silo CPU (s) | 18.06 | 18.03 | 18.30 | 18.06 |
| Gateways CPU (s) | 24.34 | 22.23 | 24.16 | 24.16 |
| Control: Drops made | 0 | 0 | 0 | 0 |
| Control: Commands per second | 1017 | 1017 | 1017 | 1017 |
| Control: Commands failed | 0 | 0 | 0 | 0 |
| Control: Rejoins failed | 0 | 0 | 0 | 0 |
| Control: Rejoins without a place | 0 | 0 | 0 | 0 |
| Control: Connections ended | 0 | 0 | 0 | 0 |
| Control: Marks timed out | 0 | 0 | 0 | 0 |
| Control: Marks not sent | 0 | 0 | 0 | 0 |
| Control: Marks in a catch-up (%) | 0.0 | 0.0 | 0.0 | 0.0 |
| Control: Request to reply p50 (ms) | 4.5 | 5.1 | 4.5 | 4.5 |
| Control: Request to reply p95 (ms) | 10.9 | 12.6 | 14.1 | 12.6 |
| Control: Request to reply p99 (ms) | 16.1 | 20.1 | 20.4 | 20.1 |
| Control: Request to reply max (ms) | 46 | 81 | 175 | 81 |
| Control: Command to event p50 (ms) | 4.7 | 5.2 | 4.8 | 4.8 |
| Control: Command to event p95 (ms) | 11.2 | 12.6 | 14.8 | 12.6 |
| Control: Command to event p99 (ms) | 16.1 | 20.8 | 21.4 | 20.8 |
| Control: Command to event max (ms) | 46 | 81 | 176 | 81 |
| Control: Reconnect to marked event p50 (ms) | 5.3 | 5.9 | 4.3 | 5.3 |
| Control: Reconnect to marked event p95 (ms) | 12.1 | 16.1 | 15.4 | 15.4 |
| Control: Reconnect to marked event p99 (ms) | 16.5 | 19.1 | 23.5 | 19.1 |
| Control: Reconnect to marked event max (ms) | 23 | 19 | 25 | 23 |
| Control: Silo CPU (s) | 18.73 | 18.38 | 16.80 | 18.38 |
| Control: Gateways CPU (s) | 23.92 | 22.53 | 21.97 | 22.53 |

- Silo CPU per drop (ms): median -1.72 ms; the controls' spread divided by the drops: 9.69 ms.
- Gateways CPU per drop (ms): median 2.11 ms; the controls' spread divided by the drops: 9.77 ms.
- Silo KB allocated per drop: median 835.33 KB; the controls' spread divided by the drops: 636.16 KB.
- Gateways KB allocated per drop: median 70.49 KB; the controls' spread divided by the drops: 1046.01 KB.
Bytes allocated are compared only between runs with --gc-adaptation-off (AGENTS.md); these runs had the default collector.

### Quiet (50, 1), default collector

| Figure | Run 1 | Run 2 | Run 3 | Median |
|---|---|---|---|---|
| Join per drop | 1.00 | 1.00 | 1.00 | 1.00 |
| Detach per drop | 1.00 | 1.00 | 1.00 | 1.00 |
| Sync per drop | 0.00 | 0.00 | 0.00 | 0.00 |
| Renew per drop | 0.00 | 0.00 | 0.00 | 0.00 |
| Command per drop | 0.00 | 0.00 | 0.00 | 0.00 |
| Grain calls per drop | 2.00 | 2.00 | 2.00 | 2.00 |
| Join per room left | 1.00 | 1.00 | 1.00 | 1.00 |
| Detach per room left | 1.00 | 1.00 | 1.00 | 1.00 |
| Grain calls per room left | 2.00 | 2.00 | 2.00 | 2.00 |
| Presence events per drop | 96.9 | 96.6 | 96.8 | 96.8 |
| Presence events per room left | 96.9 | 96.6 | 96.8 | 96.8 |
| Snapshots per drop | 1.00 | 1.00 | 1.00 | 1.00 |
| Snapshot KB per drop | 3.0 | 3.0 | 3.0 | 3.0 |
| Caught-up events per drop | 2.2 | 2.4 | 2.2 | 2.2 |
| Lost events per drop | 0.0 | 0.0 | 0.0 | 0.0 |
| Silo CPU per drop (ms) | 1.02 | 2.58 | 3.12 | 2.58 |
| Gateways CPU per drop (ms) | 13.12 | 11.88 | 15.70 | 13.12 |
| Silo KB allocated per drop | 31 | 31 | 31 | 31 |
| Gateways KB allocated per drop | 94 | 83 | 90 | 90 |
| Drops made | 200 | 200 | 200 | 200 |
| Commands per second | 11 | 11 | 11 | 11 |
| Commands failed | 0 | 0 | 0 | 0 |
| Rejoins failed | 0 | 0 | 0 | 0 |
| Rejoins without a place | 0 | 0 | 0 | 0 |
| Connections ended | 0 | 0 | 0 | 0 |
| Marks timed out | 0 | 0 | 0 | 0 |
| Marks not sent | 0 | 0 | 0 | 0 |
| Marks in a catch-up (%) | 61.5 | 67.0 | 64.0 | 64.0 |
| Request to reply p50 (ms) | 2.3 | 3.1 | 3.2 | 3.1 |
| Request to reply p95 (ms) | 7.4 | 8.2 | 8.3 | 8.2 |
| Request to reply p99 (ms) | 8.7 | 11.0 | 10.0 | 10.0 |
| Request to reply max (ms) | 13 | 15 | 14 | 14 |
| Command to event p50 (ms) | 2.5 | 3.4 | 3.5 | 3.4 |
| Command to event p95 (ms) | 8.0 | 9.2 | 8.8 | 8.8 |
| Command to event p99 (ms) | 16.1 | 16.1 | 16.2 | 16.1 |
| Command to event max (ms) | 19 | 19 | 20 | 19 |
| Reconnect to rejoined p50 (ms) | 6.5 | 7.7 | 7.4 | 7.4 |
| Reconnect to rejoined p95 (ms) | 11.3 | 12.3 | 12.2 | 12.2 |
| Reconnect to rejoined p99 (ms) | 12.9 | 18.1 | 16.9 | 16.9 |
| Reconnect to rejoined max (ms) | 14 | 21 | 19 | 19 |
| Reconnect to marked event p50 (ms) | 6.6 | 7.7 | 7.6 | 7.6 |
| Reconnect to marked event p95 (ms) | 11.2 | 13.0 | 12.2 | 12.2 |
| Reconnect to marked event p99 (ms) | 12.9 | 18.0 | 16.8 | 16.8 |
| Reconnect to marked event max (ms) | 14 | 20 | 19 | 19 |
| Silo CPU (s) | 3.55 | 4.03 | 3.94 | 3.94 |
| Gateways CPU (s) | 11.83 | 10.20 | 11.28 | 11.28 |
| Control: Drops made | 0 | 0 | 0 | 0 |
| Control: Commands per second | 11 | 11 | 11 | 11 |
| Control: Commands failed | 0 | 0 | 0 | 0 |
| Control: Rejoins failed | 0 | 0 | 0 | 0 |
| Control: Rejoins without a place | 0 | 0 | 0 | 0 |
| Control: Connections ended | 0 | 0 | 0 | 0 |
| Control: Marks timed out | 0 | 0 | 0 | 0 |
| Control: Marks not sent | 0 | 0 | 0 | 0 |
| Control: Marks in a catch-up (%) | 0.0 | 0.0 | 0.0 | 0.0 |
| Control: Request to reply p50 (ms) | 4.4 | 4.6 | 4.2 | 4.4 |
| Control: Request to reply p95 (ms) | 9.1 | 9.2 | 8.4 | 9.1 |
| Control: Request to reply p99 (ms) | 10.9 | 12.3 | 11.9 | 11.9 |
| Control: Request to reply max (ms) | 17 | 38 | 17 | 17 |
| Control: Command to event p50 (ms) | 4.8 | 5.1 | 4.8 | 4.8 |
| Control: Command to event p95 (ms) | 9.8 | 10.7 | 9.7 | 9.8 |
| Control: Command to event p99 (ms) | 16.7 | 19.9 | 15.6 | 16.7 |
| Control: Command to event max (ms) | 20 | 38 | 18 | 20 |
| Control: Reconnect to marked event p50 (ms) | 5.1 | 5.6 | 5.1 | 5.1 |
| Control: Reconnect to marked event p95 (ms) | 10.2 | 10.7 | 10.1 | 10.2 |
| Control: Reconnect to marked event p99 (ms) | 12.6 | 15.2 | 12.9 | 12.9 |
| Control: Reconnect to marked event max (ms) | 14 | 20 | 17 | 17 |
| Control: Silo CPU (s) | 3.34 | 3.52 | 3.31 | 3.34 |
| Control: Gateways CPU (s) | 9.20 | 7.83 | 8.14 | 8.14 |

- Silo CPU per drop (ms): median 2.58 ms; the controls' spread divided by the drops: 1.02 ms.
- Gateways CPU per drop (ms): median 13.12 ms; the controls' spread divided by the drops: 6.88 ms.
- Silo KB allocated per drop: median 30.80 KB; the controls' spread divided by the drops: 3.07 KB.
- Gateways KB allocated per drop: median 90.28 KB; the controls' spread divided by the drops: 7.83 KB.
Bytes allocated are compared only between runs with --gc-adaptation-off (AGENTS.md); these runs had the default collector.

### Quiet (50, 5), default collector

| Figure | Run 1 | Run 2 | Run 3 | Median |
|---|---|---|---|---|
| Join per drop | 5.00 | 5.00 | 5.00 | 5.00 |
| Detach per drop | 5.00 | 5.00 | 5.00 | 5.00 |
| Sync per drop | 0.00 | 0.00 | 0.00 | 0.00 |
| Renew per drop | 0.00 | 0.00 | 0.00 | 0.00 |
| Command per drop | 0.00 | 0.00 | 0.00 | 0.00 |
| Grain calls per drop | 10.00 | 10.00 | 10.00 | 10.00 |
| Join per room left | 1.00 | 1.00 | 1.00 | 1.00 |
| Detach per room left | 1.00 | 1.00 | 1.00 | 1.00 |
| Grain calls per room left | 2.00 | 2.00 | 2.00 | 2.00 |
| Presence events per drop | 484.2 | 483.4 | 483.6 | 483.6 |
| Presence events per room left | 96.8 | 96.7 | 96.7 | 96.7 |
| Snapshots per drop | 5.00 | 5.00 | 5.00 | 5.00 |
| Snapshot KB per drop | 15.3 | 15.3 | 15.3 | 15.3 |
| Caught-up events per drop | 12.6 | 12.9 | 12.8 | 12.8 |
| Lost events per drop | 0.0 | 0.0 | 0.0 | 0.0 |
| Silo CPU per drop (ms) | -2.19 | -1.64 | 4.14 | -1.64 |
| Gateways CPU per drop (ms) | 33.05 | 39.92 | 28.83 | 33.05 |
| Silo KB allocated per drop | 153 | 156 | 154 | 154 |
| Gateways KB allocated per drop | 357 | 355 | 352 | 355 |
| Drops made | 200 | 200 | 200 | 200 |
| Commands per second | 57 | 57 | 57 | 57 |
| Commands failed | 0 | 0 | 0 | 0 |
| Rejoins failed | 0 | 0 | 0 | 0 |
| Rejoins without a place | 0 | 0 | 0 | 0 |
| Connections ended | 0 | 0 | 0 | 0 |
| Marks timed out | 0 | 0 | 0 | 0 |
| Marks not sent | 0 | 0 | 0 | 0 |
| Marks in a catch-up (%) | 92.3 | 90.5 | 90.3 | 90.5 |
| Request to reply p50 (ms) | 3.6 | 3.9 | 3.7 | 3.7 |
| Request to reply p95 (ms) | 9.2 | 9.3 | 9.9 | 9.3 |
| Request to reply p99 (ms) | 11.7 | 11.5 | 13.4 | 11.7 |
| Request to reply max (ms) | 27 | 26 | 32 | 27 |
| Command to event p50 (ms) | 4.0 | 4.2 | 4.0 | 4.0 |
| Command to event p95 (ms) | 10.1 | 10.3 | 10.8 | 10.3 |
| Command to event p99 (ms) | 20.2 | 19.4 | 27.4 | 20.2 |
| Command to event max (ms) | 29 | 27 | 34 | 29 |
| Reconnect to rejoined p50 (ms) | 11.8 | 12.7 | 11.2 | 11.8 |
| Reconnect to rejoined p95 (ms) | 19.4 | 20.5 | 19.0 | 19.4 |
| Reconnect to rejoined p99 (ms) | 26.5 | 29.0 | 33.7 | 29.0 |
| Reconnect to rejoined max (ms) | 28 | 30 | 36 | 30 |
| Reconnect to marked event p50 (ms) | 11.7 | 12.7 | 11.2 | 11.7 |
| Reconnect to marked event p95 (ms) | 19.4 | 20.5 | 19.0 | 19.4 |
| Reconnect to marked event p99 (ms) | 26.5 | 29.0 | 33.7 | 29.0 |
| Reconnect to marked event max (ms) | 28 | 30 | 36 | 30 |
| Silo CPU (s) | 5.58 | 6.55 | 6.70 | 6.55 |
| Gateways CPU (s) | 21.69 | 24.20 | 22.69 | 22.69 |
| Control: Drops made | 0 | 0 | 0 | 0 |
| Control: Commands per second | 57 | 57 | 57 | 57 |
| Control: Commands failed | 0 | 0 | 0 | 0 |
| Control: Rejoins failed | 0 | 0 | 0 | 0 |
| Control: Rejoins without a place | 0 | 0 | 0 | 0 |
| Control: Connections ended | 0 | 0 | 0 | 0 |
| Control: Marks timed out | 0 | 0 | 0 | 0 |
| Control: Marks not sent | 0 | 0 | 0 | 0 |
| Control: Marks in a catch-up (%) | 0.0 | 0.0 | 0.0 | 0.0 |
| Control: Request to reply p50 (ms) | 5.6 | 6.0 | 5.6 | 5.6 |
| Control: Request to reply p95 (ms) | 10.8 | 11.4 | 10.9 | 10.9 |
| Control: Request to reply p99 (ms) | 13.3 | 15.0 | 16.7 | 15.0 |
| Control: Request to reply max (ms) | 20 | 60 | 19 | 20 |
| Control: Command to event p50 (ms) | 6.0 | 6.4 | 6.0 | 6.0 |
| Control: Command to event p95 (ms) | 11.4 | 12.1 | 11.5 | 11.5 |
| Control: Command to event p99 (ms) | 21.7 | 20.0 | 20.8 | 20.8 |
| Control: Command to event max (ms) | 29 | 60 | 45 | 45 |
| Control: Reconnect to marked event p50 (ms) | 8.2 | 8.0 | 7.5 | 8.0 |
| Control: Reconnect to marked event p95 (ms) | 12.8 | 14.1 | 13.3 | 13.3 |
| Control: Reconnect to marked event p99 (ms) | 15.5 | 20.4 | 16.9 | 16.9 |
| Control: Reconnect to marked event max (ms) | 19 | 61 | 19 | 19 |
| Control: Silo CPU (s) | 6.02 | 6.88 | 5.88 | 6.02 |
| Control: Gateways CPU (s) | 15.08 | 16.22 | 16.92 | 16.22 |

- Silo CPU per drop (ms): median -1.64 ms; the controls' spread divided by the drops: 5.00 ms.
- Gateways CPU per drop (ms): median 33.05 ms; the controls' spread divided by the drops: 9.22 ms.
- Silo KB allocated per drop: median 153.70 KB; the controls' spread divided by the drops: 7.97 KB.
- Gateways KB allocated per drop: median 354.92 KB; the controls' spread divided by the drops: 4.24 KB.
Bytes allocated are compared only between runs with --gc-adaptation-off (AGENTS.md); these runs had the default collector.

### Busy (50, 1), every 40 ms, default collector

| Figure | Run 1 | Run 2 | Run 3 | Median |
|---|---|---|---|---|
| Join per drop | 1.00 | 1.00 | 1.00 | 1.00 |
| Detach per drop | 1.00 | 1.00 | 1.00 | 1.00 |
| Sync per drop | 0.00 | 0.00 | 0.00 | 0.00 |
| Renew per drop | 0.00 | 0.00 | 0.00 | 0.00 |
| Command per drop | -1.19 | 0.87 | -0.01 | -0.01 |
| Grain calls per drop | 0.81 | 2.87 | 2.00 | 2.00 |
| Join per room left | 1.00 | 1.00 | 1.00 | 1.00 |
| Detach per room left | 1.00 | 1.00 | 1.00 | 1.00 |
| Grain calls per room left | 0.81 | 2.87 | 2.00 | 2.00 |
| Presence events per drop | 96.9 | 96.7 | 96.8 | 96.8 |
| Presence events per room left | 96.9 | 96.7 | 96.8 | 96.8 |
| Snapshots per drop | 1.00 | 1.00 | 1.00 | 1.00 |
| Snapshot KB per drop | 15.6 | 15.6 | 15.6 | 15.6 |
| Caught-up events per drop | 100.0 | 100.0 | 100.0 | 100.0 |
| Lost events per drop | 27.2 | 27.5 | 27.3 | 27.3 |
| Silo CPU per drop (ms) | -1.80 | -42.50 | 29.92 | -1.80 |
| Gateways CPU per drop (ms) | 18.59 | -0.39 | 4.53 | 4.53 |
| Silo KB allocated per drop | -7435 | 4652 | 467 | 467 |
| Gateways KB allocated per drop | 52 | 111 | 88 | 88 |
| Drops made | 200 | 200 | 200 | 200 |
| Commands per second | 1003 | 1003 | 1003 | 1003 |
| Commands failed | 4 | 4 | 3 | 4 |
| Rejoins failed | 0 | 0 | 0 | 0 |
| Rejoins without a place | 0 | 0 | 0 | 0 |
| Connections ended | 0 | 0 | 0 | 0 |
| Marks timed out | 0 | 0 | 0 | 0 |
| Marks not sent | 0 | 0 | 0 | 0 |
| Marks in a catch-up (%) | 48.5 | 48.5 | 41.0 | 48.5 |
| Request to reply p50 (ms) | 12.2 | 11.3 | 11.2 | 11.3 |
| Request to reply p95 (ms) | 54.0 | 40.5 | 37.5 | 40.5 |
| Request to reply p99 (ms) | 92.8 | 89.5 | 77.1 | 89.5 |
| Request to reply max (ms) | 168 | 192 | 188 | 188 |
| Command to event p50 (ms) | 12.6 | 11.9 | 11.8 | 11.9 |
| Command to event p95 (ms) | 54.6 | 41.0 | 37.9 | 41.0 |
| Command to event p99 (ms) | 92.8 | 90.8 | 77.9 | 90.8 |
| Command to event max (ms) | 168 | 192 | 204 | 192 |
| Reconnect to rejoined p50 (ms) | 21.3 | 16.4 | 18.4 | 18.4 |
| Reconnect to rejoined p95 (ms) | 63.1 | 53.8 | 66.9 | 63.1 |
| Reconnect to rejoined p99 (ms) | 116.1 | 102.3 | 85.1 | 102.3 |
| Reconnect to rejoined max (ms) | 126 | 118 | 88 | 118 |
| Reconnect to marked event p50 (ms) | 24.4 | 19.1 | 21.1 | 21.1 |
| Reconnect to marked event p95 (ms) | 68.6 | 65.6 | 67.7 | 67.7 |
| Reconnect to marked event p99 (ms) | 116.1 | 153.9 | 92.3 | 116.1 |
| Reconnect to marked event max (ms) | 126 | 156 | 92 | 126 |
| Silo CPU (s) | 180.23 | 175.02 | 178.34 | 178.34 |
| Gateways CPU (s) | 85.22 | 81.97 | 82.66 | 82.66 |
| Control: Drops made | 0 | 0 | 0 | 0 |
| Control: Commands per second | 1003 | 1003 | 1003 | 1003 |
| Control: Commands failed | 0 | 0 | 0 | 0 |
| Control: Rejoins failed | 0 | 0 | 0 | 0 |
| Control: Rejoins without a place | 0 | 0 | 0 | 0 |
| Control: Connections ended | 0 | 0 | 0 | 0 |
| Control: Marks timed out | 0 | 0 | 0 | 0 |
| Control: Marks not sent | 0 | 0 | 0 | 0 |
| Control: Marks in a catch-up (%) | 0.0 | 0.0 | 0.0 | 0.0 |
| Control: Request to reply p50 (ms) | 12.0 | 12.4 | 11.3 | 12.0 |
| Control: Request to reply p95 (ms) | 41.0 | 55.6 | 40.8 | 41.0 |
| Control: Request to reply p99 (ms) | 92.4 | 99.8 | 81.1 | 92.4 |
| Control: Request to reply max (ms) | 174 | 218 | 232 | 218 |
| Control: Command to event p50 (ms) | 12.4 | 12.9 | 11.7 | 12.4 |
| Control: Command to event p95 (ms) | 41.2 | 55.9 | 40.9 | 41.2 |
| Control: Command to event p99 (ms) | 92.7 | 99.9 | 81.9 | 92.7 |
| Control: Command to event max (ms) | 174 | 257 | 233 | 233 |
| Control: Reconnect to marked event p50 (ms) | 12.4 | 11.6 | 11.2 | 11.6 |
| Control: Reconnect to marked event p95 (ms) | 38.0 | 40.6 | 52.0 | 40.6 |
| Control: Reconnect to marked event p99 (ms) | 122.9 | 73.7 | 76.9 | 76.9 |
| Control: Reconnect to marked event max (ms) | 124 | 155 | 101 | 124 |
| Control: Silo CPU (s) | 180.59 | 183.52 | 172.36 | 180.59 |
| Control: Gateways CPU (s) | 81.50 | 82.05 | 81.75 | 81.75 |

- Silo CPU per drop (ms): median -1.80 ms; the controls' spread divided by the drops: 55.78 ms.
- Gateways CPU per drop (ms): median 4.53 ms; the controls' spread divided by the drops: 2.73 ms.
- Silo KB allocated per drop: median 466.55 KB; the controls' spread divided by the drops: 6982.69 KB.
- Gateways KB allocated per drop: median 87.77 KB; the controls' spread divided by the drops: 30.75 KB.
Bytes allocated are compared only between runs with --gc-adaptation-off (AGENTS.md); these runs had the default collector.

### Busy (50, 5), every 100 ms, default collector

| Figure | Run 1 | Run 2 | Run 3 | Median |
|---|---|---|---|---|
| Join per drop | 5.00 | 5.00 | 5.00 | 5.00 |
| Detach per drop | 5.00 | 5.00 | 5.00 | 5.00 |
| Sync per drop | 0.00 | 0.00 | 0.00 | 0.00 |
| Renew per drop | 0.00 | 0.00 | 0.00 | 0.00 |
| Command per drop | 0.00 | -1.57 | 0.06 | 0.00 |
| Grain calls per drop | 10.00 | 8.43 | 10.06 | 10.00 |
| Join per room left | 1.00 | 1.00 | 1.00 | 1.00 |
| Detach per room left | 1.00 | 1.00 | 1.00 | 1.00 |
| Grain calls per room left | 2.00 | 1.69 | 2.01 | 2.00 |
| Presence events per drop | 484.2 | 483.7 | 483.8 | 483.8 |
| Presence events per room left | 96.8 | 96.7 | 96.8 | 96.8 |
| Snapshots per drop | 5.00 | 5.00 | 5.00 | 5.00 |
| Snapshot KB per drop | 46.9 | 46.8 | 46.7 | 46.8 |
| Caught-up events per drop | 259.5 | 258.5 | 258.1 | 258.5 |
| Lost events per drop | 0.0 | 0.0 | 0.0 | 0.0 |
| Silo CPU per drop (ms) | 78.28 | -20.23 | -65.00 | -20.23 |
| Gateways CPU per drop (ms) | 88.83 | 32.03 | 10.08 | 32.03 |
| Silo KB allocated per drop | 2048 | -4647 | 383 | 383 |
| Gateways KB allocated per drop | 491 | 417 | 476 | 476 |
| Drops made | 200 | 200 | 200 | 200 |
| Commands per second | 2016 | 2017 | 2017 | 2017 |
| Commands failed | 10 | 0 | 1 | 1 |
| Rejoins failed | 0 | 0 | 0 | 0 |
| Rejoins without a place | 0 | 0 | 0 | 0 |
| Connections ended | 0 | 0 | 0 | 0 |
| Marks timed out | 0 | 0 | 0 | 0 |
| Marks not sent | 0 | 0 | 0 | 0 |
| Marks in a catch-up (%) | 75.5 | 75.1 | 73.9 | 75.1 |
| Request to reply p50 (ms) | 15.9 | 7.3 | 7.8 | 7.8 |
| Request to reply p95 (ms) | 126.6 | 63.5 | 18.2 | 63.5 |
| Request to reply p99 (ms) | 233.4 | 144.6 | 50.4 | 144.6 |
| Request to reply max (ms) | 906 | 428 | 234 | 428 |
| Command to event p50 (ms) | 16.5 | 7.6 | 8.2 | 8.2 |
| Command to event p95 (ms) | 128.0 | 65.0 | 18.5 | 65.0 |
| Command to event p99 (ms) | 235.8 | 146.7 | 50.3 | 146.7 |
| Command to event max (ms) | 934 | 434 | 250 | 434 |
| Reconnect to rejoined p50 (ms) | 51.4 | 15.8 | 13.7 | 15.8 |
| Reconnect to rejoined p95 (ms) | 640.4 | 107.7 | 44.1 | 107.7 |
| Reconnect to rejoined p99 (ms) | 1029.2 | 171.4 | 177.1 | 177.1 |
| Reconnect to rejoined max (ms) | 1238 | 210 | 184 | 210 |
| Reconnect to marked event p50 (ms) | 51.4 | 16.0 | 14.1 | 16.0 |
| Reconnect to marked event p95 (ms) | 640.4 | 107.6 | 44.6 | 107.6 |
| Reconnect to marked event p99 (ms) | 1029.2 | 171.4 | 177.1 | 177.1 |
| Reconnect to marked event max (ms) | 1237 | 210 | 184 | 210 |
| Silo CPU (s) | 184.44 | 161.22 | 156.73 | 161.22 |
| Gateways CPU (s) | 152.78 | 140.45 | 138.42 | 140.45 |
| Control: Drops made | 0 | 0 | 0 | 0 |
| Control: Commands per second | 2017 | 2017 | 2017 | 2017 |
| Control: Commands failed | 0 | 0 | 0 | 0 |
| Control: Rejoins failed | 0 | 0 | 0 | 0 |
| Control: Rejoins without a place | 0 | 0 | 0 | 0 |
| Control: Connections ended | 0 | 0 | 0 | 0 |
| Control: Marks timed out | 0 | 0 | 0 | 0 |
| Control: Marks not sent | 0 | 0 | 0 | 0 |
| Control: Marks in a catch-up (%) | 0.0 | 0.0 | 0.0 | 0.0 |
| Control: Request to reply p50 (ms) | 8.4 | 8.9 | 8.2 | 8.4 |
| Control: Request to reply p95 (ms) | 84.9 | 85.6 | 16.6 | 84.9 |
| Control: Request to reply p99 (ms) | 191.1 | 219.7 | 24.2 | 191.1 |
| Control: Request to reply max (ms) | 569 | 665 | 57 | 569 |
| Control: Command to event p50 (ms) | 8.8 | 9.2 | 8.5 | 8.8 |
| Control: Command to event p95 (ms) | 85.3 | 86.4 | 16.8 | 85.3 |
| Control: Command to event p99 (ms) | 191.9 | 221.9 | 24.7 | 191.9 |
| Control: Command to event max (ms) | 573 | 667 | 65 | 573 |
| Control: Reconnect to marked event p50 (ms) | 11.4 | 10.9 | 10.0 | 10.9 |
| Control: Reconnect to marked event p95 (ms) | 122.7 | 217.1 | 20.4 | 122.7 |
| Control: Reconnect to marked event p99 (ms) | 320.1 | 459.0 | 24.9 | 320.1 |
| Control: Reconnect to marked event max (ms) | 355 | 478 | 40 | 355 |
| Control: Silo CPU (s) | 168.78 | 165.27 | 169.73 | 168.78 |
| Control: Gateways CPU (s) | 135.02 | 134.05 | 136.41 | 135.02 |

- Silo CPU per drop (ms): median -20.23 ms; the controls' spread divided by the drops: 22.34 ms.
- Gateways CPU per drop (ms): median 32.03 ms; the controls' spread divided by the drops: 11.80 ms.
- Silo KB allocated per drop: median 383.07 KB; the controls' spread divided by the drops: 1610.05 KB.
- Gateways KB allocated per drop: median 475.73 KB; the controls' spread divided by the drops: 7.32 KB.
Bytes allocated are compared only between runs with --gc-adaptation-off (AGENTS.md); these runs had the default collector.

### Quiet (2, 1), adaptation off

| Figure | Run 1 | Run 2 | Run 3 | Median |
|---|---|---|---|---|
| Join per drop | 1.00 | 1.00 | 1.00 | 1.00 |
| Detach per drop | 1.00 | 1.00 | 1.00 | 1.00 |
| Sync per drop | 0.00 | 0.00 | 0.00 | 0.00 |
| Renew per drop | -0.51 | -0.50 | -0.48 | -0.50 |
| Command per drop | -0.01 | -0.01 | -0.04 | -0.01 |
| Grain calls per drop | 1.49 | 1.49 | 1.47 | 1.49 |
| Join per room left | 1.00 | 1.00 | 1.00 | 1.00 |
| Detach per room left | 1.00 | 1.00 | 1.00 | 1.00 |
| Grain calls per room left | 1.49 | 1.49 | 1.47 | 1.49 |
| Presence events per drop | 2.0 | 2.0 | 1.9 | 2.0 |
| Presence events per room left | 2.0 | 2.0 | 1.9 | 2.0 |
| Snapshots per drop | 1.00 | 1.00 | 1.00 | 1.00 |
| Snapshot KB per drop | 0.8 | 0.8 | 0.8 | 0.8 |
| Caught-up events per drop | 1.8 | 1.7 | 1.6 | 1.7 |
| Lost events per drop | 0.0 | 0.0 | 0.0 | 0.0 |
| Silo CPU per drop (ms) | -6.88 | -3.67 | -5.00 | -5.00 |
| Gateways CPU per drop (ms) | 1.72 | 11.80 | 9.22 | 9.22 |
| Silo KB allocated per drop | 7 | -1 | 0 | 0 |
| Gateways KB allocated per drop | 25 | 12 | 30 | 25 |
| Drops made | 200 | 200 | 200 | 200 |
| Commands per second | 203 | 203 | 203 | 203 |
| Commands failed | 0 | 0 | 1 | 0 |
| Rejoins failed | 0 | 0 | 0 | 0 |
| Rejoins without a place | 0 | 0 | 0 | 0 |
| Connections ended | 0 | 0 | 0 | 0 |
| Marks timed out | 0 | 0 | 0 | 0 |
| Marks not sent | 0 | 2 | 6 | 2 |
| Marks in a catch-up (%) | 75.0 | 69.7 | 64.9 | 69.7 |
| Request to reply p50 (ms) | 3.7 | 3.7 | 3.2 | 3.7 |
| Request to reply p95 (ms) | 8.1 | 8.0 | 8.0 | 8.0 |
| Request to reply p99 (ms) | 11.0 | 11.2 | 12.0 | 11.2 |
| Request to reply max (ms) | 20 | 103 | 46 | 46 |
| Command to event p50 (ms) | 3.8 | 3.7 | 3.2 | 3.7 |
| Command to event p95 (ms) | 8.1 | 8.1 | 8.0 | 8.1 |
| Command to event p99 (ms) | 11.2 | 11.3 | 12.3 | 11.3 |
| Command to event max (ms) | 31 | 103 | 46 | 46 |
| Reconnect to rejoined p50 (ms) | 6.7 | 6.7 | 6.7 | 6.7 |
| Reconnect to rejoined p95 (ms) | 11.2 | 11.6 | 11.6 | 11.6 |
| Reconnect to rejoined p99 (ms) | 16.8 | 20.8 | 46.8 | 20.8 |
| Reconnect to rejoined max (ms) | 18 | 21 | 47 | 21 |
| Reconnect to marked event p50 (ms) | 6.7 | 6.7 | 6.7 | 6.7 |
| Reconnect to marked event p95 (ms) | 11.3 | 11.7 | 11.9 | 11.7 |
| Reconnect to marked event p99 (ms) | 16.7 | 20.8 | 46.7 | 20.8 |
| Reconnect to marked event max (ms) | 17 | 21 | 47 | 21 |
| Silo CPU (s) | 9.02 | 9.28 | 8.70 | 9.02 |
| Gateways CPU (s) | 14.78 | 15.56 | 16.47 | 15.56 |
| Control: Drops made | 0 | 0 | 0 | 0 |
| Control: Commands per second | 203 | 203 | 203 | 203 |
| Control: Commands failed | 0 | 0 | 0 | 0 |
| Control: Rejoins failed | 0 | 0 | 0 | 0 |
| Control: Rejoins without a place | 0 | 0 | 0 | 0 |
| Control: Connections ended | 0 | 0 | 0 | 0 |
| Control: Marks timed out | 0 | 0 | 0 | 0 |
| Control: Marks not sent | 0 | 0 | 0 | 0 |
| Control: Marks in a catch-up (%) | 0.0 | 0.0 | 0.0 | 0.0 |
| Control: Request to reply p50 (ms) | 3.8 | 3.8 | 3.5 | 3.8 |
| Control: Request to reply p95 (ms) | 7.9 | 8.0 | 8.4 | 8.0 |
| Control: Request to reply p99 (ms) | 10.6 | 11.7 | 14.2 | 11.7 |
| Control: Request to reply max (ms) | 23 | 91 | 51 | 51 |
| Control: Command to event p50 (ms) | 3.9 | 3.9 | 3.6 | 3.9 |
| Control: Command to event p95 (ms) | 7.9 | 8.2 | 8.4 | 8.2 |
| Control: Command to event p99 (ms) | 10.7 | 11.9 | 14.6 | 11.9 |
| Control: Command to event max (ms) | 30 | 91 | 31 | 31 |
| Control: Reconnect to marked event p50 (ms) | 4.0 | 4.6 | 4.8 | 4.6 |
| Control: Reconnect to marked event p95 (ms) | 8.3 | 8.5 | 8.7 | 8.5 |
| Control: Reconnect to marked event p99 (ms) | 11.6 | 12.6 | 19.3 | 12.6 |
| Control: Reconnect to marked event max (ms) | 12 | 14 | 20 | 14 |
| Control: Silo CPU (s) | 10.39 | 10.02 | 9.70 | 10.02 |
| Control: Gateways CPU (s) | 14.44 | 13.20 | 14.62 | 14.44 |

- Silo CPU per drop (ms): median -5.00 ms; the controls' spread divided by the drops: 3.44 ms.
- Gateways CPU per drop (ms): median 9.22 ms; the controls' spread divided by the drops: 7.11 ms.
- Silo KB allocated per drop: median 0.19 KB; the controls' spread divided by the drops: 0.65 KB.
- Gateways KB allocated per drop: median 25.46 KB; the controls' spread divided by the drops: 18.95 KB.

### Quiet (2, 5), adaptation off

| Figure | Run 1 | Run 2 | Run 3 | Median |
|---|---|---|---|---|
| Join per drop | 5.00 | 5.00 | 5.00 | 5.00 |
| Detach per drop | 5.00 | 5.00 | 5.00 | 5.00 |
| Sync per drop | 0.00 | 0.00 | 0.00 | 0.00 |
| Renew per drop | -2.60 | -2.48 | -2.62 | -2.60 |
| Command per drop | -0.09 | -0.11 | -0.14 | -0.11 |
| Grain calls per drop | 7.32 | 7.42 | 7.24 | 7.32 |
| Join per room left | 1.00 | 1.00 | 1.00 | 1.00 |
| Detach per room left | 1.00 | 1.00 | 1.00 | 1.00 |
| Grain calls per room left | 1.46 | 1.48 | 1.45 | 1.46 |
| Presence events per drop | 9.9 | 9.9 | 9.9 | 9.9 |
| Presence events per room left | 2.0 | 2.0 | 2.0 | 2.0 |
| Snapshots per drop | 5.00 | 5.00 | 5.00 | 5.00 |
| Snapshot KB per drop | 4.2 | 4.2 | 4.2 | 4.2 |
| Caught-up events per drop | 9.5 | 9.3 | 9.3 | 9.3 |
| Lost events per drop | 0.0 | 0.0 | 0.0 | 0.0 |
| Silo CPU per drop (ms) | 6.64 | 2.97 | -9.77 | 2.97 |
| Gateways CPU per drop (ms) | 24.45 | 11.02 | -0.16 | 11.02 |
| Silo KB allocated per drop | 30 | 25 | 12 | 25 |
| Gateways KB allocated per drop | 64 | 58 | 67 | 64 |
| Drops made | 200 | 200 | 200 | 200 |
| Commands per second | 1016 | 1016 | 1016 | 1016 |
| Commands failed | 6 | 3 | 3 | 3 |
| Rejoins failed | 0 | 0 | 0 | 0 |
| Rejoins without a place | 0 | 0 | 0 | 0 |
| Connections ended | 0 | 0 | 0 | 0 |
| Marks timed out | 0 | 0 | 0 | 0 |
| Marks not sent | 13 | 15 | 15 | 15 |
| Marks in a catch-up (%) | 89.2 | 86.9 | 87.1 | 87.1 |
| Request to reply p50 (ms) | 4.8 | 4.6 | 4.9 | 4.8 |
| Request to reply p95 (ms) | 11.2 | 11.2 | 11.7 | 11.2 |
| Request to reply p99 (ms) | 16.3 | 30.1 | 33.2 | 30.1 |
| Request to reply max (ms) | 125 | 221 | 83 | 125 |
| Command to event p50 (ms) | 5.1 | 4.8 | 5.1 | 5.1 |
| Command to event p95 (ms) | 11.6 | 11.8 | 12.0 | 11.8 |
| Command to event p99 (ms) | 19.2 | 31.4 | 33.3 | 31.4 |
| Command to event max (ms) | 125 | 222 | 83 | 125 |
| Reconnect to rejoined p50 (ms) | 9.8 | 8.9 | 10.6 | 9.8 |
| Reconnect to rejoined p95 (ms) | 18.7 | 32.4 | 39.8 | 32.4 |
| Reconnect to rejoined p99 (ms) | 35.9 | 41.6 | 49.5 | 41.6 |
| Reconnect to rejoined max (ms) | 61 | 224 | 50 | 61 |
| Reconnect to marked event p50 (ms) | 9.8 | 8.9 | 10.6 | 9.8 |
| Reconnect to marked event p95 (ms) | 18.7 | 32.4 | 40.5 | 32.4 |
| Reconnect to marked event p99 (ms) | 35.9 | 41.6 | 48.9 | 41.6 |
| Reconnect to marked event max (ms) | 61 | 224 | 50 | 61 |
| Silo CPU (s) | 20.02 | 17.48 | 16.98 | 17.48 |
| Gateways CPU (s) | 28.22 | 27.61 | 25.62 | 27.61 |
| Control: Drops made | 0 | 0 | 0 | 0 |
| Control: Commands per second | 1017 | 1017 | 1017 | 1017 |
| Control: Commands failed | 0 | 0 | 0 | 0 |
| Control: Rejoins failed | 0 | 0 | 0 | 0 |
| Control: Rejoins without a place | 0 | 0 | 0 | 0 |
| Control: Connections ended | 0 | 0 | 0 | 0 |
| Control: Marks timed out | 0 | 0 | 0 | 0 |
| Control: Marks not sent | 0 | 0 | 0 | 0 |
| Control: Marks in a catch-up (%) | 0.0 | 0.0 | 0.0 | 0.0 |
| Control: Request to reply p50 (ms) | 4.9 | 5.0 | 5.0 | 5.0 |
| Control: Request to reply p95 (ms) | 10.8 | 10.8 | 11.3 | 10.8 |
| Control: Request to reply p99 (ms) | 30.5 | 31.8 | 32.6 | 31.8 |
| Control: Request to reply max (ms) | 58 | 61 | 75 | 61 |
| Control: Command to event p50 (ms) | 5.1 | 5.2 | 5.2 | 5.2 |
| Control: Command to event p95 (ms) | 11.2 | 11.4 | 11.7 | 11.4 |
| Control: Command to event p99 (ms) | 31.7 | 33.5 | 32.9 | 32.9 |
| Control: Command to event max (ms) | 58 | 61 | 75 | 61 |
| Control: Reconnect to marked event p50 (ms) | 5.6 | 5.7 | 5.5 | 5.6 |
| Control: Reconnect to marked event p95 (ms) | 12.1 | 11.6 | 12.4 | 12.1 |
| Control: Reconnect to marked event p99 (ms) | 15.6 | 21.9 | 26.7 | 21.9 |
| Control: Reconnect to marked event max (ms) | 22 | 48 | 36 | 36 |
| Control: Silo CPU (s) | 18.69 | 16.89 | 18.94 | 18.69 |
| Control: Gateways CPU (s) | 23.33 | 25.41 | 25.66 | 25.41 |

- Silo CPU per drop (ms): median 2.97 ms; the controls' spread divided by the drops: 10.23 ms.
- Gateways CPU per drop (ms): median 11.02 ms; the controls' spread divided by the drops: 11.64 ms.
- Silo KB allocated per drop: median 25.17 KB; the controls' spread divided by the drops: 12.17 KB.
- Gateways KB allocated per drop: median 63.61 KB; the controls' spread divided by the drops: 7.30 KB.

### Quiet (50, 1), adaptation off

| Figure | Run 1 | Run 2 | Run 3 | Median |
|---|---|---|---|---|
| Join per drop | 1.00 | 1.00 | 1.00 | 1.00 |
| Detach per drop | 1.00 | 1.00 | 1.00 | 1.00 |
| Sync per drop | 0.00 | 0.00 | 0.00 | 0.00 |
| Renew per drop | 0.00 | 0.00 | 0.00 | 0.00 |
| Command per drop | 0.00 | 0.00 | 0.00 | 0.00 |
| Grain calls per drop | 2.00 | 2.00 | 2.00 | 2.00 |
| Join per room left | 1.00 | 1.00 | 1.00 | 1.00 |
| Detach per room left | 1.00 | 1.00 | 1.00 | 1.00 |
| Grain calls per room left | 2.00 | 2.00 | 2.00 | 2.00 |
| Presence events per drop | 96.9 | 96.6 | 96.8 | 96.8 |
| Presence events per room left | 96.9 | 96.6 | 96.8 | 96.8 |
| Snapshots per drop | 1.00 | 1.00 | 1.00 | 1.00 |
| Snapshot KB per drop | 3.0 | 3.0 | 3.0 | 3.0 |
| Caught-up events per drop | 2.2 | 2.4 | 2.3 | 2.3 |
| Lost events per drop | 0.0 | 0.0 | 0.0 | 0.0 |
| Silo CPU per drop (ms) | 3.98 | 8.12 | 3.28 | 3.98 |
| Gateways CPU per drop (ms) | 15.31 | 34.30 | 11.25 | 15.31 |
| Silo KB allocated per drop | 32 | 31 | 31 | 31 |
| Gateways KB allocated per drop | 87 | 81 | 90 | 87 |
| Drops made | 200 | 200 | 200 | 200 |
| Commands per second | 11 | 11 | 11 | 11 |
| Commands failed | 0 | 0 | 0 | 0 |
| Rejoins failed | 0 | 0 | 0 | 0 |
| Rejoins without a place | 0 | 0 | 0 | 0 |
| Connections ended | 0 | 0 | 0 | 0 |
| Marks timed out | 0 | 0 | 0 | 0 |
| Marks not sent | 0 | 0 | 0 | 0 |
| Marks in a catch-up (%) | 65.0 | 65.0 | 66.0 | 65.0 |
| Request to reply p50 (ms) | 3.1 | 2.9 | 3.3 | 3.1 |
| Request to reply p95 (ms) | 7.8 | 8.3 | 8.5 | 8.3 |
| Request to reply p99 (ms) | 9.6 | 10.2 | 9.9 | 9.9 |
| Request to reply max (ms) | 14 | 20 | 15 | 15 |
| Command to event p50 (ms) | 3.4 | 3.2 | 3.7 | 3.4 |
| Command to event p95 (ms) | 8.6 | 9.1 | 9.2 | 9.1 |
| Command to event p99 (ms) | 17.2 | 16.7 | 17.6 | 17.2 |
| Command to event max (ms) | 20 | 20 | 22 | 20 |
| Reconnect to rejoined p50 (ms) | 7.3 | 8.0 | 7.7 | 7.7 |
| Reconnect to rejoined p95 (ms) | 12.7 | 11.9 | 12.0 | 12.0 |
| Reconnect to rejoined p99 (ms) | 18.7 | 17.2 | 15.0 | 17.2 |
| Reconnect to rejoined max (ms) | 19 | 17 | 17 | 17 |
| Reconnect to marked event p50 (ms) | 7.6 | 8.0 | 7.8 | 7.8 |
| Reconnect to marked event p95 (ms) | 12.7 | 11.9 | 12.1 | 12.1 |
| Reconnect to marked event p99 (ms) | 17.6 | 17.2 | 15.0 | 17.2 |
| Reconnect to marked event max (ms) | 19 | 17 | 17 | 17 |
| Silo CPU (s) | 4.17 | 3.78 | 4.05 | 4.05 |
| Gateways CPU (s) | 12.11 | 11.33 | 11.12 | 11.33 |
| Control: Drops made | 0 | 0 | 0 | 0 |
| Control: Commands per second | 11 | 11 | 11 | 11 |
| Control: Commands failed | 0 | 0 | 0 | 0 |
| Control: Rejoins failed | 0 | 0 | 0 | 0 |
| Control: Rejoins without a place | 0 | 0 | 0 | 0 |
| Control: Connections ended | 0 | 0 | 0 | 0 |
| Control: Marks timed out | 0 | 0 | 0 | 0 |
| Control: Marks not sent | 0 | 0 | 0 | 0 |
| Control: Marks in a catch-up (%) | 0.0 | 0.0 | 0.0 | 0.0 |
| Control: Request to reply p50 (ms) | 4.6 | 1.2 | 4.4 | 4.4 |
| Control: Request to reply p95 (ms) | 8.9 | 6.0 | 8.6 | 8.6 |
| Control: Request to reply p99 (ms) | 11.0 | 9.3 | 10.5 | 10.5 |
| Control: Request to reply max (ms) | 16 | 22 | 14 | 16 |
| Control: Command to event p50 (ms) | 5.0 | 1.4 | 4.8 | 4.8 |
| Control: Command to event p95 (ms) | 10.2 | 7.4 | 9.6 | 9.6 |
| Control: Command to event p99 (ms) | 16.7 | 18.4 | 15.5 | 16.7 |
| Control: Command to event max (ms) | 19 | 22 | 19 | 19 |
| Control: Reconnect to marked event p50 (ms) | 4.9 | 1.3 | 5.1 | 4.9 |
| Control: Reconnect to marked event p95 (ms) | 8.8 | 2.6 | 9.4 | 8.8 |
| Control: Reconnect to marked event p99 (ms) | 11.1 | 6.6 | 13.8 | 11.1 |
| Control: Reconnect to marked event max (ms) | 13 | 22 | 14 | 14 |
| Control: Silo CPU (s) | 3.38 | 2.16 | 3.39 | 3.38 |
| Control: Gateways CPU (s) | 9.05 | 4.47 | 8.88 | 8.88 |

- Silo CPU per drop (ms): median 3.98 ms; the controls' spread divided by the drops: 6.17 ms.
- Gateways CPU per drop (ms): median 15.31 ms; the controls' spread divided by the drops: 22.89 ms.
- Silo KB allocated per drop: median 31.49 KB; the controls' spread divided by the drops: 4.01 KB.
- Gateways KB allocated per drop: median 86.67 KB; the controls' spread divided by the drops: 3.25 KB.

### Quiet (50, 5), adaptation off

| Figure | Run 1 | Run 2 | Run 3 | Median |
|---|---|---|---|---|
| Join per drop | 5.00 | 5.00 | 5.00 | 5.00 |
| Detach per drop | 5.00 | 5.00 | 5.00 | 5.00 |
| Sync per drop | 0.00 | 0.00 | 0.00 | 0.00 |
| Renew per drop | 0.00 | 0.00 | 0.00 | 0.00 |
| Command per drop | 0.00 | 0.00 | 0.00 | 0.00 |
| Grain calls per drop | 10.00 | 10.00 | 10.00 | 10.00 |
| Join per room left | 1.00 | 1.00 | 1.00 | 1.00 |
| Detach per room left | 1.00 | 1.00 | 1.00 | 1.00 |
| Grain calls per room left | 2.00 | 2.00 | 2.00 | 2.00 |
| Presence events per drop | 484.2 | 483.4 | 483.6 | 483.6 |
| Presence events per room left | 96.8 | 96.7 | 96.7 | 96.7 |
| Snapshots per drop | 5.00 | 5.00 | 5.00 | 5.00 |
| Snapshot KB per drop | 15.3 | 15.4 | 15.3 | 15.3 |
| Caught-up events per drop | 12.6 | 13.1 | 12.9 | 12.9 |
| Lost events per drop | 0.0 | 0.0 | 0.0 | 0.0 |
| Silo CPU per drop (ms) | 5.16 | -2.19 | 0.00 | 0.00 |
| Gateways CPU per drop (ms) | 38.20 | 30.62 | 36.95 | 36.95 |
| Silo KB allocated per drop | 154 | 154 | 154 | 154 |
| Gateways KB allocated per drop | 355 | 355 | 356 | 355 |
| Drops made | 200 | 200 | 200 | 200 |
| Commands per second | 57 | 57 | 57 | 57 |
| Commands failed | 0 | 0 | 0 | 0 |
| Rejoins failed | 0 | 0 | 0 | 0 |
| Rejoins without a place | 0 | 0 | 0 | 0 |
| Connections ended | 0 | 0 | 0 | 0 |
| Marks timed out | 0 | 0 | 0 | 0 |
| Marks not sent | 0 | 0 | 0 | 0 |
| Marks in a catch-up (%) | 91.9 | 92.5 | 90.8 | 91.9 |
| Request to reply p50 (ms) | 3.7 | 3.8 | 3.7 | 3.7 |
| Request to reply p95 (ms) | 9.7 | 9.8 | 9.8 | 9.8 |
| Request to reply p99 (ms) | 12.5 | 13.3 | 13.8 | 13.3 |
| Request to reply max (ms) | 20 | 20 | 27 | 20 |
| Command to event p50 (ms) | 4.0 | 4.1 | 4.0 | 4.0 |
| Command to event p95 (ms) | 10.7 | 10.8 | 11.0 | 10.8 |
| Command to event p99 (ms) | 20.1 | 19.2 | 20.8 | 20.1 |
| Command to event max (ms) | 26 | 30 | 30 | 30 |
| Reconnect to rejoined p50 (ms) | 12.4 | 13.5 | 12.7 | 12.7 |
| Reconnect to rejoined p95 (ms) | 19.5 | 20.3 | 20.7 | 20.3 |
| Reconnect to rejoined p99 (ms) | 24.6 | 24.6 | 33.1 | 24.6 |
| Reconnect to rejoined max (ms) | 34 | 27 | 37 | 34 |
| Reconnect to marked event p50 (ms) | 12.4 | 13.5 | 12.7 | 12.7 |
| Reconnect to marked event p95 (ms) | 19.5 | 20.3 | 20.7 | 20.3 |
| Reconnect to marked event p99 (ms) | 24.6 | 24.6 | 33.1 | 24.6 |
| Reconnect to marked event max (ms) | 34 | 27 | 37 | 34 |
| Silo CPU (s) | 6.88 | 5.97 | 6.05 | 6.05 |
| Gateways CPU (s) | 23.81 | 23.33 | 25.08 | 23.81 |
| Control: Drops made | 0 | 0 | 0 | 0 |
| Control: Commands per second | 57 | 57 | 57 | 57 |
| Control: Commands failed | 0 | 0 | 0 | 0 |
| Control: Rejoins failed | 0 | 0 | 0 | 0 |
| Control: Rejoins without a place | 0 | 0 | 0 | 0 |
| Control: Connections ended | 0 | 0 | 0 | 0 |
| Control: Marks timed out | 0 | 0 | 0 | 0 |
| Control: Marks not sent | 0 | 0 | 0 | 0 |
| Control: Marks in a catch-up (%) | 0.0 | 0.0 | 0.0 | 0.0 |
| Control: Request to reply p50 (ms) | 5.6 | 5.6 | 5.6 | 5.6 |
| Control: Request to reply p95 (ms) | 10.8 | 11.2 | 11.7 | 11.2 |
| Control: Request to reply p99 (ms) | 13.1 | 13.4 | 15.1 | 13.4 |
| Control: Request to reply max (ms) | 21 | 64 | 68 | 64 |
| Control: Command to event p50 (ms) | 6.0 | 6.0 | 6.0 | 6.0 |
| Control: Command to event p95 (ms) | 11.6 | 12.0 | 12.4 | 12.0 |
| Control: Command to event p99 (ms) | 19.2 | 19.3 | 20.3 | 19.3 |
| Control: Command to event max (ms) | 25 | 64 | 76 | 64 |
| Control: Reconnect to marked event p50 (ms) | 8.4 | 8.0 | 8.1 | 8.1 |
| Control: Reconnect to marked event p95 (ms) | 12.9 | 13.1 | 14.2 | 13.1 |
| Control: Reconnect to marked event p99 (ms) | 19.6 | 15.5 | 17.1 | 17.1 |
| Control: Reconnect to marked event max (ms) | 21 | 20 | 17 | 20 |
| Control: Silo CPU (s) | 5.84 | 6.41 | 6.05 | 6.05 |
| Control: Gateways CPU (s) | 16.17 | 17.20 | 17.69 | 17.20 |

- Silo CPU per drop (ms): median 0.00 ms; the controls' spread divided by the drops: 2.81 ms.
- Gateways CPU per drop (ms): median 36.95 ms; the controls' spread divided by the drops: 7.58 ms.
- Silo KB allocated per drop: median 154.08 KB; the controls' spread divided by the drops: 7.95 KB.
- Gateways KB allocated per drop: median 355.39 KB; the controls' spread divided by the drops: 3.34 KB.

### Busy (50, 1), every 40 ms, adaptation off: one pair, for section 6

| Figure | Run 1 | Median |
|---|---|---|
| Join per drop | 1.00 | 1.00 |
| Detach per drop | 1.00 | 1.00 |
| Sync per drop | 0.00 | 0.00 |
| Renew per drop | 0.00 | 0.00 |
| Command per drop | 0.00 | 0.00 |
| Grain calls per drop | 2.00 | 2.00 |
| Join per room left | 1.00 | 1.00 |
| Detach per room left | 1.00 | 1.00 |
| Grain calls per room left | 2.00 | 2.00 |
| Presence events per drop | 96.9 | 96.9 |
| Presence events per room left | 96.9 | 96.9 |
| Snapshots per drop | 1.00 | 1.00 |
| Snapshot KB per drop | 15.5 | 15.5 |
| Caught-up events per drop | 99.7 | 99.7 |
| Lost events per drop | 25.8 | 25.8 |
| Silo CPU per drop (ms) | 3.28 | 3.28 |
| Gateways CPU per drop (ms) | 0.08 | 0.08 |
| Silo KB allocated per drop | 164 | 164 |
| Gateways KB allocated per drop | 90 | 90 |
| Drops made | 200 | 200 |
| Commands per second | 1003 | 1003 |
| Commands failed | 1 | 1 |
| Rejoins failed | 0 | 0 |
| Rejoins without a place | 0 | 0 |
| Connections ended | 0 | 0 |
| Marks timed out | 0 | 0 |
| Marks not sent | 0 | 0 |
| Marks in a catch-up (%) | 44.5 | 44.5 |
| Request to reply p50 (ms) | 7.0 | 7.0 |
| Request to reply p95 (ms) | 54.7 | 54.7 |
| Request to reply p99 (ms) | 96.9 | 96.9 |
| Request to reply max (ms) | 357 | 357 |
| Command to event p50 (ms) | 7.2 | 7.2 |
| Command to event p95 (ms) | 55.2 | 55.2 |
| Command to event p99 (ms) | 98.4 | 98.4 |
| Command to event max (ms) | 365 | 365 |
| Reconnect to rejoined p50 (ms) | 8.3 | 8.3 |
| Reconnect to rejoined p95 (ms) | 125.9 | 125.9 |
| Reconnect to rejoined p99 (ms) | 246.0 | 246.0 |
| Reconnect to rejoined max (ms) | 250 | 250 |
| Reconnect to marked event p50 (ms) | 10.3 | 10.3 |
| Reconnect to marked event p95 (ms) | 125.9 | 125.9 |
| Reconnect to marked event p99 (ms) | 250.3 | 250.3 |
| Reconnect to marked event max (ms) | 270 | 270 |
| Silo CPU (s) | 171.22 | 171.22 |
| Gateways CPU (s) | 97.30 | 97.30 |
| Control: Drops made | 0 | 0 |
| Control: Commands per second | 1003 | 1003 |
| Control: Commands failed | 0 | 0 |
| Control: Rejoins failed | 0 | 0 |
| Control: Rejoins without a place | 0 | 0 |
| Control: Connections ended | 0 | 0 |
| Control: Marks timed out | 0 | 0 |
| Control: Marks not sent | 0 | 0 |
| Control: Marks in a catch-up (%) | 0.0 | 0.0 |
| Control: Request to reply p50 (ms) | 6.0 | 6.0 |
| Control: Request to reply p95 (ms) | 37.7 | 37.7 |
| Control: Request to reply p99 (ms) | 83.5 | 83.5 |
| Control: Request to reply max (ms) | 316 | 316 |
| Control: Command to event p50 (ms) | 6.2 | 6.2 |
| Control: Command to event p95 (ms) | 37.9 | 37.9 |
| Control: Command to event p99 (ms) | 84.5 | 84.5 |
| Control: Command to event max (ms) | 327 | 327 |
| Control: Reconnect to marked event p50 (ms) | 6.2 | 6.2 |
| Control: Reconnect to marked event p95 (ms) | 55.0 | 55.0 |
| Control: Reconnect to marked event p99 (ms) | 177.7 | 177.7 |
| Control: Reconnect to marked event max (ms) | 209 | 209 |
| Control: Silo CPU (s) | 170.56 | 170.56 |
| Control: Gateways CPU (s) | 97.28 | 97.28 |

### Extra: busy (50, 5) every 200 ms, default collector

| Figure | Run 1 | Run 2 | Run 3 | Median |
|---|---|---|---|---|
| Join per drop | 5.00 | 5.00 | 5.00 | 5.00 |
| Detach per drop | 5.00 | 5.00 | 5.00 | 5.00 |
| Sync per drop | 0.00 | 0.00 | 0.00 | 0.00 |
| Renew per drop | 0.00 | 0.00 | 0.00 | 0.00 |
| Command per drop | 0.00 | 0.00 | 0.00 | 0.00 |
| Grain calls per drop | 10.00 | 10.00 | 10.00 | 10.00 |
| Join per room left | 1.00 | 1.00 | 1.00 | 1.00 |
| Detach per room left | 1.00 | 1.00 | 1.00 | 1.00 |
| Grain calls per room left | 2.00 | 2.00 | 2.00 | 2.00 |
| Presence events per drop | 484.3 | 483.6 | 483.8 | 483.8 |
| Presence events per room left | 96.9 | 96.7 | 96.8 | 96.8 |
| Snapshots per drop | 5.00 | 5.00 | 5.00 | 5.00 |
| Snapshot KB per drop | 30.7 | 30.8 | 30.8 | 30.8 |
| Caught-up events per drop | 133.1 | 133.7 | 134.1 | 133.7 |
| Lost events per drop | 0.0 | 0.0 | 0.0 | 0.0 |
| Silo CPU per drop (ms) | -3.67 | 41.56 | 38.75 | 38.75 |
| Gateways CPU per drop (ms) | 6.09 | 37.58 | -81.95 | 6.09 |
| Silo KB allocated per drop | 1184 | 562 | 205 | 562 |
| Gateways KB allocated per drop | 423 | 424 | 437 | 424 |
| Drops made | 200 | 200 | 200 | 200 |
| Commands per second | 1017 | 1017 | 1017 | 1017 |
| Commands failed | 1 | 3 | 4 | 3 |
| Rejoins failed | 0 | 0 | 0 | 0 |
| Rejoins without a place | 0 | 0 | 0 | 0 |
| Connections ended | 0 | 0 | 0 | 0 |
| Marks timed out | 0 | 0 | 0 | 0 |
| Marks not sent | 0 | 0 | 0 | 0 |
| Marks in a catch-up (%) | 79.5 | 78.6 | 75.5 | 78.6 |
| Request to reply p50 (ms) | 7.2 | 6.8 | 11.1 | 7.2 |
| Request to reply p95 (ms) | 26.0 | 20.9 | 90.0 | 26.0 |
| Request to reply p99 (ms) | 36.6 | 30.6 | 523.1 | 36.6 |
| Request to reply max (ms) | 130 | 97 | 1232 | 130 |
| Command to event p50 (ms) | 7.6 | 7.2 | 11.9 | 7.6 |
| Command to event p95 (ms) | 26.7 | 21.6 | 91.7 | 26.7 |
| Command to event p99 (ms) | 37.1 | 32.0 | 528.0 | 37.1 |
| Command to event max (ms) | 131 | 97 | 1281 | 131 |
| Reconnect to rejoined p50 (ms) | 15.3 | 13.4 | 20.5 | 15.3 |
| Reconnect to rejoined p95 (ms) | 47.5 | 32.7 | 47.1 | 47.1 |
| Reconnect to rejoined p99 (ms) | 56.7 | 54.4 | 56.8 | 56.7 |
| Reconnect to rejoined max (ms) | 145 | 59 | 63 | 63 |
| Reconnect to marked event p50 (ms) | 15.3 | 13.5 | 20.7 | 15.3 |
| Reconnect to marked event p95 (ms) | 47.5 | 36.2 | 47.1 | 47.1 |
| Reconnect to marked event p99 (ms) | 56.6 | 54.3 | 56.8 | 56.6 |
| Reconnect to marked event max (ms) | 145 | 70 | 63 | 70 |
| Silo CPU (s) | 68.47 | 73.38 | 74.36 | 73.38 |
| Gateways CPU (s) | 75.98 | 82.67 | 74.44 | 75.98 |
| Control: Drops made | 0 | 0 | 0 | 0 |
| Control: Commands per second | 1017 | 1017 | 1017 | 1017 |
| Control: Commands failed | 0 | 0 | 0 | 0 |
| Control: Rejoins failed | 0 | 0 | 0 | 0 |
| Control: Rejoins without a place | 0 | 0 | 0 | 0 |
| Control: Connections ended | 0 | 0 | 0 | 0 |
| Control: Marks timed out | 0 | 0 | 0 | 0 |
| Control: Marks not sent | 0 | 0 | 0 | 0 |
| Control: Marks in a catch-up (%) | 0.0 | 0.0 | 0.0 | 0.0 |
| Control: Request to reply p50 (ms) | 7.4 | 7.3 | 4.4 | 7.3 |
| Control: Request to reply p95 (ms) | 28.0 | 26.4 | 17.9 | 26.4 |
| Control: Request to reply p99 (ms) | 41.1 | 40.6 | 62.2 | 41.1 |
| Control: Request to reply max (ms) | 126 | 170 | 203 | 170 |
| Control: Command to event p50 (ms) | 7.8 | 7.7 | 4.8 | 7.7 |
| Control: Command to event p95 (ms) | 29.3 | 27.3 | 19.0 | 27.3 |
| Control: Command to event p99 (ms) | 43.2 | 41.4 | 64.2 | 43.2 |
| Control: Command to event max (ms) | 126 | 173 | 209 | 173 |
| Control: Reconnect to marked event p50 (ms) | 9.7 | 8.9 | 5.9 | 8.9 |
| Control: Reconnect to marked event p95 (ms) | 32.8 | 29.4 | 25.0 | 29.4 |
| Control: Reconnect to marked event p99 (ms) | 49.3 | 41.0 | 40.6 | 41.0 |
| Control: Reconnect to marked event max (ms) | 52 | 47 | 53 | 52 |
| Control: Silo CPU (s) | 69.20 | 65.06 | 66.61 | 66.61 |
| Control: Gateways CPU (s) | 74.77 | 75.16 | 90.83 | 75.16 |

- Silo CPU per drop (ms): median 38.75 ms; the controls' spread divided by the drops: 20.70 ms.
- Gateways CPU per drop (ms): median 6.09 ms; the controls' spread divided by the drops: 80.31 ms.
- Silo KB allocated per drop: median 561.69 KB; the controls' spread divided by the drops: 493.69 KB.
- Gateways KB allocated per drop: median 423.58 KB; the controls' spread divided by the drops: 6.66 KB.
Bytes allocated are compared only between runs with --gc-adaptation-off (AGENTS.md); these runs had the default collector.

### Extra: busy (50, 5) every 50 ms, default collector (does not hold: section 2)

| Figure | Run 1 | Run 2 | Run 3 | Median |
|---|---|---|---|---|
| Join per drop | 5.00 | 5.00 | 5.00 | 5.00 |
| Detach per drop | 5.00 | 5.00 | 5.00 | 5.00 |
| Sync per drop | 0.00 | 0.00 | 0.00 | 0.00 |
| Renew per drop | 0.00 | 0.00 | 0.00 | 0.00 |
| Command per drop | 19.29 | -22.27 | 33.82 | 19.29 |
| Grain calls per drop | 29.29 | -12.27 | 43.82 | 29.29 |
| Join per room left | 1.00 | 1.00 | 1.00 | 1.00 |
| Detach per room left | 1.00 | 1.00 | 1.00 | 1.00 |
| Grain calls per room left | 5.86 | -2.45 | 8.76 | 5.86 |
| Presence events per drop | 484.2 | 483.5 | 483.6 | 483.6 |
| Presence events per room left | 96.8 | 96.7 | 96.7 | 96.7 |
| Snapshots per drop | 5.00 | 5.00 | 5.00 | 5.00 |
| Snapshot KB per drop | 65.1 | 65.9 | 61.4 | 65.1 |
| Caught-up events per drop | 401.3 | 407.8 | 372.9 | 401.3 |
| Lost events per drop | 2.9 | 1.5 | 0.2 | 1.5 |
| Silo CPU per drop (ms) | -19.77 | -38.52 | 12.50 | -19.77 |
| Gateways CPU per drop (ms) | 16.72 | 41.33 | 17.19 | 17.19 |
| Silo KB allocated per drop | 75528 | -90401 | 118660 | 75528 |
| Gateways KB allocated per drop | 1044 | -184 | 1484 | 1044 |
| Drops made | 200 | 200 | 200 | 200 |
| Commands per second | 4016 | 4016 | 4016 | 4016 |
| Commands failed | 20 | 21 | 17 | 20 |
| Rejoins failed | 0 | 0 | 0 | 0 |
| Rejoins without a place | 0 | 0 | 0 | 0 |
| Connections ended | 0 | 0 | 0 | 0 |
| Marks timed out | 0 | 0 | 0 | 0 |
| Marks not sent | 0 | 0 | 0 | 0 |
| Marks in a catch-up (%) | 68.9 | 73.1 | 73.5 | 73.1 |
| Request to reply p50 (ms) | 57.4 | 55.0 | 61.4 | 57.4 |
| Request to reply p95 (ms) | 178.2 | 194.8 | 193.5 | 193.5 |
| Request to reply p99 (ms) | 274.1 | 309.9 | 291.6 | 291.6 |
| Request to reply max (ms) | 690 | 631 | 711 | 690 |
| Command to event p50 (ms) | 57.8 | 55.2 | 61.6 | 57.8 |
| Command to event p95 (ms) | 178.7 | 195.4 | 194.3 | 194.3 |
| Command to event p99 (ms) | 274.5 | 309.5 | 292.1 | 292.1 |
| Command to event max (ms) | 698 | 632 | 724 | 698 |
| Reconnect to rejoined p50 (ms) | 179.2 | 195.0 | 202.6 | 195.0 |
| Reconnect to rejoined p95 (ms) | 354.5 | 350.6 | 392.6 | 354.5 |
| Reconnect to rejoined p99 (ms) | 635.4 | 482.0 | 542.4 | 542.4 |
| Reconnect to rejoined max (ms) | 643 | 658 | 667 | 658 |
| Reconnect to marked event p50 (ms) | 192.4 | 200.4 | 206.1 | 200.4 |
| Reconnect to marked event p95 (ms) | 354.5 | 350.6 | 396.4 | 354.5 |
| Reconnect to marked event p99 (ms) | 635.3 | 481.9 | 542.3 | 542.3 |
| Reconnect to marked event max (ms) | 643 | 658 | 667 | 658 |
| Silo CPU (s) | 289.97 | 285.86 | 269.67 | 285.86 |
| Gateways CPU (s) | 146.83 | 154.11 | 144.69 | 146.83 |
| Control: Drops made | 0 | 0 | 0 | 0 |
| Control: Commands per second | 4017 | 4017 | 4017 | 4017 |
| Control: Commands failed | 0 | 0 | 0 | 0 |
| Control: Rejoins failed | 0 | 0 | 0 | 0 |
| Control: Rejoins without a place | 0 | 0 | 0 | 0 |
| Control: Connections ended | 0 | 0 | 0 | 0 |
| Control: Marks timed out | 0 | 0 | 0 | 0 |
| Control: Marks not sent | 0 | 0 | 0 | 0 |
| Control: Marks in a catch-up (%) | 0.0 | 0.0 | 0.0 | 0.0 |
| Control: Request to reply p50 (ms) | 58.5 | 54.0 | 73.6 | 58.5 |
| Control: Request to reply p95 (ms) | 194.3 | 177.5 | 596.4 | 194.3 |
| Control: Request to reply p99 (ms) | 302.2 | 268.3 | 945.3 | 302.2 |
| Control: Request to reply max (ms) | 689 | 917 | 2976 | 917 |
| Control: Command to event p50 (ms) | 59.0 | 54.3 | 73.9 | 59.0 |
| Control: Command to event p95 (ms) | 194.3 | 177.4 | 597.4 | 194.3 |
| Control: Command to event p99 (ms) | 302.5 | 269.0 | 944.6 | 302.5 |
| Control: Command to event max (ms) | 691 | 935 | 2983 | 935 |
| Control: Reconnect to marked event p50 (ms) | 72.1 | 63.6 | 78.0 | 72.1 |
| Control: Reconnect to marked event p95 (ms) | 166.2 | 186.3 | 276.7 | 186.3 |
| Control: Reconnect to marked event p99 (ms) | 228.1 | 280.4 | 455.0 | 280.4 |
| Control: Reconnect to marked event max (ms) | 299 | 293 | 523 | 299 |
| Control: Silo CPU (s) | 293.92 | 293.56 | 267.17 | 293.56 |
| Control: Gateways CPU (s) | 143.48 | 145.84 | 141.25 | 143.48 |

- Silo CPU per drop (ms): median -19.77 ms; the controls' spread divided by the drops: 133.75 ms.
- Gateways CPU per drop (ms): median 17.19 ms; the controls' spread divided by the drops: 22.97 ms.
- Silo KB allocated per drop: median 75527.67 KB; the controls' spread divided by the drops: 406574.76 KB.
- Gateways KB allocated per drop: median 1043.89 KB; the controls' spread divided by the drops: 3168.34 KB.
Bytes allocated are compared only between runs with --gc-adaptation-off (AGENTS.md); these runs had the default collector.

### `run --only small`, inbox at QoS 0

| Figure | Run 1 | Run 2 | Run 3 | Median |
|---|---|---|---|---|
| Setup (s) | 2.8 | 2.0 | 2.2 | 2.2 |
| Commands completed | 29,559 | 29,535 | 29,895 | 29,559 |
| Commands per second | 985 | 984 | 996 | 985 |
| Commands failed | 0 | 0 | 0 | 0 |
| Deliveries missing | 0 | 0 | 0 | 0 |
| Deliveries duplicated | 0 | 0 | 0 | 0 |
| Deliveries not expected | 0 | 0 | 0 | 0 |
| Connections ended | 0 | 0 | 0 | 0 |
| Request to reply p50 (ms) | 4.1 | 4.7 | 4.7 | 4.7 |
| Request to reply p95 (ms) | 10.8 | 12.3 | 11.7 | 11.7 |
| Request to reply p99 (ms) | 15.8 | 16.7 | 21.9 | 16.7 |
| Request to reply max (ms) | 122 | 33 | 52 | 52 |
| Command to event p50 (ms) | 4.4 | 5.0 | 5.0 | 5.0 |
| Command to event p95 (ms) | 11.0 | 12.8 | 12.0 | 12.0 |
| Command to event p99 (ms) | 15.4 | 17.6 | 23.3 | 17.6 |
| Command to event max (ms) | 43 | 33 | 52 | 43 |
| Gateways: CPU (s) | 13.5 | 11.2 | 11.9 | 11.9 |
| Gateways: allocated (MB) | 414.5 | 414.3 | 416.7 | 414.5 |
| Gateways: collections | 2 | 2 | 2 | 2 |
| Gateways: collections of generation 2 | 0 | 0 | 0 | 0 |
| Gateways: paused (ms) | 21 | 19 | 15 | 19 |
| Silo: CPU (s) | 7.5 | 7.7 | 7.8 | 7.7 |
| Silo: allocated (MB) | 1608.4 | 1608.3 | 1629.9 | 1608.4 |
| Silo: collections | 13 | 13 | 13 | 13 |
| Silo: collections of generation 2 | 0 | 0 | 0 | 0 |
| Silo: paused (ms) | 56 | 56 | 66 | 56 |
| Counters read after (s) | 30.1 | 30.0 | 30.1 | 30.1 |
| Gateways, afterwards: CPU (s) | 0.0 | 0.0 | 0.0 | 0.0 |
| Silo, afterwards: CPU (s) | 0.1 | 0.0 | 0.0 | 0.0 |
| Afterwards (s) | 1.1 | 1.1 | 1.0 | 1.1 |
| Silo memory per room (KB) | 9.6 | 9.6 | 9.6 | 9.6 |
| Gateway memory per connection (KB) | 13.7 | 13.7 | 13.7 | 13.7 |

### `run --only small`, inbox at QoS 1

| Figure | Run 1 | Run 2 | Run 3 | Median |
|---|---|---|---|---|
| Setup (s) | 2.6 | 2.2 | 2.2 | 2.2 |
| Commands completed | 29,785 | 29,828 | 29,687 | 29,785 |
| Commands per second | 993 | 994 | 990 | 993 |
| Commands failed | 0 | 0 | 0 | 0 |
| Deliveries missing | 0 | 0 | 0 | 0 |
| Deliveries duplicated | 0 | 0 | 0 | 0 |
| Deliveries not expected | 0 | 0 | 0 | 0 |
| Connections ended | 0 | 0 | 0 | 0 |
| Request to reply p50 (ms) | 5.6 | 5.7 | 5.8 | 5.7 |
| Request to reply p95 (ms) | 13.5 | 15.5 | 13.8 | 13.8 |
| Request to reply p99 (ms) | 24.7 | 20.7 | 18.3 | 20.7 |
| Request to reply max (ms) | 34 | 30 | 38 | 34 |
| Command to event p50 (ms) | 6.0 | 5.9 | 6.1 | 6.0 |
| Command to event p95 (ms) | 14.4 | 16.1 | 14.3 | 14.4 |
| Command to event p99 (ms) | 24.2 | 23.5 | 18.7 | 23.5 |
| Command to event max (ms) | 34 | 30 | 38 | 34 |
| Gateways: CPU (s) | 13.0 | 13.8 | 13.1 | 13.1 |
| Gateways: allocated (MB) | 418.0 | 419.4 | 417.3 | 418.0 |
| Gateways: collections | 4 | 2 | 2 | 2 |
| Gateways: collections of generation 2 | 1 | 0 | 0 | 0 |
| Gateways: paused (ms) | 31 | 16 | 15 | 16 |
| Silo: CPU (s) | 6.6 | 7.3 | 7.2 | 7.2 |
| Silo: allocated (MB) | 1622.9 | 1626.0 | 1615.4 | 1622.9 |
| Silo: collections | 13 | 13 | 13 | 13 |
| Silo: collections of generation 2 | 0 | 0 | 0 | 0 |
| Silo: paused (ms) | 51 | 53 | 60 | 53 |
| Counters read after (s) | 30.0 | 30.0 | 30.0 | 30.0 |
| Gateways, afterwards: CPU (s) | 0.0 | 0.1 | 0.0 | 0.0 |
| Silo, afterwards: CPU (s) | 0.0 | 0.0 | 0.0 | 0.0 |
| Afterwards (s) | 1.0 | 1.1 | 1.0 | 1.0 |
| Silo memory per room (KB) | 9.6 | 9.6 | 9.6 | 9.6 |
| Gateway memory per connection (KB) | 13.7 | 13.7 | 13.7 | 13.7 |
