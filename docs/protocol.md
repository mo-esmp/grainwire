# GrainWire wire protocol (v1)

This is the contract between a client and a GrainWire gateway. The TypeScript, .NET, Dart,
Kotlin, Swift, Python, Go and Rust clients implement it; a third-party client can be built from this document alone.

Example messages live in [`protocol-golden/`](protocol-golden/). The server tests and the tests
of every client read those files, so they cannot drift from this document unnoticed.
[What every client is tested for](client-conformance.md) lists what a client has to pass, with traces
of what arrives and what the app must be given.

## 1. Transport and session

| Setting | Value |
|---|---|
| Protocol | MQTT **5** over WebSockets (sub-protocol `mqtt`). MQTT 3.x is refused. |
| Endpoint | `ws(s)://host/mqtt` by default |
| Message format | JSON. A client that wants MessagePack adds `gw-format=msgpack` to the endpoint's query (`ws(s)://host/mqtt?gw-format=msgpack`) and gets it when CONNACK says so (section 9). |
| Client id | 16–128 characters of `A-Z a-z 0-9 - _`. Random per browser tab, reused when that tab reconnects. Never share it: it names the inbox. A CONNECT with a client id that is open for the **same** player takes that connection's place (the old one is closed with `0x8E`); one that is open for **another** player is refused with `0x85`. |
| Credentials | `username` / `password` of CONNECT. The password field carries the access token. What they mean is up to the server's authenticator. |
| Clean Start | `true`. Session Expiry `0`. The broker keeps no session state. |
| Publish QoS (client → server) | 1 or 2, the client's choice. The GrainWire clients use 1 unless told otherwise. A publish above the gateway's maximum QoS (announced in CONNACK when it is 1) closes the connection with `0x9B`. QoS 0 is accepted, but a refusal then has no PUBACK to travel in. |
| Delivery QoS (server → client) | The QoS the client subscribed to its inbox with (0, 1 or 2), capped by the gateway's maximum QoS; the SUBACK says what was granted. The GrainWire clients subscribe at 0 unless told otherwise. |
| Keep-alive | The client's, up to 60 s. A client that asks for none, or for more, is told 60 s in CONNACK. The server sends no WebSocket pings. |
| Maximum packet size | Announce the largest packet the client accepts (the .NET, the Go and the Rust client: 1 MiB unless told otherwise), or leave it unset to take any. A client that announces less than 4 KiB is refused, and a message that does not fit what a client announced closes its connection with `0x95`. |
| Retained messages | refused |
| Will messages | A CONNECT that carries a Will is refused with `0x87` |
| Not supported | Enhanced authentication (`0x8C`), subscription identifiers (`0xA1`), topic aliases, shared and wildcard subscriptions, stored sessions |

**A higher QoS adds no guarantee across reconnects.** An MQTT QoS level holds inside one
connection: nothing is stored for a client that is away, and nothing is sent a second time on a
new connection. What survives a reconnect comes from this protocol at every level: the command id
(section 6), the sequence number, sync, and the history position of the events a room keeps
(section 5.1).

The gateway's MQTT layer is [MqttWire](https://github.com/mo-esmp/mqttwire). What it implements
of MQTT 5, packet by packet and property by property, is in its
[mqtt-support.md](https://github.com/mo-esmp/mqttwire/blob/main/docs/mqtt-support.md).

On success, CONNACK carries the user property `gw-player` with the player id the server derived
from the credentials, and `gw-user-channel` with the value `1` when the gateway gives every
connection a user channel (section 8). It carries `gw-format` with the value `msgpack` when the
connection is in MessagePack (section 9); without that property the connection is in JSON. A refused CONNECT carries a reason code and, unless the client asked for no
problem information, a reason string of at most 256 bytes. When the server stops, it closes every
connection with `0x8B` (server shutting down).

**Protocol version.** CONNACK also carries `gw-protocol`, the version of this protocol that the
gateway speaks on the connection: `1`. A gateway from before this property sends none, and speaks
version 1 as well.

- A client that finds a version it does not know closes the connection before it subscribes to
  anything. A first connection fails, and the app is told both versions. After a reconnect the client
  keeps trying with its ordinary back-off: while servers are being updated, the next one it reaches
  may speak its version.
- A gateway names one version. A client that finds the property more than once looks at every value,
  in any order, and goes on only when it knows them all.
- A client says nothing about versions today: one that names none in its CONNECT speaks version 1. A
  client of a later version will name it in the endpoint's query (`gw-protocol=2`), as a client asks
  for a format (section 9), and a gateway that no longer speaks what a client needs will refuse the
  CONNECT with `0x84` (unsupported protocol version) and a reason string.
- What can be added without a new version: message fields, reply codes and CONNACK properties that a
  client may leave aside. A client ignores a field and a property it does not know, and treats a code it
  does not know as its `status` says.

**Token expiry.** The server's authenticator may say when the credentials of a connection stop
being valid. The gateway then closes the connection with DISCONNECT `0xA0` (maximum connect time)
and the reason string `The token has expired.`, at a moment it draws between the expiry and its
`ExpirySpread` after it (5 s by default), never before. `0xA0` is not a refusal: it tells the
client to reconnect at once, without the back-off of a failure, with fresh credentials, and to
join its rooms again (section 5). The rooms keep the player's seat for their grace period, as for
any other lost connection. A CONNECT whose credentials have already expired is refused with `0x86`
(bad user name or password) and the same reason string.

The close is guaranteed; the `0xA0` is not. MqttWire (0.1.0-preview.7) sends DISCONNECT only when
nothing is being written to the client at that moment; while a write is in progress it aborts the
socket instead, so that a client that does not read is never waited for. A busy client may then see
the connection end with no DISCONNECT at all, like a network failure. A client must therefore not
rely on `0xA0` to renew its credentials: ask for them anew on every reconnect, whatever ended the
connection, and treat a plain loss with the ordinary back-off. That back-off already starts again
from the first delay after a connection that lasted at least the longest delay (15 s by default
in the GrainWire clients), which a connection with a token nearly always has; only a connection
shorter than that keeps the delay it had reached. A client that wants to come back sooner may also
renew its credentials and reconnect on its own shortly before they expire.

## 2. Topics

A client may **subscribe** to exactly one topic, its own inbox:

```
clients/{clientId}/inbox
```

Any other subscription (another inbox, wildcards, shared subscriptions) is refused with
`NotAuthorized`.

A client may **publish** only to:

```
rooms/{type}/{id}/sys/{join|leave|sync|history}     framework requests
rooms/{type}/{id}/cmd/{name}                 app commands
rooms/$user/me/sys/{join|leave|sync|history}        the connection's user channel (section 8)
```

`type`, `id` and `name` are 1–128 characters of `A-Z a-z 0-9 _ . ~ -`. The user channel is the one
exception: `$user/me` names the channel of the connection's own player, and takes framework
requests only. Anything else a client publishes, a command to `$user/me` or a topic that names
another player's channel among it, is refused in the PUBACK (reason code and string). Nothing a client publishes is ever
routed to another client.

## 3. Messages from client to server

The payload is a JSON object. Every field is optional; an empty payload means `{}`. On a
connection in MessagePack it is the same object in MessagePack (section 9).

| Field | Used by | Meaning |
|---|---|---|
| `cmd` | all | Command id chosen by the client (a UUID). Echoed in the reply. A retry **must reuse it** (section 6). |
| `noreply` | commands | `true`: do not send a reply (fire-and-forget). |
| `ri` | commands, `sync`, `history`, a `join` with `h` | The room incarnation the client believes it is talking to. |
| `d` | commands | The command payload (any JSON). |
| `create` | `join` | `true`: create the room if it does not exist. |
| `options` | `join` | Room settings for creation (any JSON). |
| `data` | `join` | App-defined join data, such as a requested role or an invite code. |
| `se`, `seq` | `sync` | The stream epoch and position the client has processed. |
| `h` | `join`, `sync` | The client's place in the room's history: the history position of the last kept event it gave its app (section 5.1). A whole number, 0 or more. With an `ri` that is not the room's incarnation, or with none, it is ignored, except `0` without `ri`, which asks for a catch-up from the start of the history (section 8). |
| `before` | `history` | The page holds kept events before this history position. A whole number, 1 or more. Without it the page ends at the newest kept event. |
| `limit` | `history` | The most events in the page: 1 to 100, 50 when left out. |

`h`, `before` and `limit` that are not whole numbers in their range get `bad-payload`.

Examples: [`client-join.json`](protocol-golden/client-join.json),
[`client-command.json`](protocol-golden/client-command.json),
[`client-sync.json`](protocol-golden/client-sync.json),
[`client-rejoin.json`](protocol-golden/client-rejoin.json),
[`client-history.json`](protocol-golden/client-history.json).

## 4. Messages from server to client (the inbox)

Every inbox message is a JSON object with a type `t` and the room `room` (`"type/id"`, or
`"$user/me"` for the user channel). On a connection in MessagePack it is the same object in
MessagePack (section 9).
Types starting with `$` belong to the framework; every other `t` is an app event.

### 4.1 Events

```json
{"t":"moved","room":"chess/abc123","ri":"c1a0","se":"7f30","seq":42,"d":{"from":"e2","to":"e4"}}
```

| Field | Meaning |
|---|---|
| `ri` | **Room incarnation.** Created with the room, stable for its lifetime. It changes only when a room is destroyed and another is created under the same id. |
| `se` | **Stream epoch.** Changes whenever the room is restarted on the server. |
| `seq` | Position in **this player's** event stream for this room, within the epoch. It counts every event the player is entitled to (public, private, presence), with no gaps. All of a player's tabs see the same numbers. |
| `h` | **History position.** Present only when the room keeps the event (section 5.1). One counter per room incarnation, from 1; the same for every member; it only grows. A member does not see every value: an event sent to someone else has one too. |
| `d` | Event payload. Absent when the event has none. |

An event the room keeps ([`event-kept.json`](protocol-golden/event-kept.json)):

```json
{"t":"said","room":"chess/abc123","ri":"c1a0","se":"7f30","seq":42,"h":1007,"d":{"text":"hi"}}
```

`$presence` is an ordinary sequenced event about another member (or about yourself, when your
role changes):

```json
{"t":"$presence","room":"chess/abc123","ri":"c1a0","se":"7f30","seq":44,"d":{"player":"bob","status":"reconnecting","role":"black"}}
```

`status` is `online`, `reconnecting` or `left`. A player you have not seen before with status
`online` has just joined. `left` means they are no longer a member.

### 4.2 Snapshots

```json
{"t":"$snapshot","room":"chess/abc123","ri":"c1a0","se":"7f30","at":41,"d":{"value":3},
 "members":[{"player":"alice","role":"white","status":"online"},{"player":"bob","status":"reconnecting"}],
 "you":{"player":"alice","role":"white","status":"online"}}
```

A snapshot is a **baseline**: the state as this player may see it (`d`), the member list, and
`at`, the `seq` it corresponds to. A snapshot does **not** consume a sequence number: the next
event after it has `seq = at + 1`.

A snapshot of a room that keeps events also says where the room's history stands, and, when the
request carried the client's place (`h`) for this incarnation, or `h: 0` without `ri`, carries
the kept events the client missed ([`snapshot-missed.json`](protocol-golden/snapshot-missed.json)):

```json
{"t":"$snapshot","room":"chess/abc123","ri":"c1a0","se":"9b21","at":0,"h":1010,"after":1004,
 "missed":[{"t":"said","h":1005,"d":{"text":"a"}},{"t":"cleared","h":1009}],"gap":true,
 "d":{"value":3},"members":[…],"you":{…}}
```

| Field | Meaning |
|---|---|
| `h` | The history position of the room's newest kept event when the snapshot was made. The next kept event has a higher one. Absent when the room has kept none. |
| `after` | The place the catch-up was computed from: the `h` the client sent, or the room's newest position when the client named a higher one. Present whenever the request carried `h` for this incarnation, or `h: 0` without `ri`, and the room has kept an event. |
| `missed` | The kept events sent to this player with `after < h <= snapshot.h`, oldest first: at most the newest 100 of them, and at most 32 KiB of payload (always at least one). Each has `t`, `h` and, when it has a payload, `d`. Absent when there are none. |
| `gap` | `true` when kept events between `after` and the first of `missed` (or `h`, without `missed`) may exist and are not in this snapshot: more were missed than one catch-up carries, or the room no longer keeps them. |

The catch-up is inside the snapshot, so the two arrive together or not at all. A gateway sends no
snapshot that is larger than it may send to the connection only because of its catch-up: it
leaves the oldest events of `missed` out until the snapshot fits, and sets `gap`.

### 4.3 Replies

```json
{"t":"$reply","room":"chess/abc123","cmd":"0b6e","status":"ok","ri":"c1a0","d":{"accepted":true}}
```

| Field | Meaning |
|---|---|
| `cmd` | The command id of the request. |
| `status` | `ok`: done and committed. `rejected`: refused, nothing changed. `error`: could not be processed, nothing changed. |
| `code` | Machine-readable detail (table below). |
| `reason` | Human-readable text, when there is one. |
| `se`, `at` | Present when a snapshot was sent just before this reply (a join, or a sync answered `resynced`): the `se` and `at` of that snapshot. The snapshot can be lost on the way while the reply arrives, so this is how a client tells which snapshot the reply speaks of. |
| `d` | The handler's return value (commands only, when it returns one). |
| `events` | A page of kept events, oldest first (`sys/history` only). Each has `t`, `h` and, when it has a payload, `d`. |
| `next` | With `events`: the history position to send as `before` for the page that precedes this one. Absent when no older kept event can be read. |

Replies are not part of the `seq` stream. A reply and the events caused by the same command
may arrive in either order.

| `status` | `code` | Meaning |
|---|---|---|
| ok | `created`, `joined` | Join succeeded (and created the room). A snapshot was sent just before. |
| ok | `in-sync` | Sync: the client is up to date. |
| ok | `resynced` | Sync: the client was behind; a snapshot was sent just before. |
| ok | `left` | Leave succeeded. |
| ok | `history` | The reply carries a page of kept events (`events`). |
| rejected | `rejected` or an app-defined code | A handler refused the command. |
| rejected | `create-denied`, `join-rejected`, `room-full` | Join refused. |
| rejected | `forbidden` | The player's role may not send this command. |
| rejected | `bad-payload` | The payload could not be read, or `h`, `before` or `limit` is not a whole number in its range. In MessagePack also: the message holds a value that JSON has no form for, or a payload that is too large as JSON (section 9.4). |
| rejected | `rate-limited`, `too-many-requests`, `too-many-rooms` | A limit was hit. Try again later. |
| error | `room-not-found` | The room does not exist (any more). |
| error | `unknown-room-type` | No such room type. |
| error | `not-member` | The player is not a member (any more). |
| error | `not-joined` | This connection has not joined the room on this gateway. Join again. |
| error | `stale-room` | `ri` does not match: the command was meant for an earlier room with the same id. |
| error | `unknown-command` | The room has no such command. |
| error | `handler-error` | The handler failed; the state was rolled back. |
| error | `not-committed` | The change could not be saved and was rolled back. Safe to retry. |
| error | `unavailable` | The room could not be reached. The outcome is unknown; retry with the same `cmd`. |

### 4.4 Closure notices

```json
{"t":"$closed","room":"chess/abc123","ri":"c1a0","d":{"reason":"kicked","message":"bye"}}
```

`reason`: `closed` (the room was closed), `kicked`, `removed` (no longer a member), or `lost`
(the room's state was lost on the server). Not sequenced. After it, this connection is no longer
in the room.

## 5. What a client must do

**Joining.** Publish `sys/join`. On `ok`, the snapshot has already arrived. Remember `ri`.
If no reply arrives in time, or no snapshot follows an `ok`, the outcome is unknown and the
server may have this connection in the room: publish `sys/leave` before giving up. A gateway
that never saw the join answers `left` as well.

**Leaving.** A `sys/leave` that has no reply yet is not sent again once the client publishes a new
`sys/join` for the same room. The server cannot tell which join a leave belongs to, so a second copy
that arrives after the join would end the new membership.

**Processing the inbox, per room:**

1. A snapshot replaces local state. Set `epoch = se`, `position = at`. Drop buffered events with
   the same `se` and `seq <= at`; apply the rest in order. Two kinds of snapshot are late copies
   and are ignored: one of the current stream with `at < position`, and one of a stream (`ri`
   and `se`) the client followed before and has left, because a stream that is over does not
   come back. Remember the last few streams you left. One exception keeps a client from getting
   stuck: when a `sys/sync` is answered with `resynced`, and the last snapshot to arrive was
   ignored for belonging to a stream you left, and it is the snapshot the reply names (same
   `ri`, `se` and `at`), apply it. The server has just said that stream is the current one, so
   the stream you were following was the late copy. That a snapshot arrived after the request
   is not enough: the snapshot of the reply can be lost, and a late one of a stream that really
   is over can arrive in its place. A reply without `se` and `at` overrides nothing. Before it is
   applied, rule 4 of section 5.1 holds for it as for any other snapshot.
2. An event with the current `se`:
   - `seq <= position`: duplicate, drop.
   - `seq == position + 1`: apply, advance.
   - otherwise: a gap. Buffer the event and wait briefly (about 250 ms) for the missing ones; if
     they do not arrive, publish `sys/sync`.
3. An event with a different `se`, or before any snapshot: buffer it and wait for a snapshot (publish
   `sys/sync` if none arrives).
4. A message with a different `ri`, a `$closed`, or a `room-not-found` / `not-member` reply:
   the room is gone for this client.

**Idle sync.** If a joined room has been silent for the sync interval (default 15 s), publish
`sys/sync` with `ri`, `se` and `seq`. The server answers `in-sync` or sends a snapshot. This is
what catches a lost final event.

**Reconnecting.** After the connection is re-established, publish `sys/join` again for every
room, and re-send every request that has no reply yet, **with its original `cmd`**. A command waits
until its room is joined again, and so does one the app makes meanwhile: sent earlier, it would only
be answered `not-joined`. One whose time is up is not sent again: check that at the moment of
sending, since timers stand still while a device sleeps and the server remembers a `cmd` for only 10
minutes (section 6). A command with `noreply` cannot be tried again, so it is not sent at all before
the room's join has been accepted: tell the app at once. The snapshot, which comes before the reply,
shows that the join was accepted.

A connection the server closed with `0xA0` (section 1) is a planned end: reconnect after the
shortest delay, with credentials asked for anew, whatever the back-off had reached. The `0xA0` may
not arrive (section 1), so credentials are asked for anew on every reconnect.

### 5.1 Kept events

A room can keep events (`keep: true` in its handlers). A kept event carries a history position
`h`. A client that follows these rules gives its app every kept event that was sent to its
player and is still kept: in order, once, and before any newer event.

1. **Remember the place.** Per room, keep the `h` of the last kept event given to the app, or
   of the last snapshot applied, whichever is later. Before the first kept event it is 0. The
   place belongs to the incarnation (`ri`): a snapshot of another incarnation starts it over.
2. **Name the place.** Once the place is above 0, send it as `h`, with `ri`, on every
   `sys/join` that joins a room again and on every `sys/sync`. A client whose place is 0 sends
   no `h`, except in the sync of rule 4. So a room that keeps nothing never sees one.
3. **A snapshot with `after`.** Give the app the events of `missed` whose `h` is above the
   place, in order, marked as replayed; then apply the snapshot; then set the place to the
   snapshot's `h`. Tell the app of a gap when `gap` is `true` or `after` is above the place.
4. **A snapshot without `after`, of the incarnation the client follows, whose `h` is above the
   place.** The room did not know the client's place.
   - If it is of the stream the client follows (`se`) and its `at` is the client's position,
     the client has every event sent to its player: apply it and set the place to its `h`.
   - Otherwise kept events may have been missed. Hold the snapshot back, unapplied, and publish
     `sys/sync` with the position the client still has and its place (also when it is 0). The
     room finds the client behind and answers `resynced` with a snapshot that has `after`;
     apply that one and drop the held one. Repeat the sync while no answer comes. A snapshot
     held back in the middle of a join waits for the join's reply before its sync is sent: a
     gateway refuses a sync from a connection that has not joined.
   - If the answer is `in-sync`, the events in between arrived meanwhile and nothing was
     missed: set the place to the held snapshot's `h`, and apply the held snapshot if its `at`
     is not below the client's position.

   Only the last snapshot held back is kept. Any other snapshot is applied as rule 1 of
   section 5 says.
5. **A live event with `h`.** Apply it in `seq` order as always, and move the place to its `h`.
6. **The place is what the app was given.** A client that drops events it has applied without
   giving them to its app (the .NET client does, when the app's handlers fall far behind) does
   not move the place for a kept event it dropped. Its next sync then names the place before
   those events, and they come in the `missed` of the snapshot it carries on from. It owes them
   to its app until it has applied a snapshot whose `h` is not below theirs, or one of another
   incarnation. A snapshot that was on its way for a long time can have a lower `h`: after
   applying it, the client still owes the rest, names the place before them, and publishes
   `sys/sync` at once. While it owes its app such events, it does not apply a held snapshot on
   `in-sync` (rule 4): it drops it and asks for a snapshot with its place.

**Pages.** `sys/history` reads older kept events, backwards. Publish it with `ri` and, to read
before a position, `before`; the reply (code `history`) has `events`, oldest first, and `next`
when an older page may exist. The request changes nothing in the room, is refused like a
command (`not-joined`, `not-member`, `stale-room`, `room-not-found`), counts against the same
limits, and can be sent again with the same `cmd`. A page holds only events that were sent to
the player, so it can be empty and still name a `next`. A gateway that may not send a page of
that size leaves its oldest events out and names the first one that is left as `next`.

A client that pages by remembering `next` sends one such request at a time: two at once would
both ask from the same position and get the same page.

A member reads the kept events that were sent to them: a broadcast that did not leave them out,
or an event sent to them alone. That includes broadcasts kept before they joined.

## 6. Requests and retries

- Every request without `noreply` gets exactly one of `ok`, `rejected`, `error`.
- `ok` means the command was committed under the room's persistence mode.
- The server remembers every `cmd` of a player from the last 10 minutes, up to the newest 16,384
  in a room, and the results their handlers returned, up to 2 MiB in a room. A retry with the same
  `cmd` returns the recorded outcome and does not run the command again. A retry later than that,
  or after more than 16,384 commands in the room, may run again: stop retrying a `cmd` well inside
  10 minutes. The clients in this repository take no time limit above 5 minutes. When the result is no longer kept, or the room cannot read what it remembers just
  then, it answers `error` with `unavailable`, and the command does not run; retry with the same
  `cmd`, and report the outcome unknown when the request times out.
- If no reply arrives in time, the outcome is **unknown**, not "rejected". Sync to learn the state.
- Only successful commands are recorded. A retried rejected command is simply evaluated again.

## 7. Guarantees

1. **Ordered and duplicate-free.** Within a room, a client that follows section 5 sees its
   events in `seq` order, never twice, public and private together.
2. **Eventual state convergence.** Every attached client converges to the room's current state
   within about one sync interval, even if events were lost.
3. **Not guaranteed: delivery of every individual event.** Lost events are repaired by a
   snapshot, which carries their effects. Apps that need every message keep it (`keep: true`).
4. **Kept events are caught up.** An event a room keeps reaches every member it was sent to who
   is attached, or who comes back while it is still kept: in order, once, and before any newer
   event. If more was missed than is kept, or than one catch-up carries, the client is told
   (`gap`) and can page back.

## 8. The user channel

A gateway with user channels (CONNACK says `gw-user-channel: 1`) gives every player a channel of
their own: a room of the reserved type `$user`, one per player, that only that player can join.
Server code sends it notices (`IRoomCommands.SendToUserAsync`); nothing else does, and the client
sends it no commands.

On the wire the channel is always `$user/me`, whoever the player is: a client publishes to
`rooms/$user/me/sys/{name}`, and every message about the channel names `"room":"$user/me"`. The
gateway maps it to the connection's own player, so a client can neither name nor reach another
player's channel, and no player id appears in a topic or a `room` field.

A notice is an ordinary event ([`event-user.json`](protocol-golden/event-user.json)):

```json
{"t":"invite","room":"$user/me","ri":"c1a0","se":"7f30","seq":3,"h":12,"d":{"game":"abc123"}}
```

Everything in sections 4 to 7 holds for the channel as for any room: `join`, `sync`, `history`,
sequence numbers, kept notices (with `h`) and their catch-up. What differs:

- **Join it on every connection.** A client joins the channel as soon as its connection is up,
  before it tells its app it is connected, so that a notice sent from then on reaches it. The
  gateway creates the channel when it is joined, whether `create` is set or not, and the join is
  not counted against the rooms a connection may be in or the rooms a player may create in a
  minute. A client joins it again after every reconnect, like any room, and also after a
  `$closed` or a `room-not-found`: the channel is never over for the client, and joining it again
  creates it anew.
- **Every join names a place.** Unlike rule 2 of section 5.1, a client sends `h` on every join
  of the channel, 0 included: its place with `ri` when it has followed this incarnation, and
  `h: 0` without `ri` when it has not (a new client, or one whose channel was taken away). The
  channel takes `h: 0` without `ri`, and any place in another incarnation (a channel created anew
  while the client was away), as the start of its history: the snapshot's catch-up carries what the
  channel keeps for the player, at most the newest 100 notices and 32 KiB, with `gap` when there is
  more. A client reads older ones with `sys/history`.
- **Its snapshot has no view.** `d` is `null`, `members` and `you` name the player alone.
- **Notices are not repeated to a player who was away** unless the server kept them. A notice
  that is not kept reaches only the connections that have joined the channel at that moment.
  A kept one also waits in the channel's history, and the next join's catch-up carries it.
- **A history page without `before`**, asked for before the channel's first snapshot, would not
  know where the catch-up began. A client waits for that snapshot before it sends one.
- **Not offered:** a gateway without user channels answers a join of `$user/me` with
  `unknown-room-type`.

## 9. MessagePack

A connection can carry its messages in [MessagePack](https://msgpack.org) in place of JSON. They
are the same messages: every object of sections 3 and 4, with the same fields, names and values, is
written as the MessagePack form of its JSON. Topics, CONNECT, CONNACK, the PUBACK reasons and the rules
of sections 5 to 8 do not change. Clients of both formats share rooms, and none can tell which
format another one uses.

It is optional on both sides. A client that never asks for it, and a gateway that does not offer it,
speak JSON as described above.

### 9.1 Asking for it

1. The client adds the query parameter `gw-format=msgpack` to the endpoint's URL:
   `wss://host/mqtt?gw-format=msgpack`. Other parameters may stand beside it. The value is
   case-sensitive, and the parameter must appear once.
2. A gateway that offers MessagePack answers with the user property `gw-format`, value `msgpack`, in
   CONNACK. Every message of that connection is then in MessagePack, in both directions, until it ends.
3. Without that property the connection is in JSON, whatever the client asked for: the gateway does
   not offer MessagePack, is older than this section, or was asked for a format it does not know or
   for more than one. A CONNECT is never refused over the format.

A client goes by CONNACK alone, and anew for each connection: a reconnect can reach a gateway with
other options and get the other format. A request that is sent again after a reconnect is written in the
format of the new connection, with its original `cmd`.

A message in the wrong format is malformed: JSON on a connection in MessagePack is dropped, and so is
MessagePack on a connection in JSON.

### 9.2 Values

| JSON | MessagePack |
|---|---|
| object | `map`, with `str` keys in the same order. A name that comes twice stays twice; readers take the last one. |
| array | `array` |
| string | `str`: the text in UTF-8, without JSON's escapes |
| number | an integer or a `float 64` (section 9.3) |
| `true`, `false` | `true`, `false` |
| `null` | `nil` |

**What a gateway sends** is always the smallest form: `positive fixint`, `uint 8` to `uint 64` for
numbers of 0 or more, `negative fixint`, `int 8` to `int 64` for those below 0, `fixstr` or `str 8` to
`str 32`, `fixarray` or `array 16` to `array 32`, `fixmap` or `map 16` to `map 32`, and `float 64`. It
never sends `float 32`, `bin` or `ext`.

**What a client may send** is any form of those types, `float 32` among them: `1` as an `int 32` is
as good as a `positive fixint`. In the fields of the message itself:

- An empty payload means an empty map, as it means `{}` in JSON.
- `nil` for a field counts as the field being absent.
- `h`, `before`, `limit` and `seq` must be MessagePack integers, of any width, signed or not. A float
  is not one, whatever its value: `h`, `before` and `limit` then get `bad-payload`, and a `sync` with
  such a `seq` is answered `resynced`, as one from a client that is behind.
- `noreply` and `create` count only when they are the boolean `true`.

### 9.3 Numbers

From JSON to MessagePack (what a gateway does to the payloads of a room):

- A number written without a fraction and without an exponent that fits 64 bits (-2^63 to 2^64 - 1)
  becomes an integer.
- Every other number becomes a `float 64`: `1.0`, `1e2`, `0.1`, and a whole number beyond 64 bits.

From MessagePack to JSON (what a gateway does to the payloads of a client):

- An integer becomes its digits, over the full range of `int 64` and `uint 64`.
- A `float 64` becomes the shortest number that reads back as the same double, and a `float 32` the
  shortest that reads back as the same `float 32`: `0.1` in a `float 32` is `0.1` in the room.

**A client sends a whole number as an integer.** In a `float 64`, `1700000000000000000` reaches the room as
`1.7E+18`, and a handler that reads a whole-number type refuses that. Some MessagePack libraries for
JavaScript write a whole number beyond 2^53 as a `float 64`; `@grainwire/client` writes the integer.

So a number that a double cannot hold exactly is rounded on a connection in MessagePack: a decimal with
more than about 15 significant digits, or a whole number beyond 64 bits. Its spelling is not kept either:
`0.10` arrives as `0.1`. **Send a value that must arrive digit for digit, such as an amount of money
or a 128-bit id, as a string.** That is good advice in JSON too, where a browser reads every number
as a double.

### 9.4 What a gateway refuses

**Malformed: dropped without a reply**, as a payload that is not a JSON object is on a connection in
JSON. The message is cut short, holds the byte `0xc1`, has bytes after its map, is not a map, or has
a `str` (a value or a key, at any level, also in a field the gateway does not know) that is not valid
UTF-8.

**Not JSON: answered `rejected` with `bad-payload`** and a `reason`. The message is well-formed, but holds
something that a room, which reads JSON, cannot be given:

- in `d`, `options` or `data`: `bin`, `ext` (timestamps too), a map key that is not a `str`, NaN or an
  infinity, or more than 63 levels of maps and arrays (the message around it is the 64th);
- in `d`, `options` or `data`: a value whose JSON is larger than the gateway accepts (section 9.5);
- a key of the message itself that is not a `str`.

This holds for commands and for every `sys` request. No room has been asked, so nothing has changed.
A message with `noreply` gets no answer, as always. A room type that does not exist is answered
`unknown-room-type` first. In a field that the gateway does not know, any well-formed value is
ignored. Send binary data as a string, in Base64 for example.

**A payload MessagePack cannot carry.** A room can write JSON that has no MessagePack form: a number
beyond the range of a double (`1e400`), or an escape for half of a surrogate pair. A connection in
JSON gets such a payload, and one in MessagePack does not:

- An event is missing from the sequence.
- A snapshot whose `d` cannot be carried does not arrive, and neither does a reply whose `d` cannot be.
- A snapshot with such an event in its catch-up arrives without that event and all older ones, and with
  `gap`: `missed` starts after the last event that cannot be carried, and is absent when that is the newest.
- A page of history arrives without the events that cannot be carried. The others stay, and `next` is there as
  always, so a client that pages back passes them. The page can be empty and still name a `next`.

Sections 5 and 6 already say what a client does about each. The gateway logs an error that names the room,
and for a kept event its type and history position.

### 9.5 Limits

| Limit | In JSON | In MessagePack |
|---|---|---|
| The gateway's `MaxPayloadBytes`, for what a client publishes | The payload as sent. | The payload as sent, and again the JSON of each of `d`, `options` and `data`. A payload over the first is refused in the PUBACK; one over the second gets `bad-payload`. |
| The gateway's `MaxOutgoingBytes`, and the maximum packet size of the client | The bytes sent. | The bytes sent. A message can therefore be too large in one format and not in the other. A catch-up or a page that is cut to fit is cut by the bytes of the connection's own format. |
| The 32 KiB of a catch-up or a page | The payloads as JSON. | The payloads as JSON: the room counts them before any gateway converts them. |

### 9.6 Example

The event of section 4.1 is 96 bytes in JSON and 65 in MessagePack:

```json
{"t":"moved","room":"chess/abc123","ri":"c1a0","se":"7f30","seq":42,"d":{"from":"e2","to":"e4"}}
```

```
86                                       map of 6
a1 74  a5 6d 6f 76 65 64                 "t": "moved"
a4 72 6f 6f 6d                           "room":
   ac 63 68 65 73 73 2f 61 62 63 31 32 33    "chess/abc123"
a2 72 69  a4 63 31 61 30                 "ri": "c1a0"
a2 73 65  a4 37 66 33 30                 "se": "7f30"
a3 73 65 71  2a                          "seq": 42
a1 64  82                                "d": map of 2
   a4 66 72 6f 6d  a2 65 32                  "from": "e2"
   a2 74 6f  a2 65 34                        "to": "e4"
```

A command with the same payload, as a client sends it (35 bytes; 54 in JSON):

```
83                                       map of 3
a3 63 6d 64  a4 30 62 36 65              "cmd": "0b6e"
a2 72 69  a4 63 31 61 30                 "ri": "c1a0"
a1 64  82                                "d": map of 2
   a4 66 72 6f 6d  a2 65 32                  "from": "e2"
   a2 74 6f  a2 65 34                        "to": "e4"
```

### 9.7 Example files

[`protocol-golden/msgpack/`](protocol-golden/msgpack/) holds three kinds of file. The tests of the
gateway and of the .NET and TypeScript clients read them, and a third-party client can too:

- **`<name>.hex`**, one for each JSON example in `protocol-golden/`: the MessagePack form of that message
  in lowercase hexadecimal, exactly as a gateway or a GrainWire client writes it.
- **[`values.json`](protocol-golden/msgpack/values.json)**: values in both forms. Each has `msgpack` (in
  hexadecimal) and either `json`, the value itself, or `jsonText`, its JSON text, where the spelling
  matters. The MessagePack always reads as that value. With `canonical` true, the JSON is also written as
  exactly these bytes; with `canonical` false they are a form a client may send and a gateway never does.
- **[`refused.json`](protocol-golden/msgpack/refused.json)**: MessagePack that has no JSON. `why` is
  `malformed` or `not-json`, the two cases of section 9.4.
