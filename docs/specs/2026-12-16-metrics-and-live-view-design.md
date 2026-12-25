# Metrics and the live room view (design)

Date: 2026-12-16
Status: approved by the owner on 2026-12-16, after the corrections that followed
[a review](2026-12-16-metrics-and-live-view-review.md). Built: the fix for unreadable payloads and the metrics
(§5). Not built: the live view.
[The plan](../plans/2026-12-16-metrics-and-live-view-plan.md) has the steps. Amended by
[an overview for the dashboard](2026-12-25-dashboard-overview-amendment-design.md) (3, 5.4, 6.1, 6.8 and 6.9).
Issue: [#14](https://github.com/mo-esmp/grainwire/issues/14) for the metrics. The live view needs an
issue of its own, opened when this design is approved.
Builds on: [the GrainWire design](2026-11-15-grainwire-design.md),
[GrainWire on MqttWire](2026-11-19-grainwire-on-mqttwire-design.md),
[message retention](2026-11-30-message-retention-design.md)
Related: [mo-esmp/mqttwire#39](https://github.com/mo-esmp/mqttwire/issues/39), MqttWire's metrics, which
gets its own design in its own repository (section 5.3 says what GrainWire needs from it).

## 1. Intent

Someone who runs GrainWire cannot see what it is doing. It logs, but it publishes no numbers, it has
no list of its rooms, and a room can be reached only by someone who already knows its id.

This work adds two things, both free and open source:

1. **Metrics** from the three .NET packages, through `System.Diagnostics.Metrics`.
2. **A live room view**: a web page that an app adds to itself, which lists the active rooms and
   opens one to show its state, its members and what went wrong in it, over an HTTP API.

It is the first step of a larger plan of the owner's: recording and replay sold as a separate
package, to self-hosted users and in a hosted version. Whether a game server is built on GrainWire in
a repository of its own is not settled; the proposal is that it is, and that GrainWire stays a
framework for any kind of room. So the live view speaks of rooms and members, never of games, and a
chat app is served by it as well as a chess server.

## 2. Goals

1. An operator can graph active rooms, joins, departures, command rates and latencies, refusals,
   problems and dropped batches with OpenTelemetry, `dotnet-counters` or Prometheus, with no
   GrainWire-specific exporter.
2. An operator can open a page and see the active rooms of the cluster, sorted so that the rooms
   that need attention come first: those that are stuck, then those with problems.
3. A room that is stuck in a handler, or that fails on every command, is visible in the list. It is
   the one the operator is looking for.
4. Opening a room shows its state, its members and their presence, its deadlines and its latest
   problems.
5. The page works in every hosting setup of [hosting.md](../hosting.md): one process, several, and
   separate gateways that are only Orleans clients.
6. Nobody sees a room's state unless the app allowed them to.
7. A room pays nearly nothing for it: no allocation per command, no storage write, no message
   between servers while nobody is looking.

## 3. Non-goals

- **Changing anything through the page**: no kicking, no closing, no editing of state. Read-only.
- **Recording, replay, and a problem history that survives a restart.** They belong to the paid
  package and get their own design. The live view keeps only what is in memory.
- **Sleeping and finished rooms.** A stored room that is not active on any silo is not listed, and
  the page does not wake it. Nor is a room whose saved state cannot be read when it activates: it
  never becomes active. Orleans logs that, and the gateway's requests for it count as `error`.
- **Signing in to the page with a bearer token only.** A browser that opens a page sends cookies,
  not tokens. An app whose users sign in with tokens protects the page with a cookie scheme, a proxy
  or a private port; `docs/dashboard.md` shows how.
- **Graphs over time.** The page shows numbers as they are now. Grafana and its like draw graphs
  from the metrics.
- **Connections and gateways in the page.** They are in the metrics.
- **Metrics in the TypeScript client.** A browser has no standard place to publish them.
- **Staff roles, and a log of who looked at what.** They belong to the paid package.

## 4. Anti-goals (failures even if it works)

- Room state can be read by anyone who finds the URL.
- Text that a player wrote runs as script in the page.
- Looking at rooms slows them down, or wakes or creates them.
- A metric has a tag whose values a client chooses, so that a hostile client can fill the operator's
  metrics store.
- One silo that does not answer makes the whole page fail.
- A room's handler can interleave with the inspection of its state.

## 5. Metrics

### 5.1 Meters

One meter per package, named after the package's root namespace: `GrainWire` (rooms),
`GrainWire.Server` (the gateway) and `GrainWire.Client`. An app subscribes to all of them with
`AddMeter("GrainWire*")`. The meter's version is the package's.

The room and gateway meters come from the host's `IMeterFactory` when it has one, so that two hosts
in one process (the tests) do not mix their numbers, and are created directly otherwise. The client
has no container, so its meter is static.

No package dependency is added: the types are part of .NET 10.

### 5.2 Instruments

Names and units follow OpenTelemetry's conventions: lower case, dots, seconds for durations, `By`
for bytes, `{thing}` for counts.

**Meter `GrainWire`.** Every instrument has the tag `grainwire.room.type`.

| Instrument | Kind, unit | More tags | What it counts |
|---|---|---|---|
| `grainwire.room.active` | Observable up-down counter, `{room}` | | Rooms active on this silo |
| `grainwire.room.members.online` | Observable up-down counter, `{member}` | | Members online in those rooms |
| `grainwire.room.created` | Counter, `{room}` | | Rooms created and committed |
| `grainwire.room.closed` | Counter, `{room}` | | Rooms ended: by `CloseRoom`, or an in-memory room whose last member is gone |
| `grainwire.room.joins` | Counter, `{join}` | | Players who became members. A member who comes back is not counted. |
| `grainwire.room.departures` | Counter, `{member}` | `grainwire.departure.reason`: `grace_expired`, `kicked`, `removed` | Members who were removed. A room that closes counts once as closed, not once per member. |
| `grainwire.room.command.duration` | Histogram, `s` | `grainwire.command`, `grainwire.outcome`: `ok`, `rejected`, `error` | From the start of a command's operation to its commit, the save included. The time it waited for the room is not in it, and a command refused before an operation starts (a role that may not send it, a name the room does not know, a repeated command id) is not counted. |
| `grainwire.room.save.duration` | Histogram, `s` | `grainwire.outcome`: `ok`, `error` | One write of the room record |
| `grainwire.room.snapshot.size` | Histogram, `By` | | The serialized view of one snapshot |
| `grainwire.room.problems` | Counter, `{problem}` | `grainwire.problem.kind` (section 6.2) | Problems, as the live view defines them |

**Meter `GrainWire.Server`.**

| Instrument | Kind, unit | Tags | What it counts |
|---|---|---|---|
| `grainwire.gateway.request.duration` | Histogram, `s` | `grainwire.room.type`, `grainwire.request.kind`: `command`, `join`, `leave`, `sync`, `history`, `_OTHER`; `grainwire.outcome`: `ok`, `rejected`, `error` | From the arrival of a request at the gateway to the end of its handling: its answer has been handed to MqttWire, or would have been if it had not asked for none (`noreply`). Every request that was let in and could be parsed counts once, those the gateway then refuses itself included. A reply that is held until the room's close notice has gone out (a `not_joined` or a room that is gone) is not waited for: the request ends when the gateway is done with it, and the hold is not part of the time. |
| `grainwire.gateway.request.wait` | Histogram, `s` | `grainwire.room.type` | The part of that time in which the request waited behind earlier requests of its own connection |
| `grainwire.gateway.request.refusals` | Counter, `{request}` | `grainwire.refusal.reason` (below) | Requests refused by a rule of the gateway's own |
| `grainwire.gateway.connection.refusals` | Counter, `{connection}` | `grainwire.refusal.reason`: `bad_client_id`, `authentication_failed`, `authenticator_error`, `client_id_in_use`, `too_many_connections` | Connections GrainWire's own rules refused |
| `grainwire.gateway.deliveries` | Counter, `{message}` | `grainwire.room.type` | Copies of events and notices handed to connections |
| `grainwire.gateway.batches.dropped` | Counter, `{batch}` | `grainwire.room.type` | Batches dropped because a room sent faster than they could be published |

**The reasons of `request.refusals`** cover every place where the gateway refuses a request:

| Reason | When | Also in `request.duration` |
|---|---|---|
| `retained`, `bad_topic`, `rate_limited`, `too_many_requests` | The request is not let in | No |
| `bad_payload` | The payload is not a JSON object | No |
| `bad_payload` | `h`, `before` or `limit` is not a number in range | Yes |
| `unknown_room_type`, `unknown_command` (a system command that does not exist), `not_joined`, `too_many_rooms` | Before the room is asked | Yes |
| `creation_limited` | The room does not exist and the player has used up their creations | Yes |

Not counted: a message on a connection that has already ended, a subscription to another topic than
the client's own inbox, and a payload over `MaxPayloadBytes`, which MqttWire refuses. What a room
refuses is in `request.duration` with the outcome `rejected`.

**What the durations can and cannot tell.** They are separate signals. Subtracting a percentile of
one from a percentile of another gives no meaningful number, and the time a request waited for its
room is not measured by itself: the clocks of two servers cannot be compared that closely.
`docs/metrics.md` says how to read them together:

| `request.duration` | `request.wait` | `command.duration` | Look at |
|---|---|---|---|
| High | High | Low | Requests pile up on single connections: a client that sends too fast, or one slow room that holds up the client's other requests |
| High | Any | High | The room's handlers, or its storage |
| High | Low | Low | The room's queue (many senders), the network, or large snapshots |

**Meter `GrainWire.Client`.** No tags: `grainwire.client.reconnects` (`{reconnect}`, successful
ones), `grainwire.client.commands.resent` (`{command}`) and `grainwire.client.syncs` (`{sync}`).

**`grainwire.outcome` means the same in both meters.** `error` says that something is wrong on the
server: a handler threw, a save failed, the room could not be reached (`handler-error`,
`not-committed`, `unavailable`, as an error reply). `rejected` is every other refusal, an unknown
command, a stale room and a room that was not found included, and every rejection of a handler whatever
code the app gave it: the status of the reply decides, the code only tells an error from another error
reply. So an operator can alert on `error`.

Rules for tags:

- A room id, a player id and a client id are never a tag.
- A command name is a tag only when the room class declares a handler for it. Every other name,
  including one that `OnCommand` takes, is reported as `_OTHER`: the client chooses those names.
- The gateway reports a room type only when it exists in the cluster, and `_OTHER` otherwise.

Duration histograms get explicit bucket boundaries from 1 ms to 10 s as advice, since .NET's
defaults are made for milliseconds.

### 5.3 What is left to MqttWire

MqttWire sees every connection and every byte, so it reports them, and GrainWire does not repeat
them. #14 asks for open connections, refusals by reason code, disconnects by reason (a client that
was too slow or a message that was too large among them), messages and bytes sent, and the depth of
the outgoing queue. Those go to mo-esmp/mqttwire#39 as GrainWire's requirements. They arrive in
GrainWire with the MqttWire version that has them, under MqttWire's meter names.

So #14 is closed only when GrainWire uses that version. Until then GrainWire's own instruments are
there and those are missing; `docs/metrics.md` says so.

### 5.4 What it costs

With no listener an instrument costs a check and allocates nothing. A clock is read for a histogram
only when it is enabled. A delivery of one event to many members adds to the counter once, with the
number of copies. The command path and the delivery path allocate the same with the meters present and
nobody listening as they do without the calls. Nothing of a measurement is therefore kept in a local of
an async method across an await, where it would cost every call its bytes: the gateway's is kept in the
request, which has room for it only when somebody listened as it arrived, and the room's in the room.
Tests assert that the calls allocate nothing, that a request nobody measures is no larger than one
without the metrics, and that the methods a command waits in keep nothing of a measurement.

.NET calls a listener inside the call that measures, and inside the one that creates an instrument. So
an exception of a listener is caught in both places, and nothing is reported with a lock held that
other players or rooms need.

## 6. The live room view

### 6.1 A summary of each active room, on its silo

Each silo keeps a table of the rooms active on it, in memory. A room enters it when it exists and is
active: at activation, or when a join starts to create it. A room that is being created is marked
so, and the metrics count it only once its creation has committed; if the creation is refused, it
leaves again. It is listed that early because `OnCreate` and the creator's `OnJoin` can hang too,
for example on a database. A room leaves the table when it closes, when it deactivates, or with the
silo. Any other call to a room that does not exist never puts it there.

| In a summary | Notes |
|---|---|
| Room type, id and incarnation | |
| Created at, active since | |
| Stored or in memory | |
| Members, members online | |
| Commands, rejections, problems | Counted since this activation. Commands are all that reached the room, except a repeated one that was answered from the record; rejections are those of them that were refused, for whatever reason. |
| Last activity | The last command, join or departure; a lease renewal is not activity |
| Running now | What has the room's turn, its command name and when it started, or nothing (6.3) |
| Latest problem | Its kind, name and time, or nothing |

The room writes its summary during its own turn. Other threads read it without a lock: each field is
read whole, but two fields of one summary may be a moment apart. That is good enough for a list.

The table is always on, and a room costs at most 256 bytes in it. The active-room and online-member
metrics read the same table. The silo also keeps totals of commands, rejections and problems that do
not go down when a room ends.

**The problems themselves are kept once per silo**, not in the summaries: the latest 1,000 of all
its rooms, and at most 10 of one room, so that one failing room cannot push out the others. Each is
at most 4,000 characters in all, which bounds them to about 8 MB on a silo. That bound is for the day
when it matters: if the database fails, every room has problems at the same moment. A problem stays
when its room closes, until newer ones push it out. A room's count can therefore be higher than the
number of problems that can still be read, and the page shows both.

### 6.2 What a problem is

A problem is something the developer or the operator should look at. A rejection is not: refusing an
illegal move is the room doing its job, so rejections are only counted.

| Kind | When |
|---|---|
| `command` | A command handler or `OnCommand` threw, or the result could not be serialized |
| `hook` | `OnCreate`, `OnJoin`, `OnRejoin`, `OnPresenceChanged`, `OnPlayerLeft` or `OnDeadline` threw |
| `execute` | Work that the room's own code ran through `ExecuteAsync` threw. The exception still goes to the caller. |
| `snapshot` | `GetSnapshot` threw, or its result could not be serialized |
| `save` | The record, a block of kept events, or a block or chunk of remembered commands could not be written. Every failed write counts, also when the commit goes on and tries again later. A block that cannot be read or deleted is no problem. |
| `reload` | The saved state could not be read back after a failure |

Each has the time, the kind, the name of the command or hook, the player who sent the command if
there was one, the exception's type and message (cut to 500 characters), and its stack trace, cut to
what is left of the 4,000 characters. A deliberate rejection is never a problem, in whichever of
these places it is thrown.

Most of these are places where `RoomGrain` logs an error today, and that logging stays. Two are not:

- **`snapshot`** is a fault that is nearly invisible now. A snapshot is built after the commit, so
  when `GetSnapshot` throws, the exception leaves the room and the client is told `unavailable`:
  every join to such a room fails, and only the gateway logs that a call failed. The room now
  records and logs it. What the client is told stays the same.
- **`execute`** is recorded and not logged, since the caller gets the exception.

**A payload that a client got wrong is not a problem.** A declared handler already rejects one as
`bad-payload`. In `OnCreate`, `OnJoin`, `OnRejoin` and `OnCommand` it is the app that calls
`RoomPayload.As<T>()`, which throws the serializer's exception, and the client is told that the
handler failed. One hostile client could fill the list of problems that way. `As<T>()` is therefore
changed to reject with `bad-payload` too, as AGENTS.md asks of malformed input and
[the protocol](../protocol.md) already describes. It is a fix in its own right, with its own tests and
its own entry in the changelog. Its rules:

- **Any exception from the serializer's `Deserialize` counts as a payload that cannot be read**, as
  it does for a declared handler. `IRoomSerializer` gives no way to tell a bad payload from a fault in
  a custom serializer. The original exception is kept as the inner one.
- **The client gets at most 500 characters of the serializer's message,** and none of it when the
  message cannot be read, so that the rejection always fits in a reply. A client can make that
  message long. The same goes for a declared handler.
- **It undoes what an exception undoes today.** With `RollbackMode.None`, `Reject` is trusted to have
  changed nothing, and an exception makes a stored room reload. A handler may have changed the state
  before it reads the payload, so this rejection is marked internally and is not trusted: the room
  reloads, as now. Handlers need no new rule.
- **A rejoin that cannot be read ends the room on the client.** Today `OnRejoin` fails with
  `handler-error`, and both clients try again with the same data for as long as they are connected.
  With `bad-payload` both close the room with the reason `removed` and the message, as they do when
  `OnRejoin` rejects. On the server the member stays a member until the grace period runs out, so the
  app can join again with data that is right. The cost: after a deployment that can no longer read
  the join data of older clients, those clients lose the room where they now keep trying. The owner
  accepted that (section 8).
- An app that catches the serializer's exception around `As<T>()` has to catch
  `RoomRejectedException` instead. The changelog says so.

### 6.3 Rooms that need attention

A room is **stuck** when one call has had its turn for more than 5 seconds. That is wider than an
operation of the pipeline: reading a page of history starts no operation, yet it can wait for
storage, and the room handles nothing else meanwhile. So the room notes what has its turn apart from
`Begin` and `End`, for history reads too. Work that the app's own grain methods and timers do outside
`ExecuteAsync` is not seen; such a room shows as one that does not answer when it is opened (6.5).

Being stuck is not a problem in the sense of 6.2, since nothing has failed yet, so it is in no
counter; it is worked out when the list is asked for. The default order of the list is **attention**: stuck rooms first, longest first;
then rooms with problems, the latest first; then the rest, the last active first. The filter "needs
attention" shows the first two groups.

### 6.4 Asking the silos

The host that serves the page asks each active silo for its part of the list and merges the answers.

- **Each silo is asked separately, with a limit of 3 seconds.** The result names the silos that did
  not answer, and the page says that the list is incomplete. During a rolling upgrade a silo on an
  older version is one of those.
- **Filtering and sorting happen on the silo.** It returns at most the number of rooms asked for
  (100 by default, 500 at most) and the count of all that matched. A room in the list is its summary
  of 6.1, with the latest problem's kind, name and time but no message or stack trace, so the longest
  list is under 1 MB for each silo. There are no further pages: with more rooms than that, the
  operator filters by type, by a part of the id, or by "needs attention".
- **What a question allocates grows with the rooms it returns, not with the rooms there are.** The
  page asks every 2 seconds, and without a filter every room matches. The silo filters and compares
  the summaries themselves, counts all that match, keeps only the best as many as were asked for, and
  makes rows and strings of those alone.
- **The sort orders** are attention (6.3), members, commands, and newest.
- **A room listed by two silos** for a moment, after a failover, is shown once: the activation that
  started later wins.
- **Viewers of the same thing cost what one costs.** The host keeps an answer for 1 second under its
  question (path, type, search, filter, sort and limit), and requests for the same thing that arrive
  while it is being fetched wait for that one fetch. It keeps at most 100 answers, and the oldest goes
  first. Viewers who search for different things each cost a question.

It must work from a host that is only an Orleans client, and one silo must be able to fail alone.
That rules out a `GrainService`, which only silos can call, and `SendControlCommandToProvider`,
which is one call for all silos. The proposal is a small internal grain, one per silo, keyed by the
silo's address and placed there by a placement director of GrainWire's own. The grain reads
the table and looks into rooms for the host (6.5), may interleave, and refuses to answer if it is not
on the silo its key names.

The silos come from Orleans' cluster manifest (`IClusterManifestProvider`), which every silo and
client holds locally and the gateway uses already. Orleans' management grain would give them too,
but it lives on one silo, and if that one hung there would be no list at all. The manifest needs
care in three ways, all seen in the source of Orleans 10.4.2:

- **A client adds itself to its own manifest.** Entries whose address is a client's
  (`SiloAddress.IsClient`) are left out.
- **A client's manifest is up to a minute old**, so a new silo can be missing from it and a dead one
  still in it. Each silo therefore answers with the silos it knows to be active, which it follows
  through the cluster's membership. The host also asks those it had not asked, and does not report
  one as missing when no silo that answered knows it.
- **Not every silo has rooms.** A silo whose manifest has no GrainWire room type is not asked. One
  that has room types but not the new grain runs an older version, and is reported as such.

### 6.5 Opening one room

The host asks the silos for the room, as in 6.4, and the one that has it in its table does the rest
on the spot. The summary and the state are read in the same turn of the room, so a summary is never
paired with the state of a later room at the same address.

**Looking can only reach a room that is already active.** An ordinary grain call cannot promise
that: if the room goes to sleep first, the call wakes it, and waking starts grace periods and
deadlines that can run the app's hooks and write to storage. So the room is not called. The silo
queues a one-time, non-interleaving grain timer on the activation its table points to. Orleans gives
its tick a turn like any other message, never forwards it to another activation, and drops it when
the activation is gone. The timer is made with `KeepAlive = false`, so a room that is being watched
goes to sleep as usual. This is how Orleans 10.4.2 behaves by its source; it is not a documented
promise, so the tests of section 9 pin it.

In its turn the room starts no operation: it renews no lease, attaches no connection and changes
nothing. It gives its state as JSON, the members with role, presence, time of joining and number of
connections (the first 500, and how many there are), the deadlines (the 100 that are due first, and
how many there are), and how many kept events there are. It does not give the kept events themselves.

- **A stuck room** does not get to the tick. The silo waits 2 seconds, then answers with the summary,
  and the page shows "`move` has been running for 14 s" in place of the state.
- **One look waits in a room at a time**, for the whole cluster. The silo remembers the tick it has
  queued until it has run, however long after the answer that is. Everyone who asks meanwhile waits
  for the same one, so refreshing the page for an hour adds nothing to a stuck room's queue.
- **State** is serialized with the room's `IRoomSerializer`, in the room's turn. If that fails, the
  page shows why.
- **State over 256 KB is not sent**, and the page shows its size. This limits what is sent, not the
  work: the serializer makes the whole array before its length is known, and the room waits while it
  does. After a state that was too large, the silo does not serialize that room's state again for one
  minute. A room with a large state returns something smaller from `GetInspectedState` (6.6).
- **The whole answer is bounded, not only the state.** A room can schedule any number of deadlines,
  with names of any length, and choose roles of any length. In a list, a text over 256 characters is
  cut. The two lists together take at most 256 KB, the deadlines first, counted before each row is
  made; the rest is left out. The error of a state that failed is cut to 500 characters, as a
  problem's message is. With the state and the room's 10 problems an answer stays under 700 KB. It
  says when a row was left out or a text was cut, and always gives the full counts.
- **A room that closes or goes to sleep while it is asked** is "not active", as if it had not been
  there.
- **A room on two silos** for a moment, after a failover: the first that answers is shown, with its
  silo and the time it became active.

### 6.6 What the room lets an operator see

`RoomGrain` gets one new virtual method:

```csharp
/// What the live room view shows as this room's state. Return null to show none.
protected virtual object? GetInspectedState() => State;
```

A room with private content returns a copy without it. It must not change the state. If it throws,
the page shows the error and the room is not affected.

The default shows everything, because hidden cards are what the operator of a card game needs to
see. Because that also means private messages in a chat room, `docs/dashboard.md` says it in the setup
steps, next to the line that adds the page, and `docs/security.md` gets an item in "Before you go
live".

### 6.7 The package

A new package, `GrainWire.Dashboard`, free and MIT like the others:

```csharp
builder.Services.AddGrainWireDashboard();
...
app.MapGrainWireDashboard("/grainwire").RequireAuthorization("staff");
```

It runs in any ASP.NET Core host that is a silo or an Orleans client of the cluster. Silos need
nothing beyond `AddGrainWire()`.

**Closed by default.** Outside the Development environment, a request to an endpoint that carries no
authorization requirement is answered `403`, with a log line that says how to fix it. An app that
protects the page in another way (a private port, a proxy) sets `AllowAnonymousAccess` on the
options. This follows the development authenticator, which refuses to run in Production in the same
way.

### 6.8 The HTTP API

Under the mapped path, JSON, `GET` only, marked `no-store`. Version 1 is part of the path, since a
hosted version and the paid package are to use the same API.

| Path | Returns |
|---|---|
| `api/v1/overview` | Cluster id; the silos, each with its rooms and online members by type, its total commands, rejections and problems, and the time of the answer; the silos that did not answer |
| `api/v1/rooms?type=&search=&attention=&sort=&limit=` | Summaries, how many matched, and the silos that did not answer |
| `api/v1/rooms/{type}/{id}` | The summary, the room's problems, its state, members and deadlines with how many of each there are and whether anything was cut, and what came of looking in: `ok`, `no-answer`, `state-failed`, `state-too-large` or `state-hidden` |
| `api/v1/problems?type=&limit=` | The latest problems of all silos, newest first: 50 by default, 200 at most |

**An incomplete answer says so.** Every answer names the silos that did not answer, and a list that
was cut gives the number of all there are.

| Situation | Answer for one room |
|---|---|
| The room was found, and looked into | `200` |
| The room was found, but did not answer in time | `200` with the summary and `no-answer` |
| Every silo answered, and none has it | `404`: it is not active |
| None of those that answered has it, and a silo did not answer | `503` with the silos missing: it may be there |

**Rates are worked out by the page, for each silo by itself**, from two answers of the same silo and
the time between them. A silo that is new, has restarted (its address then has a new generation) or
was missing from the last answer starts over and is left out of the rate until the next one. So a
silo that comes or goes never shows as a jump or a negative rate. While a silo is missing, the totals
on the page are marked as partial.

### 6.9 The page

```
GrainWire · cluster "games"                       2 of 2 silos answered

1,284 rooms     2,391 online     312 commands/s     2 need attention

Rooms    type [all ▾]   find [________]   [ ] needs attention   sort [attention ▾]
 chess/c03e…   2 of 2 online    6 min     22 commands   ⏳ move running for 14 s
 chess/8f2a…   2 of 2 online   14 min     41 commands   ⚠ move: 12 s ago
 chat/general  87 of 112       3 days  9,120 commands

chess/8f2a…   stored · silo 10.0.0.4
 State            Members                    Problems
 { "fen": "…",    anna   white  online       move  NullReferenceException  12 s ago
   "turn": … }    ben    black  reconnecting   at ChessGameGrain.Move …
```

- Three places: the rooms, one room, and the latest problems. Each has its own URL, so that a link
  to a room can be sent to a colleague.
- It asks again every 2 seconds and stops while its tab is hidden.
- Static files inside the package: plain HTML, CSS and JavaScript modules, no framework, no build
  step in `dotnet build`, and nothing loaded from another site.
- Everything that comes from a room is written as text, never as HTML, under a content security
  policy that allows no inline script. Player ids, room ids, state and exception messages can all
  hold what a player typed.
- It works in light and dark, with the keyboard, and on a narrow screen.

## 7. Approaches considered

How the live view finds its rooms was the decision that shapes the rest.

| | What it is | For | Against |
|---|---|---|---|
| A. Ask Orleans | The management grain lists active grain ids; each room is asked for the rest | Least code, no cost while nobody looks | Player counts or sorting mean a call to every room; a stuck room cannot answer |
| **B. A summary per silo** | This design | A quick list that sorts; stuck and failing rooms show; the metrics share it | A little memory per room; lost with the silo |
| C. A central database | Every room reports to a store | Sleeping and finished rooms too; survives restarts | A database and extra writes for every user |

**The owner chose B** on 2026-12-16. C's strengths are what the paid package needs, and it brings
its own store.

## 8. What the owner decided, and what this design proposes

Decided by the owner: metrics and the live view are free; replay is paid, for self-hosted users and
in the hosted version; approach B.

Proposed here, and approved with the design on 2026-12-16 (3 and 8 were put to the owner by name):

1. Connection metrics are left to MqttWire, and #14 stays open until they arrive (5.3).
2. The page is read-only (3).
3. The page shows all of a room's state unless the room says otherwise (6.6).
4. The page is refused outside Development until the app adds authorization (6.7), and signing in to
   it with a bearer token alone is not supported (3).
5. The summaries are always on, with no option to turn them off (6.1).
6. A separate package, `GrainWire.Dashboard`, with a page that has no framework and no build step
   (6.7, 6.9).
7. A room counts as stuck after 5 seconds, fixed, and stuck rooms are listed first (6.3).
8. `RoomPayload.As<T>()` rejects a payload it cannot read, where it made the handler fail before. A
   client whose rejoin cannot be read then loses the room, where it now tries again for ever (6.2).

## 9. Testing

As AGENTS.md asks, through the grain interface and the fake gateway where that is enough, and on
clusters of two silos only where it is not.

- **The payload fix:** an unreadable payload in each of `OnCreate`, `OnJoin`, `OnRejoin` and
  `OnCommand` is rejected with `bad-payload`; in both rollback modes, a stored room whose handler
  changed the state first has its saved state back; in both clients, a rejoin that cannot be read
  closes the room as `removed`, with the message, and is not tried again.
- **Metrics:** each instrument reports the right value and tags for one scripted run; an undeclared
  command and an unknown room type become `_OTHER`; every row of the table of refusals gives its
  reason, and a duration or none as the table says, with and without `noreply`; a request behind a
  slow one of its connection shows in `request.wait`; no allocation without a listener.
- **Summaries:** a room whose `OnCreate` hangs is listed as being created; one that is refused
  leaves the list; a room leaves on close, on deactivation and when an in-memory room empties; each
  kind of problem is recorded, and neither a rejection nor a malformed payload is; a stuck room
  comes before one with a newer problem; a history read that hangs makes the room stuck until it
  ends; an unfiltered question with a small limit allocates no more for many rooms than for few; the
  silo's problems stay within 1,000, 10 for each room and 4,000 characters each.
- **Across silos:** rooms of two silos are merged and sorted; a silo that does not answer leaves a
  partial list that names it; a host that is only an Orleans client, with two healthy silos, reports
  two silos and a complete answer, and finds a silo that started after it connected; a missing silo
  gives `503` for a room nobody else has.
- **One room:** its state, members and deadlines are returned; a handler that never returns gives
  the summary within the limit, and viewers who keep asking past several limits leave one tick
  waiting; a room that deactivates between the lookup and the look is not activated, and none of its
  hooks or deadlines runs; one that closes and is created again never gives the old summary with the
  new state; a room that is watched still goes to sleep; state that cannot be serialized, and state
  that is too large, are reported; a room with very many deadlines with very long names gives an
  answer within its bound that says it was cut.
- **Access:** `403` without authorization outside Development; `GetInspectedState` is what is shown.
- **The page:** a Playwright test against the chess sample opens the list, opens a game, sees a move
  arrive, and sees a player id that contains HTML as text. The rate is tested by itself, with a silo
  that goes missing, comes back and restarts.
- **The benchmark:** `run --runs 3` before and after, by the
  [method](../step-7-measure-again.md) AGENTS.md names, in four states: nobody looking, the list and
  one room asked for every 2 seconds, rooms that fail with nobody looking, and rooms that fail while
  the list and a room are asked for. Failing costs by itself (exceptions, logging, the problems
  kept), so what looking costs meanwhile is the difference between the last two, run with the same
  settings and as many times. The targets: no difference in
  latency or CPU beyond the spread of the old version against itself while nobody looks; at most 256
  bytes for each room; and at most 8 MB for the problems of a silo whose rooms all fail. What looking
  costs is reported.

## 10. Documents that change

- New: `docs/metrics.md` (every instrument, and how to collect them) and `docs/dashboard.md`.
- `docs/security.md` (who may open the page, what it shows), `docs/rooms.md` and
  `docs/api-reference.md` (`GetInspectedState`), `docs/hosting.md`, `README.md`, `CHANGELOG.md`, and
  the map in `AGENTS.md`.
- The chess sample adds the dashboard, in Development.
- The wire format does not change, nor does the code of either client. What a client sees changes in
  one case, an unreadable payload (6.2): `docs/rooms.md`, `docs/api-reference.md` and `CHANGELOG.md`
  say so.

## 11. Order of work

Each is a pull request of its own.

1. The fix to `RoomPayload.As<T>()` (6.2).
2. Metrics of the rooms, the gateway and the .NET client, with the table of summaries behind the two
   observable counters (#14).
3. The rest of the summaries, the problems, the per-silo grain and looking into a room.
4. `GrainWire.Dashboard`: the API, access, the page and the sample.

MqttWire's metrics (mo-esmp/mqttwire#39) are designed and built in its repository at any time, and
picked up here when they ship.

## 12. Left to the builder

- The shape of the summary in memory, and how the counts are kept without walking a room's members
  on every operation.
- How the one-per-silo grain is placed, if something simpler meets section 6.4.
- How the silo gets its turn in a room, if something simpler than a timer meets section 6.5: it
  reaches only the activation in the table, takes a turn, and does not keep the room active.
- The exact bucket boundaries, the page's look and the JSON field names.

## 13. What the build changed

Two things were settled while step 3 was built, in the review of its pull request (2026-12-18), and
the rest while step 4 was built (2026-12-18). Where they differ from sections 6.3 to 6.9, this
section holds.

1. **A look has the room's turn (6.3, 6.5).** While the room's own code runs for a look
   (`GetInspectedState` and the serializer), the summary notes the look as what has the turn, so
   a look that hangs shows the room as stuck. It still starts no operation and changes no last
   activity; the row it answers with is the room as it was before the look.
2. **A silo whose manifest no silo had yet counts as one that did not answer (6.4, 6.8).** An
   active silo that no answer could say has rooms or not is not asked, and is named among the
   silos that did not answer, so that a room not found is answered `503` and not `404`. A silo
   known to have no rooms is still left out.

Settled while step 4 was built (2026-12-18):

3. **A question still being asked is never pushed out of the host's answers (6.4).** The host keeps
   at most 100 questions, those being asked included, and drops the oldest answer first. When all
   100 are being asked, a new question is not asked and is answered `503`.
4. **One question can take about 6 seconds (6.4).** Each silo has 3 seconds from when it is asked.
   A silo first named in another silo's answer is asked only when that answer arrives, so a
   question can take the limit twice.
5. **Only `IAuthorizeData` opens the dashboard (6.7).** An endpoint passes when it carries
   `IAuthorizeData` (`RequireAuthorization`, `[Authorize]`) and no `IAllowAnonymous`. A fallback
   policy of the app is no requirement on the endpoint. An `AuthorizationPolicy` or an
   `IAuthorizationRequirementData` added as raw metadata does not count either: ASP.NET Core
   refuses to run an endpoint without authorization middleware only for `IAuthorizeData`, so an
   app without that middleware would let anyone in. The warning is logged once per host.
6. **The statuses of the API (6.8).** A parameter that is not valid, or given twice, is `400`. A
   question is `503` also when 100 are being asked at once, and when it failed on the host (the
   first such failure is logged at warning level). One room is `503`, not `404`, also when a silo
   runs an older version. Every answer other than `200` is `application/problem+json`, and a
   room's `404` and `503` name the missing silos. The overview gives each silo the number of its
   rooms that need attention.
7. **What the page does with an answer it cannot show (6.9).** A redirect, a `401`, a `403` or a
   body that is not JSON with a status below `500` means signed out: the page says so and stops
   asking. A body that is not JSON with a status of `500` or more, as a proxy's error page, marks
   the numbers as old, and the page asks again. After a `400` for the list it stops asking until
   the filters or the place change. A room whose type or id is `.` or `..` cannot be opened from
   the page, since a browser takes such a part out of a path. The page's address without its
   trailing slash is redirected to it, and the page's files are marked `no-cache`.
