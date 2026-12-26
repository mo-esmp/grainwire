# API reference

Every API you use to build on GrainWire, with what each one is for.

- [The room API](#the-room-api): what a room class on the server can declare, read, override and
  call. This is `RoomGrain<TState>`.
- [The client API](#the-client-api): what the .NET client (`GrainWire.Client`) and the TypeScript
  client (`@grainwire/client`) offer. The two have the same shape, so they are listed side by side.
- [Room contracts](#room-contracts): the attributes that declare a room's commands and events once
  (`GrainWire.Contracts`), and what the build makes of them.
- [The dashboard](#the-dashboard): how a host adds the live page of the active rooms
  (`GrainWire.Dashboard`).
- [Rules rooms](#rules-rooms): a room whose rules run as an HTTP service in any language
  (`GrainWire.Rules`).

The examples come from the [chess sample](../samples/Chess/README.md):
[`ChessGameGrain.cs`](../samples/Chess/Chess.Server/Game/ChessGameGrain.cs) on the server,
[`GameSession.cs`](../samples/Chess/Chess.BlazorClient/Game/GameSession.cs) for the .NET client and
[`main.ts`](../samples/Chess/Chess.WebClient/src/main.ts) for the TypeScript client.

This page says what exists. For how rooms behave (the commit steps, presence, saving), read
[Rooms](rooms.md).

## The room API

A room is a class that derives from `RoomGrain<TState>`. It lives in the `GrainWire` namespace, in
the `GrainWire.Abstractions` package, which `GrainWire.Server` brings in.

```csharp
[RoomType("chess")]
public class ChessGameGrain : RoomGrain<GameState>
{
    [OnMessage("move", Roles = "white,black")]
    public void Move(PlayerId player, MoveRequest request) { ... }

    protected override Task<JoinResult> OnJoin(JoinContext context) { ... }
}
```

A room class has four kinds of API:

| Kind | What it is | Examples |
|---|---|---|
| [Attributes](#attributes) | Declare the room type and its commands. | `[RoomType]`, `[OnMessage]` |
| [Properties](#properties) | Read the room's data. | `State`, `Members`, `Now` |
| [Hooks](#hooks) | Methods GrainWire calls. You override them. | `OnJoin`, `OnDeadline`, `AroundCommand`, `GetSnapshot`, `GetInspectedState` |
| [Actions](#actions) | Methods you call from a handler or a hook. | `Broadcast`, `Reject`, `Schedule` |

### Attributes

| Attribute | Purpose |
|---|---|
| `[RoomType("chess")]` | Names the room type. Clients use this name when they join. Required: a silo does not start if a room class has none. |
| `[OnMessage("move")]` | Marks a method as the handler of the command `move`. |
| `[OnMessage("move", Roles = "white,black")]` | The same, but only members with one of these roles may send it. Others get the code `forbidden`. |
| `[OnMessage("admin-close", From = CommandSenders.Server)]` | Who may send it: `CommandSenders.Members` (the default), `Server` (server code through `IRoomCommands`) or `Any`. A sender it does not allow gets the code `forbidden`. `Roles` applies to members only. See [Commands from the server](rooms.md#commands-from-the-server). |
| `[ImplementsContract(typeof(IChessRoom))]` | On a `partial` room: the build checks the room's type, handlers and events against the [contract](contracts.md), and writes a `Broadcast…` and a `Send…To` method for each of its events. A silo does not start if the room misses a command of the contract. |

Names of room types and commands may hold 1 to 128 characters from `A-Z`, `a-z`, `0-9`, `_`, `.`,
`~` and `-`. They are case-sensitive. A room may have only one handler per command name.

A command handler:

- may take a `PlayerId` as its first parameter (the sender), then at most one payload parameter;
- may return nothing, a value, a `Task` or a `Task<T>`; a returned value goes back to the client as
  the result of its request;
- may be public or private.

`TState` is a class with a parameterless constructor. Mark it `[GenerateSerializer]` and put an
`[Id(n)]` on each member, so GrainWire can copy and save it.

### Properties

| Property | Type | Purpose |
|---|---|---|
| `State` | `TState` | The room's state. Changes are kept only if the command commits. |
| `RoomId` | `string` | The id of this room, for example the game id. |
| `RoomType` | `string` | The name given to `[RoomType]`. |
| `Incarnation` | `string?` | The id of this creation of the room, new each time it is created at the same address; `null` in `OnCreate` and after the room is closed. Server code can pass it to `IRoomCommands.SendAsync` so that a command never reaches a later room. |
| `Now` | `DateTimeOffset` | The current UTC time. Use it in place of `DateTimeOffset.UtcNow`, so tests can control the clock. |
| `Members` | `IReadOnlyList<RoomMember>` | Everyone in the room, with role and presence. |
| `FindMember(player)` | `RoomMember?` | One member, or `null` if the player is not a member. |

A `RoomMember` has `Player` (a `PlayerId`), `Role` (or `null`), `Presence` (`Online`,
`Reconnecting` or `Left`) and `IsOnline`.

A `PlayerId` wraps the player's id; read it with `.Value`. It always comes from the authenticated
connection, never from a message, so a client cannot pretend to be someone else. A command sent by
server code has the sender `PlayerId.Server` (the value `$server`), for which `IsServer` is true; no
connection can have that id.

In the chess sample, `State` holds the position and the clocks, and `Now` stamps the start of each
turn.

### Hooks

GrainWire calls these at set moments. Override the ones you need; each has a default.

| Hook | Called when | Default | In the chess sample |
|---|---|---|---|
| `Task<CreateResult> OnCreate(CreateContext context)` | A client asks to create the room. | Allow | Reads the time control and sets both clocks. |
| `Task<JoinResult> OnJoin(JoinContext context)` | A new player asks to join. | Accept, no role | Gives out the white seat, then black, then spectator. |
| `Task<JoinResult> OnRejoin(JoinContext context)` | An existing member comes back. Use it for bans or revoked invites. The role is kept. | Accept | Not used. |
| `Task OnPresenceChanged(PlayerId player, PresenceStatus status)` | A member went online or started reconnecting. Other members are told without your help. | Nothing | Not used. |
| `Task OnPlayerLeft(PlayerId player, LeaveReason reason)` | A member's grace period ran out, just before they are removed. | Nothing | The absent player forfeits. |
| `Task OnDeadline(string name)` | A deadline set with `Schedule` is due. | Nothing | The flag falls: the player to move loses on time. |
| `Task<object?> OnCommand(string name, PlayerId player, RoomPayload data)` | A member sent a command that has no `[OnMessage]` handler. It runs like a handler, but no `Roles` check applies. See [Commands without a handler](rooms.md#commands-without-a-handler). | No such command (`unknown-command`) | Not used. A [rules room](rules-services.md) passes every command on to its service with it. |
| `Task<object?> AroundCommand(CommandContext command, Func<CommandContext, Task<object?>> next)` | A command is about to run, after the room's checks and de-duplication. It runs around the handler: call and await `next(command)` to run it, or `Reject`. See [A step around every command](rooms.md#a-step-around-every-command). | Runs the handler | Not used. |
| `object? GetSnapshot(PlayerId viewer)` | A player needs the current picture: after joining, reconnecting or catching up. Return only what this viewer may see. | The whole `State` | Returns a `GameView`, the same for every viewer. |
| `object? GetInspectedState()` | An operator looks into the room in the live room view. It runs in the room's turn, between operations, and must not change the state. Return `null` to show none. An exception is shown in place of the state and does not affect the room. See [Private state](rooms.md#private-state). | The whole `State`, private content included | Not overridden: the operator sees the whole game. |

`OnPlayerLeft` is not called for `Kick` or `RemoveMember`, so its `reason` is always
`LeaveReason.GraceExpired`.

The hooks receive and return these types:

| Type | Members | Purpose |
|---|---|---|
| `CreateContext` | `Creator`, `Claims`, `Options` | Who is creating the room, the claims of their connection, and the room settings they chose. |
| `CreateResult` | `Allow()`, `Deny(reason)` | Your answer from `OnCreate`. The reason is sent to the client. |
| `JoinContext` | `Player`, `Claims`, `Data`, `IsCreator` | Who is joining, their claims, the join data they sent, and whether this join created the room. |
| `JoinResult` | `Accept(role)`, `Reject(reason)` | Your answer from `OnJoin` and `OnRejoin`. The role is optional. |
| `CommandContext` | `Room`, `Name`, `Sender`, `Member`, `Data`, `CommandId`, `HasHandler`, `Broadcast(...)`, `SendTo(...)`, `Reject(reason, code)` | One command, as `AroundCommand` and an `IRoomCommandFilter` see it. `Member` is `null` for a command from the server. `Broadcast` and `SendTo` go into the command's outbox. Once the command is over, `Member`, `Broadcast` and `SendTo` throw `InvalidOperationException`. The command is not over while a `next` that a step called still runs: the room waits for it. |
| `IRoomCommandFilter` | `InvokeAsync(command, next)` | A step around every command of one room type or of all, registered with `AddCommandFilter`. One instance serves the silo, so it must be thread-safe. |
| `RoomPayload` | `IsEmpty`, `As<T>()`, `Raw` | Data the client sent with a create, a join, or a command to `OnCommand`. `As<T>()` reads it as your type, or returns `default` when it is empty; a payload it cannot read throws a `RoomRejectedException` with the code `bad-payload`, whose inner exception is the serializer's. `Raw` is the JSON exactly as sent (UTF-8), empty when there is none. |

```csharp
protected override Task<CreateResult> OnCreate(CreateContext context)
{
    int minutes = context.Options.As<CreateGameOptions>()?.Minutes ?? 10;
    ...
    return Task.FromResult(CreateResult.Allow());
}
```

### Actions

Call these from a command handler, a hook, or inside `ExecuteAsync`. Anywhere else they throw
`InvalidOperationException`.

Everything they do is held back until the command commits. If the handler calls `Reject` or throws,
the state is restored and nothing is sent.

| Method | Purpose | In the chess sample |
|---|---|---|
| `Broadcast(name, data, except, keep)` | Sends an event to every member. `data`, `except` and `keep` are optional; `except` leaves one member out, for example the sender. `keep: true` keeps the event in the room's history (default `false`). See [Keeping events](rooms.md#keeping-events). | `started`, `moved` and `finished` events. None is kept. |
| `SendTo(player, name, data, keep)` | Sends a private event to one member. `keep: true` keeps it in the room's history, where only that member can read it. | Not used. |
| `Reject(reason, code)` | Ends the command now. The sender gets the reason and the optional code; nobody else sees anything. | "It's not your turn", with the code `not-your-turn`. |
| `UnknownCommand(name)` | In `OnCommand`: ends the command as one the room does not have. The sender gets the same `unknown-command` error as for a command with no handler. | Not used. |
| `SetRole(player, role)` | Changes a member's role, or clears it with `null`. Everyone is told. | Not used. |
| `Kick(player, reason)` | Removes a member. Their client is told it was kicked, with the reason. | Not used. |
| `RemoveMember(player)` | Removes a member without calling it a kick, for example when they give up their seat. | Not used. |
| `CloseRoom(reason)` | Tells every member, then deletes the room. | Not used. |
| `Schedule(name, dueAt)` | Sets a named deadline at a point in time. Using the same name again moves it. `OnDeadline` runs when it is due. | |
| `Schedule(name, delay)` | The same, counted from `Now`. | Sets the `flag` deadline to the time left on the clock of the player to move. |
| `CancelSchedule(name)` | Removes a named deadline. Does nothing if there is none. | Stops the `flag` deadline when the game ends. |
| `ExecuteAsync(action)` | Runs your own code as one room operation. Use it in grain methods you add yourself, so they get the same copy, save, then send steps as a command. | Not used. |

Event names may not be empty or start with `$`.

`SetRole`, `Kick`, `RemoveMember` and the deadline calls take effect when the command commits, so
`Members` still shows the old picture inside the same handler.

### Exceptions

| Exception | Purpose |
|---|---|
| `RoomRejectedException` | What `Reject` throws. You can also throw it yourself from a helper method. `RoomPayload.As<T>()` throws it with the code `bad-payload` for a payload it cannot read. |
| `RoomUnknownCommandException` | What `UnknownCommand` and the default `OnCommand` throw. The client gets `unknown-command`. |
| `RoomNotCommittedException` | Thrown by `ExecuteAsync` when the change could not be saved and was undone. |

Any other exception from a handler undoes the command, and the client gets the code `handler-error`.

### Setup and options

| API | Purpose |
|---|---|
| `silo.AddGrainWire()` | Registers what room grains need in the Orleans silo, and `IRoomCommands`. |
| `client.AddGrainWireClient()` | For a host that is only an Orleans client (a standalone gateway, or an app that sends rooms commands): registers `IRoomCommands` and the default `IRoomSerializer`. |
| `gw.ConfigureRoom("chess", options => ...)` | Sets the options of one room type. |
| `gw.ConfigureAllRooms(options => ...)` | Sets options for every room type. A room type's own settings are applied after these. |
| `gw.ConfigureUserChannels(options => ...)` | Sets the options of the user channel (room type `$user`): its grace period, its history and the storage provider that keeps notices for users who are away. See [A channel for each user](rooms.md#a-channel-for-each-user). |
| `gw.AddCommandFilter<TFilter>()` | Adds an `IRoomCommandFilter` that runs around every command of every room type. It is registered as a singleton unless you registered `TFilter` yourself. Filters run in the order added. See [A step around every command](rooms.md#a-step-around-every-command). |
| `gw.AddCommandFilter<TFilter>("chess")` | The same, for one room type. |
| `gw.UseJson(jsonOptions)` | Uses your own `JsonSerializerOptions` for payloads. |
| `gw.UseSerializer(serializer)` | Replaces the payload serializer with your own `IRoomSerializer`. It must still produce JSON, also for clients in MessagePack: the gateway converts it. See [The payload format](rooms.md#the-payload-format). |
| `services.Configure<GrainWireLogOptions>(...)` | How GrainWire's log lines name rooms, read by the silo, the gateway, an Orleans client and the dashboard alike: by default by a value that stands for the id, keyed with `IdKey` (at least 32 bytes; without one, from the cluster's `ServiceId`); with `RawIds`, by the id. See [Logs](security.md#logs). |

```csharp
silo.AddGrainWire(gw => gw.ConfigureRoom("chess", room => room.GracePeriod = TimeSpan.FromSeconds(60)));
```

The options of a room type (`RoomOptions`):

| Option | Default | Purpose |
|---|---|---|
| `GracePeriod` | 30 s | How long a member may have no connection before they are removed. |
| `MaxMembers` | 1000 | The most members a room can hold. Further joins get the code `room-full`. |
| `StorageProvider` | none | Name of an Orleans grain storage provider. Without one the room lives in memory only. |
| `Rollback` | `Copy` | How a failed handler is undone. `None` skips the copy; use it only when state is large and every handler checks everything before it changes anything. |
| `LeaseTimeout` | 25 s | A gateway that has not been heard from for this long is treated as gone. |
| `LeaseCheckInterval` | 5 s | How often the room looks for gateways that are gone. |
| `DedupCapacity` | 16,384 | How many command ids the room remembers in all, so a retried command does not run twice: those younger than `DedupWindow`, the newest first, at least this many however long the player keys are. The room keeps the handlers' results apart, up to 2 MiB, and none over 16 KiB; a retry whose result is no longer kept gets `unavailable`. |
| `DedupWindow` | 10 min | How long a command id is remembered, up to `DedupCapacity`. An id can be remembered for longer, until the rest of its block ages out. |
| `History` | see below | How much of the events the room keeps stays readable (`RoomHistoryOptions`). |

The limits of a room type's kept events (`RoomOptions.History`, a `RoomHistoryOptions`). A room
type that keeps no event is not affected by them:

| Option | Default | Purpose |
|---|---|---|
| `MaxEvents` | 1,000 | The newest this many kept events can be read. The count is exact. |
| `MaxBytes` | 1 MiB | The payload bytes kept. When the total is above it, the oldest stored block of events goes, so up to one block (64 events or 16 KiB) more can be held. |
| `MaxAge` | none (`null`) | A kept event older than this cannot be read, and is deleted with its block. |

```csharp
silo.AddGrainWire(gw => gw.ConfigureRoom("chat", room => room.History.MaxEvents = 5000));
```

Setting `MaxEvents` or `MaxBytes` below 1, or `MaxAge` to zero or less, throws
`ArgumentOutOfRangeException`.

The gateway (`AddGrainWireGateway`, `MapGrainWire`) and sign-in (`IConnectionAuthenticator`) are
covered in [Hosting](hosting.md) and [Security](security.md); the gateway's options
(`GrainWireGatewayOptions`), `UserChannels` and `MessagePack` among them, are in
[Security](security.md#limits). An authenticator answers with
`AuthenticationResult.Success(player, claims, expiresAt)` or `AuthenticationResult.Fail(reason)`.
`expiresAt` (a `DateTimeOffset?`, read back as `ExpiresAt`) is when the client's token stops being
valid: the gateway closes the connection then, at most `GrainWireGatewayOptions.ExpirySpread` (5 s by
default) later, with `0xA0`, and the clients reconnect at once with a fresh token. `null`, the
default, lets the connection stay until it ends for another reason. An `expiresAt` that has already
passed refuses the client with `0x86`. See [Security](security.md#authentication).

### Commands from the server

`IRoomCommands` sends a room a command from server code. `silo.AddGrainWire()` registers it in a
silo's host, and `client.AddGrainWireClient()` in a host that is only an Orleans client. Get it
from dependency injection.

| Method | Purpose |
|---|---|
| `SendAsync(room, name, data, commandId, incarnation, cancellationToken)` | Sends the command to the room at the `RoomAddress` and waits for a `RoomCommandResult`. `data`, `commandId`, `incarnation` and `cancellationToken` are optional. With a `commandId` (1 to 128 characters), a retry the room still remembers returns the first result and does not run again; see the limits below. With an `incarnation`, a room closed and created again since answers `stale-room` and runs nothing. The token only stops the wait; a token already canceled writes no payload and sends nothing. |
| `Post(room, name, data)` | Sends the command one way: it returns once the call is handed to Orleans, and the outcome is not reported. The handler's return value is not written. |
| `SendToUserAsync(player, name, data, keep, cancellationToken)` | Sends a user a notice on their user channel and returns a `UserNoticeOutcome`: `Sent` (to every connection that has the channel open), `Kept` (nobody had it open, and it waits in the channel's history) or `Dropped`. Without `keep` a notice for a user with nothing open is dropped. `data`, `keep` and `cancellationToken` are optional. Throws `RoomNotCommittedException` when a kept notice could not be saved (nothing was sent or kept). See [A channel for each user](rooms.md#a-channel-for-each-user). |
| `PostToUser(player, name, data, keep)` | Sends the notice one way: it returns once the call is handed to Orleans, and what became of it is not reported. |

`SendAsync` and `Post` throw `ArgumentException` for a room type, room id or command name that is
not a valid name, a command id of the wrong length, or an empty incarnation, and send nothing then.
`SendToUserAsync` and `PostToUser` throw it for a player id that is not 1 to 256 characters or is
`PlayerId.Server`, and for a name that is empty or starts with `$`.

A command id is remembered within the room's limits, shared with its members' commands. The room is
sure to remember an id for `DedupWindow`, as long as fewer than `DedupCapacity` newer ids came after
it; past that a retry *may* run again (ids are dropped in whole blocks, so some last longer). Use a
fresh id for every new operation, even after the window has passed. A result over 16 KiB, or pushed out of the 2 MiB kept for results, is not
kept, and a retry of that command answers `unavailable` without running. Closing the room forgets
every id, so a retry without an `incarnation` after the room was created again runs in the new
room.

A `RoomCommandResult` has `Status` (`ReplyStatus.Ok`, `Rejected` or `Error`, in
`GrainWire.Protocol`), `Code`, `Reason`, and `Data`, the handler's return value as a `RoomPayload`
(`Data.As<T>()`), and `Incarnation`, the room's incarnation when the command succeeded. The codes
are the ones a member gets: the handler's own code or `rejected`, `forbidden`, `bad-payload`,
`unknown-command`, `room-not-found`, `stale-room`, `handler-error`, `not-committed` and
`unavailable`. An exception from Orleans, such as a timeout, means the outcome is not known.

| `CommandSenders` | Who may send the command |
|---|---|
| `Members` | Members of the room, through their connections. The default. |
| `Server` | Server code, through `IRoomCommands`. |
| `Any` | Both. |

## The client API

The clients do the same work: connect, join rooms, deliver events in order, catch up after a
reconnect, and retry requests safely. The names differ only by each language's habits.
[Clients](clients.md) helps to choose one.

This section has the .NET and the TypeScript names. The Dart client, for Flutter, the Kotlin client,
for Android and the JVM, the Swift client, for iOS and macOS, the Python, the Go and the Rust client have the
operations of the TypeScript client except for MessagePack and typed rooms, and add `pause()` and `resume()`, for
phones above all. Their READMEs list their names, options and errors:
[Dart](../clients/dart/README.md), [Kotlin and Java](../clients/kotlin/README.md),
[Swift](../clients/swift/README.md), [Python](../clients/python/README.md), [Go](../clients/go/README.md),
[Rust](../clients/rust/README.md).

| | .NET | TypeScript |
|---|---|---|
| Package | `GrainWire.Client` | `@grainwire/client` |
| Stop listening | Dispose the `IDisposable` a subscription returns | Call the function a subscription returns |
| Handlers run | One at a time, in order, on a thread-pool thread | One at a time, in order, on the page's thread |

In a .NET UI app, switch to the UI thread inside a handler.

```csharp
await using var client = await GrainWireClient.ConnectAsync(new GrainWireClientOptions
{
    Url = new Uri("ws://localhost:5200/mqtt"),
    Username = "alice",
});
var room = await client.JoinAsync<GameView>("chess", gameId, new JoinOptions { Create = true });

room.OnSnapshot((view, info) => Render(view));
room.On<MovedEvent>("moved", moved => Apply(moved));
await room.RequestAsync("move", new MoveRequest("e2", "e4"));
```

```ts
const client = await connect({ url: "ws://localhost:5200/mqtt", username: "alice" });
const room = await client.join<GameView>("chess", gameId, { create: true });

room.onSnapshot((view, info) => render(view));
room.on<MovedEvent>("moved", (moved) => apply(moved));
await room.request("move", { from: "e2", to: "e4" });
```

### Connecting

| .NET | TypeScript | Purpose |
|---|---|---|
| `GrainWireClient.ConnectAsync(options)` | `connect(options)` | Opens the connection. Completes once the client can receive messages, and once the user channel is joined when the gateway offers one. Fails with `ConnectException` / `ConnectError`. |
| `client.State` | `client.state` | `Connected`, `Reconnecting` or `Disconnected`. |
| `client.StateChanged` (event) | `client.onStateChange(listener)` | Tells you when the connection goes down or comes back, so the page can show it. |
| `client.PlayerId` | `client.playerId` | The player id the server gave this connection. |
| `client.ClientId` | `client.clientId` | The id of this connection. It stays the same across reconnects. |
| `client.Format` | `client.format` | How the messages of the current connection are written: `WireFormat.Json` / `"json"` or `WireFormat.MessagePack` / `"msgpack"`. The server decides, so it can differ from the option `Format` / `format`, and from one connection to the next. JSON while there is no connection. |
| `client.JoinAsync<TView>(type, id, options)` | `client.join<TView>(type, id, options)` | Joins a room. The type and the id are 1 to 128 characters of `A-Z a-z 0-9 _ . ~ -`; anything else fails with `ArgumentException` / `RangeError` before anything is sent. See [Joining a room](#joining-a-room). |
| `client.User` | `client.user` | The user channel, or `null` / `undefined` while the gateway of the current connection offers none. See [The user channel](#the-user-channel). |
| `client.DisposeAsync()` | `client.close()` | Closes the connection. Requests still waiting fail. |

The client reconnects by itself. After a reconnect it joins its rooms again and re-sends requests
that have no reply yet. A command made before its room is joined again waits for the room, within its
own time limit.

Connection options:

| .NET (`GrainWireClientOptions`) | TypeScript (`ConnectOptions`) | Default | Purpose |
|---|---|---|---|
| `Url` | `url` | | The gateway address, for example `wss://example.com/mqtt`. Required. |
| `AccessToken` | `token` (a string) | | The access token your server's authenticator checks. |
| `AccessTokenProvider` | `token` (a function) | | Returns the token. Called again before every reconnect, so an expired token can be replaced. When the server closes the connection because its token expired (`0xA0`), the client reconnects after `ReconnectDelay` with the token this returns then. |
| `Username` | `username` | `token` | What it means is up to your server's authenticator. The development authenticator takes it as the player id. |
| `ClientId` | `clientId` | random | The id of this connection. In a browser the TypeScript client keeps it per tab. |
| `RequestTimeout` | `requestTimeoutMs` | 15 s | How long a request waits for a reply. 5 minutes at most: it is sent again until then, and the server remembers a command for 10 minutes. |
| `RetryInterval` | `retryIntervalMs` | 3 s | How often a request without a reply is sent again. |
| `SyncInterval` | `syncIntervalMs` | 15 s | A room that has been silent this long is checked against the server. |
| `GapWait` | `gapWaitMs` | 250 ms | How long to wait for a missing event before asking for a snapshot. |
| `ReconnectDelay` | `reconnectDelayMs` | 500 ms | The first wait before reconnecting. It doubles each time, and starts from here again once a connection has lasted as long as `MaxReconnectDelay`. A connection that ends sooner keeps the wait it had reached, so a server that accepts a client and drops it again at once is not reconnected to at the shortest wait for ever. A connection the server closes because its token expired (`0xA0`) starts the wait from here again, however long it lasted. |
| `MaxReconnectDelay` | `maxReconnectDelayMs` | 15 s | The longest wait before reconnecting, and how long a connection has to last before the wait starts from `ReconnectDelay` again. |
| `ConnectTimeout` | `connectTimeoutMs` | 10 s | How long a connection attempt may take. In .NET it covers getting the token, connecting and subscribing to the inbox, and the MQTT handshake inside it ends after 10 s at the latest, so a longer value gives only the token provider and the subscription more time. |
| `ConfigureWebSocket` | | | .NET only. Extra settings for the WebSocket underneath (`ClientWebSocketOptions`), such as TLS options, a proxy or request headers. Called for every connection attempt. In a browser (Blazor WebAssembly) most of them are not supported. |
| | `mqtt` | | TypeScript only. Extra settings for the MQTT library underneath (MQTT.js). |
| `KeepAlive` | | 15 s | .NET only. The MQTT keep-alive, from 1 s to 65,535 s: a connection that has been quiet this long is checked with a ping, and counts as lost when the server does not answer. |
| `CommandQoS` | `commandQos` | `AtLeastOnce` / `1` | The MQTT QoS that requests are published with: `QosLevel.AtLeastOnce` (1) or `QosLevel.ExactlyOnce` (2). See [QoS](#qos). |
| `InboxQoS` | `inboxQos` | `AtMostOnce` / `0` | The MQTT QoS the inbox is subscribed with: `QosLevel.AtMostOnce` (0), `AtLeastOnce` (1) or `ExactlyOnce` (2). See [QoS](#qos). |
| `MaxIncomingMessageBytes` | `maxIncomingMessageBytes` | 1,048,576 | The largest MQTT packet the client accepts, from 4,096 to 268,435,460 bytes, which bounds the largest snapshot, event or reply. The server is told the limit. A larger packet ends the connection, and the client reconnects. Raise it when a room's view or an event can grow past 1 MiB: what does not fit comes again with each join if the room keeps it. It also bounds [what the client keeps](security.md#what-a-server-can-make-a-client-keep). |
| `Format` | `format` | `Json` / `"json"` | The format to ask the server for: `WireFormat.Json` / `"json"` or `WireFormat.MessagePack` / `"msgpack"`. See [MessagePack](#messagepack). |
| `SerializerOptions` | | web defaults | .NET only. How payloads are turned into JSON and back. The default uses camelCase names, which matches the server's default. |
| `OnHandlerError` | | | .NET only. Called when one of your handlers throws. Without it, such exceptions are ignored. |
| `MaxPendingHandlerCalls` | | 1000 | .NET only. How many handler calls may wait, for messages of 16 times `MaxIncomingMessageBytes` in all at most. Beyond that, the room skips ahead and carries on from a fresh snapshot. Kept events that were skipped are replayed with that snapshot. |

#### MessagePack

With `Format = WireFormat.MessagePack` (`format: "msgpack"`) the client asks the server for messages in
MessagePack, which are smaller. The app's data and handlers stay the same.

- The server decides. When its gateway has `GrainWireGatewayOptions.MessagePack` off, or is an older
  one, the connection is in JSON and everything works as before. `client.Format` / `client.format`
  says what the connection has.
- The client asks with `gw-format=msgpack` in the query of the URL. A URL that names a `gw-format` itself is
  left as it is. In TypeScript, a `path` in the `mqtt` option takes the place of the URL's path and
  query, this parameter included.
- In .NET, numbers with a fraction or an exponent, or beyond 64 bits, travel as doubles: send a `decimal` with more
  than about 15 significant digits as a string. A request with a number no double can hold, such as
  `1e400`, fails with `NotSentException`. In TypeScript numbers are what they are with JSON: one that
  `JSON.stringify` spells as a whole number of up to 64 bits is sent as that integer, which a handler can read as a
  `long`, and any other as a double. Half of a surrogate pair in a string is sent as U+FFFD.
- In .NET, a message whose JSON form would be larger than 8 times `MaxIncomingMessageBytes` is dropped.
- Any other value of `format` in TypeScript makes `connect` reject with `RangeError`.

[The payload format](rooms.md#the-payload-format) says what it saves and costs, and the
[protocol](protocol.md#9-messagepack) has the details.

#### QoS

Leave `CommandQoS` and `InboxQoS` (`commandQos` and `inboxQos`) at their defaults unless you have a reason. An MQTT QoS level
holds inside one connection only, so a higher level costs more packets and **adds no guarantee
across reconnects**. Those guarantees come from GrainWire itself, at every level: a request
carries a command id, so sending it again is safe; an event carries a sequence number, so a
missing one is noticed and made up for with a snapshot.

The gateway takes requests at QoS 1 or 2 and delivers at the level the inbox was subscribed
with, both up to its `MaxQoS` (2 by default). It may grant the inbox a lower level, and the
client then works at that. A request at a level above the gateway's `MaxQoS` is not sent: it
fails at once with `NotSentException` / `NotSentError`.

### Joining a room

`JoinAsync` / `join` completes once the first snapshot has arrived, so the room you get back
already has its view and members. Joining a room the client is already in returns the same room.

| .NET (`JoinOptions`) | TypeScript (`JoinOptions`) | Purpose |
|---|---|---|
| `Create` | `create` | Create the room if it does not exist. Default `false`: the room must exist. |
| `Options` | `options` | Room settings, used only when the room is created. The room reads them in `OnCreate` as `context.Options`. |
| `Data` | `data` | Your own join data, such as an invite code. The room reads it in `OnJoin` and `OnRejoin` as `context.Data`. |

`TView` is the type of the object the room returns from `GetSnapshot`. The .NET client also has
`JoinAsync(type, id, options)` without a type, which leaves the view as raw JSON.

The chess clients create a game with `Create = true` and the chosen minutes as `Options`, and join
one from an invite link with neither.

### The room

What a joined room lets you read:

| .NET | TypeScript | Purpose |
|---|---|---|
| `room.View` | `room.view` | The latest snapshot. Events are not applied to it; it changes only when a new snapshot arrives. |
| `room.Members` | `room.members` | Who is in the room, with role and status. Kept up to date for you. |
| `room.You` | `room.you` | Your own membership. `You.Role` is the role the room gave you in `OnJoin`. |
| `room.Type`, `room.Id` | `room.type`, `room.id` | The room type and id. |
| `room.Key` | `room.key` | The two joined as `type/id`. |
| `room.IsClosed` | `room.closed` | True once the room has ended for this client. |
| `room.ClosedReason` | `room.closedReason` | Why it ended, or nothing while it is open. |

What a room tells you. Each of these takes a handler:

| .NET | TypeScript | Called when |
|---|---|---|
| `room.OnSnapshot((view, info) => ...)` | `room.onSnapshot((view, info) => ...)` | A snapshot arrives: after joining, after a reconnect, and whenever the room had to catch up. If the room already has a snapshot, the handler is called with it at once. Replace your whole picture with it. `info` holds `Members`, `You` and `HistoryGap`. |
| `room.On<TData>(name, data => ...)` | `room.on<TData>(name, (data) => ...)` | An event with this name arrives: one the room sent with `Broadcast` or `SendTo`. A second parameter (an `EventMeta`) gives the event's number (`Seq`) and, for an event the room keeps, its history position and whether it is replayed. See [Kept events](#kept-events). |
| `room.OnAny((name, data, meta) => ...)` | `room.onAny((name, data, meta) => ...)` | Any event arrives. Useful for logging. |
| `room.OnPresence(change => ...)` | `room.onPresence((change) => ...)` | A member joins, drops, comes back, leaves or changes role. `change` holds `Player`, `Status` and `Role`. |
| `room.OnClosed(info => ...)` | `room.onClosed((info) => ...)` | The room ends for this client. Called once. `info` holds `Reason` and `Message`. |

Events arrive in order, each exactly once. Apply them to your own state in the `On` handlers.

What you can do with a room:

| .NET | TypeScript | Purpose |
|---|---|---|
| `room.RequestAsync<TResult>(name, data)` | `room.request<TResult>(name, data)` | Sends a command and waits. Completes with the handler's return value once the command has committed. See [Errors](#errors). |
| `room.RequestAsync(name, data)` | | The same, when you do not need the return value. |
| `room.Send(name, data)` | `room.send(name, data)` | Sends a command and does not wait. Nothing tells you whether it was applied. Fails at once with `NotConnectedException` / `NotConnectedError` when it cannot be sent now, also while the client is connected again and the room is not yet. |
| `room.SyncAsync()` | `room.sync()` | Checks the room against the server now. Use it after an unknown outcome. |
| `room.GetHistoryAsync(limit, before)` | `room.history({ limit, before })` | Reads a page of the events the room keeps, backwards. See [Kept events](#kept-events). |
| `room.LeaveAsync()` | `room.leave()` | Stops following the room on this connection. The player stays a member until the server's grace period ends. |

A request takes an optional time limit of at most 5 minutes: `timeout` in .NET, `{ timeoutMs }` in TypeScript.
The .NET methods that wait also take a `CancellationToken`.

The chess clients use `OnSnapshot` to draw the board, `On` for the `started`, `moved` and
`finished` events, `OnPresence` to show who is reconnecting, `OnClosed` to say the game is gone,
and `RequestAsync` / `request` for `move` and `resign`.

With a [room contract](contracts.md), the names and types come from the contract: a .NET client calls
`chess.Move(request)` and `chess.OnMoved(...)` on a generated proxy, and a TypeScript client joins with
`client.join(ChessRoom, id)` and gets a room whose `request`, `send` and `on` are checked. See
[Room contracts](#room-contracts).

### The user channel

When the gateway has `UserChannels` on, every player has a channel on which server code sends
them notices (see [A channel for each user](rooms.md#a-channel-for-each-user)). `client.User`
(`client.user`) is a `UserChannel`. The client joins the channel as part of connecting:
`ConnectAsync` / `connect` completes once the join is answered, so a notice sent from then on
reaches the client. It joins it again on every reconnect and whenever the server takes it away;
the app never joins or leaves it. While the current connection's gateway offers no channel,
`User` / `user` is `null` / `undefined`; the channel and its handlers come back with a gateway
that offers it.

Every join catches up. A new client gets the notices the server still keeps for the user, a
client that comes back gets those kept since it left, all marked as replayed and before anything
live. One catch-up carries at most 100 notices and 32 KB; `HistoryGap` / `historyGap` then says
there are older ones, and `GetHistoryAsync` / `history()` reads them. The first join's catch-up
arrives before `ConnectAsync` / `connect` returns, so register the handlers that should see it in
`GrainWireClientOptions.OnUserChannel` / `onUserChannel`, which gets the channel before the first
connection. Handlers added later see what arrives after them.

| .NET | TypeScript | Purpose |
|---|---|---|
| `user.On<TData>(name, data => ...)` | `user.on<TData>(name, (data) => ...)` | A notice with this name arrives. A second parameter gives its `EventMeta`, as for a room's event. |
| `user.OnAny((name, data, meta) => ...)` | `user.onAny((name, data, meta) => ...)` | Any notice arrives. |
| `user.OnSnapshot(info => ...)` | `user.onSnapshot((info) => ...)` | The channel has caught up: after it is joined and after a reconnect. The channel has no view. Reload what the notices are about, if the app may have missed one. |
| `user.GetHistoryAsync(limit, before)` | `user.history({ limit, before })` | Reads a page of the notices that were kept, backwards. Fails at once with `NotConnectedException` / `NotConnectedError` while the server offers no channel. |
| `user.SyncAsync()` | `user.sync()` | Checks the channel against the server now. |

```csharp
GrainWireClient client = await GrainWireClient.ConnectAsync(new GrainWireClientOptions
{
    Url = new Uri("wss://example.com/mqtt"),
    OnUserChannel = user => user.On<Invite>("invite", invite => ShowInvite(invite.Game)),
});
```

```ts
const client = await connect({
  url: "wss://example.com/mqtt",
  onUserChannel: (user) => user.on<Invite>("invite", (invite) => showInvite(invite.game)),
});
```

`GetHistoryAsync` / `history()` on the channel waits for its first snapshot, so pages asked for
right after connecting continue from the catch-up.

### Kept events

A room can keep events (`keep: true` on the server, see
[Keeping events](rooms.md#keeping-events)). For such a room the clients offer this:

| .NET | TypeScript | Purpose |
|---|---|---|
| `EventMeta.History` | `meta.h` | The event's position in the room's history. Set when the room keeps the event; otherwise `null` in .NET and absent in TypeScript. It is the same for every member, and it only grows. |
| `EventMeta.Replayed` | `meta.replayed` | True for a kept event that this client missed and gets now. `Seq` / `seq` is then 0. |
| `SnapshotInfo.HistoryGap` | `info.historyGap` | True when kept events may have been missed and were not replayed before this snapshot. |
| `room.GetHistoryAsync(limit, before, cancellationToken)` | `room.history({ limit, before })` | Reads a page of older kept events. Returns a `HistoryPage`. |

**Replayed events.** A client that comes back gets the kept events it missed: after a reconnect,
after joining again when it was removed, after lost events, and after the room restarted. They go
to the same `On` / `on` and `OnAny` / `onAny` handlers as live events, in order, each once, with
`Replayed` set. Then the snapshot handler is called, then live events follow.

**A gap.** One catch-up carries at most 100 events and 32 KiB of payload, and always at least one
event. When more was missed than that, or than the room still keeps, the client gets the newest
ones and the snapshot has `HistoryGap` set. The older ones that are still kept can be read with
`GetHistoryAsync` / `history`.

**Pages.** `GetHistoryAsync` / `history` returns the kept events that were sent to this player,
oldest first. A page is returned to the caller. It is not passed to the event handlers.

- `limit` is the most events to return, from 1 to 100. Without it the server returns 50. A page
  also holds at most 32 KiB of payload, so it can hold fewer events than asked for.
- `before` returns the events before that history position (`EventMeta.History` / `meta.h`, or
  the position of an event of an earlier page).
- Without `before`, the calls follow one another. The first returns the kept events just before
  those the room has given the app since it joined, and each further call the page before that,
  so nothing is returned twice. After a snapshot with `HistoryGap` the calls start again just
  before the events that were replayed with it.
- `More` / `more` on the page is true when older kept events may still be read with another call.
- A limit outside 1 to 100 or a `before` below 1 throws `ArgumentOutOfRangeException` in .NET and
  `RangeError` in TypeScript. Otherwise the call fails as a request does. See [Errors](#errors).

In .NET, when the app's handlers fall behind and the room skips handler calls
(`MaxPendingHandlerCalls`), the kept events that were skipped are replayed with the snapshot the
room carries on from.

```csharp
room.On<Message>("message", (message, meta) => Show(message, meta.Replayed));
room.OnSnapshot((view, info) => ShowLoadEarlier(info.HistoryGap));

HistoryPage page = await room.GetHistoryAsync(limit: 20);
foreach (HistoryEvent kept in page.Events)
{
    ShowEarlier(kept.Name, kept.Position, kept.Data);   // Data is a JsonElement
}
```

```ts
room.on<Message>("message", (message, meta) => show(message, meta.replayed === true));
room.onSnapshot((view, info) => showLoadEarlier(info.historyGap));

const page = await room.history<Message>({ limit: 20 });
for (const kept of page.events) showEarlier(kept.name, kept.h, kept.data);
```

The messages behind this are in [Wire protocol](protocol.md). The browser client of the
[delivery sample](../samples/Delivery/README.md) uses each of them.

### Values

| .NET | TypeScript | Values |
|---|---|---|
| `ConnectionState` | `ConnectionState` | `Connected`, `Reconnecting`, `Disconnected` |
| `Member` | `Member` | `Player`, `Role`, `Status` |
| `MemberStatus` | `PresenceStatus` | `Online`, `Reconnecting`, `Left` |
| `PresenceChange` | `PresenceData` | `Player`, `Status`, `Role` |
| `SnapshotInfo` | `SnapshotInfo` | `Members`, `You`, `HistoryGap` |
| `EventMeta` | `EventMeta` | `Seq`, `History`, `Replayed` |
| `HistoryPage` | `HistoryPage` | `Events`, `More` |
| `HistoryEvent` | `HistoryEvent` | `Name`, `Position`, `Data` |
| | `HistoryOptions` | `limit`, `before` |
| `ClosedInfo` | `ClosedInfo` | `Reason`, `Message` |
| `RoomClosedReason` | `ClosedReason` | See below |

TypeScript writes the names in camelCase (`player`, `status`) and the values as lower-case strings
(`"online"`, `"reconnecting"`). Two names differ more: a history position is `h` in TypeScript,
both for `EventMeta.History` and for `HistoryEvent.Position`.

Why a room ended:

| Reason | Meaning | Caused on the server by |
|---|---|---|
| `Closed` | The room was closed. | `CloseRoom` |
| `Kicked` | You were kicked. | `Kick` |
| `Removed` | This client closed the room because it is out of it, or could not get back in. | `RemoveMember`, your grace period ran out, or the room refused this client's rejoin (`OnRejoin` rejected it, or could not read the join data) |
| `Lost` | The room's state was lost on the server. | A server failure, for a room without storage |
| `Left` | You left the room yourself. | `LeaveAsync` / `leave` on this client |

`Removed` does not always mean that the player is no longer a member. A refused rejoin ends the room for
this client only and removes nobody: the player stays a member while another of their connections is in
the room, and otherwise until the grace period runs out. They can join again in that time, with data the
room accepts, and keep their role.

### Errors

A request or a join fails with one of these:

| .NET | TypeScript | Meaning | What to do |
|---|---|---|---|
| `RejectedException` | `RejectedError` | The room refused it. Nothing changed. `Reason` is the text and `Code` the code the room passed to `Reject`. | Show the reason. |
| `RoomException` | `RoomError` | It could not be processed. Nothing changed. `Code` says why, for example `room-not-found` or `handler-error`. | Show an error. |
| `OutcomeUnknownException` | `OutcomeUnknownError` | No reply came in time, or before the client was closed. The command may or may not have been applied. | Call `SyncAsync` / `sync` and look at the state. |
| `NotConnectedException` | `NotConnectedError` | Not sent: there is no connection right now, or, for `Send` / `send`, the room has not been joined again yet after a reconnect. | Ask the user to try again once the connection is back. |
| `NotSentException` | `NotSentError` | Not sent, and trying again would not help: the server does not take the request at the MQTT QoS of `CommandQoS` / `commandQos`, or (.NET only) the request is larger than the server accepts, or the connection is in MessagePack and the request holds a number it cannot carry (`1e400`). Nothing changed. Reported at once, without waiting for a reply. | Lower `CommandQoS`, send less, or send the number as a string. |
| `RoomClosedException` | `RoomClosedError` | The room has ended for this client. | Stop using the room. |
| `ConnectException` | `ConnectError` | The first connection failed. Only from `ConnectAsync` / `connect`. | Check the address and the token. When the message names two protocol versions, use a client that speaks the server's. |

In .NET all of them derive from `GrainWireClientException`.

A request without a reply is sent again with the same command id, so it never runs twice.

The full list of codes is in [Wire protocol](protocol.md).

```csharp
try
{
    await room.RequestAsync("move", new MoveRequest(from, to));
}
catch (RejectedException rejected)
{
    Show(rejected.Reason);          // "That move is not legal"
}
catch (OutcomeUnknownException)
{
    await room.SyncAsync();         // look at the state to see what happened
}
```

## Room contracts

A contract declares a room's commands and events once, for the room and its clients. The attributes are in the
`GrainWire` namespace, in the `GrainWire.Contracts` package, which the other packages bring in.
[Room contracts](contracts.md) has the rules, the checks and how .NET types are written as TypeScript.

| API | Where | Purpose |
|---|---|---|
| `[RoomContract("chess", View = typeof(GameView))]` | An interface, in a project the server and the clients share | Declares the contract of a room type. `View` is the type of the room's snapshots. |
| `[RoomCommand("move")]` | A method of the contract | A command. One optional parameter, the payload. Returns `Task` (wait for the outcome), `Task<T>` (wait for the result) or `void` (send without a reply). |
| `[RoomEvent("moved")]` | A method of the contract | An event. Returns `void`; one optional parameter, the event's data. |
| `[ImplementsContract(typeof(IChessRoom))]` | A `partial` room class (`GrainWire.Abstractions`) | Checks the room against the contract and writes `Broadcast{Event}(data, except, keep)` and `Send{Event}To(player, data, keep)`. |
| `[RoomProxy(typeof(IChessRoom))]` | A `partial` class in a .NET client (`GrainWire.Client`) | Writes a typed proxy: `JoinAsync(client, id, options, cancellationToken)`, a constructor over a `Room<TView>`, `Room`, `RoomType`, a method for each command (with `timeout` and `cancellationToken`) and two `On{Event}` methods for each event. |
| `<GrainWireTypeScriptFile>` | A property of the project that declares the contracts | The build writes the contracts as TypeScript types to that file. |
| `client.join(ChessRoom, id, options)` | `@grainwire/client` | Joins with a room definition from the generated file and returns a `TypedRoom<ChessRoom>`: the same `Room`, with `request`, `send` and `on` checked against the contract. |
| `RoomContract`, `RoomDefinition<C>`, `TypedRoom<C>` | `@grainwire/client` | The types the generated file and `join` use. |

## The dashboard

The package `GrainWire.Dashboard`, namespace `GrainWire.Dashboard`, adds the live page of a cluster's
active rooms and its HTTP API to an ASP.NET Core host that is a silo or an Orleans client of the
cluster. [Dashboard](dashboard.md) describes the page and the API.

| API | Purpose |
|---|---|
| `services.AddGrainWireDashboard(configure)` | Registers what the dashboard needs. `configure` sets its options, and is optional. |
| `app.MapGrainWireDashboard(path)` | Maps the page at `{path}/` and the API under `{path}/api/v1/`, `GET` only. `path` is `/grainwire` by default. Returns a builder of conventions for all of its endpoints: add `RequireAuthorization(...)` to it. Throws `ArgumentException` for a path that does not begin with a slash, and `InvalidOperationException` when `AddGrainWireDashboard` was not called. |

The options (`GrainWireDashboardOptions`):

| Option | Default | Purpose |
|---|---|---|
| `AllowAnonymousAccess` | `false` | Whether the dashboard answers outside the Development environment when its endpoints carry no authorization requirement. While it is `false`, such a request is answered `403`. Set it only when the page is protected in another way, such as a private network or a proxy that authenticates. |

```csharp
builder.Services.AddGrainWireDashboard();
...
app.MapGrainWireDashboard("/grainwire").RequireAuthorization("staff");
```

The dashboard shows all of a room's state, private messages included, unless the room overrides the hook
`GetInspectedState()` (see [Hooks](#hooks) and
[It shows all of a room's state](dashboard.md#it-shows-all-of-a-rooms-state)).

## Rules rooms

The package `GrainWire.Rules`, namespace `GrainWire.Rules`, has a room whose rules run as an HTTP service, in any
language. It references `GrainWire.Abstractions` only. [Rules services](rules-services.md) says how to set one up,
and [the rules protocol](rules-protocol.md) is the contract the service implements.

```csharp
[RoomType("chess")]
public sealed class ChessRoom : RulesRoomGrain;

silo.AddGrainWire(gw => gw.AddRules("chess", rules => rules.Url = new Uri("https://rules.internal/chess/decide")));
```

| API | Purpose |
|---|---|
| `RulesRoomGrain` | The base class of a rules room: a `RoomGrain<RulesRoomState>` whose hooks and `OnCommand` each make one call to the service and apply its decision. Add `[RoomType]`; its hooks are sealed. |
| `PresenceRulesRoomGrain` | The same, and it tells the service when a member goes online or starts reconnecting (the input `presence`). A class of its own because GrainWire runs the presence hook, with a copy and a save, only for rooms that override it. |
| `RulesRoomState` | The stored state: the service's state, the views, and the departures not delivered yet. The bridge's own data: public because it is the type argument, with public properties so that any storage serializer can write and read it. |
| `RulesView` | One view in `RulesRoomState`: the player (or `*`) and the view's JSON. |
| `RulesDeparture` | One departure in `RulesRoomState`: the player and the reason. |
| `gw.AddRules(roomType, configure)` | Sets the rules service of a room type (an extension of `GrainWireSiloBuilder`). Once it has been called, the silo does not start when a rules room class has no `AddRules` for its room type, or when an option is invalid. Calling it again for the same room type adds to its options. Throws `ArgumentException` for an empty room type. |
| `RulesServiceException` | The service could not be reached, answered with an error status, was slower than `Timeout`, had too many calls waiting, or sent an answer that is too large or not a valid decision. The operation is undone. The room logs it, and the client gets `handler-error`. |

The options (`RulesOptions`), one set per room type:

| Option | Default | Purpose |
|---|---|---|
| `Url` | required | The full address the room posts every request to. Absolute, `http` or `https`. |
| `SigningSecret` | none | Signs every request with HMAC-SHA256. At least 32 characters (`MinSigningSecretLength`). |
| `Timeout` | 3 s | How long one call may take, all of it. |
| `MaxConcurrentCalls` | 16 | Calls on the wire at once, and connections to the service, per silo. |
| `MaxWaitingCalls` | 1,000 | Calls that may wait for a free connection. One more fails at once. |
| `MaxStateBytes` | 256 KiB | The largest state a decision may carry. |
| `MaxDecisionBytes` | 1 MiB | The largest answer read. |
| `SendMembers` | `false` | Sends the whole roster with every request. |
| `HandlerFactory` | none | `Func<IServiceProvider, HttpMessageHandler>`: the handler the calls go through, for client certificates, a proxy, or `IHttpClientFactory`. Called once per room type. |

[Security](security.md#rules-services) says what happens at each limit.
