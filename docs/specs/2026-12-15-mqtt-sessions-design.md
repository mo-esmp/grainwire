# MQTT sessions across a reconnect (design)

Date: 2026-12-15
Status: proposed, for the owner's decision. Nothing is built. Section 12 is the recommendation and
section 13 the questions for the owner.
Issue: none yet. One is opened if the owner takes this further.
Builds on: [the GrainWire design](2026-11-15-grainwire-design.md),
[GrainWire on MqttWire](2026-11-19-grainwire-on-mqttwire-design.md), [the wire protocol](../protocol.md),
[the guarantees](../guarantees.md), and MqttWire's
[sessions design](https://github.com/mo-esmp/mqttwire/blob/main/docs/specs/2026-12-09-sessions-design.md)
and [its measurement](https://github.com/mo-esmp/mqttwire/blob/main/docs/bench/2026-12-sessions.md), shipped in
MqttWire `0.1.0-preview.6` (#43).
Amends, if it is built: section 7.4 of the GrainWire design ("MQTT session settings": Clean Start
`true`, Session Expiry `0`, server-to-client QoS 0); sections 5.2, 5.3 and 5.6 of GrainWire on
MqttWire (the gateway as MqttWire's handler, GrainWire's state for a connection, the client);
sections 1 and 5 of the wire protocol; and the guarantees' "What can still be lost" and
"Presence". Section 10 lists the changes.

## 1. Intent

Today every GrainWire connection starts with a clean start and a Session Expiry Interval of 0.
The gateway keeps nothing for a client that is away, and a client recovers through GrainWire's
own protocol: it joins each of its rooms again, gets a snapshot of each, and sends again every
request that has no reply, with its original `cmd` (protocol, section 5). That was a deliberate
choice (design 7.4): recovery is the framework's job, so a client can come back through any
gateway.

MqttWire `0.1.0-preview.6` keeps an MQTT 5 session across a reconnect, on the server and in the
client. This design asks whether GrainWire should use it so that a **short network drop resumes
without a rejoin and a snapshot**, what that buys, what it costs, and what has to be measured
before deciding. It ends with a recommendation.

The case that motivates it is a mobile client: a phone that moves between networks, or a
browser that suspends a background tab and kills its WebSocket, drops for a second or ten, many
times an hour. Each drop costs every room the client is in a detach, a presence change seen by
every member, a join, another presence change and a snapshot.

## 2. What MqttWire now offers

What matters to GrainWire, from MqttWire's changelog and sessions design:

- **Off unless asked for, on both sides.** The server keeps sessions only when
  `MqttWireServerOptions.MaxSessionExpiryInterval` is over zero, and caps each client's Session
  Expiry Interval to it. The client keeps one only when `MqttWireClientOptions.Session` holds an
  `MqttClientSession`, an object that outlives the `MqttWireClient` instances that use it, one at
  a time. A client with a session connects with Clean Start 1 the first time and 0 after.
- **The host's connection object survives.** The `MqttWireConnection` the host got in
  `OnAdmit` (the session's *handle*) stays the same object until the session ends. Its `State`,
  its subscriptions and everything the host keeps against it stay in force. `TrySend` to it
  while the client is away answers `Taken` and parks the message, QoS 0 included.
  `MqttWireConnection.IsConnected` says whether a link is attached now.
- **A resumption** (Clean Start 0 to a kept session) gets Session Present 1. `OnAdmit(new,
  replaces: handle)` is called with `new.SessionPresent` true. When the host accepts, the new
  link is attached to the session, the handle keeps its `State`, and the new connection object
  gets `OnClosed(new, SessionResumed)` at once. The server then sends the PUBRELs it owed, the
  unacknowledged QoS 1 and 2 deliveries again (DUP 1), then what was parked, in order. A host
  cannot turn a resumption into a clean start in `OnAdmit`: it can only accept or refuse.
- **`OnClosed(handle, …)` is called once, when the session ends**, not when a link drops:
  `SessionExpired`, `TakenOver` (a Clean Start 1 for the client id), `OutgoingLimitPassed` (a
  parked message past `MaxOutgoingMessages` or `MaxOutgoingBytes`; `TrySend` answers `Evicted`),
  `MessageTooLargeToSend`, `ClosedByHost`, `ServerStopping`, or a DISCONNECT with Session Expiry
  Interval 0. **The host is not told when a link drops and the session is kept.**
- **Bounds.** A session parks at most `MaxOutgoingMessages` messages and `MaxOutgoingBytes`
  bytes, the deliveries in flight counted; past either it ends, and nothing is dropped
  silently. An away session counts in `MaxConnections`: its handle stays in the client-id
  table, which the cap counts, and a client that resumes takes its own place, so it is never
  refused for it. What it parks is **outside** `MaxTotalOutgoingBytes` until the client comes
  back, so across a server it is bounded only by `MaxConnections` × `MaxOutgoingBytes`. When
  the link is attached, the parked bytes enter the total without a check ("no more than it was
  before"). The total can then stand over its limit. The server's relief does not evict away
  sessions: it cannot see them in its walk of the slots (MqttWire's sessions design, 4.5 and
  decision 4; the `MaxConnections` and `MaxTotalOutgoingBytes` documentation). The sweep ends
  expired sessions every 2 s.
- **Memory.** Idle and connected, a session adds about 90 to 125 bytes (the `ServerSession`
  object, 96 bytes, and its lock); MqttWire measured 736 to 783 bytes above the WebSocket floor
  with a session and 658 to 694 without. What an **away** session holds (the handle, 248 bytes,
  the session, the host's `State`, the parked queue and the kept deliveries) was not measured.
- **The client.** While connected it keeps an encoded copy of each QoS 1 and 2 publish until its
  acknowledgement and, on Session Present 1, sends them again before `ConnectAsync` completes. A
  `TryPublish` that reports nothing sent is never sent later. `MqttConnectAck.SessionPresent`
  says whether the server kept the session. `MqttWireClientOptions` has no CONNECT user
  properties; `MqttConnectAck.UserProperties` reads the CONNACK's.

## 3. What a reconnect costs today

When a link drops (the client's socket dies, the gateway's keep-alive deadline passes, or the
client's new CONNECT takes over the old connection):

1. **Gateway, `OnClosed(old)`.** The player's slot is given back, the connection's request pump
   closes, and once its accepted requests finish, `CleanUpAsync` detaches it from every room: one
   `Detach` grain call per room (`DetachRetryQueue` retries a failed one).
2. **Room, `Detach`.** If it was the member's last connection, presence turns `reconnecting`: a
   sequenced `$presence` event to every other member, a grace timer (`RoomOptions.GracePeriod`,
   30 s), and `OnPresenceChanged`.
3. **Client.** It reconnects after `ReconnectDelay` (500 ms, doubling to 15 s), with a new MQTT
   client in .NET (`OpenConnectionAsync`) or the same mqtt.js client in TypeScript, subscribes to
   its inbox, and joins every room again with its place in the history (`h`).
4. **Gateway and room, `Join`.** The connection, with a new generation, is attached; presence
   turns `online` (another `$presence` to every member); the room renders a snapshot of its state
   as this player may see it, with up to 100 kept events (32 KiB) of catch-up; the gateway sends
   the snapshot, the reply and any events held during the join.
5. **Client.** It applies the snapshot and sends again every request that has no reply, with
   its `cmd`; the room returns the recorded outcome of one that ran. Each is sent once, by
   GrainWire, in both clients. The .NET client makes a new MQTT client per attempt. The
   TypeScript client's bare `reconnect()` starts mqtt.js with empty stores, so mqtt.js replays
   nothing ([#29](https://github.com/mo-esmp/grainwire/pull/29)).

Per room, a drop therefore costs two grain calls, two presence events fanned out to every
member, one snapshot rendered and sent, and the app's `onSnapshot` replacing its state. A
client in 20 rooms (`MaxRoomsPerConnection`) costs 40 grain calls and 20 snapshots per drop. When
the client comes back before the gateway saw its old socket die, its CONNECT takes the old
connection over, and the old generation's `Detach` races the new `Join`: when the join is first,
the room ignores the detach (`DetachConnection` drops an older generation) and nobody sees
`reconnecting`; either way the join and the snapshot remain.

No benchmark measures this today: `bench/GrainWire.Bench run` keeps its players connected.

## 4. What a session would buy, and when

With a session, a drop that ends in a resumption on the same gateway changes nothing that a
room can see:

| | Today | With a session that is resumed |
|---|---|---|
| Grain calls per room | `Detach` and `Join` | none |
| Presence events per room | `reconnecting`, then `online`, to every member (unless the takeover won the race) | none |
| Snapshot per room | rendered and sent; the app replaces its state | none, unless an event was lost (below) |
| Events sent while away | dropped: the room addresses a connection that has gone | parked, then sent in order |
| Requests without a reply | all sent again with their `cmd` | the MQTT session sends again what had no PUBACK; replies of those the gateway took were parked |
| Inbox SUBSCRIBE | sent | not needed |

It buys this **only when all of these hold**:

1. **The client comes back to the same gateway.** A session lives in one gateway's memory. A
   load balancer without affinity sends the reconnect elsewhere: Session Present 0, today's
   recovery, and the old gateway's session holds memory until it expires (section 6.5).
2. **It comes back within the Session Expiry Interval**, counted from when the gateway saw the
   link end, which for a half-open TCP connection is up to 1.5 × the keep-alive (60 s at most)
   after the actual drop. A client that reconnects first takes over its own live link, so this
   matters only for how long an away session lives.
3. **The rooms send less while it is away than a session may park**: `MaxOutgoingQueue` (1,000
   messages) and `MaxOutgoingBytes` (1 MiB). Past either, the session ends with
   `OutgoingLimitPassed`, the gateway detaches the connection as today, and the client recovers
   with a snapshot after all. A busy 1,000-member chat room fills that in seconds; a chess game
   never does.
4. **No event was lost in the dying link.** At the default inbox QoS 0, what the gateway wrote to
   the socket before it died and the client never read is gone: MQTT keeps nothing of a QoS 0
   delivery once written. The first parked event then shows a gap, and the client syncs; if the
   room finds it behind, the answer is a snapshot (`resynced`). A lost *last* event shows only at
   the next idle sync. With the inbox at QoS 1, the session sends again what had no PUBACK and
   nothing is lost (section 6.7).

## 5. Goals, non-goals, anti-goals

Goals:

1. A client that comes back to the same gateway within its session's interval carries on in
   every room without a join, a snapshot or a presence change, and without its app noticing
   more than a `reconnecting` and `connected` state change.
2. A gateway or a client that does not turn sessions on behaves, and costs, exactly as today.
3. Every byte an away session holds is bounded per client, in time, and across the gateway.
4. When a session cannot be resumed (another gateway, expired, evicted, stale), the client falls
   back to today's recovery with no loss and no duplicate the app can see.
5. Both clients behave the same.

Non-goals:

- **Sessions across gateways.** A session that follows the client to another gateway would need
  a shared store; GrainWire's recovery already covers that case.
- **Sessions that survive a gateway's stop or failure.** They end with it, as connections do.
- **Resuming after a page reload or a process restart.** The new client has no room state to
  carry on from, so it starts clean (section 6.6).

Anti-goals:

- A room that acts on a member who is not there: a session that keeps presence `online` for a
  client that has gone, for longer than the owner chose.
- A client that resumes a session which no longer matches the rooms' view of it, and waits for
  events that are going to another connection (section 6.5).
- An away session that holds memory the gateway's limits do not see.
- A connection without a session paying for sessions.

## 6. Design

### 6.1 Opt-in, on both sides

- **Gateway:** `GrainWireGatewayOptions.SessionExpiry`, a `TimeSpan`, `TimeSpan.Zero` by default.
  Over zero, `AddGrainWireGateway` sets MqttWire's `MaxSessionExpiryInterval` to it. Whole
  seconds; validated as MqttWire validates its option.
- **.NET client:** `GrainWireClientOptions.SessionExpiry`, `TimeSpan.Zero` by default.
- **TypeScript client:** `sessionExpiryMs` in the client's options, `0` by default.

A client that asks for a session from a gateway that grants none gets Session Expiry Interval 0
in the CONNACK and Session Present 0 on every reconnect: today's recovery. A gateway that grants
sessions to a client that asks for none keeps none for it.

**That mixed case is not free in .NET.** MqttWire's client calls `MqttClientSession.Keep` for
every QoS 1 and 2 publish whenever a session object is set (`MqttWireClient.Publish.cs`), and
`Keep` rents a buffer and copies the encoded packet. The copy is held until the publish is
acknowledged. Nothing in it looks at the expiry granted (`MqttClientSession.cs`; preview.6,
6f3f2069). So a .NET client with sessions on, talking to a gateway with sessions off, copies
every command for nothing. To keep that cost to one connection:
- the .NET client stops setting the `MqttClientSession` on later attempts once a CONNACK grants
  0, until the `GrainWireClient` is made again;
- MqttWire is asked to skip `Keep` while the granted expiry is 0 (question 6).

The TypeScript client has no such cost: mqtt.js keeps each QoS 1 and 2 publish in its outgoing
store until acknowledged, with or without a session. The measurement includes the
client-on, gateway-off case (section 8).

Both defaults stay off, whatever is decided, because a session is only worth having with gateway
affinity (section 4) and changes what presence means (section 6.4): the operator who turns it on
has to know both.

### 6.2 The gateway

**State.** The handle's `State` is the `GatewayConnection` made for the session's first link. It
keeps its `Generation`, its rooms, its rate-limit tokens, its request pump and its slot across
every resumption. Rooms address deliveries to `(client id, generation)`, so **the generation a
room addresses stays right without telling the room anything**: deliveries reach the handle, and
MqttWire parks or sends them.

**`OnConnectAsync`** authenticates every CONNECT, a resuming one included, and makes a
`GatewayConnection` as today. For a resumption that object is thrown away (below); it is made
before admission because MqttWire decides the resumption only there. When a session can exist,
the CONNACK gets one more user property, `gw-session` (section 6.5).

**`OnAdmit`** on a resumption (`connection.SessionPresent` true, `replaces` the handle):

- The player check stays: a resumption by another player is refused with `0x85`, as a takeover
  is today. While a session is away, its client id therefore stays its player's for up to the
  session's interval, where today it is free once the connection ends.
- The slot does not move: the handle's state keeps it, and the new state never takes one.
- `Transport` is not set on the new state: the handle stays the transport.

A Clean Start 1 for a client id that has a session, away or connected, is today's takeover: the
slot moves to the new connection, and the session ends with `OnClosed(handle, TakenOver)`.

**`OnClosed`** now has three meanings, told apart by the reason and by whether the connection
has a session:

| Called for | Reason | What the gateway does |
|---|---|---|
| A connection without a session | any | As today: give the slot back, close the pump, detach from every room. |
| The handle of a session | any (the session ended) | As today. The session's end is the connection's end for GrainWire: only now are the rooms told. |
| The new connection of a resumption | `SessionResumed` | Close the thrown-away state's pump, which has no request and no room. No slot to give back, no detach. |

`OutgoingLimitPassed` on a handle whose `IsConnected` is false is logged as its own warning
("evicted while away"), so that an operator can tell sessions that outgrow their bound from
clients that cannot keep up.

**Delivery.** `TrySend` on the handle while the client is away answers `Taken`, so
`SendToClient`'s fallback to a replacement connection is not used for a session; a reply to a
request the gateway took is parked with the events. Since
[#28](https://github.com/mo-esmp/grainwire/pull/28) the gateway treats `Evicted` like `NotOpen`:
the reply goes to the player's next connection with the client id. With a session, `Evicted`
means the session has ended, and that next connection is the client's return with Session
Present 0, so the rule needs no change. The join hold (`SendHeld`) is unchanged: its bounds count
what the request sent, parked or not. It holds up to a quarter of `MaxOutgoingBytes`, outside
MqttWire's counts, until the snapshot has gone out. For an away session the snapshot is parked as
soon as it is sent, so the hold ends as quickly as for a connected client. A message over
`MaxOutgoingBytes` still closes the connection, which for a session now ends the session.

**Leases.** The gateway goes on renewing its lease for every room an away session is in, so a
room keeps it attached and never times it out. A room that restarts elsewhere meanwhile is
re-attached by the renewal and its snapshot is parked, as for a connected client.

**The per-player slot.** An away session holds its slot (`MaxConnectionsPerPlayer`, 5 per
gateway). A player who opens a new tab or restarts the app (a new client id) while old sessions
are away could be refused `too many connections` until they expire. So: **when a player is at
the limit, the gateway ends the player's oldest away session (`Close` on its handle,
`ClosedByHost`) and admits the new connection.** A connected one is never ended for it.

**The test hook.** `Gateway.Disconnect(clientId)` closes the handle, which now ends the session.
The failure tests need a second hook that drops a link and keeps the session; MqttWire has no
public way to abort only a link, so the test host drops it from the client's side or through a
proxy (section 9).

### 6.3 What the room sees

Nothing new, in the design proposed here. A room keeps a session's connection attached for as
long as the session lives, whether a link is attached or not. It learns that the client has gone
only when the session ends, with the `Detach` that follows `OnClosed(handle)`. No grain
interface, stored record or room API changes.

### 6.4 Presence

This is the one change a room developer sees. The gateway is not told when a link drops and the
session is kept (section 2), so the room keeps the member `online` while the session is away:

- **A client that drops and comes back** in time: no presence event at all. This is the gain.
- **A client that drops and does not come back** (the phone went into a tunnel, the tab was
  closed without a DISCONNECT): `online` for the gateway's detection time, as today, **plus the
  session's interval**; then `reconnecting` and the grace period, as today. With a 30 s session
  and the 30 s grace period, a member who has gone is removed after about a minute plus
  detection, where it is 30 s plus detection today.
- **A client that closes on purpose** sends a DISCONNECT with Session Expiry Interval 0, which
  ends the session at once (section 6.6, rule 5): no change from today. In .NET that needs an
  MqttWire API that preview.6 lacks. Until it exists, the fallback leaves every room first, so
  presence still changes at once. A browser tab that closes
  usually sends nothing; the clients send it from `pagehide` where they can, which is not
  reliable.

Two other designs were considered and left for the owner (question 3):

- **Tell the room "away" without detaching it.** The gateway would notice away sessions (by
  polling `IsConnected` in the lease renewal, every 10 s, or through a callback MqttWire does not
  have) and call a new room method that sets `reconnecting` and starts the grace period while the
  room keeps sending to the connection; a resumption would call another that sets `online`. It
  keeps presence accurate to within the poll, but adds two grain calls and two presence events per
  drop again, which is half of what sessions save, and needs a new grain interface.
- **Keep the session's interval no longer than the grace period**, so that the delay presence
  gains is bounded by a number the room developer already chose. This design recommends it, as
  documentation and not as a check: room options are per room type and live in the silo, where
  a standalone gateway cannot see them.

### 6.5 Stale sessions: the `gw-session` check

A session is kept per client id per gateway, and MQTT's Clean Start 0 means "resume whatever you
have", not "resume the session I had". So this can happen:

1. The client is connected to gateway A with a session; the room addresses generation G1 on A.
2. The link drops. The reconnect goes to gateway B: Session Present 0. The client joins again on
   B with generation G2; the room now addresses G2 on B. A's session for the client id is away
   and holds G1.
3. The link to B drops, and the next reconnect goes to A before A's session expired: Clean Start
   0 finds it, Session Present 1.

The client would then skip its rejoin on a session the rooms no longer send to, and see nothing
until its idle sync, 15 s later. The fix, on the gateway and in both clients:

- Every accepting CONNACK carries the user property **`gw-session`**: a token for the session
  the connection belongs to, made from the generation of the `GatewayConnection` that is or will
  be the handle's state, and the gateway's id. For a CONNECT with Clean Start 0 the gateway looks
  up the client id's connection (`MqttWireServer.TryGetConnection`) in `OnConnectAsync` and names
  its state's generation when it has the same player; otherwise it names the new state's.
- **Only where a session can exist.** The token and the look-up are skipped when the gateway's
  `SessionExpiry` is zero or the CONNECT's Session Expiry Interval is 0. Such a connection can
  never be resumed, so a token would buy nothing. The default connection path, and its CONNACK,
  stay exactly as today (goal 2; a test in section 9).
- The client remembers the token of every CONNACK with Session Present 0.
- On **Session Present 1, the client compares** the CONNACK's token with the one it remembers.
  The same: it resumes (section 6.6). Different, or none remembered: the session is not the one
  the client left. The client closes the connection, drops its `MqttClientSession` (in
  TypeScript, connects with `clean: true` once), and connects again with Clean Start 1, which
  takes the stale session over and ends it; then it recovers as today.

The look-up in `OnConnectAsync` can race the admission (the session expires in between): the
CONNACK then says Session Present 0 and a token for a session that is not there, and the client
remembers a wrong token. Its next resumption then fails the check, and it reconnects clean once:
the race costs a round trip, never a wrong resumption.

Before the client has checked the token, the MQTT session has already sent its kept publishes
again on the stale session (MqttWire sends them before `ConnectAsync` completes). They are
commands with their `cmd`: the room runs each at most once per player, and the reply that goes
to the stale connection is lost; the client sends the request again on its clean connection and
gets the recorded outcome. So the stale resumption costs a reconnect, and nothing else.

A check on the gateway, refusing in `OnAdmit` a resumption whose CONNECT names another token,
would save the client's round trip, but MqttWire's client cannot send CONNECT user properties
(question 6).

### 6.6 The clients

Both clients follow the same rules, which section 5 of the protocol gains:

1. **One session per client object.** The first connect of a client object uses Clean Start 1,
   so a reloaded page or a restarted app starts clean and takes over any session its client id
   left. Every reconnect of that object asks to resume, with the session's interval.
2. **On Session Present 0**, or a token check that fails and is then redone clean: today's
   recovery, unchanged. Remember the CONNACK's `gw-session`, and start a new record of the
   session's setup (rule 3).
3. **On Session Present 1 with the remembered token, finish what the session has and no more.**
   The client keeps, per remembered token, a record of the session's setup: whether the inbox's
   SUBACK came, and which rooms' joins were answered on it. A recovery that was cut short leaves
   that record unfinished. For example, a reconnect gets Session Present 0 and a new token, and
   the link drops again before the inbox SUBSCRIBE reaches the gateway. The next reconnect then
   resumes that session with the right token and no subscription. The gateway's `TrySend` sends
   nothing to a connection with no inbox and reports it delivered (`Gateway.cs`, `TryGetInbox`).
   So replies would never come, and requests would retry until they time out. So:
   - Subscribe to the inbox again unless this session's SUBACK came. With it, the session kept the
     subscription, and nothing is sent.
   - Join again every room whose join this session has not answered, and only those:
     - a room the session answered stays attached; its epoch, position, place and buffered events
       carry on, and the gap and sync rules apply to what arrives as they always do;
     - a room whose join was handed to MQTT waits for the join's reply, which is parked or sent
       again by the session;
     - a room that was waiting to be joined, or whose join was never sent, is joined.
   - Send the requests that were never handed to MQTT (made while disconnected, or refused by
     the old connection with nothing sent). Do not send again the ones that were. The MQTT
     session sends again those that had no PUBACK; in TypeScript only because the client keeps
     mqtt.js's stores across the reconnect (see below). The gateway took those that had one, and
     parks their replies.
   - **Restart the retry interval** of every request the session covers, from the resumption,
     and keep its original deadline. Both retry loops compare the time with the request's last
     send (`LastSentAt` in .NET, `lastSentAt` in TypeScript, with `RetryInterval` 3 s by
     default). A drop longer than that interval would otherwise make the first tick after a
     resumption publish the request again, while its reply may still be behind the parked
     events. `cmd` would make that harmless, but the gateway and the room would still do the
     extra work. The retry timer stays as a backstop: a request whose reply does not come within
     the interval after the resumption is sent again with its `cmd`, as today.
   - Drop the deliveries sent again with DUP 1 by `seq`, as any duplicate. A snapshot or a reply
     that comes twice is already harmless (protocol, section 5).
   - Send the leaves of rule 4 before anything else.
4. **Rooms left while the link is down.** `LeaveAsync` in .NET and `leave()` in TypeScript forget
   the room at once. Neither sends a leave while disconnected: the .NET `RequestLocked` refuses
   any request but a join then, and `leave()` sends only when connected. Today that is right,
   since the old connection's detach takes the room away. With a resumed session the gateway
   still holds that room's attachment: it renews the lease and sends events the client throws
   away, and the room counts against the connection's rooms and fills the parked queue on later
   drops. So:
   - the client keeps a **leave intent** per room left while disconnected, for the current
     session;
   - it sends those leaves first on Session Present 1, and drops them on Session Present 0, where
     the session's end already detached the rooms;
   - joining a room again cancels its intent. There is at most one per room key, so there are
     never more than the connection's rooms (`MaxRoomsPerConnection`, 20).
5. **On a close the app asks for**, send DISCONNECT with Session Expiry Interval 0, so the
   session ends at once and presence changes as today. The .NET client cannot do that on
   preview.6 (below).
6. **State.** The app sees `reconnecting` when the link drops and `connected` when it is back,
   as today; the rooms do not see `DisconnectedLocked` as "not attached". Whether the app is told
   that a reconnect resumed is question 7.

**.NET client** (`GrainWireClient`):

- One `MqttClientSession` for the `GrainWireClient`'s lifetime, made when `SessionExpiry` is over
  zero, and set on the `MqttWireClientOptions` of every attempt until a CONNACK grants 0
  (section 6.1); a new `MqttWireClient` per attempt stays (`OpenConnectionAsync`). The previous client has ended before the next one
  connects, so it no longer holds the session; the builder checks that MqttWire has released it
  by then, since a second holder's `ConnectAsync` throws.
- `ConnectionLost` and `SetStateLocked(Reconnecting)` call a new `Room.SuspendedLocked()` in
  place of `DisconnectedLocked()` when a session may be resumed: it stops the room's sync and
  rejoin timers but keeps it attached. On Session Present 0 the rooms are then disconnected as
  today, before `ResumeLocked`.
- `ResumeLocked` gains the resumed path of rule 3. `PendingRequest.MayHaveArrived` already says
  which requests were handed to MQTT. `LeaveAsync` records rule 4's intent while disconnected.
- **Rule 5 needs MqttWire first.** In preview.6, `DisposeAsync` sends DISCONNECT 0x00, and the
  encoder writes no properties (`MqttWireClient.cs`, `RentDisconnect` in
  `MqttWireClient.Send.cs`). There is no public way to send Session Expiry Interval 0. So an
  intentional close keeps the session: the gateway holds the player's slot, renews the rooms'
  leases and parks their events until the session expires. Building this needs one of two
  things:
  - **The prerequisite:** an MqttWire client API that ends the session at DISCONNECT, a Session
    Expiry Interval of 0 on it (question 6).
  - **The fallback,** until it exists: `DisposeAsync` first sends a leave for every room, and
    waits for the replies within a short bound. The rooms then detach the connection and
    presence changes as today. The session itself, with its slot and its place in
    `MaxConnections`, still lingers until it expires, holding nothing parked since it follows no
    room. The per-player slot rule (section 6.2) frees it when the player connects again.
  - A test checks that disposing a connected client with a long session interval frees its slot
    and detaches its rooms at once (section 9).

**TypeScript client** (`client.ts`, mqtt.js):

- mqtt.js keeps one client object across `reconnect()`, as GrainWire uses it. The first connect
  uses `clean: true`; before each `reconnect()` the client sets `options.clean = false` and
  `options.properties.sessionExpiryInterval`. `connack.sessionPresent` and
  `connack.properties.userProperties["gw-session"]` are read in the `connect` handler.
- mqtt.js sends its outgoing store again on every connect, whatever `clean` and
  `sessionPresent` say, but a `reconnect()` with no arguments first replaces both stores with
  empty ones (section 11). So today nothing is replayed, and `resume()` alone sends a command
  that had no acknowledgement, once, after the inbox subscription and the rejoin.
  [#29](https://github.com/mo-esmp/grainwire/pull/29) tests this, and its comment on the
  `reconnect()` call explains it.
- Rule 3 therefore gets mqtt.js's replay only if the client keeps the stores: when it asks to
  resume, it calls `reconnect({ incomingStore, outgoingStore })` with the old client's stores.
  On a clean start (the first connect, or the clean retry after a failed token check) it keeps
  the bare `reconnect()`, or every pending command goes out twice; #29's test guards that path.
- **A resumption that the server refuses** (Session Present 0) is the trap. The stores are
  chosen before the CONNACK, and `_onConnect` replays the outgoing store anyway, one publish at
  a time, before it emits `connect`. That is before the inbox subscription and the rejoin. The
  gateway answers each replayed command `not-joined`, the client rejoins, and `resume()` sends
  it again. No command runs twice, but the clients differ again, which AGENTS.md asks to avoid.
  So the client must empty the outgoing store when the CONNACK says Session Present 0, before
  `_onConnect` reads it. mqtt.js emits `packetreceive` with the CONNACK before it handles it, so
  a small store of GrainWire's own, wrapping mqtt.js's, could answer an empty stream there. The
  details are left to the implementation, and a test must confirm them (section 9).
- The incoming store matters for an inbox at QoS 2. mqtt.js keeps a received QoS 2 publish in
  `incomingStore` from its PUBREC, and emits it only when the PUBREL comes. A resumption whose
  PUBREL arrives after the link came back finds the publish only in the old store. With a fresh
  store, mqtt.js answers PUBCOMP and never emits the event. The gateway counts it delivered,
  and the client sees only a gap in `seq` and syncs. Keeping the stores avoids that. At QoS 0
  and QoS 1 the incoming store holds nothing: mqtt.js emits a QoS 1 event on the PUBLISH.
- `room._disconnected()` splits as in .NET.
- Rule 5 is `mqtt.end(false, { properties: { sessionExpiryInterval: 0 } })`, also on `pagehide`.

### 6.7 The inbox's QoS

The inbox stays at QoS 0 by default, as design 7.4 decided ("QoS 1 would double traffic for
1,000-member rooms without adding a guarantee across reconnects"). With a session, QoS 1 **does**
add something across a reconnect: what was in flight when the link died is sent again, so a
resumption loses nothing and needs no sync. It costs a PUBACK from every client for every event,
and the gateway keeps each delivery in flight until its PUBACK. Whether the clients subscribe at
QoS 1 when a session is on is decided by the measurement (section 8, question 4). Either way the
protocol does not change: the client chooses its inbox QoS today.

**Deliveries in flight escape the byte bounds while connected.** A delivery is kept by
reference, not copied, but the reference still pins its rendered payload until the PUBACK.
MqttWire counts the bytes in flight against `MaxOutgoingBytes` only when a link ends
(`FitsSessionBounds` in `MqttWireConnection.Session.cs`). While connected, the window bounds them
instead. `MaxTotalOutgoingBytes` does not count them either, since they are written, not waiting.

The window is the client's Receive Maximum, not the server's.
`ServerLimits.ReceiveMaximum` (256) is what the gateway announces for publishes from the client.
For deliveries to the client, the bound is what the client announces:
- mqtt.js announces none unless told to, which in MQTT 5 means 65,535;
- MqttWire's client announces `ClientLimits.ReceiveMaximum`.

So a client that is slow to acknowledge can pin far more than `MaxOutgoingBytes` with nothing
queued. For example, 32 distinct 64 KiB events awaiting PUBACK pin 2 MiB on one connection. An
event sent to many members is one payload, so it is the distinct payloads that count.

When that link drops, the in-flight bytes are counted. Past `MaxOutgoingBytes`, the session ends
at the drop with `OutgoingLimitPassed`, before any traffic has been parked. Two things follow:
- **The clients announce a Receive Maximum** when they subscribe at QoS 1 or 2 with a session,
  sized so that the window times a typical event stays under `MaxOutgoingBytes`. In mqtt.js that
  is `properties.receiveMaximum`; in .NET it needs an MqttWire client option, if preview.6 has
  none (question 6).
- **The measurement** adds a delayed-PUBACK case, measuring the peak bytes pinned per connection
  and the resumptions that fail at the drop (section 8).

### 6.8 Limits

| What | Bound | Past it |
|---|---|---|
| Time a session is kept away | `SessionExpiry` on the gateway, which caps the client's | the session expires; `OnClosed(handle, SessionExpired)`; detach as today |
| Messages parked while away | `MaxOutgoingQueue` (1,000) | the session ends (`OutgoingLimitPassed`); detach as today |
| Bytes parked while away, deliveries in flight counted | `MaxOutgoingBytes` (1 MiB) | the same |
| Away sessions per player per gateway | `MaxConnectionsPerPlayer` (5), shared with connected ones | the oldest away session ends to admit a new connection |
| Away sessions per gateway | `GrainWireGatewayOptions.MaxConnections` ([#28](https://github.com/mo-esmp/grainwire/pull/28); none by default), shared with connected ones | a new client is refused with `0x97` after authentication; a resuming one never is |
| Bytes waiting on connected links | `GrainWireGatewayOptions.MaxTotalOutgoingBytes` (#28; none by default) | the connection with the most waiting is disconnected with `0x97` (`OutgoingLimitPassed`), which for a session ends it |
| Bytes parked across the gateway | `MaxConnections` × `MaxOutgoingBytes`; outside `MaxTotalOutgoingBytes` until the client comes back | none of its own |
| Events held during a join | a quarter of `MaxOutgoingBytes` per connection, outside both totals (as today) | the join's bounds, unchanged |

#28 closed part of the gap that an earlier draft of this section found. GrainWire now passes
`MaxConnections` and `MaxTotalOutgoingBytes` to MqttWire, so the number of away sessions has a
bound when the operator sets one. Four things are still missing with sessions on:

- **Parked bytes have no total of their own.** Their bound is `MaxConnections` ×
  `MaxOutgoingBytes`: 10,000 connections at the default 1 MiB is about 10 GB, the figure
  `docs/security.md` gives for slow connections without a total. `MaxTotalOutgoingBytes` does not
  help: it sees parked bytes only once their client is back.
- **A resumption can pass the total.** On resumption the parked bytes are charged over the
  limit. Under a tight `MaxTotalOutgoingBytes`, a session that comes back with much parked may be
  the connection with the most waiting. The next message that has to wait then disconnects it,
  which ends its session; the client falls back to a clean start and a snapshot. This is read
  from MqttWire's documentation, not measured (section 8).
- **Away sessions take places that new clients need.** With `MaxConnections` set, a gateway whose
  places are held by away sessions refuses new clients with `0x97` until the sessions expire. A
  refused first connect is not tried again by either client. MqttWire refuses before `OnAdmit`,
  so the gateway cannot end an away session there to make room, as it does for the per-player
  slot. It could only check `ConnectionCount` in `OnConnectAsync` and close the oldest away
  session first, and that races with other connects.
- **Nothing is required yet.** `MaxConnections` is optional, so a gateway with sessions on and no
  `MaxConnections` has no bound on parked memory at all. The proposal stands: when
  `SessionExpiry` is over zero, `MaxConnections` is required (question 5).

## 7. What it costs

**Memory, connected.** A session adds about 90 to 125 bytes to a connection (MqttWire's
measurement). A joined GrainWire connection is 14,053 bytes against a floor of 11,921 and a target
of 14,993 ([step 7](../step-7-measure-again.md)), so the margin of about 940 bytes takes it. With
the inbox at QoS 1, the deliveries in flight are referenced, not copied. They still pin their
payloads, bounded only by the client's Receive Maximum while connected (section 6.7). A .NET
client with sessions on copies each command it publishes until its PUBACK, even from a gateway
that grants no session (section 6.1).

**Memory, away.** Today an away client costs the gateway nothing; the room holds its member's
runtime for the grace period either way. With a session the gateway frees the socket, Kestrel's
buffers and the pipes (most of the 11,921-byte floor) and keeps MqttWire's handle (248 bytes) and
session (about 100), GrainWire's connection state (about 1,100 bytes with the player and three
claims, and about 850 per room; [step 0](../step-0-idle-memory.md) and step 7), and what is parked.
An estimate of **2 to 4 KB for an away session in a few quiet rooms, plus up to 1 MiB parked** for
one in a busy room. Nothing has measured it (section 8).

**CPU and calls.** A resumed drop saves, per room, two grain calls, two presence fan-outs and a
snapshot. A session costs MqttWire's bookkeeping (measured at 0 to 2.1 ns per message on a
connection without one) and, at inbox QoS 1, a PUBACK per event per client.

**Operations.** It only pays with gateway affinity: a load balancer that sends a client back to
the gateway it left (sticky WebSocket routing by cookie or client address). Without affinity it
is cost without gain.

**Code.** The gateway's admission and close paths, a split of the rooms' disconnect in both
clients, the token check, the slot eviction, a test hook, and the tests of section 9. The
TypeScript client also needs its choice of mqtt.js stores and the emptied outgoing store on a
refused resumption (section 6.6). Both clients need:
- the record of a session's setup;
- the leave intents;
- the retry interval restarted on a resumption;
- an announced Receive Maximum at inbox QoS 1 or 2.

The .NET client also needs the DISCONNECT API of MqttWire or the leave-all fallback, and must
drop the session object after a grant of 0 (sections 6.1, 6.6 and 6.7).

## 8. What to measure to decide

On the same machine in the same session, by the methods of AGENTS.md ("Benchmarks"). The owner
has decided to measure first (question 1).

**The first pass** is a small grid of the `drops` scenario (items 1 and 2):
- rooms of 2 and 50 members, with 1 and 5 rooms per player;
- 5-second drops;
- each setting run twice, with drops and in a control run without them;
- three runs of each.

The rest of the grid (rooms of 1,000, 20 rooms per player, drops of 1 and 20 s) waits on its
numbers.

**The first pass ran on 2026-12-16**, with items 1 and 3: [the report](../drops-benchmark.md).

1. **What a drop costs today.** A new benchmark scenario, `drops`. Players in M rooms, a fraction
   of whom drop their link for d seconds at a rate r and reconnect to the same gateway.
   - **The room traffic is fixed** across paired runs, at an event rate and a payload size the
     run states. The drop rate alone does not decide whether a session fits: a quiet room may
     have no next event to time, while a busy room of the same size can fill the parked queue
     during the same drop. So each setting runs in a quiet case and a busy case.
   - **A marked event** is sent to each room right after a player's reconnect. It tells live
     traffic from what is replayed: the time to the first live event is the time to the marked
     event.
   - **Per drop it counts:** grain calls, presence events delivered, snapshots and their bytes,
     the room silo's CPU, and the time to the marked event.
   - **The gateway's bytes allocated per drop** are counted in separate runs, with
     `DOTNET_GCDynamicAdaptationMode=0` in the environment, as AGENTS.md requires for bytes
     allocated. They show the temporary allocations of a reconnect (a new `GatewayConnection`,
     the join, the snapshot) beside the heap that stays. Latencies and CPU come from the runs with
     the default collector.
2. **The same with sessions**, at inbox QoS 0 and QoS 1: the same counts, plus sessions that ended
   by a bound, syncs and `resynced` snapshots after a resumption, and the PUBACK traffic. The
   benchmark's players are MQTTnet clients (`BenchClient`), so `drops` gives them the rules of
   section 6.6. That keeps the gateway measured by a client that is not MqttWire's.
3. **The cost of the inbox at QoS 1 without drops**: the existing `run --inbox-qos 0` and
   `--inbox-qos 1`, with `--runs 3` each, for latencies and CPU, so that the steady cost of
   question 4 is known.
4. **An away session's memory**: `idle` with sessions on, measured as a slope between two counts
   of clients in fresh processes. The clients connect, join one room of two, and drop their links
   with the sessions kept, then the same after a burst of events parked per session. Three
   checks keep the number honest:
   - **The session expiry is longer than the whole sampling window.** The idle workload waits
     `--churn-wait` (25 s by default) after its clients go, then samples the gateways one after the
     other (`IdleWorkload.cs`). With a 30 s expiry, sessions would expire during sampling and the
     slope would look too low.
   - **The away count is checked before and after each gateway's sample**, against the number
     expected, and a run whose count moved is discarded.
   - **Compare against the same workload with sessions off.** That is the same state after the
     links drop (the workload's state 4, "everyone gone"). The baseline is not `floor-run`: its
     connected WebSocket floor includes the sockets, Kestrel buffers and pipes that an away
     session has already released.

   The workload's clients must drop their links, not dispose: until rule 5 works in .NET
   (section 6.6), a disposed client keeps its session too, but the measurement should not
   depend on that.
5. **A connected session's memory**: `idle` with sessions on and the links up, against the target
   of floor + 3 KB.
6. **Resumptions under a gateway total**: the `drops` scenario with #28's `MaxTotalOutgoingBytes`
   set near what bursts queue. It counts how many resumed sessions are disconnected by the total
   soon after they come back (section 6.8), and so end in a snapshot after all.
7. **Deliveries pinned in flight**: the `drops` scenario at inbox QoS 1, with clients that delay
   their PUBACKs, alongside item 4. It measures the peak bytes pinned per connection while
   connected, and how many sessions end at the drop with `OutgoingLimitPassed` before anything
   was parked (section 6.7). It runs with and without an announced Receive Maximum.
8. **A client with sessions on, against a gateway with them off**: a `GrainWireClient` sending
   commands at a fixed rate to a gateway with sessions off, with its `SessionExpiry` set and
   unset, three runs each. It measures the client's bytes allocated and the bytes held at the
   peak for the copies `Keep` makes (section 6.1). The benchmark's players are MQTTnet clients
   (`BenchClient`), so this is a small client-side harness of its own, not an option of `run`.

What would make the case, proposed for the owner to fix before the runs (question 8): sessions
remove at least half of the grain calls and snapshots of drops of up to 5 s in rooms of up to 50
members; an away session in a quiet room costs under 4 KB; a connected one stays within the
target; and, if the inbox moves to QoS 1, the steady run's p99 latency and CPU grow by less than
10 %.

## 9. Tests

If it is built, beside the failure tests of design 7.16, which keep passing with sessions off and
on:

- **Gateway, with a session**: a link that drops and comes back resumes; the room gets no
  `Detach` and no `Join`, the other members no presence event, and the client the events sent
  while it was away, in order, with no snapshot. The resumption's `OnClosed(SessionResumed)` gives
  back no slot and detaches nothing.
- A session that parks past `MaxOutgoingQueue` ends; the rooms are detached; the client gets
  Session Present 0 and recovers with a snapshot.
- A session that expires is detached; presence turns `reconnecting` then.
- A DISCONNECT with Session Expiry Interval 0 ends the session at once.
- **The stale session of section 6.5**, on an Orleans test cluster with two gateways: the client
  is refused nothing, reconnects clean once, and gets every room's events.
- A player at `MaxConnectionsPerPlayer` with away sessions is admitted, and the oldest away
  session ends.
- At #28's `MaxConnections`, with away sessions holding places: a resuming client is admitted, and
  a new client gets what question 5 decides (refused with `0x97`, or admitted after the oldest
  away session ends).
- A session disconnected by `MaxTotalOutgoingBytes` ends: the rooms are detached, and the client
  comes back with Session Present 0 and a snapshot.
- A resumption by another player with the same client id is refused with `0x85`.
- **The default path is unchanged** (section 6.5): with the gateway's `SessionExpiry` at zero, or a
  CONNECT whose Session Expiry Interval is 0, the CONNACK carries no `gw-session` and is byte for
  byte what it is today, and `OnConnectAsync` makes no look-up.
- **Both clients**:
  - On Session Present 1 after a finished setup, no join and no SUBSCRIBE is sent.
  - A command sent before the drop is answered once, and a command made while away is sent after
    the resumption.
  - A DUP event is dropped.
  - A page reload (a new client object) starts clean.
- **A second drop between CONNACK and SUBSCRIBE** (section 6.6, rule 3), in both clients:
  1. a reconnect gets Session Present 0 and a new token;
  2. the link drops before the inbox SUBSCRIBE reaches the gateway;
  3. the next reconnect resumes with that token.

  The client subscribes, joins the rooms that session never answered, and every pending request
  gets its reply.
- **Leaving while the link is down** (rule 4), in both clients: a room left while disconnected is
  left on the gateway right after the resumption. It is not joined again, and no event of it
  reaches the client after the leave's reply. A room left and then joined again while
  disconnected is joined.
- **A delayed reply after a long drop** (rule 3), in both clients: a drop longer than
  `RetryInterval`, then a resumption whose reply to a pending command comes behind parked events.
  The command reaches the gateway once, from the session's replay, and none is published by the
  first retry tick after the resumption. A reply that never comes is still retried and still
  times out at the original deadline.
- **An intentional close in .NET with a long session interval** (rule 5): disposing a connected
  `GrainWireClient` detaches its rooms at once. With MqttWire's DISCONNECT API (the prerequisite),
  the gateway's `OnClosed` follows at once and the slot is free. With the fallback, the session
  lingers without rooms until the player's next connection frees it. The TypeScript client's
  `close()` ends the session at once.
- **A .NET client with sessions on, against a gateway with them off** (section 6.1): after the
  first CONNACK grants 0, later attempts set no `MqttClientSession`.
- **The TypeScript client and mqtt.js's stores** (section 6.6):
  - On Session Present 1, a command that had no PUBACK at the drop is sent once, by mqtt.js
    from the kept store, and not again by `resume()`.
  - On Session Present 0 to a reconnect that asked to resume, the command is sent once, by
    `resume()` after the rejoin, and never before the inbox subscription.
  - On a clean start, #29's test, "sends a command that had no acknowledgement once after a
    reconnect", keeps passing.
  - With the inbox at QoS 2, an event whose PUBREL comes after the resumption reaches the app
    once, with no sync.
- The test host gains a fault that drops a client's link without ending its session (section
  6.2), for the TypeScript tests.

## 10. What changes where

| Where | Change |
|---|---|
| Design 7.4 | Clean Start and Session Expiry: `true` / `0` unless the gateway and the client turn sessions on; server-to-client QoS as section 6.7 decides. |
| GrainWire on MqttWire 5.2 | `OnAdmit` and `OnClosed` as in section 6.2. |
| GrainWire on MqttWire 5.3 | The handle's state outlives its links. |
| GrainWire on MqttWire 5.6 | The clients as in section 6.6. |
| `docs/protocol.md` 1 | Clean Start `true` by default; with a session, `false` on reconnects with a Session Expiry Interval. Stored sessions move out of "Not supported". The CONNACK's `gw-session`, only where a session can exist. "A higher QoS adds no guarantee across reconnects" holds only without a session. A client that subscribes at QoS 1 or 2 with a session announces a Receive Maximum (section 6.7). |
| `docs/protocol.md` 5 | "Reconnecting" gains the rules of section 6.6: finishing an interrupted setup, leave intents, the retry interval restarted on a resumption, and DISCONNECT with Session Expiry Interval 0 on a close. |
| MqttWire (upstream) | A client API for Session Expiry Interval 0 at DISCONNECT, which rule 5 needs in .NET. `Keep` skipped while the granted expiry is 0. A Receive Maximum option on the client if there is none (question 6). |
| `docs/protocol-golden` | Nothing: the golden files are payloads, and no payload changes. |
| `docs/guarantees.md` | See below. |
| `docs/security.md` | `SessionExpiry`; that an away session holds a place in `MaxConnections` and parks outside `MaxTotalOutgoingBytes` (#28's options); the slot rule; the client id held by an away session. |
| `docs/api-reference.md`, `README.md`, `clients/ts/README.md`, `CHANGELOG.md` | The new options. |

**The guarantees.** None of the four event guarantees weakens: ordering and duplicates come from
`seq`, convergence from sync, kept events from `h`, with or without a session. The commands'
guarantees hold as they are. What changes:

- **Presence** weakens, and per AGENTS.md needs an issue and the owner's decision: with sessions
  on, a member whose connection is lost stays `online` for up to the session's interval more than
  today (section 6.4).
- **"What can still be lost"** gains a row: a short drop on a gateway with sessions loses nothing
  and needs no snapshot, when the client comes back to the same gateway within the session's
  interval and its rooms sent less than the session may hold; otherwise it gets a snapshot as
  today.

## 11. What was checked

- MqttWire's changelog, `0.1.0-preview.6`, both "Sessions across a reconnect (#43)" entries; its
  sessions design and measurement, read on 2026-12-15.
- The package's XML documentation of `0.1.0-preview.6`: `MqttConnectRequest` has `CleanStart`,
  `SessionExpiryInterval` and `UserProperties`; `MqttWireClientOptions` has `Session` and no CONNECT
  user properties; `MqttConnectAck` has `SessionPresent` and `UserProperties`.
- `Gateway.cs` (`OnConnectAsync`, `OnAdmit`, `OnClosed`, `SendToClient`, `TrySend`, `SendHeld`, the
  lease renewal), `GatewayConnection.cs` (the generation), `RoomGrain.cs` (`Attach` keeps the
  newer generation, `DetachConnection` ignores an older one, `SetPresence` and the grace timer),
  `GatewayExtensions.cs` (GrainWire sets MqttWire's `MaxOutgoingMessages`, `MaxOutgoingBytes`,
  `MaxQoS` and the payload limit). The first draft was written before
  [#28](https://github.com/mo-esmp/grainwire/pull/28). Since #28 (merge 90b5e86) GrainWire also
  passes `GrainWireGatewayOptions.MaxConnections` and `MaxTotalOutgoingBytes` to MqttWire, both
  unset by default. It treats `MqttSendResult.Evicted` like `NotOpen`, and `docs/security.md`
  ("Limits") names what lies outside the total: the message being written and the events held
  during a join.
- MqttWire `0.1.0-preview.6` on away sessions and the two totals: the XML documentation of
  `MqttWireServerOptions.MaxConnections` and `MaxTotalOutgoingBytes` (its remarks), the
  changelog's "Sessions across a reconnect" and "Limits across connections" entries, and the
  sessions design (4.5 and decision 4). An away session counts in `MaxConnections`; what it parks
  is outside `MaxTotalOutgoingBytes` until the client comes back, and is then charged without a
  check.
- `GrainWireClient.cs` (`OpenConnectionAsync`, `ConnectionLost`, `ResumeLocked`, `Room.cs`'s
  `DisconnectedLocked`) and `client.ts` (`clean: true`, `sessionExpiryInterval: 0`,
  `reconnectPeriod: 0`, one mqtt.js client reconnected with `reconnect()`).
- mqtt.js 5.16.1 (`build/lib/client.js`): `_onConnect` sends the outgoing store again on every
  connect, whatever `clean` and `sessionPresent` say, one publish at a time, and emits `connect`
  only when it has finished. But `reconnect(opts)` called with no `opts` first sets both stores
  to new, empty ones. The client calls it that way, so nothing is replayed.
  An earlier draft read `_onConnect` alone and concluded that the TypeScript client sends an
  unacknowledged command twice after a reconnect. That was wrong: it sends it once, from
  `resume()`, as the .NET client does.
  [#29](https://github.com/mo-esmp/grainwire/pull/29) checked this three ways:
  - a packet trace showed one publish after the reconnect;
  - a new integration test, "sends a command that had no acknowledgement once after a
    reconnect", passes at both command QoS levels;
  - as a control, passing the old stores to `reconnect()` made the test fail with two sends.
  The pubrel handler emits a QoS 2 publish only if it finds it in `incomingStore` (section 6.6).
- The review of PR #30, checked against MqttWire's source at 6f3f2069 (preview.6) and GrainWire's
  `main` at 4782837:
  - `MqttWireClient.Publish.cs` calls `MqttClientSession.Keep` for every QoS 1 and 2 publish when
    a session is set, and `Keep` rents and copies without looking at the expiry granted
    (section 6.1).
  - `DisposeAsync` sends DISCONNECT 0x00, and `RentDisconnect` writes no properties (rule 5).
  - `FitsSessionBounds` counts the bytes in flight only when a link ends (section 6.7).
    `ServerLimits.ReceiveMaximum` (256), cited in the review as the window, is the Receive
    Maximum the server announces for publishes from the client. The window for deliveries is the
    client's.
  - In GrainWire, `Gateway.TrySend` drops a message for a connection without an inbox and
    reports it sent (rule 3).
  - `RequestLocked` in .NET refuses every request but a join while disconnected, and `leave()` in
    TypeScript sends only when connected (rule 4).
  - Both retry loops compare the time with the last send against `RetryInterval`, 3 s by default
    (rule 3).
  - `IdleWorkload` samples the gateways one after the other after `--churn-wait`, 25 s by default
    (section 8).
  - The benchmark's players are MQTTnet clients.

## 12. Recommendation

**Do not turn sessions on, and do not build them yet. Measure first; then build them as an
opt-in on both sides, off by default, if the measurement makes the case.**

- The gain is real but narrow: one gateway, a short drop, rooms that are quiet enough, and, for a
  resumption with no sync at all, an inbox at QoS 1. Deployments without gateway affinity get
  nothing, and pay memory for sessions nobody resumes.
- The cost is mostly in meaning, not memory: `OnClosed` becomes "session ended", presence lags by
  the session's interval, a client id stays its player's while a session is away, and a stale
  session has to be detected by a token. Each is manageable (section 6), and none should surprise
  an operator who did not ask for it.
- The first step costs no design change: the `drops` scenario of section 8 tells how much a drop
  costs today, and whether that is worth removing at all.
- A cheaper alternative should be measured beside it: **a rejoin that carries the client's `se`
  and `seq`**, so that a room which sent the player nothing since answers `joined` without a
  snapshot. It works across gateways and costs no memory, but keeps the grain calls and the
  presence events. If snapshots are most of a drop's cost, it may be enough.

## 13. Open questions for the owner

1. **Measure first?** Answered: the owner has decided to measure first, with the first pass of
   section 8.
2. **Gateway affinity.** Is a deployment with sticky routing the one GrainWire wants to serve
   better, given that design 7.4 chose a clean start so that "moving between independent gateways
   works"?
3. **Presence.** Accept that a member stays `online` for up to the session's interval after a
   lost connection (section 6.4), or require the "away" room call, with its grain calls and new
   interface?
4. **Inbox QoS with a session.** Move the clients to QoS 1 when a session is on, if the
   measurement shows the steady cost is small, or keep QoS 0 and accept a sync after some
   resumptions?
5. **A bound across the gateway.** #28's `MaxConnections` and `MaxTotalOutgoingBytes` exist now.
   What is left (section 6.8) is three decisions:
   - Require `MaxConnections` when sessions are on, and accept `MaxConnections` ×
     `MaxOutgoingBytes` as the bound on parked bytes?
   - Ask MqttWire for a total of parked bytes, or a cap on away sessions, which its sessions
     design left for a host that needs it?
   - When a gateway is full, should it end the oldest away session for a new client, with the
     race that check has, or let new clients be refused until away sessions expire?
6. **Upstream.** Which of these should MqttWire be asked for?
   - **Required to build this:** a client API that sends Session Expiry Interval 0 at DISCONNECT.
     Without it, an intentional close in .NET keeps the session (section 6.6, rule 5), unless the
     leave-all fallback is accepted in its place.
   - CONNECT user properties in its client, so the gateway can refuse a stale resumption in
     `OnAdmit` (section 6.5).
   - A callback when a session's link drops, so presence could follow it without polling (section
     6.4).
   - `MqttClientSession.Keep` skipped while the granted expiry is 0 (section 6.1).
   - A Receive Maximum option on the client, if preview.6 has none (section 6.7).
7. **The app.** Tell the app that a reconnect resumed (a flag on the `connected` state change),
   or keep it hidden?
8. **The bar.** Are the thresholds of section 8 the right ones?
9. **The cheaper alternative.** Design the rejoin without a snapshot (section 12) as its own
   piece of work, whatever is decided here?

An earlier draft had a tenth question, on an mqtt.js double re-send. There is none, as #29
showed (section 11).
