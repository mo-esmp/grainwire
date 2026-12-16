# Metrics and the live room view (plan)

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or
> superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** metrics from the three .NET packages, and a free `GrainWire.Dashboard` package whose page lists the active
rooms of a cluster and opens one to show its state, members and problems.

**Architecture:** every silo keeps a table of one small summary per active room, which the room writes in its own
turn and the metrics and the list read without a lock. A host asks one internal grain per silo for its part and
merges the answers. The silo looks into a room with a one-time grain timer on the activation it has in its table,
never with a call.

**Tech stack:** .NET 10, C# 14, Orleans 10.4.2, `System.Diagnostics.Metrics`, ASP.NET Core minimal APIs, plain HTML,
CSS and JavaScript modules, xUnit, Vitest, Playwright. No new package dependency.

**Spec:**
[docs/specs/2026-12-16-metrics-and-live-view-design.md](../specs/2026-12-16-metrics-and-live-view-design.md),
approved by the owner on 2026-12-16. Read it before any task; section numbers (§) below are its own.

## Global Constraints

- No new package reference in any project. `GrainWire.Client` has no Orleans dependency and gets none.
- The wire format and the code of both clients' protocol do not change. `docs/protocol-golden` is untouched.
- Everything new is `internal`, except `GetInspectedState` (Task 9) and the Dashboard's options and two extension
  methods (Task 11). `GrainWire.Dashboard` reaches the rest through `InternalsVisibleTo`.
- A room id, a player id and a client id are never a metric tag. A name a client chooses is reported as `_OTHER`.
- Room code stays on the grain's scheduler: no `ConfigureAwait(false)`, no `Task.Run`, no interleaving timer.
- Limits, verbatim from the spec: a room is stuck after 5 s; a silo has 3 s to answer the host; a look waits 2 s;
  the list returns 100 rooms by default and 500 at most; problems 1,000 per silo, 10 per room, 4,000 characters each
  with a message of 500; state 256 KB, then no serialization for 1 minute; 500 members; 100 deadlines; 256 characters
  for a text in a list and 256 KB for a room's two lists together; under 700 KB for one room; answers kept 1 s, at most
  100 of them; the page asks every 2 s; a summary costs at most 256 bytes.
- Style per AGENTS.md: file-scoped namespaces, no `var`, target-typed `new`, braces always, `_`/`s_` fields,
  `sealed`, XML docs, test names are sentences, every wait bounded.
- Before each commit: `dotnet build -c Release` with 0 warnings, `dotnet test -c Release` green, and for
  `clients/ts` `npm run typecheck` and `npm test`. Commit messages: one imperative sentence ending in a period, no
  co-author line.

## Review Focus

1. **The page is mapped with `RequireAuthorization` and something adds `AllowAnonymous`** (a group around it, say).
   ASP.NET Core then lets everyone in. The page must stay closed, as if it had no requirement. (Test in Task 11.)
2. **The operator's sign-in expires while the page is polling.** The API then answers with a redirect or a login
   page. The page must say "You are signed out" and not show old numbers as live or an error about JSON. (Task 12.)
3. **The page is opened without the trailing slash, or the app runs under a path base.** The scripts and the API
   must still be found. (Task 11.)
4. **A custom `IRoomSerializer` returns bytes that are not JSON.** The room shows as `state-failed`; the request
   does not fail. (Task 11.)
5. **Two polls get the same cached answer**, so the time between them is zero. The rate stays as it was; it is never
   infinite or `NaN`. (Task 12.)

## How the work is cut

| Part | Branch | Tasks | Pull request title |
|---|---|---|---|
| 1 | `fix/unreadable-payload` | 1–2 | `Reject a payload that RoomPayload.As cannot read` |
| 2 | `feat/metrics` | 3–6 | `#14 - Add metrics`, with "Part of #14" and not "Closes": §5.3 |
| 3 | `feat/room-inspection` | 7–10 | `#<live view issue> - <its title>`, "Part of" |
| 4 | `feat/dashboard` | 11–14 | the same issue, "Closes" |

Each branch starts from `origin/main` after the part before it has been merged, in a worktree of its own (build
`clients/ts` before the first `dotnet build`). `bench/drops-scenario`, where these documents were written, is merged
already and gets no more commits. The first commit of part 1 adds the design, its review and this plan. **Ask the
owner** before opening the live view's issue (needed by part 3) and before every push and pull request.

## Not in this plan: MqttWire's metrics

[mo-esmp/mqttwire#39](https://github.com/mo-esmp/mqttwire/issues/39) is designed, planned and built in MqttWire's own
repository. No task here waits for it, and it can go on at the same time. What GrainWire needs from it (§5.3):

- open connections, and the connections that ended, by `MqttCloseReason`
- connections refused, by reason code, those over the server-wide `MaxConnections` included: MqttWire refuses these
  itself, so `grainwire.gateway.connection.refusals` counts only the limit for each player
- messages and bytes in and out, and what waits in the outgoing queues
- meters from the host's `IMeterFactory`, so that two hosts in one process do not mix their numbers
- no client id and no topic as a tag: GrainWire's topics hold room ids and client ids

When a version of MqttWire has them, one more GrainWire pull request, `#14 - Add metrics` with "Closes #14", moves
`MqttWireVersion` to it, says in `docs/metrics.md` and `docs/hosting.md` which meters to add, and tests that a connection
and its end show up in a GrainWire host.

## Files

| File | Holds |
|---|---|
| `src/GrainWire.Abstractions/Internal/Inspection/RoomSummary.cs` | What one active room shows of itself |
| `…/Inspection/RoomTable.cs` | The silo's summaries and its totals |
| `…/Inspection/RoomMetrics.cs`, `Outcomes.cs`, `ProblemKind.cs` | Meter `GrainWire`, and the words the meters share |
| `…/Inspection/RoomProblem.cs`, `ProblemLog.cs` | One problem; the silo's latest ones |
| `…/Inspection/InspectionContracts.cs` | The grain interface and what it returns |
| `…/Inspection/RoomOrder.cs` | Filter, sort orders and the "stuck" rule, used by silo and host |
| `…/Inspection/SiloInspectorGrain.cs`, `SiloKeyedPlacement.cs`, `InspectorDirectory.cs` | The grain per silo and how it gets there |
| `…/Inspection/RoomLook.cs` | The one look that may wait in a room |
| `…/Inspection/ClusterSilos.cs`, `ClusterInspector.cs` | The host's side: which silos, asking, merging |
| `src/GrainWire.Server/Internal/GatewayMetrics.cs`, `src/GrainWire.Client/Internal/ClientMetrics.cs` | The other two meters |
| `src/GrainWire.Dashboard/` | The package: `DashboardExtensions.cs`, `GrainWireDashboardOptions.cs`, `Internal/` (API, access, cache, files), `page/` |

`RoomGrain.cs` is over 2,000 lines already. It gets calls into these types and as little else as possible.

---

# Part 1: the payload fix

### Task 1: `RoomPayload.As<T>()` rejects what it cannot read

**Files:**
- Modify: `src/GrainWire.Abstractions/RoomApi/RoomPayload.cs`, `RoomApi/RoomRejectedException.cs`,
  `RoomGrain.cs:877-929` (`Guarded`)
- Modify: `docs/rooms.md`, `docs/api-reference.md`, `CHANGELOG.md`
- Test: `tests/GrainWire.Tests/UnreadablePayloadTests.cs`, rooms in `Support/TestRooms.cs`

**Interfaces:**
- Produces: `RoomRejectedException` gets `internal RoomRejectedException(string reason, string code, Exception
  inner)` and `internal bool MayHaveChangedState { get; }`, true only through that constructor. `As<T>()` throws it,
  with the code `Wire.Codes.BadPayload` and the message `"The payload could not be read: " + ex.Message`, for any
  exception of the serializer.
- Produces (tests): `PayloadRoomBase : RoomGrain<CounterState>`, whose `OnCreate`, `OnJoin`, `OnRejoin` and
  `OnCommand` each add 100 to `State.Value` and then read their payload (`As<CreateOptions>`, `As<JoinOptions>`,
  `As<JoinOptions>`, `As<AddRequest>`), and whose command `get` returns `State.Value`. Room types `payload` (stored,
  `Copy`) and `payload-none` (stored, `None`).

- [ ] **Step 1: Write the failing tests.** The payload that cannot be read is the JSON string `"nonsense"`. A
  `[Theory]` over `payload` and `payload-none` for each:
  - `An_unreadable_payload_in_OnCreate_is_rejected_and_leaves_no_room`: status `Rejected`, code `bad-payload`; then
    `Join(create: false)` gives `room-not-found`.
  - `An_unreadable_payload_in_OnJoin_is_rejected_and_the_state_is_as_saved`, the same for `OnRejoin` and
    `OnCommand`: status and code as above, `get` returns the value from before, and it still does after the room was
    deactivated and came back.
  - `Nothing_of_a_command_with_an_unreadable_payload_is_sent` (the handler broadcasts before it reads).
  - Facts: `The_serializers_exception_is_the_inner_one`, and
    `A_rejection_of_the_rooms_own_is_still_trusted_with_RollbackMode_None` (a `Reject` in a `payload-none` room
    causes no read of storage: count the reads in `SharedTestStorage`).
- [ ] **Step 2: Run them.** `dotnet test tests/GrainWire.Tests -c Release --filter
  "FullyQualifiedName~UnreadablePayloadTests"`. Expected: the theories fail with `handler-error` where `bad-payload`
  is expected.
- [ ] **Step 3: Implement.** In `Guarded`, the branch that reloads (and logs, for a room without storage) is taken
  also for a `RoomRejectedException { MayHaveChangedState: true }`. `CommandHandler` stays as it is: it reads the
  payload before the handler runs, so its rejection is trusted.
- [ ] **Step 4: Run them again**, then the whole .NET suite. Expected: PASS.
- [ ] **Step 5: Documents.** `rooms.md` and `api-reference.md` say what `As<T>()` does with a payload it cannot
  read. `CHANGELOG.md`, under `GrainWire.Abstractions`, marked breaking: the rejection, and that an app catching the
  serializer's exception around `As<T>()` catches `RoomRejectedException` instead.
- [ ] **Step 6: Commit.** `Reject a payload that RoomPayload.As cannot read.`

### Task 2: a rejoin that cannot be read ends the room, in both clients

**Files:**
- Modify: `tests/GrainWire.Tests/Support/TestRooms.cs` (compiled into `GrainWire.TestHost` too), `CHANGELOG.md`
- Test: `tests/GrainWire.Tests/Client/ClientIntegrationTests.cs`, `clients/ts/test/integration.test.ts`

**Interfaces:**
- Produces (tests): room type `strict-return` on `CounterRoomBase`: `OnJoin` accepts without reading, `OnRejoin`
  adds one to the static `ConcurrentDictionary<string, int> Rejoins[RoomId]` and reads `As<JoinOptions>()`.

- [ ] **Step 1: Write the failing tests.** Join `strict-return` with the join data `"nonsense"`, cut the connection
  from the server side (`fixture.Disconnect`, `/control/disconnect`), and wait for the room to close.
  - .NET: `A_rejoin_the_room_cannot_read_closes_the_room_and_is_not_tried_again`: reason `Removed`, a message that
    starts with `The payload could not be read`, the client `Connected`, and `Rejoins` still 1 after three times
    `ReconnectDelay`.
  - TypeScript: `closes a room whose rejoin cannot be read, and does not try again`: `onClosed` once with `removed`
    and that message.
- [ ] **Step 2: Check that they fail without Task 1**, with its change to `As<T>()` undone for the moment: both time
  out, because the clients keep trying. With Task 1 they pass; no client code changes.
- [ ] **Step 3: Changelog**, under both clients: what they do now in this case.
- [ ] **Step 4: Run** `dotnet test -c Release`, and in `clients/ts` `npm run typecheck && npm test`. **Commit.**
  `Test that a rejoin the room cannot read closes the room in both clients.`

---

# Part 2: metrics (#14)

### Task 3: the table of active rooms and the two observable counters

**Files:**
- Create: `Internal/Inspection/RoomSummary.cs`, `RoomTable.cs`, `RoomMetrics.cs`
- Modify: `RoomGrain.cs`, `Hosting/GrainWireSiloExtensions.cs`
- Test: `tests/GrainWire.Tests/RoomTableTests.cs`, `RoomMetricsTests.cs`, `Support/MetricRecorder.cs`

**Interfaces:**
- Produces:
  - `sealed class RoomSummary(IGrainContext context, string roomType, bool stored)`: `GrainId Id`,
    `string RoomType`, `string RoomId` (made from the id when asked for, not kept), `bool Creating`, `int Members`,
    `int Online`.
  - `sealed class RoomTable`: `void Add(RoomSummary)`, `void Remove(RoomSummary)` (that very object, never a newer
    one with the same id), `bool TryGet(GrainId, out RoomSummary?)`, `IEnumerable<RoomSummary> Rooms`.
  - `sealed class RoomMetrics(RoomTable table, IMeterFactory? factory = null) : IDisposable`,
    `const string MeterName = "GrainWire"`, the version from the assembly's informational version. All three
    singletons come from `AddGrainWire()`, and the metrics are created when the silo starts, not with the first
    room.
  - Tests: `MetricRecorder(IServiceProvider host, string meterName)` on `MeterListener`, which takes only
    instruments whose `Meter.Scope` is that host's `IMeterFactory`; `double Sum(string instrument, params (string
    Key, string Value)[] tags)`, `IReadOnlyList<Measured> Of(string instrument)`, `void Observe()`.

- [ ] **Step 1: Write the failing tests**, on one `TestNode` of their own per class, with `FakeGateway`:
  - `A_created_room_is_in_the_table_and_a_probe_for_a_missing_one_is_not` (a join without `create`, and a command)
  - `A_refused_creation_leaves_the_table`, as a theory: `OnCreate` denies, `OnCreate` throws, `OnJoin` rejects, the
    save fails
  - `A_room_whose_OnCreate_hangs_is_in_the_table_as_being_created_and_is_not_counted_as_active`
  - `A_room_leaves_the_table` when it closes, when it deactivates, when its last member leaves it empty in memory,
    and when `OnActivateAsync` throws (a new test room `fails-to-activate`, created first and failing on the second
    activation)
  - `A_room_that_moves_to_another_activation_keeps_the_newer_summary` (`Remove` of the old object after `Add` of the
    new)
  - `Active_rooms_and_online_members_are_reported_by_room_type`: alice and bob in, bob detached: active 1, online 1;
    after bob's grace period: 1 and 1; after the close: 0
  - `Two_hosts_in_one_process_report_only_their_own_rooms`
- [ ] **Step 2: Run them** (`--filter "FullyQualifiedName~RoomTableTests|FullyQualifiedName~RoomMetricsTests"`).
  Expected: they do not compile.
- [ ] **Step 3: Implement.** The decisions:
  - The grain makes its `RoomSummary` in the constructor. `End()` is the one place that brings the table in line: in
    it while `Record.Exists`, out of it otherwise; it also copies the member count and the online count. Besides
    that only two places touch the table: `Join` adds the summary as `Creating` before `OnCreate` runs, and the stop
    callback of the existing lifecycle subscription removes it. `OnRoomActivating` adds it when the record exists.
    `Creating` ends when the creation commits.
  - Online members are a field, `_online`, changed where a member's status changes and recounted only in
    `ReconcileRuntime` and `Teardown`. Nothing walks the members on an ordinary operation.
  - A silo without `AddGrainWire()` gets a table and metrics of the room's own, as options and serializer fall back
    today.
- [ ] **Step 4: Run the tests and the suite.** Expected: PASS. **Commit.**
  `Keep a table of the active rooms and report their number.`

### Task 4: the other room instruments

**Files:**
- Create: `Internal/Inspection/Outcomes.cs`, `ProblemKind.cs`, `docs/metrics.md`
- Modify: `RoomMetrics.cs`, `RoomGrain.cs`, `CHANGELOG.md`, `README.md` (documentation list)
- Test: `tests/GrainWire.Tests/RoomMetricsTests.cs`, `MetricsAllocationTests.cs`

**Interfaces:**
- Consumes: Task 3.
- Produces:
  - `static class Outcomes`: `const string Ok = "ok"`, `Rejected = "rejected"`, `Error = "error"`;
    `static string Of(RoomReply reply)`, where `handler-error`, `not-committed` and `unavailable` are `error`,
    status `Ok` is `ok`, and everything else is `rejected`.
  - `enum ProblemKind : byte { Command, Hook, Execute, Snapshot, Save, Reload }`, reported in lower case.
  - `RoomMetrics`: `bool TimesCommands`, `bool TimesSaves` (is anyone listening), `Created(type)`, `Closed(type)`,
    `Joined(type)`, `Departed(type, reason)`, `Command(type, command, outcome, long startedAt)`,
    `Saved(type, outcome, long startedAt)`, `Snapshot(type, int bytes)`, `Problem(type, ProblemKind)`;
    `static double[] DurationBuckets` in seconds: 0.001, 0.0025, 0.005, 0.01, 0.025, 0.05, 0.1, 0.25, 0.5, 1, 2.5,
    5, 10. The snapshot size gets 256, 1,024, 4,096 … 1,048,576 (times four).
  - `RoomGrain`: `private void RecordProblem(ProblemKind kind, string name, Exception exception, string? player =
    null)`, the only way a problem is counted. It does nothing for `RoomRejectedException` and
    `RoomUnknownCommandException`.

- [ ] **Step 1: Write the failing tests.**
  - `One_scripted_run_gives_every_instrument_its_value_and_tags`: in a stored room alice creates, bob joins, `add`
    is ok, `add-then-reject`, `add-then-throw`, a failed save, bob is kicked, carol joins and is removed after her
    grace period, the room closes. Assert created 1, joins 3, departures `kicked` 1 and `grace_expired` 1, closed 1;
    `command.duration` counts by `(command, outcome)`; `save.duration` with `ok` and one `error`; `snapshot.size`
    equal to `Snapshot.View.Length`; `problems` with `command` 1 and `save` 1. A second join of the same member
    changes none of them. The room type is `pquick`, whose leases are short: renew alice's while the test waits for
    carol to go.
  - `A_command_without_a_declared_handler_is_reported_as_OTHER` (room `open`, command `double`, tag `_OTHER`)
  - `A_command_refused_before_it_runs_is_not_timed`, as a theory: forbidden role, unknown name, not a member, stale
    room, repeated id
  - `A_room_whose_snapshot_fails_counts_a_problem_and_logs_it` (new test room `bad-snapshot`; the caller still gets
    the exception)
  - `Each_outcome_is_what_the_reply_means`, a theory over every code in `Wire.Codes`
  - `MetricsAllocationTests.Reporting_allocates_nothing_when_nobody_listens`: 10,000 calls of every method above
    between two reads of `GC.GetAllocatedBytesForCurrentThread()` give 0 bytes. The class is in a collection with
    `DisableParallelization = true`.
- [ ] **Step 2: Run them.** Expected: they do not compile.
- [ ] **Step 3: Implement.** Names, units and tags are the table of §5.2. The decisions:
  - Everything is counted after the commit, where the code already says "Committed". A removal with no closed reason
    is `grace_expired`.
  - `command.duration` starts at the command's `Begin` and ends when `CommitAsync` returns; a commit that fails
    makes it `error`. `save.duration` is the call to `WriteStateAsync`; deleting the record of a closing room is not
    timed, but its failure is a `save` problem.
  - `RecordProblem` is called from `FailureReply` (its callers pass `Command` or `Hook`), next to each `LogError` of
    `OnPresenceChanged`, `OnPlayerLeft` and `OnDeadline`, in `ExecuteAsync` (kind `Execute`, not logged), at both
    failed writes, in `ReloadAsync`, and in `BuildSnapshotAsync` around `GetSnapshot` and its serialization, which
    logs and throws on.
  - A timestamp is read only when `TimesCommands` or `TimesSaves` says so; one of 0 is not recorded.
- [ ] **Step 4: Run the tests and the suite.** Expected: PASS.
- [ ] **Step 5: Write `docs/metrics.md`** with the meter `GrainWire`, how to subscribe (`AddMeter("GrainWire*")`,
  `dotnet-counters monitor --counters GrainWire`), the meaning of `grainwire.outcome`, and §5.3: connections and
  bytes come with MqttWire's metrics and are not there yet. Add it to the README's list and the changelog.
  **Commit.** `Report what the rooms do as metrics.`

### Task 5: the gateway's instruments

**Files:**
- Create: `src/GrainWire.Server/Internal/GatewayMetrics.cs`
- Modify: `Internal/Gateway.cs`, `Internal/InboundRequest.cs`, `Internal/BatchSequencer.cs`, `GatewayExtensions.cs`,
  `docs/metrics.md`, `CHANGELOG.md`
- Test: `tests/GrainWire.Tests/GatewayMetricsTests.cs`, `BatchSequencerTests.cs`, `MetricsAllocationTests.cs`

**Interfaces:**
- Consumes: `Outcomes`, `RoomMetrics.DurationBuckets`, `MetricRecorder`.
- Produces: `sealed class GatewayMetrics(IMeterFactory? factory = null) : IDisposable`, meter `GrainWire.Server`:
  `bool TimesRequests`, `Request(string roomType, string kind, string outcome, long arrivedAt, long startedAt)`
  (both histograms), `RequestRefused(string reason)`, `ConnectionRefused(string reason)`,
  `Delivered(string roomType, int copies)`, `BatchDropped(string room)`. `InboundRequest` gets `long arrivedAt = 0`
  as its last parameter. `BatchSequencer` gets `Action<string>? onDropped = null`, called for every dropped batch
  (`onOverflow` stays once per episode).

- [ ] **Step 1: Write the failing tests**, on one silo with a gateway and tight limits, with `TestClient`:
  - `Every_refusal_has_its_reason_and_a_duration_only_where_the_request_was_let_in`: a theory with one row for every
    reason in the table of §5.2 (both `bad_payload` rows), each with and without `noreply`
  - `A_request_is_timed_once_with_its_kind_and_outcome`: join, command ok, rejected and throwing, sync, history,
    leave
  - `An_unknown_room_type_and_an_unknown_system_command_are_reported_as_OTHER`
  - `A_request_behind_a_slow_one_of_its_connection_shows_in_the_wait` (`slow` of 500 ms, then `add`: the second
    waited 0.4 s or more)
  - `Each_refused_connection_has_its_reason`: the five of §5.2, `authenticator_error` with an authenticator that
    throws
  - `A_broadcast_to_three_connections_counts_three_deliveries_in_one_measurement`, and
    `Events_held_for_a_join_are_counted_when_they_are_sent`
  - `Every_dropped_batch_is_reported` in `BatchSequencerTests`; the new methods in the allocation test
- [ ] **Step 2: Run them.** Expected: they do not compile.
- [ ] **Step 3: Implement.** The decisions:
  - `OnPublish` stamps the arrival when `TimesRequests`. `HandleAsync` takes its own start; the wait is the
    difference. It records once, after the answer was handed over and before `SendHeld`, and with the outcome
    `error` when handling threw.
  - A room type that does not exist is `_OTHER` in every tag. The tag of a delivery is `attachments.Address.Type`,
    so nothing is parsed.
  - A copy counts when MqttWire took it (`TrySend` answered neither `NotOpen`, `Evicted` nor `TooLarge`) and the
    connection has an inbox. Replies and snapshots are no deliveries. One `Add` for each event and for each round of
    held events.
  - Not counted as a refusal: the three cases §5.2 names, and a client that went away while it was authenticated.
- [ ] **Step 4: Run the tests and the suite.** Expected: PASS.
- [ ] **Step 5: `docs/metrics.md`**: the meter, the table of reasons, and the table of §5.2 on reading the durations
  together. Changelog. **Commit.** `Report what the gateway does as metrics.`

### Task 6: the .NET client's instruments

**Files:**
- Create: `src/GrainWire.Client/Internal/ClientMetrics.cs`
- Modify: `GrainWireClient.cs` (`ReconnectLoopAsync`, `ResendCommandsLocked`), `Room.cs` (`RunSyncLocked`),
  `docs/metrics.md`, `CHANGELOG.md`
- Test: `tests/GrainWire.Tests/Client/ClientMetricsTests.cs`

**Interfaces:**
- Produces: `static class ClientMetrics`, meter `GrainWire.Client`: `Reconnected()`, `CommandResent()`, `Synced()`.

- [ ] **Step 1: Write the failing tests**, with `ScriptedGateway`. The meter is static, so the class is in a
  collection with `DisableParallelization = true`.
  - `A_reconnect_and_the_command_sent_again_after_it_count_once_each`: the connection is cut with one command
    unanswered; the first connect of the client counts nothing
  - `A_failed_attempt_to_reconnect_is_not_counted`
  - `A_sync_is_counted_when_it_is_sent`: `SyncAsync` twice at once counts one
- [ ] **Step 2: Run them** (fail to compile). **Step 3: Implement:** a command counts only when it is really
  published again on a connection.
- [ ] **Step 4: Run the suite.** Document, changelog. **Commit.** `Report the .NET client's reconnects, resent
  commands and syncs as metrics.`

---

# Part 3: what a silo knows of its rooms

### Task 7: complete summaries, what has the room's turn, and the log of problems

**Files:**
- Create: `Internal/Inspection/RoomProblem.cs`, `ProblemLog.cs`
- Modify: `RoomSummary.cs`, `RoomTable.cs`, `RoomGrain.cs`, `Hosting/GrainWireSiloExtensions.cs`
- Test: `tests/GrainWire.Tests/RoomSummaryTests.cs`, `ProblemLogTests.cs`, `MetricsAllocationTests.cs`

**Interfaces:**
- Consumes: Tasks 3 and 4.
- Produces:
  - `RoomSummary`: `IGrainContext Context`, `string? Incarnation`, `long CreatedAt`, `ActiveSince`, `LastActivity`
    (UTC ticks), `bool Stored`, `long Commands`, `Rejections`, `Problems`, `ProblemKind LatestProblemKind`,
    `string? LatestProblemName`, `long LatestProblemAt` (0: none); `void EnterTurn(TurnKind kind, string? name)`,
    `void LeaveTurn()`, `bool TryGetTurn(out TurnKind kind, out string? name, out long startedAt)`.
  - `enum TurnKind : byte { Create, Join, Command, Sync, Leave, Detach, Renew, History, Grace, Leases, Deadline,
    Execute }`; the name is the command's or the deadline's.
  - `RoomTable`: `long Commands`, `Rejections`, `Problems`, which never go down.
  - `[GenerateSerializer] sealed record RoomProblem` with `DateTimeOffset At`, `ProblemKind Kind`,
    `string RoomType`, `RoomId`, `string? Incarnation`, `string Name`, `string? Player`, `string ExceptionType`,
    `Message`, `StackTrace`; `static RoomProblem Create(...)` cuts.
  - `sealed class ProblemLog`: `void Add(RoomProblem)`, `IReadOnlyList<RoomProblem> OfRoom(string type, string id)`,
    `IReadOnlyList<RoomProblem> Latest(string? type, int limit)`, newest first. A singleton from `AddGrainWire()`.

- [ ] **Step 1: Write the failing tests.**
  - `Every_command_that_reached_the_room_counts_and_a_repeated_one_does_not`: ok, rejected, thrown, forbidden,
    unknown, not a member, stale and one repeated id: 7 commands, 5 rejections, 1 problem
  - `A_lease_renewal_is_not_activity`
  - `Each_kind_of_problem_is_kept_with_its_name_and_player`, a theory over the six kinds;
    `A_rejection_is_not_a_problem_wherever_it_is_thrown`, over command, each hook, `ExecuteAsync` and `GetSnapshot`;
    `An_unreadable_payload_is_not_a_problem`
  - `What_has_the_turn_is_named_while_it_has_it`, a theory: `hold` (`Command`, `hold`), a hanging `OnCreate`,
    `OnDeadline`, `ExecuteAsync`, and a page of history whose storage hangs (`SharedTestStorage` gets
    `HoldBlockReads`); afterwards nothing has it
  - `The_silo_keeps_the_latest_1000_problems_and_10_of_one_room`;
    `A_problem_is_at_most_4000_characters_with_a_message_of_500`; `A_problem_stays_after_its_room_closed`
  - `An_exception_with_no_stack_trace_or_whose_message_throws_is_still_kept`
  - `A_room_costs_at_most_256_bytes_in_the_table`: 100,000 summaries added between two `GC.GetTotalMemory(true)`, in
    the collection that does not run in parallel; `EnterTurn`, `LeaveTurn` and the counting join the allocation test
- [ ] **Step 2: Run them.** Expected: they do not compile.
- [ ] **Step 3: Implement.** The decisions:
  - `Begin` takes `(TurnKind kind, string? name = null)` and enters the turn; `End` leaves it. `IRoomGrain.History`
    enters and leaves by itself around its read, since it has no operation. While `OnCreate` and the creator's
    `OnJoin` run the kind is `Create`.
  - The turn's start is `Environment.TickCount64` and is written last, volatile; leaving writes 0. A reader takes
    the start, then the kind and name, then the start again, and reports no turn when it changed: such a room is not
    stuck.
  - Times are `long`, names are references. The summary keeps the latest problem's kind, name and time, never the
    `RoomProblem`, or the log's bound means nothing.
  - 4,000 characters is the sum of all the strings of a problem, room id and player included; the stack trace gets
    what is left. The log is one list under one lock; `Add` to a room that has 10 drops that room's oldest.
- [ ] **Step 4: Run the tests and the suite.** Expected: PASS. **Commit.**
  `Record what each active room is doing and what went wrong in it.`

### Task 8: the grain per silo

**Files:**
- Create: `Internal/Inspection/InspectionContracts.cs`, `RoomOrder.cs`, `SiloInspectorGrain.cs`,
  `SiloKeyedPlacement.cs`, `InspectorDirectory.cs`
- Modify: `Hosting/GrainWireSiloExtensions.cs`
- Test: `tests/GrainWire.Tests/RoomOrderTests.cs`, `SiloInspectorTests.cs`

**Interfaces:**
- Consumes: Task 7.
- Produces, all `internal`, records with `[GenerateSerializer]`:
  - `interface ISiloInspectorGrain : IGrainWithStringKey`, key `SiloAddress.ToParsableString()`, every method
    `[ResponseTimeout("00:00:05")]`: `Task<SiloOverview> Overview()`, `Task<SiloRooms> Rooms(RoomQuery query)`,
    `Task<SiloProblems> Problems(string? type, int limit)`.
  - `abstract record SiloAnswer`: `SiloAddress Silo`, `DateTimeOffset At`, `IReadOnlyList<PeerSilo> Peers`;
    `record PeerSilo(SiloAddress Silo, bool HasRooms, bool HasInspector)`.
  - `SiloOverview : SiloAnswer`: `IReadOnlyList<TypeCount> Types` (`Type`, `Rooms`, `Online`), `int Attention` (the
    rooms that need it, for the page's header in §6.9), `long Commands`, `Rejections`, `Problems`.
  - `SiloRooms : SiloAnswer`: `IReadOnlyList<RoomRow> Rooms`, `int Matched`. `SiloProblems : SiloAnswer`:
    `IReadOnlyList<RoomProblem> Problems`, `int Matched`.
  - `record RoomRow`: the summary of §6.1 with `string Type`, `string Id`, `SiloAddress Silo`, `TurnKind? Running`,
    `string? RunningName`, `long RunningMs`, `bool Stuck`.
  - `record RoomQuery(string? Type, string? Search, bool Attention, RoomSort Sort, int Limit)`;
    `enum RoomSort { Attention, Members, Commands, Newest }`.
  - `static class RoomOrder`: `const int StuckAfterMs = 5000`;
    `bool Matches(RoomSummary, RoomQuery, long nowTicks)`; `RoomRank Rank(RoomSummary, RoomSort, long nowTicks)` and
    `RoomRank Rank(RoomRow, RoomSort)`, the second for merging the silos' answers (Task 10);
    `RoomRow Row(RoomSummary, SiloAddress, long nowTicks)`;
    `(IReadOnlyList<RoomRow> Rooms, int Matched) Select(IEnumerable<RoomSummary>, RoomQuery, SiloAddress, long nowTicks)`.
  - `readonly record struct RoomRank(int Group, long Value, GrainId Room) : IComparable<RoomRank>`: one comparison for
    both. Ties go by the room's grain id, which is its type and id.

- [ ] **Step 1: Write the failing tests.**
  - `RoomOrderTests`, with summaries made by hand:
    `Stuck_rooms_come_first_longest_first_then_the_latest_problem_then_the_last_active`;
    `A_room_is_stuck_after_5_seconds_and_not_before`; `Attention_shows_only_stuck_rooms_and_rooms_with_problems`;
    `Search_finds_a_part_of_the_id_in_any_case`; one for each other order. Equal rooms are ordered by type and id,
    so that the list does not jump. `A_summary_and_its_row_rank_the_same`, over the orders
  - `An_unfiltered_question_with_a_small_limit_allocates_the_same_for_many_rooms_as_for_few`: limit 10, over 1,000 and
    over 100,000 summaries, `GC.GetAllocatedBytesForCurrentThread` around `Select`, for each order and once with a
    search that matches every room; `Matched` is the number of all. In the collection that does not run in parallel
  - `SiloInspectorTests`, on two silos: `Each_inspector_answers_for_its_own_silo` (asked from silo A, silo B and a
    client); `The_list_is_cut_to_the_limit_and_says_how_many_matched`; `A_silo_names_the_active_silos_it_knows`;
    `A_silo_that_is_gone_has_no_inspector` (the call throws);
    `Asking_for_an_inspector_never_asks_another_silo_where_it_is` (`InspectorDirectory.Lookup` returns null and
    `Register` returns the address it was given, and the grain's type is bound to that directory by name)
- [ ] **Step 2: Run them.** Expected: they do not compile.
- [ ] **Step 3: Implement.** The decisions:
  - `SiloKeyedPlacement` (strategy, `PlacementAttribute`, `IPlacementDirector`) parses the key and returns that silo
    when it is among `GetCompatibleSilos`, and throws `OrleansException` otherwise. The grain is `[Reentrant]` and
    throws when `ILocalSiloDetails` is not its key.
  - **A grain directory of its own.** Orleans asks the directory where a grain is before it places it, and the
    default directory is spread over the silos: one that hangs could hold up the first question to a healthy one.
    `InspectorDirectory : IGrainDirectory`, registered with `AddGrainDirectory` and named by `[GrainDirectory]`,
    knows nothing and asks nobody, so the placement director decides each time, always the same.
  - `Peers` come from `IClusterMembershipService.CurrentSnapshot` (status `Active`) and the silo's own cluster
    manifest. "Has rooms" means a grain type that starts with `gw-room-`; take the prefix from `RoomAddress`.
  - **Rows are made last.** `Select` walks the table once. It filters on the summary, counts the match, takes its
    rank once (a summary changes while it is read, and a comparison that changes breaks the order), and keeps the best
    `Limit` in a `PriorityQueue<RoomSummary, RoomRank>` of that size with the worst on top. Only what is left at the end
    becomes rows with strings, in the order of the ranks. The walk makes no string: the search compares the bytes of
    the grain id's key, which are ASCII (`RoomAddress.IsValidSegment`), and a search that is no valid segment matches
    nothing.
  - The limit is clamped to 1 to 500, and for problems 1 to 200.
- [ ] **Step 4: Run the tests and the suite.** Expected: PASS. **Commit.** `Let each silo answer for its own rooms.`

### Task 9: looking into a room

**Files:**
- Create: `Internal/Inspection/RoomLook.cs`
- Modify: `RoomGrain.cs`, `RoomSummary.cs` (one reference to the look that waits, one time),
  `InspectionContracts.cs`, `SiloInspectorGrain.cs`, `docs/rooms.md`, `docs/api-reference.md`, `CHANGELOG.md`
- Test: `tests/GrainWire.Tests/RoomLookTests.cs`

**Interfaces:**
- Produces:
  - Public, on `RoomGrain<TState>`: `protected virtual object? GetInspectedState() => State;`
  - `ISiloInspectorGrain` gets `Task<SiloRoom> Room(string type, string id)`. `SiloRoom : SiloAnswer`:
    `RoomDetails? Details`, null when the room is not active here.
  - `RoomDetails`: `RoomRow Room`, `IReadOnlyList<RoomProblem> Problems`, `LookOutcome Outcome`, `byte[]? State`,
    `int StateBytes`, `string? StateError`, `IReadOnlyList<MemberRow> Members` (`Player`, `Role`, `Presence`,
    `JoinedAt`, `Connections`), `int MemberCount`, `IReadOnlyList<DeadlineRow> Deadlines` (`Name`, `DueAt`),
    `int DeadlineCount`, `bool Truncated` (a row was left out or a text was cut), `long KeptEvents`.
    `enum LookOutcome { Ok, NoAnswer, StateFailed, StateTooLarge, StateHidden }`.
  - `interface IInspectedRoom { RoomDetails? Inspect(); }`, implemented explicitly by `RoomGrain<TState>` and called
    only inside the tick.
  - `sealed class RoomLook`: `static Task<RoomDetails?> At(RoomSummary summary, TimeSpan wait)`; null: not active; a
    timeout is the caller's `NoAnswer`.

- [ ] **Step 1: Write the failing tests.** These pin what was read in the source of Orleans and is not documented
  (§6.5).
  - `A_room_shows_its_state_members_deadlines_and_kept_events`, and changes nothing by it: no lease, no attached
    connection, no event, no save
  - `A_room_whose_handler_never_returns_gives_the_summary_after_2_seconds`
  - `Viewers_who_keep_asking_leave_one_look_waiting`: 20 looks at a room in `hold`, past two limits; after the
    release the room's `Inspect` has run once
  - `A_look_never_wakes_a_room`: deactivate the stored room between the lookup and the look: the answer is null, and
    no hook or deadline that was due has run (`DeadlineFailures` and the state stay). Run it 50 times, since it is a
    race.
  - `A_room_that_is_closed_and_created_again_never_gives_the_old_summary_with_the_new_state`: the incarnation of the
    row and the state agree, 50 times
  - `A_room_that_is_watched_still_goes_to_sleep`: its type has a collection age of a few seconds
    (`GrainCollectionOptions.ClassSpecificCollectionAge`, quantum 1 s), and it is looked at every 200 ms
  - `A_look_leaves_no_timer_behind`: after 100 looks the room holds none of them (weak references to the looks die
    after a collection)
  - `State_that_cannot_be_serialized_shows_why`, `GetInspectedState_that_throws_does_not_harm_the_room`,
    `A_room_can_hide_its_state`
  - `State_over_256_KB_is_not_sent_and_not_serialized_again_for_a_minute` (a counting serializer; the clock is the
    host's `TimeProvider`)
  - `At_most_500_members_are_listed_with_the_number_of_all`
  - `A_room_with_many_long_deadline_names_gives_a_bounded_answer`: 10,000 deadlines with names of 4,000 characters and
    the state hidden: the 100 that are due first, each name cut to 256 characters, `DeadlineCount` 10,000, `Truncated`,
    and the serialized `RoomDetails` under 700 KB. `Long_roles_do_not_push_the_answer_over_its_bound`: 500 members
    whose roles have 4,000 characters of three bytes each, beside state of nearly 256 KB and 10 full problems.
    `A_small_room_is_not_marked_as_truncated`
- [ ] **Step 2: Run them.** Expected: they do not compile.
- [ ] **Step 3: Implement.** The decisions:
  - The tick: `ITimerRegistry.RegisterGrainTimer(summary.Context, …, new GrainTimerCreationOptions { DueTime =
    TimeSpan.Zero, Period = Timeout.InfiniteTimeSpan, KeepAlive = false, Interleave = false })`, the registry from
    the activation's services. It can run before the call returns the timer, so whoever comes second of the two,
    under the look's lock, disposes the timer.
  - Whoever waits, waits for the tick's `TaskCompletionSource` (continuations asynchronous), for
    `IGrainContext.Deactivated`, and for 2 s, whichever is first. The look stays on the summary until its tick has
    run, and everyone who asks meanwhile gets that one.
  - `Inspect` starts no operation. It returns null when `Record.Exists` is false. The row is made in the same turn.
    State is `GetInspectedState()` through the room's serializer; null is `StateHidden`. After one over 262,144
    bytes the summary keeps the time until which the size alone is answered.
  - The lists are bounded before they are built: the first 100 deadlines by due time are picked with a
    `PriorityQueue` of that size, then members are added. A row is made only when the UTF-8 length of its cut texts
    still fits in what is left of 262,144 bytes. A text is never cut between the halves of a surrogate pair
    (`PayloadRejection` does the same). `StateError` is cut to 500 characters.
  - `RoomTypeInfo.EnsureNotInterleaving` reads the interfaces of a room: `IInspectedRoom` is no grain interface and
    passes.
- [ ] **Step 4: Run the tests and the suite.** Expected: PASS. If a test that pins Orleans fails, stop and take it
  to the owner: §6.5 rests on it.
- [ ] **Step 5: Documents** for `GetInspectedState` in `rooms.md` (next to "Private state") and `api-reference.md`
  (hooks), with its default and what it shows of a chat room. Changelog. **Commit.**
  `Look into a room without waking it or keeping it awake.`

### Task 10: asking the cluster, and what it costs while nobody looks

**Files:**
- Create: `Internal/Inspection/ClusterSilos.cs`, `ClusterInspector.cs`
- Modify: `docs/benchmarks.md`
- Test: `tests/GrainWire.Tests/ClusterInspectorTests.cs` (fakes), `ClusterInspectionTests.cs` (real nodes)

**Interfaces:**
- Consumes: Tasks 8 and 9.
- Produces:
  - `interface IClusterSilos { IReadOnlyList<PeerSilo> Known(); ISiloInspectorGrain InspectorOf(SiloAddress silo);
    }` and `sealed class ClusterSilos(IGrainFactory grains, IClusterManifestProvider manifest)`, which leaves out
    entries with `SiloAddress.IsClient`.
  - `sealed class ClusterInspector(IClusterSilos silos)`, `TimeSpan Limit { get; init; }` (3 s), each method with a
    `CancellationToken` last: `OverviewAsync()` → `ClusterOverview(IReadOnlyList<SiloOverview> Silos, MissingSilos
    Missing)`; `RoomsAsync(RoomQuery)` → `ClusterRooms(IReadOnlyList<RoomRow> Rooms, int Matched, MissingSilos
    Missing)`; `RoomAsync(string type, string id)` → `ClusterRoom(RoomDetails? Details, SiloAddress? Silo,
    MissingSilos Missing)`; `ProblemsAsync(string? type, int limit)` → `ClusterProblems(IReadOnlyList<RoomProblem>
    Problems, int Matched, MissingSilos Missing)`.
  - `record MissingSilos(IReadOnlyList<SiloAddress> NoAnswer, IReadOnlyList<SiloAddress> OlderVersion)` with
    `bool Any`.

- [ ] **Step 1: Write the failing tests.** With fake silos:
  - `Answers_are_merged_in_the_order_asked_for_and_cut_to_the_limit`;
    `A_room_two_silos_list_is_shown_once_by_the_later_activation`
  - `A_silo_that_hangs_costs_the_limit_once_and_is_named`, the same for one that throws: the others' answers are
    there
  - `A_silo_another_one_names_is_asked_too`; `A_silo_nobody_who_answered_knows_is_not_missing`;
    `When_nobody_answers_every_silo_is_missing`
  - `A_silo_without_rooms_is_not_asked_and_one_without_the_inspector_is_an_older_version`
  - `The_first_silo_that_has_the_room_is_the_answer_without_waiting_for_the_others`
- [ ] **Step 2: With real nodes:** `The_rooms_of_two_silos_are_listed_by_each_host`, a theory over a silo and a host
  that is only a client; `A_client_of_two_healthy_silos_reports_two_and_a_complete_answer`;
  `A_silo_that_started_after_the_client_is_found` (well under the manifest's minute);
  `A_stopped_silo_leaves_a_list_of_the_other`.
- [ ] **Step 3: Run them** (fail to compile), **implement**, run again with the suite. Each silo's limit counts from
  when it was asked; new silos are asked as soon as an answer names them. **Commit.**
  `Ask every silo for its rooms and merge the answers.`
- [ ] **Step 4: Measure** what parts 2 and 3 cost while nobody looks, by [the method](../step-7-measure-again.md):
  `main` from before part 1 against itself, then against this branch, `run --runs 3` each, same machine and session,
  the same benchmark source; once more with `DOTNET_GCDynamicAdaptationMode=0` for bytes allocated. Target (§9): no
  difference in latency or CPU beyond the older version's spread against itself.
- [ ] **Step 5: Write it up** in `docs/benchmarks.md` with the commits, the machine and every number relied on, the
  bytes of one summary (Task 7) included. A missed target goes to the owner before the pull request. **Commit.**
  `Measure what the room summaries and metrics cost.`

---

# Part 4: the dashboard

### Task 11: the package, its API and who may use it

**Files:**
- Create: `src/GrainWire.Dashboard/GrainWire.Dashboard.csproj` (like the Server's: `FrameworkReference` to ASP.NET
  Core, a reference to Abstractions, `page/**` embedded), `DashboardExtensions.cs`, `GrainWireDashboardOptions.cs`,
  `Internal/DashboardApi.cs`, `DashboardAccess.cs`, `AnswerCache.cs`, `PageFiles.cs`, `ApiModels.cs`; a placeholder
  `page/index.html`
- Modify: `GrainWire.slnx`, `tests/GrainWire.Tests/GrainWire.Tests.csproj`,
  `src/GrainWire.Abstractions/GrainWire.Abstractions.csproj` (`InternalsVisibleTo` for `GrainWire.Dashboard`)
- Test: `tests/GrainWire.Tests/DashboardApiTests.cs`, `DashboardAccessTests.cs`, `AnswerCacheTests.cs`

**Interfaces:**
- Consumes: `ClusterInspector`.
- Produces, public, in namespace `GrainWire.Dashboard`:
  - `static IServiceCollection AddGrainWireDashboard(this IServiceCollection services,
    Action<GrainWireDashboardOptions>? configure = null)`
  - `static IEndpointConventionBuilder MapGrainWireDashboard(this IEndpointRouteBuilder endpoints, string path =
    "/grainwire")`
  - `sealed class GrainWireDashboardOptions { public bool AllowAnonymousAccess { get; set; } }`
- Produces, internal: `sealed class AnswerCache(TimeProvider time)`: `Task<T> GetAsync<T>(string question,
  Func<CancellationToken, Task<T>> ask)`.
- Produces, JSON in camelCase, enums as kebab-case strings, times as ISO 8601 in UTC, a silo as its parsable
  address:
  - Every answer: `"missing": { "noAnswer": [silo], "olderVersion": [silo] }`.
  - `overview`: `cluster`, `silos: [{ silo, at, attention, commands, rejections, problems, types: [{ type, rooms,
    online }] }]`.
  - `rooms`: `matched`, `rooms: [room]`, a room being `type, id, silo, incarnation, createdAt, activeSince, stored,
    creating, members, online, commands, rejections, problems, lastActivity, running: { kind, name, seconds } |
    null, stuck, latestProblem: { kind, name, at } | null`.
  - `rooms/{type}/{id}`: `room`, `look` (§6.8), `state` (the JSON itself), `stateBytes`, `stateError`, `members`,
    `memberCount`, `deadlines`, `deadlineCount`, `truncated`, `keptEvents`, `problems`.
  - `problems`: `matched`, `problems: [{ at, kind, type, id, incarnation, name, player, exception, message,
    stackTrace }]`.

- [ ] **Step 1: Write the failing tests.**
  - `Outside_Development_the_page_and_the_API_answer_403_without_an_authorization_requirement`, for every path, with
    one log line that names `RequireAuthorization` and `AllowAnonymousAccess`; `In_Development_they_are_open`;
    `With_AllowAnonymousAccess_they_are_open`
  - `A_requirement_is_enforced_by_the_app` (401 or 403 from the app's own scheme, 200 for staff);
    `AllowAnonymous_on_a_group_around_the_page_leaves_it_closed`
  - `Every_answer_is_JSON_marked_no_store_and_only_GET_is_mapped`
  - `One_room_is_200_404_or_503`, a theory over the table of §6.8, with a fake `IClusterSilos`
  - `An_unknown_sort_or_a_limit_out_of_range_is_400` (a problem in JSON; the limits are the spec's)
  - `State_that_is_not_JSON_is_state_failed`; `GetInspectedState_is_what_the_API_returns`
  - `Without_the_trailing_slash_the_page_redirects_to_it_under_a_path_base_too`;
    `The_page_has_the_content_security_policy_and_nosniff`
  - `AnswerCacheTests`: `Requests_for_the_same_thing_share_one_fetch`; `An_answer_is_kept_for_1_second`;
    `The_101st_question_pushes_out_the_oldest`; `A_viewer_who_leaves_does_not_cancel_the_fetch_for_the_others`;
    `A_failed_fetch_is_not_kept`
- [ ] **Step 2: Run them.** Expected: they do not compile.
- [ ] **Step 3: Implement.** The decisions:
  - Access is checked by the handler wrapped around every endpoint: the request passes when the host is in
    Development, or the option is set, or the endpoint has `IAuthorizeData` and no `IAllowAnonymous` in its
    metadata. It is decided for each request, since conventions can be added after the mapping. A fallback policy of
    the app's is no requirement on the endpoint, so it does not open the page; `docs/dashboard.md` says so (Task
    13).
  - The policy: `default-src 'none'; script-src 'self'; style-src 'self'; connect-src 'self'; img-src 'self' data:;
    base-uri 'none'; form-action 'none'; frame-ancestors 'none'`.
  - The page is a fixed set of embedded files with their content types; nothing is looked up by a path from the
    request. State is parsed on the host before it is written into the answer.
  - The cluster's id comes from `ClusterOptions`. The host is not told apart: a silo and a client are the same to
    this code.
- [ ] **Step 4: Run the tests, the suite and `dotnet pack -c Release -o artifacts`** (the package holds the page,
  and depends on nothing but `GrainWire.Abstractions`). Expected: PASS. **Commit.**
  `Add GrainWire.Dashboard with its API, closed by default.`

### Task 12: the page

**Files:**
- Create: in `src/GrainWire.Dashboard/page/`: `index.html`, `style.css`, `app.js` (routes and polling), `views.js`
  (the three places), `api.js` (fetching), `rates.js`, `format.js`
- Modify: `samples/Chess/Chess.Server/Chess.Server.csproj`, `Program.cs` (the dashboard, mapped in Development only)
- Test: `samples/Chess/Chess.WebClient/e2e/dashboard.spec.ts`

**Interfaces:**
- Consumes: the JSON of Task 11.
- Produces: `rates.js`: `export class Rates { update(overview) }`, which returns
  `{ perSecond: number | null, partial: boolean }`; `api.js`: `export async function ask(path)`, which returns
  `{ status, body }` or `{ signedOut: true }`.
- URLs: `#/rooms?type=&search=&attention=&sort=`, `#/rooms/{type}/{id}`, `#/problems?type=`.

- [ ] **Step 1: Write the failing Playwright tests.** They run in the existing `npm run e2e`, against the chess
  server.
  - `an operator finds a game, opens it and sees a move arrive`: two players start a game; its row says 2 of 2
    online; after `e2` to `e4` the opened game's state shows the new position within 5 s, without a reload
  - `text a player typed is shown as text`: a player named `<img src=x onerror="window.hacked=1">` is in the members
    as that text, the page has no such image, `window.hacked` is undefined
  - `the link to a game opens it in a new window`; `the list can be used with the keyboard alone`;
    `nothing scrolls sideways at 360 pixels`
  - `an operator who is signed out is told so`: from the second poll on, `page.route` answers the API with a
    redirect to a login page, then with 401: "You are signed out" shows, the numbers are marked as old, and asking
    stops
  - `a silo that is missing is named and the totals are marked as partial`,
    `a stuck game shows what has been running`, `a game that is gone and one that may be there read differently`
    (404 and 503), each with a routed answer
  - `the page asks nothing while its tab is hidden`
  - The rate, with the shipped file loaded in the page (`import("/grainwire/rates.js")`): one silo from 100 to 160
    commands in 2 s is 30; a new silo, one with a new generation and one that was missing are left out of one round;
    a silo that leaves never makes it negative; the same answer twice keeps the last rate; with nothing to compare
    it is null and shows as "–"
- [ ] **Step 2: Run them.** `npm run e2e` in `samples/Chess/Chess.WebClient`. Expected: the new file fails,
  `chess.spec.ts` passes.
- [ ] **Step 3: Build the page** after the sketch of §6.9. The decisions:
  - Text reaches the page through `textContent` and attributes set by property only. No `innerHTML`, no inline
    script or style.
  - `fetch` with `redirect: "manual"`; an opaque redirect, a 401, a 403 or a body that is not JSON is "signed out".
    A network error keeps the last numbers, marked as old, and asks again.
  - One request of a kind at a time: the next is asked 2 s after the last was answered. Rows are updated in place,
    so the focus and the selection stay where they are.
  - Colours in custom properties for light and dark (`prefers-color-scheme`); stuck and failing are told by words
    and a symbol, not by colour alone. Ages are counted from the silo's `at`, not from the browser's clock.
  - State is shown as indented JSON. For each `look` other than `ok` the page says in words what came of it, with
    the size or the error. A list that was cut says how many there are ("100 of 10,000").
- [ ] **Step 4: Run them again**, and look at the page in a browser in light, in dark and at 360 pixels. Expected:
  PASS. **Commit.** `Add the dashboard's page and use it in the chess sample.`

### Task 13: the documents

**Files:**
- Create: `docs/dashboard.md`
- Modify: `docs/security.md`, `docs/hosting.md`, `README.md`, `CHANGELOG.md`, `AGENTS.md` (map and the list of
  packages), `samples/Chess/README.md`

- [ ] **Step 1: Write `docs/dashboard.md`:** adding it, with the line that it shows all of a room's state, private
  messages in a chat room included, and `GetInspectedState` right beside it; who may open it (an authorization
  policy, a cookie scheme next to bearer tokens, a proxy or a private port; that a fallback policy alone does not
  open it); in which host it can run; what a stuck room and a problem are, and their limits; what "did not answer"
  means, with the one case the page cannot help: a host that is only a client reaches the cluster through its silos,
  so one that hangs can make others look silent too; the HTTP API with its statuses.
- [ ] **Step 2: The other documents:** `security.md` gets an item in "Before you go live" and a section;
  `hosting.md` the dashboard in each setup, a rolling upgrade included; README the package and the page; the
  changelog the new package.
- [ ] **Step 3: Check** that every snippet compiles in a scratch app outside the repository, and every link
  resolves. **Commit.** `Document the dashboard.`

### Task 14: what looking costs

**Files:**
- Modify: `bench/GrainWire.Bench/GrainWire.Bench.csproj`, `Program.cs`, `LoadOptions.cs`, `BenchRooms.cs`,
  `docs/benchmarks.md`
- Test: `tests/GrainWire.Bench.Tests/LoadOptionsTests.cs`

**Interfaces:**
- Produces: `run` gets `--look` (the first gateway maps the dashboard with `AllowAnonymousAccess`; the driver asks
  for the list and for one room every 2 s) and `--failing` (every room's first player also sends the new command
  `fail`, which throws, every 2 s; those are not in the latency figures). The reference to the Dashboard is
  conditional on its project existing, with a constant `DASHBOARD`, so that the benchmark still builds against older
  versions; without it `--look` is refused with a message.

- [ ] **Step 1: Test and implement the options** (`Look_without_the_dashboard_is_refused`,
  `The_defaults_neither_look_nor_fail`, `Failing_does_not_need_the_dashboard`). **Commit.**
  `Add looking and failing rooms to the benchmark.`
- [ ] **Step 2: Measure** three runs each, same machine and session: nobody looking on `main` from before part 1
  (twice, for the spread) and on this branch; `--look`; `--failing` alone; `--look --failing`. All with the same
  workload, and each set once more with `DOTNET_GCDynamicAdaptationMode=0` for bytes allocated. Looking at healthy rooms
  is `--look` against nobody looking; looking at failing ones is `--look --failing` against `--failing`, since throwing,
  logging and keeping the problems cost by themselves. Targets (§9): the first as in Task 10; at most 8 MB for the
  problems of the silo in both failing runs, taken from a heap dump as `idle --gcdump` does. What looking costs is
  reported, not judged.
- [ ] **Step 3: Write it up** in `docs/benchmarks.md`, with the commits, the machine, the method and every number. A
  missed target goes to the owner. **Commit.** `Measure what looking at the rooms costs.`
