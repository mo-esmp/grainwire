# ADR 0003: The gateway and the .NET client run on MqttWire

Date: 2026-11-29
Status: Accepted

GrainWire used MQTTnet 5 for both ends of its connections: the broker inside the gateway and the
MQTT client inside `GrainWire.Client`. Both now run on
[MqttWire](https://github.com/mo-esmp/mqttwire), the owner's own MQTT 5 connection server and
client. The [design](../specs/2026-11-19-grainwire-on-mqttwire-design.md) says why and how; its
[amendment](../specs/2026-11-29-client-on-mqttwire-amendment-design.md) records what the client
step settled. This record says what was built in the gateway step
([the plan](../plans/2026-11-29-step-6-gateway-on-mqttwire-plan.md)), where it differs from the
design, and what changed for apps, clients and operators.

## Why

- **Memory per connection.** [Step 0](../step-0-idle-memory.md) measured an idle, joined
  connection at about 34,000 bytes of live managed memory, against a floor of about 11,900 bytes
  for a bare ASP.NET Core WebSocket. About 11,500 of the bytes above the floor were MQTTnet's and
  the second Connections layer's it sits on; GrainWire's own objects were at least 2,700. The
  owner's target for a joined connection is the floor plus 3 KB.
- **Only what is used.** GrainWire needs a connection server, not a broker: it routes nothing
  between clients, stores no sessions and keeps no retained messages.
- **Control over the APIs.** What the gateway needed and MQTTnet did not offer is in
  [ADR 0001](0001-library-apis.md) and in differences 1, 4 and 10 of
  [ADR 0002](0002-implementation-notes.md): the Will at CONNECT, a disconnect when a queue
  overflows, and one atomic step to admit a connection.

Nothing was measured in the gateway step itself. The second measurement, old against new on the
same machine, came after it ([issue 10](https://github.com/mo-esmp/grainwire/issues/10)); what it
found is under "What was measured" below.

## Pinned versions

| Package | Version | Used by |
|---|---|---|
| `MqttWire.Server` | exactly `0.1.0-preview.7` | `GrainWire.Server` |
| `MqttWire` | exactly `0.1.0-preview.7` | `GrainWire.Client`, and `MqttWire.Server` itself |
| `MQTTnet` (the client) | 5.2.0.1603 | the tests and the benchmark only |

The gateway step and the measurement below used `0.1.0-preview.4`. The move to `0.1.0-preview.6`
changed one thing in GrainWire: `IMqttWireHandler.OnSubscribe` takes the client's
`MqttSubscribeOptions` in place of the QoS it asked for. The gateway reads its QoS and ignores
the other options, as it accepts only the client's own inbox. Nothing was measured again.

The move to `0.1.0-preview.7` brings MqttWire's metrics, which a gateway's host reports under MqttWire's own meter,
`MqttWire.Server` ([Metrics](../metrics.md#connections-messages-and-bytes-mqttwires-meter)); with them
[issue 14](https://github.com/mo-esmp/grainwire/issues/14) is done. MqttWire records the end of a connection inside
the call that closes it, and a refusal when it stops waiting for its handler, and a metrics listener runs inside the
call that records. Two things changed in the gateway for that. A connection whose token has expired is closed on a
work item of the thread pool and no longer on the one expiry timer, so a slow listener holds up only the connection
it is measuring. And what an authenticator answers after MqttWire has stopped waiting for it is no longer counted
among the gateway's refusals.

It was checked for a regression, with nobody listening to the meters, on a 4-core Linux container and not on the
machine of the reports, so these figures stand beside each other and not beside the reports': `run --rooms 1000
--members 200 --seconds 15 --runs 3`, `main` at `bc793e6` against the branch, the medians of a set's three runs.

- **Bytes allocated: no difference.** From sets run with `DOTNET_GCDynamicAdaptationMode=0`, three of `main` and two
  of the branch (`main`, the branch before the two changes above, `main`; later `main` and the branch with them).
  The gateways allocated 39.2, 39.3 and 39.5 MB on `main` and 39.3 and 39.1 MB on the branch while the small rooms'
  commands ran, and 12.4, 12.6 and 12.4 MB against 12.4 and 12.4 MB while the big room's events ran. The silo:
  128.7, 128.8 and 128.8 MB against 128.8 and 128.8 MB, and 59.6, 60.4 and 59.6 MB against 59.6 and 59.6 MB.
- **Latency and CPU time: no difference that this container can show, and a small cost of CPU time is not ruled
  out.** From six sets with the default collector, one at a time and in this order, within half an hour (the last two
  allocation sets ran between branch B and `main` C):

  | Median of three runs | `main` A | `main` B | Branch A | Branch B | `main` C | Branch C |
  |---|---|---|---|---|---|---|
  | Small rooms, request to reply p50 (ms) | 1.3 | 1.4 | 1.5 | 1.6 | 1.6 | 1.7 |
  | Small rooms, request to reply p95 (ms) | 4.7 | 5.5 | 4.1 | 5.2 | 5.2 | 4.7 |
  | Small rooms, request to reply p99 (ms) | 11.6 | 11.4 | 8.9 | 18.2 | 14.2 | 11.5 |
  | Small rooms, gateways' CPU time (s) | 8.6 | 9.2 | 9.2 | 9.3 | 9.3 | 10.1 |
  | Small rooms, silo's CPU time (s) | 5.3 | 5.8 | 5.8 | 6.3 | 6.1 | 5.9 |
  | Big room, request to reply p50 (ms) | 4.7 | 4.9 | 4.6 | 4.8 | 4.5 | 4.7 |
  | Big room, request to reply p95 (ms) | 7.5 | 7.2 | 8.3 | 7.8 | 8.8 | 8.4 |
  | Big room, request to reply p99 (ms) | 26.6 | 15.2 | 23.1 | 18.3 | 13.6 | 10.6 |
  | Big room, command to event p99 (ms) | 26.6 | 14.5 | 23.1 | 18.1 | 18.7 | 32.8 |
  | Big room, gateways' CPU time, events (s) | 2.0 | 1.9 | 2.3 | 2.5 | 2.3 | 2.3 |
  | Big room, silo's CPU time, events (s) | 0.8 | 0.8 | 0.9 | 0.9 | 0.8 | 0.8 |

  No command failed, no delivery was missing and no connection ended in any set. `main` A and B are its spread
  against itself, as [the method](../benchmarks.md) asks. Against those two alone, the branch's A and B are higher,
  by that method's rule, in one figure and by the last digit in another: the gateways' CPU time while the big
  room's events ran (2.3 and 2.5 s, both above 2.0 and 1.9 s and by more than those two differ) and the silo's
  there (0.9 against 0.8 s). Every other figure is within `main`'s spread. So `main` was run a third time, after
  the branch, and it gave 2.3 and 0.8 s there, and its own highest p50 and CPU times in the small rooms: the figures
  rose over the half hour for both versions. Over the six sets the branch's latencies are within `main`'s range,
  except the small rooms' p50 in the last set (1.7 ms, after 1.6 ms for `main` in the set before it) and one high
  p99 in a set (18.2 ms in the small rooms, 32.8 ms in the big room). The branch's CPU times lie in `main`'s range
  or above its highest set: by 0.2 s for the gateways while the big room's events ran, where `main` alone spans
  0.4 s; by 0.2 s for the silo in the small rooms, where `main` spans 0.8 s; by 0.1 s for the silo in the big room;
  and in the last set by 0.8 s for the gateways in the small rooms (10.1 against 9.3 s), where `main` spans 0.7 s.
  A cost of a few tenths of a second of CPU time in 15 seconds is therefore neither shown nor excluded here; that
  takes the reports' machine.

`MQTTnet.Server` and `MQTTnet.AspNetCore` are gone from the repository. MQTTnet's client stays in
the tests and the benchmark, so the gateway keeps being checked by an MQTT implementation that
is not MqttWire's.

**The last commit that uses MQTTnet in the gateway** is `5fb44b0`, the parent of the commit that
merged this change into `main` (`962ae71`). It has the tag **`last-mqttnet-gateway`**, made by
the owner on 2026-11-29. `GrainWire.Client` left MQTTnet in that same commit; MQTTnet's client
stays in the tests and the benchmark.

**The "before" side of the benchmark is built from that commit with today's benchmark**, so
that both sides are measured by the same code. `bench/GrainWire.Bench` names no type of the MQTT
server for this reason: it finds the server's name and version, and sets `MaxOutgoingBytes`,
which the old gateway does not have, by name.

```bash
git worktree add --detach ../grainwire-before last-mqttnet-gateway
rm -r ../grainwire-before/bench/GrainWire.Bench
cp -r bench/GrainWire.Bench ../grainwire-before/bench/GrainWire.Bench
dotnet build ../grainwire-before/bench/GrainWire.Bench -c Release
dotnet ../grainwire-before/bench/GrainWire.Bench/bin/Release/net10.0/GrainWire.Bench.dll run --runs 3
```

Every report of the benchmark starts with the commit and the MQTT server it measured.

## What was built

- `Gateway` is MqttWire's handler (`IMqttWireHandler`). Its policy, its messages and its reason
  codes are the ones it had; they moved from MQTTnet's seven events into six methods.
- **A connection's state is one object with one lock** (`GatewayConnection`), carried in
  MqttWire's state slot. An idle connection holds no channel, no worker task, no dictionary and
  no timer: the rooms are a list made on the first join, the rate limiter is two numbers, and
  requests that wait are linked to each other.
- **Requests run only while there is work** (`RequestPump`). A request that finds nothing
  running for its connection queues the connection itself to the thread pool; requests that
  arrive meanwhile are linked behind it. The rule is the one the channel and its worker kept:
  one at a time, in order, at most `MaxPendingRequests` waiting, every accepted request handled
  after a close, the detach last.
- **The gateway has no table of connections of its own.** A room's events are sent through the
  room's own table of connections; a reply goes to the connection that asked, and to the
  connection that has its client id now when that one has ended.
- **Delivery never waits.** `TrySend` takes a message or says why not, so one member that has
  stopped reading does not hold up the others.
- **Stopping is bounded.** MqttWire closes every connection with `0x8B`; the gateway then gives
  the requests it had accepted 5 seconds in total.

## Where the code differs from the design

Section numbers are the design's.

| # | Design said | What was built | Why |
|---|---|---|---|
| 1 | `OnClosed` gives the player's slot back "unless the reason is taken over" (5.2). | Each connection carries a "holds a slot" flag. A takeover by the same player moves the flag to the new connection; `OnClosed` gives a slot back only when the flag is set, whatever the reason. | MqttWire may hand `OnAdmit` a connection that is already closing for another reason. Its `OnClosed` then reports that reason, and the count would drift by one. |
| 2 | Replies and snapshots are "looked up when they are sent" (5.4). | A reply is sent on the connection that asked. Only when that connection is no longer open is its client id looked up, and the connection found gets the reply only when it is the same player's. | The lookup takes a lock of MqttWire's server that every admission takes. A client id is kept from other players only while its connection is open, so the connection that has it later may be another player's. |
| 3 | `DisconnectAsync` closes a connection through MqttWire (5.5). | `Gateway.Disconnect(clientId)`, internal and synchronous. | MqttWire's `Close` never waits, so there is nothing to await. Only the tests' fault injection uses it. |
| 4 | (not said) | A lease renewal that is waiting for a room is given up when the gateway stops. | A room whose handler does not return held the renewal, and with it the host's stop, until the host's own shutdown timeout. 5.5 asks that such a room does not keep the process from stopping. |
| 5 | `MaxQoS` is "1 or 2" (5.5); its type is not said. | `int`. | `QosLevel` belongs to `GrainWire.Client`, which the server does not reference, and MqttWire's own type must not be on GrainWire's public surface. |
| 6 | `MapGrainWire` maps MqttWire's endpoint (5.5). | It also calls `UseWebSockets()`. | MQTTnet's endpoint did not need the WebSocket middleware and MqttWire's does. Hosts written for the old gateway keep working unchanged. |
| 7 | `ScriptedGateway` is rebuilt in this step (5.7). | It was rebuilt in the client step. | See the amendment, section 4. |
| 8 | The TypeScript client gains `commandQos` and `inboxQos` (5.6). | It also gains `NotSentError`: a request fails at once when the server's maximum QoS is below `commandQos`. | The amendment, section 5, leaves this to the gateway step. Without it such a client would be disconnected with `0x9B` on every request and reconnect for ever. |

One fault was found and fixed on the way. A join could add a connection to a room's table at the
moment the lease renewal removed that table for being empty, leaving the connection in a table
nobody reads. Delivery did not use that table before, so it showed only as a lease that was not
renewed. Adding to a table and retiring it now exclude each other.

The review of the change found a second fault of the same kind. A connection's membership of a
room is kept in two places, the room's table and the connection's own list, and they were changed
one after the other. A join and a drop of the same connection at the same moment (a closure
notice or a lease renewal on one thread, the reply to a join on another) could end with the
connection in its list and not in the table: it believed it was joined and got no events. The
two places are now changed in one step under the table's lock. A drop that arrives after a newer
join still ends that membership, as it did before this change; it now does so in both places,
so the gateway answers the client's next sync with `not-joined` and the client joins again.

The owner's review found five more.

- **A join that finishes late.** A connection is replaced while its join is with the room, and
  the join finishes after the replacement has joined. It put the older connection in the room's
  table in place of the newer one, and the older connection's clean-up then removed the entry:
  the replacement was in its own list and not in the table. A room's table now keeps the newer
  generation, as the room itself does, and the late join changes nothing.
- **A reply for another player.** A client id is kept from other players while its connection
  is open, not afterwards. A reply whose connection had ended was sent to whichever connection
  had the client id by then. It now goes there only when that connection is the same player's.
- **A copy only to refuse it.** A request that arrived while `MaxPendingRequests` of its
  connection were waiting was copied, up to `MaxPayloadBytes`, before it was refused. The
  gateway now asks first. Only the connection's read path adds requests, so room that is found
  is still there when the request is added.
- **A copy for every member only to refuse it.** An event over `MaxOutgoingBytes` was copied
  for each member before MqttWire refused each copy. The gateway now compares the event's
  length with the limit before it makes a copy; a member whose copy would not fit is closed
  with `0x95` and the error is logged, as before. A copy that fits the gateway's limit and not
  the client's own maximum packet size is still made, and refused by MqttWire.
- **A join that can never be sent.** Both clients tried to join a room again, with a new
  request each time, on a connection whose server takes no message at the client's command QoS.
  They now leave the room as it is until the next connection.

## What changed for apps, clients and operators

These are the changes of section 5.8 of the design, as built. Differences 1, 4 and 10 of
[ADR 0002](0002-implementation-notes.md) no longer apply.

| # | Before | Now |
|---|---|---|
| 1 | A Will was treated like any other publish from that client. | A CONNECT that carries a Will is refused with `0x87`. |
| 2 | Every message for a connection was queued; more than `MaxOutgoingQueue` at once disconnected it, even if it was reading normally. | Only messages that are waiting count, and `MaxOutgoingBytes` is a hard limit in bytes beside the count. |
| 3 | A slow consumer lost a message at the limit and was then disconnected. | It is disconnected at the limit, or when one write of at most 64 KB has not completed after 15 s. |
| 4 | Connections per player were checked twice. A reconnect with a client id that was still open needed a second slot. | Checked once, atomically. A takeover by the same player inherits the slot. |
| 5 | A second connection with a client id took over whoever it belonged to. | A client id that is open for another player is refused with `0x85`, "The client id is in use." |
| 6 | A client that asked for no keep-alive got none. | It is told 60 s, and so is one that asked for more. |
| 7 | The server sent WebSocket ping frames. | It sends none; MQTT's keep-alive is the only one. |
| 8 | A client's "maximum packet size" was whatever MQTTnet made of it. | Less than 4 KiB is refused; a message that does not fit closes the connection with `0x95`. |
| 9 | Refusals always carried a reason string, of any length. | It is cut to 256 bytes, and left out where the client asked for no problem information. |
| 10 | Enhanced authentication and subscription identifiers were whatever MQTTnet made of them. | Refused (`0x8C`, `0xA1`). CONNACK announces "no subscription identifiers", "receive maximum 256", and "maximum QoS 1" when the gateway is capped. |
| 11 | Every inbox message was delivered at QoS 0. | It is delivered at the QoS the client subscribed with, capped by `MaxQoS`. Both GrainWire clients subscribe at QoS 0 by default. |
| 12 | A command published at QoS 2 was whatever MQTTnet made of it. | It is accepted through the QoS 2 exchange. A client that publishes above `MaxQoS` is disconnected with `0x9B`. |
| 13 | A message of any size was sent to a connection. | A message larger than `MaxOutgoingBytes` (1 MiB by default) is not sent; the connection is closed with `0x95` and an error is logged with the room and the size. |
| 14 | When the host stopped, MQTTnet's server stopped with it. | Every connection is closed with `0x8B`, and the gateway stops within a bound. |
| 15 | A publish over `MaxPayloadBytes` was refused, whatever its size. | It is refused as before; a packet of more than 16 times the limit ends the connection with `0x95`. |
| 16 | A gateway started with any option values. | The options are checked when the gateway is mapped and when the host starts. A gateway with an invalid value does not start. |

Rows 15 and 16 are not rows of 5.8: row 15 is MqttWire's rule for `MaxPublishPayloadBytes`, and
row 16 is in 5.10.

What MqttWire implements of MQTT 5, packet by packet and property by property, is in its
[mqtt-support.md](https://github.com/mo-esmp/mqttwire/blob/main/docs/mqtt-support.md).

## What was measured

On 2026-11-29, `962ae71` against `5fb44b0` on the same machine, three runs of each workload,
with the old code first measured against itself.
[The report](../step-7-measure-again.md) has the method and every run;
[benchmarks.md](../benchmarks.md) has the medians beside those of 2026-11-15.

| | On MQTTnet | On MqttWire |
|---|---|---|
| An idle connection that has joined a room (the floor is 11,921 bytes; the target 14,993) | 34,101 bytes | **14,053 bytes** |
| The same after it has sent and received | 35,671 bytes | **14,312 bytes** |
| Many small rooms: request to reply, p50 and p95 | 4.3 and 10.4 ms (4.8 and 9.8 ms in a second set) | **1.3 and 5.0 ms** |
| Big room: command to event at every member, p50 and p95 | 16.8 and 29.9 ms (19.3 and 31.4 ms) | **9.1 and 17.5 ms** |
| Many small rooms: the gateways' CPU time, bytes allocated, collections | 71.8 s, 17,811 MB, 1,030 | **13.0 s, 413 MB, 2** |
| Failed commands, missing or duplicated deliveries, connections that ended, at 1 and 2 times the rate | none | none |
| The same at 4 times the rate | deliveries missing in two runs of three | none |
| Presence messages that do not arrive while a room of 1,000 fills (of 499,500) | 10 (2) | 298 |

- **The target of step 0 is met** in states 2 and 3: the floor + 2,132 bytes and the floor +
  2,391 bytes, against the floor + 3 KB. The choices made for memory in the gateway step hold.
- **Latency is not worse**: every p50 and p95 that decides, in each run of the new code, is
  below the lowest run of the old code.
- **The limits stay as they are.** In the big room no connection had more than 31 messages or
  96 KiB waiting, where `MaxOutgoingQueue` allows 1,000 and `MaxOutgoingBytes` 1 MiB.
- **QoS has a price**, reported and not part of success: with every inbox of the big room at
  QoS 1 or 2, "command to event" and the gateways' CPU time go up. An idle connection that has
  received at QoS 2 costs what one at QoS 0 costs.

## Not done, or not verified

- **A member that joins while others join can miss their presence messages.** The gateway
  attaches a member to a room when the room's reply to its join is back; a presence message the
  room sends before that is not delivered to that member, and its client repairs the gap with a
  sync. The old gateway delivered presence seconds late, which hid the window; this one delivers
  at once, and about 300 of the 499,500 presence messages of a filling room of 1,000 did not
  arrive, against 1 to 16 before. Whether the gateway should attach earlier, or keep what
  arrives in between, is open.

  *Closed since, by [issue 21](https://github.com/mo-esmp/grainwire/issues/21): the gateway does
  both. It attaches the member when it asks the room, keeps what the room sends the member until
  the answer is back, and sends that behind the snapshot
  ([ADR 0002](0002-implementation-notes.md), difference 13).*
- **What else the measurement left open** is in section 9 of [the report](../step-7-measure-again.md):
  about 300 bytes per connection that stay after activity and were not attributed (they are
  not pooled buffers, and state 3 is inside the target with them); the silo's CPU time, which
  is higher with the new gateways although the gateways and the silo together use less than a
  third of what they did; and the gateways' memory per connection after a big room has filled at
  QoS 1 or 2.
- **After every connection has gone, the memory comes back in two steps**: most of it at once,
  and the rest when Kestrel's buffer pool has let its blocks go and the gateway's own timers
  have run out (a player's join window after a minute, a room's place in the order of batches
  after ten). Twelve minutes after 12,000 connections had gone, 3.7 MB was left of about 164.
  The old gateway was not measured after 12 minutes.
- **The test of a client that stops reading** fills the loopback socket of one client until the
  gateway's limit is passed. How much that takes depends on the operating system's socket
  buffers; the test sends until the client is disconnected, for at most 400 bursts of about
  200 KB.
