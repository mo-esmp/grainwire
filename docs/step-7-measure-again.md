# Step 7: GrainWire on MqttWire, measured against GrainWire on MQTTnet

Measured on 29 November 2026, as section 6 ("At the end") of
[the GrainWire-on-MqttWire design](specs/2026-11-19-grainwire-on-mqttwire-design.md) asks, and written up as its 5.11
asks. The plan was [docs/plans/2026-11-29-step-7-measure-again-plan.md](plans/2026-11-29-step-7-measure-again-plan.md);
the issue is [#10](https://github.com/mo-esmp/grainwire/issues/10).

- **New** is `main` at `962ae71`: the gateway on `MqttWire.Server 0.1.0-preview.3`.
- **Old** is `5fb44b0`, the last commit whose gateway is on MQTTnet 5.2.0.1603 (tag `last-mqttnet-gateway`).

Both were measured on the same machine on the same day, with the same benchmark source (section 10).

## 1. The result

- **Memory of an idle connection: the target is met.** A connection that has joined one room of two costs the gateways
  **14,053 bytes** of live managed memory, and **14,312 bytes** after it has been active. The floor is 11,921 bytes and
  the target, floor + 3 KB, is 14,993. The old code costs 34,101 and 35,671 bytes. What a joined connection costs above
  the floor went from about 22,200 bytes to about 2,100.
- **Latency: not worse; lower in every run.** Many small rooms: the median "request to reply" went from 16.2 ms (4.7 ms
  in the old code's second set) to **1.1 ms**, and its p95 from 44.8 ms (19.9) to **2.7 ms**. Big room: "command to
  event" at every member went from p50 19.3 ms (11.6) and p95 31.3 ms (24.0) to **7.1 ms** and **14.5 ms**.
- **Nothing failed on either side**, at 1, 2 and 4 times the command rate: no failed command, no missing delivery, no
  connection that ended.
- **The gateways do the same work with a fifth of the CPU time and about 2% of the allocations.** Many small rooms:
  66.2 s of CPU to 13.3 s; 736 collections to 2; 17,809 MB allocated to 412 MB (section 5).
- **To read with care, and for the owner (section 9):** 25 s after every connection has gone the gateways still hold
  16 to 20 MB at 12,000 connections, about what the old code held; twelve minutes later it is 3.7 MB. About 300 bytes
  per connection stay after activity; they are not pooled buffers, and most of them were not attributed. The silo,
  whose code did not change, uses about a quarter more CPU time in the small rooms.

## 2. Section 8 of the design, point by point

| Section 8 says | Measured | |
|---|---|---|
| Goals 1, 2 and 5 hold: no MQTTnet in the two packages; the existing tests pass. | Not a measurement; they were the gateway step's ([ADR 0003](adr/0003-mqttwire.md)). The build and all tests pass on this branch. | holds |
| The idle workload shows the target met in state 2, as the slope of live managed bytes. | 14,053 bytes (14,112, 14,035, 14,053), against 14,993. | **met** |
| The same in state 3. | 14,312 bytes (14,444, 14,310, 14,312), against 14,993. | **met** |
| State 4 shows the live managed bytes coming back. | 25 s after everyone has gone the gateways hold 3.3 to 4.0 MB more than before anyone came at 3,000 connections, and 16.1 to 19.7 MB at 12,000 (the old code: 3.9 to 4.1 MB and 12.7 to 15.3 MB). Twelve minutes after: 2.0 MB and 3.7 MB. Section 3.3 says what holds it meanwhile. | **met**, once the pool and two timers have let go |
| What the buffer pool keeps does not grow with the number of connections. | After activity the gateways hold 259 to 331 bytes per connection more than before it (old: 1,456 to 1,594). Section 3.2 says what it is. | **met for the pool**; the rest is not attributed |
| Both workloads: no failed commands, all deliveries made. | 0 failed, 0 missing, 0 connections ended, in every run of both sides. | **met** |
| Many small rooms: p50 and p95 of "request to reply" and of "command to event" not worse. | Section 4: every figure is below both sets of the old code. | **met** |
| Big room: p50 and p95 of "command to event" not worse. | Section 4: the same. | **met** |
| At 2 and 4 times the load, the new code does not fail where the old code succeeds. | Section 6: neither fails. | **met** |
| p99, max and the big room's "request to reply" are reported. | Sections 4 and 11. | reported |
| CPU, allocation and collection figures are reported; a clear regression is brought to the owner. | Sections 4, 5 and 9. The gateways use far less; the silo's CPU time is up. | reported; one for the owner |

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

1 KB is 1,024 bytes, so the target is 11,921 + 3,072. Every run is in section 12. The three runs of a state differ by at
most 1.4% on the new side and 0.4% on the old; the three floors by 3 bytes in the first state.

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

One run with heap dumps of the first gateway in state 2 (`idle --gcdump`), read by the benchmark from
`dotnet-gcdump report`. Per connection is the slope between the dumps at 1,500 and 6,000 connections on that gateway.

| Owner | Bytes per connection |
|---|---|
| MQTTnet | 0 |
| MqttWire | 275 |
| ASP.NET Core Connections layer and pipes | 832 |
| Kestrel, ASP.NET Core, WebSocket, sockets | 4,952 |
| GrainWire | 256 |
| Orleans | 9 |
| Other (strings, arrays, runtime, tasks) | 7,248 |
| Difference from the dumps' own total (strings and arrays are approximate) | 833 |
| **The dumps' own total** | **14,406** |

Step 0 read the old gateway's dumps object by object and came to MQTTnet 1,752, the Connections layer and pipes 2,176,
Kestrel and ASP.NET Core 5,096, GrainWire 384, Orleans 16 and "other" 24,859, of 34,283 bytes. The table above comes
from the report's text, which is approximate for strings and arrays, so only the sizes of the differences are to be
read: the second Connections layer is gone (2,176 to 832 bytes), and "other", where a library's strings, arrays and
tasks are counted, fell from about 24,900 bytes to about 7,200. The dump's own total, 14,406 bytes, is 2% above the
14,083 that `/stats` gave in the same run.

### 3.2 What stays after activity

In state 3 every connection has sent 20 commands and received 40 events, and is quiet again. The gateways then hold
more than in state 2:

| State 3 − state 2 | Per connection | At 3,000 connections | At 12,000 connections |
|---|---:|---:|---:|
| Old, three runs | 1,594 · 1,587 · 1,456 bytes | 5.0 · 4.9 · 4.9 MB | 18.7 · 18.5 · 17.4 MB |
| New, three runs | 331 · 275 · 259 bytes | 1.3 · 1.3 · 1.4 MB | 4.2 · 3.6 · 3.6 MB |

So what stays does grow with the connections, by about 300 bytes each, a fifth of what the old code kept; state 3 is
inside the target with it. Whether it is buffers was looked at with heap dumps of the first gateway in state 3
(`idle --gcdump <directory> --gcdump-state 3`), beside those of state 2:

| Byte arrays on the first gateway | At 1,500 connections | At 6,000 connections |
|---|---:|---:|
| State 2, over 1 KB | 124 | 187 |
| State 2, all | 3,890 | 12,989 |
| State 3, over 1 KB | 138 | 167 |
| State 3, all | 3,959 | 12,955 |

- **The pool's buffers do not grow with the connections, and activity leaves none behind.** The arrays over 1 KB,
  which is where pooled buffers are, number under 200 on the whole gateway, with 1,500 or 6,000 connections on it,
  before the activity or after. A connection has about two small byte arrays in either state and none over 1 KB.
  (The old gateway held a 4 KB and a 1 KB array for every connection; step 0, section 5.)
- **Two small things do stay**, by the dumps' object counts: a room's queue of batches to publish keeps the array it
  grew to (32 bytes; a room of two has one such queue on each gateway, so here one per connection), and about one
  connection in five keeps a `BufferSegment` of its pipe (96 bytes, so 18 per connection).
- **The rest of the 300 bytes was not found.** The dumps' own totals are no higher in state 3 than in state 2 (14,356
  against 14,406 bytes per connection, from two different runs), while `/stats`, which is `GC.GetTotalMemory` after a
  full collection, is higher in every run. Whether that part is objects at all, or space inside the heap that the
  count includes, the dumps do not tell.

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

**What still holds it** is in heap dumps of the first gateway in state 4 (`idle --gcdump <directory> --gcdump-state 4`),
25 s after its 1,500 or 6,000 connections have gone. The gateway's whole heap is then 6.8 MB and 15.7 MB.

| Still on the first gateway | After 1,500 have gone | After 6,000 have gone |
|---|---:|---:|
| `MqttWireConnection`, `GatewayConnection`, `RoomAttachments` | 0 | 0 |
| Kestrel connections | 1 (the request for the sample) | 1 |
| Blocks of Kestrel's buffer pool (`MemoryPoolBlock`) | 5 | 932 |
| Byte arrays over 1 KB | 35 | 1,015 |
| Rooms the `BatchSequencer` remembers | 1,500 | 6,000 |
| Players with a join window (`PerMinuteLimiter`) | 1,500 | 6,000 |

- **Nothing is held for a connection that has gone**: no connection object of MqttWire, of GrainWire or of Kestrel is
  left, and no room table.
- **Most of it is Kestrel's buffer pool.** It holds 932 blocks after 6,000 connections have closed in the same moment,
  and 5 after 1,500: the buffers that the burst of closing took and gave back to the pool. Their number follows the
  size of the burst, not a number of connections. The pool is Kestrel's, and in .NET 10 it lets idle blocks go over
  time ([Memory management in Kestrel](https://learn.microsoft.com/aspnet/core/fundamentals/servers/kestrel/memory-management)).
  None of this is there after activity (3.2); it is what the closing itself took.
- **The gateway remembers a room's place in the order of its batches for 10 minutes** after the room's last batch
  (`BatchSequencer.Prune`), so that a late batch of an older epoch is still recognised: one room state with its two
  collections, about 320 bytes for each room that had members on the gateway.
- **A player's join window is kept until its minute is over**: about 135 bytes (`PerMinuteLimiter.Sweep`).
- **Tables keep the size they grew to**: MqttWire's table of client ids, the gateway's count of connections per
  player, Kestrel's table of connections and three concurrent dictionaries of the gateway, about 170 bytes for each
  connection that left. They are used again when connections come back.

**Twelve minutes after everyone has gone**, when the pool has had time and both timers have run out
(`idle --churn-wait 720 --gcdump <directory> --gcdump-state 4`, one run, new code):

| | At 3,000 connections | At 12,000 connections |
|---|---:|---:|
| Above the baseline 25 s after everyone has gone, three runs | 4.0 · 3.4 · 3.3 MB | 17.5 · 19.7 · 16.1 MB |
| Above the baseline 720 s after | 2.0 MB | 3.7 MB |
| The first gateway's whole heap, 25 s after and 720 s after | 6.8 MB and 5.9 MB | 15.7 MB and 7.1 MB |
| Blocks of Kestrel's buffer pool on it, 25 s after and 720 s after | 5 and 2 | 932 and 2 |
| Rooms the `BatchSequencer` remembers, players with a join window, 720 s after | 0 | 0 |

**The live managed bytes do come back.** Of the about 164 MB that 12,000 connections cost, 3.7 MB is left, 1.7 MB more
than after 3,000: about 200 bytes for each connection of the peak, which is the tables that keep their size. Kestrel's
pool has let its blocks go, and the gateway has forgotten the rooms and the join windows. When everyone then comes
back, state 2 is 14,001 bytes per connection, where it was 14,060 the first time in that run.

The old code was not measured after 12 minutes.

### 3.4 The inbox at QoS 2

`idle --inbox-qos 2`: every connection receives the 40 events of state 3 through the QoS 2 exchange.

| Live managed bytes per connection | QoS 0, three runs | QoS 2 |
|---|---:|---:|
| 2. Joined | 14,112 · 14,035 · 14,053 | 14,049 |
| 3. Active, then idle | 14,444 · 14,310 · 14,312 | 14,332 |
| Kept after activity (state 3 − state 2) | 331 · 275 · 259 | 283 |

**State 3 at QoS 2 comes back to the same idle figure as at QoS 0**, as section 6 asks: 14,332 bytes is inside the three
runs at QoS 0. All 120,000 and all 480,000 deliveries arrived.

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
| Request to reply p50 (ms) | 16.2 | 4.7 | 11.5 | 1.6 | 27.7 | **1.1** | not worse |
| Request to reply p95 (ms) | 44.8 | 19.9 | 24.9 | 4.5 | 69.7 | **2.7** | not worse |
| Command to event p50 (ms) | 16.2 | 4.8 | 11.4 | 1.6 | 27.6 | **1.2** | not worse |
| Command to event p95 (ms) | 44.7 | 19.7 | 25.0 | 4.5 | 69.7 | **2.9** | not worse |

**Big room** (1,000 members, 5 events per second, 512-byte events, 50 KB snapshots, 30 s), "command to event at every
member":

| Figure | Old (A) | Old (B) | Spread | 10% of old | Allowed | New | |
|---|---:|---:|---:|---:|---:|---:|---|
| Command to event p50 (ms) | 19.3 | 11.6 | 7.7 | 1.9 | 27.0 | **7.1** | not worse |
| Command to event p95 (ms) | 31.3 | 24.0 | 7.3 | 3.1 | 38.6 | **14.5** | not worse |

**The old code against itself moved a lot.** Its small-room runs fall in two groups, a p50 near 5 ms and one near
16 ms: set A is 6.5, 16.2 and 17.0 ms, set B 16.1, 4.6 and 4.7 ms. (The run of 2026-11-15 gave 5.0 ms.) The machine is
a virtual machine with a desktop session on it, and the benchmark does not show which of the two the old gateway
"really" is. It does not matter for the verdict: **each of the six figures that decide, in each of the new code's three runs, is
below the lowest run of either old set.** The new code's three runs agree with each other: p50 1.1,
1.3 and 1.1 ms.

The other figures of many small rooms, medians of three runs:

| Median of three runs | Old, set A | Old, set B | New |
|---|---:|---:|---:|
| Commands completed | 29,820 | 29,898 | 29,954 |
| Commands failed | 0 | 0 | 0 |
| Deliveries missing | 0 | 0 | 0 |
| Connections ended | 0 | 0 | 0 |
| Request to reply p99 (ms) | 84.3 | 59.4 | 5.6 |
| Request to reply max (ms) | 216 | 121 | 27 |
| Command to event p99 (ms) | 88.4 | 61.4 | 5.9 |
| Command to event max (ms) | 238 | 132 | 27 |
| Gateways: CPU (s) | 66.2 | 66.5 | 13.3 |
| Gateways: collections | 736 | 767 | 2 |
| Gateways: collections of generation 2 | 6 | 8 | 0 |
| Gateways: paused (ms) | 820 | 927 | 15 |
| Silo: CPU (s) | 6.8 | 7.2 | 8.8 |
| Setup (s) | 4.8 | 4.8 | 2.6 |
| Gateway memory per connection (KB) | 33.3 | 33.4 | 13.7 |
| Silo memory per room (KB) | 9.5 | 9.5 | 9.5 |

And of the big room:

| Median of three runs | Old, set A | Old, set B | New |
|---|---:|---:|---:|
| Commands sent | 129 | 146 | 146 |
| Commands failed | 0 | 0 | 0 |
| Deliveries missing | 0 | 0 | 0 |
| Connections ended | 0 | 0 | 0 |
| Members joined (s) | 1.0 | 1.1 | 1.2 |
| Presence all delivered, after the last join (s) | 7.9 | 4.9 | 0.0 |
| Request to reply p50 (ms) | 8.5 | 3.0 | 4.6 |
| Request to reply p95 (ms) | 13.6 | 9.1 | 10.1 |
| Request to reply p99 (ms) | 17.5 | 17.8 | 20.2 |
| Request to reply max (ms) | 39 | 19 | 22 |
| Command to event p99 (ms) | 38.9 | 29.5 | 21.9 |
| Command to event max (ms) | 58 | 50 | 24 |
| Gateways, joining: CPU (s) | 54.0 | 35.1 | 6.3 |
| Gateways, joining: collections | 324 | 305 | 12 |
| Gateways, joining: collections of generation 2 | 7 | 4 | 5 |
| Gateways, joining: paused (ms) | 662 | 205 | 83 |
| Gateways, events: CPU (s) | 18.4 | 15.6 | 4.8 |
| Gateways, events: collections | 84 | 59 | 2 |
| Gateways, events: collections of generation 2 | 1 | 1 | 0 |
| Gateways, events: paused (ms) | 118 | 70 | 4 |
| Silo, joining: CPU (s) | 2.5 | 2.6 | 2.3 |
| Silo, events: CPU (s) | 3.0 | 2.7 | 2.2 |
| Gateway memory per connection (KB) | 34.8 | 34.4 | 22.9 |
| Back after the kill (s) | 0.7 | 0.6 | 0.6 |
| Members the event after recovery reached | 1,000 | 1,000 | 1,000 |

What these say:

- **The gateways' CPU time fell to a fifth** in the small rooms (66.2 s to 13.3 s for 30 s of commands), from 54.0 s
  (35.1 s in set B) to 6.3 s while the big room filled, and to less than a third while its events ran (18.4 s and
  15.6 s to 4.8 s).
- **Collections in the gateways almost stopped**: 736 to 2 in the small rooms, with 820 ms of pauses down to 15 ms.
  Bytes allocated are in section 5: the count of these runs is not reliable for the old code.
- **The big room's presence messages no longer lag.** After the last of 1,000 members had joined, the old gateways
  needed 7.9 s (4.9 s in set B) to deliver the about 500,000 presence messages of those joins; the new ones had
  delivered them when the last join returned. The joins themselves took 1.2 s against 1.0 s and 1.1 s.
- **The big room's "request to reply"**, which does not decide: p50 4.6 ms, between the old code's two sets (8.5 and
  3.0 ms); p95 10.1 ms (13.6 and 9.1).
- **Killing a gateway**: all 500 of its members were back on the other one with a fresh snapshot after 0.6 s (0.7 s
  and 0.6 s), in every run of both sides.
- **The silo's CPU time went up in the small rooms**, 6.8 s (7.2 s in set B) to 8.8 s. Section 9.
- **A gateway's memory per connection after the workload** is 13.7 KB against 33.3 KB in the small rooms, in line with
  the idle figures. After the big room it is 22.9 KB against 34.8 KB (one of the three new runs gave 33.2 KB): these
  1,000 connections have each just taken a 50 KB snapshot and about 500 presence messages, and the figure is bytes
  divided by connections, not a slope.

## 5. Bytes allocated

**The runtime's count of allocated bytes cannot be trusted in the runs above, for the old code.** The benchmark's
processes use the server garbage collector, which in .NET 10 changes its number of heaps while it runs ("dynamic
adaptation", DATAS). With it on, `GC.GetTotalAllocatedBytes` did not only go up in the old gateways: read once a
second during a run, the precise count went backwards (3,758 MB, then 3,499 MB), and the count the benchmark reads,
which never goes back, stood still meanwhile. That is where the 0.0 MB in two old big-room runs and the 13,038 MB
beside 17,473 and 17,582 come from. The new gateways' three runs agree within 0.3%.

So the two sides were run once more, three runs each, with dynamic adaptation off
(`DOTNET_GCDynamicAdaptationMode=0`), **for this figure only**. The setting applied to all four processes, the load
generator too, so the latencies of these runs are not comparable with the others and are not used (they are in
section 11). Many small rooms:

| Figure | Old | New |
|---|---|---|
| Commands completed | 29,899 · 29,782 · 29,862 → **29,862** | 29,573 · 29,817 · 29,697 → **29,697** |
| Gateways: allocated (MB) | 17829.9 · 17761.0 · 17809.0 → **17809.0** | 411.7 · 414.7 · 412.4 → **412.4** |
| Silo: allocated (MB) | 1648.2 · 1640.8 · 1644.9 → **1644.9** | 1604.5 · 1619.9 · 1613.6 → **1613.6** |
| Gateways: collections | 305 · 300 · 304 → **304** | 0 · 0 · 0 → **0** |
| Gateways: paused (ms) | 356 · 358 · 396 → **358** | 0 · 0 · 0 → **0** |

Big room:

| Figure | Old | New |
|---|---|---|
| Commands sent | 134 · 128 · 128 → **128** | 129 · 128 · 128 → **128** |
| Gateways, joining: allocated (MB) | 9882.6 · 10210.9 · 9984.8 → **9984.8** | 592.9 · 591.7 · 592.0 → **592.0** |
| Gateways, events: allocated (MB) | 2873.7 · 2745.5 · 2745.8 → **2745.8** | 102.3 · 101.5 · 101.7 → **101.7** |
| Silo, joining: allocated (MB) | 1651.2 · 1652.5 · 1649.3 → **1651.2** | 1647.0 · 1647.0 · 1647.4 → **1647.0** |
| Silo, events: allocated (MB) | 729.6 · 710.2 · 711.4 → **711.4** | 713.3 · 710.3 · 710.7 → **710.7** |
| Gateways, joining: collections | 146 · 150 · 147 → **147** | 5 · 4 · 5 → **5** |
| Gateways, events: collections | 60 · 57 · 57 → **57** | 2 · 1 · 1 → **1** |

- **Many small rooms: 17,809 MB to 412 MB**, about 43 times less: about 610 KB for each command before, about 14 KB
  now.
- **Big room: 9,985 MB to 592 MB while it fills, 2,746 MB to 102 MB while its events run.**
- With the default collector the new code's counts are the same (412.1 MB in the small rooms, 591.0 MB while the big
  room fills), so its count was right there too.
- The silo allocates what it did: 1,645 MB and 1,614 MB in the small rooms.

## 6. At 2 and 4 times the command rate

`run --only small --rate 2` and `--rate 4`, three runs each: 5,000 rooms, one command per room every 2.5 s and every
1.25 s. "Fails" is a failed command, a missing delivery, or a connection that ended.

**2 times** (2,000 commands per second asked for):

| Median of three runs | Old | New |
|---|---:|---:|
| Commands completed | 59,587 | 59,791 |
| Commands per second | 1986 | 1993 |
| Commands failed | 0 | 0 |
| Deliveries missing | 0 | 0 |
| Connections ended | 0 | 0 |
| Request to reply p50 (ms) | 7.6 | 1.8 |
| Request to reply p95 (ms) | 23.8 | 5.7 |
| Request to reply p99 (ms) | 79.8 | 9.9 |
| Request to reply max (ms) | 206 | 42 |
| Command to event p50 (ms) | 7.7 | 2.0 |
| Command to event p95 (ms) | 25.6 | 6.0 |
| Command to event p99 (ms) | 73.8 | 11.3 |
| Command to event max (ms) | 251 | 43 |
| Gateways: CPU (s) | 113.8 | 16.6 |
| Gateways: collections | 1,312 | 7 |
| Gateways: collections of generation 2 | 9 | 1 |
| Gateways: paused (ms) | 1757 | 46 |
| Silo: CPU (s) | 9.2 | 12.5 |

**4 times** (4,000 commands per second asked for):

| Median of three runs | Old | New |
|---|---:|---:|
| Commands completed | 112,542 | 115,321 |
| Commands per second | 3751 | 3844 |
| Commands failed | 0 | 0 |
| Deliveries missing | 0 | 0 |
| Connections ended | 0 | 0 |
| Request to reply p50 (ms) | 18.6 | 16.9 |
| Request to reply p95 (ms) | 260.6 | 52.3 |
| Request to reply p99 (ms) | 1117.7 | 76.8 |
| Request to reply max (ms) | 1960 | 133 |
| Command to event p50 (ms) | 18.4 | 17.3 |
| Command to event p95 (ms) | 237.0 | 52.3 |
| Command to event p99 (ms) | 782.5 | 79.1 |
| Command to event max (ms) | 2344 | 133 |
| Gateways: CPU (s) | 205.1 | 21.8 |
| Gateways: collections | 2,176 | 17 |
| Gateways: collections of generation 2 | 5 | 1 |
| Gateways: paused (ms) | 3160 | 73 |
| Silo: CPU (s) | 12.8 | 16.6 |

- **Neither side fails at either rate.** Every command was answered and every event arrived at both players.
- **At 2 times** the new code's p95 of "request to reply" is 5.7 ms against 23.8 ms, and its worst run (6.5 ms) is below the old code's best
  (21.9 ms). One old run had a p95 of 215.8 ms.
- **At 4 times something is at its limit on both sides**: the p50s are 18.6 and 16.9 ms, where the new code had
  1.8 ms at 2 times. (Both complete a little under 4,000 commands per second, 3,751 and 3,844, because a room sends
  its next command one period after the reply to the last.) The new code's tail stays short (p95 52.3 ms, p99 76.8 ms,
  max 133 ms); the old code's does not (p95 260.6 ms, p99 1,117.7 ms, max 1,960 ms). The new gateways are not what is
  at its limit: they used 21.8 s of CPU time in 30 s, against 205.1 s for the old ones. What is (the silo, or the load
  generator, which runs 10,000 clients on the same ten cores) this benchmark does not show.

## 7. The price of QoS

New code only, reported and not part of success. The big room alone (`run --only big`), three runs each, with every
member's inbox at QoS 0, 1 and 2. The QoS 0 column is the comparison, not section 4's: there the big room runs after
the small rooms in processes that are warm, and here it starts cold (the members take 3.2 s to join instead of 1.2 s).

| Median of three runs | QoS 0 | QoS 1 | QoS 2 |
|---|---:|---:|---:|
| Commands failed | 0 | 0 | 0 |
| Deliveries missing | 0 | 0 | 0 |
| Connections ended | 0 | 0 | 0 |
| Members joined (s) | 3.2 | 3.7 | 4.6 |
| Request to reply p50 (ms) | 9.9 | 10.5 | 10.6 |
| Request to reply p95 (ms) | 16.2 | 17.2 | 17.7 |
| Request to reply p99 (ms) | 18.1 | 19.5 | 22.3 |
| Command to event p50 (ms) | 13.9 | 17.0 | 19.2 |
| Command to event p95 (ms) | 19.3 | 23.7 | 27.5 |
| Command to event p99 (ms) | 22.9 | 26.6 | 30.4 |
| Gateways, events: CPU (s) | 8.6 | 12.7 | 17.5 |
| Gateways, events: allocated (MB) | 101.9 | 102.2 | 101.4 |
| Gateways, joining: CPU (s) | 15.1 | 15.4 | 18.1 |
| Gateways, joining: allocated (MB) | 595.8 | 602.2 | 603.5 |
| Gateway memory per connection (KB) | 26.8 | 33.4 | 34.3 |
| Back after the kill (s) | 0.6 | 0.7 | 0.6 |

- **Every delivery arrived at each QoS**, and no connection ended.
- **QoS 1 adds about 3 ms to "command to event"** (p50 13.9 to 17.0 ms, p95 19.3 to 23.7 ms) **and about half to the
  gateways' CPU time** while the events run (8.6 s to 12.7 s). **QoS 2 adds about 5 ms** (19.2 and 27.5 ms) **and
  doubles the CPU time** (17.5 s). The acknowledgements are the load generator's work too, on the same machine.
- **Allocation does not change** with the QoS: about 102 MB for the events at each.
- **"Request to reply" hardly moves** (p50 9.9, 10.5 and 10.6 ms): the reply to the sender is one message.
- **The gateways hold more per connection after the big room at QoS 1 and 2**: 33.4 KB and 34.3 KB against 26.8 KB,
  measured after the room has filled and before its events. Section 9.

## 8. What waits for one connection

Section 6 asks for the largest number of deliveries and bytes that were waiting for one connection in the big room,
to see whether the defaults (`MaxOutgoingQueue` 1,000 messages, `MaxOutgoingBytes` 1 MiB) are near. MqttWire does not
report how much is waiting, so the benchmark asks the product's own rule: the big room was run with the limits
lowered step by step. A connection that passes a limit is closed, and the benchmark counts the connections that end
and the deliveries that arrive. One run at each limit, new code, QoS 0:

| Limit | Members joined (s) | Deliveries | Command to event p95 (ms) | Connections ended |
|---|---:|---:|---:|---|
| `MaxOutgoingQueue` 500 | 3.1 | 136,000 of 136,000 | 18.1 | 0 |
| `MaxOutgoingQueue` 250 | 3.0 | 131,000 of 131,000 | 19.4 | 0 |
| `MaxOutgoingQueue` 125 | 3.1 | 129,000 of 129,000 | 19.5 | 0 |
| `MaxOutgoingQueue` 62 | 3.4 | 142,000 of 142,000 | 19.2 | 0 |
| `MaxOutgoingQueue` 31 | 3.3 | 135,000 of 135,000 | 19.2 | 0 |
| `MaxOutgoingQueue` 15 | 3.1 | 129,000 of 129,000 | 18.6 | 0 |
| `MaxOutgoingQueue` 7 | 3.1 | 128,000 of 128,000 | 18.6 | 0 |
| `MaxOutgoingQueue` 3 | – | – | – | the run stopped: a member could not join |
| `MaxOutgoingBytes` 524,288 | 3.0 | 129,000 of 129,000 | 19.1 | 0 |
| `MaxOutgoingBytes` 262,144 | 3.1 | 141,000 of 141,000 | 19.4 | 0 |
| `MaxOutgoingBytes` 131,072 | 3.1 | 129,000 of 129,000 | 18.9 | 0 |
| `MaxOutgoingBytes` 98,304 | 3.1 | 129,000 of 129,000 | 19.0 | 0 |
| `MaxOutgoingBytes` 65,536 | – | – | – | the run stopped: a member could not join |

- **Messages: no connection had more than 7 waiting**, where the default allows 1,000: at a limit of 7 none was
  closed. At a limit of 3 a member was closed while the room filled.
- **Bytes: no connection had more than 98,304 waiting**, where the default allows 1,048,576. At 65,536 no member can
  join at all, because the snapshot of this room is one message of about 66,700 bytes: that is the size limit of one
  message, not a backlog.
- **The defaults are far from what this workload needs, and stay as they are.** The largest thing a connection has to
  take here is the snapshot, 6% of the byte limit.

This is with clients that read at once, over loopback. A client that reads slowly is what the limits are for, and no
such client was measured.

## 9. For the owner

1. **The tag of the last commit on MQTTnet.** Done after the measurements: the owner tagged `5fb44b0` as
   `last-mqttnet-gateway`. [ADR 0003](adr/0003-mqttwire.md) says how the "before" side is built from it.
2. **State 4** (3.3): 25 s after everyone has gone the gateways hold about what the old code held, most of it in
   Kestrel's buffer pool; 12 minutes after, all but the size of some tables has come back. Section 8 of the design
   does not say when state 4 is read. If 25 s is meant, this point is not met, by either gateway.
3. **What stays after activity** (3.2) grows with the connections, by about 300 bytes each, a fifth of what the old
   code kept. It is inside the target for state 3.
4. **The silo uses more CPU time with the new gateways** in the small rooms: 6.8 s (7.2 s in set B) to 8.8 s; 9.2 s to
   12.5 s at 2 times the rate; 12.8 s to 16.6 s at 4 times. Its code is the same on both sides, and at 1 and 2 times
   the rate so are its allocations and collections. The gateways and the silo together went from 73.0 s to 22.1 s.
   Why the silo's share rose was not looked into; one possibility is that requests which the old gateways delivered
   late and in groups now arrive one by one.
5. **Memory per connection after the big room is higher at QoS 1 and 2** (section 7): about 7 KB per member. The idle
   workload shows that a connection which has received 40 events at QoS 2 comes back to the QoS 0 figure, so it is
   not there for every connection that ever used QoS 2; what holds it after 1,000 members have each taken a snapshot
   and about 500 presence messages at once was not looked into.
6. **No default was raised** (section 8).
7. **The count of allocated bytes** (section 5) is not usable for the old code under the default collector. The
   benchmark prints it as the runtime gives it; a comparison of allocations needs `DOTNET_GCDynamicAdaptationMode=0`.

## 10. How it was measured

- **Machine:** Microsoft Windows 10.0.26200 (ARM64) in a virtual machine on Apple Silicon, 10 logical cores, 31 GB
  RAM, .NET 10.0.15: the machine of 2026-11-15 and of step 0. The silo, both gateways and the load generator ran on
  it, over loopback. A desktop session was open on it throughout, and it was not otherwise idle.
- **When:** 29 November 2026, 18:43 to 20:57 local time, one run after another, never two at once; nothing was built
  or tested on the machine meanwhile. The order: load (old A, old B, new), 2 times (old, new), 4 times (old, new), QoS
  0, 1, 2, the limits, the allocation runs (old, new), idle (old, new, three times in turn), the floor three times,
  idle at QoS 2, with five rooms, and with heap dumps.
- **One benchmark source for both sides.** The "before" side is a checkout of `5fb44b0` with this branch's
  `bench/GrainWire.Bench` in place of its own. The benchmark names no type of the MQTT server, so the same files build
  against both gateways, and every figure of both sides comes from the same code:

  ```bash
  git worktree add --detach ../grainwire-before last-mqttnet-gateway
  rm -r ../grainwire-before/bench/GrainWire.Bench
  cp -r bench/GrainWire.Bench ../grainwire-before/bench/GrainWire.Bench
  dotnet build ../grainwire-before/bench/GrainWire.Bench -c Release
  dotnet ../grainwire-before/bench/GrainWire.Bench/bin/Release/net10.0/GrainWire.Bench.dll run --runs 3
  ```

  Each report starts with the commit and the MQTT server it measured ("commit 5fb44b0, on MQTTnet 5.2.0.1603";
  "commit 962ae71, on MqttWire 0.1.0-preview.3"). The packages' source on the new side is exactly `962ae71`; this
  branch changes only the benchmark and the docs.
- **The commands**, each on both builds where the table says old and new:
  - `run --runs 3` (twice on the old build: sets A and B)
  - `run --only small --rate 2 --runs 3` and `--rate 4`
  - `run --only big --runs 3`, and with `--inbox-qos 1` and `--inbox-qos 2`
  - `run --only big --max-outgoing-queue <n>` for 500, 250, 125, 62, 31, 15, 7 and 3; `--max-outgoing-bytes <n>` for
    524,288, 262,144, 131,072, 98,304 and 65,536
  - `run --runs 3` with `DOTNET_GCDynamicAdaptationMode=0` in the environment
  - `idle` three times on each build; `floor-run` three times; `idle --inbox-qos 2`; `idle --rooms-per-connection 5`;
    `idle --gcdump <directory>`, and afterwards with `--gcdump-state 3` and `--gcdump-state 4`
- **CPU time, allocation, collections, pauses** are the server processes' own counters (`Environment.CpuUsage`,
  `GC.GetTotalAllocatedBytes`, `GC.CollectionCount`, `GC.GetTotalPauseDuration`), read from a `/counters` endpoint
  before and after a phase; what the phase cost is the difference. `/counters` forces no collection (`/stats`, which
  the memory figures use, does). "Gateways" is the two gateways together.
- **A median** is the middle one of three runs. Latencies are measured by the load generator: "request to reply" from
  publishing a command to its reply, "command to event" from publishing it to the event arriving at a member.
- **Deliveries** are compared with what the commands should have produced, and connections that end without their
  client asking are counted. A run of the big room stops if a member cannot join.
- **Failed commands in the big room, as these runs counted them.** A command counted as failed when its reply had
  come back as a failure by the time the figures were taken, 2 s after the last command; one still without a reply
  then would have been in neither the failures nor the latencies. In every run above all the deliveries of all the
  commands sent arrived, so every command was processed by the room. The review of this change corrected the
  benchmark afterwards: it now waits for every reply, for at most 10 s, counts a command without one as failed, and
  expects deliveries only for the commands the room accepted, as the small rooms always did.
- **Idle** is step 0's method ([its report](step-0-idle-memory.md), section 7): the slope of live managed bytes after
  a full collection, between 3,000 and 12,000 connections, each count in fresh processes; the benchmark waits for free
  outbound ports before each mass connect.
- **The options `--gcdump-state` and `--churn-wait` were added after the runs**, for sections 3.2 and 3.3, and those
  three runs were made with them, on the new code, between 21:00 and 21:34. Without the options the benchmark does
  what it did.

## 11. Every run of the load workloads

Each cell is the three runs in order, then their median. The "allocated" figures are as the benchmark printed them:
under the default collector those of the old gateways are too low, and only those of the last two tables, made with
dynamic adaptation off, are to be compared (section 5).

**Many small rooms:**

| Figure | Old, set A | Old, set B | New |
|---|---|---|---|
| Setup (s) | 7.9 · 4.8 · 4.3 → **4.8** | 4.3 · 7.5 · 4.8 → **4.8** | 2.6 · 2.4 · 2.6 → **2.6** |
| Commands completed | 29,961 · 29,809 · 29,820 → **29,820** | 29,678 · 29,915 · 29,898 → **29,898** | 29,934 · 29,954 · 29,974 → **29,954** |
| Commands per second | 999 · 994 · 994 → **994** | 989 · 997 · 997 → **997** | 998 · 998 · 999 → **998** |
| Commands failed | 0 · 0 · 0 → **0** | 0 · 0 · 0 → **0** | 0 · 0 · 0 → **0** |
| Deliveries missing | 0 · 0 · 0 → **0** | 0 · 0 · 0 → **0** | 0 · 0 · 0 → **0** |
| Connections ended | 0 · 0 · 0 → **0** | 0 · 0 · 0 → **0** | 0 · 0 · 0 → **0** |
| Request to reply p50 (ms) | 6.5 · 16.2 · 17.0 → **16.2** | 16.1 · 4.6 · 4.7 → **4.7** | 1.1 · 1.3 · 1.1 → **1.1** |
| Request to reply p95 (ms) | 33.2 · 44.8 · 48.5 → **44.8** | 45.0 · 19.4 · 19.9 → **19.9** | 2.4 · 4.0 · 2.7 → **2.7** |
| Request to reply p99 (ms) | 141.3 · 61.2 · 84.3 → **84.3** | 65.7 · 47.2 · 59.4 → **59.4** | 4.7 · 8.7 · 5.6 → **5.6** |
| Request to reply max (ms) | 394 · 80 · 216 → **216** | 116 · 121 · 182 → **121** | 23 · 29 · 27 → **27** |
| Command to event p50 (ms) | 6.5 · 16.2 · 17.6 → **16.2** | 16.3 · 4.7 · 4.8 → **4.8** | 1.2 · 1.3 · 1.2 → **1.2** |
| Command to event p95 (ms) | 35.1 · 44.7 · 48.9 → **44.7** | 42.4 · 19.6 · 19.7 → **19.7** | 2.6 · 4.0 · 2.9 → **2.9** |
| Command to event p99 (ms) | 138.0 · 59.0 · 88.4 → **88.4** | 62.1 · 47.6 · 61.4 → **61.4** | 4.7 · 9.2 · 5.9 → **5.9** |
| Command to event max (ms) | 394 · 82 · 238 → **238** | 116 · 132 · 299 → **132** | 24 · 44 · 27 → **27** |
| Gateways: CPU (s) | 75.5 · 66.2 · 63.5 → **66.2** | 66.5 · 65.5 · 69.0 → **66.5** | 13.3 · 15.1 · 12.3 → **13.3** |
| Gateways: allocated (MB) | 13038.5 · 17473.4 · 17581.7 → **17473.4** | 16134.3 · 13304.0 · 17827.9 → **16134.3** | 412.1 · 411.5 · 412.6 → **412.1** |
| Gateways: collections | 830 · 736 · 680 → **736** | 616 · 886 · 767 → **767** | 3 · 2 · 2 → **2** |
| Gateways: collections of generation 2 | 8 · 5 · 6 → **6** | 5 · 8 · 9 → **8** | 0 · 0 · 0 → **0** |
| Gateways: paused (ms) | 1092 · 799 · 820 → **820** | 755 · 927 · 2201 → **927** | 15 · 16 · 12 → **15** |
| Silo: CPU (s) | 9.0 · 6.8 · 5.8 → **6.8** | 6.5 · 7.2 · 7.5 → **7.2** | 8.6 · 10.8 · 8.8 → **8.8** |
| Silo: allocated (MB) | 1651.2 · 1642.4 · 1643.7 → **1643.7** | 1635.0 · 1647.7 · 1646.9 → **1646.9** | 1626.7 · 1627.4 · 1628.5 → **1627.4** |
| Silo: collections | 15 · 17 · 14 → **15** | 16 · 13 · 15 → **15** | 13 · 13 · 16 → **13** |
| Silo: collections of generation 2 | 2 · 3 · 1 → **2** | 2 · 1 · 2 → **2** | 0 · 0 · 2 → **0** |
| Silo: paused (ms) | 53 · 88 · 50 → **53** | 56 · 63 · 58 → **58** | 54 · 70 · 85 → **70** |
| Silo memory per room (KB) | 9.6 · 9.5 · 9.5 → **9.5** | 9.5 · 9.6 · 9.5 → **9.5** | 9.5 · 9.6 · 9.5 → **9.5** |
| Gateway memory per connection (KB) | 33.3 · 33.3 · 33.3 → **33.3** | 33.4 · 33.4 · 33.3 → **33.4** | 13.7 · 13.6 · 13.7 → **13.7** |

**Big room** (after the small rooms, in the same processes):

| Figure | Old, set A | Old, set B | New |
|---|---|---|---|
| Members joined (s) | 1.1 · 1.0 · 1.0 → **1.0** | 1.1 · 1.0 · 1.3 → **1.1** | 1.2 · 1.2 · 1.4 → **1.2** |
| Presence all delivered, after the last join (s) | 10.3 · 7.9 · 4.9 → **7.9** | 4.7 · 5.6 · 4.9 → **4.9** | 0.0 · 0.1 · 0.0 → **0.0** |
| Commands sent | 140 · 129 · 128 → **129** | 131 · 146 · 146 → **146** | 146 · 147 · 146 → **146** |
| Commands failed | 0 · 0 · 0 → **0** | 0 · 0 · 0 → **0** | 0 · 0 · 0 → **0** |
| Deliveries missing | 0 · 0 · 0 → **0** | 0 · 0 · 0 → **0** | 0 · 0 · 0 → **0** |
| Connections ended | 0 · 0 · 0 → **0** | 0 · 0 · 0 → **0** | 0 · 0 · 0 → **0** |
| Request to reply p50 (ms) | 5.6 · 8.5 · 8.5 → **8.5** | 8.8 · 3.0 · 2.9 → **3.0** | 4.7 · 4.0 · 4.6 → **4.6** |
| Request to reply p95 (ms) | 13.2 · 13.6 · 14.6 → **13.6** | 16.4 · 9.1 · 7.5 → **9.1** | 10.7 · 10.1 · 9.3 → **10.1** |
| Request to reply p99 (ms) | 17.5 · 16.9 · 27.3 → **17.5** | 26.8 · 17.8 · 14.7 → **17.8** | 20.2 · 14.8 · 22.5 → **20.2** |
| Request to reply max (ms) | 24 · 98 · 39 → **39** | 33 · 18 · 19 → **19** | 22 · 15 · 25 → **22** |
| Command to event p50 (ms) | 16.7 · 19.3 · 19.5 → **19.3** | 19.9 · 11.6 · 11.4 → **11.6** | 8.2 · 6.7 · 7.1 → **7.1** |
| Command to event p95 (ms) | 32.2 · 31.0 · 31.3 → **31.3** | 32.3 · 24.0 · 23.1 → **24.0** | 14.6 · 12.9 · 14.5 → **14.5** |
| Command to event p99 (ms) | 38.9 · 37.2 · 39.0 → **38.9** | 38.0 · 29.5 · 28.1 → **29.5** | 21.9 · 16.7 · 25.9 → **21.9** |
| Command to event max (ms) | 57 · 115 · 58 → **58** | 50 · 80 · 38 → **50** | 24 · 22 · 32 → **24** |
| Gateways, events: CPU (s) | 20.3 · 17.7 · 18.4 → **18.4** | 19.3 · 15.5 · 15.6 → **15.6** | 5.5 · 4.7 · 4.8 → **4.8** |
| Gateways, events: allocated (MB) | 3117.6 · 0.0 · 2745.9 → **2745.9** | 1405.1 · 0.0 · 3135.1 → **1405.1** | 115.4 · 116.2 · 115.4 → **115.4** |
| Gateways, events: collections | 88 · 84 · 32 → **84** | 53 · 98 · 59 → **59** | 2 · 2 · 2 → **2** |
| Gateways, events: collections of generation 2 | 1 · 2 · 0 → **1** | 1 · 2 · 0 → **1** | 0 · 0 · 0 → **0** |
| Gateways, events: paused (ms) | 146 · 118 · 35 → **118** | 70 · 124 · 63 → **70** | 4 · 2 · 12 → **4** |
| Silo, events: CPU (s) | 2.5 · 3.0 · 3.4 → **3.0** | 3.4 · 2.7 · 2.4 → **2.7** | 3.4 · 2.1 · 2.2 → **2.2** |
| Silo, events: allocated (MB) | 748.0 · 713.7 · 711.4 → **713.7** | 720.6 · 768.9 · 769.3 → **768.9** | 769.2 · 453.0 · 769.5 → **769.2** |
| Silo, events: collections | 21 · 14 · 18 → **18** | 20 · 16 · 22 → **20** | 20 · 21 · 19 → **20** |
| Silo, events: collections of generation 2 | 3 · 3 · 4 → **3** | 4 · 4 · 4 → **4** | 4 · 5 · 4 → **4** |
| Silo, events: paused (ms) | 44 · 38 · 45 → **44** | 41 · 40 · 35 → **40** | 83 · 40 · 60 → **60** |
| Gateways, joining: CPU (s) | 64.7 · 54.0 · 36.0 → **54.0** | 35.1 · 33.5 · 35.4 → **35.1** | 5.1 · 6.3 · 6.7 → **6.3** |
| Gateways, joining: allocated (MB) | 9277.1 · 0.0 · 5597.8 → **5597.8** | 5522.3 · 6503.4 · 8693.7 → **6503.4** | 591.0 · 590.1 · 591.9 → **591.0** |
| Gateways, joining: collections | 324 · 358 · 324 → **324** | 276 · 334 · 305 → **305** | 10 · 13 · 12 → **12** |
| Gateways, joining: collections of generation 2 | 8 · 7 · 5 → **7** | 4 · 4 · 3 → **4** | 4 · 5 · 5 → **5** |
| Gateways, joining: paused (ms) | 1620 · 662 · 193 → **662** | 205 · 419 · 193 → **205** | 82 · 83 · 110 → **83** |
| Silo, joining: CPU (s) | 2.7 · 2.3 · 2.5 → **2.5** | 2.5 · 2.6 · 2.8 → **2.6** | 2.5 · 2.3 · 2.3 → **2.3** |
| Silo, joining: allocated (MB) | 1653.0 · 1651.7 · 1650.4 → **1651.7** | 1649.6 · 1649.3 · 1649.5 → **1649.5** | 1646.6 · 1647.1 · 1647.1 → **1647.1** |
| Silo, joining: collections | 32 · 30 · 31 → **31** | 35 · 31 · 32 → **32** | 33 · 32 · 30 → **32** |
| Silo, joining: collections of generation 2 | 10 · 10 · 11 → **10** | 12 · 9 · 10 → **10** | 10 · 12 · 11 → **11** |
| Silo, joining: paused (ms) | 62 · 51 · 56 → **56** | 64 · 43 · 74 → **64** | 55 · 69 · 86 → **69** |
| Silo memory for the room (MB) | 5.7 · 5.7 · 5.9 → **5.7** | 5.3 · 5.1 · 4.8 → **5.1** | 5.6 · 6.0 · 6.2 → **6.0** |
| Gateway memory per connection (KB) | 40.7 · 33.8 · 34.8 → **34.8** | 37.1 · 34.4 · 33.2 → **34.4** | 22.9 · 21.9 · 33.2 → **22.9** |
| Members back after the kill | 500 · 500 · 500 → **500** | 500 · 500 · 500 → **500** | 500 · 500 · 500 → **500** |
| Back after the kill (s) | 0.6 · 0.8 · 0.7 → **0.7** | 0.6 · 0.6 · 0.7 → **0.6** | 0.6 · 0.6 · 0.7 → **0.6** |
| Members the event after recovery reached | 1,000 · 1,000 · 1,000 → **1,000** | 1,000 · 1,000 · 1,000 → **1,000** | 1,000 · 1,000 · 1,000 → **1,000** |

**Many small rooms at 2 times the rate:**

| Figure | Old | New |
|---|---|---|
| Commands completed | 59,678 · 59,587 · 58,713 → **59,587** | 59,791 · 59,807 · 59,705 → **59,791** |
| Commands per second | 1989 · 1986 · 1957 → **1986** | 1993 · 1994 · 1990 → **1993** |
| Commands failed | 0 · 0 · 0 → **0** | 0 · 0 · 0 → **0** |
| Deliveries missing | 0 · 0 · 0 → **0** | 0 · 0 · 0 → **0** |
| Connections ended | 0 · 0 · 0 → **0** | 0 · 0 · 0 → **0** |
| Request to reply p50 (ms) | 7.3 · 7.6 · 13.0 → **7.6** | 2.2 · 1.7 · 1.8 → **1.8** |
| Request to reply p95 (ms) | 21.9 · 23.8 · 215.8 → **23.8** | 6.5 · 5.3 · 5.7 → **5.7** |
| Request to reply p99 (ms) | 36.3 · 79.8 · 491.5 → **79.8** | 13.4 · 9.9 · 9.8 → **9.9** |
| Request to reply max (ms) | 99 · 206 · 786 → **206** | 66 · 34 · 42 → **42** |
| Command to event p50 (ms) | 7.4 · 7.7 · 12.8 → **7.7** | 2.4 · 1.8 · 2.0 → **2.0** |
| Command to event p95 (ms) | 22.4 · 25.6 · 164.8 → **25.6** | 6.7 · 5.7 · 6.0 → **6.0** |
| Command to event p99 (ms) | 38.1 · 73.8 · 387.3 → **73.8** | 14.0 · 10.1 · 11.3 → **11.3** |
| Command to event max (ms) | 103 · 251 · 786 → **251** | 75 · 34 · 43 → **43** |
| Gateways: CPU (s) | 113.4 · 118.3 · 113.8 → **113.8** | 16.3 · 16.6 · 17.8 → **16.6** |
| Gateways: allocated (MB) | 33337.9 · 31109.4 · 34841.4 → **33337.9** | 720.9 · 720.0 · 720.2 → **720.2** |
| Gateways: collections | 1,311 · 1,475 · 1,312 → **1,312** | 7 · 7 · 6 → **7** |
| Gateways: collections of generation 2 | 8 · 11 · 9 → **9** | 1 · 1 · 0 → **1** |
| Gateways: paused (ms) | 1757 · 1607 · 5697 → **1757** | 46 · 32 · 56 → **46** |
| Silo: CPU (s) | 9.5 · 9.0 · 9.2 → **9.2** | 11.3 · 12.5 · 13.4 → **12.5** |
| Silo: allocated (MB) | 3323.2 · 3890.6 · 3200.8 → **3323.2** | 3020.0 · 3316.3 · 3898.8 → **3316.3** |
| Silo: collections | 38 · 36 · 38 → **38** | 35 · 37 · 33 → **35** |
| Silo: collections of generation 2 | 6 · 4 · 6 → **6** | 3 · 5 · 3 → **3** |
| Silo: paused (ms) | 157 · 105 · 234 → **157** | 136 · 123 · 139 → **136** |

**Many small rooms at 4 times the rate:**

| Figure | Old | New |
|---|---|---|
| Commands completed | 112,138 · 112,542 · 112,980 → **112,542** | 114,820 · 115,951 · 115,321 → **115,321** |
| Commands per second | 3738 · 3751 · 3766 → **3751** | 3827 · 3865 · 3844 → **3844** |
| Commands failed | 0 · 0 · 0 → **0** | 0 · 0 · 0 → **0** |
| Deliveries missing | 0 · 0 · 0 → **0** | 0 · 0 · 0 → **0** |
| Connections ended | 0 · 0 · 0 → **0** | 0 · 0 · 0 → **0** |
| Request to reply p50 (ms) | 24.5 · 17.0 · 18.6 → **18.6** | 17.8 · 16.9 · 14.3 → **16.9** |
| Request to reply p95 (ms) | 260.6 · 404.4 · 245.1 → **260.6** | 52.3 · 60.0 · 37.4 → **52.3** |
| Request to reply p99 (ms) | 966.7 · 1240.3 · 1117.7 → **1117.7** | 76.8 · 81.7 · 53.6 → **76.8** |
| Request to reply max (ms) | 1281 · 1960 · 2328 → **1960** | 133 · 170 · 130 → **133** |
| Command to event p50 (ms) | 24.1 · 16.9 · 18.4 → **18.4** | 18.7 · 17.3 · 14.5 → **17.3** |
| Command to event p95 (ms) | 237.0 · 266.7 · 227.9 → **237.0** | 52.3 · 57.1 · 37.6 → **52.3** |
| Command to event p99 (ms) | 760.7 · 1108.1 · 782.5 → **782.5** | 79.9 · 79.1 · 52.9 → **79.1** |
| Command to event max (ms) | 1276 · 2344 · 2386 → **2344** | 133 · 171 · 130 → **133** |
| Gateways: CPU (s) | 205.1 · 203.8 · 212.4 → **205.1** | 21.8 · 21.2 · 22.0 → **21.8** |
| Gateways: allocated (MB) | 66462.1 · 66690.8 · 66951.0 → **66690.8** | 1308.8 · 1321.3 · 1308.1 → **1308.8** |
| Gateways: collections | 2,176 · 1,857 · 2,269 → **2,176** | 12 · 17 · 17 → **17** |
| Gateways: collections of generation 2 | 5 · 5 · 6 → **5** | 0 · 1 · 1 → **1** |
| Gateways: paused (ms) | 4043 · 2898 · 3160 → **3160** | 73 · 123 · 57 → **73** |
| Silo: CPU (s) | 12.3 · 13.7 · 12.8 → **12.8** | 16.5 · 16.6 · 17.3 → **16.6** |
| Silo: allocated (MB) | 7332.9 · 8824.3 · 7979.3 → **7979.3** | 8762.6 · 9482.6 · 9430.9 → **9430.9** |
| Silo: collections | 82 · 80 · 83 → **82** | 84 · 83 · 82 → **83** |
| Silo: collections of generation 2 | 10 · 8 · 11 → **10** | 11 · 10 · 10 → **10** |
| Silo: paused (ms) | 334 · 359 · 344 → **344** | 403 · 277 · 300 → **300** |

**The big room alone, by the QoS of the inboxes (new code):**

| Figure | QoS 0 | QoS 1 | QoS 2 |
|---|---|---|---|
| Members joined (s) | 3.2 · 3.2 · 3.3 → **3.2** | 3.8 · 3.4 · 3.7 → **3.7** | 4.8 · 4.6 · 4.5 → **4.6** |
| Presence all delivered, after the last join (s) | 0.0 · 0.2 · 0.1 → **0.1** | 0.0 · 0.2 · 0.1 → **0.1** | 0.1 · 0.1 · 0.2 → **0.1** |
| Commands sent | 130 · 128 · 130 → **130** | 130 · 132 · 130 → **130** | 129 · 127 · 137 → **129** |
| Commands failed | 0 · 0 · 0 → **0** | 0 · 0 · 0 → **0** | 0 · 0 · 0 → **0** |
| Deliveries missing | 0 · 0 · 0 → **0** | 0 · 0 · 0 → **0** | 0 · 0 · 0 → **0** |
| Connections ended | 0 · 0 · 0 → **0** | 0 · 0 · 0 → **0** | 0 · 0 · 0 → **0** |
| Request to reply p50 (ms) | 10.5 · 9.8 · 9.9 → **9.9** | 10.5 · 10.5 · 10.2 → **10.5** | 11.2 · 10.3 · 10.6 → **10.6** |
| Request to reply p95 (ms) | 17.0 · 15.4 · 16.2 → **16.2** | 18.4 · 16.3 · 17.2 → **17.2** | 21.6 · 17.1 · 17.7 → **17.7** |
| Request to reply p99 (ms) | 18.1 · 17.1 · 19.3 → **18.1** | 22.1 · 19.3 · 19.5 → **19.5** | 25.5 · 22.3 · 21.5 → **22.3** |
| Request to reply max (ms) | 20 · 20 · 20 → **20** | 22 · 23 · 22 → **22** | 27 · 23 · 22 → **23** |
| Command to event p50 (ms) | 14.3 · 13.9 · 13.8 → **13.9** | 18.0 · 17.0 · 17.0 → **17.0** | 19.7 · 19.2 · 19.0 → **19.2** |
| Command to event p95 (ms) | 19.8 · 18.4 · 19.3 → **19.3** | 26.1 · 23.7 · 23.7 → **23.7** | 27.5 · 27.8 · 26.9 → **27.5** |
| Command to event p99 (ms) | 22.9 · 23.7 · 21.6 → **22.9** | 29.2 · 26.6 · 26.2 → **26.6** | 30.4 · 31.3 · 30.4 → **30.4** |
| Command to event max (ms) | 26 · 122 · 24 → **26** | 35 · 31 · 30 → **31** | 34 · 35 · 36 → **35** |
| Gateways, events: CPU (s) | 7.9 · 9.8 · 8.6 → **8.6** | 13.0 · 12.7 · 11.1 → **12.7** | 17.0 · 18.0 · 17.5 → **17.5** |
| Gateways, events: allocated (MB) | 101.9 · 100.4 · 101.9 → **101.9** | 102.2 · 103.7 · 102.0 → **102.2** | 101.4 · 99.8 · 107.5 → **101.4** |
| Gateways, events: collections | 2 · 3 · 4 → **3** | 2 · 2 · 2 → **2** | 2 · 3 · 3 → **3** |
| Gateways, events: collections of generation 2 | 0 · 1 · 1 → **1** | 0 · 0 · 0 → **0** | 0 · 1 · 1 → **1** |
| Gateways, events: paused (ms) | 5 · 7 · 13 → **7** | 5 · 6 · 9 → **6** | 6 · 11 · 6 → **6** |
| Silo, events: CPU (s) | 2.7 · 2.2 · 2.1 → **2.2** | 2.6 · 2.1 · 2.2 → **2.2** | 2.4 · 2.3 · 1.8 → **2.3** |
| Silo, events: allocated (MB) | 366.4 · 360.1 · 331.8 → **360.1** | 366.4 · 372.8 · 366.4 → **366.4** | 363.3 · 356.9 · 388.8 → **363.3** |
| Silo, events: collections | 12 · 12 · 12 → **12** | 12 · 13 · 13 → **13** | 12 · 12 · 12 → **12** |
| Silo, events: collections of generation 2 | 4 · 4 · 4 → **4** | 4 · 4 · 4 → **4** | 4 · 4 · 4 → **4** |
| Silo, events: paused (ms) | 21 · 23 · 31 → **23** | 30 · 29 · 24 → **29** | 23 · 22 · 25 → **23** |
| Gateways, joining: CPU (s) | 13.1 · 15.1 · 15.2 → **15.1** | 14.2 · 15.4 · 17.7 → **15.4** | 16.7 · 18.1 · 18.3 → **18.1** |
| Gateways, joining: allocated (MB) | 595.9 · 595.8 · 595.5 → **595.8** | 604.1 · 602.2 · 601.8 → **602.2** | 601.9 · 603.7 · 603.5 → **603.5** |
| Gateways, joining: collections | 27 · 31 · 33 → **31** | 32 · 30 · 40 → **32** | 35 · 29 · 32 → **32** |
| Gateways, joining: collections of generation 2 | 15 · 19 · 19 → **19** | 20 · 17 · 25 → **20** | 19 · 18 · 18 → **18** |
| Gateways, joining: paused (ms) | 60 · 57 · 63 → **60** | 99 · 67 · 108 → **99** | 207 · 74 · 156 → **156** |
| Silo, joining: CPU (s) | 6.4 · 6.7 · 6.9 → **6.7** | 6.1 · 6.1 · 6.0 → **6.1** | 5.4 · 5.8 · 5.8 → **5.8** |
| Silo, joining: allocated (MB) | 1647.4 · 1646.6 · 1646.7 → **1646.7** | 1647.8 · 1647.9 · 1647.5 → **1647.8** | 1648.1 · 1647.8 · 1648.8 → **1648.1** |
| Silo, joining: collections | 60 · 60 · 62 → **60** | 56 · 57 · 61 → **57** | 53 · 55 · 60 → **55** |
| Silo, joining: collections of generation 2 | 21 · 21 · 22 → **21** | 20 · 20 · 22 → **20** | 18 · 19 · 22 → **19** |
| Silo, joining: paused (ms) | 83 · 75 · 71 → **75** | 112 · 105 · 102 → **105** | 126 · 109 · 139 → **126** |
| Silo memory for the room (MB) | 5.9 · 5.0 · 5.1 → **5.1** | 6.1 · 6.4 · 5.9 → **6.1** | 6.6 · 6.5 · 5.4 → **6.5** |
| Gateway memory per connection (KB) | 27.1 · 26.8 · 26.6 → **26.8** | 34.9 · 33.4 · 32.5 → **33.4** | 32.8 · 34.6 · 34.3 → **34.3** |
| Members back after the kill | 500 · 500 · 500 → **500** | 500 · 500 · 500 → **500** | 500 · 500 · 500 → **500** |
| Back after the kill (s) | 0.6 · 0.6 · 0.6 → **0.6** | 0.7 · 0.7 · 0.7 → **0.7** | 0.6 · 0.7 · 0.6 → **0.6** |
| Members the event after recovery reached | 1,000 · 1,000 · 1,000 → **1,000** | 1,000 · 1,000 · 1,000 → **1,000** | 1,000 · 1,000 · 1,000 → **1,000** |

**Many small rooms with dynamic adaptation off** (for the bytes allocated; section 5):

| Figure | Old | New |
|---|---|---|
| Setup (s) | 4.4 · 3.8 · 3.7 → **3.8** | 2.0 · 1.9 · 2.0 → **2.0** |
| Commands completed | 29,899 · 29,782 · 29,862 → **29,862** | 29,573 · 29,817 · 29,697 → **29,697** |
| Commands per second | 997 · 993 · 995 → **995** | 986 · 994 · 990 → **990** |
| Commands failed | 0 · 0 · 0 → **0** | 0 · 0 · 0 → **0** |
| Deliveries missing | 0 · 0 · 0 → **0** | 0 · 0 · 0 → **0** |
| Connections ended | 0 · 0 · 0 → **0** | 0 · 0 · 0 → **0** |
| Request to reply p50 (ms) | 15.4 · 16.3 · 17.5 → **16.3** | 5.0 · 4.6 · 4.9 → **4.9** |
| Request to reply p95 (ms) | 40.4 · 43.4 · 51.7 → **43.4** | 11.6 · 10.7 · 10.9 → **10.9** |
| Request to reply p99 (ms) | 62.2 · 67.9 · 65.4 → **65.4** | 14.5 · 14.0 · 15.5 → **14.5** |
| Request to reply max (ms) | 100 · 295 · 83 → **100** | 24 · 35 · 80 → **35** |
| Command to event p50 (ms) | 15.9 · 17.1 · 17.8 → **17.1** | 5.3 · 4.9 · 5.2 → **5.2** |
| Command to event p95 (ms) | 40.1 · 43.4 · 48.3 → **43.4** | 12.1 · 11.2 · 11.4 → **11.4** |
| Command to event p99 (ms) | 59.8 · 65.5 · 63.4 → **63.4** | 14.9 · 14.9 · 15.8 → **14.9** |
| Command to event max (ms) | 78 · 293 · 78 → **78** | 24 · 35 · 80 → **35** |
| Gateways: CPU (s) | 64.7 · 64.0 · 58.3 → **64.0** | 11.3 · 12.1 · 11.8 → **11.8** |
| Gateways: allocated (MB) | 17829.9 · 17761.0 · 17809.0 → **17809.0** | 411.7 · 414.7 · 412.4 → **412.4** |
| Gateways: collections | 305 · 300 · 304 → **304** | 0 · 0 · 0 → **0** |
| Gateways: collections of generation 2 | 0 · 0 · 0 → **0** | 0 · 0 · 0 → **0** |
| Gateways: paused (ms) | 356 · 358 · 396 → **358** | 0 · 0 · 0 → **0** |
| Silo: CPU (s) | 5.6 · 5.1 · 6.3 → **5.6** | 6.9 · 8.4 · 8.1 → **8.1** |
| Silo: allocated (MB) | 1648.2 · 1640.8 · 1644.9 → **1644.9** | 1604.5 · 1619.9 · 1613.6 → **1613.6** |
| Silo: collections | 3 · 4 · 3 → **3** | 3 · 3 · 3 → **3** |
| Silo: collections of generation 2 | 0 · 0 · 0 → **0** | 0 · 0 · 0 → **0** |
| Silo: paused (ms) | 18 · 19 · 13 → **18** | 16 · 16 · 25 → **16** |
| Silo memory per room (KB) | 9.6 · 9.5 · 9.6 → **9.6** | 9.6 · 9.6 · 9.5 → **9.6** |
| Gateway memory per connection (KB) | 33.4 · 33.4 · 33.3 → **33.4** | 13.7 · 13.7 · 13.7 → **13.7** |

**Big room with dynamic adaptation off:**

| Figure | Old | New |
|---|---|---|
| Members joined (s) | 1.1 · 0.8 · 0.9 → **0.9** | 1.2 · 1.1 · 1.1 → **1.1** |
| Presence all delivered, after the last join (s) | 8.0 · 6.8 · 4.9 → **6.8** | 0.0 · 0.0 · 0.1 → **0.0** |
| Commands sent | 134 · 128 · 128 → **128** | 129 · 128 · 128 → **128** |
| Commands failed | 0 · 0 · 0 → **0** | 0 · 0 · 0 → **0** |
| Deliveries missing | 0 · 0 · 0 → **0** | 0 · 0 · 0 → **0** |
| Connections ended | 0 · 0 · 0 → **0** | 0 · 0 · 0 → **0** |
| Request to reply p50 (ms) | 7.8 · 7.5 · 7.8 → **7.8** | 9.4 · 9.6 · 9.2 → **9.4** |
| Request to reply p95 (ms) | 11.5 · 11.6 · 12.7 → **11.6** | 16.1 · 15.4 · 15.4 → **15.4** |
| Request to reply p99 (ms) | 13.7 · 13.8 · 16.6 → **13.8** | 20.5 · 18.7 · 18.2 → **18.7** |
| Request to reply max (ms) | 17 · 22 · 21 → **21** | 25 · 20 · 19 → **20** |
| Command to event p50 (ms) | 18.3 · 17.7 · 18.6 → **18.3** | 12.9 · 13.0 · 13.3 → **13.0** |
| Command to event p95 (ms) | 29.5 · 28.7 · 30.4 → **29.5** | 18.7 · 18.3 · 17.8 → **18.3** |
| Command to event p99 (ms) | 32.8 · 31.9 · 36.0 → **32.8** | 23.7 · 21.4 · 20.2 → **21.4** |
| Command to event max (ms) | 41 · 36 · 48 → **41** | 27 · 23 · 23 → **23** |
| Gateways, events: CPU (s) | 18.4 · 16.8 · 16.4 → **16.8** | 7.7 · 9.4 · 8.9 → **8.9** |
| Gateways, events: allocated (MB) | 2873.7 · 2745.5 · 2745.8 → **2745.8** | 102.3 · 101.5 · 101.7 → **101.7** |
| Gateways, events: collections | 60 · 57 · 57 → **57** | 2 · 1 · 1 → **1** |
| Gateways, events: collections of generation 2 | 0 · 0 · 0 → **0** | 0 · 0 · 0 → **0** |
| Gateways, events: paused (ms) | 48 · 47 · 43 → **47** | 2 · 1 · 1 → **1** |
| Silo, events: CPU (s) | 2.4 · 2.5 · 2.8 → **2.5** | 2.9 · 2.4 · 2.2 → **2.4** |
| Silo, events: allocated (MB) | 729.6 · 710.2 · 711.4 → **711.4** | 713.3 · 710.3 · 710.7 → **710.7** |
| Silo, events: collections | 13 · 13 · 10 → **13** | 13 · 10 · 4 → **10** |
| Silo, events: collections of generation 2 | 1 · 1 · 1 → **1** | 1 · 1 · 1 → **1** |
| Silo, events: paused (ms) | 25 · 24 · 22 → **24** | 35 · 35 · 10 → **35** |
| Gateways, joining: CPU (s) | 44.9 · 42.8 · 34.9 → **42.8** | 6.2 · 6.1 · 5.8 → **6.1** |
| Gateways, joining: allocated (MB) | 9882.6 · 10210.9 · 9984.8 → **9984.8** | 592.9 · 591.7 · 592.0 → **592.0** |
| Gateways, joining: collections | 146 · 150 · 147 → **147** | 5 · 4 · 5 → **5** |
| Gateways, joining: collections of generation 2 | 0 · 1 · 1 → **1** | 3 · 2 · 3 → **3** |
| Gateways, joining: paused (ms) | 90 · 125 · 96 → **96** | 79 · 38 · 75 → **75** |
| Silo, joining: CPU (s) | 2.1 · 1.8 · 2.0 → **2.0** | 2.0 · 2.0 · 1.9 → **2.0** |
| Silo, joining: allocated (MB) | 1651.2 · 1652.5 · 1649.3 → **1651.2** | 1647.0 · 1647.0 · 1647.4 → **1647.0** |
| Silo, joining: collections | 10 · 11 · 10 → **10** | 10 · 10 · 7 → **10** |
| Silo, joining: collections of generation 2 | 6 · 5 · 5 → **5** | 5 · 6 · 6 → **6** |
| Silo, joining: paused (ms) | 100 · 35 · 21 → **35** | 40 · 45 · 62 → **45** |
| Silo memory for the room (MB) | 5.4 · 7.3 · 5.6 → **5.6** | 5.5 · 5.4 · 6.2 → **5.5** |
| Gateway memory per connection (KB) | 31.4 · 31.9 · 33.1 → **31.9** | 24.7 · 23.4 · 23.8 → **23.8** |
| Members back after the kill | 500 · 500 · 500 → **500** | 500 · 500 · 500 → **500** |
| Back after the kill (s) | 0.6 · 0.6 · 0.7 → **0.6** | 0.6 · 0.7 · 0.6 → **0.6** |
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
- Kept after activity, in all: 5.0 MB and 18.7 MB. Buffers that a pool keeps after the activity are part of this; they must not grow with the connections.
- After churn (state 4), live managed bytes above the baseline: 4.0 MB and 14.5 MB
- Silo, per room in state 2: 9,563 bytes
- State 3 deliveries that never arrived (at most 0.1% in all and half of any client's are tolerated): 0 of 120,000 and 0 of 480,000; seen by the clients as gaps in the sequence numbers, which a real client repairs with a sync: 0 and 0

**Old, run 2:**

| State | Live managed bytes per connection | Fixed (MB) | Working set per connection |
|---|---|---|---|
| 1. Connected and subscribed | 31,903 | 9.8 | 39,760 |
| 2. Joined | 34,084 | 10.8 | 33,224 |
| 3. Active, then idle | 35,671 | 11.1 | 46,059 |
| 2 again, after churn | 34,337 | 11.5 | 33,541 |

- Kept after activity, per connection (state 3 − state 2): 1,587 bytes
- Kept after activity, in all: 4.9 MB and 18.5 MB. Buffers that a pool keeps after the activity are part of this; they must not grow with the connections.
- After churn (state 4), live managed bytes above the baseline: 3.9 MB and 12.7 MB
- Silo, per room in state 2: 9,534 bytes
- State 3 deliveries that never arrived (at most 0.1% in all and half of any client's are tolerated): 0 of 120,000 and 0 of 480,000; seen by the clients as gaps in the sequence numbers, which a real client repairs with a sync: 0 and 0

**Old, run 3:**

| State | Live managed bytes per connection | Fixed (MB) | Working set per connection |
|---|---|---|---|
| 1. Connected and subscribed | 31,957 | 9.7 | 43,621 |
| 2. Joined | 34,101 | 10.8 | 35,335 |
| 3. Active, then idle | 35,557 | 11.6 | 42,519 |
| 2 again, after churn | 34,336 | 11.8 | 27,724 |

- Kept after activity, per connection (state 3 − state 2): 1,456 bytes
- Kept after activity, in all: 4.9 MB and 17.4 MB. Buffers that a pool keeps after the activity are part of this; they must not grow with the connections.
- After churn (state 4), live managed bytes above the baseline: 4.1 MB and 15.3 MB
- Silo, per room in state 2: 9,540 bytes
- State 3 deliveries that never arrived (at most 0.1% in all and half of any client's are tolerated): 0 of 120,000 and 0 of 480,000; seen by the clients as gaps in the sequence numbers, which a real client repairs with a sync: 0 and 0

**New, run 1:**

| State | Live managed bytes per connection | Fixed (MB) | Working set per connection |
|---|---|---|---|
| 1. Connected and subscribed | 13,035 | 8.7 | 17,024 |
| 2. Joined | 14,112 | 9.6 | 22,386 |
| 3. Active, then idle | 14,444 | 10.0 | 13,236 |
| 2 again, after churn | 14,615 | 9.1 | 21,744 |

- Kept after activity, per connection (state 3 − state 2): 331 bytes
- Kept after activity, in all: 1.3 MB and 4.2 MB. Buffers that a pool keeps after the activity are part of this; they must not grow with the connections.
- After churn (state 4), live managed bytes above the baseline: 4.0 MB and 17.5 MB
- Silo, per room in state 2: 9,554 bytes
- State 3 deliveries that never arrived (at most 0.1% in all and half of any client's are tolerated): 0 of 120,000 and 0 of 480,000; seen by the clients as gaps in the sequence numbers, which a real client repairs with a sync: 0 and 0

**New, run 2:**

| State | Live managed bytes per connection | Fixed (MB) | Working set per connection |
|---|---|---|---|
| 1. Connected and subscribed | 13,024 | 8.8 | 16,442 |
| 2. Joined | 14,035 | 10.1 | 23,787 |
| 3. Active, then idle | 14,310 | 10.6 | 13,345 |
| 2 again, after churn | 14,687 | 8.9 | 18,974 |

- Kept after activity, per connection (state 3 − state 2): 275 bytes
- Kept after activity, in all: 1.3 MB and 3.6 MB. Buffers that a pool keeps after the activity are part of this; they must not grow with the connections.
- After churn (state 4), live managed bytes above the baseline: 3.4 MB and 19.7 MB
- Silo, per room in state 2: 9,561 bytes
- State 3 deliveries that never arrived (at most 0.1% in all and half of any client's are tolerated): 0 of 120,000 and 0 of 480,000; seen by the clients as gaps in the sequence numbers, which a real client repairs with a sync: 0 and 0

**New, run 3:**

| State | Live managed bytes per connection | Fixed (MB) | Working set per connection |
|---|---|---|---|
| 1. Connected and subscribed | 13,033 | 8.7 | 17,148 |
| 2. Joined | 14,053 | 9.9 | 24,841 |
| 3. Active, then idle | 14,312 | 10.5 | 13,092 |
| 2 again, after churn | 14,480 | 9.4 | 26,319 |

- Kept after activity, per connection (state 3 − state 2): 259 bytes
- Kept after activity, in all: 1.4 MB and 3.6 MB. Buffers that a pool keeps after the activity are part of this; they must not grow with the connections.
- After churn (state 4), live managed bytes above the baseline: 3.3 MB and 16.1 MB
- Silo, per room in state 2: 9,572 bytes
- State 3 deliveries that never arrived (at most 0.1% in all and half of any client's are tolerated): 0 of 120,000 and 0 of 480,000; seen by the clients as gaps in the sequence numbers, which a real client repairs with a sync: 0 and 0

**New, inbox at QoS 2:**

| State | Live managed bytes per connection | Fixed (MB) | Working set per connection |
|---|---|---|---|
| 1. Connected and subscribed | 13,033 | 8.7 | 16,363 |
| 2. Joined | 14,049 | 10.2 | 25,078 |
| 3. Active, then idle | 14,332 | 11.1 | 13,954 |
| 2 again, after churn | 14,389 | 10.7 | 17,999 |

- Kept after activity, per connection (state 3 − state 2): 283 bytes
- Kept after activity, in all: 1.7 MB and 4.1 MB. Buffers that a pool keeps after the activity are part of this; they must not grow with the connections.
- After churn (state 4), live managed bytes above the baseline: 4.0 MB and 15.3 MB
- Silo, per room in state 2: 9,510 bytes
- State 3 deliveries that never arrived (at most 0.1% in all and half of any client's are tolerated): 0 of 120,000 and 0 of 480,000; seen by the clients as gaps in the sequence numbers, which a real client repairs with a sync: 0 and 0

**New, five rooms per connection:**

| State | Live managed bytes per connection | Fixed (MB) | Working set per connection |
|---|---|---|---|
| 1. Connected and subscribed | 13,032 | 8.6 | 17,844 |
| 2. Joined | 17,445 | 10.9 | 37,780 |
| 3. Active, then idle | 17,753 | 11.1 | 16,949 |
| 2 again, after churn | 18,989 | 8.8 | 30,044 |

- Kept after activity, per connection (state 3 − state 2): 308 bytes
- Kept after activity, in all: 1.2 MB and 3.8 MB. Buffers that a pool keeps after the activity are part of this; they must not grow with the connections.
- After churn (state 4), live managed bytes above the baseline: 8.4 MB and 36.3 MB
- Silo, per room in state 2: 9,450 bytes
- State 3 deliveries that never arrived (at most 0.1% in all and half of any client's are tolerated): 0 of 120,000 and 0 of 480,000; seen by the clients as gaps in the sequence numbers, which a real client repairs with a sync: 0 and 0

**New, with heap dumps in state 2** (the dump runs inside the gateway, and the states after it are higher for it, as in
step 0):

| State | Live managed bytes per connection | Fixed (MB) | Working set per connection |
|---|---|---|---|
| 1. Connected and subscribed | 13,035 | 8.6 | 18,055 |
| 2. Joined | 14,083 | 9.5 | 19,607 |
| 3. Active, then idle | 14,402 | 9.8 | 13,952 |
| 2 again, after churn | 15,951 | 6.6 | 22,242 |

- Kept after activity, per connection (state 3 − state 2): 319 bytes
- Kept after activity, in all: 1.2 MB and 4.0 MB. Buffers that a pool keeps after the activity are part of this; they must not grow with the connections.
- After churn (state 4), live managed bytes above the baseline: 4.8 MB and 29.4 MB
- Silo, per room in state 2: 9,595 bytes
- State 3 deliveries that never arrived (at most 0.1% in all and half of any client's are tolerated): 0 of 120,000 and 0 of 480,000; seen by the clients as gaps in the sequence numbers, which a real client repairs with a sync: 0 and 0

**New, with heap dumps in state 3:**

| State | Live managed bytes per connection | Fixed (MB) | Working set per connection |
|---|---|---|---|
| 1. Connected and subscribed | 13,046 | 8.7 | 17,187 |
| 2. Joined | 14,052 | 9.9 | 21,463 |
| 3. Active, then idle | 14,314 | 10.4 | 11,090 |
| 2 again, after churn | 14,207 | 10.7 | 22,560 |

- Kept after activity, per connection (state 3 − state 2): 261 bytes
- Kept after activity, in all: 1.3 MB and 3.5 MB. Buffers that a pool keeps after the activity are part of this; they must not grow with the connections.
- After churn (state 4), live managed bytes above the baseline: 3.6 MB and 13.7 MB
- Silo, per room in state 2: 9,420 bytes
- State 3 deliveries that never arrived (at most 0.1% in all and half of any client's are tolerated): 0 of 120,000 and 0 of 480,000; seen by the clients as gaps in the sequence numbers, which a real client repairs with a sync: 0 and 0

**New, with heap dumps in state 4:**

| State | Live managed bytes per connection | Fixed (MB) | Working set per connection |
|---|---|---|---|
| 1. Connected and subscribed | 13,005 | 8.9 | 18,104 |
| 2. Joined | 14,016 | 10.2 | 24,205 |
| 3. Active, then idle | 14,277 | 10.8 | 13,141 |
| 2 again, after churn | 14,613 | 9.5 | 18,016 |

- Kept after activity, per connection (state 3 − state 2): 261 bytes
- Kept after activity, in all: 1.3 MB and 3.6 MB. Buffers that a pool keeps after the activity are part of this; they must not grow with the connections.
- After churn (state 4), live managed bytes above the baseline: 3.4 MB and 16.7 MB
- Silo, per room in state 2: 9,554 bytes
- State 3 deliveries that never arrived (at most 0.1% in all and half of any client's are tolerated): 0 of 120,000 and 0 of 480,000; seen by the clients as gaps in the sequence numbers, which a real client repairs with a sync: 0 and 0

**New, state 4 sampled 12 minutes after everyone has gone, with heap dumps in state 4:**

| State | Live managed bytes per connection | Fixed (MB) | Working set per connection |
|---|---|---|---|
| 1. Connected and subscribed | 13,034 | 8.6 | 17,120 |
| 2. Joined | 14,060 | 9.7 | 24,084 |
| 3. Active, then idle | 14,300 | 10.5 | 14,705 |
| 2 again, after churn | 14,001 | 11.0 | 18,406 |

- Kept after activity, per connection (state 3 − state 2): 240 bytes
- Kept after activity, in all: 1.5 MB and 3.6 MB. Buffers that a pool keeps after the activity are part of this; they must not grow with the connections.
- After churn (state 4, 720 s after everyone has gone), live managed bytes above the baseline: 2.0 MB and 3.7 MB
- Silo, per room in state 2: 9,478 bytes
- State 3 deliveries that never arrived (at most 0.1% in all and half of any client's are tolerated): 0 of 120,000 and 0 of 480,000; seen by the clients as gaps in the sequence numbers, which a real client repairs with a sync: 0 and 0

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
- Where the limit of the system is. At 4 times the rate the latency of both sides rises, and the benchmark does not
  say whether the silo or its own load generator is the reason.
- Long runs and many rounds of churn: 30 seconds, and one round, do not show slow leaks.
- MqttWire alone against its own target of floor + 1 KB: that is measured in MqttWire's repository.
- The old code's allocations under the default collector (section 5), and its state 4 after 12 minutes (3.3).
- Which of its two latency levels the old gateway has on a quiet machine (section 4).
