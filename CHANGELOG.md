# Changelog

## 0.1.0-preview.1 (not yet published)

First preview.

- `GrainWire.Abstractions`: `RoomGrain<TState>` with commit-then-publish, rollback, safe retries
  (command de-duplication), per-player ordered events, presence with grace periods, roles,
  private events, kicking, closing, durable deadlines, and optional persistence through any
  Orleans storage provider.
  - New: the meter `GrainWire` reports what rooms do, through `System.Diagnostics.Metrics`: the active rooms
    and members online (observable), rooms created and closed, joins, departures by reason, how long commands
    and saves take by outcome, the size of snapshots, and problems by kind. See [Metrics](docs/metrics.md).
    No package is added, and nothing is reported while nobody listens.
  - Fixed: a player who had disconnected could be shown as online again, and stay so while their gateway held
    another connection in the room. A gateway's lease renewal lists its connections, and one made just before a
    connection ended could reach the room after the disconnect; the room then attached the connection again. The
    same happened after a leave, and after a kick when the player was back from another tab. A room now remembers
    for a minute which connections have ended, at most 1,024 of them, and a renewal does not attach those. The
    fix is in the room alone: it also works with gateways of an earlier version.
- `GrainWire.Server`: the MQTT gateway over WebSockets. Inbox-only subscriptions,
  a publish allow-list, limits, ordered delivery, lease renewal and recovery. Runs inside a silo
  or as a standalone Orleans client.
  - New: the meter `GrainWire.Server` reports what the gateway does: how long requests take, and how long they
    waited behind earlier requests of their connection, by room type, kind and outcome; requests and
    connections its own rules refused, by reason; copies of events and notices handed to connections; and
    batches dropped because a room sent faster than they could be published. See [Metrics](docs/metrics.md).
    Nothing is reported or timed while nobody listens, and what the gateway does is the same.
  - New: a gateway's host also reports MqttWire's meter, `MqttWire.Server`, which has what the gateway's own meter
    leaves to it: the open connections, how long each lasted and why it ended (a client that read too slowly or was
    sent a message that was too large among the reasons), the connections refused by reason and MQTT reason code,
    the messages and bytes received and sent, and what waits to be written. Add it by name, beside `GrainWire*`:
    `AddMeter("MqttWire.Server")`. [Metrics](docs/metrics.md#connections-messages-and-bytes-mqttwires-meter) says
    how its reasons read beside the gateway's. Nothing is counted while nobody listens. MqttWire records the end of
    a connection inside the call that closes it, where a listener runs: so the gateway now closes each connection
    whose token has expired on a work item of the thread pool and not on its one expiry timer, and a slow listener
    delays only the connection it is measuring. And `grainwire.gateway.connection.refusals` no longer counts what an
    authenticator answers after MqttWire has stopped waiting for it (the client left, or 10 seconds passed), which
    MqttWire counts as a timeout or not at all.
  - The gateway is built on [MqttWire](https://github.com/mo-esmp/mqttwire)'s server
    (`MqttWire.Server 0.1.0-preview.7`) instead of MQTTnet's. `AddGrainWireGateway()` and `MapGrainWire()`
    keep their signatures; `MapGrainWire()` now adds the WebSocket middleware itself.
    [ADR 0003](docs/adr/0003-mqttwire.md) lists every change below with its reason.
  - New options: `MaxOutgoingBytes` (default 1 MiB), a hard limit in bytes on what may wait for one
    connection, and `MaxQoS` (1 or 2, default 2).
  - `MaxOutgoingQueue` counts only messages that are waiting. Before, a burst larger than the limit
    disconnected a client that was reading normally.
  - A message larger than `MaxOutgoingBytes` is not sent: the connection is closed and an error is logged
    with the room and the size. A connection that has stopped reading is disconnected at the limits, or when
    one write has not completed after 15 s, and does not delay the other members of its rooms.
  - A client chooses its QoS: commands are accepted at QoS 1 or 2, and the inbox is delivered at the QoS it
    was subscribed with, both up to `MaxQoS`. Before, every delivery was at QoS 0. A higher QoS adds no
    guarantee across reconnects.
  - **Breaking for clients:** a CONNECT that carries a Will is refused (`0x87`). A client id that is open for
    another player is refused (`0x85`); before, the second connection took the first one over. A client that
    announces a maximum packet size below 4 KiB is refused.
  - A player at `MaxConnectionsPerPlayer` can reconnect with a client id it still has open: the new
    connection takes the old one's place and its slot.
  - A reply or a snapshot whose connection has ended goes to the next connection with that client id only
    when it is the same player's. Before, it went to whoever had connected with the client id since.
  - The keep-alive is at most 60 s: a client that asks for more, or for none, is told 60. The server sends no
    WebSocket pings.
  - When the host stops, every connection is closed with `0x8B` and the requests already accepted get at most
    5 s in total to finish. A room that does not answer no longer holds the stop up.
  - The options are checked when the gateway is mapped and when the host starts; a gateway with an invalid
    value does not start. `MaxPendingRequests` and `MaxOutgoingQueue` below 1 were raised to 1 without a word
    before.
  - An idle connection holds no queue and no worker task, and the gateway no longer keeps its own table of
    connections.
  - New options over all connections of a gateway, both off by default: `MaxConnections`, the connections it
    holds at once (a new client past it is refused with `0x97` after it has been authenticated; one that
    reconnects with a client id the gateway holds is never refused for it), and `MaxTotalOutgoingBytes`, the
    bytes that may wait for all connections together, at least `MaxOutgoingBytes` (past it, the connection with
    the most waiting is disconnected with `0x97`, reconnects and gets a snapshot). It is a budget for queues:
    the message being written to each connection and the events held while one joins a room are outside it,
    and [security](docs/security.md#limits) says how much room to leave for them.
  - New: `MapGrainWire(Action<IEndpointConventionBuilder>)` hands the gateway's endpoint to the host, for a rate
    limiter on how fast clients connect, CORS or an authorization policy.
  - Fixed: a reply to a connection that was disconnected for falling behind is sent to the same player's next
    connection with the client id, as for one that had ended. Before, it was dropped, and the client's re-sent
    request got the recorded outcome.
  - New: `ConnectionAuthContext.HttpContext`, the HTTP context of the WebSocket request. An authenticator
    can now use a cookie, a header, `HttpContext.User` or a service of the request, so an app that signs in
    with a cookie needs no token. It can be read only while the authenticator runs and its cancellation token
    is not cancelled; reading it later throws `InvalidOperationException`. An authenticator that trusts a cookie must allow only its own origins for
    WebSocket requests: see [Security](docs/security.md#cookies-headers-and-the-signed-in-user).
  - Fixed: a member that joined a room while others joined could miss their presence events, and its client
    had to ask for a snapshot ([#21](https://github.com/mo-esmp/grainwire/issues/21)). The room may send to a
    member as soon as it has handled the join, which is before its answer is back at the gateway. The gateway
    now puts the connection in the room when it asks, holds what the room sends it meanwhile, and sends that
    behind the join's snapshot and reply. One join takes at most a quarter of `MaxOutgoingQueue` messages and
    a quarter of `MaxOutgoingBytes` bytes in all, and sends no more than fits in those two limits together
    with its snapshot and reply; what is over is dropped, and the client catches up with a sync, as it did for
    every such event before. An event larger than `MaxOutgoingBytes` that comes during a join is dropped in
    the same way and does not close the connection, as it does for a member that has joined.
  - A room's event or notice is delivered only to the connection the room meant, by its generation. Before,
    the gateway found the connection by its client id alone, so an event on its way to a connection that had
    ended, a private one included, could reach the next connection with that client id: the same tab
    reconnected, or another player. A gateway now needs rooms that name the generation
    (`DeliveryTarget.Generation`, below): run gateways and silos of the same version.
  - Fixed: a client could be told `removed` when its player was kicked, or `lost` when the room was closed, and
    miss the message that came with it. The answer to a lease renewal could reach the gateway before the room's
    own notice. The gateway now gives that notice 1 s to arrive before it speaks for the room, so a client whose
    notice was lost, or whose in-memory room was lost with its server, is told up to 1 s later than before.
  - Fixed: in the same way, a kicked player, or a member of a closed room, that sent a command, a sync or a
    request for history before the notice arrived was told `removed` or `lost` without the room's reason and
    message, and never got the notice. The room's answer, `not-member` or `room-not-found`, could reach the
    gateway first, and the gateway then took the connection out of the room. The gateway now holds such a reply
    until the room's notice has gone out ahead of it, for at most 1 s, and the connection's other requests go
    on meanwhile. When no notice comes, the reply goes out as before, up to 1 s later. A reply for the room
    that comes while the notice is being sent, `not-joined` among them, follows it too, and so do the snapshot
    and the answer of a join the room accepts meanwhile.
  - Fixed: a close notice the room sent before a player joined again, a kick still on its way, took the player
    out of the room after the join had succeeded. The gateway now drops such a notice, using the batch the room
    names in its answer to the join (`RoomReply.BatchEpoch` and `RoomReply.BatchNumber`, below). A gateway that
    talks to rooms of an earlier version behaves as before.
- `GrainWire.Abstractions`: new `RoomReply.BatchEpoch` and `RoomReply.BatchNumber`. A room sets them on the
  answer to a join that succeeded, to the last batch it had sent the gateway that asked.
- `GrainWire.Abstractions`: new `DeliveryTarget.Generation`, the generation of the connection a delivery is
  for. Rooms set it on everything they send to a gateway.
- `GrainWire.Abstractions`: **Breaking:** `Wire.GatewaySender` is removed; the gateway no longer publishes
  through a broker under a sender id.
- `@grainwire/client`: the browser client. Ordering, catching up by snapshot, idle sync,
  reconnecting with back-off, and request retries.
  - New options: `commandQos` (1 or 2, default 1) and `inboxQos` (0, 1 or 2, default 0), with the meaning
    they have in the .NET client. The defaults are what the client did before.
  - New `NotSentError`: a request fails at once, and nothing is published, when the server's maximum QoS is
    below `commandQos`. `room.send` throws it too. A room that cannot be joined again for that reason is not
    tried again on the same connection; the next connection joins it again.
  - The reconnect back-off starts again only once a connection has lasted as long as `maxReconnectDelayMs`.
    Before, it started again on every connect, so a client whose connections were accepted and ended again at
    once reconnected at the shortest delay for ever.
- `GrainWire.Client`: the .NET client, with the same behaviour as the browser client. Built on
  [MqttWire](https://github.com/mo-esmp/mqttwire)'s client (`MqttWire 0.1.0-preview.7`), with no Orleans
  dependency.
  - New: the meter `GrainWire.Client` reports what the client does in the player's process: connections made again
    after one was lost, commands sent again, and syncs sent, each as a counter without tags, for all clients in the
    process together. See [Metrics](docs/metrics.md). Nothing is reported while nobody listens, and what the client
    does is the same. The browser client reports no metrics.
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
    `OutcomeUnknownException`. `Room.Send` throws it too. A room that cannot be joined again for that reason
    is not tried again on the same connection; the next connection joins it again.
  - An inbox message is read in one pass from the connection's buffer: only its `d` is copied, not the whole
    message. A message with anything but white space after its JSON object is now refused, as the browser
    client refuses it.
- The chess sample, the wire protocol, benchmarks and documentation.
  - Chess sample: both browser clients have a new board. White's side is teal and black's is blue, the pieces are
    drawn, a piece slides to its new square and leaves a trail that shows the last move, and the board fades while the
    connection is lost.
- A second chess server whose rules are written in Python: a bridge grain hands every room operation to an
  external rules service over HTTP and applies its decision.
  - It now uses `GrainWire.Rules` (below): `ChessRoom : RulesRoomGrain` and `AddRules("chess", ...)`, and its own
    bridge (`Bridge/`) is removed. `Rules:Url` is now the full address (`http://localhost:5310/decide`),
    `Rules:MaxConnections` is now `Rules:MaxConcurrentCalls`, and `Rules:Secret` signs the requests. `server.py`
    refuses unsigned requests with `401` when `RULES_SECRET` is set, and `npm run e2e:bridge` runs signed.
    `chess_rules.py` asks for `serverNow` with `"clockField": "serverNow"`.
- Chat sample: the Blazor client has a new look, dark, with a live picture of the user's chats behind the page. An open
  chat shows which members have it open now, from the room's presence. A line marks the messages that came while the
  user was away. A message that could not be sent goes back into the box instead of being lost. A phone shows the list or the chat.
- The delivery sample ([#23](https://github.com/mo-esmp/grainwire/issues/23)), `samples/Delivery`: dinner by bicycle
  through Amsterdam, live on a 3D night map. An order is a room with a customer, a shop and a courier. It shows
  `keep: true` for the steps next to positions that are not kept, a phone caught up after a tunnel and after it was
  removed, history read after a reload, private kept notes, a view for each member, deadlines, two kinds of rooms that
  talk to each other, notices to a person, and tills that answer over HTTP with `IRoomCommands` and an idempotency
  key. The couriers, shops and customers are simulated with the .NET client, and a visitor can take the place of each.
  The streets are an extract of OpenStreetMap in the repository. A TypeScript browser client with Playwright tests.
- **Room ids are kept out of the logs** ([#44](https://github.com/mo-esmp/grainwire/issues/44)): GrainWire's log lines
  name a room by its type and a value that stands for its id, `chess/#3f9a1c0e7b2d4a65`, so that whoever reads the
  logs does not learn the ids of private rooms ([Logs](docs/security.md#logs)).
  - `GrainWire.Abstractions`: new `GrainWireLogOptions`, set with `services.Configure<GrainWireLogOptions>(...)` and
    read by every GrainWire part of a host. The value is the first 8 bytes of HMAC-SHA256 over `type/id`, keyed with
    `IdKey` (at least 32 bytes, else the host does not start) or, without one, with a key made from the cluster's
    `ServiceId`, so that every silo and gateway writes the same value with nothing to set up. That default key is not
    secret: set `IdKey` when ids can be guessed or are personal, as a user channel's player id is. `RawIds` writes
    ids as before. An exception logged with a line about a room is logged as a stand-in (`RedactedException`)
    whose message, stack trace and text are the original's with the room's id replaced by the value, and which
    carries nothing else of it (no `Data`, inner exceptions or properties); Orleans puts the grain id in the text
    of a call that timed out, and a storage provider may put it in a failed save's.
  - Every line that names a room (41: the room's 14, the gateway's 12, the rules room's one, and 14 about its
    stored blocks, remembered commands and history log, which named a block but not its room before) has the
    properties `RoomType` and `Room`; the gateway's lines had one property, `Room`, with `type/id`, and some of the
    room's had no `RoomType`. Client ids are written as before: MqttWire writes them too, and they are not secret.
  - `GrainWire.Dashboard`: a room's page says how the logs name it ("logged as chess/#…"), and the API's answer
    for one room has `logId`.
- The heist sample, `samples/Nightjar`: a 3D game in the browser for two players who are told different things, an
  agent in a museum and a hacker with its cameras and the vault's code. It shows private events and views, movement
  that is sent as one plan and not as a stream of positions, a clock both browsers share and that stops while a player
  is away, and a seat that belongs to a secret instead of an account.
  The level is a whole heist: a cloakroom, the main hall, a gallery with four paintings, the vault and the way out
  against the clock, with two guards on their round and five puzzles that differ each time.
  It has a short introduction and sound, which is made in code like the pictures, a simple picture for a slow computer,
  and a desk for the hacker that fits on a phone. It builds few shaders, so that it does not stand still in Safari, and
  a server whose page is not built says how to build it.
- `GrainWire.Rules`, a new package ([#52](https://github.com/mo-esmp/grainwire/issues/52)): a room whose rules run as
  an HTTP service in any language ([Rules services](docs/rules-services.md)). A room class is one line,
  `[RoomType("chess")] public sealed class ChessRoom : RulesRoomGrain;`, and `gw.AddRules("chess", rules => ...)`
  sets its service. Every hook and command becomes one `POST` with the room's state; the decision is checked whole
  and applied with the room's own methods, so it is sent only after the commit. A call that fails, is too slow or
  brings back an invalid decision undoes the operation.
  - The contract has a version and its own document, [the rules protocol](docs/rules-protocol.md), with example
    messages in `docs/rules-golden/` that the tests compare byte for byte. A service ignores request fields it does
    not know; the room refuses a decision with a field or an effect it does not know.
  - Against the sample's bridge: the request carries `version`; `broadcast` and `sendTo` take `keep`; a decision
    for a command can carry `reply`, what the sender gets back; `clockField` names the view field set to the
    room's clock in a snapshot, in place of the unspoken rewriting of `serverNow`; deadline names that start with
    `$` are reserved (was `bridge.`); a rejection of a `deadline`, `left` or `presence` changes nothing and is not
    tried again; `Url` is the full address; and departures are delivered one per operation.
  - Requests can be signed: `RulesOptions.SigningSecret` adds `GrainWire-Timestamp` and `GrainWire-Signature`
    (`v1=`, HMAC-SHA256 over the timestamp, a dot and the body). See [Security](docs/security.md#rules-services).
  - Limits, each checked when the silo starts: `Timeout` (3 s, the whole exchange), `MaxConcurrentCalls` (16),
    `MaxWaitingCalls` (1,000), `MaxStateBytes` (256 KiB) and `MaxDecisionBytes` (1 MiB). `HandlerFactory` sets
    the HTTP handler, for client certificates, a proxy or `IHttpClientFactory`.
  - An answer that is not valid UTF-8, a field given twice (in `reject` and effects too), a player given twice in
    `views` and a deadline time without an offset are invalid.
  - No departure is lost to a failed call: it is sent until the service has answered, and an in-memory room with no
    member stays until then. Members and waiting departures together are never more than `MaxMembers`; a new player
    who would be one more is turned away without a call, and so is a player whose own departure is still waiting,
    so that the service hears that they left before it hears that they are back.
  - `PresenceRulesRoomGrain` also passes presence changes on. The state and views are kept as UTF-8 bytes that the
    room's copy before each operation shares, in a shape that any storage serializer can write and read, and the
    dashboard shows them as JSON.
- `RoomGrain<TState>.OnCommand`: an optional fallback for commands with no `[OnMessage]` handler, for rooms whose
  commands are not known when the class is written. It runs through the same pipeline as a handler. With
  `UnknownCommand(name)` and `RoomPayload.Raw`.
- **Message retention**: a room can keep events, and a client that comes back gets the ones it missed
  ([the design](docs/specs/2026-11-30-message-retention-design.md)).
  - `GrainWire.Abstractions`: `Broadcast` and `SendTo` take `keep: true`. A kept event gets a history position
    that is saved with the room, and stays readable within `RoomOptions.History` (`MaxEvents` 1,000, `MaxBytes`
    1 MiB, `MaxAge` none). A member reads the kept events that were sent to them, also broadcasts from before
    they joined. With a storage provider the newest kept events are saved in the room record by the same write
    as before, and every full block of 64 events or 16 KiB once as a stored state of its own,
    `grainwire-history-{number}`. Without one, the history lives in memory and ends with the room. A room that
    keeps nothing stores and sends nothing more than before. **Breaking:** the new parameter changes the
    signatures of `Broadcast` and `SendTo`, and `IRoomGrain` has a new method, `History`.
  - `GrainWire.Server`: the new request `sys/history` returns a page of kept events. A kept event carries `h`
    on the wire, and a snapshot of a room that keeps events carries `h` and, when the client named its place,
    the catch-up (`after`, `missed`, `gap`). Nothing changes on the wire for a room that keeps nothing. A
    catch-up or a page that would make a message larger than `MaxOutgoingBytes` is cut to fit, with `gap` or
    `next` set, and does not close the connection.
  - `GrainWire.Client`: kept events a client missed reach the app through its event handlers, before the
    snapshot that carries them, with `EventMeta.Replayed`. New: `EventMeta.History`, `SnapshotInfo.HistoryGap`,
    `Room.GetHistoryAsync`, `HistoryPage`, `HistoryEvent`. Kept events whose handler calls were skipped because
    the app had fallen behind are replayed with the snapshot the room carries on from. **Breaking:**
    `OrderingEngine.ConfirmInSync` returns the actions to apply, `StreamPosition` has a fourth member, and
    `SnapshotAction` carries the replayed events.
  - `@grainwire/client`: the same behaviour, with `meta.h`, `meta.replayed`, `info.historyGap` and
    `room.history({ limit, before })`. **Breaking:** `SnapshotInfo` has the new member `historyGap`,
    `OrderingEngine.confirmInSync` returns the actions to apply, and a snapshot action carries `replayed` and
    `historyGap`.
- `GrainWire.Abstractions`: a member who was removed, for example when their grace period ran out, and joins
  again while the room is still active now gets a snapshot their client applies. Before, the snapshot said
  `at: 0` in the stream the client was still following, both clients ignored it as an old one, and the client
  showed a stale state and dropped the next events as duplicates. A new member's sequence numbers now start
  one above the highest a removed member had reached, so `at` is no longer always 0 for a member who joins
  later.
- `GrainWire.Abstractions`: the command ids a persistent room remembers for retries take far less room in its
  record. Every commit writes the whole record, and a player who sends often has up to 10 minutes of ids in it. In
  Orleans' default storage format an id cost 245 bytes written and 3.4 KB allocated on every commit; it now costs
  about 55 bytes and 0.3 KB, and a handler's result about 16 bytes besides its own. **Breaking for stored
  records:** `RoomRecord<TState>.Dedup` is a `Dictionary<string, DedupLog>`, and `DedupEntry` is removed.
- `GrainWire.Abstractions`: what a room remembers for retries is bounded, whatever the command rate and the
  number of members ([the design](docs/specs/2026-12-16-bounded-command-dedup-amendment-design.md), #36). The
  record holds the newest block of command ids of the whole room, at most 128 ids and 16 KiB of ids and player
  keys, each key once, and the newest chunk of handler results, at most about 21 KiB as stored: one result of
  16 KiB, or about 3,100 of one byte, each counted in base64 with its quotes. Each full block is stored once as
  a state of its own (`grainwire-dedup-{n}`), each full chunk too (`grainwire-dedup-results-{n}`), and the record
  keeps an index of each. Before, every commit wrote up to 4,096 ids per player, and the 256 newest of every member
  at any age: 14 MB for a room of 1,000 members.
  - **Breaking:** `DedupCapacity` now counts the command ids of the whole room, and defaults to 16,384; it was
    256 per player. The 256 newest ids of a player are no longer kept past `DedupWindow`. A player who is removed
    and joins again within the window gets the outcomes of their earlier commands. The room keeps at least the
    newest `DedupCapacity` ids however long the player keys are: a block leaves when the newer blocks hold that
    many without it, and the index names at most `DedupCapacity` / 32 blocks.
  - A room keeps the results of its commands up to 2 MiB, and none over 16 KiB. A retry of a command whose result
    is no longer kept is answered `unavailable` and does not run; both clients retry it, then report the outcome
    unknown.
  - A retry while a block of ids cannot be read is answered `unavailable` and does not run, and so is every
    command while a block that storage lost has not aged out. After a failed read, the room waits a second before
    it reads again, up to 30 s.
  - While blocks cannot be stored, commands commit until the record holds four blocks' worth of ids or four
    chunks' worth of results; past that they fail with `not-committed`.
  - A block of kept events, or of remembered commands, whose delete fails no longer holds back the deletes of the
    blocks after it: it is tried again later, up to 16 of them. The deletes of ids and of results share each
    commit's 16 calls, new ones first, so deletes of one kind that keep failing never hold back the other.
  - **Breaking for stored records:** `RoomRecord<TState>.Dedup` is one `DedupLog` for the whole room, in lists
    shared by its entries; `RoomRecord<TState>` has the new `DedupResults` and `DedupBlocks` (a `DedupIndex` of two
    `SealedIndex`); `DedupBlock` and `DedupResultChunk` are new; `RoomHistory` has the new `RetryDeletes`.
- `GrainWire.Abstractions`: `RoomPayload.As<T>()` rejects a payload it cannot read: it throws a
  `RoomRejectedException` with the code `bad-payload`, and the serializer's exception is its inner one. Before, the
  serializer's exception came out of `As<T>()` and the client got `handler-error`. Unlike a `Reject` of the room's
  own, this rejection is not trusted to have changed nothing, because the handler may have changed the state before
  it read the payload: with `RollbackMode.None` a room with storage reloads its saved state, and an in-memory room
  keeps what the handler changed. The room logs the rejection once, with the serializer's exception: at
  Information level, or at Warning in that in-memory room. **Breaking:** an app that catches the serializer's
  exception around `As<T>()` catches `RoomRejectedException` instead.
- `GrainWire.Abstractions`: the reason of a `bad-payload` rejection holds at most 500 characters of the serializer's
  message, for a declared handler and for `RoomPayload.As<T>()`. A client could make the message long, for example
  with a long dictionary key, and a reply over `MaxOutgoingBytes` closes its connection and never arrives.
- `GrainWire.Abstractions`: `RoomGrain<TState>` has the new hook `protected virtual object? GetInspectedState()`: what an
  operator who looks into the room in the live room view sees as its state. The default is the whole `State`,
  private content included; return a copy without it, or `null` to show none. It runs in the room's turn and must
  not change the state; an exception from it is shown in place of the state and does not affect the room. See
  [Private state](docs/rooms.md#private-state).
- `GrainWire.Client` and `@grainwire/client`: a room whose rejoin the server rejects with `bad-payload`, because the
  room cannot read the join data the client sends again after a reconnect, ends for the client with the reason
  `Removed` (`"removed"`) and the room's message, as any rejected rejoin does, and the client does not try it again.
  Before `RoomPayload.As<T>()` rejected such a payload, the client got `handler-error` and rejoined for ever.
- **Closing a connection when its token expires** ([#46](https://github.com/mo-esmp/grainwire/issues/46)).
  - `GrainWire.Server`: `AuthenticationResult.Success` takes an optional `expiresAt`, read back as the new
    `AuthenticationResult.ExpiresAt`. The gateway closes such a connection with `0xA0` (maximum connect time) and
    the reason string "The token has expired.", at a moment it draws between the expiry and the new option
    `ExpirySpread` after it (default 5 s, at most 5 minutes, `TimeSpan.Zero` for none), never before. The rooms
    see an ordinary lost connection and keep the player's seat for their grace period. An expiry that has already
    passed refuses the client with `0x86` and the same reason, counted as the refusal reason `token_expired`. The
    new counter `grainwire.gateway.connections.expired` counts the connections closed for their expiry. One queue
    and one timer serve every connection of a gateway, made only once a connection with an expiry arrives: a
    connection without one costs nothing more, and one with an expiry holds no timer of its own. The clock is the
    host's `TimeProvider`, or the system's. Without `expiresAt` nothing changes: a connection stays open until it
    ends for another reason. **Breaking:** the new parameter changes the signature of `AuthenticationResult.Success`.
  - `GrainWire.Client` and `@grainwire/client`: a connection the server closes with `0xA0` is a planned end. The
    reconnect back-off starts again from `ReconnectDelay` (`reconnectDelayMs`), however long the connection lasted,
    and the reconnect asks the token provider for a token, as every reconnect does. The rooms are joined again as
    after any reconnect. The close is certain but its `0xA0` is not: MqttWire aborts the socket instead of sending
    DISCONNECT while a write to the client is in progress, and the client then reconnects with its ordinary
    back-off, asking the token provider all the same (`docs/protocol.md`, section 1).
  - The chat sample's authenticator passes the token's expiry, plus the clock skew its validation allows.
- Commands from server code ([#47](https://github.com/mo-esmp/grainwire/issues/47)):
  - `GrainWire.Abstractions`: new `IRoomCommands`. `SendAsync(room, name, data, commandId, incarnation,
    cancellationToken)` sends a room a command from a Web API endpoint, a background job or another grain and
    returns a `RoomCommandResult` (`Status`, `Code`, `Reason`, `Data`, `Incarnation`); `Post(room, name, data)`
    sends it one way, and its handler's return value is not written. The command runs in the room's
    `[OnMessage]` handler, through the same pipeline as a member's: de-duplication by command id, rollback,
    commit, then publish. A command never creates a room: one that does not exist answers `room-not-found`.
    With an `incarnation`, a room closed and created again since answers `stale-room`, so a retry never reaches
    the later room. `AddGrainWire` registers the service in a silo's host.
  - `GrainWire.Abstractions`: new `RoomGrain.Incarnation`, the id of the room's current creation.
  - `GrainWire.Abstractions`: new `OnMessageAttribute.From` and `CommandSenders` (`Members`, `Server`, `Any`;
    default `Members`). A handler takes a command from the server only when it says so, and one marked `Server`
    refuses a member's command with `forbidden`. `Roles` applies to members only. `OnCommand` never gets a
    command from the server. A `From` that names no known sender stops the silo at startup.
  - `GrainWire.Abstractions`: new `PlayerId.Server` (`$server`) and `PlayerId.IsServer`, the sender of a command
    from the server. A room refuses a join from that id.
  - `GrainWire.Abstractions`: new `IRoomGrain.ServerCommand`, `IRoomGrain.PostServerCommand` and
    `ServerCommandRequest`. The client command path allocates no more than before.
  - **Breaking:** `AddGrainWireClient()` moved from `GrainWire.Server` (`GrainWireGatewayExtensions`) to
    `GrainWire.Abstractions` (`GrainWireClientExtensions`, namespace `GrainWire`), so that an app that is only an
    Orleans client needs no gateway package for `IRoomCommands`. It now registers `IRoomCommands` and the default
    `IRoomSerializer`. Code that imports only `GrainWire.Server` adds `using GrainWire;`.
  - `GrainWire.Server`: a connection whose authenticator returns `$server` is refused with `0x86` (bad user name
    or password), and a warning is logged.
  - Chat sample: the API and the chat rooms reach inboxes and open chats with `IRoomCommands`, through handlers
    marked `From = CommandSenders.Server`. `IInboxRoom`, `IChatRoom` and the rooms' `Loaded` flags are removed. A member change that an open chat
    answers with an error is sent once more.
- `GrainWire.Dashboard`, a new package: a live page of the rooms active in a cluster, and its HTTP API, for
  operators ([Dashboard](docs/dashboard.md)). `services.AddGrainWireDashboard()` and
  `app.MapGrainWireDashboard("/grainwire")` add it to any ASP.NET Core host that is a silo or an Orleans client of
  the cluster; the silos need only `AddGrainWire()`. It lists the rooms of every silo with the stuck and failing
  ones first, opens one room to show its state, members, deadlines and problems, and shows the latest problems of
  all rooms. Its total of members online adds up each room's, so a person in two rooms counts twice. A user channel
  is listed as `$user/<player id>`, and can be opened and found by any part of the player id: the search matches
  ASCII letters in any case and other characters as they are. The API,
  under `api/v1/`, answers `overview`, `rooms`, `room?type=&id=` and `problems` in JSON, and names the silos
  that did not answer. A room's state is what `GetInspectedState()` returns, the whole state by
  default. Outside the Development environment every request is answered `403` until the endpoints require
  authorization (`RequireAuthorization(...)`), or `GrainWireDashboardOptions.AllowAnonymousAccess` is set for a page
  protected in another way. The chess and chat samples map it at `/grainwire` in Development, with browser tests.
  - New: the page opens with an overview, in a dark look of its own: tiles, charts of commands a second and of their
    average time over the last 5 minutes, the commands used most, failing most and slowest, the room types, the silos
    and the latest problems. The list of rooms is now at `#/rooms`. `overview` has `byCommand` for each silo: how often each
    command ran, was refused and failed, and how long it took. The silos count that, whether a dashboard is mapped or
    not; the history is kept by the page alone.
- A step that runs around every command of a room ([#50](https://github.com/mo-esmp/grainwire/issues/50)), in
  `GrainWire.Abstractions`:
  - New hook `RoomGrain.AroundCommand(CommandContext command, Func<CommandContext, Task<object?>> next)`, for
    what every command of a room needs: a limit for each player, a check, an entry in a log. It runs inside the
    command, around the handler, after the room's checks and de-duplication: its `Reject` is a handler's, what it
    sends goes through the outbox and is sent only if the command commits, and what it changes in the state is
    undone with the command.
  - New interface `IRoomCommandFilter`, for the same step as a service that knows nothing of a room's state (an
    audit log, tracing), added for every room type with `GrainWireSiloBuilder.AddCommandFilter<TFilter>()` or for
    one with `AddCommandFilter<TFilter>(roomType)`. One instance serves the silo. Filters run in the order added,
    then the room's own `AroundCommand`, then the handler. A filter whose services are missing stops the silo when
    it starts.
  - New type `CommandContext`: the command's `Room`, `Name`, `Sender`, `Member`, `Data`, `CommandId` and
    `HasHandler`, with `Broadcast`, `SendTo` and `Reject`.
  - Every command that runs goes through the step: a member's and one from server code, with a declared handler
    or through `OnCommand`. Joins, the hooks, deadlines, `ExecuteAsync` and user channel notices do not. A room
    with no filter and no `AroundCommand` runs its commands as before, at no cost.
  - A command is not over while a `next` that a step called still runs: when a step returns or rejects without
    waiting for it, the room waits, inside the command, before it commits or undoes anything, and logs a warning.
  - With `RollbackMode.None`, a rejection the step makes after the handler or the room's `AroundCommand` ran, or
    in place of another exception of theirs, is not trusted to have changed nothing: a room with storage reloads
    its saved state.
  - The silo now builds the options of every room type when it starts, so a `ConfigureRoom` callback that throws
    stops the silo then, and no longer the first room of its type.
  See [A step around every command](docs/rooms.md#a-step-around-every-command).
- A channel for each user ([#48](https://github.com/mo-esmp/grainwire/issues/48)):
  - `GrainWire.Abstractions`: new `IRoomCommands.SendToUserAsync(player, name, data, keep, cancellationToken)` and
    `PostToUser(player, name, data, keep)` send one user a notice outside any room. Every connection of that user
    that has its channel open gets it, and nobody else. `SendToUserAsync` returns a `UserNoticeOutcome`: `Sent`,
    `Kept` (nobody had it open, and it waits in the channel's history) or `Dropped` (nobody had it open, and it was
    not kept, or could not be). A kept notice that cannot be saved throws `RoomNotCommittedException` when the
    channel read its storage back without it, so sending it again is safe, and the new `RoomOutcomeUnknownException`
    when storage may hold it all the same. The payload is written once, on the caller's side. Keeping a notice for a
    user who has nothing open needs a storage provider for the channel; without one it is `Dropped`.
  - `GrainWire.Abstractions`: the channel is a room of the reserved type `$user`, one per player, that only its
    player can create or join and that takes no commands. It keeps the newest 100 notices, 64 KiB, for 7 days;
    new `GrainWireSiloBuilder.ConfigureUserChannels(...)` changes that and sets the storage provider that keeps
    notices for users who are away. `ConfigureAllRooms` applies to it too.
  - `GrainWire.Server`: new option `UserChannels` (off by default). When it is on, CONNACK carries the user
    property `gw-user-channel: 1`, and a client joins its channel as `$user/me` (`rooms/$user/me/sys/...`), which
    the gateway maps to the connection's own player. The gateway creates the channel on join, and does not count it
    against `MaxRoomsPerConnection` or `RoomCreationsPerMinute`. A command to the channel is refused in the PUBACK.
    Everything sent about the channel names it `$user/me`. The wire format adds the `$user/me` topic and room name
    and the CONNACK property ([protocol](docs/protocol.md), section 8, and `protocol-golden/event-user.json`).
  - `GrainWire.Abstractions`: a `join` or `sync` of any room with `h: 0` and no `ri` now gets a catch-up from the
    start of the history; before, a place without `ri` was ignored. In the user channel a place in another
    incarnation does the same, so a client whose channel was created anew while it was away gets the new one's
    notices.
  - `GrainWire.Client`: new `GrainWireClient.User`, a `UserChannel` (`On`, `OnAny`, `OnSnapshot`,
    `GetHistoryAsync`, `SyncAsync`), or `null` while the gateway of the current connection has no user channels.
    The client joins the channel as part of `ConnectAsync`, which completes once the join is answered, and again
    after every reconnect and whenever the server takes it away. Every join names a place, `h: 0` for a new client,
    so the notices kept for the user are replayed before anything live. New option
    `GrainWireClientOptions.OnUserChannel` adds the channel's handlers before the first connection. A page of the
    channel's history waits for its first snapshot.
  - `@grainwire/client`: the same as `client.user`, a `UserChannel` (`on`, `onAny`, `onSnapshot`, `history`,
    `sync`), and the option `onUserChannel`. `join()` now rejects a room type or id that is not 1 to 128 characters
    of `A-Z a-z 0-9 _ . ~ -` with `RangeError`, as the .NET client does, before it looks for the room among those
    it has.
  - Chat sample: the inbox room is gone. The server tells a user about chats they do not have open with
    `PostToUser`, and the Blazor client reads it from `client.User`. The gateway turns `UserChannels` on.
- Room contracts: a room's commands and events declared once ([#49](https://github.com/mo-esmp/grainwire/issues/49)).
  Optional: strings keep working everywhere, and nothing changes on the wire. See [Room contracts](docs/contracts.md).
  - `GrainWire.Contracts`, a new package with no dependencies: `[RoomContract(roomType, View = ...)]` on an
    interface, and `[RoomCommand(name)]` and `[RoomEvent(name)]` on its methods. A command returns `Task`,
    `Task<T>` or `void` (send without a reply) and takes at most one parameter, the payload; an event returns
    `void`. The package carries a source generator and an analyzer (checks `GW0001` to `GW0019`), and a build
    target. `GrainWire.Abstractions` and `GrainWire.Client` now depend on it, so every project that references a
    GrainWire package has them.
  - `GrainWire.Abstractions`: new `[ImplementsContract(typeof(IContract))]` for a `partial` room. The build fails
    when the room's `[RoomType]` is not the contract's, when a command of the contract has no `[OnMessage]` handler
    that members may send (a room that overrides `OnCommand` needs none for a command without a handler), and
    when a handler's payload or result does not fit the contract's: another type, one that is written differently
    in JSON (`byte[]` for a list of bytes), or one that may be null where the contract's is not. It warns about a handler members may send that the contract does not declare, and about
    `Broadcast` or `SendTo` with a constant name or a data type the contract does not declare. For every event the
    build writes `Broadcast{Event}(data, except, keep)` and `Send{Event}To(player, data, keep)`. A silo does not
    start when a room's type differs from its contract's or a command of the contract has no handler that
    members may send.
  - `GrainWire.Client`: new `[RoomProxy(typeof(IContract))]` for a `partial` class. The build writes a typed proxy
    over `Room<TView>`: `JoinAsync(client, id, options, cancellationToken)`, a constructor, `Room`, `RoomType`, a
    method for each command (`RequestAsync` or, for `void`, `Send`, with `timeout` and `cancellationToken`) and
    `On{Event}` for each event, with and without `EventMeta`.
  - `@grainwire/client`: `client.join(definition, id, options)` takes a room definition in place of the room type
    and returns a `TypedRoom<C>`: the same `Room`, whose `request`, `send` and `on` take only the contract's names
    with its payload, result and event types. New types `RoomContract`, `RoomDefinition<C>` and `TypedRoom<C>`.
    The definitions and the payload types are written by the .NET build: set `GrainWireTypeScriptFile` in the
    project that declares the contracts. Types are written as `System.Text.Json` writes them with the web
    defaults.
  - Chess sample: the new `Chess.Contracts` project declares `IChessRoom` and the data of its commands and events,
    which the Blazor client had copied from the server and the browser client had written out a third time. The
    server's room, the Blazor client (through a room proxy) and the browser client (through
    `src/chess.contract.ts`) are built against it. `Chess.BridgeServer` and the chat sample stay on strings.
- MessagePack as an opt-in wire format ([#51](https://github.com/mo-esmp/grainwire/issues/51)). JSON stays the default,
  clients of both formats share a room, and rooms, contracts and rules services do not change. See
  [The payload format](docs/rooms.md#the-payload-format).
  - The protocol: a client asks with `gw-format=msgpack` in the query of the endpoint's URL, and CONNACK carries the user
    property `gw-format: msgpack` when the connection has it; without it the connection is in JSON, and no connect is
    refused over the format. The messages are the same objects, in MessagePack
    ([protocol](docs/protocol.md#9-messagepack), section 9, and `protocol-golden/msgpack/`). Clients that do not ask see
    no difference.
  - `GrainWire.Server`: new option `MessagePack` (off by default). When it is on, a client that asks gets MessagePack in
    both directions, and the gateway converts to and from the rooms' JSON, each event once. What a client sends that
    JSON has no form for (binary data, extension types, keys that are not strings, NaN and the infinities, too many
    levels), and a payload larger than `MaxPayloadBytes` as JSON, is rejected with `bad-payload` before a room is asked.
    A payload of a room that cannot be converted is not sent to the clients in MessagePack, and an error is logged. When
    it is a kept event, a catch-up starts after it and tells of a gap, and a page of history leaves out that event alone.
  - `GrainWire.Server`: fixed: a client's JSON message with bytes that are not UTF-8, or with half of a surrogate pair
    escaped in `cmd`, `ri`, `se` or a field name, could throw inside the gateway. It is now dropped and counted as
    `bad_payload`, as any other malformed message.
  - `GrainWire.Client`: new option `GrainWireClientOptions.Format` and enum `WireFormat` (`Json`, the default, and
    `MessagePack`), and new `GrainWireClient.Format`, what the server granted the current connection. In MessagePack a
    number with a fraction or beyond 64 bits travels as a double, and a request with a number no double can hold fails
    with `NotSentException`. A message whose JSON would be larger than 8 times `MaxIncomingMessageBytes` is dropped.
  - `@grainwire/client`: new option `format` (`"json"`, the default, or `"msgpack"`), new `client.format`, and the type
    `WireFormat`. No dependency is added. In MessagePack a payload is written as `JSON.stringify` would write it, whole
    numbers of up to 64 bits as integers.
  - `@grainwire/client`: fixed: a message that is the JSON value `null` threw inside the client. It is now dropped.
  - Chess sample: the server offers MessagePack, and the browser client asks for it when the page's address has
    `?wire=msgpack`.
- .NET 11: every package is built for .NET 11 as well as .NET 10. NuGet gives an application the build for its framework.
  - Both come from one source. The protocol, the public API, the guarantees and the defaults are the same, and every
    test runs on both runtimes. A .NET 10 application still builds with the .NET 10 SDK.
  - Building this repository now needs the .NET 11 SDK, and the .NET 10 runtime for its tests. `dotnet run` needs `-f`.
  - `GrainWire.Contracts`: in a contract project that builds for several frameworks, one of them writes the TypeScript
    file: the first, or the one the new property `GrainWireTypeScriptFramework` names. When it names none and the
    contracts make different TypeScript, the build fails with `GW1003`. See
    [Room contracts](docs/contracts.md#a-contract-project-for-several-frameworks).
  - `GrainWire.Dashboard`: on .NET 11, a dashboard whose endpoints have only an `AuthorizationPolicy` or an
    `IAuthorizationRequirementData` as raw metadata, in an app without authorization middleware, answers `500` where it
    answers `403` on .NET 10: ASP.NET Core 11 refuses the request first. It is closed on both. See
    [Who may open it](docs/dashboard.md#who-may-open-it).
- **The protocol has a version** ([#72](https://github.com/mo-esmp/grainwire/issues/72)).
  - `GrainWire.Server`: CONNACK carries the new user property `gw-protocol` with the value `1`, the version of
    [the wire protocol](docs/protocol.md) the gateway speaks. No property means version 1 too.
  - `GrainWire.Client` and `@grainwire/client`: a server that names another version is not connected to. The first
    connection fails with a `ConnectException` / `ConnectError` that names both versions; after a reconnect the client
    keeps trying with its back-off, since the next server may speak its version while servers are being updated.
- **Shared tests for clients** ([#72](https://github.com/mo-esmp/grainwire/issues/72)): ordering traces in
  `docs/protocol-golden/ordering`, and a numbered list of what every client must do in
  [What every client is tested for](docs/client-conformance.md). They showed two faults, both rare:
  - `GrainWire.Client`: fixed: when the snapshot that answers a sync was lost and a late one of an older epoch arrived
    in its place, the room went back to that older epoch until the next sync. It now applies a snapshot of a stream it
    has left only when the reply names that very snapshot, as `docs/protocol.md` says and the browser client did.
    **Breaking:** `OrderingEngine.ConfirmResynced` takes the reply's incarnation, epoch and position in place of a
    count of snapshots, and `OrderingEngine.SnapshotsReceived` is removed.
  - `GrainWire.Client` and `@grainwire/client`: fixed: a client that had seen no kept event, and had followed a late
    snapshot of an epoch it had never seen, could miss kept events without being told of a gap. It now asks the room
    for them first.
- `GrainWire.Client` and `@grainwire/client`: three faults in what a client does after a reconnect or a rejoin, found
  while the client for Dart was reviewed ([#74](https://github.com/mo-esmp/grainwire/issues/74)). They have the numbers
  C35 to C37 in [What every client is tested for](docs/client-conformance.md).
  - Fixed: a command whose time ran out while the device slept could be sent again after the reconnect, before its
    deadline was checked. The server remembers a command id for 10 minutes, so after a longer sleep the command could
    run twice. Its outcome is now reported as unknown. `GrainWire.Client` goes by the time of day here as well: on some
    systems its own clock stands still while the device sleeps.
  - Fixed: a leave whose reply was lost was sent again even when the app had joined the same room anew, and ended the
    new membership without the client noticing. In `GrainWire.Client` this also happened with the leave that cleans up
    after a join of unknown outcome.
  - Fixed: a command sent with `Send` / `send` after a reconnect, before the room was joined again, was lost without a
    word. `NotConnectedException` / `NotConnectedError` is now thrown, as it is while there is no connection.
- `GrainWire.Client` and `@grainwire/client`: faults found while the client for Kotlin was reviewed
  ([#76](https://github.com/mo-esmp/grainwire/issues/76)).
  - Fixed: a command made after a reconnect, before its room was joined again, was sent at once, only
    to be answered `not-joined` and sent again later. It now waits for the room, within its own time limit, as a command
    that already waits for its reply does. When the room turns out to be closed, it fails with `RoomClosedException` /
    `RoomClosedError` and is not sent.
  - Changed: after a reconnect, the commands of a room go out as soon as that room is joined again. They waited until
    the join of every other room had been answered too.
  - Fixed: a page of the user channel's history (`UserChannel.GetHistoryAsync` / `UserChannel.history`) waited for a
    snapshot that never comes when the server offers no user channel. It now fails at once with `NotConnectedException` /
    `NotConnectedError`.
  - `GrainWire.Client`: fixed: kept events that were dropped because the app's handlers had fallen far behind could be
    lost without a word, when a snapshot that had been on its way for a long time arrived before the one that brings
    them again. The client now keeps asking until a snapshot covers them.
  - `@grainwire/client`: fixed: a page of the user channel's history that waited for the channel's first snapshot never
    settled when the client was closed. It now fails with `NotConnectedError`.
- `GrainWire.Client` and `@grainwire/client`: faults found while the client for Swift was reviewed
  ([#77](https://github.com/mo-esmp/grainwire/issues/77)).
  - Fixed: a sync that waited for its reply when the connection ended was sent again on the next connection. Its end
    could then pass for the end of a sync made there. It now ends with its connection: the join after a reconnect brings
    a snapshot anyway.
  - Fixed: a join of the user channel that was under way when the connection ended was sent to the next server too, also
    when that one offers no user channel, and was tried again each time it was refused. The channel now waits for a
    server that offers it.
- `GrainWire.Client` and `@grainwire/client`: faults found while the client for Python was reviewed
  ([#83](https://github.com/mo-esmp/grainwire/issues/83)).
  - Changed: `RequestTimeout` / `requestTimeoutMs`, and the time limit of one request, can be 5 minutes at most. A request
    is sent again until its time is up, and a room remembers a command for 10 minutes: with a longer limit, a client that
    was away for that long could make the command run twice. A longer one is refused with an `ArgumentOutOfRangeException`
    / a `RangeError`.
  - Changed: a request that was sent and had no reply yet when the app closed the client fails with
    `OutcomeUnknownException` / `OutcomeUnknownError`. It failed with `NotConnectedException` / `NotConnectedError`, which
    says that nothing was sent, although the server could have applied it.
- `GrainWire.Client`: a fault found while the client for Go was reviewed
  ([#85](https://github.com/mo-esmp/grainwire/issues/85)).
  - Fixed: calls to `SyncAsync` that the app had cancelled, and calls to `UserChannel.GetHistoryAsync` that were
    cancelled before the channel's first snapshot, stayed in memory until the sync was over or the snapshot arrived. An
    app that asked again and again with a short time limit could pile them up.
- `GrainWire.Client`, `@grainwire/client` and the clients for the other languages: a server can no longer make a client
  keep more than a known amount of memory ([#90](https://github.com/mo-esmp/grainwire/issues/90)). One option decides it,
  `MaxIncomingMessageBytes` / `maxIncomingMessageBytes`, 1 MiB by default.
  [What a server can make a client keep](docs/security.md#what-a-server-can-make-a-client-keep) has the limits, which are
  the same in every client. Two have the numbers C42 and C43 in
  [What every client is tested for](docs/client-conformance.md).
  - `@grainwire/client`: new: the option `maxIncomingMessageBytes`. The server is told the limit, and a larger packet
    ends the connection. Before, there was no limit in this client. A gateway sends nothing larger than 1 MiB either by
    default; an app that raised `MaxOutgoingBytes` for larger snapshots must raise this option too.
  - Changed: the events of a room that wait for a missing one are limited by their size too, to 16 times that option, and
    not only to 2,000 events.
  - `GrainWire.Client`: changed: the messages whose handler calls wait for a slow app are limited by their size too, to 16
    times that option, and not only by `MaxPendingHandlerCalls`.
  - Changed: the list of a room's members holds no more of them than a snapshot of that size could list. Those left out
    are still told to the presence handlers, and a snapshot counts anew.
  - `@grainwire/client`: changed: when 1,000 of the app's messages wait for a slow network, `send()` and `request()` fail
    with `NotSentError`. They were all kept in memory. The client's own messages, a join say, have as many places again.
  - `@grainwire/client`: fixed: a presence event with a status that the client does not know showed the member with that
    status, of any size. The member is online then, as in the other clients.
- **A client for Flutter and Dart** ([#74](https://github.com/mo-esmp/grainwire/issues/74)): the package `grainwire` in
  [`clients/dart`](clients/dart/README.md), for Android, iOS, desktop, the web and Dart servers. It does what the other
  clients do, over JSON, and has `pause()` and `resume()` for apps that go to the background. It has a version and a
  [changelog](clients/dart/CHANGELOG.md) of its own, and is not on pub.dev yet.
- **A client for Kotlin and Java** ([#76](https://github.com/mo-esmp/grainwire/issues/76)): the package
  `dev.grainwire:grainwire-client` in [`clients/kotlin`](clients/kotlin/README.md), for Android 7.0 and later and for the
  JVM. It does what the Dart client does, and `GrainWireAsyncClient` offers it to Java with futures and listeners. It has
  a version and a [changelog](clients/kotlin/CHANGELOG.md) of its own, and is not on Maven Central yet.
- **A client for Swift** ([#77](https://github.com/mo-esmp/grainwire/issues/77)): the package `GrainWire` in
  [`clients/swift`](clients/swift/README.md), for iOS 18 and macOS 15 and later, and for Linux. It does what the Dart and
  the Kotlin client do. It has a version and a [changelog](clients/swift/CHANGELOG.md) of its own, and is not published yet.
- **A client for Python** ([#83](https://github.com/mo-esmp/grainwire/issues/83)): the package `grainwire` in
  [`clients/python`](clients/python/README.md), for Python 3.11 and later, on asyncio. It does what the Dart, the Kotlin and
  the Swift client do. It has a version and a [changelog](clients/python/CHANGELOG.md) of its own, and is not on PyPI yet.
- **A client for Go** ([#85](https://github.com/mo-esmp/grainwire/issues/85)): the module
  `github.com/mo-esmp/grainwire/clients/go` in [`clients/go`](clients/go/README.md), for Go 1.26 and later. It does what the
  Dart, the Kotlin, the Swift and the Python client do. It has a version and a [changelog](clients/go/CHANGELOG.md) of its
  own, and has no release yet.
- **A client for Rust** ([#86](https://github.com/mo-esmp/grainwire/issues/86)): the crate `grainwire` in
  [`clients/rust`](clients/rust/README.md), for Rust 1.85 and later, on Tokio. It does what the Dart, the Kotlin, the Swift,
  the Python and the Go client do. It has a version and a [changelog](clients/rust/CHANGELOG.md) of its own, and is not on
  crates.io yet.
- `GrainWire.Server` and `GrainWire.Client`: each carries an agent skill, `skills/grainwire-server/SKILL.md` and
  `skills/grainwire-client/SKILL.md`: what a coding assistant needs to use the package well, and what is easy to get
  wrong. They can be copied from the repository, or installed from the packages with `dotnet-package-skills`. See
  [With a coding assistant](README.md#with-a-coding-assistant).
