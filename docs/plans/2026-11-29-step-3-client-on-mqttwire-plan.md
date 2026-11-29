# Step 3: GrainWire.Client on MqttWire's client (plan)

**Issue:** [#8](https://github.com/mo-esmp/grainwire/issues/8). Step 3 of section 7 in
[GrainWire on MqttWire](../specs/2026-11-19-grainwire-on-mqttwire-design.md), step 5 of the roadmap.

**Goal:** `GrainWire.Client` uses `MqttWireClient` (package `MqttWire 0.1.0-preview.3`) where it uses
MQTTnet's `IMqttClient` today. The gateway stays on MQTTnet. What `GrainWireClient` does itself (rooms,
ordering, sync, retries with the same command id, reconnecting with back-off) does not change.

**Tech stack:** .NET 10, C# 14, `MqttWire` and (tests only) `MqttWire.Server` `0.1.0-preview.3` from
nuget.org, xunit.

## Decisions (the owner's, 2026-11-29)

| Open question of the issue | Decision |
|---|---|
| 2. The QoS enum | `GrainWire.Client.QosLevel`: `AtMostOnce = 0`, `AtLeastOnce = 1`, `ExactlyOnce = 2`. It maps one to one onto MqttWire's `MqttQoS` by value; no MqttWire type is on the public surface. |
| 3. The Blazor run by hand | Done in this step, once, against today's gateway: two tabs play a few moves, one reloads and gets the position back. |
| 4. The TypeScript client's `commandQos` and `inboxQos` | Left to step 6, as the issue proposes. |
| 5. `ConnectTimeout` against MqttWire's 10 s | The option keeps accepting any positive value, and keeps bounding the whole attempt (token provider, connect, subscribe). Its documentation says that the MQTT handshake inside it ends after 10 s at the latest. |
| 6. `MaxIncomingPacketBytes` | A new option, `GrainWireClientOptions.MaxIncomingMessageBytes`: default 1 MiB (1,048,576), from 4,096 to 268,435,460, checked when the client is created and passed to MqttWire as `MaxIncomingPacketBytes`. A larger packet ends the connection; the client reconnects as after any loss. |
| Task 7. `ClientProtocolTests` | `ScriptedGateway` is rebuilt on MqttWire's server (5.7 item 2): a small `IMqttWireHandler` on Kestrel over WebSockets. |

## Design notes

- **One `MqttWireClient` per connection attempt**, as today. The options of an attempt carry the user name, the
  token of that attempt as the password, `KeepAlive`, `MaxIncomingMessageBytes`, `ConfigureWebSocket`, and the
  two callbacks.
- **Connect.** `MqttConnectAck.Failure` decides: `ConnectRefused` becomes a `ConnectException` with the
  CONNACK's reason code and reason string; `Unreachable` one with the network error inside; `ConnectTimedOut`
  and `ProtocolError` one without a code. `OnClosed` is not called for a connect that fails.
- **Subscribe** at `InboxQoS`. A result that is not a success (not completed, or a code of 0x80 or more) is
  "the server refused the inbox subscription", as today. A lower granted QoS is accepted: deliveries then come
  at what was granted, and nothing in the client depends on the level.
- **Publish** at `CommandQoS`, not awaited. `PublishAsync` encodes and queues before it returns, so calling it
  under the client's lock keeps the order. A status that fails at once, and `ConnectionLost` later, change
  nothing: the request stays pending and the retry timer or the reconnect sends it again with its command id.
  No task and no continuation are kept for a publish: the result is not observed, which MqttWire allows.
- **Receive.** `OnMessage` runs on the read loop with a payload that is valid only during the call.
  `InboxParser` reads it once with `Utf8JsonReader`: it allocates the strings an envelope keeps and copies only
  the bytes of `d` (today `JsonElement.ParseValue` copies the whole message). Nothing waits in the handler: the
  lock is held for the bookkeeping only, as today.
- **Close.** `OnClosed` raises `ConnectionLost` once for the client's current connection. `Reason = Disposed`
  is the client's own doing (shutdown, or an attempt that was superseded or abandoned) and is ignored.
- **Blazor WebAssembly.** No blocking waits are added; every dispose is awaited.

## Tasks

1. **Packages.** Pin `MqttWire` and `MqttWire.Server` `0.1.0-preview.3` in `Directory.Packages.props`.
   `GrainWire.Client` references `MqttWire`; `GrainWire.Tests` references `MqttWire.Server`.
2. **Options.** `QosLevel`; `GrainWireClientOptions`: remove `ConfigureMqtt`; add `ConfigureWebSocket`,
   `KeepAlive` (15 s, 1 s to 65,535 s), `CommandQoS` (1 or 2, default 1), `InboxQoS` (0, 1 or 2, default 0),
   `MaxIncomingMessageBytes`; their checks in `Validated()`; tests of the defaults and of each check.
3. **Connect and subscribe** through `MqttWireClient`, with `ConnectException` built from `MqttConnectAck`.
4. **Publish** at `CommandQoS`.
5. **Receive** through `OnMessage`; `InboxParser` over the span, with tests beside the golden ones
   (unknown fields, repeated fields, nested `d`, malformed input).
6. **Close.** `OnClosed`, and `DisposeAsync` on shutdown, on a superseded attempt and on a failed one.
7. **`ScriptedGateway`** on MqttWire's server; `ClientProtocolTests` reach it over WebSockets. Their
   assertions do not change. New tests there: a command is published at `CommandQoS`, and the inbox is
   subscribed at `InboxQoS`.
8. **MQTTnet leaves `GrainWire.Client.csproj`.** It stays in the tests and the benchmark; the gateway is
   untouched.
9. **Blazor.** `Chess.BlazorClient` and `Chat.BlazorClient` build; the chess Blazor client is run once by hand.
10. **Documentation.** `docs/api-reference.md`, `README.md`, `CHANGELOG.md`, `AGENTS.md` (the map row), the
    package description.

## Done when

- `dotnet build -c Release` has 0 warnings and `dotnet test -c Release` passes, locally and in CI.
- `GrainWire.Client` has no MQTTnet reference.
- `ClientIntegrationTests` pass against the real gateway, unchanged in what they assert;
  `ClientProtocolTests` pass over WebSockets against MqttWire's server.
- The Blazor samples build, and the chess Blazor client plays a few moves and gets the position back after a
  reload.
