# Let code outside a room send it a command (plan)

**Issue:** [#47](https://github.com/mo-esmp/grainwire/issues/47). Needed by #48 (a channel for each user).

**Goal:** server code (a Web API endpoint, a background job, another grain) sends a room a named command with one
call. The command goes through the room's own `[OnMessage]` handlers and the same pipeline as a client's command:
validate, de-duplicate, copy, run, commit, then send. The room stays the authority: it decides what the command does
and whether the server may send it at all.

```csharp
RoomCommandResult result = await rooms.SendAsync(new RoomAddress("chess", gameId), "admin-close", new { reason }, cancellationToken: ct);
rooms.Post(new RoomAddress("inbox", username), "activity", notice); // one-way
```

**Base branch:** `main`. #46 (PR #53, connection expiry) changes the gateway's connect path and the clients only;
this issue changes the room pipeline and adds a server-side API, so it is independent of it. The one shared file is
`CHANGELOG.md`, where both add entries.

**Tech stack:** .NET 10, C# 14, Orleans 10, xUnit. No new package dependency. No wire format change, so
`docs/protocol.md`, `docs/protocol-golden` and the two clients do not change.

## Decisions

1. **The API.** A public, sealed-implementation service `IRoomCommands` in `GrainWire.Abstractions` (root namespace
   `GrainWire`), registered by `AddGrainWire` on the silo and by `AddGrainWireClient` on an Orleans client, so it
   works inside a silo, in a standalone gateway and in any app with an `IClusterClient`.
   *As built:* `AddGrainWireClient` was a no-op in `GrainWire.Server` (`GrainWireGatewayExtensions`), which cannot
   be where an app that is only an Orleans client gets the service: that app would need the gateway package, and the
   implementation is internal to `GrainWire.Abstractions`. It moved to `GrainWire.Abstractions` as
   `GrainWireClientExtensions.AddGrainWireClient(this IClientBuilder)` in namespace `GrainWire` (Orleans' `IClientBuilder`
   is in `Orleans.Core`, which the package already references). It registers `IRoomCommands` and the default
   `IRoomSerializer` with `TryAdd`. A second method of the same name in `GrainWire.Server` would make every call
   ambiguous in a file that imports both namespaces, so the old one is removed; nothing has been published, and the
   change is listed as breaking in `CHANGELOG.md`. Every caller in the repository (tests, benchmark) already imports
   `GrainWire`, so the benchmark still builds against older gateways. The methods:
   * `Task<RoomCommandResult> SendAsync(RoomAddress room, string name, object? data = null, string? commandId = null, CancellationToken cancellationToken = default)`
     waits for the outcome.
   * `void Post(RoomAddress room, string name, object? data = null)` is one-way: it returns once the call is handed to
     Orleans and never throws for the room's outcome (argument checks still throw). Backed by an Orleans `[OneWay]`
     grain method, so the room sends no reply at all.
   * The payload is serialized by the caller with the `IRoomSerializer` from DI, exactly as a client's payload
     reaches the room as bytes. An app with a custom serializer on the silo registers the same one on its Orleans
     client (documented).
   * Argument checks throw (`ArgumentException`): room type, room id and command name must pass
     `RoomAddress.IsValidSegment`; a command id is 1 to 128 characters, the gateway's own limit. A token that is
     already canceled throws `OperationCanceledException` before anything is sent.
2. **Who sent it.** `PlayerId.Server`, a reserved player id with the value `$server`, and `PlayerId.IsServer`. A
   handler that takes a `PlayerId` receives it, so a handler can tell the server from a player. No client can carry
   it: the gateway refuses a connection whose authenticator returns `$server` (as it refuses an empty id today), and
   the room refuses a join from it as well (the room is the authority; the gateway check is only the first filter).
   `docs/security.md` says so. *As built:* the gateway refuses it with `0x86` (bad user name or password, the code of
   an empty id) and logs a warning; the room answers `rejected` / `join-rejected`, and deactivates when the room does
   not exist. A member's `Command` with the player `$server` is never taken for the server: it fails `not-member`.
3. **Which handlers the server may reach.** A new property on `[OnMessage]`: `From`, a flags enum
   `CommandSenders { Members = 1, Server = 2, Any = 3 }`, default `Members`. So:
   * A handler that does not say `From = Server` or `Any` refuses a server command with `rejected` / `forbidden`.
     Nothing reaches it by accident, and no existing room changes behaviour.
   * A handler with `From = CommandSenders.Server` refuses a client's command with `rejected` / `forbidden`, so an
     `admin-close` cannot be sent from a browser. This is new protection a client could not have before.
   * `Roles` applies to members only. The server is not a member and has no role: a server command reaches a handler
     with `Roles` only if that handler also allows the server, so a `Roles` check is never passed by accident.
   * A room that overrides `OnCommand` does not receive server commands: a name with no declared handler is refused
     with `unknown-command`. A server command always names a declared handler that opted in.
   * Rejected at startup (with the other `RoomTypeInfo` checks): `From` of 0 or an unknown bit.
4. **The outcome.** `RoomCommandResult` (public, sealed): `Status` (`Ok`, `Rejected`, `Error`, reusing
   `ReplyStatus`), `Code`, `Reason`, and `Data` as a `RoomPayload` (its existing `As<T>()` reads the handler's return
   value). Same codes as a client gets: `rejected` / the handler's code, `forbidden`, `bad-payload`,
   `unknown-command`, `room-not-found`, `not-committed`, `unavailable`, `handler-error` (a handler that throws; the
   plan said `error`, which is the status, not a code). A rejection or a room's failure is a
   result, not an exception; an Orleans failure (timeout, silo lost) surfaces as the exception Orleans throws, because
   the caller cannot know whether the command ran (documented: retry with the same command id).
5. **A room that does not exist.** Refused, never woken empty: the room checks `Record.Exists` first, as `Command`
   does today, calls `DeactivateOnIdle` and answers `error` / `room-not-found`. The one activation and storage read
   this costs is the price of asking; the room is not created.
6. **Retries.** `commandId` is optional. When given, the room remembers it in its existing bounded de-duplication log
   (`CommandDedupLog`), keyed by (`$server`, id), in the same commit as the change, so a retry returns the recorded
   `ok` result and never runs twice. Same window and capacity as clients' ids (`DedupWindow`, `DedupCapacity`). Ids
   are shared by all server code sending to that room, so callers use unique ids (for example a GUID or the id of the
   payment). `Post` takes no command id: it is for notices where a lost or repeated one does no harm. The room
   ignores a command id on `PostServerCommand`, since nobody could retry with it. *Amended in review:* the limits are
   documented (an id past `DedupWindow` / `DedupCapacity` runs again; a result over 16 KiB or out of the 2 MiB budget
   answers `unavailable`; closing the room forgets every id), and `SendAsync` takes an optional `incarnation`, carried
   in `ServerCommandRequest.Incarnation` into the existing `stale-room` check, so that a retry after the room was
   closed and created again never runs in the new room. The caller gets it from `RoomCommandResult.Incarnation` or
   from the room (`RoomGrain.Incarnation`, now protected API).
7. **Cancellation.** The token only stops the caller waiting (`WaitAsync`); it never interrupts the room mid-command,
   because a half-run command would break commit-then-publish. The command may still run; a retry with the same id is
   safe. *Amended in review:* the token is checked before the payload is written (and again after), so a canceled
   call costs no serialization.
8. **Grain contract.** Two methods on `IRoomGrain`: `Task<RoomReply> ServerCommand(ServerCommandRequest request)` and
   `[OneWay] Task PostServerCommand(ServerCommandRequest request)`. `ServerCommandRequest` (`[GenerateSerializer]`,
   sealed): `Name`, `CommandId`, `Data`, `Incarnation`. No gateway and no connection: nothing is attached, no lease
   is renewed and no snapshot goes back.
9. **The chat sample.** Rewritten to use it, which is the issue's own motivation: `IInboxRoom.Notify`,
   `IChatRoom.MembersChanged` and both `Loaded` flags go away; `RoomNotifier` calls `Post` / `SendAsync` with handlers
   marked `From = CommandSenders.Server`. `room-not-found` is the normal answer for a chat nobody has open.
   *As built:* `InboxNotice` is now a command payload, written as JSON by the room serializer, so it lost its Orleans
   serializer attributes; `InboxState` holds nothing.

## Performance and memory

The client command path is the hot path the benchmark measures (allocation per command, CPU on silo and gateway). The
change must not add to it:

* **One shared pipeline, no extra allocation per client command.** `IRoomGrain.Command` and `ServerCommand` call one
  private `RunCommandAsync(...)`. The existing `Guarded` lambda is the only closure, as today. The sender check is
  one integer flags test on the already-found `CommandHandler`.
  *As built:* `RunCommandAsync(CommandRequest request, bool fromServer)` takes the member's own request object rather
  than its values. Passed as values (player, name, data, command id, connection, gateway), each becomes a field of
  the async state machine and of the handler's closure, both of which a member's command allocates; the request is
  one reference, as it was in `Command`. `ServerCommand` wraps its request in a `CommandRequest` with the player
  `PlayerId.Server` and no gateway: one small object on the server path only. `IRoomGrain.Command` is a non-async
  method that touches the gateway's lease and returns `RunCommandAsync`'s task, so it adds no state machine. Checked
  by reflection on the Release build: the state machine is 136 bytes before and after (the `fromServer` flag fits in
  the padding beside the other two flags), and the closure holds the same four fields (`this`, the request, the
  handler, the result bytes).
* **`PlayerId.Server` and its string are static**, compared by `IsServer` (ordinal string compare on a short
  string); nothing is allocated per server command for the sender.
* **No reply for `Post`.** `[OneWay]` means no response message. In the room, the pipeline knows a posted command
  (`CommandOrigin.ServerPost`, a byte where the state machine had a bool) and marks its `Operation`
  (`DiscardsResult`, a bool in existing padding): the handler's return value is not serialized and no `RoomReply` is
  built on success (a static one stands in). The handler's closure reads the flag through the operation rather than
  capturing it, so a member's command allocates no more.
* **Results reuse the reply bytes.** `RoomCommandResult` wraps `RoomReply.Data` in a `RoomPayload` without copying.
* **Bounded memory.** Server command ids live in the existing bounded de-duplication log, not a new store. Nothing new
  is held per room or per caller. The service is a singleton with no state beyond its `IGrainFactory` and serializer.
* **Measured** (by the owner, before the pull request). `bench/GrainWire.Bench` `run --runs 3` before (on `main`) and after, with
  `DOTNET_GCDynamicAdaptationMode=0` for bytes allocated, same machine and session, to show the client command path
  did not get slower or allocate more. The numbers go in the PR description (not a report in `docs/`, since this
  claims no gain).

## Steps

1. `PlayerId.Server`, `PlayerId.IsServer`; gateway refuses `$server` at authentication; room refuses a join from it.
2. `CommandSenders`, `OnMessageAttribute.From`; `CommandHandler` keeps the senders; startup validation in
   `RoomTypeInfo`.
3. Contracts: `ServerCommandRequest`, the two `IRoomGrain` methods.
4. `RoomGrain`: extract `RunCommandAsync` from `Command`; add `ServerCommand` / `PostServerCommand`; sender checks
   (members-only handler vs server, server-only handler vs client).
5. `IRoomCommands`, its internal sealed implementation, `RoomCommandResult`; DI in `AddGrainWire` and
   `AddGrainWireClient`.
6. Tests (`RoomCoreTests` style, through the grain interface with the fake gateway, in `RoomServerCommandTests`; in
   `GatewayTests`, the service from a silo's host and from a host that is only an Orleans client, and the gateway's
   refusal of `$server`):
   * a server command runs a handler that allows the server, commits, and its events reach the members;
   * `PlayerId.Server` is what the handler sees; `IsServer` is true;
   * a members-only handler refuses it with `forbidden`, and so does a handler with `Roles` that does not allow the
     server;
   * a server-only handler refuses a client's command with `forbidden`;
   * a room that does not exist answers `room-not-found` and is not created (a later join still runs `OnCreate`);
   * a retry with the same command id returns the first result and runs once; ids of a player and of the server do
     not collide;
   * a rejection and a handler exception undo state and send nothing (commit, then publish);
   * `Post` runs the command and the caller gets nothing back;
   * a room overriding `OnCommand` refuses a server command with `unknown-command`;
   * the gateway refuses a connection authenticated as `$server`; the room refuses a join from it;
   * argument checks of `SendAsync` / `Post`.
7. Chat sample rewritten (decision 9).
8. Docs: `docs/rooms.md` (a section "Commands from the server"), `docs/api-reference.md`, `docs/security.md`
   (reserved id, server-only handlers), `README.md` usage, `CHANGELOG.md` (Abstractions, Server, samples),
   `docs/plans/2026-12-17-room-commands-from-the-server.md` (this plan).
9. Build with 0 warnings, all tests: .NET (with `GrainWire.Bench.Tests`), TypeScript typecheck and tests, the chess
   browser test and `tests/blazor-e2e` (the chat sample changes). Benchmark before and after.
