# Benchmarks

GrainWire v1 is designed for rooms of **up to about 1,000 members**. A member count alone is not
a capacity promise, so this page states the workloads, the machine, and what was measured.
Run it yourself:

```bash
dotnet run -c Release -f net10.0 --project bench/GrainWire.Bench -- run --rooms 5000 --members 1000 --seconds 30
dotnet run -c Release -f net10.0 --project bench/GrainWire.Bench -- run --runs 3
dotnet run -c Release -f net10.0 --project bench/GrainWire.Bench -- idle
dotnet run -c Release -f net10.0 --project bench/GrainWire.Bench -- floor-run
dotnet run -c Release -f net10.0 --project bench/GrainWire.Bench -- drops --members 50 --rooms-per-player 5 --runs 3
```

The benchmark starts one Orleans silo and two standalone gateways as separate processes, and
drives them with real MQTT clients over WebSockets. `run --runs 3` repeats the workloads in fresh
processes and prints every run with the medians; `idle` and `floor-run` measure what an idle
connection costs. The remarks at the top of `bench/GrainWire.Bench/Program.cs` list every option.
`-f` chooses the runtime, `net10.0` or `net11.0`. The measurements on this page are on .NET 10 unless they say otherwise.

`drops` measures what a connection that drops for a few seconds costs: players lose their link with no DISCONNECT,
come back, and rejoin their rooms from their place, against a control run without drops.
**[What a dropped connection costs today](drops-benchmark.md)** (2026-12-16) has the first pass. Per room left, a
5-second drop costs a `Detach` and a `Join` grain call, a `reconnecting` and an `online` presence event to every
other member, and a snapshot. The gateways spend 13 to 33 ms of CPU time per drop in rooms of 50. In rooms of 50
at 25 commands a second, a drop loses 27 events beyond what the catch-up holds.

## Measured (2026-12-22): .NET 11

Every package now has a `net11.0` build beside its `net10.0` one, and the .NET 11 SDK's compiler makes both
([the design](specs/2026-12-22-net11-target-amendment-design.md)). This measures two things: that a .NET 10 server costs
what it did when the .NET 10 SDK built it, and what the same server does on .NET 11.

- **On .NET 10 nothing costs measurably more, with one figure left open.** Bytes allocated are the same to 0.4 MB, and
  CPU time stays in `main`'s range or within its width. The p99 latencies of the many small rooms lean higher: 8.9 to
  13.1 ms from request to reply, against 8.4 to 11.3 ms. By the rule below that is not a result, except in three of the
  small rooms' 36 latency medians, two of them in one set. The set with dynamic adaptation off does not show it (9.5 ms
  against 10.3 ms). The big room's p99 looked worse still, but it is one slow request of 75. Twenty more runs of
  that room alone on each side gave medians of 40.9 ms, and 40.3 ms for `main`.
- **On .NET 11 the big room answers sooner:** a request in 3.3 to 3.4 ms at the median, against 4.1 to 4.7 ms on
  .NET 10, and an event reaches a member in 3.9 to 4.0 ms against 4.5 to 5.0 ms. The small rooms' latencies are
  level, except for one p95 of 18 medians.
- **On .NET 11 a gateway holds about 2.5 KB more for each connection:** 17.4 to 17.6 KB against 14.8 to 15.2 KB. The code
  is the same, and MqttWire measured about 2,000 bytes more for an idle WebSocket connection in ASP.NET Core 11 itself
  ([its report](https://github.com/mo-esmp/mqttwire/blob/main/docs/bench/2026-11-net11.md)). What the rest is was not
  measured.
- **Bytes allocated are the same on .NET 11,** to 0.8 MB in 144.

What this does not measure: the clients, Blazor WebAssembly, and a network. The load generator runs on the same runtime
and the same four cores as the servers, so part of a difference between the runtimes is its own.

- **Commits:** `main` at `4c2e3db`, built with the .NET SDK 10.0.405; the branch, built from that commit and the files of
  this change with the .NET SDK 11.0.101, so its reports print `4c2e3db` as well. The benchmark's code is the same.
- **Machine:** a cloud container, as the benchmark reports it: Ubuntu 24.04.5 LTS, 4 logical cores, 10 GB RAM, .NET
  10.0.16 and 11.0.1, MqttWire 0.1.0-preview.7. It runs the silo, both gateways and the load generator.
- **Workload:** `run --rooms 1000 --members 200 --seconds 15 --runs 3`, as in the measurement of MessagePack below.
- **Runs:** 22 December 2026, one set at a time, with no build or test running. With the default collector: `main` A and B,
  `net10.0` A, `net11.0` A, `main` C, `net10.0` B, `net11.0` B, `main` D, `net10.0` C, `net11.0` C (21:07 to 21:28 UTC).
  Then, with `DOTNET_GCDynamicAdaptationMode=0`, for bytes allocated: `main`, `net10.0`, `net11.0` (21:28 to 21:35).
  Because the p99 of `net10.0` was open, six more with the default collector: `net10.0` D, `main` E, `net10.0` E,
  `main` F, `net10.0` F, `main` G (21:43 to 21:57). Then the big room alone (`--only big --runs 5`), four sets of each in
  the order `main`, `net10.0`, `net10.0`, `main`, `main`, `net10.0`, `net10.0`, `main` (21:57 to 22:12); a process that
  has not run the small rooms first is colder, so its p99 is higher on both sides. No set failed, and none was discarded.
  No command failed, and no delivery was missing or duplicated.
- **The rule** is that of the measurement below: a median above `main`'s range by more than the range's width is a
  result, and is in bold; one above it by less is in italics.

| Median of three runs | `main`, seven sets | `main`, range and width | `net10.0` build, six sets | `net11.0` build, three sets |
|---|---:|---:|---:|---:|
| Many small rooms: request to reply, p50 (ms) | 1.2, 1.3, 1.2, 1.4, 1.4, 1.4, 1.3 | 1.2 to 1.4, 0.2 | 1.2, 1.3, 1.3, *1.5*, 1.4, 1.4 | 1.2, 1.4, 1.4 |
| Many small rooms: request to reply, p95 (ms) | 4.0, 3.7, 4.1, 4.3, 4.1, 4.1, 3.7 | 3.7 to 4.3, 0.6 | 3.8, 3.6, 4.2, **5.1**, 4.0, 4.1 | 3.6, 4.0, *4.6* |
| Many small rooms: request to reply, p99 (ms) | 9.1, 10.3, 9.1, 9.8, 11.3, 10.3, 8.4 | 8.4 to 11.3, 2.9 | *12.5*, *12.1*, 10.6, *13.1*, *12.1*, 8.9 | 7.7, 8.1, 9.0 |
| Many small rooms: command to event, p50 (ms) | 1.2, 1.3, 1.2, 1.4, 1.4, 1.4, 1.3 | 1.2 to 1.4, 0.2 | 1.2, 1.3, 1.3, *1.5*, 1.4, 1.4 | 1.2, 1.3, 1.4 |
| Many small rooms: command to event, p95 (ms) | 4.1, 3.8, 4.1, 4.0, 4.0, 4.1, 3.8 | 3.8 to 4.1, 0.3 | 3.8, 3.7, *4.3*, **5.2**, 4.1, *4.2* | 3.5, 3.8, **4.5** |
| Many small rooms: command to event, p99 (ms) | 10.0, 11.3, 9.5, 10.0, 11.2, 9.3, 9.3 | 9.3 to 11.3, 2.0 | *13.2*, *12.1*, *12.2*, *13.2*, **13.9**, 8.8 | 8.8, 8.2, 8.8 |
| Many small rooms: gateways, CPU time (s) | 8.0, 8.3, 8.1, 8.6, 9.0, 8.5, 8.3 | 8.0 to 9.0, 1.0 | 8.1, 8.2, 7.9, 8.4, 8.6, 8.4 | 8.1, 8.5, 9.0 |
| Many small rooms: silo, CPU time (s) | 5.5, 5.3, 5.0, 5.2, 5.8, 5.4, 5.5 | 5.0 to 5.8, 0.8 | 5.2, 5.2, 5.3, 5.6, 5.6, 5.4 | 5.1, 5.6, 5.6 |
| Many small rooms: gateways, memory per connection (KB) | 14.9, 14.9, 14.8, 14.9, 14.8, 15.0, 15.0 | 14.8 to 15.0, 0.2 | *15.1*, *15.2*, *15.1*, 15.0, *15.1*, 15.0 | **17.6**, **17.4**, **17.5** |
| Many small rooms: silo, memory per room (KB) | 11.3, 11.4, 11.6, 11.4, 11.4, 11.5, 11.4 | 11.3 to 11.6, 0.3 | 11.4, 11.4, 11.5, 11.4, 11.4, 11.5 | 11.3, 11.4, 11.2 |
| Big room: request to reply, p50 (ms) | 4.1, 4.6, 4.2, 4.4, 4.7, 4.4, 4.6 | 4.1 to 4.7, 0.6 | 4.5, 4.5, 4.7, 4.5, 4.5, 4.6 | 3.4, 3.3, 3.4 |
| Big room: request to reply, p95 (ms) | 7.2, 8.0, 8.9, 7.3, 7.2, 7.4, 8.5 | 7.2 to 8.9, 1.7 | 7.8, 7.8, 7.3, 7.5, 7.4, 7.7 | 6.3, 6.1, 6.3 |
| Big room: request to reply, p99 (ms) | 12.8, 13.2, 11.0, 11.1, 11.0, 24.4, 12.0 | 11.0 to 24.4, 13.4 | *24.8*, *24.5*, 17.8, 24.3, 19.8, 18.6 | 11.0, 8.4, 9.6 |
| Big room: command to event, p50 (ms) | 4.5, 4.9, 4.5, 4.6, 4.8, 4.6, 5.0 | 4.5 to 5.0, 0.5 | 4.6, 4.6, 4.9, 4.7, 4.6, 4.7 | 3.9, 3.9, 4.0 |
| Big room: command to event, p95 (ms) | 7.5, 8.3, 8.2, 7.5, 7.9, 8.1, 7.8 | 7.5 to 8.3, 0.8 | 8.1, 7.8, 7.7, *8.9*, 7.7, 8.0 | 7.1, 6.0, 7.6 |
| Big room: command to event, p99 (ms) | 12.8, 13.0, 10.5, 11.8, 10.6, 15.7, 24.4 | 10.5 to 24.4, 13.9 | *24.6*, 24.3, 11.4, *24.6*, 19.9, 20.1 | 15.7, 10.5, 12.1 |
| Big room: gateways while the events ran, CPU time (s) | 2.3, 2.2, 2.0, 2.3, 2.2, 2.2, 2.2 | 2.0 to 2.3, 0.3 | 1.9, 2.0, *2.4*, 1.9, 2.2, *2.4* | *2.5*, *2.4*, *2.4* |
| Big room: silo while the events ran, CPU time (s) | 0.8, 0.7, 0.7, 0.8, 0.8, 0.8, 0.7 | 0.7 to 0.8, 0.1 | 0.8, 0.7, 0.7, 0.7, 0.8, 0.7 | 0.8, 0.7, 0.8 |
| Big room: gateways while the members joined, CPU time (s) | 0.4, 0.3, 0.3, 0.3, 0.4, 0.3, 0.5 | 0.3 to 0.5, 0.2 | 0.4, 0.4, 0.5, 0.3, 0.4, 0.4 | 0.4, 0.3, 0.3 |
| Big room: silo while the members joined, CPU time (s) | 0.3, 0.3, 0.3, 0.4, 0.3, 0.3, 0.4 | 0.3 to 0.4, 0.1 | 0.3, 0.4, 0.4, 0.3, 0.3, 0.4 | 0.3, 0.3, 0.3 |

| Allocated (MB), dynamic adaptation off | `main` | `net10.0` build | `net11.0` build |
|---|---:|---:|---:|
| Many small rooms: gateways while the commands ran | 38.9 | 39.2 | 39.0 |
| Many small rooms: silo while the commands ran | 129.0 | 128.9 | 128.7 |
| Big room: gateways while the members joined | 66.3 | 66.1 | 66.7 |
| Big room: silo while the members joined | 143.8 | 143.4 | 143.0 |
| Big room: gateways while the events ran | 12.4 | 12.4 | 12.4 |
| Big room: silo while the events ran | 59.6 | 59.5 | 59.5 |

## Measured (2026-12-22): MessagePack

A connection can now carry its messages in [MessagePack](rooms.md#the-payload-format) in place of JSON
([#51](https://github.com/mo-esmp/grainwire/issues/51)). This measures two things: that a connection in JSON costs what
it did before, and what a connection in MessagePack saves and costs.

- **JSON connections cost what they did.** With JSON clients, none of the 18 latency and CPU figures of the branch was
  above `main`'s range by more than the width of that range, in any of five sets, and the bytes allocated are the same
  to 0.2 MB.
- **MessagePack saves bytes on the wire, most on small messages.** An event of the benchmark is 30 bytes smaller: 226.9
  bytes become 196.9 in the many small rooms (13%), and 603.7 become 573.6 in the big room (5%). The snapshot of a
  join in a small room goes from 551.1 bytes to 498.6 (10%). The big room's snapshot hardly changes, 50,251 bytes
  against 50,203 for the first member and 57,906 against 56,069 for the largest (3%), because it is 50 KB of text.
  The benchmark's payloads are mostly padding text, so this is the small end of what it saves; the example messages of
  the protocol, which are small, are 22% to 35% smaller ([the table below](#the-example-messages-in-both-formats)).
- **MessagePack cost no processor time or latency that these runs can show.** Of the 72 medians of the four sets in
  MessagePack, one was above `main`'s range by more than its width: the many small rooms' "request to reply" p99 of
  the first set, 13.8 ms against 6.5 to 9.4 ms. The other three sets had 8.3, 10.0 and 9.5 ms there. The gateways' CPU
  time in the many small rooms was 8.2 to 8.8 s, against 8.0 to 8.6 s for the branch on JSON and 7.9 to 8.7 s for
  `main`.
- **The gateways allocate less in MessagePack:** 32.6 MB against 39.4 MB while the commands of the many small rooms
  ran, and 37.3 MB against 66.2 MB while 200 members joined the big room. This is read from the code and was not
  profiled: the reader of a MessagePack request builds no document and no string, and a reply or a snapshot is
  rendered into a pooled buffer before it is converted, where the JSON path renders into a buffer of its own and
  copies the result, as on `main`. The JSON path was left as it is in this change, so that it can be compared.

What this does not measure: the clients, and a network. The load generator runs on the same four cores as the silo and
the gateways, and in MessagePack it converts every message it sends and receives with the same codec, so its own work
is in the latencies too.

**Waived, not measured:** how much of the gateway's and the clients' time and bytes goes to JSON itself. Issue #51
asked for that first, as the gate for building a binary format at all. The owner skipped the gate (2026-12-21) and
waived this attribution with it (2026-12-22), so #51 closes without it. Nothing here stands in for it: these runs
compare whole processes in the two formats and attribute no time to serialization, and the load generator's own
conversions are not the cost of either client.

- **Commits:** the branch at `3e8b8bf`, against `main` at `6ca6b4c`, with the benchmark source of `3e8b8bf` on both
  sides. That source builds against a version without MessagePack, where `--format msgpack` is refused. The branch's
  binaries were built from the files of `3e8b8bf` before the commit was made, so its reports print `6ca6b4c` as well.
- **Machine:** a cloud container, as the benchmark reports it: Ubuntu 24.04.5 LTS, 4 logical cores, 10 GB RAM, .NET
  10.0.16, MqttWire 0.1.0-preview.7. It runs the silo, both gateways and the load generator.
- **Workload:** `run --rooms 1000 --members 200 --seconds 15 --runs 3`, smaller than the defaults because of the four
  cores: "many small rooms" is 1,000 rooms of two players with one command for each room every 5 s (200 commands a
  second), and "one big room" has 200 members, 5 events a second of 512 bytes and a snapshot of 50 KB. Each run starts
  fresh processes. The branch in MessagePack is the same command with `--format msgpack`: the gateways offer it, every
  simulated player asks for it, and a player that is not granted it fails the run. Both versions were built once in
  Release and run from their built output.
- **Runs:** 17 sets of three runs on 22 December 2026, one at a time, from 00:55 to 01:36 UTC. With the default
  collector, for latency and CPU time, in this order: `main` A and B, the branch on JSON A, MessagePack A, JSON B,
  `main` C, MessagePack B (00:55 to 01:11); then, with `DOTNET_GCDynamicAdaptationMode=0` in the environment, for
  bytes allocated only: `main`, JSON, MessagePack (01:11 to 01:17). Because the first sets left the small rooms' p99
  open, seven more with the default collector followed: JSON C, MessagePack C, JSON D, MessagePack D (01:19 to
  01:29), then `main` D, JSON E, `main` E (01:29 to 01:36). No build or test ran while a set ran; between 01:17 and
  01:19 the browser tests of the bridge server ran, and before 01:29 `main` was built again, from the same commit and the same benchmark source. No set failed, and none
  was discarded or run again. In every run no command failed, and no delivery or presence message was missing,
  duplicated or unexpected.
- **The rule.** A figure's range is that of the medians of the five sets of `main`, and its width is the gap between
  the lowest and the highest. A median above the range by more than its width is a result; one above it by less is
  not, by [the method](step-7-measure-again.md). In the table, a median above the range is in italics, and a result
  is in bold. The CPU time of both versions fell during the session (`main`'s gateways from 8.7 s to 7.9 s in the many
  small rooms), which is why `main` was measured again at the end.

| Median of three runs | `main`, five sets | `main`, range and width | Branch on JSON, five sets | Branch on MessagePack, four sets |
|---|---:|---:|---:|---:|
| Many small rooms: request to reply, p50 (ms) | 1.3, 1.2, 1.1, 0.9, 0.9 | 0.9 to 1.3, 0.4 | 1.3, 1.3, 1.2, 0.9, 1.1 | 1.3, 1.3, 1.1, 1.0 |
| Many small rooms: request to reply, p95 (ms) | 4.0, 3.1, 3.0, 2.7, 3.4 | 2.7 to 4.0, 1.3 | 3.4, *4.7*, 3.8, 2.9, 3.0 | 3.9, 3.6, 3.3, 3.0 |
| Many small rooms: request to reply, p99 (ms) | 9.4, 8.0, 6.5, 7.6, 9.0 | 6.5 to 9.4, 2.9 | 9.2, *10.9*, *10.8*, 8.6, 7.5 | **13.8**, 8.3, *10.0*, *9.5* |
| Many small rooms: command to event, p50 (ms) | 1.3, 1.2, 1.1, 0.9, 0.9 | 0.9 to 1.3, 0.4 | 1.2, 1.3, 1.2, 0.9, 1.1 | 1.3, 1.3, 1.1, 1.0 |
| Many small rooms: command to event, p95 (ms) | 4.0, 3.3, 2.9, 2.8, 3.4 | 2.8 to 4.0, 1.2 | 3.5, *4.6*, 3.9, 3.0, 3.0 | *4.1*, 3.7, 3.2, 3.0 |
| Many small rooms: command to event, p99 (ms) | 10.2, 8.0, 6.6, 10.6, 8.9 | 6.6 to 10.6, 4.0 | 8.9, *10.8*, *13.3*, 10.5, 7.5 | *13.9*, 9.3, 10.0, 10.2 |
| Many small rooms: gateways, CPU time (s) | 8.7, 8.5, 8.4, 7.9, 8.0 | 7.9 to 8.7, 0.8 | 8.5, 8.6, 8.4, 8.0, 8.1 | *8.8*, 8.7, 8.2, 8.2 |
| Many small rooms: silo, CPU time (s) | 5.6, 5.3, 5.3, 5.0, 5.1 | 5.0 to 5.6, 0.6 | 5.4, 5.5, 5.3, 4.9, 5.1 | 5.5, 5.5, 5.3, 5.0 |
| Big room: request to reply, p50 (ms) | 4.7, 4.4, 4.3, 4.0, 4.2 | 4.0 to 4.7, 0.7 | 3.7, 4.7, 4.3, 3.5, 3.8 | 4.2, 4.1, 4.0, 4.3 |
| Big room: request to reply, p95 (ms) | 7.3, 7.1, 6.9, 6.5, 7.4 | 6.5 to 7.4, 0.9 | 5.8, *7.6*, *7.5*, 5.7, 6.8 | 7.3, 6.8, *7.9*, 7.2 |
| Big room: request to reply, p99 (ms) | 23.9, 15.6, 13.7, 17.4, 11.6 | 11.6 to 23.9, 12.3 | 12.6, 14.1, 16.6, 11.5, 9.0 | 9.3, 11.8, 14.0, 15.4 |
| Big room: command to event, p50 (ms) | 4.9, 4.5, 4.6, 4.1, 4.5 | 4.1 to 4.9, 0.8 | 3.9, 4.8, 4.5, 3.6, 3.8 | 4.5, 4.4, 4.4, 4.4 |
| Big room: command to event, p95 (ms) | 7.9, 6.8, 7.2, 6.4, 7.4 | 6.4 to 7.9, 1.5 | 6.0, 7.4, 7.5, 5.9, 7.4 | 7.3, *8.1*, 7.7, 7.2 |
| Big room: command to event, p99 (ms) | 24.0, 15.7, 18.4, 17.3, 11.4 | 11.4 to 24.0, 12.6 | 12.4, 13.7, 16.2, 12.8, 14.0 | 9.3, 13.2, 22.8, 15.3 |
| Big room: gateways while the events ran, CPU time (s) | 2.4, 2.4, 2.3, 2.3, 2.3 | 2.3 to 2.4, 0.1 | 2.3, 2.3, 2.4, 2.2, 2.3 | 2.4, 2.4, 2.4, 2.4 |
| Big room: silo while the events ran, CPU time (s) | 0.8, 0.7, 0.7, 0.7, 0.7 | 0.7 to 0.8, 0.1 | 0.7, 0.7, 0.8, 0.7, 0.7 | 0.8, 0.8, 0.8, 0.7 |
| Big room: gateways while the members joined, CPU time (s) | 0.4, 0.4, 0.3, 0.3, 0.3 | 0.3 to 0.4, 0.1 | 0.4, 0.4, 0.4, 0.3, 0.3 | 0.3, 0.3, 0.3, 0.4 |
| Big room: silo while the members joined, CPU time (s) | 0.3, 0.4, 0.3, 0.3, 0.3 | 0.3 to 0.4, 0.1 | 0.3, 0.4, 0.3, 0.3, 0.3 | 0.3, 0.3, 0.3, 0.3 |

Bytes allocated, from the three sets with `DOTNET_GCDynamicAdaptationMode=0`:

| Median of three runs, MB | `main` | Branch on JSON | Branch on MessagePack |
|---|---:|---:|---:|
| Many small rooms: gateways, allocated (MB) | 39.4 | 39.4 | 32.6 |
| Many small rooms: silo, allocated (MB) | 128.8 | 128.8 | 128.8 |
| Big room: gateways while the events ran, allocated (MB) | 12.4 | 12.4 | 11.7 |
| Big room: silo while the events ran, allocated (MB) | 59.6 | 59.6 | 59.6 |
| Big room: gateways while the members joined, allocated (MB) | 66.4 | 66.2 | 37.3 |
| Big room: silo while the members joined, allocated (MB) | 142.9 | 143.0 | 142.4 |

On the wire, as the simulated players received it; the same in every run of a format:

| Payload bytes on the wire | JSON (`main` and the branch) | MessagePack |
|---|---:|---:|
| Many small rooms: an event, on average | 226.9 | 196.9 |
| Many small rooms: the snapshot of a join, on average | 551.1 | 498.6 |
| Big room: an event, on average | 603.7 | 573.6 |
| Big room: the first member's snapshot | 50,251 | 50,203 |
| Big room: the largest snapshot | 57,906 | 56,069 |

### The example messages in both formats

The bytes of each example message of [the protocol](protocol.md#9-messagepack), as a gateway or a client writes it.

| Example (`docs/protocol-golden`) | JSON (bytes) | MessagePack (bytes) | Smaller by |
|---|---:|---:|---:|
| `client-command` | 54 | 35 | 35% |
| `client-history` | 51 | 35 | 31% |
| `client-join` | 78 | 54 | 31% |
| `client-rejoin` | 75 | 49 | 35% |
| `client-sync` | 47 | 31 | 34% |
| `closed` | 89 | 66 | 26% |
| `event` | 96 | 65 | 32% |
| `event-kept` | 94 | 63 | 33% |
| `event-no-data` | 67 | 47 | 30% |
| `event-user` | 93 | 63 | 32% |
| `presence` | 132 | 97 | 27% |
| `reply-error` | 90 | 70 | 22% |
| `reply-history` | 177 | 123 | 31% |
| `reply-ok` | 97 | 68 | 30% |
| `reply-rejected` | 111 | 87 | 22% |
| `reply-resynced` | 113 | 81 | 28% |
| `snapshot` | 250 | 184 | 26% |
| `snapshot-missed` | 357 | 250 | 30% |

### Every run

The three runs of each set, in the order the sets ran. "Off" is a set with `DOTNET_GCDynamicAdaptationMode=0`; only its
bytes allocated are used above.

| Runs 1, 2, 3 | `main` A | `main` B | JSON A | MessagePack A | JSON B | `main` C | MessagePack B | JSON C | MessagePack C | JSON D | MessagePack D | `main` D | JSON E | `main` E | `main`, off | JSON, off | MessagePack, off |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Many small rooms: request to reply, p50 (ms) | 1.3, 1.4, 1.3 | 1.2, 1.2, 1.1 | 1.3, 1.3, 1.1 | 1.3, 1.2, 1.3 | 1.3, 1.4, 1.1 | 1.0, 1.2, 1.1 | 1.1, 1.4, 1.3 | 1.2, 1.2, 1.2 | 1.1, 1.0, 1.1 | 0.9, 0.9, 0.9 | 1.0, 1.0, 0.9 | 1.0, 0.9, 0.9 | 1.1, 1.1, 1.0 | 1.0, 0.9, 0.9 | 1.1, 1.3, 1.1 | 0.9, 1.2, 1.2 | 1.0, 1.0, 1.1 |
| Many small rooms: request to reply, p95 (ms) | 4.9, 4.0, 3.0 | 5.4, 3.1, 3.1 | 5.5, 3.4, 3.0 | 5.7, 3.7, 3.9 | 5.4, 4.7, 3.2 | 3.5, 3.0, 2.9 | 5.5, 3.6, 3.6 | 4.3, 3.0, 3.8 | 4.6, 3.3, 3.0 | 4.9, 2.7, 2.9 | 3.5, 3.0, 2.7 | 4.9, 2.4, 2.7 | 4.0, 3.0, 2.2 | 4.2, 2.5, 3.4 | 4.3, 3.1, 3.2 | 3.6, 2.8, 2.8 | 4.1, 2.8, 2.7 |
| Many small rooms: request to reply, p99 (ms) | 9.4, 10.6, 7.2 | 9.5, 6.8, 8.0 | 10.4, 8.9, 9.2 | 14.2, 13.8, 9.0 | 10.1, 17.4, 10.9 | 10.3, 6.0, 6.5 | 10.7, 7.9, 8.3 | 10.8, 13.6, 9.0 | 10.0, 17.7, 5.7 | 10.6, 8.6, 8.5 | 9.5, 6.1, 9.9 | 11.9, 7.6, 7.3 | 8.1, 7.5, 6.5 | 9.0, 6.7, 9.8 | 8.7, 6.9, 7.8 | 8.0, 6.9, 7.1 | 8.0, 6.9, 6.1 |
| Many small rooms: command to event, p50 (ms) | 1.3, 1.4, 1.3 | 1.2, 1.2, 1.1 | 1.2, 1.3, 1.1 | 1.3, 1.2, 1.3 | 1.3, 1.4, 1.1 | 1.0, 1.2, 1.1 | 1.1, 1.4, 1.3 | 1.1, 1.2, 1.2 | 1.1, 1.0, 1.1 | 0.9, 0.9, 0.9 | 1.0, 1.0, 0.9 | 1.0, 0.9, 0.9 | 1.1, 1.1, 0.9 | 1.0, 0.9, 0.9 | 1.1, 1.3, 1.1 | 0.9, 1.2, 1.2 | 1.0, 1.0, 1.1 |
| Many small rooms: command to event, p95 (ms) | 5.0, 4.0, 3.1 | 5.4, 3.3, 3.1 | 5.7, 3.5, 3.1 | 5.7, 3.7, 4.1 | 5.5, 4.6, 3.2 | 3.6, 2.9, 2.9 | 5.3, 3.6, 3.7 | 4.6, 3.1, 3.9 | 5.0, 3.2, 3.0 | 4.7, 2.8, 3.0 | 3.4, 3.0, 2.7 | 4.7, 2.4, 2.8 | 4.1, 3.0, 2.2 | 4.2, 2.6, 3.4 | 4.5, 3.1, 3.1 | 3.6, 2.9, 2.8 | 4.4, 2.8, 2.7 |
| Many small rooms: command to event, p99 (ms) | 10.2, 10.9, 7.5 | 10.5, 6.9, 8.0 | 11.1, 8.9, 8.6 | 13.9, 17.1, 11.5 | 10.2, 17.2, 10.8 | 10.4, 6.0, 6.6 | 11.1, 8.7, 9.3 | 13.3, 13.6, 10.2 | 10.0, 19.1, 6.0 | 10.5, 11.5, 8.8 | 10.5, 6.2, 10.2 | 12.0, 10.6, 7.5 | 8.6, 7.5, 6.6 | 8.9, 7.2, 9.9 | 9.1, 7.1, 7.9 | 8.1, 8.0, 10.3 | 9.6, 6.7, 5.8 |
| Many small rooms: gateways, CPU time (s) | 8.4, 8.8, 8.7 | 8.2, 8.5, 8.5 | 8.6, 8.5, 8.2 | 8.8, 8.6, 8.9 | 8.6, 10.0, 8.3 | 8.0, 8.5, 8.4 | 8.4, 9.1, 8.7 | 8.1, 8.4, 8.4 | 8.2, 8.2, 8.4 | 7.8, 8.0, 8.2 | 7.8, 8.4, 8.2 | 7.9, 7.7, 8.0 | 8.1, 8.4, 7.9 | 7.9, 8.2, 8.0 | 8.1, 8.7, 8.1 | 7.7, 8.4, 8.3 | 8.0, 8.3, 8.3 |
| Many small rooms: gateways, allocated (MB) | 39.4, 39.5, 39.3 | 39.1, 39.3, 39.0 | 39.6, 39.1, 39.4 | 32.4, 32.6, 33.0 | 38.9, 39.1, 39.5 | 39.7, 39.5, 39.4 | 32.7, 32.5, 32.8 | 39.1, 39.5, 39.6 | 32.3, 33.5, 32.7 | 39.6, 39.7, 39.7 | 32.6, 32.5, 33.4 | 39.7, 39.7, 39.6 | 39.4, 39.6, 39.7 | 39.5, 39.7, 40.2 | 39.3, 39.4, 39.9 | 39.4, 39.8, 39.3 | 32.3, 33.0, 32.6 |
| Many small rooms: silo, CPU time (s) | 5.4, 5.8, 5.6 | 5.4, 5.3, 5.2 | 5.4, 5.5, 5.3 | 5.5, 5.4, 5.5 | 5.5, 6.4, 5.1 | 4.9, 5.3, 5.3 | 5.1, 5.8, 5.5 | 5.3, 5.2, 5.5 | 5.3, 5.1, 5.3 | 4.8, 4.9, 5.1 | 4.9, 5.1, 5.0 | 5.0, 4.7, 5.0 | 5.1, 5.2, 4.9 | 5.1, 5.1, 4.8 | 5.1, 5.7, 5.4 | 4.8, 5.3, 5.4 | 5.1, 5.2, 5.1 |
| Many small rooms: silo, allocated (MB) | 128.8, 128.9, 128.9 | 128.8, 128.8, 128.8 | 128.9, 128.8, 128.8 | 128.9, 128.8, 128.9 | 128.7, 129.1, 128.8 | 128.8, 128.8, 128.9 | 129.0, 128.8, 128.7 | 128.8, 128.9, 128.8 | 128.7, 128.8, 128.8 | 128.8, 128.8, 128.8 | 128.9, 128.8, 128.8 | 128.8, 128.8, 129.1 | 128.8, 128.7, 128.8 | 128.7, 129.0, 128.9 | 128.9, 128.8, 128.8 | 128.8, 128.8, 128.8 | 128.9, 128.8, 128.7 |
| Big room: request to reply, p50 (ms) | 5.0, 4.7, 4.6 | 4.7, 4.4, 4.1 | 4.1, 3.7, 3.5 | 4.2, 4.2, 5.0 | 4.7, 4.5, 4.7 | 4.5, 4.3, 3.6 | 4.3, 3.5, 4.1 | 4.3, 4.3, 4.4 | 4.0, 4.4, 4.0 | 3.5, 3.6, 3.5 | 4.5, 4.3, 4.1 | 4.1, 3.9, 4.0 | 3.8, 3.5, 4.1 | 4.3, 4.2, 3.2 | 3.5, 4.2, 4.1 | 3.7, 4.4, 4.2 | 4.0, 4.2, 4.3 |
| Big room: request to reply, p95 (ms) | 7.5, 7.3, 6.8 | 8.2, 6.9, 7.1 | 9.7, 5.8, 5.5 | 7.1, 7.3, 7.4 | 9.2, 7.6, 7.3 | 6.9, 7.8, 5.4 | 6.8, 6.4, 7.8 | 8.1, 7.5, 7.3 | 8.0, 7.9, 6.7 | 6.2, 5.7, 5.3 | 7.2, 8.2, 6.7 | 7.5, 6.5, 5.5 | 7.9, 6.2, 6.8 | 7.8, 7.4, 5.8 | 6.9, 6.9, 6.7 | 6.4, 7.4, 7.5 | 6.8, 6.9, 6.8 |
| Big room: request to reply, p99 (ms) | 23.9, 25.2, 10.1 | 21.1, 11.6, 15.6 | 14.8, 12.6, 10.8 | 8.9, 26.3, 9.3 | 14.1, 10.1, 14.7 | 10.2, 19.0, 13.7 | 11.8, 9.2, 13.3 | 18.6, 16.6, 9.0 | 24.4, 14.0, 9.3 | 12.8, 7.2, 11.5 | 15.0, 17.1, 15.4 | 17.4, 12.2, 17.4 | 14.0, 7.8, 9.0 | 11.1, 11.6, 16.0 | 11.7, 8.4, 8.2 | 8.0, 10.2, 8.4 | 9.7, 8.4, 8.7 |
| Big room: command to event, p50 (ms) | 5.0, 4.9, 4.9 | 4.8, 4.5, 4.4 | 4.1, 3.9, 3.7 | 4.5, 4.3, 5.0 | 4.8, 4.6, 4.8 | 4.6, 4.6, 3.8 | 4.8, 3.8, 4.4 | 4.5, 4.4, 4.5 | 4.2, 4.6, 4.4 | 3.6, 3.7, 3.6 | 4.8, 4.4, 4.3 | 4.3, 4.0, 4.1 | 3.8, 3.6, 4.4 | 4.5, 4.5, 3.4 | 3.9, 4.4, 4.3 | 3.8, 4.6, 4.4 | 4.3, 4.2, 4.5 |
| Big room: command to event, p95 (ms) | 7.9, 7.7, 8.2 | 7.9, 6.8, 6.8 | 9.1, 6.0, 5.5 | 7.3, 7.2, 7.3 | 8.7, 6.8, 7.4 | 7.8, 7.2, 5.5 | 8.4, 6.3, 8.1 | 7.8, 7.0, 7.5 | 7.7, 7.8, 6.8 | 6.6, 5.9, 5.3 | 7.2, 8.0, 6.7 | 7.5, 6.4, 6.2 | 7.8, 6.8, 7.4 | 7.5, 7.4, 5.9 | 6.1, 6.6, 6.5 | 6.2, 7.0, 7.4 | 7.0, 6.5, 6.5 |
| Big room: command to event, p99 (ms) | 24.0, 27.1, 10.4 | 22.0, 11.4, 15.7 | 14.6, 12.4, 10.7 | 9.3, 26.1, 9.1 | 13.7, 10.6, 14.6 | 18.4, 19.7, 13.5 | 15.4, 9.2, 13.2 | 14.7, 16.2, 21.6 | 24.1, 10.9, 22.8 | 12.8, 7.4, 17.6 | 14.7, 16.8, 15.3 | 17.3, 12.2, 17.5 | 14.0, 7.7, 14.4 | 11.0, 11.4, 16.0 | 9.4, 8.0, 8.2 | 7.7, 11.0, 8.4 | 9.0, 7.6, 8.6 |
| Big room: gateways while the events ran, CPU time (s) | 2.1, 2.5, 2.4 | 2.4, 2.3, 2.5 | 2.1, 2.4, 2.3 | 2.2, 2.4, 2.5 | 2.3, 2.2, 2.3 | 2.0, 2.4, 2.3 | 2.3, 2.5, 2.4 | 2.3, 2.4, 2.4 | 2.1, 2.4, 2.4 | 2.2, 2.2, 2.2 | 2.4, 2.3, 2.4 | 2.3, 2.3, 2.3 | 2.3, 2.2, 2.3 | 2.3, 2.4, 2.2 | 2.1, 2.4, 2.2 | 2.4, 2.4, 2.4 | 2.5, 2.3, 2.3 |
| Big room: gateways while the events ran, allocated (MB) | 12.4, 12.4, 12.4 | 12.4, 12.6, 12.4 | 12.4, 12.4, 12.4 | 11.7, 11.7, 11.7 | 12.4, 12.4, 12.4 | 12.6, 12.4, 12.6 | 11.7, 11.7, 11.7 | 12.4, 12.4, 12.4 | 11.7, 11.7, 11.9 | 12.4, 12.4, 12.4 | 11.7, 11.7, 11.9 | 12.4, 12.6, 12.4 | 12.4, 12.4, 12.4 | 12.6, 12.4, 12.4 | 12.4, 12.4, 12.4 | 12.4, 12.4, 12.4 | 11.7, 11.7, 11.9 |
| Big room: silo while the events ran, CPU time (s) | 0.8, 0.8, 0.8 | 0.7, 0.8, 0.7 | 0.7, 0.7, 0.7 | 0.8, 0.7, 0.8 | 0.9, 0.7, 0.7 | 0.8, 0.7, 0.7 | 0.8, 0.7, 0.8 | 0.8, 0.7, 0.8 | 0.8, 0.8, 0.8 | 0.7, 0.8, 0.7 | 0.8, 0.7, 0.7 | 0.7, 0.6, 0.7 | 0.6, 0.7, 0.8 | 0.8, 0.7, 0.7 | 0.7, 0.7, 0.7 | 0.7, 0.7, 0.7 | 0.7, 0.7, 0.7 |
| Big room: silo while the events ran, allocated (MB) | 59.6, 59.5, 59.5 | 59.5, 60.5, 59.5 | 59.6, 59.6, 59.6 | 59.6, 59.6, 59.6 | 59.6, 59.6, 59.5 | 60.4, 59.6, 60.5 | 59.6, 59.6, 59.6 | 59.6, 59.6, 59.6 | 59.6, 59.5, 60.5 | 59.5, 59.5, 59.5 | 59.6, 59.6, 60.5 | 59.6, 60.4, 59.6 | 59.6, 59.5, 59.5 | 60.4, 59.5, 59.5 | 59.6, 59.6, 59.5 | 59.6, 59.6, 59.5 | 59.6, 59.6, 60.5 |
| Big room: gateways while the members joined, CPU time (s) | 0.4, 0.4, 0.3 | 0.3, 0.4, 0.4 | 0.4, 0.4, 0.3 | 0.3, 0.3, 0.4 | 0.4, 0.4, 0.4 | 0.4, 0.3, 0.3 | 0.3, 0.3, 0.4 | 0.3, 0.4, 0.4 | 0.3, 0.4, 0.3 | 0.3, 0.4, 0.3 | 0.4, 0.4, 0.3 | 0.3, 0.2, 0.3 | 0.3, 0.3, 0.4 | 0.4, 0.3, 0.3 | 0.2, 0.3, 0.3 | 0.3, 0.3, 0.3 | 0.3, 0.3, 0.3 |
| Big room: gateways while the members joined, allocated (MB) | 65.8, 65.9, 65.9 | 66.1, 66.2, 65.9 | 66.8, 66.4, 65.8 | 36.7, 37.2, 37.4 | 66.1, 66.4, 66.3 | 66.8, 66.0, 66.3 | 37.2, 37.4, 37.0 | 65.6, 65.7, 65.8 | 36.9, 37.1, 37.5 | 66.3, 66.1, 66.4 | 37.1, 37.3, 37.0 | 65.9, 66.0, 65.7 | 66.2, 65.9, 66.2 | 66.1, 65.9, 66.2 | 66.4, 66.7, 65.8 | 66.5, 66.2, 65.5 | 36.7, 37.3, 37.5 |
| Big room: silo while the members joined, CPU time (s) | 0.3, 0.4, 0.3 | 0.3, 0.4, 0.4 | 0.3, 0.3, 0.3 | 0.3, 0.3, 0.3 | 0.4, 0.4, 0.4 | 0.3, 0.4, 0.3 | 0.3, 0.3, 0.3 | 0.3, 0.3, 0.3 | 0.3, 0.3, 0.3 | 0.3, 0.3, 0.3 | 0.3, 0.3, 0.3 | 0.3, 0.3, 0.3 | 0.3, 0.3, 0.2 | 0.3, 0.4, 0.2 | 0.2, 0.2, 0.2 | 0.2, 0.2, 0.2 | 0.2, 0.2, 0.2 |
| Big room: silo while the members joined, allocated (MB) | 142.6, 142.5, 142.4 | 142.6, 143.4, 142.6 | 142.5, 142.3, 142.4 | 143.4, 142.3, 143.5 | 143.7, 143.4, 143.9 | 142.4, 144.2, 143.6 | 142.5, 142.5, 143.1 | 142.5, 144.0, 143.9 | 144.0, 142.4, 143.1 | 142.3, 142.6, 143.5 | 142.4, 143.9, 142.7 | 142.3, 144.0, 144.0 | 143.0, 142.6, 143.7 | 142.8, 142.7, 142.4 | 143.3, 142.9, 142.4 | 143.8, 142.4, 143.0 | 142.5, 142.3, 142.4 |

## Measured (2026-12-18): what looking at the rooms costs

[The dashboard](dashboard.md) lets someone look at a cluster's rooms while they run. This measures what that costs
the rooms, with healthy rooms and with rooms that fail, and how much memory a silo's log of problems takes when every
room fails. **Looking at healthy rooms missed the design's target, by a rule fixed before the first run: five of the
18 latency and CPU figures were above nobody looking's spread by more than its own width.** They are the many small
rooms' "request to reply" p95 (12.5 ms, against 12.0 to 12.1 ms) and p99 (20.5 ms, against 18.0 to 18.1 ms), the
gateways' CPU time there (11.5 s, against 10.8 to 11.0 s), and the big room's "request to reply" p95 (16.4 ms,
against 15.6 to 15.8 ms) and "command to event" p95 (19.2 ms, against 18.3 to 18.7 ms). This goes to the owner.
**The problems a silo keeps when all its rooms fail took 2.52 MB (2,517,524 and 2,510,980 bytes in the two pairs of
dumps), within the target of 8 MB, for these failures;** problems at the bound of 4,000 characters each would take up
to 8,328,000 bytes. What looking costs is reported, not judged; so is what failing costs by itself, which is far
larger than what looking costs.

- **The targets, as the design states them** (section 9): "no difference in latency or CPU beyond the spread of the
  old version against itself while nobody looks", and "at most 8 MB for the problems of a silo whose rooms all
  fail". The spread used here is this build's own: nobody looking, run twice. That was the coordinator's ruling,
  because part 4 adds no code to a room's path and nobody looking was already compared with `main` before the
  metrics, in [the section below](#measured-2026-12-18-room-summaries-and-metrics-while-nobody-looks) and its
  follow-up. With the same build on both sides, the only thing that differs between `--look` and nobody looking is
  the looking.

- **What `--look` asks.** The first gateway maps the dashboard (`AllowAnonymousAccess`), and while the commands of
  each workload run the benchmark asks it two questions: `GET /grainwire/api/v1/rooms` (the list, in the API's
  default order and limit: by attention, 100 rooms) and `GET /grainwire/api/v1/rooms/bench/<id>` (one busy room: the
  first of the many small rooms, whose two players send like every other room's, and the big room itself). Each is
  asked one at a time, the next 2 s after the last was answered. It asks for neither the overview nor the problems,
  and it does not load the page. Each workload of each run had 15 lists and 15 answers for the room.
- **What `--failing` does.** Every room's first player also sends the command `fail` every 2 s while the commands
  run; its handler throws. Those commands are counted apart and are not in the latencies. In the many small rooms
  that is about 2,440 failing commands a second, against about 990 ordinary ones; in the big room one every 2 s.
  Each failure is a problem the silo keeps (at most 1,000, and 10 of one room), and the silo logs it at Error level
  with its stack trace to its console, which the benchmark writes to its own output: about 220,000 log entries and
  276 MB of output for a set of three runs. The rooms have storage, so after each failure the room reloads its
  saved state.
- **Commit:** `97fc6d4` on `feat/dashboard`, which has the dashboard (part 4) and the benchmark's `--look`, `--failing`
  and `--gcdump`. Only this commit is measured. Part 4 does not change a room's path: under `src/`, `git diff --stat
  034d83a 97fc6d4 -- src/` (`034d83a`, on `main`, is where this branch starts, with parts 1 to 3) lists 15 files of
  `src/GrainWire.Dashboard` and one line of `src/GrainWire.Abstractions/GrainWire.Abstractions.csproj`, which lets the
  dashboard see the package's internals; nothing in `GrainWire.Server`, `GrainWire.Client` or the code of
  `GrainWire.Abstractions` changes. The Dashboard assembly is loaded in every process of this build, with or without
  `--look`, because Orleans loads every application part; without `--look` no dashboard service is registered and none
  of its code runs, and since every comparison here is between runs of the same build, that is on both sides.
- **Machine:** the same as below: Windows 11 10.0.26300 (ARM64), 10 logical cores, 31 GB RAM as the benchmark reports
  it, .NET 10.0.16, MqttWire 0.1.0-preview.6. It runs the silo, both gateways and the load generator.
- **Workload:** `run --runs 3` with the benchmark's defaults, both workloads ("many small rooms", 5,000 rooms of
  two players, and "one big room", 1,000 members), each run in fresh processes. The benchmark was built once
  (`dotnet build -c Release`) and run from its built output, so nothing was built between runs.
- **Runs:** nine sets of three runs on 18 December 2026, one at a time, from 18:22 to 19:13 local time. With the
  default collector, for latency and CPU time: nobody looking A (18:22 to 18:26) and B (18:28 to 18:32), then
  `--look` (18:34 to 18:38), `--failing` (18:40 to 18:44) and `--look --failing` (18:46 to 18:50). Then each of the
  four kinds once more with `DOTNET_GCDynamicAdaptationMode=0` in the environment of every process, for bytes
  allocated only, each with `--gcdump` to its own directory: nobody looking (18:51 to 18:55), `--look` (18:57 to
  19:01), `--failing` (19:03 to 19:07) and `--look --failing` (19:09 to 19:13). The dump is taken after a run's
  figures are read, so it changes none of them.
- **A quiet machine:** each set started only after two one-minute checks in a row in which no build, test or .NET
  process other than the benchmark used 1 s of CPU time or started. The check ran once a minute from 18:21 to 19:15,
  55 checks; in none did such a process use 1 s or start. An earlier start of the check, from 18:14, counted the
  desktop app's web view (`msedgewebview2`) as a browser test and so found no quiet minute; it was restarted without
  it at 18:20, before any set. Everything else on the machine, mostly an IDE's background processes (Visual Studio
  with ReSharper) and Task Manager, used 22.9 to 29.3 s of CPU time a minute in the 35 checks in which the benchmark
  ran, 3.8 to 4.9% of the ten cores, and 28.0 to 33.2 s in the 20 in which it did not (before, between and after the
  sets). The IDE gave way under load: its busiest process used 9.2 to 12.3 s a minute while the benchmark ran and
  10.9 to 14.3 s while it did not. That is more than in the sets below (8.3 to 15.2 s a minute). No set failed, and
  none was discarded or run again.
- **The rule, fixed before the first run.** A figure's spread is the range of the medians of nobody looking A and
  B, and its width is the gap between them. A set's median is within it, below it, above it by no more than its
  width (a difference smaller than the spread is not a result, by [the method](step-7-measure-again.md)), or above
  it by more than its width: a miss. With a width of 0, anything above it is a miss. Figures are compared as the
  benchmark prints them, to 0.1 ms and 0.1 s. Looking at healthy rooms is `--look` against nobody looking; the target
  is met when none of the 18 figures of the table is a miss. Looking at failing rooms is `--look --failing` against
  `--failing`, since throwing, logging and keeping the problems cost by themselves; it is reported with the same
  width as a yardstick, and not judged. Nothing was to be run again to replace a miss.
- **The rule has two sets for the spread,** as the method asks, so it is narrow: 0.1 ms wide on the small rooms'
  "request to reply" p95 and p99. The sets below had three of the older commit and a wider spread; these are a
  different day, machine load and commit, and are compared only with each other.

| Median of three runs | Nobody A | Nobody B | Nobody, spread | `--look` | `--look`, by the rule | `--failing` | `--look --failing` | `--look --failing` minus `--failing` |
|---|---:|---:|---:|---:|---|---:|---:|---:|
| Many small rooms: request to reply, p50 (ms) | 4.9 | 4.4 | 4.4 to 4.9 | 4.4 | within | 4.8 | 4.6 | -0.2 |
| Many small rooms: request to reply, p95 (ms) | 12.0 | 12.1 | 12.0 to 12.1 | **12.5** | **a miss**, 0.4 above | 25.2 | 26.0 | +0.8 |
| Many small rooms: request to reply, p99 (ms) | 18.1 | 18.0 | 18.0 to 18.1 | **20.5** | **a miss**, 2.4 above | 34.9 | 43.4 | +8.5 |
| Many small rooms: command to event, p50 (ms) | 5.2 | 4.8 | 4.8 to 5.2 | 4.6 | below | 5.1 | 4.8 | -0.3 |
| Many small rooms: command to event, p95 (ms) | 12.8 | 12.6 | 12.6 to 12.8 | 12.7 | within | 25.6 | 26.5 | +0.9 |
| Many small rooms: command to event, p99 (ms) | 20.6 | 18.5 | 18.5 to 20.6 | 20.6 | within | 36.3 | 43.4 | +7.1 |
| Many small rooms: gateways, CPU time (s) | 10.8 | 11.0 | 10.8 to 11.0 | **11.5** | **a miss**, 0.5 above | 22.7 | 23.6 | +0.9 |
| Many small rooms: silo, CPU time (s) | 6.3 | 6.9 | 6.3 to 6.9 | 6.6 | within | 22.9 | 23.2 | +0.3 |
| Big room: request to reply, p50 (ms) | 8.3 | 7.6 | 7.6 to 8.3 | 8.0 | within | 7.4 | 7.5 | +0.1 |
| Big room: request to reply, p95 (ms) | 15.8 | 15.6 | 15.6 to 15.8 | **16.4** | **a miss**, 0.6 above | 14.0 | 14.8 | +0.8 |
| Big room: request to reply, p99 (ms) | 21.6 | 17.8 | 17.8 to 21.6 | **22.0** | above, by 0.4 | 16.5 | 19.4 | +2.9 |
| Big room: command to event, p50 (ms) | 11.5 | 11.2 | 11.2 to 11.5 | 10.6 | below | 10.8 | 10.7 | -0.1 |
| Big room: command to event, p95 (ms) | 18.3 | 18.7 | 18.3 to 18.7 | **19.2** | **a miss**, 0.5 above | 17.3 | 18.1 | +0.8 |
| Big room: command to event, p99 (ms) | 26.5 | 23.6 | 23.6 to 26.5 | 24.9 | within | 22.2 | 24.9 | +2.7 |
| Big room, joining: gateways, CPU time (s) | 6.7 | 5.4 | 5.4 to 6.7 | 5.8 | within | 5.8 | 5.7 | -0.1 |
| Big room, joining: silo, CPU time (s) | 2.5 | 2.3 | 2.3 to 2.5 | 2.2 | below | 2.4 | 2.2 | -0.2 |
| Big room, events: gateways, CPU time (s) | 6.7 | 6.0 | 6.0 to 6.7 | 6.7 | within | 5.8 | 6.8 | +1.0 |
| Big room, events: silo, CPU time (s) | 3.2 | 2.6 | 2.6 to 3.2 | 2.9 | within | 2.6 | 2.6 | +0.0 |

A figure in bold is above nobody looking's spread. In all 27 runs, the nine sets with both collector settings, no
ordinary command failed, every delivery arrived once (none missing, duplicated or not expected), no presence message
was missing, no connection ended, and after a gateway was killed all 500 of its members came back. Every run:

| Every run, in the order run | Nobody A | Nobody B | `--look` | `--failing` | `--look --failing` |
|---|---|---|---|---|---|
| Many small rooms: request to reply, p50 (ms) | 4.4 · 4.9 · 5.0 | 5.0 · 4.1 · 4.4 | 4.4 · 4.8 · 4.3 | 5.5 · 4.8 · 3.7 | 4.6 · 4.0 · 4.8 |
| Many small rooms: request to reply, p95 (ms) | 14.1 · 11.6 · 12.0 | 12.5 · 12.1 · 10.6 | 12.2 · 12.8 · 12.5 | 26.3 · 25.2 · 16.7 | 26.0 · 24.3 · 26.3 |
| Many small rooms: request to reply, p99 (ms) | 20.7 · 18.1 · 17.2 | 30.1 · 18.0 · 15.7 | 17.1 · 26.6 · 20.5 | 59.7 · 34.9 · 32.1 | 38.3 · 43.4 · 53.6 |
| Many small rooms: command to event, p50 (ms) | 4.6 · 5.2 · 5.2 | 5.2 · 4.4 · 4.8 | 4.6 · 4.9 · 4.6 | 5.7 · 5.1 · 3.9 | 4.8 · 4.3 · 5.0 |
| Many small rooms: command to event, p95 (ms) | 14.7 · 12.3 · 12.8 | 12.6 · 13.1 · 11.3 | 12.7 · 13.0 · 12.7 | 26.4 · 25.6 · 16.8 | 26.5 · 24.3 · 26.7 |
| Many small rooms: command to event, p99 (ms) | 22.9 · 20.6 · 17.5 | 30.1 · 18.5 · 16.2 | 18.7 · 25.4 · 20.6 | 59.7 · 36.3 · 33.4 | 38.3 · 43.4 · 53.8 |
| Many small rooms: gateways, CPU time (s) | 10.8 · 11.2 · 10.1 | 11.1 · 11.0 · 10.3 | 10.1 · 11.5 · 11.5 | 24.0 · 22.7 · 21.5 | 23.6 · 23.0 · 25.3 |
| Many small rooms: silo, CPU time (s) | 6.2 · 6.9 · 6.3 | 6.2 · 6.9 · 7.1 | 6.6 · 6.3 · 7.1 | 23.2 · 22.9 · 22.8 | 23.2 · 24.3 · 21.6 |
| Many small rooms: commands completed | 29,683 · 29,612 · 29,737 | 29,661 · 29,794 · 29,715 | 29,775 · 29,755 · 29,673 | 29,768 · 29,783 · 29,869 | 29,780 · 29,708 · 29,721 |
| Big room: request to reply, p50 (ms) | 7.8 · 8.3 · 9.0 | 9.0 · 7.6 · 7.4 | 8.4 · 7.0 · 8.0 | 7.5 · 7.4 · 4.8 | 7.2 · 7.8 · 7.5 |
| Big room: request to reply, p95 (ms) | 15.8 · 15.5 · 16.0 | 15.6 · 15.7 · 14.5 | 16.4 · 14.7 · 16.8 | 15.5 · 14.0 · 10.9 | 14.0 · 16.3 · 14.8 |
| Big room: request to reply, p99 (ms) | 21.8 · 21.6 · 20.6 | 21.2 · 17.3 · 17.8 | 19.1 · 23.3 · 22.0 | 18.1 · 16.5 · 15.5 | 18.4 · 19.4 · 26.2 |
| Big room: command to event, p50 (ms) | 11.5 · 11.4 · 12.3 | 12.0 · 11.2 · 11.1 | 11.5 · 10.3 · 10.6 | 11.6 · 10.8 · 7.7 | 10.5 · 11.4 · 10.7 |
| Big room: command to event, p95 (ms) | 19.5 · 18.3 · 18.3 | 18.7 · 18.3 · 18.8 | 19.2 · 18.1 · 19.5 | 17.6 · 17.3 · 13.7 | 18.1 · 18.0 · 18.8 |
| Big room: command to event, p99 (ms) | 26.5 · 22.7 · 41.9 | 24.3 · 20.4 · 23.6 | 22.7 · 24.9 · 25.7 | 22.2 · 23.1 · 17.2 | 24.9 · 22.1 · 27.4 |
| Big room, joining: gateways, CPU time (s) | 5.9 · 6.7 · 6.9 | 5.4 · 5.4 · 5.9 | 6.3 · 5.7 · 5.8 | 5.5 · 6.8 · 5.8 | 5.7 · 5.9 · 5.2 |
| Big room, joining: silo, CPU time (s) | 2.5 · 2.4 · 2.5 | 2.2 · 2.4 · 2.3 | 2.2 · 2.5 · 2.1 | 2.5 · 2.4 · 2.3 | 2.0 · 2.4 · 2.2 |
| Big room, events: gateways, CPU time (s) | 6.0 · 6.7 · 6.8 | 6.0 · 6.0 · 6.6 | 6.7 · 6.9 · 6.2 | 5.8 · 5.8 · 4.1 | 7.3 · 6.8 · 5.3 |
| Big room, events: silo, CPU time (s) | 3.2 · 2.6 · 3.5 | 3.1 · 2.6 · 2.5 | 2.9 · 2.5 · 3.0 | 2.9 · 2.4 · 2.6 | 2.5 · 2.7 · 2.6 |
| Big room: commands sent | 127 · 130 · 128 | 126 · 128 · 130 | 129 · 130 · 127 | 128 · 128 · 145 | 129 · 129 · 128 |

- **Looking at healthy rooms: the target is missed on five figures.** By the rule, `--look` is a miss on the small
  rooms' "request to reply" p95 (12.5 ms, 0.4 ms above a spread 0.1 ms wide) and p99 (20.5 ms, 2.4 ms above, width
  0.1 ms), on their gateways' CPU time (11.5 s, 0.5 s above, width 0.2 s), and on the big room's "request to reply"
  p95 (16.4 ms, 0.6 ms above, width 0.2 ms) and "command to event" p95 (19.2 ms, 0.5 ms above, width 0.4 ms). The big
  room's "request to reply" p99 is above by 0.4 ms, within the width of 3.8 ms. The other 12 figures are within the
  spread or below it, the small rooms' silo CPU time among them (6.6 s, against 6.3 to 6.9 s).
- **What the missed figures rest on.** The small rooms' p95s and p99s rest on about 29,700 replies a run: a p95 is
  about the 1,485th slowest, a p99 the 297th. The run figures overlap: the small rooms' "request to reply" p99 was
  17.1, 26.6 and 20.5 ms with `--look` against 20.7, 18.1, 17.2, 30.1, 18.0 and 15.7 ms with nobody looking, and its
  p95 12.2, 12.8 and 12.5 ms against 14.1, 11.6, 12.0, 12.5, 12.1 and 10.6 ms. A big-room run sent 126 to 130
  commands, so its "request to reply" p95 is about the 7th slowest reply of a run, and its "command to event" p95
  about the 6,400th slowest of about 128,000 deliveries, some six events' worth. The gateways' CPU time is the sum of
  both gateways; the dashboard runs in the first one, which also carries half the connections. Why each figure is
  higher was not measured, and nothing was run again to replace a miss.
- **A plausible cause: reasoning from the code, not measured.** *The big room.* A look into a room is a one-time grain
  timer queued on the room's own activation, which does not interleave with its operations (`RoomLook` in
  `src/GrainWire.Abstractions/Internal/Inspection`). In its turn the room serializes the state it shows (by default its
  state: here the 50 KB the benchmark pads it with) and lists up to 500 of its members. The big room was looked into 15
  times a run while about 128 commands were sent, and a command that arrives during such a turn waits for it. That would
  raise the slow end and not the middle, which is what the figures show: both p95s rose by 0.5 to 0.6 ms, while both
  p50s were within the spread or below it (8.0 and 10.6 ms). It also fits the bytes below: about 260 KB a question at
  the gateways for the big room, against about 140 KB in the small rooms, and 3.8 MB more at the silo against 0.3 MB.
  How long a look's turn takes was not measured. *Against it, also reasoning, not measured:* a reviewer's estimate puts
  one look's turn (serializing about 50 KB of state and listing 500 members) at about 0.1 to 0.2 ms. That could delay
  roughly one command in ten (15 looks against about 128 commands a run) by that much, and so fits a rise of 0.6 ms
  in a p95 poorly. And the spread the rule uses is the range of two sets' medians, which single runs of nobody looking
  exceed widely: the small rooms' "request to reply" p95 ranged from 10.6 to 14.1 ms over those six runs, against a
  spread of 12.0 to 12.1 ms, and the big room's from 14.5 to 16.0 ms, against 15.6 to 15.8 ms. Both readings are
  given for the owner; the verdict, by the rule, stays missed. *The small rooms.* The room looked at is one of 5,000,
  with about 6 of a run's about 29,700 replies (one command every 5 s for 30 s; its 12 deliveries are the events at
  its two players), so its turns cannot move a p95 or a p99. If those misses are real, they come from what
  looking costs outside the rooms: the first gateway's HTTP requests, JSON and calls to the silo, in the process that
  also serves half the connections (the gateways' CPU time is one of the misses), or the silo ranking the summaries of
  all its rooms (5,000 in the small rooms) for each list (`RoomOrder.Select`); the silo's CPU time stayed within its
  spread.
- **Context that AGENTS.md leaves out of the judgement.** Latency and CPU time are judged only from the runs with the
  default collector, so this does not change the verdict, which stays missed. The adaptation-off sets of the same
  session go the other way on all five missed figures: `--look` against nobody looking was 11.5 against 12.4 ms (the
  small rooms' "request to reply" p95), 15.5 against 16.9 ms (its p99), 11.5 against 12.1 s (their gateways' CPU
  time), 13.4 against 15.8 ms (the big room's "request to reply" p95) and 16.8 against 17.4 ms (its "command to
  event" p95). And run by run, only two of the five medians lie above every one of the six runs of nobody looking:
  the small rooms' gateways' CPU time (11.5 s; its runs 10.1, 11.5 and 11.5 s, against at most 11.2 s) and the big
  room's "request to reply" p95 (16.4 ms; its runs 16.4, 14.7 and 16.8 ms, against at most 16.0 ms).
- **What failing costs by itself (reported).** About 2,440 failing commands a second in the many small rooms doubled
  the gateways' CPU time (22.7 s against 10.8 to 11.0 s), more than tripled the silo's (22.9 s against 6.3 to 6.9 s),
  and doubled the ordinary commands' p95s (25.2 ms "request to reply" and 25.6 ms "command to event", against 12.0
  to 12.8 ms). The big room, with one failing command every 2 s, was within or below nobody looking's spread on
  every figure.
- **Something in the failing sets that was not looked into.** In the default-collector sets with failing rooms, the
  silo allocated 1,688.2 to 2,887.3 MB while the big room's members joined, against 1,666.3 to 1,669.0 MB in every
  other run of either collector setting, the adaptation-off failing sets included. Run 3 of `--failing` also sent 145
  big-room commands (126 to 130 in every other default-collector run) and had the lowest big-room p50s of all (4.8 ms
  "request to reply", 7.7 ms "command to event"). A guess, not measured: work left over from the small rooms'
  failures, such as writing their log entries, may still run when the big room starts. None of it changes a verdict:
  nothing in the failing sets is judged.
- **Looking at failing rooms (reported).** `--look --failing` against `--failing` differs by more than nobody
  looking's width on the small rooms' "request to reply" p95 (+0.8 ms) and p99 (+8.5 ms), "command to event" p95
  (+0.9 ms) and p99 (+7.1 ms), and gateways' CPU time (+0.9 s), and on the big room's "request to reply" p95 (+0.8 ms),
  "command to event" p95 (+0.8 ms) and gateways' CPU time while the events ran (+1.0 s). The other ten are within it.
  The runs of both failing sets vary widely: the small rooms' "request to reply" p99 was 32.1 to 59.7 ms with
  `--failing` and 38.3 to 53.6 ms with `--look --failing`.
- **The dashboard's answers.** In all 12 runs with `--look` (both collector settings), each workload had 15 lists and
  15 answers for its room, and no question failed. The medians of the answers' p50s, with the default collector:
  while the small rooms ran, 8.4 ms for the list and 8.4 ms for the room (9.2 and 7.8 ms with failing rooms); while
  the big room's events ran, 6.4 ms for the list and 7.0 ms for the big room (6.9 and 10.0 ms with failing rooms).
- **The failing commands.** In the 12 runs with `--failing`, 880,377 were sent: 880,199 in the small rooms (73,016 to
  73,905 a run) and 178 in the big room (14 or 15 a run). Every one was refused, as it should be; none went
  without a reply, and none was accepted. The silo logged exactly as many failures as were sent in each set.

Bytes allocated, from the four sets run with the collector's dynamic adaptation off (1 MB = 1,048,576 bytes, as the
benchmark prints it):

| Three runs → median | Nobody looking | `--look` | `--failing` | `--look --failing` |
|---|---|---|---|---|
| Many small rooms: commands completed | 29,733 · 29,800 · 29,749 → **29,749** | 29,624 · 29,813 · 29,725 → **29,725** | 29,747 · 29,864 · 29,824 → **29,824** | 29,859 · 29,637 · 29,575 → **29,637** |
| Many small rooms: silo, allocated (MB) | 1,337.9 · 1,340.6 · 1,338.8 → **1,338.8** | 1,334.4 · 1,342.7 · 1,339.1 → **1,339.1** | 8,465.3 · 8,441.2 · 8,504.5 → **8,465.3** | 8,464.0 · 8,399.8 · 8,463.6 → **8,463.6** |
| Many small rooms: gateways, allocated (MB) | 418.5 · 420.5 · 419.8 → **419.8** | 421.9 · 425.1 · 423.9 → **423.9** | 743.6 · 745.0 · 746.5 → **745.0** | 753.8 · 747.7 · 748.0 → **748.0** |
| Big room, joining: silo, allocated (MB) | 1,667.7 · 1,666.9 · 1,667.7 → **1,667.7** | 1,666.3 · 1,667.1 · 1,666.5 → **1,666.5** | 1,668.0 · 1,668.1 · 1,667.8 → **1,668.0** | 1,666.9 · 1,667.2 · 1,666.7 → **1,666.9** |
| Big room, joining: gateways, allocated (MB) | 596.2 · 595.8 · 596.1 → **596.1** | 594.1 · 594.6 · 594.6 → **594.6** | 598.1 · 597.9 · 595.2 → **597.9** | 595.1 · 596.0 · 594.0 → **595.1** |
| Big room, events: silo, allocated (MB) | 657.2 · 664.5 · 667.0 → **664.5** | 664.3 · 669.6 · 668.3 → **668.3** | 664.6 · 664.3 · 659.6 → **664.3** | 672.6 · 665.2 · 669.4 → **669.4** |
| Big room, events: gateways, allocated (MB) | 101.6 · 104.1 · 104.9 → **104.1** | 110.1 · 111.9 · 111.8 → **111.8** | 103.3 · 103.4 · 101.8 → **103.3** | 112.6 · 110.2 · 111.7 → **111.7** |

- **Bytes allocated by looking (reported).** The gateways allocated 4.1 MB more while the small rooms ran (423.9
  against 419.8 MB) and 7.7 MB more while the big room's events ran (111.8 against 104.1 MB); with failing rooms, 3.0
  and 8.4 MB more. Over the 30 questions of each workload that is about 140 KB a question while the small rooms ran
  and about 260 KB a question for the big room, if all of it is the dashboard's. The silo allocated 0.3 and 3.8 MB
  more (with failing rooms, 1.7 MB less and 5.1 MB more). Each kind has one set of these runs, so there is no spread
  for bytes; in the small rooms the gateways' three runs do not overlap (418.5 to 420.5 MB against 421.9 to 425.1
  MB), and the silo's do.
- **Bytes allocated by failing (reported).** The silo allocated 8,465.3 MB in the small rooms against 1,338.8 MB,
  7,126.5 MB more for about 73,300 failing commands (the set's median), about 100 KB each, with everything a failure
  costs: the exception, the log entry, the problem and the reload of the room's saved state. The gateways allocated
  325.2 MB more, about 4.5 KB a failing command.

**The problems' memory.** Each run of the adaptation-off sets dumped the silo's heap after its last workload, with
dotnet-gcdump. In each of the six dumps with failing rooms the silo kept exactly 1,000 problems, its full log, with
104,000 bytes of their own (104 bytes each). Their strings are the growth of the heap's `System.String` total from
the dumps without failing rooms to those with them, of the same kind:

| Medians of three dumps | `--failing` against nobody looking | `--look --failing` against `--look` |
|---|---:|---:|
| Problems kept | 1,000 | 1,000 |
| Problems' own bytes | 104,000 | 104,000 |
| `System.String`, with failing rooms (bytes) | 11,559,978 | 11,556,140 |
| `System.String`, without (bytes) | 9,146,454 | 9,149,160 |
| Growth of `System.String` (bytes) | 2,413,524 | 2,406,980 |
| **The problems' bytes: their own and that growth** | **2,517,524** | **2,510,980** |
| The target | 8,000,000 | 8,000,000 |
| Upper bound the benchmark prints, not a measurement | 8,328,000 | 8,328,000 |
| Growth of the whole heap (bytes) | 2,666,504 | 10,841,895 |

- **Within the target, by 5.5 MB.** The problems of a silo whose rooms all fail took 2.52 MB (2.40 MiB) in both pairs,
  against 8 MB read as 8,000,000 bytes, the stricter of the two readings (8 MiB is 8,388,608). The strings' totals
  hardly vary between dumps of a kind: 11,553,532 to 11,566,858 bytes with failing rooms, 9,141,920 to 9,153,100
  without. Every dump, in the order run:

| Every dump, in the order run (bytes) | Nobody looking | `--look` | `--failing` | `--look --failing` |
|---|---|---|---|---|
| `System.String` | 9,141,920 · 9,150,286 · 9,146,454 | 9,145,474 · 9,153,100 · 9,149,160 | 11,559,978 · 11,564,014 · 11,558,658 | 11,566,858 · 11,553,532 · 11,556,140 |
| The whole heap | 98,098,072 · 98,982,259 · 96,449,214 | 96,211,992 · 98,363,651 · 101,440,001 | 96,219,700 · 100,764,576 · 109,742,897 | 109,205,546 · 107,655,329 · 110,557,645 |
| Problems kept | 0 · 0 · 0 | 0 · 0 · 0 | 1,000 · 1,000 · 1,000 | 1,000 · 1,000 · 1,000 |

- **Met for these failures, not for every failure.** The problems here held about 2,190 bytes of their own strings each:
  their stack traces are about 1,000 characters. A problem keeps at most 4,000 characters, and problems at that bound
  give the upper bound the benchmark prints, 8,328,000 bytes: above 8,000,000, though within 8 MiB (8,388,608) and
  consistent with the design's own description of the bound, "about 8 MB on a silo" (section 6.1 of the design, where it
  bounds a problem to 4,000 characters).
- **How the strings were counted, and a change from the rule.** The rule took each type's bytes from the lines of
  `dotnet-gcdump report`, as the benchmark then did (since #58 it reads the dumps themselves). That report prints one size per line of a type and the count, and
  for strings the size is far from their average: the report's `System.String` lines give 4,460,866 bytes for a dump
  whose strings take 11,559,978, and its lines add up to 84 to 122% of the heap's total. So the figures above are
  taken from the dumps themselves: each object's own size, summed by type. They were read by a small program written
  for this measurement and not kept in the repository, with the graph classes of dotnet-gcdump 10.0.750501, the
  version that took the dumps (`GCHeapDump` and its `MemoryGraph`). Its sums equal each dump's heap total exactly,
  and no dump was sampled. By the report's lines,
  as the rule said, the figure is 2,258,276 and 2,261,026 bytes, also within the target.
- **A check from the dumps' references.** The strings that only problems point to number 3,024 to 3,028 in each dump
  and take 2,191,828 to 2,192,184 bytes, about 2,190 bytes a problem: mostly its stack trace (about 1,000 characters
  here, through this checkout's source paths) and its message. With the problems' own bytes that is 2.30 MB. The
  growth of `System.String` is 0.22 MB more than that, so it counts some strings that are not the problems'.
- **What else grew** by more than 100,000 bytes between the pairs was `System.Byte[]` alone: 368,614 bytes in the
  first pair and 8,420,829 in the second, whose dumps hold from 21,932,184 to 33,535,495 bytes of byte arrays each.
  A problem holds no byte array (only strings, a time and a kind), so this is not counted as the problems'. It is
  most of the whole heap's growth in the second pair, where the byte arrays of the dumps do not overlap (21,932,184
  to 27,010,171 bytes without failing rooms, 30,837,803 to 33,535,495 with them). Why was not looked into.
- **The upper bound** the benchmark prints, 8,328,000 bytes, assumes every problem holds 4,000 characters and a
  string's header for each of its 8 string fields. These problems held about a quarter of that. A room whose
  exceptions carry longer messages and stack traces keeps more, up to that bound, which is above the target as read
  here.

## Measured (2026-12-18): room summaries and metrics, while nobody looks

[Metrics and the live view](specs/2026-12-16-metrics-and-live-view-design.md) report metrics, keep a summary of
what every active room is doing and a log of each silo's problems, and let a silo and a host answer questions about
them. This measures what that costs every room and every command while nobody reads any of it: no dashboard, no
question to an inspector and no metrics listener. **The p50 and p95 latencies, and the CPU time of the commands
and events, stayed within the older commit's spread against itself or below it. In the 30-second sets the big
room's "command to event" p99 did not: it was 0.4 to 1.1 ms higher in all three sets of the newer commit. In
longer runs of the big room, read by a rule fixed before the first of them, it is within the spread, and so is
every other latency and CPU figure the rule reads. An active room also holds about 460 bytes more in the silo.**
The design's target (section 9) is no difference in latency or CPU time beyond that spread, and it is met. The
30-second figures are kept below as they were measured; they mislead on that p99 because a 30-second run of the big
room sends only 121 to 132 commands, so its p99 rests on about one event's worth of deliveries
([the follow-up](#follow-up-the-big-room-in-longer-runs) rests it on about 12). In the 30-second sets the spread
is taken over three sets of the older commit. The method's own pair, old A and B, gives a narrower one, and by it
set A of the newer commit is above it on three figures: both of the big room's p99s, which the longer runs measured
again, and the silo's CPU time in the small rooms. Old C, run seventh, is the older commit's noisiest set and widens
its range.

- **Commits:** `a8dfc16`, `main` before the metrics, and `2a4b474` on the branch `feat/room-inspection`, which
  adds the metrics (#43), the summaries and the inspection. The baseline is `a8dfc16` because the only commit between
  it and the metrics, `9eab55d`, changes documents only. `bench/GrainWire.Bench` is the same on both sides
  (`git diff a8dfc16 2a4b474 -- bench` is empty), so each side was built from its own checkout.
- **Machine:** the one below, on Windows 11 10.0.26300 (ARM64), 10 logical cores, 31 GB RAM as the benchmark
  reports it, .NET 10.0.16, MqttWire 0.1.0-preview.6. It runs the silo, both gateways and the load generator.
- **Workload:** `run --runs 3`, which runs both workloads of this page, "many small rooms" and "one big room", each
  in fresh processes. Both were kept because the summaries cost something on every command and every join, and the
  two workloads stress commands and joins in different ways.
- **Runs:** eight sets of three runs on 18 December 2026, one at a time, from 02:56 to 03:41 local time: `a8dfc16` A
  and B and `2a4b474` A with the default collector, then one set of each commit with `DOTNET_GCDynamicAdaptationMode=0`
  in the environment of all four processes, then `2a4b474` B, `a8dfc16` C and `2a4b474` C with the default
  collector. The three default-collector sets of `a8dfc16` measure it against itself; a difference smaller than
  their spread is not a result. The method asks for two sets of the older commit and one of the newer; the other
  three were added before any run of the newer commit, so that each commit has three. Latency and CPU time come
  from the default-collector sets, bytes allocated only from the other two.
- **The two readings of the spread.** By the three older sets, as in the tables below, only the big room's "command
  to event" p99 is above the spread in all three newer sets. By the method's pair alone, old A and B, set A of the
  newer commit, the method's one set, is above it on three figures: the big room's "command to event" p99 (23.9 ms,
  against 22.9 to 22.9 ms), its "request to reply" p99 (20.7 ms, against 20.1 to 20.3 ms), and the silo's CPU time
  in the small rooms (7.0 s, against 6.5 to 6.7 s). Old C widens the older commit's range: its silo used 7.4 to
  7.9 s in the small rooms, and in single runs of the big room it gave the lowest "request to reply" p50 (6.7 ms,
  against 7.6 ms or more in every other run of either commit), the lowest "command to event" p50 (10.4 ms, against
  11.8 ms or more) and the lowest gateway CPU time for the events (5.5 s, against 6.2 s or more).
- **A quiet machine:** each set started only after two one-minute checks in a row in which no build, test or .NET
  process other than the benchmark used 1 s of CPU time. The same check ran once a minute from 02:53 to 03:42, during
  the sets and between them, 50 checks in all, the last one after the last set had ended. In none of them did such a
  process use 1 s or start. Everything else on the machine (mostly an open Task Manager) used 8.3 to 12.3 s of CPU
  time a minute, 1.4 to 2.1% of the ten cores. No set was discarded.

| Median of three runs | `a8dfc16` A | `a8dfc16` B | `a8dfc16` C | `a8dfc16`, spread | `2a4b474` A | `2a4b474` B | `2a4b474` C |
|---|---:|---:|---:|---:|---:|---:|---:|
| Many small rooms: request to reply, p50 (ms) | 5.3 | 5.0 | 5.2 | 5.0 to 5.3 | 5.2 | 4.9 | 4.9 |
| Many small rooms: request to reply, p95 (ms) | 12.8 | 13.7 | 13.7 | 12.8 to 13.7 | 12.6 | 12.0 | 12.9 |
| Many small rooms: request to reply, p99 (ms) | 23.5 | 22.4 | 23.4 | 22.4 to 23.5 | 21.7 | **24.9** | 19.5 |
| Many small rooms: command to event, p50 (ms) | 5.6 | 5.2 | 5.5 | 5.2 to 5.6 | 5.5 | 5.2 | 5.3 |
| Many small rooms: command to event, p95 (ms) | 13.3 | 14.0 | 13.9 | 13.3 to 14.0 | 13.5 | 12.4 | 13.5 |
| Many small rooms: command to event, p99 (ms) | 24.0 | 21.9 | 23.3 | 21.9 to 24.0 | 20.8 | **24.6** | 19.4 |
| Many small rooms: gateways, CPU time (s) | 11.4 | 11.6 | 11.5 | 11.4 to 11.6 | 11.0 | 10.8 | 11.5 |
| Many small rooms: silo, CPU time (s) | 6.7 | 6.5 | 7.5 | 6.5 to 7.5 | 7.0 | 6.3 | 6.7 |
| Big room: request to reply, p50 (ms) | 8.9 | 9.1 | 8.5 | 8.5 to 9.1 | 8.0 | 8.0 | 7.9 |
| Big room: request to reply, p95 (ms) | 14.7 | 16.0 | 14.6 | 14.6 to 16.0 | 14.9 | 15.3 | 14.6 |
| Big room: request to reply, p99 (ms) | 20.3 | 20.1 | 21.6 | 20.1 to 21.6 | 20.7 | 18.1 | **21.8** |
| Big room: command to event, p50 (ms) | 13.2 | 13.0 | 12.9 | 12.9 to 13.2 | 12.1 | 12.1 | 12.3 |
| Big room: command to event, p95 (ms) | 18.5 | 18.2 | 17.2 | 17.2 to 18.5 | 17.6 | 17.7 | 17.8 |
| Big room: command to event, p99 (ms) | 22.9 | 22.9 | 23.5 | 22.9 to 23.5 | **23.9** | **23.9** | **24.6** |
| Big room, joining: gateways, CPU time (s) | 6.0 | 6.0 | 5.6 | 5.6 to 6.0 | 5.9 | **6.2** | 6.0 |
| Big room, joining: silo, CPU time (s) | 2.5 | 2.6 | 2.5 | 2.5 to 2.6 | 2.4 | 2.5 | 2.3 |
| Big room, events: gateways, CPU time (s) | 6.7 | 7.2 | 6.4 | 6.4 to 7.2 | 6.8 | 6.9 | 7.1 |
| Big room, events: silo, CPU time (s) | 3.3 | 3.1 | 3.2 | 3.1 to 3.3 | 2.4 | 2.8 | 3.3 |

A figure in bold is above the older commit's spread. In all 24 runs, the eight sets with both collector settings, no
command failed, no delivery or presence message was missing or duplicated, no connection ended, and after a gateway
was killed all 500 of its members came back. Every run:

| Every run, in the order run | `a8dfc16` A | `a8dfc16` B | `a8dfc16` C | `2a4b474` A | `2a4b474` B | `2a4b474` C |
|---|---|---|---|---|---|---|
| Many small rooms: request to reply, p50 (ms) | 5.4 · 3.8 · 5.3 | 5.0 · 4.6 · 5.1 | 5.2 · 5.0 · 5.2 | 5.2 · 4.5 · 5.2 | 5.1 · 4.9 · 4.8 | 4.8 · 5.1 · 4.9 |
| Many small rooms: request to reply, p95 (ms) | 13.5 · 12.8 · 12.4 | 13.7 · 13.6 · 15.1 | 12.4 · 13.7 · 14.0 | 13.1 · 11.8 · 12.6 | 12.0 · 13.6 · 11.9 | 12.7 · 12.9 · 12.9 |
| Many small rooms: request to reply, p99 (ms) | 27.6 · 23.5 · 17.5 | 28.8 · 19.8 · 22.4 | 21.9 · 23.5 · 23.4 | 21.7 · 22.2 · 16.6 | 29.8 · 19.0 · 24.9 | 15.8 · 19.5 · 19.5 |
| Many small rooms: command to event, p50 (ms) | 5.6 · 4.0 · 5.6 | 5.2 · 4.9 · 5.5 | 5.5 · 5.3 · 5.5 | 5.5 · 4.8 · 5.5 | 5.4 · 5.2 · 5.1 | 5.1 · 5.3 · 5.3 |
| Many small rooms: command to event, p95 (ms) | 13.7 · 13.3 · 13.1 | 14.0 · 13.6 · 15.1 | 12.5 · 14.0 · 13.9 | 13.5 · 12.3 · 13.6 | 12.4 · 14.0 · 12.4 | 12.9 · 13.5 · 13.5 |
| Many small rooms: command to event, p99 (ms) | 27.8 · 24.0 · 18.4 | 28.0 · 20.0 · 21.9 | 28.4 · 23.3 · 22.1 | 20.8 · 25.3 · 17.8 | 29.8 · 19.5 · 24.6 | 15.9 · 20.4 · 19.4 |
| Many small rooms: gateways, CPU time (s) | 11.6 · 9.0 · 11.4 | 12.3 · 11.6 · 10.0 | 11.1 · 12.5 · 11.5 | 11.3 · 11.0 · 10.9 | 10.8 · 11.9 · 10.7 | 11.5 · 10.4 · 12.1 |
| Many small rooms: silo, CPU time (s) | 8.4 · 6.2 · 6.7 | 6.4 · 6.5 · 6.6 | 7.4 · 7.5 · 7.9 | 7.2 · 6.3 · 7.0 | 6.3 · 6.3 · 5.9 | 6.4 · 6.8 · 6.7 |
| Many small rooms: commands completed | 29,771 · 29,864 · 29,654 | 29,573 · 29,545 · 29,654 | 29,801 · 29,728 · 29,712 | 29,644 · 29,807 · 29,868 | 29,567 · 29,769 · 29,543 | 29,828 · 29,751 · 29,743 |
| Big room: request to reply, p50 (ms) | 8.7 · 8.9 · 9.4 | 9.1 · 8.6 · 9.4 | 6.7 · 9.0 · 8.5 | 8.2 · 8.0 · 7.6 | 7.8 · 9.4 · 8.0 | 7.9 · 7.9 · 8.6 |
| Big room: request to reply, p95 (ms) | 14.7 · 14.7 · 14.6 | 16.0 · 16.5 · 15.6 | 13.7 · 16.4 · 14.6 | 16.3 · 14.9 · 14.1 | 15.3 · 14.1 · 15.6 | 14.8 · 13.8 · 14.6 |
| Big room: request to reply, p99 (ms) | 18.2 · 20.4 · 20.3 | 22.2 · 20.1 · 18.9 | 21.6 · 27.8 · 17.2 | 22.5 · 17.7 · 20.7 | 17.7 · 18.1 · 31.7 | 21.8 · 17.9 · 29.5 |
| Big room: command to event, p50 (ms) | 13.2 · 13.2 · 13.2 | 13.0 · 12.3 · 13.8 | 10.4 · 12.9 · 13.1 | 12.9 · 12.1 · 11.8 | 12.1 · 13.2 · 12.0 | 12.2 · 12.3 · 13.1 |
| Big room: command to event, p95 (ms) | 18.5 · 18.5 · 17.8 | 18.2 · 18.0 · 19.2 | 16.7 · 19.8 · 17.2 | 18.3 · 17.6 · 17.1 | 17.7 · 17.4 · 18.0 | 17.8 · 16.7 · 17.9 |
| Big room: command to event, p99 (ms) | 21.2 · 25.0 · 22.9 | 24.6 · 22.5 · 22.9 | 23.5 · 32.4 · 22.9 | 24.0 · 22.0 · 23.9 | 21.8 · 23.9 · 34.7 | 23.9 · 24.6 · 33.7 |
| Big room, joining: gateways, CPU time (s) | 6.0 · 5.8 · 6.2 | 6.2 · 5.9 · 6.0 | 5.6 · 5.2 · 5.7 | 5.9 · 5.9 · 5.1 | 6.1 · 6.2 · 6.2 | 6.0 · 6.4 · 5.6 |
| Big room, joining: silo, CPU time (s) | 2.3 · 2.5 · 2.7 | 2.6 · 2.5 · 2.6 | 2.2 · 2.5 · 2.7 | 2.4 · 2.4 · 2.8 | 2.9 · 2.0 · 2.5 | 2.7 · 2.3 · 2.2 |
| Big room, events: gateways, CPU time (s) | 6.7 · 6.9 · 6.6 | 6.7 · 7.2 · 7.5 | 5.5 · 6.4 · 6.8 | 8.1 · 6.8 · 6.4 | 6.9 · 7.7 · 6.2 | 7.2 · 7.1 · 6.8 |
| Big room, events: silo, CPU time (s) | 3.3 · 3.5 · 2.8 | 3.1 · 3.3 · 2.3 | 3.2 · 2.6 · 3.4 | 2.4 · 2.8 · 2.0 | 2.5 · 2.8 · 3.0 | 3.3 · 2.6 · 3.4 |
| Big room: commands sent | 121 · 124 · 125 | 124 · 132 · 125 | 130 · 122 · 121 | 126 · 127 · 129 | 127 · 124 · 124 | 125 · 125 · 125 |

- **The big room's "command to event" p99: higher in these sets, within the spread in longer runs.** Its medians
  were 23.9, 23.9 and 24.6 ms, against 22.9 to 23.5 ms for the older commit: 0.4, 0.4 and 1.1 ms above its spread
  (1.7 to 4.7%). The runs themselves vary more than that, from 21.2 to 32.4 ms on the older commit and from 21.8 to
  34.7 ms on the newer. Why it was higher in these sets was not looked into. In runs ten times as long, below, both
  newer sets are within the older commit's spread.
- **What the big room's p99s rest on.** The benchmark sorts every sample of a run and takes the one at the
  percentile's rank. A big-room run sent 121 to 132 commands, each delivered to 1,000 members. Its "command to
  event" p99 is therefore about the 1,210th to 1,320th slowest of 121,000 to 132,000 deliveries, about one to one and
  a half events' worth. Its "request to reply" p99 is the second-slowest of the 121 to 132 replies, a single sample.
- **Four figures were above the spread in one set of three**, with the other two sets within or below it: the small
  rooms' "request to reply" p99 (24.9 ms in set B, against 22.4 to 23.5 ms; 21.7 and 19.5 ms in A and C), their
  "command to event" p99 (24.6 ms, against 21.9 to 24.0 ms; 20.8 and 19.4 ms), the big room's "request to reply"
  p99 (21.8 ms in set C, against 20.1 to 21.6 ms; 20.7 and 18.1 ms), and the gateways' CPU time while the big room
  fills (6.2 s in set B, against 5.6 to 6.0 s; 5.9 and 6.0 s).
- **Every p50 and p95, and the CPU time of the commands and events, were within the three-set spread or below it**, in
  all three sets. By the method's pair alone, the silo's CPU time in the small rooms is above it in set A. In the big
  room the p50s were lower in all three: 7.9 to 8.0 ms "request to reply" against 8.5 to 9.1 ms, and 12.1 to 12.3 ms
  "command to event" against 12.9 to 13.2 ms. Why was not looked into.

Bytes allocated, from the two sets run with the collector's dynamic adaptation off:

| Three runs → median | `a8dfc16` | `2a4b474` |
|---|---|---|
| Many small rooms: commands completed | 29,580 · 29,641 · 29,657 → **29,641** | 29,760 · 29,623 · 29,756 → **29,756** |
| Many small rooms: silo, allocated (MB) | 1,330.8 · 1,333.8 · 1,334.0 → **1,333.8** | 1,339.6 · 1,333.3 · 1,338.8 → **1,338.8** |
| Many small rooms: silo, allocated per command (bytes) | 47,175 · 47,184 · 47,166 → **47,175** | 47,200 · 47,195 · 47,178 → **47,195** |
| Many small rooms: gateways, allocated (MB) | 416.0 · 418.0 · 417.9 → **417.9** | 418.8 · 417.4 · 418.9 → **418.8** |
| Big room, joining: silo, allocated (MB) | 1,667.0 · 1,667.7 · 1,667.1 → **1,667.1** | 1,667.1 · 1,668.1 · 1,669.1 → **1,668.1** |
| Big room, joining: gateways, allocated (MB) | 596.7 · 596.2 · 594.7 → **596.2** | 595.9 · 594.8 · 595.0 → **595.0** |
| Big room, events: silo, allocated (MB) | 652.0 · 652.2 · 649.9 → **652.0** | 652.5 · 649.8 · 652.1 → **652.1** |
| Big room, events: gateways, allocated (MB) | 100.1 · 100.2 · 99.3 → **100.1** | 100.1 · 99.3 · 100.0 → **100.0** |

- **Bytes allocated: about the same.** In the small rooms the silo allocated 47,195 bytes a command against 47,175, 20
  bytes or 0.04% more, and the runs of the two commits overlap (47,166 to 47,184 and 47,178 to 47,200). Its total is
  5.0 MB (0.37%) more, with 115 more commands completed (29,756 against 29,641). Every other figure differs by 1.2 MB
  or less, 0.22% or less, also with overlapping runs. Each commit has one set of these runs, so there is no spread of
  the older commit against itself for bytes.

The silo's memory per room is measured once a run, after the 5,000 small rooms are created and joined, as the
growth of the managed heap after a full collection (1 KB = 1,024 bytes):

| Silo memory per room, many small rooms (KB) | `a8dfc16` | `2a4b474` |
|---|---|---|
| Set A | 10.2 · 10.2 · 10.2 | 10.7 · 10.6 · 10.7 |
| Set B | 10.2 · 10.2 · 10.2 | 10.6 · 10.6 · 10.6 |
| Set C | 10.2 · 10.2 · 10.2 | 10.6 · 10.6 · 10.8 |
| Adaptation off | 10.3 · 10.2 · 10.2 | 10.7 · 10.7 · 10.7 |

- **An active room holds about 460 bytes more in the silo.** The newer commit's 12 runs give 10.6 to 10.8 KB, the
  older commit's 10.2 to 10.3 KB, with no overlap. The means differ by 0.45 KB, 461 bytes. The benchmark rounds each
  run to 0.1 KB, about 100 bytes.
- **The summary itself is 237.0 bytes, measured at 100,000 rooms.** A test (`MetricsAllocationTests`) creates
  100,000 summaries in the silo's table and divides the growth of the heap by their number. It measures the summary
  and its entry in the table, against the design's bound of 256 bytes a room. The benchmark sees 224 bytes a room
  more than that.
- **Where the rest goes: an estimate from reading the code, not measured.** The room's grain has seven new fields
  (four references, two longs and an int, about 56 bytes), and each room now also subscribes a callback for its
  stop to the grain's lifecycle (one more delegate, about 64 bytes). With the summary that is about 357 bytes, which
  leaves about 104 bytes a room unexplained. The benchmark counts only what is still held after forced collections,
  once the rooms are joined and before any command. A heap dump of both commits at the same number of rooms, or
  runs at two numbers of rooms, would settle it.

### Follow-up: the big room in longer runs

The 30-second sets put the big room's "command to event" p99 above the older commit's spread, but each of those
p99s rests on about one event's worth of deliveries. So the big room alone was run again, ten times as long, later
the same day.

- **Commits:** `a8dfc16`, as above, and `3389d6e`, the head of `feat/room-inspection`. It differs from `2a4b474` in
  documents, tests and comments, and in the code that merges the answers of several silos to an inspector, which
  nobody asked in these runs. `git diff a8dfc16 3389d6e -- bench/` is empty.
- **Machine:** the same as above.
- **Workload:** `run --only big --seconds 300 --runs 3` with the default collector: the big room only, 300 s of events
  a run instead of 30, three runs a set in fresh processes.
- **Runs:** four sets on 18 December 2026, one at a time, in this order: `a8dfc16` A (07:17 to 07:33 local time),
  `3389d6e` A (07:49 to 08:04), `a8dfc16` B (08:06 to 08:21) and `3389d6e` B (08:23 to 08:38). The two older sets
  are its spread against itself, as the method asks.
- **A quiet machine:** each set started only after two one-minute checks in a row in which no build, test or .NET
  process other than the benchmark used 1 s of CPU time. The check ran once a minute from 07:12 to 08:38, 86 checks,
  60 of them during the sets. In none of those 60 did such a process use 1 s or start; only browser processes
  started, each using less than 1 s a minute. Everything else on the machine used 8.7 to 15.2 s of CPU time a minute
  during the sets, 1.5 to 2.5% of the ten cores. No set was discarded.
- **The rule, fixed before the first run.** The figure of record is the big room's "command to event" p99, the
  median of a set's three runs. It is higher, and the target missed, only if both newer medians are above both
  older ones and the gap from the higher older median to the lower newer one is larger than the gap between the two
  older medians. Otherwise it is within the older commit's spread, and the earlier result is not confirmed. The same
  reading is applied to the "command to event" p50 and p95, the "request to reply" p50, p95 and p99, and the CPU
  time of the silo and the gateways while the events ran, and every figure is reported, whatever it shows. A run
  would have been discarded only if the check had shown another process's build or test during it.
- **What the p99s rest on now.** A run sent 1,229 to 1,239 commands (old A: 1,367 to 1,438), each delivered to
  1,000 members. The benchmark takes the sample at 0.99 × n, rounded down, of the n sorted samples, so a "command to
  event" p99 is the 12,290th to 12,390th slowest of 1,229,000 to 1,239,000 deliveries, about 12 events' worth (old A:
  the 13,670th to 14,380th, about 14). A "request to reply" p99 is the 13th slowest of a run's replies (old A: the
  14th or 15th), instead of the second slowest.

| Median of three runs | `a8dfc16` A | `a8dfc16` B | `a8dfc16`, spread | `3389d6e` A | `3389d6e` B | By the rule |
|---|---:|---:|---:|---:|---:|---|
| Big room: commands sent | 1,436 | 1,230 | 1,230 to 1,436 | 1,238 | 1,230 | |
| Big room: request to reply, p50 (ms) | 6.8 | 8.5 | 6.8 to 8.5 | 8.2 | 8.2 | within |
| Big room: request to reply, p95 (ms) | 11.9 | 12.6 | 11.9 to 12.6 | 12.0 | **12.7** | within |
| Big room: request to reply, p99 (ms) | 14.3 | 16.4 | 14.3 to 16.4 | 14.8 | 15.1 | within |
| Big room: command to event, p50 (ms) | 10.5 | 13.0 | 10.5 to 13.0 | 12.6 | 12.9 | within |
| Big room: command to event, p95 (ms) | 16.8 | 17.4 | 16.8 to 17.4 | 17.1 | 17.2 | within |
| Big room: command to event, p99 (ms) | 19.2 | 20.5 | 19.2 to 20.5 | 19.7 | 20.4 | within (the figure of record) |
| Big room, events: gateways, CPU time (s) | 78.1 | 75.5 | 75.5 to 78.1 | 74.3 | 71.9 | within |
| Big room, events: silo, CPU time (s) | 17.2 | 16.6 | 16.6 to 17.2 | 16.7 | 15.3 | within |

| Every run, in the order run | `a8dfc16` A | `3389d6e` A | `a8dfc16` B | `3389d6e` B |
|---|---|---|---|---|
| Big room: commands sent | 1,436 · 1,438 · 1,367 | 1,239 · 1,238 · 1,236 | 1,238 · 1,230 · 1,229 | 1,230 · 1,232 · 1,229 |
| Big room: request to reply, p50 (ms) | 6.2 · 6.8 · 7.5 | 8.2 · 8.2 · 8.3 | 8.3 · 8.5 · 8.6 | 8.5 · 7.8 · 8.2 |
| Big room: request to reply, p95 (ms) | 11.5 · 11.9 · 12.0 | 11.8 · 12.0 · 12.5 | 12.1 · 13.0 · 12.6 | 13.1 · 12.7 · 12.4 |
| Big room: request to reply, p99 (ms) | 14.5 · 14.3 · 14.1 | 15.2 · 14.7 · 14.8 | 14.9 · 16.6 · 16.4 | 16.5 · 15.1 · 14.4 |
| Big room: command to event, p50 (ms) | 9.8 · 10.5 · 11.3 | 12.5 · 12.6 · 12.8 | 13.0 · 13.0 · 13.2 | 13.0 · 12.5 · 12.9 |
| Big room: command to event, p95 (ms) | 16.4 · 16.8 · 16.8 | 17.1 · 17.0 · 17.2 | 17.2 · 17.4 · 17.5 | 17.4 · 16.9 · 17.2 |
| Big room: command to event, p99 (ms) | 18.9 · 19.8 · 19.2 | 19.6 · 19.7 · 19.9 | 20.5 · 20.0 · 22.2 | 20.4 · 19.9 · 20.5 |
| Big room, events: gateways, CPU time (s) | 78.1 · 77.9 · 79.0 | 75.3 · 74.3 · 72.8 | 75.5 · 79.1 · 73.4 | 68.7 · 72.1 · 71.9 |
| Big room, events: silo, CPU time (s) | 18.2 · 17.0 · 17.2 | 16.7 · 16.5 · 17.5 | 16.4 · 16.6 · 17.9 | 14.5 · 15.3 · 15.7 |

A figure in bold is above the older commit's spread. In all 12 runs no command failed, every delivery arrived once
(none missing, duplicated or not expected), no presence message was missing, no connection ended, and after a
gateway was killed all 500 of its members came back.

- **The big room's "command to event" p99: within the spread.** The newer medians, 19.7 and 20.4 ms, both lie
  between the older ones, 19.2 and 20.5 ms. The earlier result, 0.4 to 1.1 ms above the spread in the 30-second
  sets, is not confirmed.
- **Every other figure the rule reads is within the spread too.** The newer sets' "request to reply" p95 is 12.0 and
  12.7 ms against 11.9 and 12.6 ms: set B is above both older sets, set A is not. Both newer sets used less gateway
  CPU time than both older ones (74.3 and 71.9 s against 78.1 and 75.5 s), but by 1.2 s at the closest, less than
  the 2.6 s between the two older sets, so read the other way the rule does not call it lower either. The silo's
  CPU time, 16.7 and 15.3 s, overlaps the older 16.6 and 17.2 s.
- **Old A is the odd set.** It sent 1,436 commands (median) against 1,230 to 1,238 in the other three sets, 16 to
  17% more, and had the lowest p50s: 6.8 ms "request to reply" against 8.2 to 8.5 ms, and 10.5 ms "command to event"
  against 12.6 to 13.0 ms. So the older commit's two sets differ more from each other than from the newer ones, and
  its spread is wide on the p50s. Read against old B alone, the "command to event" p99 is still within: 19.7 and
  20.4 ms against 20.5 ms. Why old A differs was not looked into.
- **These runs are compared only with each other.** Both commits' figures are lower here than in the 30-second sets
  (the "command to event" p99 is 19.2 to 20.5 ms here, 22.9 to 24.6 ms there).

## Measured (2026-12-17): busy kept rooms before and after bounded de-duplication

[Bounded de-duplication](specs/2026-12-16-bounded-command-dedup-amendment-design.md) (issue #36, pull request
#37) stopped writing a room's whole log of command ids on every commit. This measures what that changed for a busy
room that keeps its events. **The silo allocates 83% less and uses about a sixth of the CPU time per command.**
The gateways used more CPU time after the change, and latency was higher. The machine was busy with other work
during those runs, so this report does not count either as a result. The old commit stopped with a timeout in 3
of its 12 runs at this setting.

- **Commits:** `main` at `aab229c`, before the change, and `main` at `140427b`, the squash commit of #37, whose
  tree is the same as `4152dfe` on its branch. `140427b` is `aab229c`'s child, and `bench/GrainWire.Bench` is the
  same on both sides (`git diff aab229c 140427b -- bench` is empty).
- **Machine:** the one below, on Windows 11 10.0.26300 (ARM64), 10 logical cores, 31 GB RAM as the benchmark
  reports it, .NET 10.0.16, MqttWire 0.1.0-preview.6. It runs the silo, both gateways and the load generator.
- **Workload:** `drops --members 50 --rooms-per-player 1 --period-ms 40 --drop-fraction 0 --seconds 600 --runs 3`.
  This is 2,000 players in 40 rooms of 50 (room type `bench-kept`), and each room gets a command every 40 ms:
  1,000 commands a second, 15,000 per room, 600,000 in a run. Every event is kept (`keep: true`). The storage is
  Orleans' in-memory provider. The handler returns no result, so only the ids side of the log is exercised, not
  the results. At 25 commands a second a room reaches about 15,000 ids by the end of a run, close to the default
  `DedupCapacity` of 16,384. With no drops, the "with drops" run and the "control" run of each pair are the same
  workload, so the spread across a commit's runs is that commit measured against itself.
- **Runs:** each commit ran three pairs, every run in fresh processes. Bytes allocated come from runs with
  `--gc-adaptation-off` (`DOTNET_GCDynamicAdaptationMode=0`). CPU time and latency come from runs with the default
  collector. Before each set started, a script waited until no other build or test had run on the machine for two
  one-minute checks. During a set, the same script recorded once a minute any other build or test it found running.

| Per run of 600,000 commands, control runs (medians of 3) | `aab229c` | `140427b` |
|---|---:|---:|
| Silo, bytes allocated (`--gc-adaptation-off`) | 1,325,372.7 MB | 223,965.1 MB |
| Silo, bytes allocated per command | 2.21 MB | 0.37 MB |
| Silo, CPU time (`--gc-adaptation-off` runs) | 1,659.25 s | 296.00 s |
| Silo, CPU time (default collector) | 1,744.81 s (one run) | 311.31 s |
| Gateways, bytes allocated (`--gc-adaptation-off`) | 17,208.3 MB | 17,222.1 MB |
| Gateways, CPU time (`--gc-adaptation-off` runs) | 856.95 s | 1,460.03 s |
| Gateways, CPU time (default collector) | 795.31 s (one run) | 1,819.38 s |
| Request to reply, p50 / p95 / p99 (`--gc-adaptation-off` runs) | 8.0 / 46.6 / 88.0 ms | 8.3 / 100.3 / 152.4 ms |
| Request to reply, p50 / p95 / p99 (default collector) | 9.5 / 46.8 / 77.9 ms (one run) | 18.4 / 126.9 / 171.8 ms |

Every run that finished accepted 1,000 commands a second, failed none and lost no kept event. Every run of each
commit:

| Run (with drops, control) | Silo allocated | Silo CPU | Gateways CPU | Commands in the window |
|---|---|---|---|---|
| `aab229c`, adaptation off, pair 1 | 1,314,240.6 / 1,325,372.7 MB | 1,669.47 / 1,657.16 s | 866.67 / 850.19 s | 596,925 / 600,000 |
| `aab229c`, adaptation off, pair 2 | 1,037,982.3 / 1,325,237.5 MB | 1,723.78 / 1,659.25 s | 1,968.84 / 926.77 s | 520,883 / 600,000 |
| `aab229c`, adaptation off, pair 3 | 1,314,471.4 / 1,325,863.7 MB | 1,732.52 / 1,691.48 s | 878.59 / 856.95 s | 597,086 / 600,000 |
| `aab229c`, default, pair 1 | 1,002,818.7 / 1,325,586.2 MB | 1,509.98 / 1,744.81 s | 847.36 / 795.31 s | 510,222 / 600,000 |
| `140427b`, adaptation off, pair 1 | 223,788.5 / 223,970.4 MB | 293.22 / 312.34 s | 1,389.09 / 1,599.53 s | 599,576 / 600,000 |
| `140427b`, adaptation off, pair 2 | 223,848.4 / 223,961.4 MB | 284.84 / 279.19 s | 1,389.69 / 1,367.72 s | 599,923 / 600,000 |
| `140427b`, adaptation off, pair 3 | 223,962.1 / 223,965.1 MB | 338.67 / 296.00 s | 1,688.09 / 1,460.03 s | 600,000 / 600,000 |
| `140427b`, default, pair 1 | 209,237.1 / 215,128.6 MB | 281.53 / 311.31 s | 1,514.95 / 1,819.38 s | 600,000 / 596,153 |
| `140427b`, default, pair 2 | 201,690.3 / 178,293.3 MB | 322.81 / 315.36 s | 1,902.06 / 1,824.30 s | 595,863 / 596,473 |
| `140427b`, default, pair 3 | 220,856.0 / 183,327.8 MB | 295.14 / 284.42 s | 1,647.00 / 1,578.95 s | 595,016 / 591,246 |

"Commands in the window" counts the commands the silo handled in the measured window, out of the 600,000 sent.

- **Bytes allocated: a result.** The old commit's three control runs agree to within 0.05%, and the new
  commit's to within 0.01%. The new commit's silo allocates 1.84 MB less per command, 83% less. The gateways allocate the
  same, as they should: the change is inside the room. On the new commit the silo still allocates 373 KB per
  command. This includes the rest of the record, the kept history, the events and Orleans' messaging, so it
  bounds the de-duplication's part from above.
- **The silo's CPU time: about a sixth.** It is 1,510 to 1,745 s per run before and 279 to 339 s after: 2.8 ms
  per command before, 0.5 ms after. The two ranges do not overlap. Before, the silo used about three of the ten
  cores. In two of the old commit's runs it handled only 510,222 and 520,883 commands in the window, against
  591,246 to 600,000 in every other run of either commit. After, it uses about half a core.
- **The gateways' CPU time and latency: not a result.** On the new commit the gateways used 1,368 to 1,902 s
  per run, against 795 to 927 s before (leaving out the disturbed run below). The medians of the request to
  reply p95 were 80 to 128 ms, against 47 to 89 ms before. The gateways allocated the same
  bytes and delivered the same messages, so the extra time is not more work they were given. Other sessions' builds
  and tests ran on the machine during most of the new commit's runs: in 33 of about 60 one-minute checks of the
  bytes runs, and in 55 of about 62 of the default-collector runs. The old commit has only one default-collector
  pair, which also overlapped other builds and tests (21 of about 35 checks). Its bytes runs were made before the
  checks were recorded. Whether the old commit's overloaded silo delivered events in larger batches, which costs the
  gateways less per message, was not looked into. This needs both commits measured again on a quiet machine.
- **The old commit times out at this setting.** 3 of the 12 runs it started stopped with "The operation has timed out." before
  printing any figures: the second run of its first bytes set, the first run of its first default-collector set,
  and the third run of the default-collector set above. The new commit finished all 12 of its runs. This was
  recorded and not worked around. On the old commit the default-collector figures above have one pair, not three.
  A fourth set, which was stopped by hand when other builds started on the machine, is not counted.
- **Pair 2 of the old commit's bytes set was disturbed.** Its "with drops" run handled 520,883 commands in the
  window and its gateways used 1,968.84 s, against 597,000 and about 870 s in the other two pairs. The median is
  not affected, since the other two runs agree with each other.

Against [the design's estimates](specs/2026-12-16-bounded-command-dedup-amendment-design.md) (section 7.1):

- **"About 13 to 14 KB written per save": not measured.** In-memory storage writes nothing, and the benchmark
  does not count the bytes of a record.
- **"About 40 KB allocated per save": not contradicted, and not confirmed.** The benchmark sees the whole silo:
  373 KB a command on the new commit, which bounds the de-duplication's part from above. Checking the 40 KB needs
  the record's own serialization measured, which this benchmark does not do.
- **The old log's cost: not comparable.** The design's "side by side" table gives the old log, kept as it was
  (option 3), for a busy room at a full 10 minutes: 1.6 MB written and 8.7 MB allocated per save. This run fills the log from empty over 600 s, so it averages
  across the log's growth: 1.84 MB less a command.

Not measured:

- **The first command after a reactivation.** It reads up to 128 sealed blocks of ids before it runs. The
  benchmark never deactivates a room, so it never pays this cost. No benchmark code was written for it.
- Bytes written per save, a durable storage provider, and handlers that return results.
- Rooms past 10 minutes or past the 16,384 ids of `DedupCapacity`, where sealed blocks begin to be deleted.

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
- What metrics and the live view cost while someone looks: the dashboard, questions to the inspectors, a metrics
  listener, and rooms that fail. The design (section 9) asks for these states too; the 2026-12-18 runs measured
  only the state where nobody looks.
- Where about 104 of the 461 bytes a room more that the silo held on 2026-12-18 are held. No heap dump of the
  silo was taken.
