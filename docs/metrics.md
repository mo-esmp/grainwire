# Metrics

GrainWire reports what its rooms, its gateway and the .NET client do through `System.Diagnostics.Metrics`, the
metrics API of .NET. Nothing is added to your app to get it: no package, no setting. While nobody listens, an
instrument costs a check and allocates nothing, and no clock is read for it.

A listener that throws does no harm to a room, the gateway or the client: its exception is dropped, without a log
line. When it throws while .NET tells it of a new instrument, that instrument stays without measurements for as long
as the host runs, for every listener; only the two observable counters are still reported.

This page describes three meters: the one of the rooms, `GrainWire`, the one of the gateway, `GrainWire.Server`,
and the one of the .NET client, `GrainWire.Client`. Open connections and bytes are in
[what is not here yet](#what-is-not-here-yet).

## Subscribing

The meters are called `GrainWire`, `GrainWire.Server` and `GrainWire.Client`. With OpenTelemetry:

```csharp
builder.Services.AddOpenTelemetry()
    .WithMetrics(metrics => metrics
        .AddMeter("GrainWire*")
        .AddOtlpExporter());
```

`AddMeter("GrainWire*")` subscribes to all of GrainWire's meters, the ones of later versions too. It
does not subscribe to MqttWire's, which has a name of its own (`MqttWire.Server`) and comes with a later
version of MqttWire.

To look at it at once, without an exporter, use `dotnet-counters`:

```
dotnet-counters monitor --name MyApp --counters GrainWire,GrainWire.Server,GrainWire.Client
```

`--counters` takes a comma-separated list of meter names, and no wildcard. Name the meters of the process you
look at: the rooms and the gateway are in the server, the client in the player's process.

**One host per process.** The meters of the rooms and the gateway come from the host's `IMeterFactory`, which
keeps two hosts in one process apart for a listener that looks at `Meter.Scope`. OpenTelemetry does not: it takes
every meter of a name in the process, so two hosts in one process are mixed there. One host per process, the usual
case, is not affected. The client's meter is static, and a silo without `AddGrainWire()` has no factory to take
it from: each shares one meter in the process.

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
| `bad_payload` | The payload is not a JSON object | No |
| `bad_payload` | `h`, `before` or `limit` is not a number in range | Yes |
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
leaves the number flat.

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

## What is not here yet

Open connections, refused connections by MQTT reason code, disconnects by reason, messages and bytes sent, and
the depth of the outgoing queue belong to MqttWire, which sees every connection and every byte. They come with the
MqttWire version that reports them, under MqttWire's meter names, and GrainWire does not repeat them.
Until then they are missing.
