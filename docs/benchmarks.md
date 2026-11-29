# Benchmarks

GrainWire v1 is designed for rooms of **up to about 1,000 members**. A member count alone is not
a capacity promise, so this page states the workloads, the machine, and what was measured.
Run it yourself:

```bash
dotnet run -c Release --project bench/GrainWire.Bench -- run --rooms 5000 --members 1000 --seconds 30
dotnet run -c Release --project bench/GrainWire.Bench -- run --runs 3
dotnet run -c Release --project bench/GrainWire.Bench -- idle
dotnet run -c Release --project bench/GrainWire.Bench -- floor-run
```

The benchmark starts one Orleans silo and two standalone gateways as separate processes, and
drives them with real MQTT clients over WebSockets. `run --runs 3` repeats the workloads in fresh
processes and prints every run with the medians; `idle` and `floor-run` measure what an idle
connection costs. The remarks at the top of `bench/GrainWire.Bench/Program.cs` list every option.

## Results (2026-11-29): the gateway on MqttWire

The gateway moved from MQTTnet to MqttWire ([ADR 0003](adr/0003-mqttwire.md)). Both gateways
were measured on the same machine on the same day: `main` at `962ae71`, on MqttWire
0.1.0-preview.3, and `5fb44b0` (tag `last-mqttnet-gateway`), the last commit on MQTTnet
5.2.0.1603.
**[The full report](step-7-measure-again.md) has the method, every run, and what was not shown.**

**Machine:** the one of 2026-11-15 (below). Three runs of each workload in fresh processes; the
figures are **medians of three runs**. The MQTTnet gateway was measured twice that day, and the
median of its second three runs is in brackets: on this machine its figures move a lot from one
set to the next, so small differences are not results.

### Many small rooms

5,000 rooms of 2 players, one command per room every 5 seconds, for 30 seconds.

| Measure | 2026-11-15, MQTTnet (one run) | 2026-11-29, MQTTnet | 2026-11-29, MqttWire |
|---|---|---|---|
| Setup: 10,000 connections, 5,000 rooms created and joined | 5.2 s | 4.8 s (4.8 s) | **2.6 s** |
| Throughput | 997 commands/s, 0 failed | 994 (997) commands/s, 0 failed | 998 commands/s, 0 failed |
| Request to reply, p50 | 5.0 ms | 16.2 ms (4.7 ms) | **1.1 ms** |
| Request to reply, p95 | 14.8 ms | 44.8 ms (19.9 ms) | **2.7 ms** |
| Request to reply, p99 | 33.6 ms | 84.3 ms (59.4 ms) | 5.6 ms |
| Request to reply, max | 63 ms | 216 ms (121 ms) | 27 ms |
| Command to event at both players, p50 | 5.0 ms | 16.2 ms (4.8 ms) | **1.2 ms** |
| Command to event at both players, p95 | 15.2 ms | 44.7 ms (19.7 ms) | **2.9 ms** |
| Command to event at both players, p99 | 34.8 ms | 88.4 ms (61.4 ms) | 5.9 ms |
| Command to event at both players, max | 64 ms | 238 ms (132 ms) | 27 ms |
| Gateways, CPU time for the 30 seconds | | 66.2 s (66.5 s) | **13.3 s** |
| Gateways, bytes allocated | | 17,809 MB | **412 MB** |
| Gateways, garbage collections and their pauses | | 736 (767), 820 ms (927 ms) | 2, 15 ms |
| Memory, silo | about 10 KB per room | 9.5 KB per room | 9.5 KB per room |
| Memory, gateways | about 33 KB per connection | 33.3 KB per connection | **13.7 KB per connection** |

The bytes allocated are from a separate set of runs, with the collector's dynamic adaptation off;
[the report](step-7-measure-again.md) says why.

### One big room

1,000 members, half on each gateway. 5 events per second room-wide, 512-byte events, 50 KB
snapshots, for 30 seconds.

| Measure | 2026-11-15, MQTTnet (one run) | 2026-11-29, MQTTnet | 2026-11-29, MqttWire | Starting target |
|---|---|---|---|---|
| Command to event at every member, p50 | 10.5 ms | 19.3 ms (11.6 ms) | **7.1 ms** | |
| Command to event at every member, p95 | 23.0 ms | 31.3 ms (24.0 ms) | **14.5 ms** | p95 < 250 ms |
| Command to event at every member, p99 | 27.3 ms | 38.9 ms (29.5 ms) | 21.9 ms | |
| Command to event at every member, max | 53 ms | 58 ms (50 ms) | 24 ms | |
| Deliveries | 145,000 of 145,000 | all, in every run | all, in every run | |
| Request to reply, p50 | 2.4 ms | 8.5 ms (3.0 ms) | 4.6 ms | |
| Request to reply, p95 | 16.9 ms | 13.6 ms (9.1 ms) | 10.1 ms | |
| Request to reply, p99 | 23.4 ms | 17.5 ms (17.8 ms) | 20.2 ms | |
| 1,000 members join (each gets a 50 KB snapshot) | 1.3 s | 1.0 s (1.1 s) | 1.2 s | |
| Presence messages from those joins (about 500,000) all delivered | 5.1 s after the last join | 7.9 s (4.9 s) after it | **with the last join** | |
| A gateway is killed: its 500 members reconnect to the other gateway and have a fresh snapshot | 0.7 s | 0.7 s (0.6 s) | 0.6 s | < 30 s |
| Gateways, CPU time while the room fills | | 54.0 s (35.1 s) | **6.3 s** | |
| Gateways, CPU time for the 30 seconds of events | | 18.4 s (15.6 s) | **4.8 s** | |
| Memory, silo | about 6 MB for the room | 5.7 MB (5.1 MB) | 6.0 MB | |
| Memory, gateways | about 38 KB per connection | 34.8 KB (34.4 KB) | 22.9 KB | |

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

- **At 2 and 4 times the command rate** of "many small rooms", neither gateway failed a command,
  lost a delivery or lost a connection. At 4 times (about 3,800 commands per second completed on
  both) the p95 of "request to reply" is 52 ms on MqttWire against 261 ms on MQTTnet, and the p99
  77 ms against 1,118 ms.
- **The big room with every inbox at QoS 1** costs about 3 ms more "command to event" (p50
  13.9 ms to 17.0 ms, in a run of the big room alone) and about half more gateway CPU time; **at
  QoS 2**, about 5 ms more and twice the CPU time. Every delivery arrived at each QoS.
- **What waits for one connection** in the big room stayed far below the gateway's limits: no
  member had more than 7 messages or 96 KiB waiting, where `MaxOutgoingQueue` allows 1,000 and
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
  gateways used 66.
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
