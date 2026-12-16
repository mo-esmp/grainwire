# Metrics

A GrainWire server reports what its rooms do through `System.Diagnostics.Metrics`, the metrics API of
.NET. Nothing is added to your app to get it: no package, no setting. While nobody listens, an
instrument costs a check and allocates nothing, and no clock is read for it.

This page describes the meter of the rooms, `GrainWire`. Connections and bytes are in
[what is not here yet](#what-is-not-here-yet).

## Subscribing

The meter is called `GrainWire`. With OpenTelemetry:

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
dotnet-counters monitor --name MyApp --counters GrainWire
```

**One host per process.** The meters come from the host's `IMeterFactory`, which keeps two hosts in one
process apart for a listener that looks at `Meter.Scope`. OpenTelemetry does not: it takes every meter of a
name in the process, so two hosts in one process are mixed there. One host per process, the usual case, is
not affected.

## What is reported

Every instrument has the tag `grainwire.room.type`, the name of the room type. The room's id, a player's
id and a client id are never a tag: there would be no end to them.

| Instrument | Kind, unit | More tags | What it counts |
|---|---|---|---|
| `grainwire.room.active` | Observable up-down counter, `{room}` | | Rooms active on this silo |
| `grainwire.room.members.online` | Observable up-down counter, `{member}` | | Members online in those rooms |
| `grainwire.room.created` | Counter, `{room}` | | Rooms created and committed |
| `grainwire.room.closed` | Counter, `{room}` | | Rooms ended: by `CloseRoom`, or an in-memory room whose last member is gone |
| `grainwire.room.joins` | Counter, `{join}` | | Players who became members. A member who comes back is not counted. |
| `grainwire.room.departures` | Counter, `{member}` | `grainwire.departure.reason`: `grace_expired`, `kicked`, `removed` | Members who were removed. A room that closes counts once as closed, not once per member. |
| `grainwire.room.command.duration` | Histogram, `s` | `grainwire.command`, `grainwire.outcome` | From the start of a command's operation to its commit, the save included |
| `grainwire.room.save.duration` | Histogram, `s` | `grainwire.outcome`: `ok`, `error` | One write of the room record |
| `grainwire.room.snapshot.size` | Histogram, `By` | | The serialized view of one snapshot |
| `grainwire.room.problems` | Counter, `{problem}` | `grainwire.problem.kind` | Problems, as below |

The two observable counters are per silo. A room type that has had rooms goes on being reported as 0 when
it has none. A room that is being created is not counted until its creation has committed.

**The time of a command** starts when the room begins its operation for it, so the time it waited for the
room's turn is not in it. A command that is refused before an operation starts (a role that may not send
it, a name the room does not know, a player who is not a member, a stale room, a command id that was
already answered) is not counted. The duration histograms have bucket boundaries from 1 ms to 10 s.

**`grainwire.command`** is the name of the command when the room class declares a handler for it. Any other
name is reported as `_OTHER`, one that an `OnCommand` override takes included, because a client chooses
those names and could make a series of each.

### `grainwire.outcome`

| Value | Meaning |
|---|---|
| `ok` | It worked and was committed |
| `rejected` | The room refused it: a rejection from a handler, a payload it could not read, a command it does not know, a stale room, a player who is not a member. Nothing is wrong on the server. |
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
| `save` | The room record, a block of kept events, or a block of remembered commands could not be written. Every failed write counts, also when the command goes on and the write is tried again with the next one. |
| `reload` | The saved state could not be read back after a failure |

Most of them are logged as errors as well. `execute` is not, since the caller gets the exception.

## What is not here yet

Open connections, refused connections, disconnects by reason, messages and bytes sent, and the depth of
the outgoing queue belong to MqttWire, which sees every connection and every byte. They come with the
MqttWire version that reports them, under MqttWire's meter names, and GrainWire does not repeat them.
Until then they are missing.
