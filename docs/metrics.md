# Metrics

GrainWire reports what its rooms, its gateway and the .NET client do through `System.Diagnostics.Metrics`, the
metrics API of .NET. Nothing is added to your app to get it: no package, no setting. While nobody listens, an
instrument costs a check and allocates nothing, and no clock is read for it. The rooms time their commands in any case,
for the counts the [dashboard](dashboard.md#the-overview) shows.

A listener that throws does no harm to a room, the gateway or the client: its exception is dropped, without a log
line. When it throws while .NET tells it of a new instrument, that instrument stays without measurements for as long
as the host runs, for every listener; only the two observable counters are still reported.

This page describes GrainWire's three meters: the one of the rooms, `GrainWire`, the one of the gateway,
`GrainWire.Server`, and the one of the .NET client, `GrainWire.Client`. A gateway's host has a fourth,
`MqttWire.Server`: the open connections, why they end and why they are refused, and the messages and bytes come from
[MqttWire](#connections-messages-and-bytes-mqttwires-meter), which the gateway is built on.

## Subscribing

The meters are called `GrainWire`, `GrainWire.Server` and `GrainWire.Client`, and MqttWire's is called
`MqttWire.Server`. With OpenTelemetry:

```csharp
builder.Services.AddOpenTelemetry()
    .WithMetrics(metrics => metrics
        .AddMeter("GrainWire*")
        .AddMeter("MqttWire.Server")
        .AddOtlpExporter());
```

`AddMeter("GrainWire*")` subscribes to all of GrainWire's meters, the ones of later versions too. It
does not subscribe to MqttWire's, which has a name of its own: add `MqttWire.Server` in every host that has a
gateway, or its connections and bytes are missing. [Hosting](hosting.md#metrics) says which host has which meter.

To look at it at once, without an exporter, use `dotnet-counters`:

```
dotnet-counters monitor --name MyApp --counters GrainWire,GrainWire.Server,MqttWire.Server
```

`--counters` takes a comma-separated list of meter names, and no wildcard. Name the meters of the process you
look at: the rooms, the gateway and MqttWire's server are in the server, and `GrainWire.Client` is in the player's
process.

**One host per process.** The meters of the rooms, the gateway and MqttWire's server come from the host's
`IMeterFactory`, which keeps two hosts in one process apart for a listener that looks at `Meter.Scope`.
OpenTelemetry does not: it takes every meter of a name in the process, so two hosts in one process are mixed there.
One host per process, the usual case, is not affected. The client's meter is static, and a silo without
`AddGrainWire()` has no factory to take it from: each shares one meter in the process.

## What the rooms report

The meter `GrainWire`. Every instrument has the tag `grainwire.room.type`, the name of the room type. The room's id, a player's
id and a client id are never a tag: there would be no end to them.

| Instrument | Kind, unit | More tags | What it counts |
|---|---|---|---|
| `grainwire.room.active` | Observable up-down counter, `{room}` | | Rooms active on this silo |
| `grainwire.room.members.online` | Observable up-down counter, `{member}` | | Members online in those rooms |
| `grainwire.room.created` | Counter, `{room}` | | Rooms created and committed |
| `grainwire.room.closed` | Counter, `{room}` | | Rooms ended: by `CloseRoom`, or an in-memory room whose last member is gone. That last member counts as a departure too. |
| `grainwire.room.joins` | Counter, `{join}` | | Players who became members. A member who comes back is not counted. |
| `grainwire.room.departures` | Counter, `{member}` | `grainwire.departure.reason`: `grace_expired`, `kicked`, `removed` | Members who were removed. A room that `CloseRoom` closes counts once as closed, not once per member. An in-memory room whose last member's grace period runs out counts one departure and one close. |
| `grainwire.room.command.duration` | Histogram, `s` | `grainwire.command`, `grainwire.outcome` | From the start of a command's operation to its commit, the save included |
| `grainwire.room.save.duration` | Histogram, `s` | `grainwire.outcome`: `ok`, `error` | One write of the room record |
| `grainwire.room.snapshot.size` | Histogram, `By` | | The serialized view of one snapshot |
| `grainwire.room.problems` | Counter, `{problem}` | `grainwire.problem.kind` | Problems, as below |

The two observable counters are per silo. A room type that has had rooms goes on being reported as 0 when
it has none. A room that is being created is not counted until its creation has committed. A creation that the storage
saved and then reported as failed is answered as not committed, so `room.created` and `room.joins` do not count
that room; once its creator has joined again it is in `room.active` and `room.members.online`.

**The time of a command** starts when the room begins its operation for it, so the time it waited for the
room's turn is not in it. A command that is refused before an operation starts (a role that may not send
it, a name the room does not know, a player who is not a member, a stale room, a command id that was
already answered) is not counted. A room that overrides `OnCommand` takes every name, and one it does not handle
is counted, as `_OTHER` and `rejected`. The duration histograms have bucket boundaries from 1 ms to 10 s.

**`grainwire.command`** is the name of the command when the room class declares a handler for it. Any other
name is reported as `_OTHER`, one that an `OnCommand` override takes included, because a client chooses
those names and could make a series of each.

### `grainwire.outcome`

The tag means the same in both meters.

| Value | Meaning |
|---|---|
| `ok` | It worked and was committed |
| `rejected` | It was refused: by a rule of the gateway, or by the room: a rejection from a handler, whatever code the app gave it, a payload it could not read, a command it does not know, a stale room, a player who is not a member. Nothing is wrong on the server. |
| `error` | Something is wrong on the server: a handler threw, the save failed so the command was not committed, or the room could not be reached |

So an alert on `error` is an alert on the server. A command whose handler rejected it counts as
`rejected` even if the room had to reload its state to undo it.

### Problems

`grainwire.room.problems` counts what the developer or the operator should look at. A rejection is never
one: refusing an illegal move is the room doing its job.

| `grainwire.problem.kind` | When |
|---|---|
| `command` | A command handler or `OnCommand` threw, or its result could not be serialized |
| `hook` | `OnCreate`, `OnJoin`, `OnRejoin`, `OnPresenceChanged`, `OnPlayerLeft` or `OnDeadline` threw |
| `execute` | Work that the room's own code ran through `ExecuteAsync` threw |
| `snapshot` | `GetSnapshot` threw, or its result could not be serialized. The client is told the room is unavailable, and every join to the room fails until it is fixed. |
| `save` | The room record, a block of kept events, a block of remembered commands, a chunk of the results of remembered commands, or the delete of a closing room's record could not be written. Every failed write counts, also when the command goes on and the write is tried again with the next one. |
| `reload` | The saved state could not be read back after a failure |

Most of them are logged as errors as well. `execute` is not, since the caller gets the exception.

## What the gateway reports

The meter `GrainWire.Server`. A gateway that is only an Orleans client reports it too. The tag
`grainwire.room.type` is the name of the room type when the cluster has it, and `_OTHER` when it has not: a
client can ask for any name. The room's id, a player's id and a client id are never a tag.

| Instrument | Kind, unit | Tags | What it counts |
|---|---|---|---|
| `grainwire.gateway.request.duration` | Histogram, `s` | `grainwire.room.type`, `grainwire.request.kind`, `grainwire.outcome` | From the arrival of a request at the gateway to the end of its handling |
| `grainwire.gateway.request.wait` | Histogram, `s` | `grainwire.room.type` | The part of that time in which the request waited behind earlier requests of its own connection |
| `grainwire.gateway.request.refusals` | Counter, `{request}` | `grainwire.refusal.reason` | Requests refused by a rule of the gateway's own |
| `grainwire.gateway.connection.refusals` | Counter, `{connection}` | `grainwire.refusal.reason` | Connections that GrainWire's own rules refused |
| `grainwire.gateway.connections.expired` | Counter, `{connection}` | | Connections the gateway closed because their token expired. One that ended for another reason first, its client's DISCONNECT included, is not counted. Counted a moment after the close, on another thread |
| `grainwire.gateway.deliveries` | Counter, `{message}` | `grainwire.room.type` | Copies of events and notices handed to connections |
| `grainwire.gateway.batches.dropped` | Counter, `{batch}` | `grainwire.room.type` | Batches dropped because a room sent faster than they could be published |

**The time of a request** runs from its arrival at the gateway to the end of its handling: its answer has been
handed to MqttWire, or would have been if the client had asked for none (`noreply`). Every request that was let
in and could be parsed counts once, those the gateway then refuses itself included. `grainwire.request.kind` is
`command`, `join`, `leave`, `sync` or `history`, and `_OTHER` for a system command that does not exist. The
outcome is the one of the room's reply, as in the table above; a request whose handling threw is `error`. The
buckets run from 1 ms to 10 s.

When the room says that the connection is out of it, the gateway may hold the reply until the room's own close
notice has gone out ahead of it. The request is done when the gateway is done with it, and the hold is not part of
its time. A `not_joined` whose reply is held counts as refused all the same.

**The wait** is measured on the one server, from the request's arrival to the moment the gateway starts to
handle it. A connection's requests are handled one at a time, so a request behind a slow one waits for it.

**Deliveries** count copies that MqttWire took for a connection: an event or notice for one member is one, and
one for many members is one measurement with the number of copies, none when there are none. Events held back
while a join is answered are counted when they are sent. Replies and snapshots are not deliveries.

**Expired connections** are those the gateway closed with `0xA0` because the time their authenticator gave them
(`expiresAt`) had come, counted when the gateway closes them. A connection that ends for another reason first is
not counted. Their clients reconnect at once with a fresh token, so a steady number goes with as many reconnects.

**Dropped batches** mean that a room sent faster than the gateway could publish. The clients of the room see a
gap and catch up with a sync. Each dropped batch counts, and the gateway logs a warning once for each stretch
in which it happens.

### Refusals

`grainwire.refusal.reason` of `request.refusals` is one of these:

| Reason | When | Also in `request.duration` |
|---|---|---|
| `retained`, `bad_topic`, `rate_limited`, `too_many_requests` | The request is not let in | No |
| `bad_payload` | The payload is not a JSON object, or not a MessagePack map on a connection in MessagePack | No |
| `bad_payload` | `h`, `before` or `limit` is not a number in range, or a MessagePack message holds what JSON has no form for, or a payload that is too large as JSON | Yes |
| `unknown_room_type`, `unknown_command` (a system command that does not exist), `not_joined`, `too_many_rooms` | Before the room is asked | Yes |
| `creation_limited` | The room does not exist and the player has used up their room creations: the reply is `rate-limited` | Yes |

A request that asks for no reply (`noreply`) is counted the same way. Not counted: a message on a connection
that has already ended, a subscription to another topic than the client's own inbox, and a payload over
`MaxPayloadBytes`, which MqttWire refuses. What a room refuses is in `request.duration` with the outcome
`rejected`.

`connection.refusals` counts the connections that GrainWire's own rules refused:

| Reason | When |
|---|---|
| `bad_client_id` | The client id is not 16 to 128 characters of `A-Z`, `a-z`, `0-9`, `-` and `_` |
| `authentication_failed` | The authenticator said no, or named no player or one over 256 characters |
| `authenticator_error` | The authenticator threw |
| `token_expired` | The authenticator let the client in with an `expiresAt` that had already passed |
| `client_id_in_use` | The client id is open for another player |
| `too_many_connections` | The player is at `MaxConnectionsPerPlayer` |

Not counted: a client that went away while it was being authenticated, and an authenticator that is still running
when the connect deadline passes or the server stops. A sign-in service that hangs
leaves the number flat; MqttWire's counter of refusals has those connections, as `authentication_timed_out`.
An answer the authenticator gives after that, or after the client went, is not counted either, whatever it is.
The gateway-wide `MaxConnections` is not here either: MqttWire refuses those clients itself, after the
authenticator has let them in.
[Refusals in both meters](#refusals-in-both-meters) puts the two counters side by side.

### Reading the durations together

The durations are separate signals. Do not subtract a percentile of one from a percentile of another: the
difference means nothing. The time a request waited for its room is not measured by itself either, because the
clocks of two servers cannot be compared that closely. Read them side by side:

| `request.duration` | `request.wait` | `grainwire.room.command.duration` | Look at |
|---|---|---|---|
| High | High | Low | Requests pile up on single connections: a client that sends too fast, or one slow room that holds up the client's other requests |
| High | Any | High | The room's handlers, or its storage |
| High | Low | Low | The room's queue (many senders), the network, or large snapshots |

## What the .NET client reports

The meter `GrainWire.Client`. It is reported by the process that uses `GrainWire.Client`, the player's, and not by
the server: an app that wants these numbers collects the meter itself, as above. It has no tags, and its
numbers are of all clients in the process together.

| Instrument | Kind, unit | What it counts |
|---|---|---|
| `grainwire.client.reconnects` | Counter, `{reconnect}` | Connections made again after one was lost. The first connect and an attempt that failed are not counted. |
| `grainwire.client.commands.resent` | Counter, `{command}` | Commands sent again under the same command id because their reply had not come: after a reconnect, after a room was joined again, or by the retry timer |
| `grainwire.client.syncs` | Counter, `{sync}` | Syncs sent to the server, whether the app asked for them or the client's own checks did. A call that joins a sync that is running is not counted. |

Many reconnects hint at an unstable network or a server that ends connections. Many commands sent again hint at
replies that are slow or lost, or at connections that end with commands unanswered. Many syncs hint at events that
did not arrive, so that the client has to catch up.

The browser client `@grainwire/client` reports no metrics.

## Connections, messages and bytes: MqttWire's meter

MqttWire's server carries every connection of the gateway and sees every byte, so it reports them, and GrainWire
does not repeat them. A host with a gateway has MqttWire's meter, `MqttWire.Server`, from MqttWire
`0.1.0-preview.7` on, with nothing to turn on. A silo without a gateway does not have it. The names, the tags and
the tags' values are MqttWire's, which treats them as a contract;
[its own page](https://github.com/mo-esmp/mqttwire/blob/main/docs/metrics.md) lists every value and is the
reference. This section says what they mean in a GrainWire host.

| Instrument | Kind, unit | Tags | In a GrainWire host |
|---|---|---|---|
| `mqttwire.server.connection.active` | Observable up-down counter, `{connection}` | | Connections open on this gateway |
| `mqttwire.server.connection.duration` | Histogram, `s` | `mqttwire.close.reason` | How long each connection lasted, recorded when it ends. Its count is the number of connections that ended, by reason. |
| `mqttwire.server.connection.refusals` | Counter, `{connection}` | `mqttwire.refusal.reason`, `mqttwire.reason_code` | Connections refused before they were let in: by the gateway's rules, by the authenticator, or by MqttWire itself |
| `mqttwire.server.messages` | Observable counter, `{message}` | `network.io.direction` | `receive`: the requests of clients, each one PUBLISH, those the gateway then refuses included. `transmit`: everything sent to clients' inboxes: replies, snapshots, events and notices. |
| `mqttwire.server.network.io` | Observable counter, `By` | `network.io.direction` | Bytes of MQTT received and sent, every packet included. WebSocket framing and TLS come on top. |
| `mqttwire.server.queue.length` | Observable up-down counter, `{message}` | | Messages that wait to be written, summed over all connections of the gateway. The message being written to a connection is not in it. |
| `mqttwire.server.queue.size` | Observable up-down counter, `By` | | Bytes that wait to be written, summed over all connections of the gateway: the messages of `queue.length`, and the acknowledgements and other control packets that wait behind a write, which `queue.length` does not count. The message being written is not in it. |
| `mqttwire.server.session.away` | Observable up-down counter, `{session}` | | Always 0: the gateway keeps no MQTT session. A room keeps a player's seat, and a client that comes back joins again. |

No client id, player, room, topic or address is ever a tag.

**The two queue gauges are sums for the gateway, not the room one connection has left.** `MaxOutgoingBytes` is held
against everything a connection holds, the message being written included, and the gauges leave that message out. A
large snapshot that is being written can therefore leave its connection little room while `queue.size` is near zero,
and one connection at its limit does not show in a sum over thousands. The gauges answer whether the gateway as a
whole falls behind its clients; the end of a single slow client shows in `connection.duration`, as below.

### Why connections end

The count of `connection.duration` by `mqttwire.close.reason` is the number of disconnects by reason. The reasons an
operator of GrainWire meets:

| `mqttwire.close.reason` | In a GrainWire host |
|---|---|
| `client_disconnected` | The client sent DISCONNECT before it closed the connection |
| `connection_lost`, `keep_alive_timed_out` | The connection ended without one, as when a tab is closed or a network is lost, or the client went silent |
| `taken_over` | The client came back with its client id while its old connection was still open |
| `outgoing_limit_passed` | The client read too slowly: more waited for it than `MaxOutgoingQueue` or `MaxOutgoingBytes` allow, or the gateway reached `MaxTotalOutgoingBytes` and this connection held the most |
| `write_timed_out` | One write to the client did not complete in 15 s |
| `closed_by_host` | The gateway closed it: its token expired (`grainwire.gateway.connections.expired` counts these alone), or an event for it was larger than `MaxOutgoingBytes` |
| `message_too_large_to_send` | MqttWire refused a message for it: a reply or a snapshot larger than `MaxOutgoingBytes`, or any message larger than the client accepts (the Maximum Packet Size it announced) |
| `server_stopping` | The host stopped |

**Messages that were too large have no series of their own.** `message_too_large_to_send` has only those MqttWire
refused. An event over `MaxOutgoingBytes` ends its connection as `closed_by_host`, which it shares with the expired
tokens, and nothing else in the gateway ends a connection with that reason. So over a window, `closed_by_host` less
`grainwire.gateway.connections.expired` is the number of connections closed for an event that was too large.
Compare the two over several collection intervals and not over one: the gateway counts an expiry a moment after the
close, on another thread, so it can fall into the interval after the one that has the end. The log has each case
exactly: the gateway logs an error with the room, the size and the client id for every message that was too large,
whichever of the two reasons its connection ends with, and nothing for an expired token.

A rise of `outgoing_limit_passed` together with a growing `queue.length` and `queue.size` means that clients read
more slowly than rooms send to them. [Security](security.md#limits) describes the limits behind these reasons.

### Refusals in both meters

Every connection the gateway refuses is counted twice: by the gateway, which says which of its rules refused it, and
by MqttWire, which says that the host refused it and with which MQTT reason code the client was told. So over time
`mqttwire.server.connection.refusals` with `mqttwire.refusal.reason` = `refused_by_host` follows the sum of
`grainwire.gateway.connection.refusals`. What MqttWire refuses itself is in its counter alone.

The two are counted at different moments, so they are not equal in every collection:

- The gateway counts `client_id_in_use` and `too_many_connections` a moment after the refusal, on another thread.
  One collection can have MqttWire's count without the gateway's; the next has both. Compare sums over several
  intervals.
- A refusal and MqttWire's deadline can cross. Once MqttWire has stopped waiting for the authenticator, the gateway
  counts nothing for its answer, and MqttWire counts `authentication_timed_out`. An answer that comes in the same
  instant as the deadline can still be counted by the gateway while MqttWire counts the timeout: the two then
  differ by that one connection for good.

| What refused the connection | `grainwire.refusal.reason` | `mqttwire.refusal.reason` | `mqttwire.reason_code` |
|---|---|---|---|
| The client id is not one the gateway accepts | `bad_client_id` | `refused_by_host` | `client_identifier_not_valid` |
| The client id is open for another player | `client_id_in_use` | `refused_by_host` | `client_identifier_not_valid` |
| The authenticator said no | `authentication_failed` | `refused_by_host` | `bad_user_name_or_password` |
| The token had already expired | `token_expired` | `refused_by_host` | `bad_user_name_or_password` |
| The authenticator threw | `authenticator_error` | `refused_by_host` | `server_unavailable` |
| The player is at `MaxConnectionsPerPlayer` | `too_many_connections` | `refused_by_host` | `quota_exceeded` |
| The gateway is at `MaxConnections`. MqttWire checks it after the authenticator has let the client in, so the authenticator has run and the gateway has refused nothing. | not counted | `connection_limit_reached` | `quota_exceeded` |
| The authenticator did not answer within the 10 seconds MqttWire gives it. What it answers later is not counted. | not counted | `authentication_timed_out` | `server_unavailable` |
| No complete CONNECT in time, a malformed first packet, a host that is stopping | not counted | MqttWire's own reasons | see MqttWire's page |

### What differs from GrainWire's meters

- **A listener that throws when an instrument is created stops the host from starting.** GrainWire's meters catch
  such an exception; MqttWire lets it out when its server is created, with a stack that names the listener. A
  listener that throws while an end or a refusal is recorded does no harm.
- **A listener must be fast.** MqttWire records an end inside the call that ends the connection, and a refusal
  inside the one that refuses it, on whichever thread that is: its own, in one case with its admission lock held, or
  one the gateway needs for other connections. A slow listener delays them. OpenTelemetry's only adds to sums in
  memory. The gateway closes each connection whose token has expired on a work item of its own, so a slow listener
  holds up only the connection it is measuring, whose client may then see its socket close without the `0xA0`.
- **The queues are up to 2 seconds old.** MqttWire adds them up every 2 seconds. Until the first round after a
  listener came, they report nothing, not 0.
- **Read rates, not totals.** Messages and bytes are counted only while somebody listens, so a total since the
  process started is not promised.
- **Two hosts in one process** are mixed by OpenTelemetry, as GrainWire's meters are.
  [MqttWire's page](https://github.com/mo-esmp/mqttwire/blob/main/docs/metrics.md#two-hosts-in-one-process) has a view
  that keeps them apart.
- **What they cost.** While nobody listens, nothing is counted and a message costs a check. MqttWire measured both
  cases ([its page](https://github.com/mo-esmp/mqttwire/blob/main/docs/metrics.md#what-they-cost)).

MqttWire's client reports no metrics, so `GrainWire.Client`'s three counters are all a player's process has.
