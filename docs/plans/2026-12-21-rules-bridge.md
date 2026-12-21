# Make the HTTP rules bridge a supported part of GrainWire (plan, as built)

**Issue:** [#52](https://github.com/mo-esmp/grainwire/issues/52). Related: #47 (commands from server code).

**Status:** plan written by Fable on 2026-12-21, implemented by a sub-agent on Opus 5.5, and corrected here to what
was built. [As built](#as-built) lists where the code differs from the plan; the text above it is the plan, with
those corrections made in place where they change a decision.

**Goal:** an app gets a room whose rules run as an HTTP service in any language with one line of C# and one
registration, and a rules service can be written from `docs/` alone.

```csharp
[RoomType("chess")]
public sealed class ChessRoom : RulesRoomGrain;

silo.AddGrainWire(gw => gw
    .ConfigureRoom("chess", room => room.StorageProvider = "chess")
    .AddRules("chess", rules =>
    {
        rules.Url = new Uri("https://rules.internal/chess/decide");
        rules.SigningSecret = builder.Configuration["Rules:Secret"];
    }));
```

**Base branch:** `main`. **Tech stack:** .NET 10, C# 14, Orleans 10, xUnit. No new package dependency: `HttpMessageInvoker`
over `SocketsHttpHandler`, `System.Text.Json` and `System.Security.Cryptography` are in the framework. No change to
the gateway, the wire format or either client, and one to `RoomGrain`: the internal hook `HoldsEmptyRoom` (decision 1).

## Decisions

1. **A new package, `GrainWire.Rules`** (`src/GrainWire.Rules`, namespace `GrainWire.Rules`, internals in
   `GrainWire.Rules.Internal`), which references `GrainWire.Abstractions` only.
   * Not `GrainWire.Server`: a rules room is silo code, and the gateway can run as a standalone Orleans client with
     no room in it. `GrainWire.Server` would also bring ASP.NET Core and MqttWire to a silo that needs neither.
   * Not `GrainWire.Abstractions`: every room app references it, and most have no rules service.
   * It uses the public and protected API of `RoomGrain<TState>`, as the sample does, and one internal hook through
     `InternalsVisibleTo`: `HoldsEmptyRoom`. The plan had none, to prove that an app could have written the bridge
     itself. That was not so for departures: an in-memory room ends in the commit that removes its last member, and
     the deadline that was to deliver the departure ended with it.
   * `Microsoft.Extensions.Http` (`IHttpClientFactory`) is **not** among what Orleans brings in (checked in
     `project.assets.json`), so the bridge owns its handler: one `SocketsHttpHandler` per room type, with
     `PooledConnectionLifetime` of 2 minutes so that a DNS change is picked up, which is the main thing the factory
     would have given. An app that wants its own handler (the factory's, client certificates, a proxy) sets
     `RulesOptions.HandlerFactory`.

2. **Public API, kept small.**

   | Type | What it is |
   |---|---|
   | `RulesRoomGrain` | `abstract`, derives from `RoomGrain<RulesRoomState>`, parameterless constructor (services come from the activation, as in `RoomGrain`). The app's class adds only `[RoomType]`. |
   | `PresenceRulesRoomGrain` | The same, and it forwards `online` and `reconnecting`. A class of its own, as in the sample: GrainWire runs the presence hook, with a copy and a save, only for rooms that override it. |
   | `RulesRoomState` | The stored state. Public because it is the type argument, and so are its properties, for the storage serializers (see [As built](#as-built)). |
   | `RulesView`, `RulesDeparture` | One view in it (the player and the JSON), and one departure (the player and the reason). |
   | `RulesOptions` | The options of one room type (below). |
   | `RulesServiceException` | The service failed, was too slow, or sent an invalid or oversized decision. |
   | `gw.AddRules(roomType, configure)` | Extension on `GrainWireSiloBuilder`. Registers the named options and a startup check. |

   Once `AddRules` has been called, a silo does not start when a class that derives from `RulesRoomGrain` has no
   `AddRules` for its room type, or when an option is invalid (a lifecycle participant in the style of
   `RoomGrainValidator`, which `AddRules` registers). With no `AddRules` at all, a rules room fails at its first
   activation, with a message that names `AddRules`.

   | `RulesOptions` | Default | At the bound |
   |---|---|---|
   | `Url` | required | The full address the bridge posts to. Absolute, `http` or `https`. |
   | `SigningSecret` | none | At least 32 characters when set. None, and a `Url` that is not loopback: a warning at startup. |
   | `Timeout` | 3 s | Covers the whole exchange: the wait for a free slot, connecting, sending, and reading the body. Past it the operation is undone. |
   | `MaxConcurrentCalls` | 16 | Calls on the wire at once, and connections to the service. Further calls wait, holding no buffer. |
   | `MaxWaitingCalls` | 1,000 | A call that would be the next one waiting fails at once, and its operation is undone. |
   | `MaxStateBytes` | 256 KiB | A decision whose `state` is larger is refused and its operation undone, so the stored state never passes it. A state stored before the limit was lowered is still sent, with one warning per activation, so that the service can shrink it. |
   | `MaxDecisionBytes` | 1 MiB | The response body is read up to this. Past it (or with a larger `Content-Length`) reading stops, the connection is dropped and the operation is undone. It bounds everything a decision can store: state, views, effects. |
   | `SendMembers` | `false` | Sends the roster with every request (it grows with every spectator). |
   | `HandlerFactory` | none | `Func<IServiceProvider, HttpMessageHandler>`. Replaces the bridge's handler; `MaxConcurrentCalls` still bounds the calls. |

3. **The contract gets a version and moves to `docs/rules-protocol.md`**, with example messages in
   `docs/rules-golden/` that the .NET tests compare byte for byte, as `docs/protocol-golden` is used. The request
   carries `"version": 1` as its first field. The rules of change, written into the document:
   * A service ignores request fields it does not know, so the bridge can add fields. A new input kind is sent only
     to a room that asked for it, as `presence` and `members` are.
   * The bridge **refuses** a decision with a field or an effect kind it does not know, and undoes the operation. A
     service written for a newer bridge then fails loudly on an older one. The alternative, ignoring, would for
     example drop a `keep` silently, and a lost kept event is found late.
   * A change that would break a version 1 service becomes version 2.

4. **What changes in the contract against the sample** (all of it is in version 1; nothing was published):

   | Change | Why |
   |---|---|
   | `version` in the request | The issue. |
   | `keep` on `broadcast` and `sendTo` | The issue. Maps to the `keep` parameter. |
   | `reply` in a decision for a `command` | The one thing a C# handler has that the bridge lacked: the return value the sender's `RequestAsync<T>` gets. |
   | `clockField` in a decision, in place of the unspoken `serverNow` | The sample rewrote a top-level `serverNow` in any view. In a supported contract the bridge should not touch the app's JSON unless told to. `"clockField": "serverNow"` asks for the same thing, and it is kept with the views. |
   | Deadline names starting with `$` are reserved (was `bridge.`) | GrainWire's own names start with `$` everywhere else (`$presence`, `$user`, `$server`). |
   | A rejection of `deadline`, `left` or `presence` means "change nothing" | In the sample it threw inside the hook, so a rejected deadline was retried for ever. |
   | `Url` is the full endpoint | No hidden `decide` path rule. |

   The effects are then every action a C# room has: `Broadcast`, `SendTo`, `SetRole`, `Kick`, `RemoveMember`,
   `Schedule`, `CancelSchedule`, `CloseRoom`. No room action was added since the sample besides `keep`. User
   notices (#48) are sent by server code through `IRoomCommands`, not by a room, so there is no effect for them.

5. **Signing: HMAC-SHA256 over `<timestamp>.<body>` with the shared secret.** Two request headers:
   `GrainWire-Timestamp` (Unix seconds) and `GrainWire-Signature: v1=<64 lowercase hex>`. It is the scheme of Stripe's
   and Slack's webhooks, so every language has an example, and a service needs only its standard library.
   * The timestamp is signed, so a service can refuse an old request (the docs suggest five minutes).
   * The room type and id are in the body, so they are signed too.
   * Rotation needs one secret on the bridge: the service accepts the old and the new one, the bridge changes, the
     service drops the old one.
   * The answer is not signed. TLS authenticates the service and keeps the state private; `docs/security.md` says
     so, and "Before you go live" gets a line.
   * Anything else (mutual TLS, a bearer token) goes through `HandlerFactory`.

6. **Departures: one per operation.** As in the sample, `OnPlayerLeft` only records the departure and sets a
   deadline that is due at once, since GrainWire removes the member even when the hook fails. The deadline now
   delivers the oldest departure, removes it, and sets itself again when more wait (`DeadlineFired` documents that a
   hook may schedule its own name). The sample delivered all in one operation: one failure undid the ones before it,
   and the room's turn was held for up to the timeout times their number. Members and waiting
   departures together are never more than `MaxMembers`: a join that would be one more is refused without a call. The
   plan relied on nobody joining while the service is down, which a service that fails only `left` disproves.

7. **A decision is checked whole, then applied, state last.** Every field and effect is validated before anything
   changes. The effects then go to the outbox, and the state is assigned last, as one new object. An exception at any point
   (an invalid event name that `Broadcast` refuses, say) leaves `State` untouched in every `RollbackMode`.

## Performance and memory

The fixed cost of a call is `SocketsHttpHandler`'s own (the request and response objects, headers, tasks). What the
bridge controls is everything that grows with the state, and the sample paid for the state several times per call.

| | The sample | The plan |
|---|---|---|
| State in memory | A `string`: two bytes for each character | UTF-8 `byte[]`: half |
| Building a request | Parses the state into a `JsonNode` tree, then serializes it into a new array | Writes the stored bytes into a pooled buffer with `WriteRawValue`: no parse, no array |
| Reading a decision | A `JsonNode` tree for all of it, then `ToJsonString` into a new string for the state and each view | Read into a pooled buffer, parsed once with `JsonDocument` (pooled), and one exact array copied out for the state and each view (`JsonMarshal.GetRawUtf8Value`) |
| Event payloads | `JsonNode` through the serializer | A raw-JSON value through the serializer: one copy, the array the outbox needs anyway |
| The copy before every operation (`RollbackMode.Copy`) | Copies the string and the dictionary | The state object is `[Immutable]` and replaced whole, so the copy is the same object |
| A snapshot | Parses the view into a tree and serializes it | Writes the stored bytes raw. With `clockField`, one pass of `Utf8JsonReader` finds the field and the bytes are spliced |
| Many rooms calling at once | Every waiting call holds its serialized request | A call takes its slot before it builds the request, so at most `MaxConcurrentCalls` request buffers exist |

* **Pooled buffers are returned only when nothing can still read them.** A request body can still be being written
  after `SendAsync` has failed or timed out. The request content tracks whether a write is in progress; the buffer
  goes back to the pool only when none is, and is otherwise left to the garbage collector. A state above 85 KB would
  land on the large object heap on every call without the pool, which is why the pool is worth this care.
* **The signature costs no copy:** the timestamp and the dot are written in front of the body in the same buffer,
  one `HMACSHA256.HashData` call covers the span, and the content is the buffer after the prefix.
* **No retry in the bridge.** A failed call undoes the operation and the client retries, as today. The client's
  retry reaches the room under the same command id.
* **The default `RollbackMode.Copy` is the right one here** and the docs say so: the copy is nearly free, and with
  `None` a room with storage reloads its state after every failed call.
* **Threads:** the client is not grain code and touches no grain state, so it uses `ConfigureAwait(false)` and parses
  on the thread pool. The grain awaits it without, and applies the decision on its own scheduler.
* **No benchmark run:** `bench/GrainWire.Bench` has no rules room and no hot path of `RoomGrain` or the gateway
  changes, so the changelog claims no numbers. Two allocation tests (in the style of `MetricsAllocationTests`) hold
  the properties instead: building a request for a 100 KB state, and applying a decision with one, allocate no
  second copy of the state.

## Steps

1. `src/GrainWire.Rules`: the project (packable, XML docs, in `GrainWire.slnx`), `RulesOptions` and its validation,
   `AddRules`, the startup check.
2. `Internal/`: the pooled buffer writer, the request writer, the request content, the signer, the client (slots,
   timeout, bounded read), the decision parser and validator, the raw-JSON value and its converter.
3. `RulesRoomGrain`, `PresenceRulesRoomGrain`, `RulesRoomState`, with `GetInspectedState` showing the state and
   views as JSON on the dashboard, not as base64.
4. `docs/rules-golden/` and the tests (below). `ci.yml`: add `docs/rules-golden/**` to the paths that run CI.
5. The chess sample: `Chess.BridgeServer` drops its `Bridge/` folder and uses the package; `server.py` checks the
   signature when `RULES_SECRET` is set; `chess_rules.py` sends `clockField`; `npm run e2e:bridge` runs signed.
6. Docs: `docs/rules-protocol.md` (the contract), `docs/rules-services.md` (writing a service and setting up the
   bridge), and the pages that must stay in step: `docs/security.md` (signing, the limits, the go-live list),
   `docs/api-reference.md`, `docs/rooms.md`, `README.md`, `CHANGELOG.md`, the two sample READMEs, `AGENTS.md` (the
   map, and the contract and its golden files in "Keep in step"), and `docs/plans/2026-12-21-rules-bridge.md` as built.
7. `dotnet build -c Release` with 0 warnings, all .NET tests, the TypeScript checks (nothing there changes, but the
   test host is rebuilt), the chess browser tests against both servers, the Blazor browser tests, the Python tests.

## Tests

Through the fake gateway with a scripted rules service (a scripted `HttpMessageHandler` set with `HandlerFactory`,
keyed by room id so that tests share the cluster):

* Create, join, rejoin, command, deadline, presence and departure each send the request of the golden file, and
  each kind of decision is applied: role, views (own, `*`, the state as the public view, kept when left out),
  `reply`, `clockField`, every effect, `keep` on both sends (read back through history).
* A rejection: of a create, a join, a command with a code, `unknown-command`, and of a deadline (it is not retried).
* The operation is undone, nothing is sent, and the next request carries the old state, when the service: answers
  500, cannot be reached, is slower than the timeout, sends headers and then stalls in the body, sends invalid
  JSON, a decision with no state, an unknown field, an unknown effect, an effect with a missing field, a reserved
  deadline name, a state over `MaxStateBytes`, or a body over `MaxDecisionBytes` with and without a `Content-Length`.
* A departure is delivered again until the service answers, two departures arrive in order, and a failed second one
  does not undo the first. A deadline whose call fails stays and is tried again.
* With a storage provider: the state, the views and a pending departure survive a deactivation.
* The limits: a call over `MaxWaitingCalls` fails at once; calls over `MaxConcurrentCalls` wait and then run.
* The signature matches `docs/rules-golden/signature.json`, and is computed over the bytes that were sent.
* Against a real loopback HTTP server (Kestrel on port 0), for what a fake handler cannot show: the request has a
  `Content-Length`, the service verifies the signature over what it received, a stalled body and an endless body
  end at the bound and the next call still works.
* A buffer is not returned to the pool while a request write is still running after a timeout.
* Startup: a rules room without `AddRules`, a missing `Url`, a short secret and a limit below 1 each stop the silo.
* The rollback copy is the state object itself (`[Immutable]` is honoured), and the two allocation tests.
* The stored record round-trips through Orleans' binary serializer, its JSON storage serializer (Newtonsoft.Json) and
  System.Text.Json.
* Python: `server.py` accepts the golden signature and refuses a changed body, an old timestamp and a missing header.

## Not in this change

* **An input for commands from server code (#47).** `OnCommand` never gets one, by design. An app can already add
  an `[OnMessage(..., From = CommandSenders.Server)]` handler to its rules room. Passing such commands on to the
  service needs a protected method on `RulesRoomGrain` and an input kind; worth its own issue.
* A meter for the calls (duration by outcome), partial states or state patches, and HTTP/2 as the default.

## For the owner to confirm in review

1. The package `GrainWire.Rules` and the names in decision 2.
2. The signing scheme and header names in decision 5.
3. The defaults: 256 KiB of state, 1 MiB of decision, 3 s, 16 calls at once, 1,000 waiting.
4. The contract changes in decision 4, above all `clockField` in place of the unspoken `serverNow`, and refusing
   unknown decision fields.
5. The one-line change to `ci.yml`, so that a change to the golden files runs the tests.

## As built

Phase A built steps 1 to 4 (the package, its tests, the golden files, `ci.yml`); phase B built steps 5 to 7 (the
sample, the docs, the checks). Where the code differs from the plan above:

* **The startup check needs one `AddRules`.** `AddRules` registers the check, so a silo with a rules room and no
  `AddRules` call at all starts; the room then fails at its first activation with
  `The room type '...' is a rules room, but it has no rules service: add one with AddRules("...", ...) in AddGrainWire.`
* **`role` is accepted only in a decision for a `join`.** A non-null `role` in any other decision is invalid, as
  `reply` is outside a `command`.
* **A field given twice is invalid,** at the top level of a decision, in `reject` and in an effect, and so is a
  player given twice in `views`, so that which one counts is not left to the parser.
* **An answer must be valid UTF-8, whole.** `JsonDocument.Parse` does not look inside strings, and the room stores and
  sends back the bytes as they came, so `Utf8.IsValid` runs over the answer first. The same check runs over a client's
  payload: the JSON writer's validation does not find such a byte either.
* **A deadline time needs `Z` or an offset.** Without one, .NET reads it with the machine's own offset.
* **An in-memory room with no member stays until its departures are delivered.** `RoomGrain` asks the internal hook
  `HoldsEmptyRoom` before it ends such a room; the bridge answers true while departures wait. The commit that delivers
  the last one ends the room.
* **Departures count against `MaxMembers`.** Members and waiting departures together never pass it, so it bounds the
  array. The join that would be one more is refused by the room, without a call.
* **A player whose own departure waits is not let in again** until it is delivered. Otherwise the service would get
  their `join` first and the `left` after it, and take the player who is back for gone.
* **`RulesRoomState` is an immutable record with public properties** of plain types (`State`, `Views` as an array of
  `RulesView`, `StateIsPublicView`, `ClockField`, and `Departures` as an array of `RulesDeparture`). Its members were
  internal at first, and the JSON serializers that most storage providers use wrote it as `{}`. Every change makes a
  new object. The views are an array and not a dictionary by player id: Orleans' JSON storage serializer
  (Newtonsoft) reads property names such as `$type` and `$id` as its own, and a record with a view under such a
  player id could not be read back.
* **The three view fields are one set.** A decision with any of `views`, `stateIsPublicView` and `clockField`
  replaces all three; one with none keeps the previous set. The plan kept `clockField` "with the views" without
  saying what a decision with only some of them means.
* **A rejected `left` counts as delivered.** The departure is removed and nothing else changes, as for a rejected
  `deadline`.
* **A client payload that is not valid JSON in UTF-8 makes no call.** The request writer validates the payload it
  copies in; a payload that fails is refused by the room with the reason "The payload is not valid JSON." (`bad-payload`
  for a command, `create-denied` or `join-rejected` for the hooks).
* **The hook overrides are sealed** in `RulesRoomGrain` and `PresenceRulesRoomGrain`. `GetInspectedState` is not, so
  that an app can hide part of the state from the dashboard.
* **The room type's own handler has more settings** than the plan named: connections idle for 15 s are closed (less
  than the 30 s of the sample's `server.py`, so the room never sends on a connection the service is closing),
  `MaxResponseDrainSize = 0` (an answer over the limit or an error is not drained for reuse: the connection is
  dropped), no redirects and no cookies.
* **The reply is copied** out of the decision: the room serializes a command's return value after `OnCommand` has
  returned, when the decision and its pooled buffer are gone.
* **Measured cost of building a request:** about 2.3 KB allocated per call with a 100 KB state, from the allocation
  test (`RulesAllocationTests`): the state is not copied. Reading and applying a decision with a 100 KB state
  allocates one copy of it, the array the room stores.

Phase B, the sample and the docs:

* `Chess.BridgeServer` has no `Bridge/` folder and no `AddHttpClient`: `ChessRoom : RulesRoomGrain` and
  `AddRules("chess", ...)`, configured from `Rules:Url`, `Rules:TimeoutSeconds`, `Rules:MaxConcurrentCalls` (was
  `Rules:MaxConnections`) and `Rules:Secret`.
* `server.py` checks the signature when `RULES_SECRET` is set (constant-time compare, five minutes either way, over
  the raw body) and answers `401` otherwise; `test_server.py` checks it against `signature.json`.
  `playwright.bridge.config.ts` gives both sides a secret, so `npm run e2e:bridge` runs signed.
* `docs/rules-protocol.md` (the contract) and `docs/rules-services.md` (the guide) are new; `security.md`,
  `api-reference.md`, `rooms.md`, `README.md`, `CHANGELOG.md`, `AGENTS.md` and the two sample READMEs point at them.
* The docs say two things the plan did not foresee: the namespace `GrainWire.Rules` hides a type named `Rules` that
  code inside a `GrainWire.*` namespace imports with `using` (the tests needed an alias in `ChatStoreTests.cs`);
  and a handler from `IHttpClientFactory` set with `HandlerFactory` is taken once, so the factory's handler rotation
  does not apply.
