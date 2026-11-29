# Changelog

## 0.1.0-preview.1 (not yet published)

First preview.

- `GrainWire.Abstractions`: `RoomGrain<TState>` with commit-then-publish, rollback, safe retries
  (command de-duplication), per-player ordered events, presence with grace periods, roles,
  private events, kicking, closing, durable deadlines, and optional persistence through any
  Orleans storage provider.
- `GrainWire.Server`: the MQTT gateway on MQTTnet 5 over WebSockets. Inbox-only subscriptions,
  a publish allow-list, limits, ordered delivery, lease renewal and recovery. Runs inside a silo
  or as a standalone Orleans client.
- `@grainwire/client`: the browser client. Ordering, catching up by snapshot, idle sync,
  reconnecting with back-off, and request retries.
  - The reconnect back-off starts again only once a connection has lasted as long as `maxReconnectDelayMs`.
    Before, it started again on every connect, so a client whose connections were accepted and ended again at
    once reconnected at the shortest delay for ever.
- `GrainWire.Client`: the .NET client, with the same behaviour as the browser client. Built on
  [MqttWire](https://github.com/mo-esmp/mqttwire)'s client (`MqttWire 0.1.0-preview.3`), with no Orleans
  dependency.
  - **Breaking:** `GrainWireClientOptions.ConfigureMqtt` is removed, with the move from MQTTnet's client to
    MqttWire's. TLS settings, a proxy and request headers go to the new `ConfigureWebSocket`
    (`Action<ClientWebSocketOptions>`).
  - New options: `KeepAlive` (default 15 s), `CommandQoS` (1 or 2, default 1) and `InboxQoS` (0, 1 or 2,
    default 0) with the new `QosLevel` enum, and `MaxIncomingMessageBytes` (default 1 MiB). The defaults are
    what the client did before. A higher QoS adds no guarantee across reconnects: those come from command ids,
    sequence numbers and sync.
  - A packet larger than `MaxIncomingMessageBytes` now ends the connection, and the client reconnects. Before,
    there was no limit. Raise the option when a room's view can grow past 1 MiB.
  - The MQTT handshake of a connection attempt ends after 10 s at the latest. `ConnectTimeout` still bounds
    the whole attempt; a value above 10 s gives only the token provider and the inbox subscription more time.
  - The reconnect back-off starts again only once a connection has lasted as long as `MaxReconnectDelay`.
    Before, it started again on every connect, so a client whose connections were accepted and ended again at
    once, for example because a room's snapshot is larger than `MaxIncomingMessageBytes`, reconnected at the
    shortest delay for ever.
  - New `NotSentException`: a request the server does not take as it is (the QoS of `CommandQoS` is above what
    the server supports, or the request is larger than the server accepts) fails at once, when no earlier attempt
    can have reached the server. Before, it was re-sent in vain until `RequestTimeout` and then reported as
    `OutcomeUnknownException`. `Room.Send` throws it too.
  - An inbox message is read in one pass from the connection's buffer: only its `d` is copied, not the whole
    message. A message with anything but white space after its JSON object is now refused, as the browser
    client refuses it.
- The chess sample, the wire protocol, benchmarks and documentation.
- A second chess server whose rules are written in Python: a bridge grain hands every room operation to an
  external rules service over HTTP and applies its decision.
- `RoomGrain<TState>.OnCommand`: an optional fallback for commands with no `[OnMessage]` handler, for rooms whose
  commands are not known when the class is written. It runs through the same pipeline as a handler. With
  `UnknownCommand(name)` and `RoomPayload.Raw`.
