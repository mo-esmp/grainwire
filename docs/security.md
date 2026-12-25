# Security

## Before you go live

- [ ] **Replace the development authenticator.** It trusts any user name. See below.
- [ ] **If your authenticator trusts a cookie, allow only your own origins** for WebSocket
      requests. See [Cookies, headers and the signed-in user](#cookies-headers-and-the-signed-in-user).
- [ ] **Serve over TLS** (`wss://`), so tokens and messages are not readable on the network.
- [ ] **Use unguessable room ids** for private rooms (128 random bits, like the chess sample).
      Anyone who knows a room's id can ask to join it.
- [ ] **If room ids can be guessed or are personal, give the log values a secret key**
      (`GrainWireLogOptions.IdKey`). Log lines name a room by a value that stands for its id, and without a key of
      yours that value only hides ids that cannot be guessed. A user channel's id is its player's id. See
      [Logs](#logs).
- [ ] **Decide who may create rooms and who may join** in `OnCreate`, `OnJoin` and `OnRejoin`.
      By default every authenticated player may do both.
- [ ] **Return only what a player may see** from `GetSnapshot(viewer)`, and use `SendTo` for
      private events.
- [ ] **If you map the dashboard, require authorization for it,** and decide what it shows. It
      shows every room's state, private messages in a chat room included, unless the room
      overrides `GetInspectedState()`. See [The dashboard](#the-dashboard).
- [ ] **If a room's rules run as a service, sign its requests and serve it over TLS** (`https`), unless it
      runs on the same machine. See [Rules services](#rules-services).
- [ ] **Check the limits** below against your app.
- [ ] **Validate payloads in your handlers.** GrainWire checks who is sending; what they send
      is your app's business. A client that sends a payload the room cannot read gets the first 500
      characters of the serializer's message, which with System.Text.Json names the .NET type.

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
- **The server's player id is reserved.** A command that server code sends with `IRoomCommands`
  has the sender `PlayerId.Server` (`$server`). The gateway refuses a connection whose
  authenticator returns that id (with `0x86`, bad user name or password, and a warning in the log),
  and a room refuses a join from it, so no client can pass for the server. A connection's command
  is never treated as one from the server, whatever its player id.
- **A handler for the server is out of reach of clients.** Only a handler marked
  `From = CommandSenders.Server` or `CommandSenders.Any` takes a command from the server, and one
  marked `From = CommandSenders.Server` refuses every member's command with `forbidden`, so a
  browser cannot send an admin command. The server has no role, so a handler that allows it skips
  its `Roles` check for it: mark a handler `Any` only when what it does is safe for both. Server
  commands never reach `OnCommand`.
- **A kept event is read only by a member it was addressed to.** That is a member a `Broadcast`
  did not except, or the member a `SendTo` named. A member who joins later can read the public
  events kept before they joined, so do not keep (`keep: true`) a broadcast that later members
  must not see. The room checks membership and room identity on every request for history.
- **Client ids are not shared.** A client id names an inbox, so the server never sends one
  player's client id to another. A player who learns another player's client id all the same
  cannot use it to cut that player off: a client id that is open for another player is refused.
  Once that connection has ended the client id is free, and another player may connect with it.
  That player gets nothing that was meant for the first: an answer to a request the first player
  sent goes to a later connection with the client id only when it is the same player's, and what a
  room sends is for one connection, which the room names by its generation as well as its client
  id. An event that was on its way to the connection that ended, a private one included, is not
  delivered to the connection that has the client id now.
- **A user channel is its player's alone.** With `UserChannels` on, a client names its channel
  `$user/me`, and the gateway maps that to the connection's own player: no topic can name another
  player's channel, and none carries a player id. The channel takes framework requests only; a
  command to it is refused in the PUBACK. The room behind it (type `$user`, reserved: no app room
  type can start with `$`) lets only its player create or join it, and nothing but server code
  (`IRoomCommands.SendToUserAsync`) sends on it.
- **Unreadable messages reach no room.** The gateway drops a client's message that is not one
  JSON object in valid UTF-8, or that escapes half of a surrogate pair in a field name or in a text it
  reads itself (`cmd`, `ri`, `se`), and counts it (`bad_payload` in [Metrics](metrics.md#refusals)).
  On a connection in MessagePack the same goes for a message that is cut short, has bytes after its map, or holds
  text that is not UTF-8. What is well-formed MessagePack but has no JSON form (binary data, extension
  types, keys that are not text, NaN and the infinities, more than 64 levels counting the message
  itself) is answered `bad-payload` before a room is asked. The reader allocates nothing by a length a
  message claims, does not recurse, and stops as soon as the JSON of a payload is larger than
  `MaxPayloadBytes`. See [the protocol](protocol.md#94-what-a-gateway-refuses).
- **Every connection is bounded** in messages, in bytes and in time, including one that has
  stopped reading. See the limits below.

## Authentication

Implement `IConnectionAuthenticator` and register it. It receives what the client sent when
connecting (`token` arrives in the MQTT password field) and the WebSocket request the connection
was made with, and returns the player's identity.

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

        // The connection is closed when the token runs out, with the clock skew the validation allows.
        var expiresAt = new DateTimeOffset(DateTime.SpecifyKind(result.SecurityToken.ValidTo, DateTimeKind.Utc)) + parameters.ClockSkew;
        return AuthenticationResult.Success(new PlayerId(subject), claims, expiresAt);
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

A token is checked when the connection is made, and an authenticator says how long the
connection may stay with `expiresAt`, usually the token's `exp`. Without it, a connection that is
open stays open until it ends for another reason, whatever happens to the token.

With it, the gateway closes the connection when the token expires, with `0xA0` (maximum connect
time) and the reason "The token has expired.". It does so at a moment it draws between the expiry
and `ExpirySpread` after it (5 s by default, at most 5 minutes, `TimeSpan.Zero` for none), never
before, so that tokens issued together do not all reconnect in the same instant. **A connection
may outlive its token by at most `ExpirySpread`.** The GrainWire clients reconnect at once, ask
their token provider for a token, and join their rooms again; the rooms keep the player's seat
for their grace period, as for any lost connection. A player whose token cannot be renewed is
refused on that connect. The close is certain, but its `0xA0` is not: MqttWire sends the
DISCONNECT only when nothing is being written to the client, and aborts the socket instead while a
write is in progress, so a busy client may see a plain loss. The GrainWire clients ask their token
provider anew on every reconnect, whatever the cause, so the only difference is the wait: the
ordinary back-off, which starts again from the first delay after a connection that lasted at least
the longest delay (15 s by default), so only a connection shorter than that waits longer. A
client written from [the protocol](protocol.md#1-transport-and-session) should do the same: renew
its credentials on every reconnect, not only after `0xA0`. An expiry that has already passed when
the client connects is refused with `0x86` (bad user name or password), not accepted and closed
again at once; an authenticator that allows for clock skew passes the expiry plus that skew, as
the example above does. The gateway's clock is the host's `TimeProvider`, or the system clock when none is registered.

To cut someone off sooner than their token runs out, kick them from their rooms and refuse their
next connect.

### Cookies, headers and the signed-in user

An authenticator also gets the WebSocket request itself: `context.HttpContext`. Use it when the
request already says who the user is: a cookie from your app's own sign-in, a header your
reverse proxy sets, or a service of your app. The client then needs no token.

An app that signs its users in with a cookie:

```csharp
public sealed class CookieAuthenticator : IConnectionAuthenticator
{
    public ValueTask<AuthenticationResult> AuthenticateAsync(ConnectionAuthContext context, CancellationToken cancellationToken)
    {
        ClaimsPrincipal user = context.HttpContext.User;
        string? id = user.FindFirstValue(ClaimTypes.NameIdentifier);
        if (user.Identity is not { IsAuthenticated: true } || string.IsNullOrEmpty(id))
        {
            return ValueTask.FromResult(AuthenticationResult.Fail("Sign in first."));
        }

        return ValueTask.FromResult(AuthenticationResult.Success(new PlayerId(id)));
    }
}
```

```csharp
builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme).AddCookie();
// Only pages of your own app may open the connection; see below. (Microsoft.AspNetCore.WebSockets)
builder.Services.AddWebSockets(options => options.AllowedOrigins.Add("https://app.example.com"));
builder.Services.AddSingleton<IConnectionAuthenticator, CookieAuthenticator>();
builder.Services.AddGrainWireGateway();
```

`HttpContext.User` is set by ASP.NET Core's authentication middleware, from the default scheme.
A `WebApplication` adds that middleware itself when authentication is registered. For another
scheme, ask for it: `await context.HttpContext.AuthenticateAsync("my-scheme")`.

In the browser, connect without a token. The browser sends the cookie with the WebSocket
request:

```ts
const client = await connect({ url });
```

The .NET client sends cookies and headers through `ConfigureWebSocket`.

What an authenticator that reads the request must take care of:

- **Allow only your own origins.** The same-origin policy does not cover WebSockets: a page of
  any site can open one to your server, and the browser may send your cookie with it. A cookie
  with `SameSite=Lax` or `Strict` is kept away from other sites, but not from another origin of
  your own site, such as another subdomain, and not at all with `SameSite=None`. So list the
  origins that may connect, as in the example. ASP.NET Core then answers a WebSocket request
  from any other origin with HTTP 403, before GrainWire sees it. Write each origin exactly as the
  browser sends it: scheme, host, and the port when it is not the default one, with no slash at
  the end. The list holds for every WebSocket endpoint of the app. GrainWire has no origin check
  of its own, and an authenticator that trusts only a token in the MQTT password does not need
  one, because another site cannot read the token.
- **The origin check does not authenticate anybody.** It stops one thing: a page of another
  site using the cookie that a user's browser holds. Every browser sends `Origin`, so that is
  enough for it. A request without an `Origin` header is let through, and a client that is not a
  browser can send any cookie it has, with any `Origin` or with none. So the cookie itself must
  prove who the user is, on every connect: take the user from the authentication scheme, as the
  example does, which checks the cookie's signature and expiry, and never from a value that is
  only read out of the cookie or a header.
- **Trust a header only when nobody but your proxy can set it.** Clients must not be able to
  reach the gateway past the proxy, and the proxy must remove the header from what clients send.
  Otherwise anyone can send it.
- **Use the context only inside `AuthenticateAsync`, and only until its token is cancelled.** It
  belongs to the request, and the web server uses it again for another request later. GrainWire
  takes it away when the authenticator returns, and already when the cancellation token of the
  call is cancelled: the client has gone, the time to authenticate is over or the server is
  stopping, and the request then ends without waiting for an authenticator that goes on. Reading
  `context.HttpContext` after either throws `InvalidOperationException`. A reference that was
  read before cannot be taken back. So pass the token to everything you await, and after an
  `await` read `context.HttpContext` again instead of using a variable from before it. Pass what
  rooms need on in the claims.
- **A scoped service lives as long as the connection.** `HttpContext.RequestServices` is the
  scope of the WebSocket request, and that request lasts until the connection ends. A scoped
  service taken from it, such as a `DbContext`, is released then, not when the authenticator
  returns. For anything that should be released sooner, create a scope of your own
  (`IServiceScopeFactory`) and dispose of it before you return.
- **The user is checked once.** A connection that is open stays open after the user signs out or
  the cookie expires, unless the authenticator gave it an `expiresAt`, as for a token.

### The development authenticator

If you register no authenticator, `DevelopmentAuthenticator` is used: the MQTT user name becomes
the player id, with no check. It logs a warning, and it refuses to start in the `Production`
environment unless you set `AllowDevelopmentAuthenticatorInProduction`. Do not set it.

## The dashboard

The [dashboard](dashboard.md) (`GrainWire.Dashboard`) shows what an operator needs to find a fault,
and so more than any player may see.

- **It shows all of a room's state.** By default a room shows its whole `State`: every player's
  hand, and the private messages of a chat room that keeps them in its state. A room returns a
  copy without them, or `null`, from `GetInspectedState()`
  ([Private state](rooms.md#private-state)). The page also shows player ids, roles, command names,
  and the message and stack trace of every exception a room threw. It lists the user channel of
  every player who has it open, as `$user/<player id>`, so it shows who is online.
- **It is closed by default.** Outside the `Development` environment every request is answered
  `403`, until its endpoints carry an authorization requirement (`RequireAuthorization(...)` or
  another `IAuthorizeData`, with no `AllowAnonymous` on them or around them), or
  `AllowAnonymousAccess` is set. A fallback policy of your app, or a policy added as raw metadata,
  does not open it. The first request it refuses logs a warning. See
  [Who may open it](dashboard.md#who-may-open-it).
- **Set `AllowAnonymousAccess` only when nobody but the operators can reach the page,** such as a
  host of its own on a private network, or a proxy that authenticates every request and that
  nobody can get around. `RequireHost(...)` matches the `Host` header, which the client chooses.
- **It writes what comes from a room as text, never as HTML.** Every response of its own
  endpoints has a content security policy that allows nothing from another site and no inline
  script, and `nosniff`; what your app's authentication, authorization and routing answer before
  a request reaches them does not. The API answers only `GET`, and every answer of it is marked
  `no-store`.
- **The silos answer any Orleans client of the cluster.** Each silo has an internal grain that
  answers the dashboard's questions, and any client of the cluster can call it, as it can call a
  room. That is the trust Orleans already asks for: only your own hosts may reach the silos' ports.

The dashboard's limits:

| Limit | Value |
|---|---|
| Questions asked of the cluster at once, by one host | 100; another is answered `503` without being asked |
| How long a host keeps an answer, shared by every viewer | 1 s |
| How long a silo is waited for, from when it is asked | 3 s; a question can take about 6 s |
| Rooms in a list | 100 by default, 500 at most, from each silo and in all |
| Problems in a list | 50 by default, 200 at most |
| A text in a list | 256 characters |
| A search of the list | 256 characters, the longest player id; a longer one matches nothing |
| Problems a silo keeps | the latest 1,000, at most 10 of one room |
| A problem | 4,000 characters; its message 500 |
| How long a look waits for the room's turn | 2 s; then the summary alone |
| A room's state in a look | 256 KB; after a state over it, not serialized again for 1 minute |
| Members and deadlines in a look | the first 500 members and the 100 deadlines due first, 256 KB of text together |
| A look waiting in one room | 1, shared by everyone who asks meanwhile |

## Rules services

A [rules room](rules-services.md) (`GrainWire.Rules`) sends its whole state and every player's input to an HTTP
service, and stores and sends what the service answers. So whoever can send the service requests can ask it to
decide for any room, and whoever can answer in its place decides for the room.

- **Sign the requests.** With `RulesOptions.SigningSecret` (at least 32 characters) every request carries
  `GrainWire-Timestamp` and `GrainWire-Signature`, an HMAC-SHA256 over the timestamp and the body. The service
  checks it over the bytes it received, refuses a timestamp more than five minutes off, and answers anything else
  with `401` ([the signature](rules-protocol.md#7-the-signature)). The room type and the room id are in the body,
  so they are signed too. A silo that calls a service with no secret at an address that is not loopback logs a
  warning when it starts.
- **The answer is not signed.** TLS is what proves to the room that it talks to the service, and keeps the state
  private on the way: use `https` for a service on another machine. For mutual TLS or a bearer token, set your own
  handler with `RulesOptions.HandlerFactory`.
- **Keep the secret out of committed files.** Read it from a secret store or the environment, on both sides. To
  change it, make the service accept the old and the new one, change the room's, then drop the old one.
- **The service is the authority for the rules.** The room declares no commands, so every command a member sends
  reaches the service with no role check: the service decides who may send what, from `input.role`. The room still
  checks membership and room identity, as for any room.
- **The room checks every decision whole** before it applies any of it: bytes that are not UTF-8, a field or an
  effect it does not know, a field given twice, a state that is missing or over its limit, a deadline name of its own
  (`$...`) or a time without an offset fails the call and undoes the operation.

Set per room type on `AddRules(roomType, rules => ...)`:

| Option | Default | When it is exceeded |
|---|---|---|
| `Timeout` | 3 s | The call fails and the operation is undone. It covers the whole exchange: the wait for a free connection, connecting, sending and reading the answer. |
| `MaxConcurrentCalls` | 16 | Calls wait for a connection, holding no buffer. It is also the most connections the room type opens to the service, per silo. |
| `MaxWaitingCalls` | 1,000 | The call fails at once, and its operation is undone. |
| `MaxStateBytes` | 256 KiB | The decision is refused and its operation undone, so the stored state never passes it. A state stored before the limit was lowered is still sent, with a warning once per activation. |
| `MaxDecisionBytes` | 1 MiB | The room stops reading, drops the connection, and undoes the operation. A larger `Content-Length` is refused before the body is read. |

Each must be at least 1, and `Timeout` positive; a silo with an invalid value does not start. The answer to a
failed status is read up to 1,024 bytes, for the log. A client payload passed to the service is bounded by the
gateway's `MaxPayloadBytes`, and is refused without a call when it is not JSON in valid UTF-8. Departures waiting
for a service that fails keep their place in the room, so they and the members together are never more than
`RoomOptions.MaxMembers`: a new player who would be one more is turned away (`join-rejected`). An in-memory room with
no member is kept until its departures are delivered, so while a service is down such rooms stay in memory.

## Logs

Whoever can read the logs, or a service they are sent to, should not learn the ids of private rooms from them. So
GrainWire's log lines name a room by its type and a value that stands for its id, not by the id:

```
A call to room chess/#3f9a1c0e7b2d4a65 failed.
Room chess/#3f9a1c0e7b2d4a65 could not save; the operation was rolled back.
```

Every line of one room has the same value, on every silo and gateway, so its lines can still be found together, and
in a structured log they are the properties `RoomType` and `Room` of every line, the gateway's and the room's alike.
A `#` cannot be part of a room id, so a value is never mistaken for one.

- **The value** is the first 8 bytes of HMAC-SHA256 over the UTF-8 text `type/id`, keyed with the log key, in
  lowercase hex after a `#`.
- **The key** is `GrainWireLogOptions.IdKey`, at least 32 random bytes, the same on every silo and gateway. Without
  one, it is SHA-256 of `GrainWire log ids/` followed by the cluster's `ServiceId`, which every server of the cluster
  already has, so the values match with nothing to set up. That key is not secret: Orleans writes the `ServiceId` in
  its own lines. Whoever knows it can work out the value of an id they guess. So the default hides ids that cannot
  be guessed, such as the 128 random bits recommended above, and nothing else. When ids can be guessed, or are
  personal (a user channel's id is its player's id, `$user/<player id>`), set a secret key. A server with another
  key, or none where the others have one, writes other values for the same room.
- **To write ids as they are,** set `GrainWireLogOptions.RawIds`, where the logs are as private as the rooms, such
  as on a developer's machine, or for a while to look into one room. It is off by default, also in `Development`.

```csharp
// Every GrainWire part of the app reads it: silo, gateway, Orleans client and dashboard.
builder.Services.Configure<GrainWireLogOptions>(builder.Configuration.GetSection("GrainWire:Logging"));
```

```json
{ "GrainWire": { "Logging": { "IdKey": "<from your secret store: openssl rand -base64 32>", "RawIds": false } } }
```

A key shorter than 32 bytes stops the host when it starts.

**To find the lines of one room** you know, open it on the [dashboard](dashboard.md#one-room), which shows
"logged as chess/#…" for it, or work the value out. Take the key one of two ways, then the value.

With an `IdKey`, the key is its bytes, in hex:

```sh
key=$(printf '%s' "$ID_KEY_BASE64" | base64 -d | od -An -tx1 | tr -d ' \n')
printf '%s' "chess/$ROOM_ID" | openssl dgst -sha256 -mac HMAC -macopt hexkey:$key -r | cut -c1-16
```

Without one, the key comes from the `ServiceId`:

```sh
key=$(printf '%s' "GrainWire log ids/$SERVICE_ID" | openssl dgst -sha256 -r | cut -c1-64)
printf '%s' "chess/$ROOM_ID" | openssl dgst -sha256 -mac HMAC -macopt hexkey:$key -r | cut -c1-16
```

Put a `#` in front of the 16 characters it prints. For the room `chess/0123456789abcdef0123456789abcdef`, the
`IdKey` of the bytes 0 to 31 (`AAECAwQFBgcICQoLDA0ODxAREhMUFRYXGBkaGxwdHh8=`) gives `#271bbc039c4c0d20`, and the
`ServiceId` `dev` with no `IdKey` gives `#08bf736b9d5b9398`.

**An exception logged with a line about a room** goes through the same rule. The line logs a stand-in exception
in its place, of the type `GrainWire.Internal.RedactedException`. Its message, stack trace and text (`ToString()`,
which starts with the original's type name and holds its inner exceptions) are the original's with the room's id
replaced by the value, and nothing else of the original is carried: not its `Data`, its inner exceptions as
objects, or any property of its own, since a logger or the service your logs go to may write any of them. The
original's type name is in its `OriginalType`. Where the room's id has at least 8 characters, it is replaced
wherever it appears; a shorter one only where it follows its type (`chess/7`), unless more of an id follows it
(`chess/7` is not replaced in `chess/70`), since replacing a 3-character id on its own would change numbers and
words in the text. Orleans puts the grain id, `gw-room-<type>/<id>`, in the text of the exceptions of a call that
timed out or could not reach the room, and a storage provider may put it in the text or the `Data` of the
exceptions of a failed save, so this matters for the gateway's lines and the room's. With `RawIds` on, the
original is logged.

**What GrainWire does not hide:**

- **Orleans' own lines.** Orleans names the grain id, `gw-room-<type>/<id>`, in lines of its own, and logs with
  them the exception as it was: at `Error` for a failed save ("Error from storage provider … for grain …", in the
  category named after the storage provider's type, such as `Orleans.Storage.AdoNetGrainStorage`), at `Error` or
  `Warning` for a room that failed to activate, a call that timed out and a message that was dropped or rejected,
  and at `Debug` and `Trace` in every message. Raising a level does not drop these lines and keep the rest: to drop them, the
  categories `Orleans` and those of your storage providers (in `Logging:LogLevel`) need `Critical` or `None`, and
  then their errors are gone too, such as why a save failed. So we recommend keeping those levels and removing the
  ids where your logs are collected: in the collector or the service your logs go to, replace what matches
  `gw-room-[^/\s]+/[^\s,"'\]]+` in the message and in the exception's text, or drop those lines.
- **Client ids.** GrainWire's lines name connections by their client id, as they are, and so does
  [MqttWire](https://github.com/mo-esmp/mqttwire), the MQTT server under the gateway, in its own lines. A client id is
  not a secret (see [What GrainWire enforces](#what-grainwire-enforces)), and the same id in both libraries' lines
  lets you follow one connection. The clients make a random one unless the app sets it; do not put anything
  private in one.
- **Names your code chooses.** Command names, event types and deadline names are written as they are, and so is
  an exception's text that holds something private other than the room's id, or a room id shorter than 8
  characters that does not follow its type.
  A line that names no room, such as a failed request of a connection, logs its exception unchanged.
- **The dashboard** shows room ids, and the problems it keeps hold exceptions as they were. It is behind
  authorization (see [The dashboard](#the-dashboard)).
- **Your app's own lines.** `GrainWireLogOptions` changes only GrainWire's; a room's own `ILogger` lines write
  what the room gives them.

## Limits

Set on `AddGrainWireGateway(options => ...)`. The defaults suit small games and chat; they held
up in the [benchmarks](benchmarks.md).

| Option | Default | When it is exceeded |
|---|---|---|
| `MaxPayloadBytes` | 64 KB | The publish is refused. A packet of more than 16 times the limit closes the connection. On a connection in MessagePack the limit also holds for the JSON that the room gets: a command or join data that is larger once converted is rejected (`bad-payload`). |
| `MaxConnectionsPerPlayer` | 5 | The new connection is refused. A connection that reconnects with a client id its player still has open takes that connection's place and needs no second slot. |
| `MaxConnections` | none | The gateway holds this many connections, for all players together. A new client is refused with `0x97` (quota exceeded), after it has been authenticated, so the refusal tells a client that has not signed in nothing. A connection that reconnects with a client id the gateway still holds takes that connection's place and is never refused for it. A client refused when it reconnects tries again with its back-off; a refused first connect is not tried again (see below). |
| `MaxRoomsPerConnection` | 20 | The join is rejected (`too-many-rooms`). The user channel is not counted. |
| `CommandsPerSecond` / `CommandBurst` | 20 / 40 | The command is rejected (`rate-limited`). |
| `MaxPendingRequests` | 32 | The request is rejected (`too-many-requests`). |
| `MaxOutgoingQueue` | 1000 messages | The slow connection is disconnected. It reconnects and gets a snapshot. Only messages that are waiting count: a connection that reads what it is sent is not affected by a burst. |
| `MaxOutgoingBytes` | 1 MiB | The same, in bytes. It is a hard bound: a single message larger than this is never sent, the connection it was meant for is closed, and an error is logged with the room and the size. The bytes are those of the connection's own format, so a message can be too large for a client in JSON and not for one in MessagePack, or the reverse. |
| `MaxTotalOutgoingBytes` | none | The bytes waiting for all connections of the gateway together; at least `MaxOutgoingBytes`. The connection with the most waiting is disconnected with `0x97`, and the next, until the message fits. Each reconnects and gets a snapshot. Only a connection with nothing waiting is never disconnected for it. It is a budget for queues, not for the process (see below). |
| `MaxQoS` | 2 | A client that publishes above it is disconnected. An inbox subscribed above it is granted this level. |
| `RoomCreationsPerMinute` | 10 per player | Creation is rejected (`rate-limited`). Joining existing rooms still works. The user channel is not counted: there is one per player, and a client can create only its own. |
| `UserChannels` | off | Not a limit: whether clients get a user channel. Off, a join of `$user/me` is answered `unknown-room-type`. |
| `MessagePack` | off | Not a limit: whether a client that asks for MessagePack gets it. Off, it gets JSON. See [The payload format](rooms.md#the-payload-format). |
| `ExpirySpread` | 5 s | Not a limit: how long after its `expiresAt` a connection may stay open, from zero to 5 minutes. The connection is closed with `0xA0` at a random moment in that span (see [Authentication](#authentication)). |
| `RoomOptions.MaxMembers` | 1000 | The join is rejected (`room-full`). |

These limits are per gateway process. A player connected to several gateways gets the allowance
on each. If you need a hard global limit, enforce it in `OnCreate` or `OnJoin`. For a limit on a
command by room and player, use the room's
[step around every command](rooms.md#a-step-around-every-command): the gateway's limits are per
connection.

**Choosing `MaxOutgoingBytes`.** A room whose snapshot outgrows it fails visibly: every client
that joins is disconnected, and the log says which room and how large. Set it to about four times
the largest snapshot your app expects, so that a snapshot and the events behind it fit together.

**MessagePack in the .NET client.** The client converts what it receives to JSON, which can be about
six times as long as the MessagePack it came from. A message whose JSON would be larger than 8 times
`MaxIncomingMessageBytes` is dropped, so what a server can make the client hold stays in proportion
to the packets it accepts.

### What a server can make a client keep

A client trusts its server, but a fault there, or a room that grew too large, must not fill the memory of
the app. In every client one option, `MaxIncomingMessageBytes` (1 MiB unless told otherwise, and
spelled the way of each language), sets these limits:

| What | Limit | Past it |
|---|---|---|
| One message | the option | The connection ends, and the client reconnects. The server is told the limit when the client connects, and the gateway sends nothing larger. |
| Events of a room that wait for a missing one | 16 times the option, and 2,000 events | The oldest is dropped. The snapshot the client asks for makes up for it. |
| Handler calls that wait for a slow app (updates in Rust; TypeScript and Dart have no such queue) | messages of 16 times the option, and 1,000 calls | The room skips ahead and goes on from a fresh snapshot. |
| Members of a room | as many as a snapshot of the option's size could list | A member who joins is left out of the list until a snapshot names them. The presence handlers are called all the same. |

- The .NET, Go, Python and Rust clients end the connection when the length of too large a packet has
  arrived. In the TypeScript, Dart and Kotlin clients, the library or the browser reads a whole WebSocket
  message before the client can look at it. The Swift client ends the connection at the length of too
  large a WebSocket frame, but its library has no limit for a packet that is split over many frames. The
  gateway splits every message above 16 KiB, and sends none that is larger than the client accepts.
- The Swift client leaves a message out when messages of 16 times the option wait for it already. The
  ordering rules and the retries make up for that, as for one that the network lost.
- A member's id and role count by their length as the language gives it: UTF-8 bytes in Go, Rust and
  Swift, characters in the others. It differs only for ids that are not ASCII.
- What the app keeps itself, and the memory a message takes beside its bytes once it is read, come on
  top.

What waits the other way, for a slow network, is limited by count: 1,000 of the app's messages, and as
many again of the client's own. Past that, a command fails and the app is told that nothing was sent. In
.NET the limit is the send queue of the MQTT library.

### Slow connections

**A connection that stops reading** is disconnected when the count or the bytes are passed, or
when one write of at most 64 KB has not completed after 15 seconds. It never delays the other
members of its rooms.

**Memory for slow connections.** Without `MaxTotalOutgoingBytes`, what slow connections can make
the gateway hold grows with their number: up to `MaxOutgoingBytes` each, so 10,000 connections
that stop reading can hold about 10 GB at the default.

`MaxTotalOutgoingBytes` is a budget for the queues, not for the process. Two things are outside it:

* The message being written to each connection, which can be up to `MaxOutgoingBytes`.
* The events the gateway holds for a connection while it joins a room, until its snapshot has
  gone out: up to a quarter of `MaxOutgoingBytes`.
* The replies the gateway holds for a connection that a room has just answered as out of it, for
  at most 1 s, so that the room's own close notice, with its reason, goes out first: up to 32
  short error replies for each room, a few kilobytes.

So leave room beyond it of up to 1¼ × `MaxOutgoingBytes` for each connection, and bound the
connections with `MaxConnections`. At the defaults, 1,000 connections that are each joining a
room can hold 250 MiB of held events alone.

Only a connection with nothing waiting is never disconnected for the total. A client that reads
promptly can still have events waiting behind a snapshot that is being written to it, and when a
burst fills the total, the connection with the most waiting is disconnected, reading or not. Size
the total above what your bursts queue across connections at once. Otherwise readers reconnect,
and each takes a snapshot, which adds to the load that filled it.

**Connections in total.** `MaxConnections` bounds the connections the gateway has admitted.
Connections that are still authenticating are not counted: Kestrel's
`Limits.MaxConcurrentUpgradedConnections` bounds how many WebSockets a process accepts.

A client that has been connected and is refused for it when it reconnects tries again with its
back-off. A refused first connect is not tried again:

* `GrainWireClient.ConnectAsync` throws a `ConnectException` whose `ReasonCode` is `0x97`.
* `connect` in `@grainwire/client` rejects with a `ConnectError` whose `reasonCode` is `0x97`.

An app that wants to wait for room schedules its own retry, with a back-off.

**How fast clients connect** is left to ASP.NET Core's rate limiter. `MapGrainWire` hands the
gateway's endpoint to a callback for it, and for CORS or an authorization policy:

```csharp
builder.Services.AddRateLimiter(limiter =>
{
    limiter.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    limiter.AddFixedWindowLimiter("mqtt-connects", window =>
    {
        window.PermitLimit = 100;
        window.Window = TimeSpan.FromSeconds(1);
    });
});

app.UseRateLimiter();
app.MapGrainWire(endpoint => endpoint.RequireRateLimiting("mqtt-connects"));
```

A WebSocket request over the limit is answered with HTTP 429 before MQTT is spoken (the rate
limiter's default is 503). The clients see it as a connection that failed: a first connect
throws or rejects, and a reconnect tries again with its back-off.

The options are checked when the gateway is mapped and when the host starts. A gateway with an
invalid value does not start.

### Remembered commands

A room remembers the outcome of its recent commands, so that a retry does not run twice. What it
holds is bounded whatever the command rate and the number of members. Command ids sent by server
code (`IRoomCommands.SendAsync`) are remembered in the same place and within the same limits, under
the server's own player id. Two limits are set per room
type, on `RoomOptions`:

| Option | Default | When it is exceeded |
|---|---|---|
| `DedupCapacity` | 16,384 command ids | The oldest stored block of ids is deleted once the newer ones hold this many ids without it, and a retry of one of its ids runs again. So the room keeps at least the newest `DedupCapacity` ids, however long the player keys are. Whatever the blocks hold, it indexes at most `DedupCapacity` / 32 of them. |
| `DedupWindow` | 10 min | A stored block whose newest id is older than this is deleted. |

The handlers' results are kept apart from the ids, up to 2 MiB in a room (128 chunks), and none
larger than 16 KiB. A retry of a command whose result is no longer kept gets
`unavailable`, and the command does not run again. None of these limits is an option.

A persistent room saves the newest block of ids, up to 128 ids or 16 KiB of ids and player keys,
and the newest chunk of results, up to 21,851 bytes as stored, with its record on every commit.
A result is counted as stored: its base64 with the quotes and separator around it, so the chunk
holds one result of 16 KiB, or about 3,100 results of one byte. Each is sealed before the entry
that would take it past its limit, and stored once as a state of its own. So however many commands
and members a room has, what it writes for them on each commit stays under about 75 KB: about
21 KB for the block of ids, 21 KB for the chunk of results, and the two indexes, of at most
`DedupCapacity` / 32 blocks of ids (512 by default) and 128 chunks. With ids of 32 characters and
short player keys, the block of ids and its index take about 9 KiB. When a block or chunk cannot be
stored, its entries stay in the record and the next commit tries again; once the record would hold
more than four blocks' worth (512 ids or 64 KiB of ids and keys) or four chunks' worth of results,
commands fail with `not-committed` until storage takes them again.

When a stored block of ids cannot be read, a command that needs it gets `unavailable` and does not
run; the room then waits 1 s before it reads again, doubling up to 30 s, so a store that is down
sees a bounded number of reads. A block that storage has lost, or that is not the one the room
stored, is logged as an error, and every command gets `unavailable` until the block ages out of
`DedupWindow`: any id could have been in it. A lost chunk of results answers `unavailable` to the
retries of its results only.

Blocks and chunks that leave are deleted, at most 16 delete calls per commit, shared by the blocks
of ids and the chunks of results: the ones that left first, then those to try again, half to each
kind and what one does not use to the other. A delete that fails
is tried again later; at most 16 wait, and past that the oldest is logged as an error and left in
storage, where nothing reads it. The same holds for the blocks of kept events.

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

The user channel keeps less by default: 100 notices, 64 KiB of payload, for 7 days. Change it with
`ConfigureUserChannels`. Without a storage provider for it, a kept notice for a user who is not a
member (nobody has been connected within the grace period) is dropped, so the channel of a player
who never comes back holds nothing.

These bounds are fixed:

| Bound | Value | At the bound |
|---|---|---|
| Events in one catch-up or one page | 100 | A catch-up carries the newest ones, and the snapshot says there is a gap (`HistoryGap` / `historyGap`). A page ends there and says that older events may still be read (`More` / `more`). |
| Payload bytes in one catch-up or one page | 32 KiB, and always at least one event | The same. |
| Stored blocks read for one request | 4 | The same. |
| `limit` of a page request | 1 to 100, 50 when left out | The clients throw before anything is sent. The gateway rejects such a request from another client (`bad-payload`). |
| Events a gateway takes for one join in all, from asking the room until the join's snapshot, its reply and the held events are sent | A quarter of `MaxOutgoingQueue` (250 messages) and a quarter of `MaxOutgoingBytes` (256 KiB) | The event that does not fit and every later one of that join are dropped, without a copy being made for that member. The client gets the earlier ones, sees the gap in the sequence numbers and catches up with a sync. That goes for an event larger than `MaxOutgoingBytes` too: during a join it is dropped, and the connection stays open. A connection has one join at a time. The same happens to held events that, sent together with the join's snapshot and reply, would pass `MaxOutgoingQueue` or `MaxOutgoingBytes`: they are dropped, where sending them could disconnect a client that has not read its snapshot yet. |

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
