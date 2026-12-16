# Design review of metrics and the live room view

Reviewed on 2026-12-16 against the [proposed design](2026-12-16-metrics-and-live-view-design.md).

**Recommendation — request changes before approval.** Keep approach B. A summary on each silo
lets the dashboard show a stuck room even when the grain cannot answer. The same table can supply
the active-room and online-member metrics without a central database.

The three highest-priority changes concern how clients recover after a malformed rejoin, what
inspection can do to a room's lifecycle, and which addresses count as silos. The findings below
include suggested checks for [section 9](2026-12-16-metrics-and-live-view-design.md#L381).

## High priority

### 1. Rejecting unreadable payloads changes recovery and rollback

[Section 6.2](2026-12-16-metrics-and-live-view-design.md#L213) proposes changing
`RoomPayload.As<T>()` failures from handler errors to `bad-payload` rejections.
[Section 10](2026-12-16-metrics-and-live-view-design.md#L411) says client behaviour stays the same.
Two consequences need an explicit decision.

- **Reconnection.** When `OnRejoin` fails with `handler-error`, both clients retry. A
  `rejected` reply closes the local room with reason `removed`. See the
  [.NET client](../../src/GrainWire.Client/Room.cs#L570) and
  [TypeScript client](../../clients/ts/src/client.ts#L875).
- **Rollback.** A persistent room using `RollbackMode.None` reloads saved state after an
  exception. It trusts a rejection to have changed nothing. If a handler mutates state before
  calling `As<T>()`, converting the exception to a rejection can leave that mutation in memory.
  See [RoomGrain.Guarded](../../src/GrainWire.Abstractions/RoomGrain.cs#L896).

Keep the fix in its own pull request. Define which deserialization failures count as malformed
input and how failures in a custom serializer are reported. Document the client-visible outcome
and whether callers must finish reading payloads before changing state.

**Check** both rollback modes with a stored room and test a failed automatic rejoin in both
clients. Assert the resulting state, whether the client retries or closes, and the reported reason.

### 2. Inspection can wake a room or return a different incarnation

[Section 6.5](2026-12-16-metrics-and-live-view-design.md#L254) allows a stored room to wake
between the table lookup and the inspection call. That conflicts with the
[anti-goal against waking rooms](2026-12-16-metrics-and-live-view-design.md#L68).

Activation [restores runtime state](../../src/GrainWire.Abstractions/RoomGrain.cs#L1397),
starts grace periods and rearms deadlines. Those timers can run application hooks and cause
storage writes. A second race occurs if the room closes and another room takes its address.
The host could pair the old summary with the new room's state.

Pass the expected activation identifier and incarnation to the inspection call. Discard a
mismatched result and refresh the lookup. This protects the identity of the response. A check
inside the grain runs too late to prevent activation itself. Decide whether to permit incidental
activation and amend the goals accordingly, or require an inspection path that can reach only
an existing activation.

**Check** by pausing between lookup and inspection, then deactivating the room in one test and
closing and recreating it in another. Observe activation, timer effects and the identity returned.

### 3. A standalone client appears in its own cluster manifest

[Section 6.4](2026-12-16-metrics-and-live-view-design.md#L249) uses the cluster manifest to
find the silos. In [Orleans 10.4.2](../../Directory.Packages.props#L4), the
[external client manifest provider](https://github.com/dotnet/orleans/blob/v10.4.2/src/Orleans.Core/Manifest/ClientClusterManifestProvider.cs#L159-L176)
adds the client's own address to the manifest. Treating every entry in `Current.Silos` as a
silo would make a healthy cluster appear incomplete because the client cannot host the
inspection grain.

Specify how a standalone dashboard excludes the local client entry while retaining real silos
that are temporarily unavailable or running an older version.

**Check** that a separate client connected to two healthy silos reports exactly two responding
silos and a complete result. Then make one silo unavailable and verify that only that silo is
reported missing.

## Medium priority

### 4. A blocked history read can leave a stuck room looking healthy

[Section 6.3](2026-12-16-metrics-and-live-view-design.md#L220) defines a stuck room by the
duration of its current operation. [IRoomGrain.History](../../src/GrainWire.Abstractions/RoomGrain.cs#L825)
explicitly starts no operation, yet it can await a block read from storage. The non-reentrant
room cannot process the next command while that read is pending.

Track potentially blocking room calls independently of the transactional `Begin()` and `End()`
methods. Include history reads in the running-call summary.

**Check** that a stalled history block read moves the room into the attention list after five
seconds and that completing the read clears the running-call indicator.

### 5. Problem retention and list responses need byte limits

[Sections 6.1 and 6.2](2026-12-16-metrics-and-live-view-design.md#L175) cap the number of
problems and the size of each stack trace. Exception messages have no stated byte limit.
If list responses include the ten full problems in each summary, 500 rooms with ten 4 KiB
traces each would contribute about **19.5 MiB per silo** in traces alone, before JSON encoding.

Bound the complete retained problem record in bytes. Return the problem count, latest kind and
timestamp in list responses. Reserve full details for the room and problems endpoints. Define
an aggregate response budget and how the API signals truncation.

**Check** memory and response sizes with long exception messages, full problem histories and
the maximum list size. Include failing rooms in the memory benchmark.

### 6. The latency histograms cannot isolate room queueing

[Section 5.2](2026-12-16-metrics-and-live-view-design.md#L103) suggests that the difference
between gateway and room durations identifies busy rooms. The gateway includes
[per-connection queueing](../../src/GrainWire.Server/Internal/RequestPump.cs#L5), Orleans
communication, snapshot work and response handling. The room histogram excludes early refusals
and duplicate commands. Even for matching populations, subtracting percentiles does not yield
the percentile of time spent waiting.

Describe the two histograms as complementary signals. If diagnosing queueing is a goal, measure
gateway queue time directly and specify what can be measured about waiting for a room.

**Check** the interpretation with a slow gateway queue and a fast room, then with a slow room
handler. Document which measurements distinguish those cases.

### 7. Gateway refusal metrics omit existing decisions

The refusal reasons in [section 5.2](2026-12-16-metrics-and-live-view-design.md#L112) omit
[gateway-local refusals](../../src/GrainWire.Server/Internal/Gateway.cs#L345) for unknown room
types, invalid history parameters, unknown system commands and commands sent before joining.
The [per-connection room limit](../../src/GrainWire.Server/Internal/Gateway.cs#L424) is
also missing. [GrainWire issue #14](https://github.com/mo-esmp/grainwire/issues/14) asks for
refusals by reason.

Define whether the counter covers admission refusals alone or every gateway-local refusal.
Map each path to a bounded reason or an explicit exclusion. Specify when the duration ends for
`noreply` requests and which requests contribute to both instruments.

**Check** each refusal path with a scripted request and assert the emitted count, tags and
duration sample count.

### 8. A partial lookup cannot establish that a room is inactive

[Section 6.4](2026-12-16-metrics-and-live-view-design.md#L232) allows partial results, while
[section 6.8](2026-12-16-metrics-and-live-view-design.md#L314) specifies `404` for inactive
rooms. If a silo fails to answer, it could be the one hosting the requested room. A related
problem affects the overview. Computing commands per second from the difference between
cluster totals produces misleading rates when a silo disappears, restarts or rejoins.

| Situation | Suggested API behaviour |
|---|---|
| All silos answered and the room was absent | Return `404`. |
| A silo did not answer and the room was absent elsewhere | Return `503` or an explicit unknown result. |
| The room was found but inspection timed out | Return `200` with the summary and inspection status. |
| Some silos are missing from the overview | Identify the missing silos and mark totals as partial. |
| A silo restarted or has no comparable previous sample | Establish a fresh rate baseline for that silo. |

**Check** detail lookups and rate calculations across a missing silo, its recovery and a restart.

## Additional decisions before implementation

| Area | Recommendation |
|---|---|
| [Inspection timeout](2026-12-16-metrics-and-live-view-design.md#L265) | Track the underlying Orleans call after the HTTP wait expires. Test repeated polling across several timeouts so that later refreshes cannot queue additional calls behind a stuck handler. |
| [State size](2026-12-16-metrics-and-live-view-design.md#L268) | Clarify that 256 KB caps transmission. The current [serializer](../../src/GrainWire.Abstractions/RoomApi/IRoomSerializer.cs#L15) constructs a complete byte array in the room's turn before its length can be checked. |
| [State visibility](2026-12-16-metrics-and-live-view-design.md#L275) | Consider making state disclosure opt-in per room type. If full state remains the default, make that choice explicit in the setup guide. |
| [Caching](2026-12-16-metrics-and-live-view-design.md#L241) | Define cache keys, capacity, eviction and how concurrent identical requests share a single pending lookup. A one-second expiry alone cannot guarantee that many viewers cost what one costs. |
| [Benchmarks](2026-12-16-metrics-and-live-view-design.md#L400) | Measure the dashboard both idle and actively polling under load. Include healthy and failing rooms and follow the repository's [benchmark method](../step-7-measure-again.md). |

## What to keep

- Per-silo summaries shared by the dashboard and observable counters.
- A separate, read-only `GrainWire.Dashboard` package with a framework-free page.
- The division between GrainWire metrics and [MqttWire's transport metrics](https://github.com/mo-esmp/mqttwire/issues/39).
- Bounded metric tags and the `_OTHER` fallback for client-chosen names.
- Separate counts for ordinary rejections and operational problems.
- The incremental pull request sequence, with the payload change reviewed separately.

## Review scope

This review compared the proposal with the room pipeline, gateway, both clients,
[documented guarantees](../guarantees.md), linked issues and pinned Orleans source.
The checks above are proposed acceptance tests. No tests or benchmarks were run.
