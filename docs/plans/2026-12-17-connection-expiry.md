# Close a connection when its token expires (plan)

**Issue:** [#46](https://github.com/mo-esmp/grainwire/issues/46).

**Goal:** an authenticator can say how long a connection may stay. The gateway closes the connection at that time with
a reason that tells the client to reconnect, and both clients reconnect at once with a fresh token, so a user whose
token can be renewed keeps their rooms and seats, and a user whose token cannot be renewed is refused on the next
connect.

**Tech stack:** .NET 10, C# 14, MqttWire 0.1.0-preview.6, mqtt.js, xUnit, Vitest. No new package dependency.

## Decisions

1. **The API.** `AuthenticationResult.Success(PlayerId player, IReadOnlyDictionary<string, string>? claims = null,
   DateTimeOffset? expiresAt = null)` and a new property `DateTimeOffset? ExpiresAt`. `null` keeps today's behaviour:
   the connection stays until it ends for another reason. Nothing has shipped, so the changed signature is said in
   `CHANGELOG.md`, not treated as a break.
2. **An expiry that has already passed is a refusal.** When `ExpiresAt` is at or before the gateway's clock at
   connect, the CONNECT is refused with `0x86` (bad user name or password) and the reason string "The token has
   expired.", counted as the refusal reason `token_expired`. Accepting it would only close it again at once and
   start a loop. (An authenticator that allows clock skew passes `exp` plus its skew.)
3. **The close reason.** MQTT 5's own DISCONNECT reason code `0xA0` *Maximum connect time* ("the connection is closed
   because it has been connected longer than allowed"), with the reason string "The token has expired.". It is not a
   refusal code (`0x86`, `0x87`, `0x8A`), so no client reads it as "you were refused". This is a change to
   `docs/protocol.md` (section 1, next to `0x8B` and `0x8E`); the JSON wire format and `docs/protocol-golden` do not
   change.
4. **The spread.** The gateway closes a connection at a moment drawn uniformly from `[expiresAt, expiresAt + spread]`,
   never before the expiry, so that tokens issued together do not all reconnect in the same instant and a token
   provider that caches a token until its `exp` is never handed back the same, still valid, token. The spread is a
   new option, `GrainWireGatewayOptions.ExpirySpread`, default 5 s, `TimeSpan.Zero` turns it off, validated to be
   between 0 and 5 minutes. `docs/security.md` says a connection may outlive its token by at most this much.
5. **The clients.** Both treat `0xA0` from the server the same way: a planned end, not a fault. The back-off starts
   again from the first reconnect delay (`ReconnectDelay` / `reconnectDelayMs`) whatever the connection's age, and
   the reconnect asks the token provider first, as every reconnect already does. Nothing else changes: the state goes
   to "reconnecting" and back to "connected", the rooms are joined again and pending commands re-sent. No new public
   client API. If the provider's token is refused, the usual back-off applies.
   *Amended in review:* in the .NET client the ticker can find the connection gone (MqttWire reports it not connected
   before it calls `OnClosed`) and start the reconnect loop, which takes its delay from the old back-off and waits,
   before `ConnectionLost` reads `0xA0`. Resetting the delay then came too late for that wait. Each wait of the loop
   now has its own `CancellationTokenSource`, linked to the shutdown and kept under the client's lock while it waits;
   `ConnectionLost` cancels it on `0xA0`, and the loop takes its delay again from the first one. The TypeScript client
   has no such window: its reconnect timer is scheduled only by the `"close"` handler, which reads the reason the
   `"disconnect"` event stored first, and by a failed reconnect, which comes after a close; the ticker never schedules
   it.
6. **Presence.** The gateway closes the connection the ordinary way (`OnClosed` detaches it from its rooms), so
   others see the player "reconnecting" and the seat is kept within the grace period. Nothing changes in rooms.
7. **The close is guaranteed, the `0xA0` is best effort** (added in review). MqttWire 0.1.0-preview.6's
   `MqttWireConnection.Close` sends DISCONNECT only when no write is in progress, and aborts the socket otherwise, so a
   busy client may see a plain transport loss. Both clients then use their ordinary back-off and still ask the token
   provider, as on every reconnect; a connection that lasted at least the longest reconnect delay (15 s by default)
   starts the back-off from the first delay anyway, so only a shorter one waits longer. `docs/protocol.md` and
   `docs/security.md` say so, and tell a client writer to renew credentials on every reconnect. Making MqttWire send
   the DISCONNECT after a write in progress is out of scope: it is a separate repository.

## Performance and memory

The gateway is measured by allocation per command and CPU, and by the memory an idle connection costs. The design
keeps every connection without an expiry at today's cost and keeps the cost of one with an expiry to a few bytes.

- **No timer per connection.** `GatewayConnection` promises that an idle connection holds no timer. One gateway-wide
  `ConnectionExpiries` holds a `PriorityQueue<GatewayConnection, long>` (an array of 16-byte entries, no allocation
  per connection) ordered by close time, and one `ITimer` armed for the earliest close time. The timer and the queue
  are made on the first connection that has an expiry: a host whose authenticator never gives one pays nothing.
- **Per connection:** one `long` field on `GatewayConnection` for the close time (0 = none), set from the
  authenticator's result. Nothing else.
- **Admission:** the entry is added in `OnAdmit`, after the slot is taken and `Transport` is set, under a lock of its
  own held for one enqueue (`O(log n)`) and a possible `ITimer.Change` when the new close time is the earliest. Never
  held across a call into MqttWire.
- **Lazy removal.** A connection that closes for another reason is not looked for in the queue: its entry is skipped
  when it comes due (`IsClosed`). To keep the queue bounded under churn (many short connections with long tokens),
  the queue counts open entries, and when it holds more than twice the open ones plus 1,024 it is rebuilt from the
  open entries in one `O(n)` pass (`EnqueueRange`). The bound is checked when a connection arrives and, since review,
  when one leaves (`Closed`, called after the connection reads as closed): connections that all leave with none
  arriving after them would otherwise keep their entries, and the connections, claims and transports they hold, until
  their tokens expire. When the last open one leaves, the queue is let go and the timer disarmed; a round that is
  running reads the queue anew under the lock and finds none. Amortised `O(1)`, and the queue never holds more than
  about twice the connections that are open.
- **Firing.** The timer callback takes every due entry under the lock into a reused buffer, releases the lock, calls
  `Transport.Close(MqttReasonCode.MaximumConnectTime, "The token has expired.")` on each one that is still open when
  its turn comes (checked again then, since it may have ended after the round took it), and arms the timer for the
  next close time. The reason string is a constant, so a close allocates nothing of its own. The due
  time is capped (1 day) so that very long expiries do not overflow the timer; the callback re-arms.
  *Amended with MqttWire 0.1.0-preview.7 (#14):* the callback no longer calls `Close` itself. It queues one work item
  of the thread pool for each due connection, and the work item sets the flag and calls `Close`. MqttWire records
  the end of a connection in its meter inside `Close`, where a metrics listener runs, so on the one timer a slow
  listener held up every expiry behind the first. A close now allocates that one work item, once in a connection's
  life, and what waits is never more than the connections that are due and still open.
- **Clock.** `TimeProvider` from the services, `TimeProvider.System` when none is registered, for both the time and
  the timer, so the queue is tested with a hand-written fake time provider, without real waits.
- **Stopping.** The timer is disposed when the gateway stops.
- **Metrics.** A counter `grainwire.gateway.connections.expired` (`{connection}`), added only when a connection is
  actually closed for its expiry. *Amended in review:* the timer sets a flag on the connection
  (`ClosingForExpiry`) just before it calls `Close`, and `OnClosed` counts it only when the flag is set and MqttWire
  reports `ClosedByHost`: MqttWire's `Close` returns nothing and changes nothing on a connection already ending, which
  then keeps its own reason. The count is deferred to the thread pool and bounded like the admission refusals
  (`GatewayMetrics.LaterCount`, now with an optional tag), so a slow listener holds up neither `OnClosed` nor the one
  timer that closes the other connections.

## Tasks

1. **`AuthenticationResult`** (`src/GrainWire.Server/Authentication`): the optional `expiresAt` parameter and the
   `ExpiresAt` property, with XML documentation for the type and its members (what `null` means, that a past expiry
   is refused, that the close comes up to `ExpirySpread` after it).
2. **The option** `GrainWireGatewayOptions.ExpirySpread`, with validation and documentation.
3. **`ConnectionExpiries`** (`src/GrainWire.Server/Internal`), as above, and its unit tests with a fake
   `TimeProvider`: a due connection is closed with `0xA0`; one that closed earlier is skipped; the timer is re-armed
   for an earlier close time; the queue is rebuilt under churn and stays bounded; nothing is created without an
   expiry. Keep the closing behind a small seam (a delegate or the connection) so that the test needs no MqttWire
   connection.
4. **The gateway** (`Gateway.cs`, `GatewayConnection.cs`, `GatewayMetrics.cs`): refuse a past expiry; compute the
   close time with the spread in `OnConnectAsync`; register in `OnAdmit`; count the expired close; dispose on stop.
   A gateway test on the test cluster: a connection whose token expires is closed with `0xA0` and can reconnect and
   rejoin its room, keeping its seat; a token that has already expired is refused.
5. **The .NET client:** in `ConnectionLost`, a server DISCONNECT with `MaximumConnectTime` starts the back-off again
   before `LoseConnectionLocked`. Test: the client reconnects after an expiry close, asks its `AccessTokenProvider`
   again, rejoins and keeps its seat.
6. **The TypeScript client:** remember the reason code of the server's DISCONNECT (`"disconnect"` event of mqtt.js)
   and, in the `"close"` handler, start the back-off again when it was `0xA0`. Clear it on every new connection.
   Test the same scenario as the .NET client, through `tests/GrainWire.TestHost`.
7. **Test host:** a way to give a test connection an expiry (for example a token suffix the test host's
   authenticator reads), used by the TypeScript integration test.
8. **Chat sample:** `JwtConnectionAuthenticator` passes the validated token's `ValidTo` as the expiry.
9. **Docs:** `docs/protocol.md` (the `0xA0` close and what a client does), `docs/security.md` (the authentication
   section: the expiry, the spread, the refusal; replace "a connection that is open stays open"), `docs/api-reference.md`,
   `README.md` / `clients/ts/README.md` if they describe the authenticator or reconnects, `CHANGELOG.md` for
   `GrainWire.Server`, `GrainWire.Client` and `@grainwire/client`.

## Verification

`dotnet build -c Release` with 0 warnings, `dotnet test -c Release`, `cd clients/ts && npm ci && npm run typecheck &&
npm test`, the chess sample's browser test and `tests/blazor-e2e` (the change touches the gateway, both clients and a
sample).
