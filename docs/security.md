# Security

## Before you go live

- [ ] **Replace the development authenticator.** It trusts any user name. See below.
- [ ] **Serve over TLS** (`wss://`), so tokens and messages are not readable on the network.
- [ ] **Use unguessable room ids** for private rooms (128 random bits, like the chess sample).
      Anyone who knows a room's id can ask to join it.
- [ ] **Decide who may create rooms and who may join** in `OnCreate`, `OnJoin` and `OnRejoin`.
      By default every authenticated player may do both.
- [ ] **Return only what a player may see** from `GetSnapshot(viewer)`, and use `SendTo` for
      private events.
- [ ] **Check the limits** below against your app.
- [ ] **Validate payloads in your handlers.** GrainWire checks who is sending; what they send
      is your app's business.

## What GrainWire enforces

- **Identity comes from the connection.** The `PlayerId` a handler receives was set when the
  connection was authenticated. Nothing in a message can change it.
- **A connection can subscribe only to its own inbox.** Wildcards, shared subscriptions and
  other players' inboxes are refused.
- **Clients cannot publish to each other.** A client may publish only commands to rooms. They
  go to the room grain and are never routed to another client. Retained messages are refused,
  and so is a CONNECT that carries a Will message.
- **The room is the authority.** It re-checks membership, role and room identity on every
  command. A kicked player's commands are refused even if a gateway has not caught up yet.
- **A kept event is read only by a member it was addressed to.** That is a member a `Broadcast`
  did not except, or the member a `SendTo` named. A member who joins later can read the public
  events kept before they joined, so do not keep (`keep: true`) a broadcast that later members
  must not see. The room checks membership and room identity on every request for history.
- **Client ids are not shared.** A client id names an inbox, so the server never sends one
  player's client id to another. A player who learns another player's client id all the same
  cannot use it to cut that player off: a client id that is open for another player is refused.
  Once that connection has ended the client id is free, and another player may connect with it.
  That player gets nothing that was meant for the first: an answer to a request the first player
  sent goes to a later connection with the client id only when it is the same player's.
- **Every connection is bounded** in messages, in bytes and in time, including one that has
  stopped reading. See the limits below.

## Authentication

Implement `IConnectionAuthenticator` and register it. It receives what the client sent when
connecting (`token` arrives in the MQTT password field) and returns the player's identity.

A JWT example, using `Microsoft.IdentityModel.JsonWebTokens`:

```csharp
public sealed class JwtAuthenticator(TokenValidationParameters parameters) : IConnectionAuthenticator
{
    private readonly JsonWebTokenHandler _handler = new();

    public async ValueTask<AuthenticationResult> AuthenticateAsync(ConnectionAuthContext context, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(context.Token)) return AuthenticationResult.Fail("A token is required.");

        var result = await _handler.ValidateTokenAsync(context.Token, parameters);
        if (!result.IsValid) return AuthenticationResult.Fail("The token is not valid.");

        var subject = result.ClaimsIdentity.FindFirst("sub")?.Value;
        if (string.IsNullOrEmpty(subject)) return AuthenticationResult.Fail("The token has no subject.");

        // Claims are passed to OnCreate and OnJoin, so rooms can make decisions based on them.
        var claims = result.ClaimsIdentity.Claims
            .GroupBy(claim => claim.Type)
            .ToDictionary(group => group.Key, group => group.First().Value);
        return AuthenticationResult.Success(new PlayerId(subject), claims);
    }
}
```

```csharp
builder.Services.AddSingleton(new TokenValidationParameters
{
    ValidIssuer = "https://login.example.com",
    ValidAudience = "my-game",
    IssuerSigningKey = signingKey,
});
builder.Services.AddSingleton<IConnectionAuthenticator, JwtAuthenticator>();
builder.Services.AddGrainWireGateway();
```

In the browser, pass a function so that a fresh token is used on every reconnect:

```ts
const client = await connect({ url, token: () => getAccessToken() });
```

A token is checked when the connection is made. A connection that is already open stays open
after its token expires; close connections yourself if you need to cut someone off sooner
(kick them from their rooms, and refuse the next connect).

### The development authenticator

If you register no authenticator, `DevelopmentAuthenticator` is used: the MQTT user name becomes
the player id, with no check. It logs a warning, and it refuses to start in the `Production`
environment unless you set `AllowDevelopmentAuthenticatorInProduction`. Do not set it.

## Limits

Set on `AddGrainWireGateway(options => ...)`. The defaults suit small games and chat; they held
up in the [benchmarks](benchmarks.md).

| Option | Default | When it is exceeded |
|---|---|---|
| `MaxPayloadBytes` | 64 KB | The publish is refused. A packet of more than 16 times the limit closes the connection. |
| `MaxConnectionsPerPlayer` | 5 | The new connection is refused. A connection that reconnects with a client id its player still has open takes that connection's place and needs no second slot. |
| `MaxRoomsPerConnection` | 20 | The join is rejected (`too-many-rooms`). |
| `CommandsPerSecond` / `CommandBurst` | 20 / 40 | The command is rejected (`rate-limited`). |
| `MaxPendingRequests` | 32 | The request is rejected (`too-many-requests`). |
| `MaxOutgoingQueue` | 1000 messages | The slow connection is disconnected. It reconnects and gets a snapshot. Only messages that are waiting count: a connection that reads what it is sent is not affected by a burst. |
| `MaxOutgoingBytes` | 1 MiB | The same, in bytes. It is a hard bound: a single message larger than this is never sent, the connection it was meant for is closed, and an error is logged with the room and the size. |
| `MaxQoS` | 2 | A client that publishes above it is disconnected. An inbox subscribed above it is granted this level. |
| `RoomCreationsPerMinute` | 10 per player | Creation is rejected (`rate-limited`). Joining existing rooms still works. |
| `RoomOptions.MaxMembers` | 1000 | The join is rejected (`room-full`). |

These limits are per gateway process. A player connected to several gateways gets the allowance
on each. If you need a hard global limit, enforce it in `OnCreate` or `OnJoin`.

**Choosing `MaxOutgoingBytes`.** A room whose snapshot outgrows it fails visibly: every client
that joins is disconnected, and the log says which room and how large. Set it to about four times
the largest snapshot your app expects, so that a snapshot and the events behind it fit together.

**A connection that stops reading** is disconnected when the count or the bytes are passed, or
when one write of at most 64 KB has not completed after 15 seconds. It never delays the other
members of its rooms.

**Connections in total** are not limited by GrainWire. Kestrel's
`Limits.MaxConcurrentUpgradedConnections` bounds how many WebSockets a process accepts.

The options are checked when the gateway is mapped and when the host starts. A gateway with an
invalid value does not start.

### Kept events

A room that keeps events (`keep: true`, see [Keeping events](rooms.md#keeping-events)) holds a
bounded history. Three limits are set per room type, on `RoomOptions.History`:

| Option | Default | When it is exceeded |
|---|---|---|
| `MaxEvents` | 1,000 | Only the newest this many kept events can be read. The count is exact. |
| `MaxBytes` | 1 MiB of payload | The oldest stored block of events is deleted. A block holds up to 64 events or 16 KiB, so up to one block more than the limit can be held. |
| `MaxAge` | none | A kept event older than this cannot be read, and is deleted with its block. |

Setting `MaxEvents` or `MaxBytes` below 1, or `MaxAge` to zero or less, throws
`ArgumentOutOfRangeException`. The limits hold with and without a storage provider.

These bounds are fixed:

| Bound | Value | At the bound |
|---|---|---|
| Events in one catch-up or one page | 100 | A catch-up carries the newest ones, and the snapshot says there is a gap (`HistoryGap` / `historyGap`). A page ends there and says that older events may still be read (`More` / `more`). |
| Payload bytes in one catch-up or one page | 32 KiB, and always at least one event | The same. |
| Stored blocks read for one request | 4 | The same. |
| `limit` of a page request | 1 to 100, 50 when left out | Both clients throw before anything is sent. The gateway rejects such a request from another client (`bad-payload`). |

A request for a page of history is a request like any other: it counts against
`CommandsPerSecond` and `MaxPendingRequests`.

A catch-up and a page are also bounded by `MaxOutgoingBytes`. A snapshot that would pass it
because of its catch-up is sent with the oldest events of the catch-up left out and the gap
flag set; a page that would pass it is sent with its oldest events left out and continues from
there. Neither closes the connection, as a single message over the limit does.

When a limit pushes many stored blocks out at once, a room deletes at most 16 of them with each
operation that commits, and all that are left when it closes.

## Reporting a vulnerability

Please do not open a public issue. Use GitHub's "Report a vulnerability" button on the
repository's Security tab.
