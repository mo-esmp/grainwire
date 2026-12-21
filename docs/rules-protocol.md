# GrainWire rules protocol (v1)

This is the contract between a rules room (`RulesRoomGrain`, in the package `GrainWire.Rules`) and the HTTP
service that decides its rules. A service in any language can be built from this document alone.
[Rules services](rules-services.md) says how to set up the room side and how to run a service.

Example messages live in [`rules-golden/`](rules-golden/). The .NET tests compare what the room sends with those
files byte for byte, and read the decisions in them, so they cannot drift from this document unnoticed.

## 1. How it works

The room keeps everything GrainWire does: one operation at a time, commit then publish, storage, recovery. The
service only decides. For every hook and command, the room sends one request with its state and what happened,
and applies the decision it gets back:

```
room:    state + what happened  ──POST──▶  rules service
room:    ◀── new state + views + effects (or a rejection)
room:    commits (and saves), then sends the effects
```

A call that fails in any way undoes the operation: nothing is stored and nothing is sent.

## 2. Transport

| Setting | Value |
|---|---|
| Method and address | `POST` to the room type's `RulesOptions.Url`, exactly as configured. There is no path the room adds. |
| Request body | One JSON object (section 3), UTF-8. |
| Request headers | `Content-Type: application/json` and `Content-Length`. The body is never chunked. With a signing secret, also `GrainWire-Timestamp` and `GrainWire-Signature` (section 7). |
| Answer | Any `2xx` status with one JSON object as the body: the decision (section 4). The `Content-Type` of the answer is not checked. |
| Any other status | A failure. Redirects are not followed, so a `3xx` is a failure too. The first 1,024 bytes of the body go into the error message the room logs. |
| HTTP version | HTTP/1.1. Connections are kept open between calls. |
| Cookies | None are sent or stored. |

A room type opens at most `MaxConcurrentCalls` connections to the service (16 by default), closes one that has
been idle for 15 s, and renews each after 2 minutes. A service that closes idle connections should wait longer
than 15 s, so that it never closes one the room is about to send on. An app that sets its own handler with
`RulesOptions.HandlerFactory` decides the redirects, cookies and connections itself.

## 3. The request

[`request-command.json`](rules-golden/request-command.json):

```json
{"version":1,"roomType":"chess","roomId":"e31afe825def5fdb31ea2a402666498e","now":"2026-12-21T10:00:00+00:00",
 "state":{"white":"alice","black":"bob"},
 "input":{"kind":"command","player":"alice","role":"white","name":"move","data":{"from":"e2","to":"e4"}}}
```

The fields come in this order. A field with no value is left out, never sent as `null`.

| Field | Meaning |
|---|---|
| `version` | The version of this contract: `1`. Always the first field. |
| `roomType` | The room type, as in `[RoomType("chess")]`. |
| `roomId` | The room id. |
| `now` | The room's clock for this operation: the only time a service should use. ISO 8601 with an offset, as .NET writes it: `2026-12-21T10:00:00+00:00`, with up to seven fraction digits (`10:00:00.1234567+00:00`) and none when they are all zero. |
| `state` | The `state` of the last decision, byte for byte. Left out before the service has made one: in the `create` request, and in any request a room makes before a decision with a state. |
| `members` | The roster, only when the room type sets `RulesOptions.SendMembers` ([`request-members.json`](rules-golden/request-members.json)). Each item is `{"player", "role", "presence"}`: `role` is left out for a member without one, and `presence` is `online`, `reconnecting` or `left`. A player who is joining is not in it yet, and a player who left is not in it any more. |
| `input` | What happened (below). |

### 3.1 Inputs

`input` has `kind` first, then the fields of its kind, in this order: `kind`, `player`, `role`, `name`, `data`,
`isCreator`, `status`, `reason`.

| `kind` | When | Fields | Example |
|---|---|---|---|
| `create` | A player asks to create the room. Their join follows, in the same operation. | `player`, `data` (the creation options) | [`request-create.json`](rules-golden/request-create.json) |
| `join` | A new player asks to join. | `player`, `data` (the join data), `isCreator` (`true` for the player who is creating the room) | [`request-join.json`](rules-golden/request-join.json) |
| `rejoin` | A member comes back after a lost connection or from another tab. | `player`, `role`, `data` | [`request-rejoin.json`](rules-golden/request-rejoin.json) |
| `command` | A member sends a command, any name. | `player`, `role`, `name`, `data` | [`request-command.json`](rules-golden/request-command.json) |
| `deadline` | A deadline the service set with `schedule` is due. | `name` | [`request-deadline.json`](rules-golden/request-deadline.json) |
| `left` | A member's grace period ran out. They have been removed already. | `player`, `reason` (`grace-expired`) | [`request-left.json`](rules-golden/request-left.json) |
| `presence` | A member went online or started reconnecting. Only for room classes that derive from `PresenceRulesRoomGrain`. | `player`, `role`, `status` (`online` or `reconnecting`) | [`request-presence.json`](rules-golden/request-presence.json) |

* `role` is the player's role, left out when they have none.
* `data` is the JSON the client sent, passed on unchanged: an object, an array, a string, a number. It is left out
  when the client sent nothing. A client payload that is not valid JSON, or not valid UTF-8, never reaches the
  service: the room refuses the request itself, with the reason "The payload is not valid JSON." and the code `bad-payload` for a
  command, `create-denied` for a creation and `join-rejected` for a join or a rejoin.
* The room declares no commands. Every command a member sends reaches the service, with no role check: the
  service decides who may send what, going by `role`, and answers a name it does not have with the code
  `unknown-command` (section 4.1).
* Creating a room is two calls: `create`, then `join` with `isCreator: true`, whose request carries the state
  that `create` decided. If the `join` is rejected or fails, the room is not created.
* A `left` is sent after the operation in which the member was removed, by the room's own deadline, and is sent
  again until the service has answered it, so a failed call does not lose a departure. Two departures are sent
  one after the other, the older first, one per operation.
* The service hears that a player left before it hears that they are back. While a player's own `left` is waiting,
  the room turns their `join` away itself, with `join-rejected` and the reason "Your departure from the room is
  still being delivered. Try again in a moment." No `join` is sent.
* A `join` is not sent while departures are waiting and they and the members together already fill the room
  (`RoomOptions.MaxMembers`). The room turns the player away itself, with `join-rejected` and the reason "The room is
  full while a departure is still being delivered."

## 4. The decision

[`decision-command.json`](rules-golden/decision-command.json):

```json
{"state":{"white":"alice","black":"bob","moves":["e4"]},
 "views":{"*":{"moves":["e4"],"serverNow":null},"alice":{"moves":["e4"],"notes":"mine","serverNow":null}},
 "stateIsPublicView":false,"clockField":"serverNow","reply":{"san":"e4"},
 "effects":[{"kind":"broadcast","name":"moved","data":{"san":"e4"},"except":"alice","keep":true}, ...]}
```

| Field | Meaning |
|---|---|
| `reject` | Refuses the input: `{"reason": "...", "code": "..."}`. `reason` is required; `code` is optional. A decision with `reject` is a rejection: none of its other fields is applied, though they are still checked (section 4.2) ([`decision-rejected.json`](rules-golden/decision-rejected.json)). |
| `state` | The room's new state: any JSON value but `null`. Required in a decision that is not a rejection. It comes back in the next request exactly as sent. |
| `role` | For a `join` only: the new member's role. Left out or `null` for none. |
| `views` | What each player sees in a snapshot: an object whose keys are player ids, with `*` for everyone without a view of their own. |
| `stateIsPublicView` | `true`: the state itself is the view of everyone without a view of their own, so a game with nothing to hide does not send and store its state twice. `*` is then ignored. |
| `clockField` | The name of a top-level field of a view that the room sets to its own clock each time it sends a snapshot. |
| `reply` | For a `command` only: what the sender's request gets back (`d` in the [reply](protocol.md#43-replies)). |
| `effects` | What to send and change, in order (section 5). |

A field that is `null` counts as absent, everywhere in a decision. The smallest valid decision is a state
([`decision-minimal.json`](rules-golden/decision-minimal.json)):

```json
{"state":{"white":"alice","black":"bob"}}
```

**The three view fields are one set.** A decision that has any of `views`, `stateIsPublicView` and `clockField`
replaces all three: a field it leaves out is empty, `false` or none. A decision that has none of them keeps the
set of the previous one. Before the first decision with views, players get snapshots with no state.
[`decision-join.json`](rules-golden/decision-join.json) is what chess sends: no hidden information, so the state
is everyone's view.

```json
{"state":{"white":"alice","black":null},"role":"white","stateIsPublicView":true,"views":{}}
```

A player's snapshot is their own view, else the state when `stateIsPublicView` is `true`, else the view `*`, else
nothing. A view that is `null` is no view. Views are how hidden information works: each player's own hand in a
card game, and a `*` view without any hand for spectators.

**`clockField`.** With `"clockField": "serverNow"`, the room sets the top-level field `serverNow` of the view it
sends (or of the state, when it is the public view) to its clock at that moment, in the format of `now`, so a
client can tell how long ago the state was decided. It changes only a field that is there, in a view that is an
object. Nothing else in a view is ever changed.

### 4.1 Rejections

| Input | A rejection |
|---|---|
| `create` | Denies the creation. The client gets `create-denied` with the reason. |
| `join`, `rejoin` | Turns the player away. The client gets `join-rejected` with the reason. |
| `command` | Refuses the command. The client gets `rejected` with the reason, and the code as the code when there is one. The code `unknown-command` gives GrainWire's own `unknown-command` error instead. |
| `deadline`, `left`, `presence` | Changes nothing. The input counts as answered: a deadline is not tried again, and a departure is not sent again. |

Nothing of a rejection is applied: the state stays as it was, and nothing is sent.

### 4.2 What makes a decision invalid

The room checks a decision whole before it applies anything. Each of these is invalid, and an invalid decision
fails the call (section 8):

* An answer that is not valid UTF-8, anywhere in it, or that is not one JSON object.
* A field this version does not have, at the top level, in `reject` or in an effect.
* A field given twice, at the top level, in `reject` or in an effect. A player id given twice in `views`. What is
  inside a state, a view, a `reply` or an event's `data` is the app's own and is not checked for this.
* A decision that is not a rejection, with no `state` or with `"state": null`.
* A `reject` with no `reason`.
* A `role` (not `null`) in a decision for anything but a `join`. A `reply` (not `null`) in a decision for
  anything but a `command`.
* A value of the wrong type: `views` that is not an object, `stateIsPublicView` that is not `true` or `false`, a
  name, player, role or reason that is not a string, an empty `clockField`.
* A field name, a player id or any other text the room reads that has half of a surrogate pair as an escape
  (`"\ud800"`), which is no character.
* An `at` that is not a date and a time with `Z` or a numeric offset (section 5).
* An effect of a kind this version does not have, or without a field it requires (section 5).
* A deadline name, in `schedule` or `cancelSchedule`, that starts with `$`: those are the room's own.
* A `state` larger than `MaxStateBytes` (256 KiB by default), counted in bytes of UTF-8 JSON as sent.
* An answer larger than `MaxDecisionBytes` (1 MiB by default).

An effect the room's own method refuses also fails the call: an event name that is empty or starts with `$`, for
example. Nothing of the decision is applied then either.

## 5. Effects

Effects run in order, after the operation commits. Each is one method of the room, and does what that method does
([Rooms](rooms.md#what-a-handler-can-do)).

| `kind` | Required | Optional | What it does |
|---|---|---|---|
| `broadcast` | `name` | `data`, `except` (a player id), `keep` | Sends an event to every member, but `except`. |
| `sendTo` | `player`, `name` | `data`, `keep` | Sends a private event to one member. |
| `setRole` | `player` | `role` | Changes a member's role; no `role` clears it. Everyone is told. |
| `kick` | `player` | `reason` | Removes a member and tells their connections why. |
| `removeMember` | `player` | | Removes a member, without calling it a kick. |
| `schedule` | `name`, `at` | | Sets the deadline `name` to `at`, an ISO 8601 date and time with `Z` or a numeric offset (`2026-12-21T10:05:00Z`, `2026-12-21T12:05:00+02:00`). A time without one is invalid: it would be another instant on a silo in another time zone. Setting a name again moves it. A time in the past is due at once. |
| `cancelSchedule` | `name` | | Removes the deadline `name`; nothing if there is none. |
| `close` | | `reason` | Tells every member, then deletes the room. |

* `data` is the event's payload, any JSON. Left out or `null`, the event has none.
* `keep: true` keeps the event in the room's history, so a client that comes back gets it
  ([Keeping events](rooms.md#keeping-events)). Default `false`.
* `kick`, `removeMember` and `setRole` take effect when the operation commits. `left` is not sent for a member
  the service removed itself: it already knows.

## 6. Rules of change

* **A service ignores request fields it does not know.** A later version of the room may add fields to the
  request and to `input`. A new input kind is sent only to a room that asked for it, as `presence` and `members`
  are.
* **The room refuses a decision with a field or an effect kind it does not know.** A service written for a newer
  room then fails loudly on an older one, instead of losing, say, a `keep` without a word.
* **A change that would break a version 1 service is version 2.** The request says which version it speaks in
  `version`.

## 7. The signature

With `RulesOptions.SigningSecret` set, every request carries two headers:

| Header | Value |
|---|---|
| `GrainWire-Timestamp` | The silo's time of sending, in whole seconds since the Unix epoch, in decimal. |
| `GrainWire-Signature` | `v1=` and the HMAC-SHA256 in 64 lowercase hex digits. The key is the UTF-8 bytes of the secret; the message is the timestamp, a dot (`.`) and the body, byte for byte as sent. |

The body holds the room type and the room id, so they are signed too. The timestamp is signed, so a service can
refuse a request that was recorded and sent again later. A service should:

1. Refuse a request without either header, or with a timestamp that is not a whole number.
2. Refuse a timestamp more than five minutes away from its own clock, either way.
3. Compute the signature over the raw bytes it received, before it parses them, and compare it with the header in
   constant time.
4. Answer `401` to a request it refuses. The room treats that as a failure (section 8).

Worked example, from [`signature.json`](rules-golden/signature.json):

| | |
|---|---|
| Secret | `a-shared-secret-of-at-least-32-characters` |
| `GrainWire-Timestamp` | `1766311200` |
| Body | the body of [`request-command.json`](rules-golden/request-command.json) |
| Signed message | `1766311200.{"version":1,"roomType":"chess",...}` |
| `GrainWire-Signature` | `v1=f3f2a8080e1fe24ecf08a5ffdd03d0c8924ae428eb9407f0e45aa9afa9135f57` |

In Python, with the standard library:

```python
import hashlib, hmac, time

def signature_is_valid(secret: str, timestamp: str | None, signature: str | None, body: bytes) -> bool:
    if not timestamp or not signature or not timestamp.isascii() or not timestamp.isdigit():
        return False
    if abs(time.time() - int(timestamp)) > 300:
        return False
    expected = "v1=" + hmac.new(secret.encode(), timestamp.encode() + b"." + body, hashlib.sha256).hexdigest()
    return hmac.compare_digest(expected.encode(), signature.encode())
```

The chess sample's [`server.py`](../samples/Chess/rules-python/server.py) does this.

**Changing the secret.** The room signs with one secret. Make the service accept the old and the new one, then
change the room's, then drop the old one from the service.

**The answer is not signed.** TLS (`https`) is what proves to the room that it talks to the service, and keeps the
state private on the way. See [Security](security.md#rules-services).

## 8. Failures

Each of these fails the call. The room operation is undone: the state stays as it was, nothing is sent, and the
room logs the error and records it as a problem on the [dashboard](dashboard.md).

* The service cannot be reached, or the connection breaks.
* The answer has a status other than `2xx`.
* The whole exchange, from the wait for a free connection to the last byte of the answer, takes longer than
  `Timeout` (3 s by default).
* `MaxWaitingCalls` calls of the room type (1,000 by default) are already waiting for a connection.
* The answer is larger than `MaxDecisionBytes`, or declares a larger `Content-Length`. The room stops reading and
  drops the connection.
* The decision is invalid (section 4.2).

What a failure means for the input:

| Input | After a failure |
|---|---|
| `create`, `join`, `rejoin`, `command` | The client gets the error `handler-error`. |
| `deadline` | The deadline stays and is tried again after 1 s, then after waits that double up to a minute. |
| `left` | The departure stays and is sent again, like a deadline. The member is removed all the same. |
| `presence` | The presence change happens all the same. The service is not told again. |

## 9. What a service must hold to

* **Keep nothing between calls.** The state comes with every request. Any copy of the service can answer any
  call, and a copy can be restarted at any time.
* **Never read the clock.** Use `now` from the request, and set deadlines with `schedule`. A room's clock can be
  a test's clock, and a call can be made again later.
* **Never talk to players.** Return effects. The room sends them only after the operation commits, so a player
  never sees a change the room later forgets.
* **Same input, same answer.** A call can be made more than once for the same thing: a deadline or a departure
  whose call failed is sent again, and a call that timed out may have been answered by the service all the same.
  The answer must depend only on the request.
