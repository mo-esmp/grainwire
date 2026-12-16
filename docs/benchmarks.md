# Benchmarks

GrainWire v1 is designed for rooms of **up to about 1,000 members**. A member count alone is not
a capacity promise, so this page states the workloads, the machine, and what was measured.
Run it yourself:

```bash
dotnet run -c Release --project bench/GrainWire.Bench -- run --rooms 5000 --members 1000 --seconds 30
dotnet run -c Release --project bench/GrainWire.Bench -- run --runs 3
dotnet run -c Release --project bench/GrainWire.Bench -- idle
dotnet run -c Release --project bench/GrainWire.Bench -- floor-run
dotnet run -c Release --project bench/GrainWire.Bench -- drops --members 50 --rooms-per-player 5 --runs 3
```

The benchmark starts one Orleans silo and two standalone gateways as separate processes, and
drives them with real MQTT clients over WebSockets. `run --runs 3` repeats the workloads in fresh
processes and prints every run with the medians; `idle` and `floor-run` measure what an idle
connection costs. The remarks at the top of `bench/GrainWire.Bench/Program.cs` list every option.

`drops` measures what a connection that drops for a few seconds costs: players lose their link with no DISCONNECT,
come back, and rejoin their rooms from their place, against a control run without drops.
**[What a dropped connection costs today](drops-benchmark.md)** (2026-12-16) has the first pass. Per room left, a
5-second drop costs a `Detach` and a `Join` grain call, a `reconnecting` and an `online` presence event to every
other member, and a snapshot. The gateways spend 13 to 33 ms of CPU time per drop in rooms of 50. In rooms of 50
at 25 commands a second, a drop loses 27 events beyond what the catch-up holds.

## Checked again (2026-12-16): latency in many small rooms

A later run of "many small rooms" at inbox QoS 0 gave a "request to reply" p50 of 4.7 ms and a p95 of 11.7 ms,
against 1.3 ms and 5.0 ms below ([the drops benchmark](drops-benchmark.md), section 5). Between the two, the
gateway moved to MqttWire 0.1.0-preview.6 and gained gateway-wide limits. This check measured both commits again. **There is no regression.** On a quiet
machine both commits give a p50 of 1.1 to 1.4 ms. The difference came from the machine: some runs on it are fast
and some are slow, and the slow runs come from a busy machine, not from the code.

- **Commits:** `962ae71`, the commit measured on 2026-11-29 (MqttWire 0.1.0-preview.3), and `main` at `ce81f0d`
  (MqttWire 0.1.0-preview.6, with the gateway-wide limits).
- **The same benchmark source on both sides:** `bench/GrainWire.Bench` at `ce81f0d`, unchanged since the 2026-11-29
  report, was copied into a checkout of `962ae71`. It builds there unchanged.
- **Method:** `run --runs 3 --only small` (5,000 rooms of 2, rate 1, 30 s), seven sets of three runs. Each run
  started fresh processes, and the sets ran one at a time in this order: old A, old B, new A, new B, old C, new C,
  old D. The four old sets measure the old commit against itself; a difference smaller than their spread is not a
  result. The figures in the table are the medians of each set.
- **Machine:** the one below, now on Windows 11 10.0.26300 (ARM64), 10 logical cores, 32 GB RAM, .NET 10.0.16 for
  both sides (on 2026-11-29: 10.0.26200 and .NET 10.0.15). The default (server) collector, with its dynamic
  adaptation on.

| Set | p50 of each run | Request to reply, p50 | p95 | p99 | Gateways, CPU time | Gateways, bytes allocated |
|---|---|---:|---:|---:|---:|---:|
| `962ae71`, A | 1.3, 6.7, 4.5 ms | 4.5 ms | 42.9 ms | 65.2 ms | 9.6 s | 413.3 MB |
| `962ae71`, B | 12.7, 1.2, 1.3 ms | 1.3 ms | 3.2 ms | 7.1 ms | 10.5 s | 412.0 MB |
| `ce81f0d`, A | 1.6, 1.2, 1.2 ms | 1.2 ms | 2.4 ms | 6.6 ms | 12.3 s | 414.6 MB |
| `ce81f0d`, B | 1.4, 1.3, 1.4 ms | 1.4 ms | 4.7 ms | 30.3 ms | 12.0 s | 414.6 MB |
| `962ae71`, C | 1.2, 1.2, 1.3 ms | 1.2 ms | 2.6 ms | 5.7 ms | 12.0 s | 411.7 MB |
| `ce81f0d`, C | 1.6, 1.2, 1.1 ms | 1.2 ms | 3.1 ms | 9.5 ms | 12.3 s | 414.5 MB |
| `962ae71`, D | 1.2, 1.1, 1.1 ms | 1.1 ms | 2.2 ms | 6.4 ms | 13.7 s | 411.9 MB |

In all 21 runs no command failed, no delivery was missing or duplicated, and no connection ended.

- **The old commit against itself spans the whole gap.** Its four sets give a p50 of 1.1 to 4.5 ms and a p95 of 2.2
  to 42.9 ms. A run either has a p50 of 1.1 to 1.6 ms or one of 4.5 to 12.7 ms, with nothing in between.
- **The slow runs were on a busy machine.** All three slow runs were in the first four minutes, while another job was
  probably still building and testing on the machine. In two of them setup took 11 and 15 s instead of about 3 s. In
  all three the gateways used *less* CPU time (6.7 to 9.6 s, against about 12 s), and so did the silo in two (3.8 and
  4.4 s, against about 8 s). The gateways' collections paused for up to 180 ms, and the silo's for up to 297 ms. The processes were
  short of CPU; they were not doing more work.
- **On a quiet machine the two commits do not differ.** The new commit's medians (p50 1.2, 1.4 and 1.2 ms; p95 2.4, 4.7
  and 3.1 ms) are within the old commit's quiet sets (1.3, 1.2 and 1.1 ms; 3.2, 2.6 and 2.2 ms), and match
  2026-11-29's 1.3 ms. The gateways' CPU time is 12.0 to 12.3 s against 9.6 to 13.7 s (13.0 s on 2026-11-29).
- **The 4.7 ms of the drops benchmark was most likely a slow run of this kind.** That run cannot be checked now,
  because nothing recorded what else was running at the time.
- **Bytes allocated: an indication only.** The gateways on `ce81f0d` allocated about 2.7 MB more in the 30 s than on
  `962ae71`, about 90 bytes per command. These runs were made with the collector's dynamic adaptation on, so
  they cannot settle a comparison of bytes allocated (see [the report](step-7-measure-again.md)). Where the bytes
  come from was not looked into.

## Results (2026-11-29): the gateway on MqttWire

The gateway moved from MQTTnet to MqttWire ([ADR 0003](adr/0003-mqttwire.md)). Both gateways
were measured on the same machine on the same day: `main` at `962ae71`, on MqttWire
0.1.0-preview.3, and `5fb44b0` (tag `last-mqttnet-gateway`), the last commit on MQTTnet
5.2.0.1603.
**[The full report](step-7-measure-again.md) has the method, every run, and what was not shown.**

**Machine:** the one of 2026-11-15 (below). Three runs of each workload in fresh processes; the
figures are **medians of three runs**. The MQTTnet gateway was measured twice that day, and the
median of its second three runs is in brackets. Small differences are not results on this
machine.

### Many small rooms

5,000 rooms of 2 players, one command per room every 5 seconds, for 30 seconds.

| Measure | 2026-11-15, MQTTnet (one run) | 2026-11-29, MQTTnet | 2026-11-29, MqttWire |
|---|---|---|---|
| Setup: 10,000 connections, 5,000 rooms created and joined | 5.2 s | 4.5 s (4.2 s) | **2.4 s** |
| Throughput | 997 commands/s, 0 failed | 997 (997) commands/s, 0 failed | 998 commands/s, 0 failed |
| Request to reply, p50 | 5.0 ms | 4.3 ms (4.8 ms) | **1.3 ms** |
| Request to reply, p95 | 14.8 ms | 10.4 ms (9.8 ms) | **5.0 ms** |
| Request to reply, p99 | 33.6 ms | 16.0 ms (14.1 ms) | 11.2 ms |
| Request to reply, max | 63 ms | 41 ms (36 ms) | 37 ms |
| Command to event at both players, p50 | 5.0 ms | 4.3 ms (4.8 ms) | **1.4 ms** |
| Command to event at both players, p95 | 15.2 ms | 10.1 ms (9.8 ms) | **5.2 ms** |
| Command to event at both players, p99 | 34.8 ms | 16.0 ms (14.8 ms) | 13.2 ms |
| Command to event at both players, max | 64 ms | 42 ms (42 ms) | 48 ms |
| Deliveries missing or duplicated, each player compared with its room's commands | | 0 (0), 0 (0) | 0, 0 |
| Gateways, CPU time for the 30 seconds | | 71.8 s (76.2 s) | **13.0 s** |
| Gateways, bytes allocated | | 17,811 MB | **413 MB** |
| Gateways, garbage collections | | 1,030 (984) | 2 |
| Gateways, time paused by them | | 938 ms (916 ms) | 19 ms |
| Memory, silo | about 10 KB per room | 9.5 KB per room | 9.5 KB per room |
| Memory, gateways | about 33 KB per connection | 33.3 KB per connection | **13.7 KB per connection** |

The bytes allocated are from a separate set of runs, with the collector's dynamic adaptation off;
[the report](step-7-measure-again.md) says why.

### One big room

1,000 members, half on each gateway. 5 events per second room-wide, 512-byte events, 50 KB
snapshots, for 30 seconds.

| Measure | 2026-11-15, MQTTnet (one run) | 2026-11-29, MQTTnet | 2026-11-29, MqttWire | Starting target |
|---|---|---|---|---|
| Command to event at every member, p50 | 10.5 ms | 16.8 ms (19.3 ms) | **9.1 ms** | |
| Command to event at every member, p95 | 23.0 ms | 29.9 ms (31.4 ms) | **17.5 ms** | p95 < 250 ms |
| Command to event at every member, p99 | 27.3 ms | 35.2 ms (35.5 ms) | 21.8 ms | |
| Command to event at every member, max | 53 ms | 46 ms (44 ms) | 36 ms | |
| Deliveries | 145,000 of 145,000 | all, at every member, none twice | all, at every member, none twice | |
| Request to reply, p50 | 2.4 ms | 6.5 ms (8.0 ms) | 6.1 ms | |
| Request to reply, p95 | 16.9 ms | 11.1 ms (11.5 ms) | 13.7 ms | |
| Request to reply, p99 | 23.4 ms | 21.3 ms (18.2 ms) | 18.9 ms | |
| 1,000 members join (the snapshot grows from 50,251 to 89,106 bytes with the roster) | 1.3 s | 1.1 s (1.2 s) | 1.3 s | |
| The last presence message of those joins arrives | 5.1 s after the last join | 7.3 s (4.7 s) after it | **with the last join** | |
| Presence messages of those joins (499,500) that do not arrive | | 10 (2) | 298 | |
| A gateway is killed: its 500 members reconnect to the other gateway and have a fresh snapshot | 0.7 s | 0.6 s (0.7 s) | 0.6 s | < 30 s |
| Gateways, CPU time until the last join returns | | 5.7 s (6.3 s) | 5.9 s | |
| Gateways, CPU time after that, until the presence messages are in | | 37.8 s (29.2 s) | **0.2 s** | |
| Gateways, CPU time for the 30 seconds of events | | 19.4 s (20.5 s) | **6.5 s** | |
| Memory, silo | about 6 MB for the room | 5.9 MB (5.3 MB) | 5.3 MB | |
| Memory, gateways | about 38 KB per connection | 33.7 KB (33.0 KB) | 17.2 KB | |

A presence message that does not arrive is one the room sent between a member's join and the
moment the gateway attached that member. A client sees the gap in its sequence numbers and
syncs; the benchmark's client counts it instead.

### An idle connection

What a connection costs the gateways while nothing happens, as live managed bytes after a full
collection. It is the slope between 3,000 and 12,000 connections, in rooms of two; three runs of
each. "The floor" is a bare ASP.NET Core WebSocket endpoint with the same idle connections
([how it is measured](step-0-idle-memory.md)).

| Bytes per connection | The floor | MQTTnet | MqttWire | Target |
|---|---|---|---|---|
| Connected and subscribed | 11,921 | 31,903 | 13,033 | |
| Joined one room | | 34,101 | **14,053** | 14,993 (the floor + 3 KB) |
| Joined, after it has sent and received | | 35,671 | **14,312** | 14,993 |

Each further room adds about 850 bytes to a connection (about 1,400 before).

### More load, and QoS 1 and 2

- **At 2 times the command rate** of "many small rooms" neither gateway failed a command, lost a
  delivery or lost a connection; the p95 of "request to reply" is 8.4 ms on MqttWire against
  94.6 ms on MQTTnet.
- **At 4 times** the gateway on MQTTnet no longer kept up: it completed 2977 commands per second
  of the 4,000 asked for, at a p50 of 147.0 ms, and deliveries went missing in two runs of three.
  The gateway on MqttWire completed 3870 per second with nothing missing, at a p50 of
  23.1 ms and a p95 of 94.1 ms.
- **The big room with every inbox at QoS 1 or QoS 2** costs latency and gateway CPU time: the
  p50 of "command to event" is 7.8 ms at QoS 0, 15.5 ms at QoS 1 and 19.8 ms at QoS 2 in runs of the
  big room alone, and the gateways' CPU time for the events 5.2, 8.0 and 12.3 s. Every
  delivery arrived at each QoS, and none twice. These runs differed a lot from one another.
- **What waits for one connection** in the big room stayed far below the gateway's limits: no
  member had more than 31 messages or 96 KiB waiting, where `MaxOutgoingQueue` allows 1,000 and
  `MaxOutgoingBytes` 1 MiB. The clients read at once, over loopback.

## Results (2026-11-15): the gateway on MQTTnet

**Machine:** Windows 11 (ARM64) in a virtual machine on Apple Silicon, 10 logical cores, 31 GB
RAM, .NET 10.0.15. The silo, both gateways and the load generator ran on this one machine, over
loopback. Rooms were persistent, saved with Orleans' in-memory storage provider. One run; treat
the numbers as an order of magnitude, not a guarantee.

### Many small rooms

5,000 rooms of 2 players (the two players of a room on different gateways), one command per room
every 5 seconds, for 30 seconds. Every command is saved, answered, and broadcast to both players.

| Measure | Result |
|---|---|
| Setup: 10,000 connections, 5,000 rooms created and joined | 5.2 s |
| Throughput | 997 commands/s, 0 failed |
| Request to reply | p50 5.0 ms, p95 14.8 ms, p99 33.6 ms, max 63 ms |
| Command to event at both players | p50 5.0 ms, p95 15.2 ms, p99 34.8 ms, max 64 ms |
| Memory, silo | about 10 KB per room |
| Memory, gateways | about 33 KB per connection |

### One big room

1,000 members, half on each gateway. 5 events per second room-wide, 512-byte events, 50 KB
snapshots, for 30 seconds. Every event is saved and delivered to all 1,000 members.

| Measure | Result | Starting target |
|---|---|---|
| Command to event at every member | p50 10.5 ms, **p95 23.0 ms**, p99 27.3 ms, max 53 ms | p95 < 250 ms |
| Deliveries | 145,000 of 145,000 (100%) | |
| Request to reply | p50 2.4 ms, p95 16.9 ms, p99 23.4 ms | |
| 1,000 members join (each gets a 50 KB snapshot) | 1.3 s | |
| Presence messages from those joins (about 500,000) all delivered | 5.1 s after the last join | |
| A gateway is killed: its 500 members reconnect to the other gateway and have a fresh snapshot | **0.7 s** | < 30 s |
| Memory, silo | about 6 MB for the room | |
| Memory, gateways | about 38 KB per connection | |

Memory figures are the growth of the managed heap after a full garbage collection.

## What the numbers say

- **Both starting targets were met with a wide margin** on this machine, on both gateways, so
  the default limits in `GrainWireGatewayOptions` and `RoomOptions` were left as designed.
  Nothing needed tuning.
- **Joining is the expensive moment in a big room.** Every join tells every earlier member, so
  filling a room of *n* members costs about *n²/2* presence messages. At 1,000 members that is
  half a million messages. The gateway on MQTTnet needed about five seconds to catch up with
  them on this machine; the gateway on MqttWire delivers them as the joins come in. The count
  still grows with the square of the room, which is the main reason rooms much larger than 1,000
  members are outside v1.
- **The gateways are no longer where most of the time goes.** In the small rooms the two
  gateways together use 13 seconds of CPU time for 30,000 commands, and the silo 9; before, the
  gateways used 72.
- **Delivery in a big room is one message per member.** The cost of an event grows with the
  number of members, as the design accepts for this room size.

## What was not measured

- Real networks: latency, packet loss, TLS, and a load balancer in front of the gateways.
- A durable storage provider. Saving to a database adds its write latency to every command.
- More than one silo. (The functional tests cover failover across silos; this benchmark does not
  measure it.)
- Slow clients. A client that cannot keep up is disconnected once 1,000 messages or 1 MiB are
  waiting for it, then reconnects and gets a snapshot.
- Long runs. Thirty seconds does not show slow leaks.
