# A step that runs around every command of a room (plan)

**Issue:** [#50](https://github.com/mo-esmp/grainwire/issues/50). Builds on #47 (commands from server code), whose
commands go through the same step.

**Status:** approved by the owner on 2026-12-20 and built in the pull request for the issue. The notes marked
*As built* say where the code differs from the plan. The design it amends:
[2026-12-20-command-filters-amendment-design.md](../specs/2026-12-20-command-filters-amendment-design.md).

**Goal:** a room developer writes once what has to happen for every command (an audit entry, a limit per player, a
trace span, a check), for one room type or for all of them, and no handler has to remember to call it.

```csharp
// For every room type, or for one: a service, registered once on the silo.
silo.AddGrainWire(gw => gw
    .AddCommandFilter<AuditFilter>()                 // every room type
    .AddCommandFilter<SlowCommandLimit>("chess"));   // one room type

public sealed class AuditFilter(IAuditLog log) : IRoomCommandFilter
{
    public async Task<object?> InvokeAsync(CommandContext command, Func<CommandContext, Task<object?>> next)
    {
        if (command.Sender.IsServer) { return await next(command); }
        object? result = await next(command);                    // the handler; a Reject passes through as an exception
        command.SendTo(command.Sender, "audited", command.Name); // through the outbox: sent only if the command commits
        return result;
    }
}

// Inside one room class (or a base class of several): a hook, with the room's state at hand.
protected override Task<object?> AroundCommand(CommandContext command, Func<CommandContext, Task<object?>> next)
{
    if (command.Name == "analyse" && !_limit.TryTake(command.Sender, Now))
    {
        Reject("Too many analyses. Try again in a minute.", "too-many");
    }

    return next(command);
}
```

**Base branch:** `main`. **Tech stack:** .NET 10, C# 14, Orleans 10, xUnit. No new package dependency. No wire
format change, so `docs/protocol.md`, `docs/protocol-golden`, the gateway, both clients and the samples do not change.

## Decisions

1. **Both: a hook on `RoomGrain` and a registered service, with one shape.** The issue asks which. Each covers what
   the other cannot:
   * A **registered filter** (`IRoomCommandFilter`) is for what knows nothing about a room's state and applies to
     many room types: an audit log, tracing, a check on the sender. A library can ship one, and an app adds it
     without touching its room classes. It is one instance per silo, as Orleans' own grain call filters are, so it
     runs for many rooms at once: it must be thread-safe and keeps nothing per room.
   * The **hook** (`protected virtual AroundCommand` on `RoomGrain<TState>`) is for what needs the room: its `State`,
     its members, fields of the activation. A limit per player is the example: its counters belong to one room, and
     in the room they need no lock and no cleanup. A base class shared by several room types gives them one hook.
   * Both take the same two parameters and return the same thing, so the docs explain one idea. A hook only would
     force a base class on every room for an audit log or a trace; a service only would have to be handed the
     room's state as `object`, or would keep per-room counters in a shared dictionary that needs locks and eviction.
   * **Why not Orleans' own grain call filters** (`IIncomingGrainCallFilter`, on the silo or on the grain). An app
     can use one today, and it wraps the grain call `IRoomGrain.Command`, which is the wrong place for every point of
     the issue:
     * It runs *outside* the room's operation: before `Begin`, before the state copy and the outbox scope. A
       `Broadcast` there throws ("only while the room is handling a command"), so nothing it does is tied to the
       commit, and nothing it changes is rolled back.
     * It runs *before* the room's checks and de-duplication: for a sender who is not a member, for a role that is
       refused, for an unknown command, and again for every retry that is answered from the record. An audit entry
       or a limit there counts commands that never ran.
     * It sees the protocol types, not a command: `CommandRequest` with the payload as bytes and no member or role,
       and a separate `ServerCommandRequest` for the two server methods. To refuse, it has to build a `RoomReply`
       itself; a `Reject` there is an exception that reaches the gateway as a failed call.
     * It is not free when unused elsewhere: a silo-wide filter runs on every call to every grain (joins, syncs,
       lease renewals, the app's other grains). The benchmark's own `GrainCallCounter` is such a filter, and only
       the `drops` workload starts a silo with it for that reason.
     It stays available for what it is good at: something around the whole call, such as tracing a request across
     grains.
2. **Commands only. Not `ExecuteAsync`, not the hooks.** The step wraps what the issue names: something with a
   name, a sender and data. That is every command that runs: a member's, one from server code (`SendAsync` and
   `Post`, sender `PlayerId.Server`), with a declared handler or through `OnCommand`. It does not wrap:
   * `OnCreate`, `OnJoin`, `OnRejoin`: they have claims and a `JoinResult`, not a name and a reply, and each is
     already the one place for its question.
   * `OnPresenceChanged`, `OnPlayerLeft`, `OnDeadline`: no sender and no data.
   * `ExecuteAsync`: it is the room's own code calling itself from a grain method or a timer. Whoever wrote it can
     call the common step there, and it has no command name to show a filter.
   * The user channel's notices (#48): no handler runs for them at all.
   A filter that had to serve all of these would switch on a kind first and find most fields empty. A later issue
   can add a step for joins as its own interface without changing this one.
3. **Where it runs in the pipeline: around step 4, inside the handler's guarded scope.** After the room's own
   checks (the room exists, incarnation, membership, the handler's `From` and `Roles`, unknown command) and after
   de-duplication; inside the state copy and the outbox scope the handler runs in. So:
   * A command the room refuses up front never reaches a filter, and neither does a retry answered from the
     record. An audit log gets one entry for a command that ran, and a limit does not count retries.
   * `Reject` from a filter is the handler's `Reject`: the reply is `rejected` with the code, the state copy is
     restored, the outbox is dropped, nothing is remembered for retries.
   * What a filter sends lands in the handler's own outbox scope. It is sent only when the whole command commits:
     dropped when the handler rejects or throws, and when the save fails. This is the existing `Scope`, so there is
     no new way to send.
   * No interleaving: the filter is awaited in the room's turn, between the same `Begin` and `End`. What a filter
     awaits, the room waits for, as for a handler.
   * An exception from a filter fails the command as one from a handler does: `handler-error`, a recorded problem
     under the command's name, rollback as the room's `RollbackMode` says.
4. **What a filter sees and can do: `CommandContext`** (public, sealed, internal constructor; named like
   `JoinContext` and `CreateContext`):
   * `Name`, `Sender` (`PlayerId`; `IsServer` for server code), `Data` (`RoomPayload`: `As<T>()` and `Raw`),
     `Room` (`RoomAddress`), `Member` (`RoomMember?` with role and presence; null for the server), `CommandId`
     (null when the client sent none) and `HasHandler` (false when the command goes to `OnCommand`, where the name is
     the client's and must not become a metric tag).
   * `Broadcast(...)` and `SendTo(...)`, with the signatures the room has, into the outbox.
   * `Reject(reason, code)`.
   * `next(command)` runs the rest and returns the handler's return value. A filter may return something else, which
     becomes the reply's data, or not call `next` at all: the handler then does not run, and the command succeeds
     with what the filter returned (and commits, and is remembered for retries, like any success).
   * Not on it: the room's state. A step that needs the state is the hook (decision 1).
5. **Registration: two methods on `GrainWireSiloBuilder`.** `AddCommandFilter<TFilter>()` for every room type and
   `AddCommandFilter<TFilter>(string roomType)` for one. Each registers `TFilter` as a singleton (`TryAdd`, so the
   app's own registration wins) and appends the type to an internal list on `RoomOptions`, through the same
   `ConfigureAll` / `Configure(roomType)` the builder uses for options. Nothing public is added to `RoomOptions`.
   * **Order:** filters run in the order they were added, whichever method added them; the first is the outermost.
     The room's own `AroundCommand` is the innermost, next to the handler. A type added twice runs once, at its first
     position.
   * **Fail at startup:** `RoomGrainValidator` already visits every room class when the silo starts. It will also
     build each room type's options there, which resolves its filters, so a filter with a missing dependency stops
     the silo at startup and not at the first command. *As built:* this builds the options of every room type at
     startup, with or without filters, so a `ConfigureRoom` callback that throws now stops the silo too
     (`CHANGELOG.md` says so).
   * `AddCommandFilter<T>()` also reaches the user channel's options (`ConfigureAllRooms` does), but the channel
     takes no commands, so no filter ever runs there.
6. **Built once per room type, not per command.** The filters of a room type are resolved once, when its
   `RoomOptions` are first built (an `IPostConfigureOptions<RoomOptions>`), and chained there into one delegate:
   each link holds its filter and the next link. `next` takes the context as its argument, which is what lets the
   chain be shared by every room and every command of the type with no closure per call. The grain reads it from
   the `RoomOptions` it already holds, so a room activation gets no new field. *As built:* the post-configure step
   (`CommandFilterSetup`) is registered by the first `AddCommandFilter`, so a silo with no filter builds its options
   exactly as before. A room type with no registered filter whose class overrides `AroundCommand` uses one shared,
   static chain (`CommandFilterChain.Empty`).
7. **Guards against the misuse a filter can cause.**
   * `next` called twice in one command throws `InvalidOperationException` (the command fails with `handler-error`):
     a handler must not run twice in one operation. The context counts how far the chain has gone, one `int`.
   * The context ends with its command. `Broadcast` or `SendTo` on a context kept past the call throws
     `InvalidOperationException`; without that check it would write into whatever command the room runs next.
     Reading its properties stays allowed, so a filter can hand it to a logger. *As built:* `Member` throws too,
     since it reads the room; and a kept `next` throws. Nothing ends the context: it holds the outbox scope its
     command began in, and is over as soon as the room is no longer in that scope. An explicit end would have
     needed a `try`/`finally` around the chain, which is an `await` more for every filtered command (measured
     below). *After the review of PR #63:* that left a hole. A step can return, or reject, while the `next` it called
     still runs (`next(command).WaitAsync(token)` and a rejection when the wait is cancelled): the room ended the
     command, and the handler ran on into whatever the room did next, with its changes kept and its events in the
     next command's outbox. Now the room waits, inside the command, for everything the command started: the
     handler, the room's `AroundCommand` and every filter after the first, whose tasks the context keeps. The wait
     is in `Guarded` (`LeaveCommandAsync`), which has an `await` and a `try`/`catch` already, so it is still no
     `await` more; the grain holds the running command's context in one field for it. `Guarded` also ends the
     context there, before it commits or undoes, so nothing can begin a step afterwards. A step that left something
     running is logged as a warning.
   * `RollbackMode.None` trusts a rejection to have changed nothing. A filter that rejects *after* `next` returned
     breaks that: the handler has changed the state. The room knows the handler ran (one flag on the operation,
     read only on the failure path), and then treats the rejection as it treats an unreadable payload today: not
     trusted, so a room with storage reloads its saved state. With the default `RollbackMode.Copy` the copy is
     restored either way. *As built:* the flag is on the command's outbox `Scope`, not on the operation, so that it
     cannot change what a rejection in a presence hook means later in the same operation. Only a room with
     `RollbackMode.None` sets it, in a wrapper around the chain (`RunUntrustedAsync`) that the other rooms do not
     go through. An in-memory room has nothing to reload: it keeps what the handler changed and logs a warning.
     *After the review of PR #63:* "the handler ran to its end" missed two cases. The room's `AroundCommand` can
     change the state and return without calling the handler, and a filter can catch another exception of the
     handler and reject in its place. The rule is now about the room's own code, the handler and `AroundCommand`:
     a rejection is trusted only if neither of them ran to its end or failed with anything but a rejection of its
     own. The context keeps both tasks and decides it when the command ends (`MayHaveChangedState`), on the
     failure path only, and the wrapper is gone.
8. **Not in this change (say if you want it in):** a filter learns the handler's outcome, not the commit's. For an
   in-memory room they are the same. For a room with storage, a save can still fail after the filter returned, and
   the client's retry then runs the command, and the filter, again. An audit filter that writes to its own store can
   therefore hold an entry for a command that was not committed. What goes through the outbox is exact. An
   after-commit callback on the context (`command.OnCommitted(...)`) would close this and is small to add, but it is
   a second concept, and the issue does not ask for it.

Names are easy to change before the code exists: `IRoomCommandFilter.InvokeAsync`, `AroundCommand` (no `Async`
suffix, like `OnJoin` and `OnCommand` beside it), `CommandContext`, `AddCommandFilter`.

## Performance and memory

The command path is what the benchmark measures, and the issue's third requirement is that the step costs nothing
when none is set.

* **No filter and no hook: two reads, nothing allocated, nothing larger.** Per command: one null check of the
  chain on the room type's `RoomOptions` and one read of `RoomTypeInfo.OverridesAroundCommand` (computed once per
  class, like `OverridesOnRejoin`). Both are on objects the grain already holds.
  * The handler's closure (`Guarded(async () => ...)`) keeps its four fields: the filtered path is a separate method
    (`RunFilteredAsync(request, handler)`), called from the same lambda with the variables it captures today.
  * The lambda's state machine does not grow: the new `await` is of a `Task<object?>`, like the two it has, so the
    compiler reuses the awaiter field, and the context is a local of the separate method, not of the lambda.
  * `RoomGrain` gets no new field, so a room activation is the same size. `Operation` gets one `bool` beside its
    three (in the padding).
  * Checked as #47 was: the closure's fields and the sizes of the state machines by reflection on the Release
    build, before and after, with the numbers in the PR.
* **With a filter or a hook, per command:** one `CommandContext` (about 48 bytes: the room, the request, the
  handler, the stage) and the state machine of `RunFilteredAsync` when something in the chain awaits. No delegate
  and no closure per command or per filter (decision 6). `Room` and `Member` are built only when a filter reads them
  (`Member` allocates a `RoomMember`, as `FindMember` does). The context is not pooled: a filter may keep it for its
  log, and a reused one would then show another command's data.
  *As built:* the context is 80 bytes (it also holds its scope, the tasks of the handler and of the room's
  `AroundCommand`, and a reference for the tasks of the filters after the first, which is null with one filter),
  and there is no `RunFilteredAsync`: the chain's task goes straight to the pipeline's one `await`. The first
  version had two async methods on this path (one to end the context, one to note that the handler ran), and each
  cost a handler that awaits about 320 bytes in a grain. Measured on an in-process test cluster, 20,000 commands a
  set, medians of five sets, as the difference to the same room with no step:

  | Step | Handler that returns at once | Handler that awaits |
  |---|---|---|
  | First version: a filter that passes the command on | +56 B | +656 B |
  | As first submitted: a filter that passes the command on | +70 B | +72 B |
  | As first submitted: the room's own `AroundCommand`, passing on | +63 B | +64 B |
  | As built: a filter that passes the command on | +88 B | +88 B |
  | As built: the room's own `AroundCommand`, passing on | +79 B | +80 B |
  | As built: a filter that is itself `async` and awaits `next` | +160 B | +376 B |

  The 16 bytes between "as first submitted" and "as built" are the two references the review's fixes added to the
  context. The last row is the filter's own `async` method, which no design can take away. A room with
  `RollbackMode.None` pays the same as any other: the wrapper it went through at first is gone.
* **Per room type:** the chain, built once: one small object and one delegate per filter. **Per room activation:**
  nothing. **Per silo:** one instance of each filter.
* **Nothing unbounded** is added: no queue, no set. What a filter keeps is the filter's.
* **Measured before the PR,** as `AGENTS.md` asks: `bench/GrainWire.Bench run --rooms 1000 --members 200 --seconds 15
  --runs 3` on `main` twice and on the branch, same machine and session; bytes allocated from sets with
  `DOTNET_GCDynamicAdaptationMode=0`, latency and CPU from sets with the default collector, with a `main` set after
  the branch's because CPU drifts in this container. The benchmark's rooms set no filter, so this measures the claim
  "nothing when none is set". The cost of one pass-through filter is measured too (bytes per command, with and
  without it) and reported, not claimed in advance.
  *As built, by reflection on the Release build, `main` and the branch:* the handler's closure has the same four
  fields, its state machine is 32 bytes on both, `RunCommandAsync`'s is 136 bytes on both, `Guarded`'s 88 bytes on
  both, and `Scope` has one `bool` more beside the one it had, in the same 64 bytes. `RoomGrain` has 30 fields
  where `main` has 29: the reference to the running command's context, 8 bytes for each active room, which the
  review's first fix needs. So a room with no step pays per command what it paid: two reads to find that it has
  none, and in `Guarded` one read of that field, which is null.
  *As built, the benchmark,* measured again after the review's fixes: one 4-core Linux container (Ubuntu 24.04,
  .NET 10.0.16), not the machine of the reports; `run --rooms 1000 --members 200 --seconds 15 --runs 3`; every
  figure is the median of three runs; `main` is abe1c5c and the branch is 5ca86fb, which holds that `main`. No
  command failed and no delivery was missing in any set.

  | Allocated (MB), `DOTNET_GCDynamicAdaptationMode=0` | main | branch | main |
  |---|---|---|---|
  | Small rooms: gateways | 39.4 | 39.8 | 39.3 |
  | Small rooms: silo | 128.8 | 128.8 | 128.9 |
  | Big room, events: gateways | 12.4 | 12.4 | 12.4 |
  | Big room, events: silo | 59.6 | 59.6 | 59.6 |
  | Big room, joining: gateways | 66.0 | 66.4 | 66.4 |
  | Big room, joining: silo | 143.0 | 142.7 | 142.4 |

  | Default collector, in the order run | main | main | branch | main | branch | main |
  |---|---|---|---|---|---|---|
  | Small rooms: request to reply p50 (ms) | 1.1 | 1.0 | 1.1 | 1.2 | 1.3 | 1.3 |
  | Small rooms: request to reply p95 (ms) | 3.7 | 4.4 | 5.6 | 3.8 | 3.2 | 4.0 |
  | Small rooms: request to reply p99 (ms) | 14.4 | 9.2 | 13.1 | 11.0 | 9.4 | 8.5 |
  | Small rooms: gateways CPU (s) | 8.0 | 8.2 | 8.1 | 7.9 | 8.2 | 8.7 |
  | Small rooms: silo CPU (s) | 5.3 | 5.2 | 5.3 | 4.9 | 5.3 | 5.4 |
  | Big room: request to reply p50 (ms) | 4.3 | 4.4 | 5.3 | 4.5 | 4.7 | 4.5 |
  | Big room: request to reply p95 (ms) | 7.5 | 7.5 | 8.2 | 7.0 | 7.7 | 7.4 |
  | Big room: request to reply p99 (ms) | 14.3 | 22.7 | 12.8 | 10.3 | 15.1 | 20.2 |
  | Big room, events: gateways CPU (s) | 2.2 | 2.0 | 2.4 | 2.0 | 2.2 | 2.2 |
  | Big room, events: silo CPU (s) | 0.7 | 0.7 | 0.8 | 0.7 | 0.8 | 0.8 |

  Bytes allocated are the same: the gateways' 39.8 MB for the small rooms is 0.4 MB above `main`'s two sets, and
  the gateways run no code of this change. For the small rooms the branch's latency and CPU lie within what `main`'s
  four sets span, but for the 5.6 ms p95 of its first set, which its second set (3.2 ms) did not repeat. For the
  big room the branch's p50 and p95 were above `main`'s four sets in both of its sets (p50 5.3 and 4.7 ms against
  4.3 to 4.5 ms), which is more than `main` differs from itself, so the big room was run again alone
  (`--only big`, whose figures are not those of the full run), three sets each, branch first, in turns:

  | Big room alone, default collector, in the order run | branch | main | branch | main | branch | main |
  |---|---|---|---|---|---|---|
  | Request to reply p50 (ms) | 6.4 | 6.4 | 6.0 | 5.6 | 6.9 | 6.2 |
  | Request to reply p95 (ms) | 15.5 | 13.8 | 16.4 | 15.6 | 13.8 | 16.9 |
  | Request to reply p99 (ms) | 37.1 | 39.9 | 39.0 | 36.1 | 37.8 | 32.8 |
  | Events: gateways CPU (s) | 4.4 | 4.7 | 4.5 | 4.6 | 4.4 | 4.2 |
  | Events: silo CPU (s) | 2.8 | 2.8 | 2.8 | 2.9 | 2.9 | 2.9 |

  There the two overlap in every row: p50 6.0 to 6.9 ms against 5.6 to 6.4 ms, p95 13.8 to 16.4 ms against 13.8 to
  16.9 ms, and the same CPU. So no difference is shown for a room with no step, in bytes, latency or CPU. The big
  room's latency is the noisiest figure in this container: it sends 75 commands in a run.

  The pull request as first submitted (05e74dc against `main` at b2fc992) was measured the same way, with the same
  result: the same bytes (silo, small rooms: 128.7, 128.8 and 128.8 MB), and the branch's latency and CPU within
  the spread of four `main` sets.

## Steps

1. **Public API** (`src/GrainWire.Abstractions/RoomApi/`): `IRoomCommandFilter`, `CommandContext`; the virtual
   `AroundCommand` on `RoomGrain<TState>`; `AddCommandFilter` (two overloads) on `GrainWireSiloBuilder`. XML docs on
   all of it, saying what a rejection, a second `next` and a kept context do.
2. **Internals** (`Internal/`): `CommandFilterChain` (links and the build), the post-configure that resolves the
   filters of a room type, the internal list and the built chain on `RoomOptions`, `OverridesAroundCommand` on
   `RoomTypeInfo`, the validator's build of each room type's options at startup.
3. **The pipeline** (`RoomGrain.cs`): the branch in the guarded lambda, `RunFilteredAsync`, an internal interface
   the context calls back through (`Broadcast`, `SendTo`, the hook, the handler), the handler-ran flag and its
   one use in `Guarded`'s failure path.
4. **Tests** (below), written with each step.
5. **Docs** in the same pull request: `docs/rooms.md` (a section under Commands, and step 4 of "Every command runs
   like this"), `docs/api-reference.md` (hooks, setup, the two types), `CHANGELOG.md`, a dated amendment design
   `docs/specs/2026-12-20-command-filters-amendment-design.md` for sections 7.8 and 7.12 of the design, and this plan
   as `docs/plans/2026-12-20-command-filters.md` with "as built" notes.
6. **Measure** (above), then the full local run: `dotnet build -c Release` with 0 warnings, `dotnet test -c Release`,
   and the TypeScript client's `npm run typecheck` and `npm test` (its integration tests start the test host, which
   compiles the shared test rooms). The browser tests are not needed: no sample, client, gateway or dashboard file
   changes.
7. **Pull request** `#50 - Add a step that runs around every command of a room`, `Closes #50`; then watch it, fix
   the valid review comments and resolve their threads.

## Tests

A new `RoomCommandFilterTests`, through the grain interface with the fake gateway, on the shared test cluster
(the filters are registered in its silo for test room types of their own):

* A filter sees the name, sender, data, member's role and command id, for a declared handler and for `OnCommand`.
* A filter's `Reject` answers `rejected` with its code; the handler did not run; nothing is sent; the state is as
  before.
* What a filter sends arrives when the command commits, and never when the handler rejects, when it throws, or
  when the save fails (with the failing storage of the persistence tests).
* Order: filters in the order added, the hook innermost; a filter for one room type does not run for another.
* No filter runs for `not-member`, a forbidden role, a wrong `From`, an unknown command, a stale incarnation, or a
  retry answered from the record (the filter ran once, the retry gets the first result).
* A command from server code, sent and posted, reaches the filter with `PlayerId.Server`.
* A filter that throws: `handler-error`, a recorded problem, the state restored.
* A filter that does not call `next`: the handler does not run, the reply carries the filter's value, a retry gets
  it again. A filter that returns another value replaces the handler's.
* `next` twice fails the command and leaves the state as before. A context used after its command throws.
* `RollbackMode.None`: a rejection after `next` is not trusted (reload with storage); one before `next` is.
* The hook: an override in a base class is found; it reads and changes `State`; its change is undone when the
  command is rejected.
* Joins, deadlines, `ExecuteAsync` and user channel notices call no filter.
* Startup: a filter whose dependency is missing fails when the options of its room type are built.
* The existing suite, unchanged, is the test that a room with no filter behaves as before.

*As built:* the tests are in `RoomCommandFilterTests` (the pipeline, on the shared cluster, where filters are
registered for room types of their own, so that every other room of that cluster still runs with none) and
`CommandFilterRegistrationTests` (registration, order, the chain's guards and the startup check without a cluster;
and a filter for every room type, with a user channel beside it, on a cluster of its own). The test rooms and
filters are in `Support/FilterRooms.cs`.

## Decided by the owner

On 2026-12-20 the owner approved the plan as written: both a hook and a registered service (decision 1), commands
only (decision 2), and no after-commit callback in this change (decision 8). He asked why the step is not built on
Orleans' own call filters; the answer is in decision 1.
