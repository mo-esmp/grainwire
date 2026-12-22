# Rules services

A rules room is a room whose rules run as an HTTP service, in any language. The room grain keeps everything
GrainWire does: one operation at a time, commit then publish, storage, recovery, presence. The service only
decides: for every hook and command it gets the room's state and what happened, and answers with the new state
and what to send.

This page is about setting up a rules room and running its service. [The rules protocol](rules-protocol.md) is the
contract a service implements. The [chess sample](../samples/Chess/README.md#rules-in-python) has one in Python.

## When to use one

Use a rules room when the rules are better written outside .NET: a team that works in another language, rules
that already exist as a library elsewhere (the chess sample uses python-chess), or rules that change on their own
schedule.

What it costs:

* **One HTTP call per operation**, inside the room's turn. The room handles nothing else while it waits, so the
  service's answer time bounds how many operations a room can handle per second. That suits turn-based games and
  chat, not fast action games.
* **The state travels with every call**, as JSON, both ways. Keep it small: it is bounded at 256 KiB by default.
* **The room depends on the service.** While it is down, no command, join or deadline of a rules room succeeds.

A room written in C# (`RoomGrain<TState>`, see [Rooms](rooms.md)) has none of these costs.

## Set it up

Reference the package `GrainWire.Rules` from the silo project. A room class is one line:

```csharp
using GrainWire;
using GrainWire.Rules;

[RoomType("chess")]
public sealed class ChessRoom : RulesRoomGrain;
```

Register its service with `AddRules`, by room type:

```csharp
silo.AddGrainWire(gw => gw
    .ConfigureRoom("chess", room => room.StorageProvider = "chess")
    .AddRules("chess", rules =>
    {
        rules.Url = new Uri("https://rules.internal/chess/decide");
        rules.SigningSecret = builder.Configuration["Rules:Secret"];
    }));
```

`Url` is the full address the room posts to; no path is added. Calling `AddRules` again for the same room type
adds to its options. The other room options (`GracePeriod`, `MaxMembers`, `StorageProvider`) are set with
`ConfigureRoom` as for any room.

### When the silo starts

Once `AddRules` has been called, the silo checks every rules room class and every rules service when it starts,
and does not start if one is wrong. The exception says all that is wrong, one line each:

* `ChessRoom is a rules room of the room type 'chess', which has no rules service: add one with AddRules("chess", ...) in AddGrainWire.`
* `The rules service of room type 'chess' has no Url: set RulesOptions.Url in AddRules.`
* `The rules service of room type 'chess' has the Url '...', which is not an absolute http or https address.`
* `The rules service of room type 'chess' has a SigningSecret of 20 characters; it needs at least 32.`
* `The rules service of room type 'chess' has a Timeout of ...; it must be positive and finite.`
* `The rules service of room type 'chess' has MaxConcurrentCalls = 0; it must be at least 1.` (the same for the
  other limits)

A silo with a rules room class and no `AddRules` call at all has no such check. The room then fails when it is
first activated, with `The room type 'chess' is a rules room, but it has no rules service: add one with AddRules("chess", ...) in AddGrainWire.`

A service with no `SigningSecret` at an address that is not on this machine is logged as a warning at startup:
anyone who can reach it can send it requests.

## Options

`RulesOptions`, one set per room type:

| Option | Default | What it does, and what happens at the bound |
|---|---|---|
| `Url` | required | The full address the room posts every request to. Absolute, `http` or `https`. |
| `SigningSecret` | none | Signs every request (HMAC-SHA256, see [the signature](rules-protocol.md#7-the-signature)). At least 32 characters. None, and a `Url` that is not loopback: a warning at startup. |
| `Timeout` | 3 s | How long one call may take, all of it: the wait for a free connection, connecting, sending, and reading the whole answer. Past it the call fails and the operation is undone. |
| `MaxConcurrentCalls` | 16 | Calls of the room type on the wire at once, and so connections to the service. Further calls wait for one, holding no buffer. |
| `MaxWaitingCalls` | 1,000 | Calls that may wait for a connection. One more fails at once, and its operation is undone. |
| `MaxStateBytes` | 256 KiB | The largest `state` a decision may carry, in bytes of UTF-8 JSON. A decision with a larger one fails, so the stored state never exceeds it. A state stored before the limit was lowered is still sent, with one warning per activation, so that the service can shrink it. |
| `MaxDecisionBytes` | 1 MiB | The largest answer read. Past it, or with a larger `Content-Length`, the room stops reading, drops the connection, and the call fails. It bounds all a decision can store: state, views and effects. |
| `SendMembers` | `false` | Sends the whole roster with every request. Off by default: it grows with every spectator, and the sender's role, which rules usually need, comes with each input anyway. |
| `HandlerFactory` | none | Makes the `HttpMessageHandler` the room type's calls go through, in place of its own (see [Your own handler](#your-own-handler)). |

The defaults are also public constants: `RulesOptions.DefaultTimeout`, `DefaultMaxConcurrentCalls`,
`DefaultMaxWaitingCalls`, `DefaultMaxStateBytes`, `DefaultMaxDecisionBytes` and `MinSigningSecretLength`.

All rooms of a type share one client, and so its connections and limits. The options are read once, when the
first room of the type needs them; a change later is not seen until the silo restarts.

## Two base classes

| Class | What the service is told |
|---|---|
| `RulesRoomGrain` | `create`, `join`, `rejoin`, `command`, `deadline`, `left`. |
| `PresenceRulesRoomGrain` | The same, and `presence`: a member went online or started reconnecting. |

Presence is a class of its own, not an option, because GrainWire runs a room's presence hook, with a copy of the
state and a save, only for a room class that overrides it. A room that does not need presence keeps that fast
path: a dropped connection costs it no call. Derive from `PresenceRulesRoomGrain` only when the rules react to
presence, for example to pause a clock while a player reconnects.

The hooks of both classes are sealed: the service decides them all.

## Hidden information

A decision's `views` say what each player sees in a snapshot: one view per player id, and `*` for everyone else.
In a card game:

```json
{
  "state": { "deck": ["..."], "hands": { "alice": ["7H", "KS"], "bob": ["2C", "QD"] }, "pile": ["9H"] },
  "views": {
    "alice": { "hand": ["7H", "KS"], "pile": ["9H"], "cardsLeft": { "bob": 2 } },
    "bob": { "hand": ["2C", "QD"], "pile": ["9H"], "cardsLeft": { "alice": 2 } },
    "*": { "pile": ["9H"], "cardsLeft": { "alice": 2, "bob": 2 } }
  }
}
```

A game with nothing to hide sends `"stateIsPublicView": true` and `"views": {}`: the state is everyone's view,
sent and stored once. `views`, `stateIsPublicView` and `clockField` are one set: a decision that has any of them
replaces all three, and one that has none keeps the previous set. Events are private when the service sends them
with `sendTo`.

Snapshots are built from the views of the last decision; the service is not called for them. A view can carry
the time it was sent: with `"clockField": "serverNow"`, the room sets the view's top-level field `serverNow` to
its clock in each snapshot.

## Deadlines

The service sets deadlines with a `schedule` effect and gets an input `deadline` when one is due. They are the
room's deadlines: in a room with storage they survive a restart, and a deadline whose call fails is tried again
after 1 s, then after waits that double up to a minute. A rejection of a `deadline` changes nothing and ends it.
Names that start with `$` are the room's own.

## Departures

When a member's grace period runs out, GrainWire removes them even if the hook fails. So the room does not call
the service from that hook: it records the departure and delivers it with a deadline of its own (`$departures`),
which is due at once. The deadline delivers the oldest departure, one per operation, and is tried again until the
service has answered, so no departure is lost to a failed call, and a failure undoes only its own departure.
Departures waiting to be delivered are stored with the room. An in-memory room with no member, which would
otherwise end at once, stays with its state until they are delivered, and then ends. While the service keeps
failing them it stays, and tries again at least once a minute. A room that is closed (the effect `close`) is gone
at once, and departures still waiting go with it.

A player whose own departure is still waiting cannot join again until it is delivered: the service must hear that
they left before it hears that they are back, or it would take the player who has just joined for gone. Their join
is turned away without a call, with `join-rejected` and the reason "Your departure from the room is still being
delivered. Try again in a moment." With a healthy service that is a matter of milliseconds.

A departure keeps its place in the room until it is delivered: members and waiting departures together are never
more than `MaxMembers`, so `MaxMembers` bounds the departures too. A new player who would be one more is turned away
without a call, with `join-rejected` and the reason "The room is full while a departure is still being delivered." A
member who comes back is not affected.

## When the service fails

A call fails when the service cannot be reached, answers with a status other than `2xx`, is slower than
`Timeout`, has too many calls waiting, sends an answer over `MaxDecisionBytes`, or sends a decision that is not
valid. The operation is undone: the state stays as it was and nothing is sent.

What players see: a command, a creation or a join gets the error `handler-error` ("The room could not process
this request."). A deadline or a departure is tried again later. A presence change happens all the same.

What operators see: the room logs the failure at the error level with a `RulesServiceException`, as it logs any
failed hook or command, and the [dashboard](dashboard.md) lists it among the room's problems. Its message says what
went wrong:

| Message | Cause |
|---|---|
| `The rules service of room type 'chess' did not answer within 3 s (RulesOptions.Timeout).` | Too slow, or every connection was busy for the whole `Timeout`. |
| `The rules service of room type 'chess' could not be reached at <url>: <why>` | Connection refused, DNS, TLS, a connection that broke. |
| `The rules service of room type 'chess' answered 500 Internal Server Error: <body>` | A status other than `2xx`, with up to 1,024 bytes of its body. `401` is what a service answers to a request it finds unsigned or wrongly signed. |
| `The rules service of room type 'chess' has 1000 calls waiting already (RulesOptions.MaxWaitingCalls).` | More calls than the service can take. |
| `The rules service of room type 'chess' sent an answer of <n> bytes, over MaxDecisionBytes (1048576).` | The answer is too large. |
| `The rules service sent an answer that is not valid UTF-8.` | The body has a byte that is not UTF-8, for example text in another encoding. |
| `The rules service sent an answer that is not JSON: <why>` | The body is not JSON. |
| `The rules service sent an invalid decision: <why>.` | The decision breaks [the contract](rules-protocol.md#42-what-makes-a-decision-invalid): an unknown field, a field given twice, no state, a state over `MaxStateBytes`, an unknown effect, a reserved deadline name, a time without an offset. |

### Timeouts and the clients

A client waits `RequestTimeout` for a reply (15 s by default in both clients) and sends a request without a reply
again every `RetryInterval` (3 s). A retry of a command reaches the room under the same command id and does not run
the command twice. A client that has no reply after `RequestTimeout` reports the outcome as unknown
(`OutcomeUnknownException`, `OutcomeUnknownError`).

A command waits behind the operations before it in its room, and each of them can hold the room for up to
`Timeout`. So keep `Timeout` well below `RequestTimeout`, so that a player gets an answer, even an error, instead of
an unknown outcome. The default of 3 s leaves room for a few operations in a row.

## Your own handler

The room type's own handler is a `SocketsHttpHandler` with at most `MaxConcurrentCalls` connections, renewed every
2 minutes so that a change of DNS is picked up, closed after 15 s idle, and with no redirects and no cookies. Set
`HandlerFactory` for anything else: a client certificate, a proxy, or a handler from `IHttpClientFactory`.

```csharp
rules.HandlerFactory = _ => new SocketsHttpHandler
{
    MaxConnectionsPerServer = RulesOptions.DefaultMaxConcurrentCalls,
    PooledConnectionLifetime = TimeSpan.FromMinutes(2),
    SslOptions = { ClientCertificates = new X509CertificateCollection { certificate } },
};
```

```csharp
builder.Services.AddHttpClient("rules").AddHttpMessageHandler<MyTracingHandler>();
...
rules.HandlerFactory = services => services.GetRequiredService<IHttpMessageHandlerFactory>().CreateHandler("rules");
```

The factory is called once per room type, with the silo's services, and the handler is kept until the silo stops.
So a factory's own handler rotation does not apply: set `PooledConnectionLifetime` on its primary handler if the
service's address can change. `MaxConcurrentCalls` still bounds the calls, whatever the handler.

## Running the service

* **Run as many copies as you like.** A service keeps nothing between calls, so any copy can answer any call,
  and any one can be restarted. Connections are renewed every 2 minutes, so a new copy behind a load balancer
  gets its share.
* **Serve it over TLS** when it is not on the same machine, and **set a signing secret**. The answer is not
  signed: TLS is what proves to the room that it talks to the service. See [Security](security.md#rules-services).
* **Size the service for `MaxConcurrentCalls` per silo.** Each silo has its own client per room type, so a
  cluster of four silos makes up to 64 calls at once at the default.
* **Close idle connections after more than 15 s.** The room closes them at 15 s; a service that closes one first
  can make a call fail.

## Storage

A rules room stores what any room stores, with the state type `RulesRoomState`: the state and the views of the
last decision, and the departures not delivered yet. Give the room type a storage provider with
`ConfigureRoom(..., room => room.StorageProvider = "...")` to keep them across restarts.

`RulesRoomState` has public properties of plain types, and holds the views as a list and not under their player
ids, so that no player id is ever a property name in storage. So any storage serializer can write and read it: Orleans' own
binary one, Newtonsoft.Json (what Orleans' storage providers use unless told otherwise) and System.Text.Json. In JSON
storage the state and each view appear as base64, a third larger than the JSON they hold. It is the room's own
data: do not change it.

Keep the default `RollbackMode.Copy`. The state is never changed in place, so the copy before each operation is the
same object and costs nothing. With `RollbackMode.None`, a room with storage reloads its state from storage after
every failed call.

## The dashboard

The [dashboard](dashboard.md) shows a rules room's state and views as JSON, whether the state is the public view,
the clock field, and the departures not delivered yet. It shows all of it, every player's view included. A room
class that must hide part of it overrides `GetInspectedState()`, as any room can.

## The serializer

Event data and command replies go through the room's serializer as raw JSON values. The default serializer, and
`gw.UseJson(options)`, are built on System.Text.Json and write them as they are. A serializer of your own
(`gw.UseSerializer(...)`) must be built on System.Text.Json too.

A rules service always gets JSON and answers in JSON, whether the room's clients are in JSON or in
[MessagePack](rooms.md#the-payload-format): the gateway converts what they send before the room sees it.

## The name `Rules`

Once the package is referenced, the namespace `GrainWire.Rules` hides a type named `Rules` that code inside a
`GrainWire.*` namespace imports with a `using` directive: in `namespace GrainWire.Tests;`, `Rules` then means the
namespace, not `MyApp.Data.Rules`. A `using` alias inside the namespace fixes it:

```csharp
namespace GrainWire.Tests;

using Rules = MyApp.Data.Rules;
```

## What is not there

* **Commands from server code** (`IRoomCommands`, see [Commands from the server](rooms.md#commands-from-the-server))
  never reach `OnCommand`, so the service is not told about them. A rules room class can still have handlers of
  its own: add `[OnMessage("close", From = CommandSenders.Server)]` to a method of it, which can send, set roles,
  kick and close the room. It must not change `State`, which holds what the service decided.
* **No retry in the room.** A failed call undoes the operation; the player, a deadline or a departure tries again.
* No meter of the calls, no partial states or patches, and no HTTP/2 by default.
