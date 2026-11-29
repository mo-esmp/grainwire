# Step 6: the gateway becomes MqttWire's host (plan)

**Issue:** [#9](https://github.com/mo-esmp/grainwire/issues/9). The GrainWire part of step 4 of section 7 in
[GrainWire on MqttWire](../specs/2026-11-19-grainwire-on-mqttwire-design.md), step 6 of the roadmap.

**Goal:** `Gateway` implements `IMqttWireHandler` from `MqttWire.Server` `0.1.0-preview.3`, and
`MQTTnet.Server` and `MQTTnet.AspNetCore` leave GrainWire. What an app, a client or an operator can notice is
what section 5.8 of the design lists, and nothing else.

**Tech stack:** .NET 10, C# 14, `MqttWire.Server` `0.1.0-preview.3` from nuget.org, xunit; MQTTnet's client
stays in the tests and the benchmark.

## Where the work starts

Step 5 (#8) already did two of the issue's tasks: `MqttWire.Server` is pinned in `Directory.Packages.props`
(task 1), and `ScriptedGateway` runs on MqttWire's server with `ClientProtocolTests` unchanged in what they
assert (task 6). This step adds the package reference to `GrainWire.Server` and leaves `ScriptedGateway` as
it is.

## The builder's calls (section 11 of the design leaves them open; the owner checks them in review)

| Question | Call | Why |
|---|---|---|
| The gateway's own table of connections, or MqttWire's | MqttWire's. `_connections` goes. Replies and snapshots look the connection up by client id with `MqttWireServer.TryGetConnection` when they are sent (5.4). Room events do not: a room's own table (`_directory`) already maps client id to connection, so the fan-out reads that and takes no lock of the server. | One table less per connection, and the hot path stays lock-free. |
| The inbox topic: kept or built per message | Kept: an `MqttTopic` made when the client subscribes, about 70 bytes for a subscribed connection. | Building it per message is an allocation for every delivery to every member. Step 7 measures it. |
| The layout of `GatewayConnection` | One object, one lock. The rooms are a small list made on the first join; the rate limiter is two fields with no lock (only the connection's read path takes from it); the request queue is a linked list of the requests themselves. No channel, no worker, no dictionary, no timer. | 5.3: an idle connection holds no queue and no worker. |
| The per-room tables | `RoomAttachments` keeps the room's key and address, and its dictionary is made with one lock and a small table instead of the defaults. A connection's list of rooms points at these objects, so the key string exists once per room. | Rooms of two are the common case; the default table is sized for many writers. |
| `MaxQoS`'s type | `int`, 1 or 2. | `GrainWire.Client.QosLevel` is the client package's and the server cannot reference it; the design gives the option as "1 or 2". |
| `DisconnectAsync` (5.5) | An internal `Gateway.Disconnect(clientId)`, synchronous, because `MqttWireConnection.Close` never waits. | A method named `Async` that returns nothing to await would mislead. |

## Design notes

- **Registration.** `AddGrainWireGateway` calls `AddMqttWireServer<Gateway>` and registers `Gateway` as that
  same instance. `MapGrainWire` calls `UseWebSockets()` (MQTTnet's endpoint did not need it; MqttWire's does)
  and `MapMqttWire(options.Path)`. An app that also registers MqttWire's server for itself gets MqttWire's
  "already registered" error; one host has one handler.
- **Options.** `GrainWireGatewayOptions.Validate()` is called by `MapGrainWire` and by the gateway's
  constructor, which the host's start runs, so a gateway with an invalid value does not start, and the error
  names GrainWire's option, not MqttWire's.
- **`OnConnectAsync`** is today's `OnValidatingConnection` without the protocol-version check (MqttWire's)
  and without the first of the two slot checks.
- **`OnAdmit`: slots.** A plain dictionary under its own small lock holds the count per player, and each
  connection carries a "holds a slot" flag. A takeover by the same player moves the flag from the old
  connection to the new one; the count does not change. `OnClosed` gives a slot back only when the flag is
  set. This holds also when the connection that is replaced was already closing for another reason: its
  `OnClosed` then reports that reason, not "taken over", so the close reason cannot be what decides. The
  slot lock is never held across a call into the server.
- **`OnSubscribe` / `OnUnsubscribe`.** The exact own inbox is granted at the QoS asked for, capped by `MaxQoS`,
  and that QoS is remembered; anything else is refused with `0x87` and today's text. Unsubscribing the inbox
  stops delivery.
- **`OnPublish`.** The topic is parsed from its UTF-8 bytes, so a refused publish allocates nothing and an
  accepted one allocates the three strings it keeps. The payload is copied. Checks and their order are
  today's, without the size check.
- **Requests (5.3).** `TryAccept` and `TryTake` are two short critical sections of the connection's lock.
  A request that finds nothing running marks the connection as draining and queues the connection itself to
  the thread pool (`IThreadPoolWorkItem`, no allocation, no captured `ExecutionContext`); one that finds a
  drain running is linked behind the last, unless `MaxPendingRequests` already wait. The drain takes requests
  in order and, in the same critical section in which it finds none, stops being the drain. So "the drain
  has just found the list empty" and "another request arrives" cannot interleave: whichever takes the lock
  first decides whether the request joins this drain or starts the next.
- **Close.** `OnClosed` marks the connection closed in that lock. If no drain runs, it starts the clean-up
  (detach from every room); if one runs, the drain does the clean-up after its last request. Exactly one of
  the two does it, and no task is kept per connection to wait on.
- **Stopping (5.5).** The gateway counts drains and clean-ups in flight. A hosted service's `StopAsync`,
  which the host calls after MqttWire has closed every connection and returned from every `OnClosed`, waits
  for the count to reach zero for at most 5 s.
- **Delivery (5.4).** `TrySend` at the inbox's granted QoS. `Evicted` is logged as a warning, as the overflow
  is today; `TooLarge` as an error that names the room, the size and `MaxOutgoingBytes`. `PublishBatchAsync`
  no longer awaits anything, so it is no longer an async method.
- **A race closed on the way.** Today a join can add a connection to a room's table at the moment the lease
  renewal removes that table for being empty; the connection is then in a table nobody reads. It did not
  matter for delivery, which went through `_connections`. Now that delivery reads the room's table, adding
  and removing take the table's lock and a removed table is not added to.
- **The benchmark** names MQTTnet's server type to print its version, and attributes heap bytes to
  `MQTTnet.`. It gets MqttWire's version and an `MqttWire` row, so that it builds and step 7 can use it.
  Nothing is measured in this step.

## Tasks

1. **Package.** `GrainWire.Server` references `MqttWire.Server`.
2. **`GatewayConnection` and the request queue** (`RequestPump`), with `RequestPumpTests`: the two orders of
   "found empty" against "arrives"; the bound; nothing accepted after the close; and a stress test with a
   close at a random moment that asserts every accepted request ran, in order, none ran after the last
   accepted one, and the clean-up came last and once.
3. **The handler's six methods**, with the admission cases in `GatewayTests`: a free slot is taken and the
   limit refuses with `0x97`; a player at the limit reconnects with a client id it has open and is admitted;
   a client id open for another player is refused with `0x85`; after all of it the count has not drifted.
4. **Delivery through `TrySend`**; a member that stops reading does not hold up the others.
5. **Options, registration, `Disconnect`, the bounded stop**; a room handler that never returns does not keep
   a gateway from stopping; invalid options do not start.
6. **`ScriptedGateway`**: done in step 5; nothing to do.
7. **The two changed tests of 5.9.** `FailoverTests`: the slow client is one that has stopped reading, and a
   client that keeps reading survives a burst that fits the configured limits. `GatewayTests`: a CONNECT with
   a Will is refused with `0x87`.
8. **TypeScript client:** `commandQos` (1 or 2, default 1) and `inboxQos` (0, 1 or 2, default 0), checked
   when the client is created and passed to MQTT.js; and `NotSentError` for a request the server's maximum
   QoS rules out, which section 5 of the
   [amendment](../specs/2026-11-29-client-on-mqttwire-amendment-design.md) leaves to this step.
9. **QoS runs:** a subset of the room tests with commands at QoS 2 and the inbox at QoS 2, with MQTTnet's
   client (`GatewayTests`), MQTT.js (`integration.test.ts`) and the .NET client (`ClientIntegrationTests`);
   and a gateway capped at `MaxQoS` 1 grants the inbox at 1.
10. **MQTTnet's server packages leave** `Directory.Packages.props` and `GrainWire.Server.csproj`;
    `Wire.GatewaySender` goes. The test host and the client fixture disconnect through the gateway.
11. **The chess sample:** the Playwright test, and the Blazor client by hand once.
12. **Documentation (5.11):** `docs/adr/0003-mqttwire.md`, `protocol.md`, `security.md`, `hosting.md`,
    `api-reference.md`, `guarantees.md` where it names the slow consumer, both client READMEs, `README.md`,
    `CHANGELOG.md`, `AGENTS.md`, the package descriptions.

## Not in this step

- The measurements (step 7, #10), and tuning the tables by what they show.
- The tag of the last commit on MQTTnet: the owner makes it (section 7 of the design). ADR 0003 names the
  commit.
- The `HttpContext` for authenticators (#12).

## Done when

- `dotnet build -c Release` has 0 warnings; `dotnet test -c Release` and the `clients/ts` tests pass, locally
  and in CI.
- Neither `GrainWire.Server` nor `GrainWire.Client` references MQTTnet.
- `GatewayTests`, `FailoverTests`, `RoomPersistenceTests`, `ClientIntegrationTests` and the TypeScript
  integration tests pass, unchanged in what they assert except the two tests of 5.9.
- Every change in behaviour that an app, a client or an operator can notice is one listed in 5.8, and the
  documentation says so.
