# Step 7: measure GrainWire on MqttWire and write it up (plan)

**Issue:** [#10](https://github.com/mo-esmp/grainwire/issues/10). Step 5 of section 7 in
[GrainWire on MqttWire](../specs/2026-11-19-grainwire-on-mqttwire-design.md), step 7 of the roadmap, and the
last step of GrainWire 0.1.0-preview.2.

**Goal:** the measurements of section 6 ("At the end") are made, old code and new on the same machine on the
same day, and written up as 5.11 asks; section 8 is answered point by point, with every number it rests on.

**Tech stack:** .NET 10, C# 14, `bench/GrainWire.Bench`, xunit for the benchmark's own measuring code.
Nothing in the three packages changes unless a measurement asks for it.

## Where the work starts

- **New:** `main` at `962ae71`, the gateway on `MqttWire.Server 0.1.0-preview.3`.
- **Old:** `5fb44b0`, the parent of that commit and the last one whose gateway is on MQTTnet 5.2.0.1603
  ([ADR 0003](../adr/0003-mqttwire.md)). It had no tag when this plan was written; the owner tagged it
  `last-mqttnet-gateway` after the measurements.
- Step 0's `idle` and `floor-run` are on `main`. `run` prints latencies, deliveries and heap growth, and
  nothing of what section 6 asks for besides: no CPU time, no allocation or collection figures, one run, one
  command rate, QoS 0 only.

## The builder's calls (the owner checks them in review)

| Question | Call | Why |
|---|---|---|
| How the old code is measured with the new figures | **One benchmark source for both sides.** `bench/GrainWire.Bench` of this branch is copied over the same directory of a checkout of `5fb44b0` and built there. The two places where the benchmark named a type of the MQTT server (its version, and the `MaxOutgoingBytes` option the old gateway does not have) go by name instead. | The figures of both sides then come from the same code, and the "before" side can be built again from the commit and this directory. A benchmark that differs between the sides would be a second variable. |
| CPU, allocation, collections, pause time | A `/counters` endpoint in the benchmark's server processes, read before and after each phase; what a phase cost is the difference. It is apart from `/stats`, which forces collections. | The four figures are the process's own (`Environment.CpuUsage`, `GC.GetTotalAllocatedBytes`, `GC.CollectionCount`, `GC.GetTotalPauseDuration`) and cost nothing while the workload runs. |
| Three runs and their medians | `run --runs 3`: each run in fresh processes, then a table of every run's figures with the median of each. | "Three runs each" is then one command, and the report keeps every run. |
| The old code against itself | Two sets of three runs of the old code, A and B, before the new code is run. **A is "the old code"; B is only there to give the spread**, which for a figure is the difference between the medians of A and B. | Section 8 compares medians of three runs, so the spread that matters is the spread of such medians. Which set is the reference is fixed here, before any run. |
| "Not worse" | The new median is at most the old median (A) plus the larger of 10% of it and the spread. | Section 8, as written. |
| The most deliveries and bytes waiting for one connection | **A ladder of limits.** MqttWire does not report how much is waiting, and the gateway does not know when a message leaves. The big room is run with `MaxOutgoingQueue` at 500, 250, 125, 62 and 31, and with `MaxOutgoingBytes` at 512, 256, 128 and 64 KiB; a connection that passes a limit is closed, and the benchmark counts the connections that end. The most that waited is between the highest limit that closed a connection and the lowest that closed none. | It uses the product's own rule and needs no change to MqttWire. It answers the question the design asks ("does it come near the defaults?") with a bracket, not a number. |
| 2 and 4 times the load | `run --only small --rate 2` and `--rate 4`, three runs each, old and new. "Fails" means a failed command, a missing delivery or a connection that ended. | Section 8. |
| The price of QoS | The big room alone (`--only big`) with every inbox at QoS 0, 1 and 2, three runs each, new code; `idle --inbox-qos 2`. | The QoS 0 run of the big room alone is the fair comparison: the default `run` puts the big room after the small rooms in the same processes. |
| What the buffer pool keeps | State 3 minus state 2, in megabytes at each count and as a slope. | .NET's array pool has no figure of its own. A pool that kept buffers for every connection after the activity would show as a slope; one that keeps a fixed amount shows as megabytes that do not grow with the count. |
| Idle counts | 3,000 and 12,000 connections, as in step 0. | The figures can be read against step 0's. |
| Bytes allocated (decided during the runs) | **A separate pair of runs with `DOTNET_GCDynamicAdaptationMode=0`**, old and new, three runs each, for this figure only. | With the server collector's dynamic adaptation on, the runtime's count of allocated bytes went backwards and stood still in the old gateways (two big-room runs showed 0.0 MB). With it off the count only goes up. Latency and CPU time stay with the default collector, which is what a host runs. |
| What holds the bytes after activity and after churn (decided after the idle runs) | Heap dumps of a gateway in states 3 and 4 (`idle --gcdump <directory> --gcdump-state 3` and `4`), and state 4 once more, sampled 12 minutes after everyone has gone (`--churn-wait 720`). | Section 8 asks about the buffer pool, and the heap's size alone cannot tell a pooled buffer from anything else. The gateway keeps some state on timers of 1 and 10 minutes, which a sample after 25 s cannot see end. |
| How the benchmark counts (decided in the review of the pull request) | **A second set of every load run, with the benchmark corrected**, and the report written from it. Deliveries are counted for each recipient by room, epoch and sequence number, with copies apart; presence messages are counted against the n(n−1)/2 the joins make; every big-room reply is waited for; the counters are read when the declared time is over; a heap dump's file name carries its state; the snapshot's size on the wire is printed. | The first set summed deliveries over all clients, took a quiet inbox for delivered presence, could leave an unanswered big-room command out of both the failures and the latencies, and read the counters up to a period and a second late. Marking those results unverified would have left section 8 unanswered. The idle runs do not depend on any of it and were kept. |
| Where the write-up goes | `docs/step-7-measure-again.md` has every run; `docs/benchmarks.md` has the medians next to those of 2026-11-15 and the idle result; ADR 0003 says what was measured and how to build the "before" side. | 5.11, and AGENTS.md: a report keeps every number it relies on. |

## Tasks

1. **The benchmark** (`bench/GrainWire.Bench`), with tests in `tests/GrainWire.Bench.Tests`:
   - `ProcessCounters` and `/counters`; each workload reports the gateways' and the silo's CPU time, bytes
     allocated, collections and pause time, for the big room while the members join and while the events run.
   - `run --runs`, `--only`, `--rate`, `--inbox-qos`, `--max-outgoing-queue`, `--max-outgoing-bytes`;
     `idle --inbox-qos`, `--gcdump-state`, `--churn-wait`. `run` waits for free outbound ports before each run, as `idle` does.
   - Connections that end without their client asking are counted; deliveries are compared with what the
     commands should have produced.
   - `FigureTable`: the runs side by side with their medians.
   - Every report names the commit and the MQTT server it measured.
2. **Build the old side:** a checkout of `5fb44b0` with this branch's `bench/GrainWire.Bench`.
3. **Load:** `run --runs 3` on old (A), old (B), new.
4. **2 and 4 times the load:** `run --only small --rate 2 --runs 3` and `--rate 4`, old and new.
5. **QoS:** `run --only big --runs 3` at `--inbox-qos` 0, 1 and 2, new.
6. **The ladder of limits:** `run --only big` at each limit, new. No connection ended at any step planned, and at
   64 KiB the snapshot itself no longer fits, so the ladder went on: 15, 7 and 3 messages, and 96 KiB.
7. **Idle:** `idle` three times on old and three times on new, alternating; `floor-run` three times;
   `idle --inbox-qos 2`, `idle --rooms-per-connection 5` and `idle --gcdump` once each on new.
   Then the dumps in states 3 and 4, and state 4 after 12 minutes.
8. **Bytes allocated:** `run --runs 3` with dynamic adaptation off, old and new.
9. **Write up:** `docs/step-7-measure-again.md`, `docs/benchmarks.md`, `docs/adr/0003-mqttwire.md`,
   `AGENTS.md` (the new options, the report, and the pull-request title rule the owner asked for).

The runs are made one after the other, never two at once, and nothing is built or tested on the machine
while they run.

## Not in this step

- A figure of what waits for a connection inside MqttWire: that is a change to MqttWire, in its repository.
- A search for the maximum load (section 9 of the design: no).
- The tag of the last commit on MQTTnet: the owner makes it. The ADR names the commit until then.
- Raising a default, or changing the gateway for a figure that misses its target: the result is brought to
  the owner first (section 8).

## Done when

- `dotnet build -c Release` has 0 warnings; `dotnet test -c Release` and the `clients/ts` tests pass.
- `docs/benchmarks.md` has the new results next to those of 2026-11-15, with the idle measurements.
- `docs/adr/0003-mqttwire.md` records what was measured and the last commit on MQTTnet, with how to build
  the "before" side again.
- Every point of section 8 is answered with a figure, met or not, and the owner has seen the results.
