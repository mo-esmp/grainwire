# Step 7: GrainWire on MqttWire, measured against GrainWire on MQTTnet

Measured on 29 November 2026, as section 6 ("At the end") of [the GrainWire-on-MqttWire
design](specs/2026-11-19-grainwire-on-mqttwire-design.md) asks, and written up as its 5.11 asks. The plan was
[docs/plans/2026-11-29-step-7-measure-again-plan.md](plans/2026-11-29-step-7-measure-again-plan.md); the issue is
[#10](https://github.com/mo-esmp/grainwire/issues/10).

- **New** is the gateway on `MqttWire.Server 0.1.0-preview.3`: `main` at `962ae71`.
- **Old** is `5fb44b0`, the last commit whose gateway is on MQTTnet 5.2.0.1603 (tag `last-mqttnet-gateway`).

Both were measured on the same machine on the same day, with the same benchmark source (section 10). The load runs in
this report are a second set, made after the review of this change corrected how the benchmark counts (section 10);
the first set is not used.

## 1. The result

- **Memory of an idle connection: the target is met.** A connection that has joined one room of two costs the gateways
  **14,053 bytes** of live managed memory, and **14,312 bytes** after it has been active. The floor is 11,921 bytes
  and the target, floor + 3 KB, is 14,993. The old code costs 34,101 and 35,671 bytes. What a joined connection costs
  above the floor went from about 22,200 bytes to about 2,100.
- **Latency: not worse.** Many small rooms: the median "request to reply" is **1.3 ms** against 4.3 ms (4.8 ms in the
  old code's second set), and its p95 **5.0 ms** against 10.4 ms (9.8). Big room: "command to event" at every member
  is p50 **9.1 ms** against 16.8 ms (19.3), and p95 **17.5 ms** against 29.9 ms (31.4).
- **Commands and deliveries.** At the ordinary rate and at 2 times it, no command failed, no delivery was missing or
  duplicated at any recipient, and no connection ended, on either side. At 4 times the rate the old code lost
  deliveries in two of three runs (30 and 593) and the new code lost none.
- **The gateways do the same work with far less.** Many small rooms, for 30 s of commands: 71.8 s of CPU time to
  **13.0 s**; 1,030 collections to **2**; 17,811 MB allocated to **413 MB** (section 5).
- **To read with care, and for the owner (section 9):** while a big room fills, the new gateways miss more of the
  presence messages than the old ones did (about 300 of 499,500, against 1 to 16), which a client repairs with a sync;
  25 s after every connection has gone the gateways still hold 16 to 20 MB at 12,000 connections, about what the old
  code held, and twelve minutes later 3.7 MB; the buffer pools are 32 to 60 bytes per connection larger with more
  connections; the silo, whose code did not change, uses about a quarter more CPU time in the small rooms.

## 2. Section 8 of the design, point by point

| Section 8 says | Measured | |
|---|---|---|
| Goals 1, 2 and 5 hold: no MQTTnet in the two packages; the existing tests pass. | Not a measurement; they were the gateway step's ([ADR 0003](adr/0003-mqttwire.md)). The build and all tests pass on this branch. | holds |
| The idle workload shows the target met in state 2, as the slope of live managed bytes. | 14,053 bytes (14,112, 14,035, 14,053), against 14,993. | **met** |
| The same in state 3. | 14,312 bytes (14,444, 14,310, 14,312), against 14,993. | **met** |
| State 4 shows the live managed bytes coming back. | 25 s after everyone has gone the gateways hold 3.3 to 4.0 MB more than before anyone came at 3,000 connections, and 16.1 to 19.7 MB at 12,000 (the old code: 3.9 to 4.1 MB and 12.7 to 15.3 MB). Twelve minutes after: 2.0 MB and 3.7 MB. Section 3.3 says what holds it meanwhile. | **met** at 12 minutes; not at 25 s, by either gateway |
| What the buffer pool keeps does not grow with the number of connections. | By the bytes of the pooled arrays in heap dumps (3.2): activity adds 0.21 MB to the pools of a gateway with 1,500 connections and 0.08 MB with 6,000, so what activity leaves does not grow. The pools as a whole are 0.14 to 0.27 MB larger at 6,000 connections than at 1,500: 32 to 60 bytes per connection. One dump of each. | **what activity leaves does not grow**; the pools themselves grow by 32 to 60 bytes per connection |
| Both workloads: no failed commands, all deliveries made. | 0 failed commands, with every reply waited for; 0 deliveries missing, 0 duplicated and 0 not expected, each recipient compared with what it should have had; 0 connections ended; in every run of both sides. The presence messages of a filling room are not the deliveries of a command; some of them do not arrive (section 4). | **met** |
| Many small rooms: p50 and p95 of "request to reply" and of "command to event" not worse. | Section 4. | **met** |
| Big room: p50 and p95 of "command to event" not worse. | Section 4. | **met** |
| At 2 and 4 times the load, the new code does not fail where the old code succeeds. | Section 6. | **met**: the new code fails at neither; the old code loses deliveries at 4 times |
| p99, max and the big room's "request to reply" are reported. | Sections 4 and 11. | reported |
| CPU, allocation and collection figures are reported; a clear regression is brought to the owner. | Sections 4, 5 and 9. | reported |

## 3. Idle connections

Two standalone gateways and one silo; 3,000 and 12,000 connections with three claims each, in rooms of two whose two
players are on different gateways. **Per connection is the slope between the two counts.** Three runs of each side,
taken in turn (old, new, old, new, old, new), then three of the floor. The medians:

| Live managed bytes per connection | Floor | Old | New | Target |
|---|---:|---:|---:|---:|
| 1. Connected and subscribed | 11,921 | 31,903 | 13,033 | |
| 2. Joined | | 34,101 | **14,053** | 14,993 |
| 3. Active, then idle | | 35,671 | **14,312** | 14,993 |
| 2 again, after everyone left and came back | 11,980 | 34,337 | 14,615 | |

1 KB is 1,024 bytes, so the target is 11,921 + 3,072. Every run is in section 12. The three runs of a state differ by
at most 1.4% on the new side and 0.4% on the old; the three floors by 3 bytes in the first state.

- **State 2 is floor + 2,132 bytes, state 3 floor + 2,391.** The highest single run is 14,112 in state 2 and 14,444 in
  state 3, so the margin under the target is at least 549 bytes.
- **Against the old code, a joined connection costs 59% less** (34,101 to 14,053 bytes), and 60% less after activity.
- **A connection that has not joined is floor + 1,112 bytes.** That is MqttWire's connection, GrainWire's connection
  object, the player and three claims. (MqttWire's own target, floor + 1 KB for MqttWire alone, is measured in its
  repository, not here.)
- **Each further room adds about 850 bytes per connection**: with five rooms per connection state 2 is 17,445 bytes.
  The old code added about 1,400.
- **The silo is unchanged**: about 9,500 bytes per room on both sides.

### 3.1 Who owns the bytes in state 2

**Corrected on 18 December 2026.** This section first gave a table that the benchmark had read from the text of
`dotnet-gcdump report`, and said that "other" fell to about 7,200 bytes. That text gives one size per type: for a
class it is the size of every object, but for strings and arrays it is the size of one of them (an empty string shows
as 22 bytes), so the rows of strings and arrays were too low, and the rows missed the dumps' own total by 833 bytes.
The difference row beside them did not bound any one row, since a row's under- and over-counts cancel out. The
benchmark now reads the `.gcdump` files themselves, each object at its own size, and its rows add up to the dumps'
total exactly. The dumps of the first run were not kept, so the table below is from a new run of the same code
(commit `97568d3` and its own benchmark, `idle --gcdump`, on the same machine), read that way. It gives the same rows
as the first table within 32 bytes, except **"other": about 8,000 bytes, not 7,200**.

The first table, as the benchmark printed it on 29 November: MQTTnet 0, MqttWire 275, Connections layer and pipes
832, Kestrel and ASP.NET Core 4,952, GrainWire 256, Orleans 9, other 7,248, a difference of 833 from the dumps' own
total of 14,406 bytes.

The new run: heap dumps of the first gateway in state 2. Per connection is the slope between the dumps at 1,500 and
6,000 connections on that gateway.

| Owner | Bytes per connection, read object by object | By the report's text, as the benchmark first read it |
|---|---:|---:|
| MQTTnet | 0 | 0 |
| MqttWire | 275 | 275 |
| ASP.NET Core Connections layer and pipes | 832 | 832 |
| Kestrel, ASP.NET Core, WebSocket, sockets | 4,960 | 4,961 |
| GrainWire | 288 | 288 |
| Orleans | 8 | 6 |
| Other (strings, arrays, runtime, tasks) | 7,974 | 7,065 |
| **The dumps' own total** | **14,337** | rows add up to 13,426 |

Step 0 read the old gateway's dumps object by object and came to MQTTnet 1,752, the Connections layer and pipes 2,176,
Kestrel and ASP.NET Core 5,096, GrainWire 384, Orleans 16 and "other" 24,859, of 34,283 bytes (confirmed by a new run
on 18 December 2026; [step 0](step-0-idle-memory.md), section 5). So the second Connections layer is gone (2,176 to 832
bytes), and "other", where a library's strings, arrays and tasks are counted, fell from about 24,900 bytes to about
8,000. The largest single type in it is `System.String`, 954 bytes per connection. The dumps' own total, 14,337 bytes,
is 2% above the 14,058 that `/stats` gave in the same run (14,406 against 14,083 in the first run).

### 3.2 What stays after activity

In state 3 every connection has sent 20 commands and received 40 events, and is quiet again. The gateways then hold
more than in state 2, by `/stats` (`GC.GetTotalMemory` after a full collection):

| State 3 − state 2 | Per connection | At 3,000 connections | At 12,000 connections |
|---|---:|---:|---:|
| Old, three runs | 1,594 · 1,587 · 1,456 bytes | 5.0 · 4.9 · 4.9 MB | 18.7 · 18.5 · 17.4 MB |
| New, three runs | 331 · 275 · 259 bytes | 1.3 · 1.3 · 1.4 MB | 4.2 · 3.6 · 3.6 MB |

So the whole heap after activity does grow with the connections, by about 300 bytes each, a fifth of what the old code
kept; state 3 is inside the target with it.

**What the buffer pools keep** was read from heap dumps of the first gateway, one in state 2 and one in state 3 (`idle
--gcdump <directory> --gcdump-state 3`), each at both counts. The dumps were read object by object, with the graph
classes that ship in `dotnet-gcdump`, so the sizes are the arrays' own sizes and nothing is sampled: the objects of
each dump add up to the dump's own total. A pooled buffer is a byte array, and the pools hand out arrays of 1 KB and
more; each such array is listed under the type that holds it.

| Byte arrays of 1 KB and more on the first gateway, by what holds them | At 1,500 connections | At 6,000 connections | Per connection |
|---|---:|---:|---:|
| State 2: Kestrel's buffer pool | 80 arrays, 329,600 bytes | 120 arrays, 494,400 bytes | 37 bytes |
| State 2: .NET's shared array pool | 41 arrays, 201,688 bytes | 61 arrays, 281,016 bytes | 18 bytes |
| State 2: Orleans' buffer pool | 1 arrays, 131,096 bytes | 2 arrays, 139,312 bytes | 2 bytes |
| State 2: held by anything else | 2 arrays, 5,168 bytes | 4 arrays, 21,600 bytes | 4 bytes |
| **State 2: all of 1 KB and more** | 124 arrays, 667,552 bytes | 187 arrays, 936,328 bytes | 60 bytes |
| State 2: all byte arrays, small ones included | 3,890 arrays, 1,048,088 bytes | 12,989 arrays, 2,312,592 bytes | 281 bytes |
| State 3: Kestrel's buffer pool | 71 arrays, 292,520 bytes | 114 arrays, 469,680 bytes | 39 bytes |
| State 3: .NET's shared array pool | 62 arrays, 307,664 bytes | 49 arrays, 282,776 bytes | -6 bytes |
| State 3: Orleans' buffer pool | 3 arrays, 270,408 bytes | 2 arrays, 262,192 bytes | -2 bytes |
| State 3: held by anything else | 2 arrays, 5,168 bytes | 2 arrays, 5,168 bytes | 0 bytes |
| **State 3: all of 1 KB and more** | 138 arrays, 875,760 bytes | 167 arrays, 1,019,816 bytes | 32 bytes |
| State 3: all byte arrays, small ones included | 3,959 arrays, 1,270,775 bytes | 12,955 arrays, 2,393,304 bytes | 249 bytes |
| **State 3 − state 2, all of 1 KB and more** | +208,208 bytes | +83,488 bytes | -28 bytes |

- **What activity leaves in the pools does not grow with the connections.** The arrays of 1 KB and more hold 208,208
  bytes more after activity on the gateway with 1,500 connections, and 83,488 bytes more on the one with 6,000. The
  larger count has the smaller difference.
- **The pools themselves are somewhat larger with more connections, before activity and after it**: 268,776 bytes more
  at 6,000 connections than at 1,500 in state 2, and 144,056 more in state 3, which is 60 and 32 bytes per connection.
  Most of it is Kestrel's pool, which holds 120 blocks instead of 80 (114 instead of 71): the blocks that connecting
  four times as many clients took and gave back. Whether that counts as "growing with the number of connections" is
  for the owner (section 9); it is under half a percent of what the connections cost.
- **No connection holds a buffer of its own.** There are about two byte arrays per connection in either state, all
  under 1 KB, and 281 and 249 bytes of byte arrays per connection in all. (The old gateway held a 4 KB and a 1 KB
  array for every connection; step 0, section 5.)
- **The 300 bytes that `/stats` sees were not found in the dumps.** By their objects the state 3 dumps are not larger
  per connection than the state 2 dumps (14,356 against 14,406 bytes). Type by type, the only thing that grows with
  activity is that about one connection in five keeps a `BufferSegment` of its pipe (18 bytes per connection). Whether
  the rest is objects at all, or space inside the heap that `GC.GetTotalMemory` includes, the dumps do not tell.

These are single dumps, the state 2 ones from one run and the state 3 ones from another, and the first gateway has
half of the connections.

### 3.3 After everyone has gone

In state 4 every connection has disconnected, and the sample is taken 25 s later. Then all come back and join again.

| | Above the baseline at 3,000 | At 12,000 | Per connection that left | State 2 again − state 2 |
|---|---:|---:|---:|---:|
| Old, three runs | 4.0 · 3.9 · 4.1 MB | 14.5 · 12.7 · 15.3 MB | about 1,000 to 1,300 bytes | 315 · 253 · 235 bytes |
| New, three runs | 4.0 · 3.4 · 3.3 MB | 17.5 · 19.7 · 16.1 MB | about 1,500 to 1,900 bytes | 503 · 652 · 427 bytes |
| Floor, three runs | 0.4 · 0.5 · 0.7 MB | 1.3 · 1.3 · 1.1 MB | about 50 to 100 bytes | 63 · 61 · 10 bytes |

**After 25 s most of it has come back, and what has not is about what the old code left** (step 0 measured 14.2 to
18.5 MB at 12,000 for it, ten days ago). The 12,000 connections cost about 164 MB in state 3; 16 to 20 MB above the
baseline are still there 25 s after everyone has gone. When everyone comes back, state 2 is 427 to 652 bytes per
connection above the first time, and still under the target.

**What still holds it** was read from heap dumps of the first gateway in state 4 (`idle --gcdump <directory>
--gcdump-state 4`), 25 s after its 1,500 or 6,000 connections have gone, and again 720 s after (`--churn-wait 720`),
object by object as in 3.2:

| Still on the first gateway | 25 s after 1,500 have gone | 25 s after 6,000 have gone | 720 s after 1,500 | 720 s after 6,000 |
|---|---:|---:|---:|---:|
| The whole heap | 6,816,927 bytes | 15,686,277 bytes | 5,877,937 bytes | 7,062,436 bytes |
| Kestrel's buffer pool | 5 arrays, 20,600 bytes | 932 arrays, 3,839,840 bytes | 2 arrays, 8,240 bytes | 2 arrays, 8,240 bytes |
| .NET's shared array pool | 24 arrays, 144,960 bytes | 75 arrays, 568,072 bytes | 33 arrays, 271,128 bytes | 63 arrays, 517,608 bytes |
| Orleans' buffer pool | 3 arrays, 270,408 bytes | 5 arrays, 655,480 bytes | 3 arrays, 270,408 bytes | 3 arrays, 393,288 bytes |
| All byte arrays of 1 KB and more | 35 arrays, 449,352 bytes | 1,015 arrays, 5,076,776 bytes | 42 arrays, 571,376 bytes | 72 arrays, 940,736 bytes |

Per connection that left, 25 s after, the gateway's heap is 1,971 bytes larger at the larger count. By type:

| 25 s after everyone has gone | Bytes per connection that left |
|---|---:|
| Byte arrays, nearly all of them pooled buffers | 1,028 |
| of which Kestrel's buffer pool | 849 |
| What the gateway remembers of a room for 10 minutes (`BatchSequencer`: a room state, two collections, their arrays) | 334 |
| Strings: the names of rooms, players and client ids that are keys of those tables | 200 |
| A player's join window, kept for a minute (`PerMinuteLimiter`) | 168 |
| Tables that keep the size they grew to (client ids, connections per player, Kestrel's connections, three of the gateway's) | 171 |
| Everything else | 70 |

- **Nothing is held for a connection that has gone**: no `MqttWireConnection`, no `GatewayConnection`, no
  `RoomAttachments` and no Kestrel connection is in the dump, apart from the request that asked for the sample.
- **About half of it is pooled buffers, most of them Kestrel's.** Its pool holds 932 blocks after 6,000 connections
  have closed in the same moment, and 5 after 1,500: the buffers that the burst of closing took and gave back. Their
  number follows the size of the burst, not a number of connections. In .NET 10 the pool lets idle blocks go over time
  ([Memory management in
  Kestrel](https://learn.microsoft.com/aspnet/core/fundamentals/servers/kestrel/memory-management)), and 720 s after
  it holds 2.
- **The gateway remembers a room's place in the order of its batches for 10 minutes** after the room's last batch
  (`BatchSequencer.Prune`), so that a late batch of an older epoch is still recognised, and **a player's join window
  until its minute is over** (`PerMinuteLimiter.Sweep`). Both are gone 720 s after.
- **Tables keep the size they grew to.** They are used again when connections come back.

**Twelve minutes after everyone has gone** (`idle --churn-wait 720`, one run, new code), by `/stats` on both gateways:

| | At 3,000 connections | At 12,000 connections |
|---|---:|---:|
| Above the baseline 25 s after everyone has gone, three runs | 4.0 · 3.4 · 3.3 MB | 17.5 · 19.7 · 16.1 MB |
| Above the baseline 720 s after | 2.0 MB | 3.7 MB |

**The live managed bytes do come back.** Of the about 164 MB that 12,000 connections cost, 3.7 MB is left, 1.7 MB more
than after 3,000: about 200 bytes for each connection of the peak (263 by the dump of the first gateway), which is the
tables that keep their size and what the shared array pool still holds. When everyone then comes back, state 2 is
14,001 bytes per connection, where it was 14,060 the first time in that run.

The old code was not measured after 12 minutes.

### 3.4 The inbox at QoS 2

`idle --inbox-qos 2`: every connection receives the 40 events of state 3 through the QoS 2 exchange.

| Live managed bytes per connection | QoS 0, three runs | QoS 2 |
|---|---:|---:|
| 2. Joined | 14,112 · 14,035 · 14,053 | 14,049 |
| 3. Active, then idle | 14,444 · 14,310 · 14,312 | 14,332 |
| Kept after activity (state 3 − state 2) | 331 · 275 · 259 | 283 |

**State 3 at QoS 2 comes back to the same idle figure as at QoS 0**, as section 6 asks: 14,332 bytes is inside the
three runs at QoS 0. All 120,000 and all 480,000 deliveries arrived.

## 4. The two workloads of benchmarks.md

`run --runs 3`: each run in fresh processes (one silo, two gateways), first "many small rooms", then the big room in
the same processes. **The old code was measured twice, set A and set B, before the new code was run.** A is "the old
code"; B is there only to show how much a median of three runs moves with no change at all. Which of the two would be
the reference was fixed in the plan, before any run.

"Not worse" is section 8's: the new median is at most the old median plus the larger of 10% of it and the spread, and
the spread of a figure is the difference between the medians of A and B.

**Many small rooms** (5,000 rooms of two, one command per room every 5 s, 30 s):

| Figure | Old (A) | Old (B) | Spread | 10% of old | Allowed | New | |
|---|---:|---:|---:|---:|---:|---:|---|
| Request to reply p50 (ms) | 4.3 | 4.8 | 0.5 | 0.4 | 4.8 | **1.3** | not worse |
| Request to reply p95 (ms) | 10.4 | 9.8 | 0.6 | 1.0 | 11.4 | **5.0** | not worse |
| Command to event p50 (ms) | 4.3 | 4.8 | 0.5 | 0.4 | 4.8 | **1.4** | not worse |
| Command to event p95 (ms) | 10.1 | 9.8 | 0.3 | 1.0 | 11.1 | **5.2** | not worse |

**Big room** (1,000 members, 5 events per second, 512-byte events, 50 KB snapshots, 30 s), "command to event at every
member":

| Figure | Old (A) | Old (B) | Spread | 10% of old | Allowed | New | |
|---|---:|---:|---:|---:|---:|---:|---|
| Command to event p50 (ms) | 16.8 | 19.3 | 2.5 | 1.7 | 19.3 | **9.1** | not worse |
| Command to event p95 (ms) | 29.9 | 31.4 | 1.5 | 3.0 | 32.9 | **17.5** | not worse |

**In this set the old code agrees with itself.** Its small-room p50 is 4.1 to 4.9 ms in all six runs; one run of set B
has a p95 of 137.6 ms beside 9.7 and 9.8. (In the first set its runs fell in two groups, near 5 ms and near 16 ms;
section 10.) **Each of the six figures that decide, in each of the new code's three runs, is below the lowest run of
either old set.** The new code's own runs differ more than the old code's: its small-room p95 is 5.1, 5.0 and 2.8 ms,
and its big-room p50 10.8, 9.1 and 6.3 ms.

The other figures of many small rooms, medians of three runs:

| Median of three runs | Old, set A | Old, set B | New |
|---|---:|---:|---:|
| Commands completed | 29,924 | 29,920 | 29,944 |
| Commands failed | 0 | 0 | 0 |
| Deliveries missing | 0 | 0 | 0 |
| Deliveries duplicated | 0 | 0 | 0 |
| Deliveries not expected | 0 | 0 | 0 |
| Connections ended | 0 | 0 | 0 |
| Request to reply p99 (ms) | 16.0 | 14.1 | 11.2 |
| Request to reply max (ms) | 41 | 36 | 37 |
| Command to event p99 (ms) | 16.0 | 14.8 | 13.2 |
| Command to event max (ms) | 42 | 42 | 48 |
| Gateways: CPU (s) | 71.8 | 76.2 | 13.0 |
| Gateways: collections | 1,030 | 984 | 2 |
| Gateways: collections of generation 2 | 8 | 8 | 0 |
| Gateways: paused (ms) | 938 | 916 | 19 |
| Silo: CPU (s) | 7.3 | 7.5 | 9.3 |
| Counters read after (s) | 30.0 | 30.0 | 30.0 |
| Gateways, afterwards: CPU (s) | 0.0 | 0.0 | 0.0 |
| Silo, afterwards: CPU (s) | 0.0 | 0.0 | 0.0 |
| Afterwards (s) | 1.0 | 1.0 | 1.0 |
| Setup (s) | 4.5 | 4.2 | 2.4 |
| Gateway memory per connection (KB) | 33.3 | 33.3 | 13.7 |
| Silo memory per room (KB) | 9.5 | 9.5 | 9.5 |

And of the big room:

| Median of three runs | Old, set A | Old, set B | New |
|---|---:|---:|---:|
| Members joined (s) | 1.1 | 1.2 | 1.3 |
| Last presence message, after the last join (s) | 7.3 | 4.7 | 0.0 |
| Presence messages missing | 10 | 2 | 298 |
| First snapshot (bytes) | 50,251 | 50,251 | 50,251 |
| Largest snapshot (bytes) | 89,106 | 89,106 | 89,106 |
| Commands sent | 145 | 143 | 145 |
| Commands failed | 0 | 0 | 0 |
| Deliveries missing | 0 | 0 | 0 |
| Deliveries duplicated | 0 | 0 | 0 |
| Deliveries not expected | 0 | 0 | 0 |
| Connections ended | 0 | 0 | 0 |
| Request to reply p50 (ms) | 6.5 | 8.0 | 6.1 |
| Request to reply p95 (ms) | 11.1 | 11.5 | 13.7 |
| Request to reply p99 (ms) | 21.3 | 18.2 | 18.9 |
| Request to reply max (ms) | 27 | 23 | 34 |
| Command to event p99 (ms) | 35.2 | 35.5 | 21.8 |
| Command to event max (ms) | 46 | 44 | 36 |
| Gateways, joining: CPU (s) | 5.7 | 6.3 | 5.9 |
| Gateways, joining: collections | 19 | 20 | 11 |
| Gateways, joining: collections of generation 2 | 2 | 2 | 4 |
| Gateways, joining: paused (ms) | 70 | 80 | 76 |
| Gateways, after the joins: CPU (s) | 37.8 | 29.2 | 0.2 |
| Gateways, events: CPU (s) | 19.4 | 20.5 | 6.5 |
| Gateways, events: collections | 90 | 107 | 3 |
| Gateways, events: collections of generation 2 | 2 | 2 | 1 |
| Gateways, events: paused (ms) | 148 | 161 | 10 |
| Events: counters read after (s) | 30.1 | 30.0 | 30.1 |
| Gateways, after the events: CPU (s) | 0.0 | 0.0 | 0.0 |
| Silo, joining: CPU (s) | 2.2 | 2.2 | 2.4 |
| Silo, after the joins: CPU (s) | 0.3 | 0.3 | 0.2 |
| Silo, events: CPU (s) | 3.2 | 3.2 | 3.2 |
| Gateway memory per connection (KB) | 33.7 | 33.0 | 17.2 |
| Members back after the kill | 500 | 500 | 500 |
| Back after the kill (s) | 0.6 | 0.7 | 0.6 |
| Members the event after recovery reached | 1,000 | 1,000 | 1,000 |

What these say:

- **The gateways' CPU time fell to less than a fifth** in the small rooms (71.8 s, and 76.2 s in set B, to 13.0 s for
  30 s of commands), and to a third while the big room's events ran (19.4 s and 20.5 s to 6.5 s). The counters were
  read 30.0 s after the commands began, in every run; in the second that followed the processes used no CPU time that
  shows.
- **Collections in the gateways almost stopped**: 1,030 to 2 in the small rooms, with 938 ms of pauses down to 19 ms.
  Bytes allocated are in section 5: the count of these runs is not reliable for the old code.
- **Filling the big room costs the gateways the same while the joins are made, and almost nothing afterwards.** Until
  the last join returns the gateways use 5.7 s and 6.3 s of CPU time on the old side and 5.9 s on the new. The old
  gateways then need 37.8 s (29.2 s) more, and the last presence message of those joins arrives 7.3 s (4.7 s) after
  the last join. The new gateways have delivered them when the last join returns. The joins themselves take 1.3 s
  against 1.1 s and 1.2 s.
- **Not every presence message arrives, on either side, and fewer arrive on the new one.** Of the 499,500 that the
  joins make, the old gateways did not deliver 10, 5 and 16 (set B: 1, 8 and 2), and the new ones 298, 280 and 337.
  The gateway attaches a member to a room when the room's reply to its join comes back (`Gateway.JoinAsync`); a
  presence message that the room sends for the next join before that is not delivered to that member. The room has
  counted it in the member's sequence numbers, so a client sees the gap at its next event and syncs. That is the
  protocol's repair, and the benchmark's client does not sync, so it counts the message as missing. The old gateways
  delivered presence seconds late, which hid that window almost always; the new ones deliver at once. The messages
  were counted, not traced one by one to that window. Section 9.
- **The big room's "request to reply"**, which does not decide: p50 6.1 ms (6.5 and 8.0 ms on the old side); p95 13.7
  ms, which is higher than the old code's 11.1 and 11.5 ms; p99 18.9 ms (21.3 and 18.2). In the first set its p95 was
  lower than one old set and higher than the other.
- **The small rooms' tails**: p99 11.2 ms against 16.0 and 14.1 ms; the maxima are alike (37, 41 and 36 ms).
- **Killing a gateway**: all 500 of its members were back on the other one with a fresh snapshot after 0.6 s (0.6 s
  and 0.7 s), and the event sent after that reached all 1,000 members, in every run of both sides.
- **The silo's CPU time went up in the small rooms**, 7.3 s (7.5 s in set B) to 9.3 s. Section 9.
- **A gateway's memory per connection after the workload** is 13.7 KB against 33.3 KB in the small rooms, in line with
  the idle figures, and 17.2 KB against 33.7 KB after the big room has filled. These are bytes divided by connections,
  not slopes.

## 5. Bytes allocated

**The runtime's count of allocated bytes cannot be trusted in the runs above, for the old code.** The benchmark's
processes use the server garbage collector, which in .NET 10 changes its number of heaps while it runs ("dynamic
adaptation", DATAS). With it on, `GC.GetTotalAllocatedBytes` did not only go up in the old gateways: read once a
second during a run of the first set, the precise count went backwards (3,758 MB, then 3,499 MB), and the count the
benchmark reads, which never goes back, stood still meanwhile. In the first set that gave 0.0 MB for two old big-room
runs.

So the two sides were also run with dynamic adaptation off (`DOTNET_GCDynamicAdaptationMode=0`), three runs each,
**for this figure only**. The setting applied to all four processes, the load generator too, so the latencies of these
runs are not comparable with the others and are not used (they are in section 11). Many small rooms:

| Figure | Old | New |
|---|---|---|
| Commands completed | 29,932 · 29,924 · 29,935 → **29,932** | 29,870 · 29,855 · 29,943 → **29,870** |
| Counters read after (s) | 30.0 · 30.0 · 30.0 → **30.0** | 30.1 · 30.0 · 30.0 → **30.0** |
| Gateways: allocated (MB) | 17811.0 · 17806.0 · 17814.1 → **17811.0** | 413.1 · 414.5 · 413.1 → **413.1** |
| Silo: allocated (MB) | 1625.1 · 1624.5 · 1624.2 → **1624.5** | 1621.4 · 1620.4 · 1624.7 → **1621.4** |
| Gateways: collections | 324 · 321 · 331 → **324** | 0 · 0 · 0 → **0** |
| Gateways: paused (ms) | 408 · 386 · 690 → **408** | 0 · 0 · 0 → **0** |

Big room:

| Figure | Old | New |
|---|---|---|
| Commands sent | 144 · 144 · 135 → **144** | 136 · 137 · 139 → **137** |
| Gateways, joining: allocated (MB) | 1484.3 · 1503.3 · 1343.1 → **1484.3** | 597.7 · 594.5 · 592.9 → **594.5** |
| Gateways, events: allocated (MB) | 3088.1 · 3086.2 · 2896.3 → **3086.2** | 107.9 · 108.6 · 110.0 → **108.6** |
| Silo, joining: allocated (MB) | 1658.7 · 1655.1 · 1657.5 → **1657.5** | 1654.0 · 1655.1 · 1645.8 → **1654.0** |
| Silo, events: allocated (MB) | 761.8 · 761.7 · 728.7 → **761.7** | 736.4 · 740.0 · 746.3 → **740.0** |
| Gateways, joining: collections | 11 · 7 · 9 → **9** | 5 · 6 · 5 → **5** |
| Gateways, events: collections | 64 · 64 · 60 → **64** | 2 · 2 · 0 → **2** |

The big room's joins are counted until the last join returns. What the gateways did after that, until the wait for the
presence messages ended (it waits 3 s for more when some are missing), run by run:

| After the last join, until the wait for the presence messages ended | Old | New |
|---|---|---|
| It lasted (s) | 9.6 · 8.2 · 19.2 | 3.0 · 3.0 · 3.0 |
| Gateways: CPU (s) | 36.8 · 29.2 · 88.3 | 0.3 · 0.1 · 0.5 |
| Gateways: allocated (MB) | 8582.1 · 8588.6 · 8943.3 | 0.9 · 0.9 · 0.9 |
| Gateways: collections | 140 · 135 · 143 | 0 · 0 · 0 |

- **Many small rooms: 17,811 MB to 413 MB** allocated by the gateways for 30 s of commands.
- **Big room, while the events run: 3,086 MB to 109 MB.** While the joins are made: 1,484 MB and 594 MB; the old
  gateways allocate most of what a filling room costs them afterwards, while they catch up with the presence messages
  (the table above).
- With the default collector the new code's counts are the same (412 MB in the small rooms), so its count was right
  there too.
- The silo allocates what it did: 1,624 MB and 1,621 MB in the small rooms.

## 6. At 2 and 4 times the command rate

`run --only small --rate 2` and `--rate 4`, three runs each: 5,000 rooms, one command per room every 2.5 s and every
1.25 s. "Fails" is a failed command, a missing delivery, or a connection that ended.

**2 times** (2,000 commands per second asked for):

| Median of three runs | Old | New |
|---|---:|---:|
| Commands completed | 59,580 | 59,781 |
| Commands per second | 1986 | 1993 |
| Commands failed | 0 | 0 |
| Deliveries missing | 0 | 0 |
| Deliveries duplicated | 0 | 0 |
| Deliveries not expected | 0 | 0 |
| Connections ended | 0 | 0 |
| Request to reply p50 (ms) | 8.7 | 2.1 |
| Request to reply p95 (ms) | 94.6 | 8.4 |
| Request to reply p99 (ms) | 174.8 | 21.7 |
| Request to reply max (ms) | 432 | 42 |
| Command to event p50 (ms) | 9.0 | 2.2 |
| Command to event p95 (ms) | 85.6 | 8.9 |
| Command to event p99 (ms) | 157.5 | 22.4 |
| Command to event max (ms) | 432 | 42 |
| Gateways: CPU (s) | 119.7 | 15.4 |
| Gateways: collections | 1,237 | 9 |
| Gateways: collections of generation 2 | 6 | 1 |
| Gateways: paused (ms) | 3621 | 37 |
| Silo: CPU (s) | 8.6 | 11.2 |
| Counters read after (s) | 30.0 | 30.0 |
| Gateways, afterwards: CPU (s) | 0.0 | 0.0 |
| Silo, afterwards: CPU (s) | 0.0 | 0.0 |
| Afterwards (s) | 1.0 | 1.0 |

**4 times** (4,000 commands per second asked for):

| Median of three runs | Old | New |
|---|---:|---:|
| Commands completed | 89,317 | 116,098 |
| Commands per second | 2977 | 3870 |
| Commands failed | 0 | 0 |
| Deliveries missing | 30 | 0 |
| Deliveries duplicated | 0 | 0 |
| Deliveries not expected | 0 | 0 |
| Connections ended | 0 | 0 |
| Request to reply p50 (ms) | 147.0 | 23.1 |
| Request to reply p95 (ms) | 1773.1 | 94.1 |
| Request to reply p99 (ms) | 2459.0 | 133.8 |
| Request to reply max (ms) | 3973 | 221 |
| Command to event p50 (ms) | 147.3 | 24.0 |
| Command to event p95 (ms) | 1673.2 | 98.4 |
| Command to event p99 (ms) | 2372.7 | 151.2 |
| Command to event max (ms) | 3973 | 233 |
| Gateways: CPU (s) | 175.1 | 21.7 |
| Gateways: collections | 1,032 | 22 |
| Gateways: collections of generation 2 | 8 | 2 |
| Gateways: paused (ms) | 8464 | 323 |
| Silo: CPU (s) | 10.8 | 17.3 |
| Counters read after (s) | 30.0 | 30.0 |
| Gateways, afterwards: CPU (s) | 0.7 | 0.0 |
| Silo, afterwards: CPU (s) | 0.1 | 0.0 |
| Afterwards (s) | 1.1 | 1.0 |

- **At 2 times neither side fails.** The new code's median p95 of "request to reply" is 8.4 ms against 94.6 ms. Each
  side has one slow run of three (45.9 ms; 248.1 ms).
- **At 4 times the old code no longer keeps up, and it loses deliveries.** Of the 120,000 commands asked for it
  completed 101,291, 89,317 and 54,881; its p50 is 84.5, 147.0 and 963.3 ms; and 0, 30 and 593 deliveries never
  arrived. No command failed and no connection ended: the old gateway skips a batch that comes more than 250 ms late,
  and a client repairs that with a sync. (In the first set, the same evening, it completed about 112,500 in every run
  and its totals showed nothing missing.)
- **The new code completes 117,358, 116,098 and 113,087 with nothing missing**, at a p50 of 9.5, 23.1 and 26.5 ms and
  a p95 of 45.5, 94.1 and 162.0 ms. A room sends its next command one period after the reply to the last, so fewer are
  completed than asked for as replies slow down.
- **Something is at its limit at 4 times on the new side too**: its p50 is 23.1 ms where it was 2.1 ms at 2 times. It
  is not the gateways, which used 21.7 s of CPU time in 30 s (the old ones 175.1 s). What it is (the silo, at 17.3 s,
  or the load generator, which runs 10,000 clients on the same ten cores) this benchmark does not show.

## 7. The price of QoS

New code only, reported and not part of success. The big room alone (`run --only big`), three runs each, with every
member's inbox at QoS 0, 1 and 2. The QoS 0 column is the comparison, not section 4's: there the big room runs after
the small rooms in processes that are warm, and here it starts cold.

| Median of three runs | QoS 0 | QoS 1 | QoS 2 |
|---|---:|---:|---:|
| Members joined (s) | 4.7 | 6.2 | 10.1 |
| Presence messages missing | 72 | 63 | 78 |
| Commands failed | 0 | 0 | 0 |
| Deliveries missing | 0 | 0 | 0 |
| Deliveries duplicated | 0 | 0 | 0 |
| Deliveries not expected | 0 | 0 | 0 |
| Connections ended | 0 | 0 | 0 |
| Request to reply p50 (ms) | 5.6 | 7.9 | 7.6 |
| Request to reply p95 (ms) | 13.6 | 40.7 | 24.2 |
| Request to reply p99 (ms) | 42.0 | 113.0 | 48.7 |
| Command to event p50 (ms) | 7.8 | 15.5 | 19.8 |
| Command to event p95 (ms) | 18.8 | 61.7 | 50.1 |
| Command to event p99 (ms) | 50.1 | 142.8 | 69.9 |
| Gateways, events: CPU (s) | 5.2 | 8.0 | 12.3 |
| Gateways, events: allocated (MB) | 114.6 | 114.2 | 114.9 |
| Gateways, joining: CPU (s) | 12.4 | 17.1 | 20.0 |
| Gateways, joining: allocated (MB) | 615.2 | 624.1 | 626.0 |
| Gateway memory per connection (KB) | 21.6 | 25.6 | 26.0 |
| Back after the kill (s) | 0.7 | 0.7 | 0.6 |

- **Every delivery arrived at each QoS, and none arrived twice.** Each member is compared with the events it should
  have had, so a copy at one member cannot stand in for an event another never had; no connection ended.
- **The runs of this section differ a lot from each other** (at QoS 0 the p95 of "command to event" is 13.8, 18.8 and
  74.2 ms), so only the direction is to be read. **QoS 1 and QoS 2 cost latency and gateway CPU time**: the p50 of
  "command to event" is 7.8, 15.5 and 19.8 ms, and the gateways' CPU time while the events run 5.2, 8.0 and 12.3 s.
  The acknowledgements are the load generator's work too, on the same machine. In the first set, whose runs agreed
  better, QoS 1 added about 3 ms and half as much CPU time again, and QoS 2 about 5 ms and twice the CPU time.
- **Allocation does not change** with the QoS: about 115 MB for the events at each.
- **The room takes longer to fill**: 4.7, 6.2 and 10.1 s. The presence messages that do not arrive are as many at each
  QoS (72, 63 and 78): the QoS does not bring back a message the gateway never sent.
- **The gateways hold more per connection after the room has filled at QoS 1 and 2**: 25.6 KB and 26.0 KB against 21.6
  KB. Section 9.

## 8. What waits for one connection

Section 6 asks for the largest number of deliveries and bytes that were waiting for one connection in the big room, to
see whether the defaults (`MaxOutgoingQueue` 1,000 messages, `MaxOutgoingBytes` 1 MiB) are near. MqttWire does not
report how much is waiting, so the benchmark asks the product's own rule: the big room was run with the limits lowered
step by step. A connection that passes a limit is closed, and the benchmark counts the connections that end and the
deliveries that arrive. One run at each limit, new code, QoS 0:

| Limit | Deliveries | Presence messages missing | Command to event p95 (ms) | Connections ended |
|---|---:|---:|---:|---|
| `MaxOutgoingQueue` 500 | 146,000 of 146,000 | 120 | 10.0 | 0 |
| `MaxOutgoingQueue` 250 | 146,000 of 146,000 | 173 | 13.7 | 0 |
| `MaxOutgoingQueue` 125 | 146,000 of 146,000 | 114 | 12.7 | 0 |
| `MaxOutgoingQueue` 62 | 147,000 of 147,000 | 66 | 15.4 | 0 |
| `MaxOutgoingQueue` 31 | 144,000 of 144,000 | 80 | 47.6 | 0 |
| `MaxOutgoingQueue` 15 | – | – | – | the room stopped filling at 995 of 1,000 members; the largest snapshot that arrived was 89,136 bytes |
| `MaxOutgoingQueue` 7 | – | – | – | the room stopped filling at 996 of 1,000 members; the largest snapshot that arrived was 89,130 bytes |
| `MaxOutgoingQueue` 3 | – | – | – | the room stopped filling at 999 of 1,000 members; the largest snapshot that arrived was 89,112 bytes |
| `MaxOutgoingBytes` 524,288 | 146,000 of 146,000 | 254 | 16.3 | 0 |
| `MaxOutgoingBytes` 262,144 | 147,000 of 147,000 | 113 | 26.2 | 0 |
| `MaxOutgoingBytes` 131,072 | 145,000 of 145,000 | 151 | 25.0 | 0 |
| `MaxOutgoingBytes` 98,304 | 145,000 of 145,000 | 68 | 16.5 | 0 |
| `MaxOutgoingBytes` 65,536 | – | – | – | the room stopped filling at 394 of 1,000 members; the largest snapshot that arrived was 65,472 bytes |

**The snapshot grows with the room.** It carries the room's state, 50,000 bytes here, and the roster, one entry for
each member. On the wire it is 50,251 bytes for the first member and 89,106 bytes for the largest, about 39 bytes more
with every member. The gateway does not send a message larger than `MaxOutgoingBytes`; it closes the connection
instead.

- **Messages: no connection had more than 31 waiting**, where the default allows 1,000: at a limit of 31 none was
  closed. At 15 and at 7 a member was closed at the very end of the filling, when 995 and 996 of the 1,000 had joined
  and each join tells every earlier member. At 3 one member could not join. The most that waits differs from run to
  run: in the first set no member was closed at 15 or at 7. It waits while the room fills, not while its events run,
  and it has not passed 31 in any run.
- **Bytes: no connection had more than 98,304 waiting**, where the default allows 1,048,576: at that limit none was
  closed and every delivery arrived. That limit is just above the largest snapshot, so it says that little else waits
  beside a snapshot; the ladder cannot go below the largest single message.
- **At 65,536 the room cannot be filled.** It stopped at 394 of 1,000 members, when the snapshot, 65,472 bytes for the
  largest that arrived, outgrew the limit. A room of two joins at that limit, as the review of this change showed.
  This is one message against the limit, not a backlog.
- **The defaults are far from what this workload needs, and stay as they are.** The largest thing a connection has to
  take here is the last member's snapshot, 8.5% of the byte limit.

This is with clients that read at once, over loopback. A client that reads slowly is what the limits are for, and no
such client was measured.

## 9. For the owner

1. **The tag of the last commit on MQTTnet.** Done after the first measurements: the owner tagged `5fb44b0` as
   `last-mqttnet-gateway`. [ADR 0003](adr/0003-mqttwire.md) says how the "before" side is built from it.
2. **Presence messages that do not arrive while a room fills** (section 4): about 300 of 499,500 on the new gateways
   in the big room after the small rooms, about 50 to 250 in runs of the big room alone, against 1 to 16 on the old
   ones. A client repairs it with a sync, which is one more request for each member it happens to, right after it
   joined. Whether the gateway should attach a member before the room's reply to its join is back, or keep what
   arrives for it in between, is a question for the gateway, not for this step.
3. **State 4** (3.3): 25 s after everyone has gone the gateways hold about what the old code held, about half of it in
   buffer pools; 12 minutes after, all but the size of some tables has come back. Section 8 of the design does not say
   when state 4 is read. If 25 s is meant, this point is not met, by either gateway.
4. **The buffer pools** (3.2) are 32 to 60 bytes per connection larger at 6,000 connections than at 1,500, in one dump
   of each state. What activity leaves in them does not grow. Whether that meets "does not grow with the number of
   connections" is the owner's to say.
5. **About 300 bytes per connection stay after activity** (3.2), a fifth of what the old code kept, and inside the
   target for state 3. They are not pooled buffers, and the dumps do not show what they are.
6. **The silo uses more CPU time with the new gateways** in the small rooms: 7.3 s (7.5 s in set B) to 9.3 s, and 8.6
   s to 11.2 s at 2 times the rate. Its code is the same on both sides. The gateways and the silo together use less
   than a third of what they did. Why the silo's share rose was not looked into; one possibility is that requests
   which the old gateways delivered late and in groups now arrive one by one.
7. **The big room's "request to reply" p95 is higher in this set** than the old code's (13.7 ms against 11.1 and 11.5
   ms). It does not decide, and in the first set it was between the old code's two.
8. **Memory per connection after the big room has filled is higher at QoS 1 and 2** (section 7), by about 4 KB. The
   idle workload shows that a connection which has received 40 events at QoS 2 comes back to the QoS 0 figure, so it
   is not there for every connection that ever used QoS 2; what holds it was not looked into.
9. **The old code at 4 times the rate** (section 6) kept up in the first set and did not in the second, on the same
   machine the same evening. Its figures at that rate are not stable enough to quote one of them.
10. **No default was raised** (section 8).
11. **The count of allocated bytes** (section 5) is not usable for the old code under the default collector. The
    benchmark prints it as the runtime gives it; a comparison of allocations needs `DOTNET_GCDynamicAdaptationMode=0`.

## 10. How it was measured

- **Machine:** Microsoft Windows 10.0.26200 (ARM64) in a virtual machine on Apple Silicon, 10 logical cores, 31 GB
  RAM, .NET 10.0.15: the machine of 2026-11-15 and of step 0. The silo, both gateways and the load generator ran on
  it, over loopback. A desktop session was open on it throughout, and it was not otherwise idle.
- **When:** 29 November 2026, one run after another, never two at once; nothing was built or tested on the machine
  while a run was going. The first set of load runs was made from 18:43 to 20:06 local time, the idle runs and the
  heap dumps from 20:06 to 21:34, and the second set of load runs, the one in this report, from 22:32 to 23:50. The
  order of the second set: load (old A, old B, new), 2 times (old, new), 4 times (old, new), QoS 0, 1 and 2, the
  limits, the allocation runs (old, new).
- **Two sets of load runs.** The first set (18:43 to 20:06) was made with the benchmark as first written. The review
  of this change found four things wrong with how that version counted, and the benchmark was corrected before the
  second set, which is the one in this report:
  - **Deliveries** were summed over all clients, so two copies at one recipient could stand in for an event another
    never had. Each client now tells its events apart by room, epoch and sequence number; every recipient is compared
    with what it should have received, and copies are counted apart.
  - **Presence** was taken as delivered when every inbox had been quiet for a second. The `$presence` events are now
    counted against the n(n−1)/2 that the joins make, and the report says how many arrived and when the last one did.
  - **A big-room command without a reply** when the figures were taken was in neither the failures nor the latencies.
    Every reply is now waited for, for at most 10 s, and a command without one has failed. Deliveries are expected
    only for commands the room accepted.
  - **The counters** (CPU time, allocation, collections, pauses) were read after the last room's last wait, up to one
    period and a second after the commands ended: about 6 s of extra time at 1 time the rate and about 2 s at 4 times.
    They are now read when the declared time is over, the span is printed with them, and what the processes do
    afterwards is reported apart.

  The first set's medians of the six figures that decide, beside this set's:

  | Median of three runs | Old A, first set | Old A, this set | Old B, first set | Old B, this set | New, first set | New, this set |
  |---|---:|---:|---:|---:|---:|---:|
  | Many small rooms: request to reply p50 (ms) | 16.2 | 4.3 | 4.7 | 4.8 | 1.1 | 1.3 |
  | Many small rooms: request to reply p95 (ms) | 44.8 | 10.4 | 19.9 | 9.8 | 2.7 | 5.0 |
  | Many small rooms: command to event p50 (ms) | 16.2 | 4.3 | 4.8 | 4.8 | 1.2 | 1.4 |
  | Many small rooms: command to event p95 (ms) | 44.7 | 10.1 | 19.7 | 9.8 | 2.9 | 5.2 |
  | Big room: command to event p50 (ms) | 19.3 | 16.8 | 11.6 | 19.3 | 7.1 | 9.1 |
  | Big room: command to event p95 (ms) | 31.3 | 29.9 | 24.0 | 31.4 | 14.5 | 17.5 |

- **The idle runs and the heap dumps** were made with the benchmark as first written (20:06 to 21:34). The review
  changed nothing they measure.
- **One benchmark source for both sides.** The "before" side is a checkout of the tag `last-mqttnet-gateway` with this
  branch's `bench/GrainWire.Bench` in place of its own. The benchmark names no type of the MQTT server, so the same
  files build against both gateways, and every figure of both sides comes from the same code:

  ```bash
  git worktree add --detach ../grainwire-before last-mqttnet-gateway
  rm -r ../grainwire-before/bench/GrainWire.Bench
  cp -r bench/GrainWire.Bench ../grainwire-before/bench/GrainWire.Bench
  dotnet build ../grainwire-before/bench/GrainWire.Bench -c Release
  dotnet ../grainwire-before/bench/GrainWire.Bench/bin/Release/net10.0/GrainWire.Bench.dll run --runs 3
  ```

  Each report starts with the commit and the MQTT server it measured. The old side says "commit 5fb44b0, on MQTTnet
  5.2.0.1603". The new side of the second set says "commit 97568d3, on MqttWire 0.1.0-preview.3": that is this branch
  with the corrected benchmark, and no file under `src/` differs between it and `962ae71`.
- **The commands**, each on both builds where the table says old and new:
  - `run --runs 3` (twice on the old build: sets A and B)
  - `run --only small --rate 2 --runs 3` and `--rate 4`
  - `run --only big --runs 3`, and with `--inbox-qos 1` and `--inbox-qos 2`
  - `run --only big --max-outgoing-queue <n>` for 500, 250, 125, 62, 31, 15, 7 and 3; `--max-outgoing-bytes <n>` for
    524,288, 262,144, 131,072, 98,304 and 65,536
  - `run --runs 3` with `DOTNET_GCDynamicAdaptationMode=0` in the environment
  - `idle` three times on each build; `floor-run` three times; `idle --inbox-qos 2`; `idle --rooms-per-connection 5`;
    `idle --gcdump <directory>`, and with `--gcdump-state 3`, with `--gcdump-state 4`, and with `--churn-wait 720
    --gcdump-state 4`
- **CPU time, allocation, collections, pauses** are the server processes' own counters (`Environment.CpuUsage`,
  `GC.GetTotalAllocatedBytes`, `GC.CollectionCount`, `GC.GetTotalPauseDuration`), read from a `/counters` endpoint
  before a phase and when its declared time is over; what the phase cost is the difference. `/counters` forces no
  collection (`/stats`, which the memory figures use, does). "Gateways" is the two gateways together.
- **A median** is the middle one of three runs. Latencies are measured by the load generator: "request to reply" from
  publishing a command to its reply, "command to event" from publishing it to the event arriving at a member, once for
  each event a member receives.
- **Idle** is step 0's method ([its report](step-0-idle-memory.md), section 7): the slope of live managed bytes after
  a full collection, between 3,000 and 12,000 connections, each count in fresh processes; the benchmark waits for free
  outbound ports before each mass connect.
- **The heap dumps** of 3.2 and 3.3 were taken with `dotnet-gcdump` by the benchmark, each state in a run and a
  directory of its own, and read with a one-off reader of the `.gcdump` files, as in step 0. (The benchmark now puts
  the state in a dump's file name, `gateway-<connections>-state<n>.gcdump`, so that the dumps of several states can
  share a directory.)
- **The correction of 3.1** (18 December 2026): `idle --gcdump <directory>` once with the benchmark of `97568d3` on a
  checkout of that commit, on the same machine, then on Windows 10.0.26300 and .NET 10.0.16 (the runtime the processes
  rolled forward to). Its states, per connection: 13,020, 14,058, 14,386 and 14,479 bytes; no delivery was missing.
  The four dumps were read with the benchmark's own reader (`HeapDump`), and also with dotnet-gcdump 10.0.750501's
  `GCHeapDump` and `MemoryGraph`: every type's objects and bytes are the same in both, and add up to each dump's total.

## 11. Every run of the load workloads

Each cell is the three runs in order, then their median. The "allocated" figures are as the benchmark printed them:
under the default collector those of the old gateways are too low, and only those of the last two tables, made with
dynamic adaptation off, are to be compared (section 5).

**Many small rooms:**

| Figure | Old, set A | Old, set B | New |
|---|---|---|---|
| Setup (s) | 4.8 · 4.3 · 4.5 → **4.5** | 4.2 · 4.0 · 4.4 → **4.2** | 2.7 · 2.4 · 2.0 → **2.4** |
| Commands completed | 29,944 · 29,923 · 29,924 → **29,924** | 29,917 · 29,920 · 29,934 → **29,920** | 29,927 · 29,944 · 29,947 → **29,944** |
| Commands per second | 998 · 997 · 997 → **997** | 997 · 997 · 998 → **997** | 998 · 998 · 998 → **998** |
| Commands failed | 0 · 0 · 0 → **0** | 0 · 0 · 0 → **0** | 0 · 0 · 0 → **0** |
| Deliveries missing | 0 · 0 · 0 → **0** | 0 · 0 · 0 → **0** | 0 · 0 · 0 → **0** |
| Deliveries duplicated | 0 · 0 · 0 → **0** | 0 · 0 · 0 → **0** | 0 · 0 · 0 → **0** |
| Deliveries not expected | 0 · 0 · 0 → **0** | 0 · 0 · 0 → **0** | 0 · 0 · 0 → **0** |
| Connections ended | 0 · 0 · 0 → **0** | 0 · 0 · 0 → **0** | 0 · 0 · 0 → **0** |
| Request to reply p50 (ms) | 4.1 · 4.4 · 4.3 → **4.3** | 4.7 · 4.8 · 4.9 → **4.8** | 1.6 · 1.3 · 1.2 → **1.3** |
| Request to reply p95 (ms) | 10.5 · 10.4 · 9.1 → **10.4** | 9.7 · 137.6 · 9.8 → **9.8** | 5.1 · 5.0 · 2.8 → **5.0** |
| Request to reply p99 (ms) | 23.3 · 16.0 · 13.5 → **16.0** | 14.1 · 692.6 · 13.3 → **14.1** | 11.2 · 26.6 · 5.9 → **11.2** |
| Request to reply max (ms) | 54 · 41 · 36 → **41** | 36 · 1277 · 32 → **36** | 37 · 123 · 18 → **37** |
| Command to event p50 (ms) | 4.1 · 4.5 · 4.3 → **4.3** | 4.7 · 4.8 · 4.9 → **4.8** | 1.7 · 1.4 · 1.3 → **1.4** |
| Command to event p95 (ms) | 10.3 · 10.1 · 9.0 → **10.1** | 9.8 · 109.5 · 9.7 → **9.8** | 5.2 · 5.4 · 2.9 → **5.2** |
| Command to event p99 (ms) | 21.8 · 16.0 · 13.2 → **16.0** | 14.8 · 593.7 · 13.1 → **14.8** | 13.2 · 26.6 · 6.1 → **13.2** |
| Command to event max (ms) | 56 · 41 · 42 → **42** | 42 · 1277 · 33 → **42** | 48 · 123 · 22 → **48** |
| Gateways: CPU (s) | 70.3 · 71.8 · 72.1 → **71.8** | 76.2 · 72.2 · 79.9 → **76.2** | 13.0 · 12.2 · 14.1 → **13.0** |
| Gateways: allocated (MB) | 11116.1 · 13468.8 · 11717.4 → **11717.4** | 12471.1 · 14699.8 · 11119.0 → **12471.1** | 412.7 · 412.2 · 412.2 → **412.2** |
| Gateways: collections | 1,030 · 1,023 · 1,052 → **1,030** | 1,021 · 939 · 984 → **984** | 2 · 2 · 2 → **2** |
| Gateways: collections of generation 2 | 7 · 8 · 11 → **8** | 8 · 8 · 8 → **8** | 0 · 0 · 0 → **0** |
| Gateways: paused (ms) | 874 · 1009 · 938 → **938** | 895 · 1486 · 916 → **916** | 19 · 18 · 21 → **19** |
| Silo: CPU (s) | 7.8 · 7.3 · 7.1 → **7.3** | 7.4 · 7.7 · 7.5 → **7.5** | 10.2 · 8.9 · 9.3 → **9.3** |
| Silo: allocated (MB) | 1624.6 · 1421.5 · 1623.0 → **1623.0** | 1622.8 · 1422.9 · 1272.3 → **1422.9** | 1623.2 · 1625.2 · 1624.5 → **1624.5** |
| Silo: collections | 16 · 14 · 17 → **16** | 14 · 14 · 16 → **14** | 13 · 17 · 14 → **14** |
| Silo: collections of generation 2 | 2 · 1 · 3 → **2** | 1 · 1 · 2 → **1** | 0 · 3 · 1 → **1** |
| Silo: paused (ms) | 54 · 49 · 61 → **54** | 50 · 62 · 62 → **62** | 94 · 77 · 63 → **77** |
| Counters read after (s) | 30.0 · 30.0 · 30.0 → **30.0** | 30.0 · 30.0 · 30.0 → **30.0** | 30.0 · 30.0 · 30.0 → **30.0** |
| Gateways, afterwards: CPU (s) | 0.0 · 0.1 · 0.0 → **0.0** | 0.1 · 0.0 · 0.0 → **0.0** | 0.0 · 0.0 · 0.0 → **0.0** |
| Silo, afterwards: CPU (s) | 0.1 · 0.0 · 0.0 → **0.0** | 0.0 · 0.0 · 0.0 → **0.0** | 0.0 · 0.0 · 0.0 → **0.0** |
| Afterwards (s) | 1.0 · 1.0 · 1.0 → **1.0** | 1.0 · 1.0 · 1.0 → **1.0** | 1.0 · 1.0 · 1.0 → **1.0** |
| Silo memory per room (KB) | 9.5 · 9.6 · 9.5 → **9.5** | 9.6 · 9.5 · 9.5 → **9.5** | 9.5 · 9.5 · 9.5 → **9.5** |
| Gateway memory per connection (KB) | 33.3 · 33.3 · 33.3 → **33.3** | 33.3 · 33.4 · 33.3 → **33.3** | 13.6 · 13.7 · 13.7 → **13.7** |

**Big room** (after the small rooms, in the same processes):

| Figure | Old, set A | Old, set B | New |
|---|---|---|---|
| Members joined (s) | 1.1 · 1.1 · 1.1 → **1.1** | 1.1 · 1.2 · 1.3 → **1.2** | 1.3 · 1.5 · 1.3 → **1.3** |
| Last presence message, after the last join (s) | 5.5 · 8.1 · 7.3 → **7.3** | 7.1 · 4.7 · 4.6 → **4.7** | 0.0 · 0.0 · 0.0 → **0.0** |
| Presence messages missing | 10 · 5 · 16 → **10** | 1 · 8 · 2 → **2** | 298 · 280 · 337 → **298** |
| First snapshot (bytes) | 50,251 · 50,251 · 50,251 → **50,251** | 50,251 · 50,251 · 50,251 → **50,251** | 50,251 · 50,251 · 50,251 → **50,251** |
| Largest snapshot (bytes) | 89,106 · 89,106 · 89,106 → **89,106** | 89,106 · 89,106 · 89,106 → **89,106** | 89,106 · 89,106 · 89,106 → **89,106** |
| Commands sent | 142 · 146 · 145 → **145** | 144 · 143 · 143 → **143** | 145 · 145 · 147 → **145** |
| Commands failed | 0 · 0 · 0 → **0** | 0 · 0 · 0 → **0** | 0 · 0 · 0 → **0** |
| Deliveries missing | 0 · 0 · 0 → **0** | 0 · 0 · 0 → **0** | 0 · 0 · 0 → **0** |
| Deliveries duplicated | 0 · 0 · 0 → **0** | 0 · 0 · 0 → **0** | 0 · 0 · 0 → **0** |
| Deliveries not expected | 0 · 0 · 0 → **0** | 0 · 0 · 0 → **0** | 0 · 0 · 0 → **0** |
| Connections ended | 0 · 0 · 0 → **0** | 0 · 0 · 0 → **0** | 0 · 0 · 0 → **0** |
| Request to reply p50 (ms) | 5.6 · 6.5 · 7.1 → **6.5** | 8.1 · 7.9 · 8.0 → **8.0** | 7.3 · 6.1 · 3.5 → **6.1** |
| Request to reply p95 (ms) | 12.5 · 10.7 · 11.1 → **11.1** | 11.2 · 11.5 · 13.1 → **11.5** | 16.7 · 13.7 · 8.4 → **13.7** |
| Request to reply p99 (ms) | 15.6 · 22.6 · 21.3 → **21.3** | 14.5 · 18.2 · 24.2 → **18.2** | 41.9 · 18.9 · 16.4 → **18.9** |
| Request to reply max (ms) | 17 · 27 · 30 → **27** | 23 · 20 · 24 → **23** | 43 · 34 · 17 → **34** |
| Command to event p50 (ms) | 16.8 · 16.1 · 17.9 → **16.8** | 18.7 · 19.4 · 19.3 → **19.3** | 10.8 · 9.1 · 6.3 → **9.1** |
| Command to event p95 (ms) | 30.6 · 29.9 · 29.7 → **29.9** | 30.5 · 31.4 · 31.7 → **31.4** | 19.6 · 17.5 · 12.4 → **17.5** |
| Command to event p99 (ms) | 37.3 · 35.2 · 33.7 → **35.2** | 34.7 · 36.6 · 35.5 → **35.5** | 43.2 · 21.8 · 18.5 → **21.8** |
| Command to event max (ms) | 46 · 48 · 40 → **46** | 42 · 50 · 44 → **44** | 52 · 36 · 21 → **36** |
| Gateways, events: CPU (s) | 19.4 · 18.6 · 19.6 → **19.4** | 20.5 · 21.7 · 19.3 → **20.5** | 7.0 · 6.5 · 3.8 → **6.5** |
| Gateways, events: allocated (MB) | 1276.3 · 0.0 · 1555.3 → **1276.3** | 0.0 · 0.0 · 0.0 → **0.0** | 114.8 · 114.6 · 116.2 → **114.8** |
| Gateways, events: collections | 79 · 108 · 90 → **90** | 107 · 69 · 109 → **107** | 3 · 2 · 3 → **3** |
| Gateways, events: collections of generation 2 | 3 · 2 · 1 → **2** | 3 · 2 · 2 → **2** | 1 · 0 · 1 → **1** |
| Gateways, events: paused (ms) | 98 · 177 · 148 → **148** | 161 · 93 · 174 → **161** | 10 · 7 · 18 → **10** |
| Silo, events: CPU (s) | 3.1 · 3.2 · 3.4 → **3.2** | 3.2 · 3.0 · 3.5 → **3.2** | 3.2 · 3.2 · 3.5 → **3.2** |
| Silo, events: allocated (MB) | 755.3 · 767.8 · 764.8 → **764.8** | 761.5 · 758.4 · 758.5 → **758.5** | 480.4 · 765.5 · 772.3 → **765.5** |
| Silo, events: collections | 19 · 17 · 18 → **18** | 19 · 18 · 15 → **18** | 22 · 19 · 17 → **19** |
| Silo, events: collections of generation 2 | 4 · 4 · 4 → **4** | 4 · 3 · 3 → **3** | 5 · 4 · 4 → **4** |
| Silo, events: paused (ms) | 38 · 49 · 41 → **41** | 44 · 39 · 48 → **44** | 42 · 37 · 44 → **42** |
| Events: counters read after (s) | 30.1 · 30.0 · 30.1 → **30.1** | 30.2 · 30.0 · 30.0 → **30.0** | 30.1 · 30.1 · 30.2 → **30.1** |
| Gateways, after the events: CPU (s) | 0.0 · 0.0 · 0.0 → **0.0** | 0.1 · 0.0 · 0.0 → **0.0** | 0.0 · 0.0 · 0.0 → **0.0** |
| Silo, after the events: CPU (s) | 0.0 · 0.1 · 0.0 → **0.0** | 0.1 · 0.1 · 0.1 → **0.1** | 0.1 · 0.0 · 0.0 → **0.0** |
| Gateways, joining: CPU (s) | 5.8 · 5.7 · 5.7 → **5.7** | 6.0 · 6.3 · 6.7 → **6.3** | 5.9 · 6.8 · 5.8 → **5.9** |
| Gateways, joining: allocated (MB) | 5906.1 · 1734.7 · 1721.5 → **1734.7** | 1839.0 · 1921.9 · 2141.4 → **1921.9** | 590.4 · 590.1 · 590.4 → **590.4** |
| Gateways, joining: collections | 21 · 16 · 19 → **19** | 19 · 20 · 25 → **20** | 11 · 11 · 11 → **11** |
| Gateways, joining: collections of generation 2 | 3 · 2 · 2 → **2** | 2 · 2 · 3 → **2** | 4 · 5 · 4 → **4** |
| Gateways, joining: paused (ms) | 68 · 73 · 70 → **70** | 80 · 69 · 84 → **80** | 56 · 106 · 76 → **76** |
| Silo, joining: CPU (s) | 2.2 · 2.2 · 2.5 → **2.2** | 2.2 · 2.2 · 1.9 → **2.2** | 2.4 · 2.6 · 2.2 → **2.4** |
| Silo, joining: allocated (MB) | 1646.6 · 1878.4 · 1646.9 → **1646.9** | 1676.0 · 1876.6 · 2028.1 → **1876.6** | 1646.3 · 1646.5 · 1646.7 → **1646.5** |
| Silo, joining: collections | 30 · 31 · 30 → **30** | 28 · 31 · 36 → **31** | 30 · 33 · 34 → **33** |
| Silo, joining: collections of generation 2 | 10 · 10 · 10 → **10** | 9 · 10 · 12 → **10** | 11 · 11 · 12 → **11** |
| Silo, joining: paused (ms) | 56 · 101 · 45 → **56** | 72 · 128 · 73 → **73** | 75 · 72 · 58 → **72** |
| Gateways, after the joins: CPU (s) | 30.6 · 39.8 · 37.8 → **37.8** | 38.1 · 29.2 · 27.5 → **29.2** | 0.1 · 0.2 · 0.3 → **0.2** |
| Silo, after the joins: CPU (s) | 0.3 · 0.3 · 0.5 → **0.3** | 0.2 · 0.3 · 0.5 → **0.3** | 0.2 · 0.4 · 0.0 → **0.2** |
| Silo memory for the room (MB) | 5.9 · 5.5 · 5.9 → **5.9** | 5.3 · 5.9 · 5.3 → **5.3** | 5.3 · 5.5 · 5.3 → **5.3** |
| Gateway memory per connection (KB) | 33.7 · 34.4 · 32.6 → **33.7** | 32.6 · 33.0 · 35.8 → **33.0** | 17.2 · 16.9 · 17.2 → **17.2** |
| Members back after the kill | 500 · 500 · 500 → **500** | 500 · 500 · 500 → **500** | 500 · 500 · 500 → **500** |
| Back after the kill (s) | 0.6 · 0.6 · 0.6 → **0.6** | 0.7 · 0.6 · 0.7 → **0.7** | 0.6 · 0.6 · 0.6 → **0.6** |
| Members the event after recovery reached | 1,000 · 1,000 · 1,000 → **1,000** | 1,000 · 1,000 · 1,000 → **1,000** | 1,000 · 1,000 · 1,000 → **1,000** |

**Many small rooms at 2 times the rate:**

| Figure | Old | New |
|---|---|---|
| Commands completed | 59,580 · 59,623 · 59,071 → **59,580** | 59,864 · 59,781 · 59,753 → **59,781** |
| Commands per second | 1986 · 1987 · 1969 → **1986** | 1995 · 1993 · 1992 → **1993** |
| Commands failed | 0 · 0 · 0 → **0** | 0 · 0 · 0 → **0** |
| Deliveries missing | 0 · 0 · 0 → **0** | 0 · 0 · 0 → **0** |
| Deliveries duplicated | 0 · 0 · 0 → **0** | 0 · 0 · 0 → **0** |
| Deliveries not expected | 0 · 0 · 0 → **0** | 0 · 0 · 0 → **0** |
| Connections ended | 0 · 0 · 0 → **0** | 0 · 0 · 0 → **0** |
| Request to reply p50 (ms) | 8.7 · 7.4 · 12.1 → **8.7** | 2.1 · 2.0 · 2.5 → **2.1** |
| Request to reply p95 (ms) | 94.6 · 20.9 · 248.1 → **94.6** | 8.4 · 6.1 · 45.9 → **8.4** |
| Request to reply p99 (ms) | 174.8 · 32.8 · 454.7 → **174.8** | 21.7 · 10.9 · 86.4 → **21.7** |
| Request to reply max (ms) | 432 · 101 · 841 → **432** | 42 · 38 · 200 → **42** |
| Command to event p50 (ms) | 9.0 · 7.6 · 12.5 → **9.0** | 2.2 · 2.1 · 2.6 → **2.2** |
| Command to event p95 (ms) | 85.6 · 20.8 · 170.3 → **85.6** | 8.9 · 6.3 · 46.2 → **8.9** |
| Command to event p99 (ms) | 157.5 · 32.8 · 370.6 → **157.5** | 22.4 · 10.8 · 90.3 → **22.4** |
| Command to event max (ms) | 432 · 101 · 823 → **432** | 42 · 38 · 235 → **42** |
| Gateways: CPU (s) | 125.1 · 113.8 · 119.7 → **119.7** | 15.4 · 16.1 · 13.4 → **15.4** |
| Gateways: allocated (MB) | 35147.1 · 32318.0 · 35054.9 → **35054.9** | 721.3 · 720.8 · 722.9 → **721.3** |
| Gateways: collections | 1,160 · 1,264 · 1,237 → **1,237** | 14 · 8 · 9 → **9** |
| Gateways: collections of generation 2 | 6 · 11 · 3 → **6** | 2 · 0 · 1 → **1** |
| Gateways: paused (ms) | 4656 · 1059 · 3621 → **3621** | 42 · 34 · 37 → **37** |
| Silo: CPU (s) | 8.6 · 8.6 · 9.1 → **8.6** | 11.7 · 11.2 · 10.0 → **11.2** |
| Silo: allocated (MB) | 3887.5 · 2925.6 · 3138.3 → **3138.3** | 3194.7 · 3904.6 · 3218.5 → **3218.5** |
| Silo: collections | 35 · 34 · 35 → **35** | 38 · 32 · 36 → **36** |
| Silo: collections of generation 2 | 3 · 3 · 4 → **3** | 6 · 3 · 4 → **4** |
| Silo: paused (ms) | 440 · 89 · 218 → **218** | 153 · 183 · 204 → **183** |
| Counters read after (s) | 30.0 · 30.0 · 30.1 → **30.0** | 30.0 · 30.0 · 30.1 → **30.0** |
| Gateways, afterwards: CPU (s) | 0.0 · 0.0 · 0.0 → **0.0** | 0.0 · 0.0 · 0.0 → **0.0** |
| Silo, afterwards: CPU (s) | 0.0 · 0.0 · 0.0 → **0.0** | 0.0 · 0.0 · 0.0 → **0.0** |
| Afterwards (s) | 1.0 · 1.0 · 1.1 → **1.0** | 1.0 · 1.0 · 1.0 → **1.0** |

**Many small rooms at 4 times the rate:**

| Figure | Old | New |
|---|---|---|
| Commands completed | 101,291 · 89,317 · 54,881 → **89,317** | 117,358 · 116,098 · 113,087 → **116,098** |
| Commands per second | 3376 · 2977 · 1829 → **2977** | 3912 · 3870 · 3770 → **3870** |
| Commands failed | 0 · 0 · 0 → **0** | 0 · 0 · 0 → **0** |
| Deliveries missing | 0 · 30 · 593 → **30** | 0 · 0 · 0 → **0** |
| Deliveries duplicated | 0 · 0 · 0 → **0** | 0 · 0 · 0 → **0** |
| Deliveries not expected | 0 · 0 · 0 → **0** | 0 · 0 · 0 → **0** |
| Connections ended | 0 · 0 · 0 → **0** | 0 · 0 · 0 → **0** |
| Request to reply p50 (ms) | 84.5 · 147.0 · 963.3 → **147.0** | 9.5 · 23.1 · 26.5 → **23.1** |
| Request to reply p95 (ms) | 989.5 · 1773.1 · 4600.0 → **1773.1** | 45.5 · 94.1 · 162.0 → **94.1** |
| Request to reply p99 (ms) | 1581.6 · 2459.0 · 5893.6 → **2459.0** | 86.7 · 133.8 · 221.8 → **133.8** |
| Request to reply max (ms) | 2327 · 3973 · 6285 → **3973** | 151 · 221 · 382 → **221** |
| Command to event p50 (ms) | 82.4 · 147.3 · 1008.0 → **147.3** | 9.6 · 24.0 · 27.9 → **24.0** |
| Command to event p95 (ms) | 832.5 · 1673.2 · 4707.8 → **1673.2** | 46.9 · 98.4 · 167.7 → **98.4** |
| Command to event p99 (ms) | 1512.9 · 2372.7 · 6040.2 → **2372.7** | 84.1 · 151.2 · 267.7 → **151.2** |
| Command to event max (ms) | 2471 · 3973 · 7550 → **3973** | 151 · 233 · 395 → **233** |
| Gateways: CPU (s) | 190.2 · 175.1 · 124.1 → **175.1** | 23.6 · 21.7 · 20.0 → **21.7** |
| Gateways: allocated (MB) | 59821.8 · 52925.5 · 31478.2 → **52925.5** | 1323.0 · 1319.5 · 1297.1 → **1319.5** |
| Gateways: collections | 1,691 · 1,032 · 520 → **1,032** | 22 · 38 · 22 → **22** |
| Gateways: collections of generation 2 | 8 · 8 · 44 → **8** | 1 · 2 · 4 → **2** |
| Gateways: paused (ms) | 8464 · 6586 · 15971 → **8464** | 108 · 323 · 702 → **323** |
| Silo: CPU (s) | 10.8 · 12.0 · 9.0 → **10.8** | 19.3 · 17.1 · 17.3 → **17.3** |
| Silo: allocated (MB) | 7899.8 · 6560.5 · 3465.9 → **6560.5** | 9048.0 · 8830.9 · 9617.8 → **9048.0** |
| Silo: collections | 70 · 58 · 35 → **58** | 89 · 89 · 88 → **89** |
| Silo: collections of generation 2 | 7 · 7 · 7 → **7** | 15 · 15 · 17 → **15** |
| Silo: paused (ms) | 546 · 861 · 1896 → **861** | 383 · 579 · 841 → **579** |
| Counters read after (s) | 30.0 · 30.0 · 30.7 → **30.0** | 30.0 · 30.1 · 30.0 → **30.0** |
| Gateways, afterwards: CPU (s) | 0.7 · 0.3 · 5.4 → **0.7** | 0.0 · 0.0 · 0.0 → **0.0** |
| Silo, afterwards: CPU (s) | 0.1 · 0.0 · 0.3 → **0.1** | 0.0 · 0.0 · 0.0 → **0.0** |
| Afterwards (s) | 1.1 · 1.1 · 3.4 → **1.1** | 1.0 · 1.0 · 1.0 → **1.0** |

**The big room alone, by the QoS of the inboxes (new code):**

| Figure | QoS 0 | QoS 1 | QoS 2 |
|---|---|---|---|
| Members joined (s) | 4.7 · 3.8 · 5.6 → **4.7** | 14.0 · 6.2 · 5.1 → **6.2** | 10.1 · 10.5 · 6.1 → **10.1** |
| Last presence message, after the last join (s) | 0.0 · 0.0 · 0.0 → **0.0** | 0.2 · 0.0 · 0.0 → **0.0** | 0.0 · 0.0 · 0.0 → **0.0** |
| Presence messages missing | 111 · 72 · 56 → **72** | 49 · 63 · 83 → **63** | 78 · 61 · 86 → **78** |
| First snapshot (bytes) | 50,251 · 50,251 · 50,251 → **50,251** | 50,251 · 50,251 · 50,251 → **50,251** | 50,251 · 50,251 · 50,251 → **50,251** |
| Largest snapshot (bytes) | 89,106 · 89,106 · 89,106 → **89,106** | 89,106 · 89,106 · 89,106 → **89,106** | 89,106 · 89,106 · 89,106 → **89,106** |
| Commands sent | 146 · 146 · 142 → **146** | 143 · 147 · 145 → **145** | 146 · 146 · 146 → **146** |
| Commands failed | 0 · 0 · 0 → **0** | 0 · 0 · 0 → **0** | 0 · 0 · 0 → **0** |
| Deliveries missing | 0 · 0 · 0 → **0** | 0 · 0 · 0 → **0** | 0 · 0 · 0 → **0** |
| Deliveries duplicated | 0 · 0 · 0 → **0** | 0 · 0 · 0 → **0** | 0 · 0 · 0 → **0** |
| Deliveries not expected | 0 · 0 · 0 → **0** | 0 · 0 · 0 → **0** | 0 · 0 · 0 → **0** |
| Connections ended | 0 · 0 · 0 → **0** | 0 · 0 · 0 → **0** | 0 · 0 · 0 → **0** |
| Request to reply p50 (ms) | 5.0 · 5.6 · 11.0 → **5.6** | 15.4 · 5.9 · 7.9 → **7.9** | 7.1 · 7.6 · 9.7 → **7.6** |
| Request to reply p95 (ms) | 11.0 · 13.6 · 52.1 → **13.6** | 62.0 · 16.5 · 40.7 → **40.7** | 21.2 · 24.2 · 47.9 → **24.2** |
| Request to reply p99 (ms) | 23.3 · 42.0 · 95.3 → **42.0** | 164.5 · 22.4 · 113.0 → **113.0** | 48.7 · 31.4 · 81.9 → **48.7** |
| Request to reply max (ms) | 27 · 51 · 124 → **51** | 389 · 35 · 168 → **168** | 68 · 45 · 83 → **68** |
| Command to event p50 (ms) | 7.2 · 7.8 · 16.8 → **7.8** | 29.3 · 13.7 · 15.5 → **15.5** | 17.5 · 20.3 · 19.8 → **19.8** |
| Command to event p95 (ms) | 13.8 · 18.8 · 74.2 → **18.8** | 97.7 · 28.7 · 61.7 → **61.7** | 39.1 · 50.1 · 69.4 → **50.1** |
| Command to event p99 (ms) | 26.3 · 50.1 · 112.3 → **50.1** | 226.6 · 41.4 · 142.8 → **142.8** | 69.9 · 69.6 · 91.3 → **69.9** |
| Command to event max (ms) | 29 · 81 · 126 → **81** | 441 · 53 · 188 → **188** | 96 · 106 · 140 → **106** |
| Gateways, events: CPU (s) | 5.2 · 6.0 · 5.0 → **5.2** | 8.0 · 7.4 · 8.9 → **8.0** | 12.3 · 12.3 · 11.2 → **12.3** |
| Gateways, events: allocated (MB) | 114.7 · 114.6 · 111.6 → **114.6** | 112.6 · 116.2 · 114.2 → **114.2** | 115.0 · 114.9 · 114.5 → **114.9** |
| Gateways, events: collections | 5 · 4 · 2 → **4** | 4 · 2 · 2 → **2** | 3 · 2 · 3 → **3** |
| Gateways, events: collections of generation 2 | 1 · 1 · 0 → **1** | 2 · 0 · 0 → **0** | 1 · 0 · 1 → **1** |
| Gateways, events: paused (ms) | 8 · 12 · 5 → **8** | 662 · 19 · 7 → **19** | 30 · 4 · 12 → **12** |
| Silo, events: CPU (s) | 1.3 · 1.5 · 1.7 → **1.5** | 1.4 · 1.6 · 1.5 → **1.5** | 1.5 · 1.5 · 1.5 → **1.5** |
| Silo, events: allocated (MB) | 418.2 · 418.3 · 405.1 → **418.2** | 408.4 · 422.0 · 414.9 → **414.9** | 418.0 · 417.9 · 418.0 → **418.0** |
| Silo, events: collections | 13 · 14 · 14 → **14** | 14 · 13 · 14 → **14** | 14 · 13 · 13 → **13** |
| Silo, events: collections of generation 2 | 4 · 5 · 5 → **5** | 5 · 4 · 5 → **5** | 5 · 4 · 4 → **4** |
| Silo, events: paused (ms) | 18 · 30 · 45 → **30** | 178 · 38 · 252 → **178** | 34 · 32 · 111 → **34** |
| Events: counters read after (s) | 30.1 · 30.1 · 30.1 → **30.1** | 30.1 · 30.1 · 30.0 → **30.1** | 30.1 · 30.2 · 30.1 → **30.1** |
| Gateways, after the events: CPU (s) | 0.0 · 0.0 · 0.1 → **0.0** | 0.0 · 0.0 · 0.0 → **0.0** | 0.0 · 0.0 · 0.0 → **0.0** |
| Silo, after the events: CPU (s) | 0.0 · 0.0 · 0.0 → **0.0** | 0.0 · 0.0 · 0.0 → **0.0** | 0.1 · 0.1 · 0.0 → **0.1** |
| Gateways, joining: CPU (s) | 12.2 · 12.4 · 15.0 → **12.4** | 17.9 · 17.1 · 16.6 → **17.1** | 20.0 · 20.5 · 19.8 → **20.0** |
| Gateways, joining: allocated (MB) | 613.3 · 615.2 · 617.2 → **615.2** | 624.1 · 624.7 · 623.1 → **624.1** | 626.0 · 628.1 · 605.0 → **626.0** |
| Gateways, joining: collections | 37 · 36 · 34 → **36** | 31 · 31 · 35 → **31** | 36 · 35 · 35 → **35** |
| Gateways, joining: collections of generation 2 | 22 · 22 · 22 → **22** | 17 · 19 · 21 → **19** | 24 · 22 · 21 → **22** |
| Gateways, joining: paused (ms) | 92 · 84 · 133 → **92** | 712 · 323 · 81 → **323** | 519 · 494 · 242 → **494** |
| Silo, joining: CPU (s) | 6.6 · 6.3 · 7.3 → **6.6** | 6.4 · 6.1 · 6.6 → **6.4** | 6.1 · 6.0 · 5.0 → **6.0** |
| Silo, joining: allocated (MB) | 1669.4 · 1672.6 · 1672.6 → **1672.6** | 1668.7 · 1672.9 · 1670.5 → **1670.5** | 1677.9 · 1678.0 · 1647.9 → **1677.9** |
| Silo, joining: collections | 51 · 53 · 51 → **51** | 51 · 58 · 53 → **53** | 56 · 55 · 57 → **56** |
| Silo, joining: collections of generation 2 | 19 · 21 · 20 → **20** | 19 · 24 · 20 → **20** | 25 · 24 · 19 → **24** |
| Silo, joining: paused (ms) | 96 · 115 · 144 → **115** | 664 · 332 · 122 → **332** | 380 · 297 · 226 → **297** |
| Gateways, after the joins: CPU (s) | 1.4 · 1.8 · 2.7 → **1.8** | 1.5 · 2.5 · 1.4 → **1.5** | 1.0 · 1.1 · 1.3 → **1.1** |
| Silo, after the joins: CPU (s) | 0.6 · 0.6 · 0.6 → **0.6** | 0.0 · 0.0 · 0.6 → **0.0** | 0.1 · 0.0 · 0.0 → **0.0** |
| Silo memory for the room (MB) | 1.9 · 2.0 · 1.9 → **1.9** | 2.1 · 2.0 · 2.0 → **2.0** | 2.0 · 2.1 · 6.3 → **2.1** |
| Gateway memory per connection (KB) | 21.1 · 21.7 · 21.6 → **21.6** | 25.4 · 26.0 · 25.6 → **25.6** | 25.3 · 26.0 · 35.8 → **26.0** |
| Members back after the kill | 500 · 500 · 500 → **500** | 500 · 500 · 500 → **500** | 500 · 500 · 500 → **500** |
| Back after the kill (s) | 1.1 · 0.7 · 0.7 → **0.7** | 1.1 · 0.6 · 0.7 → **0.7** | 2.2 · 0.2 · 0.6 → **0.6** |
| Members the event after recovery reached | 1,000 · 1,000 · 1,000 → **1,000** | 1,000 · 1,000 · 1,000 → **1,000** | 1,000 · 1,000 · 1,000 → **1,000** |

**Many small rooms with dynamic adaptation off** (for the bytes allocated; section 5):

| Figure | Old | New |
|---|---|---|
| Setup (s) | 4.6 · 4.3 · 4.2 → **4.3** | 2.4 · 2.9 · 2.1 → **2.4** |
| Commands completed | 29,932 · 29,924 · 29,935 → **29,932** | 29,870 · 29,855 · 29,943 → **29,870** |
| Commands per second | 998 · 997 · 998 → **998** | 996 · 995 · 998 → **996** |
| Commands failed | 0 · 0 · 0 → **0** | 0 · 0 · 0 → **0** |
| Deliveries missing | 0 · 0 · 0 → **0** | 0 · 0 · 0 → **0** |
| Deliveries duplicated | 0 · 0 · 0 → **0** | 0 · 0 · 0 → **0** |
| Deliveries not expected | 0 · 0 · 0 → **0** | 0 · 0 · 0 → **0** |
| Connections ended | 0 · 0 · 0 → **0** | 0 · 0 · 0 → **0** |
| Request to reply p50 (ms) | 3.9 · 4.3 · 4.3 → **4.3** | 3.6 · 3.1 · 1.8 → **3.1** |
| Request to reply p95 (ms) | 9.3 · 9.7 · 12.3 → **9.7** | 10.8 · 9.9 · 4.3 → **9.9** |
| Request to reply p99 (ms) | 15.3 · 14.3 · 27.2 → **15.3** | 15.1 · 17.7 · 6.8 → **15.1** |
| Request to reply max (ms) | 57 · 51 · 81 → **57** | 49 · 56 · 30 → **49** |
| Command to event p50 (ms) | 4.2 · 4.6 · 4.7 → **4.6** | 3.8 · 3.3 · 1.9 → **3.3** |
| Command to event p95 (ms) | 9.5 · 9.8 · 12.7 → **9.8** | 11.0 · 10.4 · 4.7 → **10.4** |
| Command to event p99 (ms) | 15.6 · 14.4 · 27.4 → **15.6** | 15.9 · 18.2 · 7.1 → **15.9** |
| Command to event max (ms) | 56 · 59 · 85 → **59** | 50 · 56 · 31 → **50** |
| Gateways: CPU (s) | 70.0 · 69.4 · 67.5 → **69.4** | 12.5 · 11.5 · 11.2 → **11.5** |
| Gateways: allocated (MB) | 17811.0 · 17806.0 · 17814.1 → **17811.0** | 413.1 · 414.5 · 413.1 → **413.1** |
| Gateways: collections | 324 · 321 · 331 → **324** | 0 · 0 · 0 → **0** |
| Gateways: collections of generation 2 | 0 · 0 · 0 → **0** | 0 · 0 · 0 → **0** |
| Gateways: paused (ms) | 408 · 386 · 690 → **408** | 0 · 0 · 0 → **0** |
| Silo: CPU (s) | 7.4 · 7.0 · 7.2 → **7.2** | 8.2 · 6.9 · 6.7 → **6.9** |
| Silo: allocated (MB) | 1625.1 · 1624.5 · 1624.2 → **1624.5** | 1621.4 · 1620.4 · 1624.7 → **1621.4** |
| Silo: collections | 4 · 3 · 4 → **4** | 3 · 3 · 3 → **3** |
| Silo: collections of generation 2 | 0 · 0 · 0 → **0** | 0 · 0 · 0 → **0** |
| Silo: paused (ms) | 31 · 10 · 26 → **26** | 18 · 17 · 14 → **17** |
| Counters read after (s) | 30.0 · 30.0 · 30.0 → **30.0** | 30.1 · 30.0 · 30.0 → **30.0** |
| Gateways, afterwards: CPU (s) | 0.0 · 0.0 · 0.0 → **0.0** | 0.0 · 0.0 · 0.0 → **0.0** |
| Silo, afterwards: CPU (s) | 0.0 · 0.0 · 0.0 → **0.0** | 0.0 · 0.0 · 0.0 → **0.0** |
| Afterwards (s) | 1.0 · 1.0 · 1.0 → **1.0** | 1.0 · 1.1 · 1.0 → **1.0** |
| Silo memory per room (KB) | 9.4 · 9.4 · 9.4 → **9.4** | 9.6 · 9.6 · 9.5 → **9.6** |
| Gateway memory per connection (KB) | 33.3 · 33.3 · 33.3 → **33.3** | 13.7 · 13.7 · 13.7 → **13.7** |

**Big room with dynamic adaptation off:**

| Figure | Old | New |
|---|---|---|
| Members joined (s) | 1.1 · 1.0 · 1.2 → **1.1** | 1.5 · 1.6 · 1.7 → **1.6** |
| Last presence message, after the last join (s) | 6.6 · 5.2 · 16.1 → **6.6** | 0.0 · 0.0 · 0.0 → **0.0** |
| Presence messages missing | 1 · 2 · 4 → **2** | 145 · 105 · 103 → **105** |
| First snapshot (bytes) | 50,251 · 50,251 · 50,251 → **50,251** | 50,251 · 50,251 · 50,251 → **50,251** |
| Largest snapshot (bytes) | 89,106 · 89,106 · 89,106 → **89,106** | 89,106 · 89,106 · 89,106 → **89,106** |
| Commands sent | 144 · 144 · 135 → **144** | 136 · 137 · 139 → **137** |
| Commands failed | 0 · 0 · 0 → **0** | 0 · 0 · 0 → **0** |
| Deliveries missing | 0 · 0 · 0 → **0** | 0 · 0 · 0 → **0** |
| Deliveries duplicated | 0 · 0 · 0 → **0** | 0 · 0 · 0 → **0** |
| Deliveries not expected | 0 · 0 · 0 → **0** | 0 · 0 · 0 → **0** |
| Connections ended | 0 · 0 · 0 → **0** | 0 · 0 · 0 → **0** |
| Request to reply p50 (ms) | 5.1 · 4.5 · 6.2 → **5.1** | 7.8 · 7.0 · 3.9 → **7.0** |
| Request to reply p95 (ms) | 10.6 · 9.6 · 12.4 → **10.6** | 13.6 · 13.3 · 10.4 → **13.3** |
| Request to reply p99 (ms) | 12.5 · 10.6 · 17.2 → **12.5** | 17.5 · 22.1 · 13.1 → **17.5** |
| Request to reply max (ms) | 15 · 14 · 20 → **15** | 18 · 36 · 31 → **31** |
| Command to event p50 (ms) | 13.6 · 13.3 · 16.3 → **13.6** | 12.0 · 11.0 · 6.7 → **11.0** |
| Command to event p95 (ms) | 27.2 · 27.1 · 31.5 → **27.2** | 18.2 · 19.6 · 15.3 → **18.2** |
| Command to event p99 (ms) | 32.1 · 30.2 · 36.4 → **32.1** | 22.2 · 27.2 · 18.7 → **22.2** |
| Command to event max (ms) | 37 · 38 · 44 → **38** | 28 · 38 · 34 → **34** |
| Gateways, events: CPU (s) | 16.7 · 15.7 · 16.8 → **16.7** | 8.2 · 6.9 · 5.4 → **6.9** |
| Gateways, events: allocated (MB) | 3088.1 · 3086.2 · 2896.3 → **3086.2** | 107.9 · 108.6 · 110.0 → **108.6** |
| Gateways, events: collections | 64 · 64 · 60 → **64** | 2 · 2 · 0 → **2** |
| Gateways, events: collections of generation 2 | 0 · 0 · 0 → **0** | 0 · 0 · 0 → **0** |
| Gateways, events: paused (ms) | 60 · 63 · 55 → **60** | 8 · 5 · 0 → **5** |
| Silo, events: CPU (s) | 2.6 · 3.2 · 2.2 → **2.6** | 2.7 · 2.0 · 1.9 → **2.0** |
| Silo, events: allocated (MB) | 761.8 · 761.7 · 728.7 → **761.7** | 736.4 · 740.0 · 746.3 → **740.0** |
| Silo, events: collections | 13 · 8 · 12 → **12** | 12 · 13 · 13 → **13** |
| Silo, events: collections of generation 2 | 1 · 1 · 1 → **1** | 1 · 1 · 1 → **1** |
| Silo, events: paused (ms) | 25 · 18 · 23 → **23** | 27 · 28 · 20 → **27** |
| Events: counters read after (s) | 30.2 · 30.1 · 30.1 → **30.1** | 30.1 · 30.0 · 30.2 → **30.1** |
| Gateways, after the events: CPU (s) | 0.0 · 0.0 · 0.1 → **0.0** | 0.0 · 0.0 · 0.0 → **0.0** |
| Silo, after the events: CPU (s) | 0.0 · 0.0 · 0.0 → **0.0** | 0.0 · 0.0 · 0.0 → **0.0** |
| Gateways, joining: CPU (s) | 5.5 · 5.0 · 6.1 → **5.5** | 7.5 · 9.1 · 9.3 → **9.1** |
| Gateways, joining: allocated (MB) | 1484.3 · 1503.3 · 1343.1 → **1484.3** | 597.7 · 594.5 · 592.9 → **594.5** |
| Gateways, joining: collections | 11 · 7 · 9 → **9** | 5 · 6 · 5 → **5** |
| Gateways, joining: collections of generation 2 | 1 · 1 · 2 → **1** | 3 · 4 · 3 → **3** |
| Gateways, joining: paused (ms) | 33 · 35 · 52 → **35** | 117 · 76 · 84 → **84** |
| Silo, joining: CPU (s) | 2.1 · 1.7 · 2.2 → **2.1** | 1.7 · 1.8 · 1.9 → **1.8** |
| Silo, joining: allocated (MB) | 1658.7 · 1655.1 · 1657.5 → **1657.5** | 1654.0 · 1655.1 · 1645.8 → **1654.0** |
| Silo, joining: collections | 13 · 8 · 9 → **9** | 9 · 10 · 11 → **10** |
| Silo, joining: collections of generation 2 | 6 · 5 · 6 → **6** | 6 · 5 · 6 → **6** |
| Silo, joining: paused (ms) | 43 · 42 · 36 → **42** | 46 · 40 · 36 → **40** |
| Gateways, after the joins: CPU (s) | 36.8 · 29.2 · 88.3 → **36.8** | 0.3 · 0.1 · 0.5 → **0.3** |
| Silo, after the joins: CPU (s) | 0.2 · 0.2 · 1.1 → **0.2** | 0.4 · 0.2 · 0.4 → **0.4** |
| Silo memory for the room (MB) | 2.5 · 1.5 · -1.0 → **1.5** | 1.5 · 2.3 · 4.9 → **2.3** |
| Gateway memory per connection (KB) | 29.4 · 28.1 · 27.5 → **28.1** | 16.6 · 12.6 · 19.6 → **16.6** |
| Members back after the kill | 500 · 500 · 500 → **500** | 500 · 500 · 500 → **500** |
| Back after the kill (s) | 0.6 · 0.6 · 0.6 → **0.6** | 0.6 · 0.6 · 0.6 → **0.6** |
| Members the event after recovery reached | 1,000 · 1,000 · 1,000 → **1,000** | 1,000 · 1,000 · 1,000 → **1,000** |

## 12. Every run of the idle workload

As the benchmark printed them. "Fixed" is the line's value at no connections. Working set is for information only.

**Old, run 1:**

| State | Live managed bytes per connection | Fixed (MB) | Working set per connection |
|---|---|---|---|
| 1. Connected and subscribed | 31,901 | 10.0 | 41,786 |
| 2. Joined | 34,111 | 10.9 | 33,876 |
| 3. Active, then idle | 35,706 | 11.3 | 40,716 |
| 2 again, after churn | 34,426 | 11.3 | 33,741 |

- Kept after activity, per connection (state 3 − state 2): 1,594 bytes
- Kept after activity, in all: 5.0 MB and 18.7 MB. Buffers that a pool keeps after the activity are part of this; they
  must not grow with the connections.
- After churn (state 4), live managed bytes above the baseline: 4.0 MB and 14.5 MB
- Silo, per room in state 2: 9,563 bytes
- State 3 deliveries that never arrived (at most 0.1% in all and half of any client's are tolerated): 0 of 120,000 and
  0 of 480,000; seen by the clients as gaps in the sequence numbers, which a real client repairs with a sync: 0 and 0

**Old, run 2:**

| State | Live managed bytes per connection | Fixed (MB) | Working set per connection |
|---|---|---|---|
| 1. Connected and subscribed | 31,903 | 9.8 | 39,760 |
| 2. Joined | 34,084 | 10.8 | 33,224 |
| 3. Active, then idle | 35,671 | 11.1 | 46,059 |
| 2 again, after churn | 34,337 | 11.5 | 33,541 |

- Kept after activity, per connection (state 3 − state 2): 1,587 bytes
- Kept after activity, in all: 4.9 MB and 18.5 MB. Buffers that a pool keeps after the activity are part of this; they
  must not grow with the connections.
- After churn (state 4), live managed bytes above the baseline: 3.9 MB and 12.7 MB
- Silo, per room in state 2: 9,534 bytes
- State 3 deliveries that never arrived (at most 0.1% in all and half of any client's are tolerated): 0 of 120,000 and
  0 of 480,000; seen by the clients as gaps in the sequence numbers, which a real client repairs with a sync: 0 and 0

**Old, run 3:**

| State | Live managed bytes per connection | Fixed (MB) | Working set per connection |
|---|---|---|---|
| 1. Connected and subscribed | 31,957 | 9.7 | 43,621 |
| 2. Joined | 34,101 | 10.8 | 35,335 |
| 3. Active, then idle | 35,557 | 11.6 | 42,519 |
| 2 again, after churn | 34,336 | 11.8 | 27,724 |

- Kept after activity, per connection (state 3 − state 2): 1,456 bytes
- Kept after activity, in all: 4.9 MB and 17.4 MB. Buffers that a pool keeps after the activity are part of this; they
  must not grow with the connections.
- After churn (state 4), live managed bytes above the baseline: 4.1 MB and 15.3 MB
- Silo, per room in state 2: 9,540 bytes
- State 3 deliveries that never arrived (at most 0.1% in all and half of any client's are tolerated): 0 of 120,000 and
  0 of 480,000; seen by the clients as gaps in the sequence numbers, which a real client repairs with a sync: 0 and 0

**New, run 1:**

| State | Live managed bytes per connection | Fixed (MB) | Working set per connection |
|---|---|---|---|
| 1. Connected and subscribed | 13,035 | 8.7 | 17,024 |
| 2. Joined | 14,112 | 9.6 | 22,386 |
| 3. Active, then idle | 14,444 | 10.0 | 13,236 |
| 2 again, after churn | 14,615 | 9.1 | 21,744 |

- Kept after activity, per connection (state 3 − state 2): 331 bytes
- Kept after activity, in all: 1.3 MB and 4.2 MB. Buffers that a pool keeps after the activity are part of this; they
  must not grow with the connections.
- After churn (state 4), live managed bytes above the baseline: 4.0 MB and 17.5 MB
- Silo, per room in state 2: 9,554 bytes
- State 3 deliveries that never arrived (at most 0.1% in all and half of any client's are tolerated): 0 of 120,000 and
  0 of 480,000; seen by the clients as gaps in the sequence numbers, which a real client repairs with a sync: 0 and 0

**New, run 2:**

| State | Live managed bytes per connection | Fixed (MB) | Working set per connection |
|---|---|---|---|
| 1. Connected and subscribed | 13,024 | 8.8 | 16,442 |
| 2. Joined | 14,035 | 10.1 | 23,787 |
| 3. Active, then idle | 14,310 | 10.6 | 13,345 |
| 2 again, after churn | 14,687 | 8.9 | 18,974 |

- Kept after activity, per connection (state 3 − state 2): 275 bytes
- Kept after activity, in all: 1.3 MB and 3.6 MB. Buffers that a pool keeps after the activity are part of this; they
  must not grow with the connections.
- After churn (state 4), live managed bytes above the baseline: 3.4 MB and 19.7 MB
- Silo, per room in state 2: 9,561 bytes
- State 3 deliveries that never arrived (at most 0.1% in all and half of any client's are tolerated): 0 of 120,000 and
  0 of 480,000; seen by the clients as gaps in the sequence numbers, which a real client repairs with a sync: 0 and 0

**New, run 3:**

| State | Live managed bytes per connection | Fixed (MB) | Working set per connection |
|---|---|---|---|
| 1. Connected and subscribed | 13,033 | 8.7 | 17,148 |
| 2. Joined | 14,053 | 9.9 | 24,841 |
| 3. Active, then idle | 14,312 | 10.5 | 13,092 |
| 2 again, after churn | 14,480 | 9.4 | 26,319 |

- Kept after activity, per connection (state 3 − state 2): 259 bytes
- Kept after activity, in all: 1.4 MB and 3.6 MB. Buffers that a pool keeps after the activity are part of this; they
  must not grow with the connections.
- After churn (state 4), live managed bytes above the baseline: 3.3 MB and 16.1 MB
- Silo, per room in state 2: 9,572 bytes
- State 3 deliveries that never arrived (at most 0.1% in all and half of any client's are tolerated): 0 of 120,000 and
  0 of 480,000; seen by the clients as gaps in the sequence numbers, which a real client repairs with a sync: 0 and 0

**New, inbox at QoS 2:**

| State | Live managed bytes per connection | Fixed (MB) | Working set per connection |
|---|---|---|---|
| 1. Connected and subscribed | 13,033 | 8.7 | 16,363 |
| 2. Joined | 14,049 | 10.2 | 25,078 |
| 3. Active, then idle | 14,332 | 11.1 | 13,954 |
| 2 again, after churn | 14,389 | 10.7 | 17,999 |

- Kept after activity, per connection (state 3 − state 2): 283 bytes
- Kept after activity, in all: 1.7 MB and 4.1 MB. Buffers that a pool keeps after the activity are part of this; they
  must not grow with the connections.
- After churn (state 4), live managed bytes above the baseline: 4.0 MB and 15.3 MB
- Silo, per room in state 2: 9,510 bytes
- State 3 deliveries that never arrived (at most 0.1% in all and half of any client's are tolerated): 0 of 120,000 and
  0 of 480,000; seen by the clients as gaps in the sequence numbers, which a real client repairs with a sync: 0 and 0

**New, five rooms per connection:**

| State | Live managed bytes per connection | Fixed (MB) | Working set per connection |
|---|---|---|---|
| 1. Connected and subscribed | 13,032 | 8.6 | 17,844 |
| 2. Joined | 17,445 | 10.9 | 37,780 |
| 3. Active, then idle | 17,753 | 11.1 | 16,949 |
| 2 again, after churn | 18,989 | 8.8 | 30,044 |

- Kept after activity, per connection (state 3 − state 2): 308 bytes
- Kept after activity, in all: 1.2 MB and 3.8 MB. Buffers that a pool keeps after the activity are part of this; they
  must not grow with the connections.
- After churn (state 4), live managed bytes above the baseline: 8.4 MB and 36.3 MB
- Silo, per room in state 2: 9,450 bytes
- State 3 deliveries that never arrived (at most 0.1% in all and half of any client's are tolerated): 0 of 120,000 and
  0 of 480,000; seen by the clients as gaps in the sequence numbers, which a real client repairs with a sync: 0 and 0

**New, with heap dumps in state 2** (the dump runs inside the gateway, and the states after it are higher for it, as
in step 0):

| State | Live managed bytes per connection | Fixed (MB) | Working set per connection |
|---|---|---|---|
| 1. Connected and subscribed | 13,035 | 8.6 | 18,055 |
| 2. Joined | 14,083 | 9.5 | 19,607 |
| 3. Active, then idle | 14,402 | 9.8 | 13,952 |
| 2 again, after churn | 15,951 | 6.6 | 22,242 |

- Kept after activity, per connection (state 3 − state 2): 319 bytes
- Kept after activity, in all: 1.2 MB and 4.0 MB. Buffers that a pool keeps after the activity are part of this; they
  must not grow with the connections.
- After churn (state 4), live managed bytes above the baseline: 4.8 MB and 29.4 MB
- Silo, per room in state 2: 9,595 bytes
- State 3 deliveries that never arrived (at most 0.1% in all and half of any client's are tolerated): 0 of 120,000 and
  0 of 480,000; seen by the clients as gaps in the sequence numbers, which a real client repairs with a sync: 0 and 0

**New, with heap dumps in state 3:**

| State | Live managed bytes per connection | Fixed (MB) | Working set per connection |
|---|---|---|---|
| 1. Connected and subscribed | 13,046 | 8.7 | 17,187 |
| 2. Joined | 14,052 | 9.9 | 21,463 |
| 3. Active, then idle | 14,314 | 10.4 | 11,090 |
| 2 again, after churn | 14,207 | 10.7 | 22,560 |

- Kept after activity, per connection (state 3 − state 2): 261 bytes
- Kept after activity, in all: 1.3 MB and 3.5 MB. Buffers that a pool keeps after the activity are part of this; they
  must not grow with the connections.
- After churn (state 4), live managed bytes above the baseline: 3.6 MB and 13.7 MB
- Silo, per room in state 2: 9,420 bytes
- State 3 deliveries that never arrived (at most 0.1% in all and half of any client's are tolerated): 0 of 120,000 and
  0 of 480,000; seen by the clients as gaps in the sequence numbers, which a real client repairs with a sync: 0 and 0

**New, with heap dumps in state 4:**

| State | Live managed bytes per connection | Fixed (MB) | Working set per connection |
|---|---|---|---|
| 1. Connected and subscribed | 13,005 | 8.9 | 18,104 |
| 2. Joined | 14,016 | 10.2 | 24,205 |
| 3. Active, then idle | 14,277 | 10.8 | 13,141 |
| 2 again, after churn | 14,613 | 9.5 | 18,016 |

- Kept after activity, per connection (state 3 − state 2): 261 bytes
- Kept after activity, in all: 1.3 MB and 3.6 MB. Buffers that a pool keeps after the activity are part of this; they
  must not grow with the connections.
- After churn (state 4), live managed bytes above the baseline: 3.4 MB and 16.7 MB
- Silo, per room in state 2: 9,554 bytes
- State 3 deliveries that never arrived (at most 0.1% in all and half of any client's are tolerated): 0 of 120,000 and
  0 of 480,000; seen by the clients as gaps in the sequence numbers, which a real client repairs with a sync: 0 and 0

**New, state 4 sampled 12 minutes after everyone has gone, with heap dumps in state 4:**

| State | Live managed bytes per connection | Fixed (MB) | Working set per connection |
|---|---|---|---|
| 1. Connected and subscribed | 13,034 | 8.6 | 17,120 |
| 2. Joined | 14,060 | 9.7 | 24,084 |
| 3. Active, then idle | 14,300 | 10.5 | 14,705 |
| 2 again, after churn | 14,001 | 11.0 | 18,406 |

- Kept after activity, per connection (state 3 − state 2): 240 bytes
- Kept after activity, in all: 1.5 MB and 3.6 MB. Buffers that a pool keeps after the activity are part of this; they
  must not grow with the connections.
- After churn (state 4, 720 s after everyone has gone), live managed bytes above the baseline: 2.0 MB and 3.7 MB
- Silo, per room in state 2: 9,478 bytes
- State 3 deliveries that never arrived (at most 0.1% in all and half of any client's are tolerated): 0 of 120,000 and
  0 of 480,000; seen by the clients as gaps in the sequence numbers, which a real client repairs with a sync: 0 and 0

**The floor, three runs:**

| State | Live managed bytes per connection | Fixed (MB) | Working set per connection |
|---|---|---|---|
| Connected | 11,921 | 1.1 | 14,041 |
| Connected again, after churn | 11,984 | 1.2 | 10,541 |

- After churn, live managed bytes above the baseline: 0.4 MB and 1.3 MB

| State | Live managed bytes per connection | Fixed (MB) | Working set per connection |
|---|---|---|---|
| Connected | 11,919 | 1.2 | 13,994 |
| Connected again, after churn | 11,980 | 1.3 | 10,391 |

- After churn, live managed bytes above the baseline: 0.5 MB and 1.3 MB

| State | Live managed bytes per connection | Fixed (MB) | Working set per connection |
|---|---|---|---|
| Connected | 11,922 | 1.2 | 13,739 |
| Connected again, after churn | 11,932 | 1.6 | 10,507 |

- After churn, live managed bytes above the baseline: 0.7 MB and 1.1 MB

## 13. What this does not show

- Real networks: everything ran over loopback on one machine, without TLS and without a load balancer.
- A durable storage provider, and more than one silo.
- Slow clients. Section 8 bounds what waits for a connection whose client reads at once.
- Where the limit of the system is (section 6).
- Long runs and many rounds of churn: 30 seconds, and one round, do not show slow leaks.
- MqttWire alone against its own target of floor + 1 KB: that is measured in MqttWire's repository.
- The old code's allocations under the default collector (section 5), and its state 4 after 12 minutes (3.3).
- What the 300 bytes per connection are that stay after activity (3.2).
- More than one heap dump of a state: the pool figures of 3.2 and 3.3 are single dumps of one gateway.
