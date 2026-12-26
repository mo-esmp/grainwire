# Rooms

A room is one Orleans grain. It owns the room's state and handles one operation at a time, so
handlers never need locks. This page lists everything a room class can do.

```csharp
[RoomType("chess")]
public class ChessGameGrain : RoomGrain<GameState> { ... }
```

`GameState` is any class with a parameterless constructor, marked `[GenerateSerializer]` with an
`[Id(n)]` on each member.

## Commands

```csharp
[OnMessage("move", Roles = "white,black")]
public void Move(PlayerId player, MoveRequest request) { ... }
```

- A handler takes the `PlayerId` of the sender and, optionally, one payload parameter.
- It may return nothing, a value, a `Task`, or a `Task<T>`. A returned value goes back to the
  caller as the result of `room.request(...)`.
- `Roles` limits the command to members with one of those roles. Leave it out to allow every
  member.
- `From` says who may send it: `CommandSenders.Members` (the default), `CommandSenders.Server`
  or `CommandSenders.Any`. See [Commands from the server](#commands-from-the-server).

Every command runs like this:

1. The room checks that the sender is a member, has an allowed role, and is talking to this
   room and not an earlier one with the same id. A command from the server is checked against the
   handler's `From` instead.
2. If the same command id was already processed, the recorded outcome is returned and nothing
   else happens.
3. The state is copied.
4. The handler runs, inside the [step around every command](#a-step-around-every-command) when
   the room has one. What they send is held back.
5. If the handler calls `Reject(...)` or throws, the copy is restored and nothing is sent.
6. Otherwise the state is saved (for persistent rooms), and only then are the events and the
   reply released.

So clients never see a change that was not kept.

The names of commands and events are strings here. A [room contract](contracts.md) declares them once, in an
interface the room and its clients share: the build then checks the handlers against it, and the room sends its
events with typed methods such as `BroadcastMoved(...)`.

### Commands without a handler

Some rooms don't know their commands when the class is written, for example because the rules
live in another process (a [rules room](rules-services.md) is built this way).
Such a room overrides `OnCommand`, which gets every command that has no `[OnMessage]` handler:

```csharp
protected override async Task<object?> OnCommand(string name, PlayerId player, RoomPayload data)
{
    switch (name)
    {
        case "move":
            if (FindMember(player)?.Role is not ("white" or "black"))
            {
                Reject("Your role may not send this command.", "forbidden");
            }
            ...
            return null;
        default:
            UnknownCommand(name);   // the same unknown-command error as for a room without OnCommand
            return null;
    }
}
```

- It runs through the same steps as a handler: checks, de-duplication, copy, commit, then publish.
- A declared handler always wins. A room without the override refuses unknown names before any of
  its code runs, as before.
- No `Roles` check applies, so do your own (step 1 checks membership and the room, not roles).
- Any member can send any command name. Treat `name` as untrusted, and end with
  `UnknownCommand(name)` for the names the room does not have.
- `data.As<T>()` reads the payload as your type; `data.Raw` is the JSON exactly as it was sent, to
  pass it on unchanged.
- A payload `As<T>()` cannot read as `T` throws a `RoomRejectedException` with the code `bad-payload`, whose inner
  exception is the serializer's. Unless your code catches it, the command (or the create or join) is rejected,
  not failed with `handler-error`. Your code may have changed the state before it read the payload, so, unlike
  your own `Reject`, this rejection is not trusted to have changed nothing: with `RollbackMode.None` a room with
  storage reloads its saved state, as it does after any other exception, and an in-memory room keeps what your code
  changed. The room logs it once with the serializer's exception: at Information level, or as a Warning in that
  in-memory room, because its state may be inconsistent.

### Commands from the server

Server code (a Web API endpoint, a background job, another grain) sends a room a command with
`IRoomCommands`, which `AddGrainWire` registers on a silo and `AddGrainWireClient` on an Orleans
client. The command runs in the room's own handler, through the same steps as a member's command,
and the room decides what it does:

```csharp
[OnMessage("admin-close", From = CommandSenders.Server)]
public void AdminClose(CloseRequest request) => CloseRoom(request.Reason);
```

```csharp
app.MapPost("/games/{id}/close", async (string id, IRoomCommands rooms, CancellationToken ct) =>
{
    RoomCommandResult result = await rooms.SendAsync(new RoomAddress("chess", id), "admin-close", new CloseRequest("Closed by an admin."), cancellationToken: ct);
    return result.Status == ReplyStatus.Ok ? Results.NoContent() : Results.Problem(result.Reason);
}).RequireAuthorization("staff"); // your own policy: the room trusts the server, so the endpoint checks the caller

rooms.Post(new RoomAddress("lobby", "main"), "refresh", notice); // one-way: nothing comes back
```

To tell one user something, whatever rooms they are in, send it on their
[user channel](#a-channel-for-each-user) instead.

- Only a handler with `From = CommandSenders.Server` or `CommandSenders.Any` accepts a command
  from the server. Any other handler refuses it with `forbidden`, so no existing handler can be
  reached by accident. A handler with `From = CommandSenders.Server` refuses a member's command
  with `forbidden`, so a browser can never send it.
- The sender is `PlayerId.Server` (the value `$server`, and `IsServer` is true). It is no member
  and has no role: `Roles` applies to members only, and the server reaches a handler with `Roles`
  whenever `From` allows it. No connection can carry that id (see [Security](security.md)).
- `OnCommand` never gets a command from the server: a name without a declared handler that allows
  the server is refused with `unknown-command`.
- A command never creates a room. A room that does not exist answers `room-not-found`; the call
  costs one activation and one read of storage, and the room's `OnCreate` still runs when a member
  creates it later.
- `SendAsync` returns a `RoomCommandResult`: `Status`, `Code`, `Reason`, and the handler's return
  value in `Data` (read it with `Data.As<T>()`). A rejection or a failure in the room is a result
  with the same codes a member gets, not an exception. An exception from Orleans (a timeout, a lost
  silo) means you cannot know whether the command ran.
- Pass a `commandId` to make a retry safe: the room remembers the id of a command that succeeded,
  like a member's, and answers a retry with the first result. All server code that sends to a
  room shares its ids, so use unique ones, such as a GUID or the id of the payment. The room
  remembers ids only within limits, shared with its members' commands:
  - The room is sure to remember an id for `DedupWindow`, as long as fewer than `DedupCapacity`
    newer ids came after it. Past that a retry *may* run again: ids are dropped in whole blocks,
    so some last longer, but none is promised. Use a fresh id for every new operation, even after
    the window has passed, and never reuse one to mean something else.
  - A result over 16 KiB, or one pushed out of the 2 MiB the room keeps for results, is not kept.
    A retry of that command answers `unavailable` and does not run.
  - Closing the room forgets every id. Without an incarnation (below), a retry after the room was
    closed and created again at the same address runs in the new room.
- Pass an `incarnation` to bind a command, and its retries, to one creation of the room. A room
  closed and created again at the same address since then answers `stale-room` and runs nothing.
  The incarnation comes from `RoomCommandResult.Incarnation` of an earlier command that succeeded,
  or from the room itself: `RoomGrain.Incarnation` is the id of the room's current creation, which
  a handler can return or the app can store, for example with the game in its database. Use it
  for a command that must never reach a later room, such as `admin-close` or a payment.
- The cancellation token only stops the wait. A token canceled before the call writes no payload
  and sends nothing. The room is never interrupted in the middle of a command, so once sent it may
  still run; retry with the same command id and incarnation.
- `Post` is one-way: it returns once the call is handed to Orleans, the room sends no reply, and
  nothing tells you the outcome. The handler's return value is not written. Use it for notices
  where a lost or a repeated one does no harm.
- The payload is written with the `IRoomSerializer` of the caller's host. If you replace the
  serializer on the silos, register the same one as a singleton `IRoomSerializer` on your Orleans
  clients too.

### A step around every command

Some things have to happen for every command: an entry in an audit log, a limit for each player on a
costly command, a trace, a check that applies to every handler. Write them once, in a step that runs
around the handler, and no handler has to remember to call them. There are two places for it, and a
room can use both.

**In the room**, override `AroundCommand`. It has the room's state and everything a handler can do,
so it is the place for anything that belongs to one room, such as a limit:

```csharp
private static readonly TimeSpan s_analysisWait = TimeSpan.FromSeconds(10);

// Not part of State: it is not saved, and a room that was deactivated starts with an empty one.
private readonly Dictionary<PlayerId, DateTimeOffset> _lastAnalysis = [];

protected override Task<object?> AroundCommand(CommandContext command, Func<CommandContext, Task<object?>> next)
{
    if (command.Name == "analyse")
    {
        DateTimeOffset now = Now;
        if (_lastAnalysis.TryGetValue(command.Sender, out DateTimeOffset last) && now - last < s_analysisWait)
        {
            Reject("One analysis every ten seconds.", "too-many");
        }

        // An entry older than the wait decides nothing any more. Dropping those here keeps the dictionary to
        // the players who asked in the last ten seconds, however many come and go while the room is active.
        // (A Dictionary allows Remove while it is enumerated.)
        foreach ((PlayerId player, DateTimeOffset asked) in _lastAnalysis)
        {
            if (now - asked >= s_analysisWait)
            {
                _lastAnalysis.Remove(player);
            }
        }

        _lastAnalysis[command.Sender] = now;
    }

    return next(command);   // the handler
}
```

What a step keeps in a field has to be bounded like this: a room can stay active for days while players
come and go, and the member limit bounds who is in the room at one time, not who has ever been.

A base class that several room types share gives them one such step.

**For every room type, or for one**, register a filter on the silo. It knows nothing of a room's
state, so it is the place for what applies across rooms, and a library can ship one:

```csharp
public sealed class AuditFilter(IAuditLog log) : IRoomCommandFilter
{
    public async Task<object?> InvokeAsync(CommandContext command, Func<CommandContext, Task<object?>> next)
    {
        object? result = await next(command);   // a Reject of the handler comes out of it as an exception
        await log.WriteAsync(command.Room, command.Sender, command.Name, command.Data.Raw);
        return result;
    }
}
```

```csharp
silo.AddGrainWire(gw => gw
    .AddCommandFilter<AuditFilter>()                 // every room type
    .AddCommandFilter<SlowCommandCheck>("chess"));   // one room type
```

Both run in the same place, and the same rules hold for both:

- **Inside the command, around the handler.** The step runs after the room's own checks (step 1) and
  after de-duplication (step 2), so it never sees a command from someone who is not a member, a
  command the handler's `Roles` or `From` refuse, an unknown command of a room without `OnCommand`,
  or a retry that the room answers from its record. It runs in the room's turn: the room handles
  nothing else while the step awaits something, exactly as for a handler.
- **`Reject` is a handler's `Reject`.** In the room, call `Reject(...)`; in a filter,
  `command.Reject(...)`. The sender gets the reason and the code, the state copy is restored, nothing
  is sent, and the command id is not remembered. Any other exception fails the command with
  `handler-error`, like one from a handler.
- **What it sends is sent only if the command commits.** `Broadcast` and `SendTo` (on the
  `CommandContext` in a filter) go into the command's outbox with the handler's events, in the order
  they were called, and are dropped when the handler rejects or throws, or when the save fails.
- **`next(command)` runs the rest** and returns what the handler returned. Return that, or something
  else to replace the reply's data. A step that does not call `next` ends the command without its
  handler: the command succeeds with what the step returned, commits, and is remembered for retries.
  Calling `next` twice throws `InvalidOperationException`: a handler runs at most once.
- **Await `next`.** The command is not over while a `next` that a step called still runs. A step that
  returns or throws before that (it did not await `next`, or stopped waiting for it, as with
  `WaitAsync` and a timeout) decides the reply, but the room stays in the command: it waits for what
  was started, logs a warning, and only then commits or undoes. What the handler changes and sends in
  that time belongs to this command and is kept or dropped with it. So a step cannot cut a handler
  short or free the room for the next command; to bound a handler, bound what the handler awaits.
- **Every command that runs goes through it**: a member's and one from the server (the sender is then
  `PlayerId.Server`, and `command.Member` is `null`), with a declared handler or through `OnCommand`
  (`command.HasHandler` is then `false`, and the name is whatever the client sent: do not use it as
  a metric's tag). Joins, the hooks, deadlines, `ExecuteAsync` and the notices of a
  [user channel](#a-channel-for-each-user) are not commands and do not go through it.
- **Order.** Filters run in the order they were added, whichever overload added them, the first
  outermost. The room's own `AroundCommand` runs after them, next to the handler. A filter type
  added twice runs once, at its first place.

What differs:

- **A filter is one instance for the whole silo**, registered as a singleton, and rooms run at the
  same time: it must be thread-safe, and it holds nothing per room. `AroundCommand` runs in its
  room alone and needs no locks.
- **A filter has no `State`.** It gets the command: `Room`, `Name`, `Sender`, `Member` (with role
  and presence), `Data`, `CommandId` and `HasHandler`.
- **The `CommandContext` belongs to its command.** What it says about the command can still be read
  afterwards, for a log. `Member`, `Broadcast` and `SendTo` throw once the command is over, and so
  does a `next` that was kept.

Things to know:

- **The step learns how the handler ended, not whether the command committed.** In a room with
  storage the save comes after the step, and can fail: the sender gets `not-committed`, and its retry
  runs the command and the step again. So an audit entry a filter writes to its own store can stand
  for a command that was not kept. What the step sends through the outbox is exact.
- **A step that catches what `next` throws and returns normally owns the outcome.** The command then
  succeeds and commits with whatever the handler had changed before it failed. Let the exception
  pass, or throw again, unless that is what you mean.
- **State and fields.** What `AroundCommand` changes in `State` is undone with the command. Fields
  of the room class or of a filter are not: a limit that counts in a field also counts the commands
  the handler rejected, which is usually what a limit wants.
- **With `RollbackMode.None`, reject before `next`.** Such a room trusts a rejection to have changed
  nothing. That holds for a rejection of the room's own code, the handler or `AroundCommand`, also
  when a filter puts a rejection of its own in its place. It does not hold for a rejection a step
  makes once the room's code has run: after `next` returned, after `AroundCommand` returned without
  calling the handler, or in place of another exception the handler or `AroundCommand` threw. The
  rejection then says nothing about the state: a room with storage reloads its saved state, and an
  in-memory room keeps what was changed and logs a warning.
- **Add the same filters on every silo.** A room runs the filters of the silo it is active on.
- **A filter whose services are missing stops the silo when it starts**, not at the first command.
- **A room with no filter and no `AroundCommand` pays nothing for this**: its commands take the path
  they took before.

An Orleans grain call filter (`IIncomingGrainCallFilter`) is something else: it wraps the call to
the grain, before the room's checks and outside its operation, so it cannot send through the outbox
and sees retries and refused commands. Use it for what belongs around the whole call.

## What a handler can do

| Call | Effect, once the command commits |
|---|---|
| `Broadcast(name, data, except: player)` | Sends an event to every member, optionally all but one. With `keep: true` the room also keeps it. See [Keeping events](#keeping-events). |
| `SendTo(player, name, data)` | Sends a private event to one member. It is ordered together with public events. With `keep: true` the room also keeps it, for that member only. |
| `Reject(reason, code)` | Ends the command now. Nothing is kept or sent. The caller gets `RejectedError`. |
| `UnknownCommand(name)` | In `OnCommand`: ends the command as one the room does not have. Nothing is kept or sent. The caller gets the `unknown-command` error. |
| `SetRole(player, role)` | Changes a member's role. Everyone is told. |
| `Kick(player, reason)` | Removes a member and tells their connections why. |
| `RemoveMember(player)` | Removes a member (for example because they gave up their seat). |
| `CloseRoom(reason)` | Tells everyone, then deletes the room. |
| `Schedule(name, dueAt)` / `CancelSchedule(name)` | Sets or cancels a named deadline. See below. |

Also available: `State`, `Members` (with role and presence), `FindMember(player)`, `RoomId`,
`RoomType` and `Now`.

`Kick`, `RemoveMember`, `SetRole` and the deadline calls take effect when the command commits,
so `Members` still shows the old picture inside the same handler.

## Hooks

Override these when you need them. Each has a sensible default.

| Hook | When | Default |
|---|---|---|
| `OnCreate(CreateContext)` | Someone asks to create the room. Read `context.Options`; return `Allow()` or `Deny(reason)`. | allow |
| `OnJoin(JoinContext)` | A new player asks to join. Return `Accept(role)` or `Reject(reason)`. | accept, no role |
| `OnRejoin(JoinContext)` | An existing member comes back. Use it for bans or revoked invites. The role is kept. A client sends the data it first joined with again at every rejoin, so a new version of a room must keep reading the old shape: the clients that reconnect after the deployment lose the room otherwise. | accept |
| `OnPresenceChanged(player, status)` | A member went online or started reconnecting. | nothing |
| `OnPlayerLeft(player, reason)` | A member's grace period ran out, just before they are removed. | nothing |
| `OnDeadline(name)` | A scheduled deadline is due. | nothing |
| `GetSnapshot(viewer)` | Builds what one player may see. Return less than `State` to hide information. | the whole state |

Hooks run through the same steps as commands: what they send is held back, and a hook that
throws changes nothing.

`OnPlayerLeft` is not called for `Kick` or `RemoveMember`: the handler that removed the member
already knows.

## Private state

`GetSnapshot(viewer)` is called once per player, so a card game returns only that player's hand:

```csharp
protected override object GetSnapshot(PlayerId viewer) =>
    new TableView(State.Table, State.Hands[viewer.Value], State.Hands.ToDictionary(h => h.Key, h => h.Value.Count));
```

Use `SendTo` for private events ("you drew the ace"). A player's private and public events arrive
in one ordered stream.

An operator who looks into a running room in the live room view sees what `GetInspectedState()`
returns. By default that is the whole `State`, private content included: every player's hand in a
card game, which is what an operator needs to find a bug in one, and the private messages of a chat
room that keeps them in its state. Return a copy without what an operator must not see, or `null` to
show no state at all:

```csharp
protected override object? GetInspectedState() =>
    new { State.Table, Hands = State.Hands.ToDictionary(h => h.Key, h => h.Value.Count) };
```

The chat sample's `ChatRoom` keeps its messages in the database, so its default shows only the
chat's kind, title and member names. `GetInspectedState` runs in the room's own turn, between its
operations, and its result is serialized with the room's serializer. It must not change the state
and cannot send anything. If it throws, the operator sees the error in place of the state, and the
room is not affected. A state over 256 KB is not shown, only its size, and is not serialized for a
look again for a minute: return something smaller.

## Presence and the grace period

Each member is **online** (at least one connection), **reconnecting** (no connection, grace
period running) or gone. When the grace period ends, `OnPlayerLeft` runs and the member is
removed. Other members are told at each step.

A player may have several tabs open. They stay online while any tab is connected.

## Keeping events

An event is sent and then gone: a client that was away gets the state as it is now (a snapshot),
not the events it missed. In a chat the events are the content, so a room can keep them. Pass
`keep: true`:

```csharp
[OnMessage("send")]
public MessageDto Send(PlayerId player, SendRequest request)
{
    MessageDto message = new(player.Value, request.Text, Now);
    Broadcast("message", message, keep: true);   // kept
    Broadcast("typing-stopped", player.Value);    // not kept
    return message;
}
```

- `Broadcast` and `SendTo` both take `keep`. It is `false` by default.
- A room has a history from its first kept event. There is no switch to turn on, and a room type
  that keeps nothing stores nothing and sends nothing for it.
- An event is kept when its command commits. A command that is rejected, throws or cannot be
  saved keeps nothing.
- The framework's own events (presence, the room closing) are never kept.

A client that comes back gets the kept events it missed through its ordinary event handlers: in
order, each once, marked as replayed. Then it gets the snapshot, then live events. This holds
after a reconnect, after lost events, after the room restarted, and for a player who was removed
and joins again. So a long absence needs no long `GracePeriod`: the member is removed when the
grace period ends, and when they join again their client is caught up with what was kept while
they were out.

One catch-up carries at most 100 events and 32 KiB of payload, and always at least one event. If
more was missed than that, or than is still kept, the client gets the newest ones and its
snapshot says there is a gap. A client can also read older kept events page by page. Both are in
the [client API](api-reference.md#kept-events); the messages are in the
[wire protocol](protocol.md). The [delivery sample](../samples/Delivery/README.md) shows it at work: kept
steps and positions that are not kept, a phone that catches up after a tunnel, private kept notes, and history read
after a reload.

### Who can read a kept event

A member can read a kept event when it was addressed to them: a `Broadcast` that did not except
them, or a `SendTo` to them.

- A member who joins later can read the public events kept before they joined. A room that must
  not allow that does not keep those events.
- A `Broadcast(..., except: sender, keep: true)` is not in the sender's history. A chat that
  wants the sender's own messages in their history broadcasts to everyone.
- A player who was removed and joins again is a member again and reads by the same rule.
- A `SendTo(player, ..., keep: true)` is kept for that player also when they are not in the room
  at the moment. Nothing is sent then; they read it when they join. That is how a member who
  was away past the grace period gets what was kept for them alone. Do not keep an event for a
  player who must not read it later.

### How much is kept

Three limits bound the history of a room type. They are set under `History` in the room's
[options](#options):

```csharp
silo.AddGrainWire(gw => gw.ConfigureRoom("chat", room => room.History.MaxEvents = 5000));
```

- `MaxEvents` (default 1,000): the newest this many kept events can be read. The count is exact.
- `MaxBytes` (default 1 MiB): the payload bytes kept. When the total is above it, the oldest
  stored block goes, so up to one block (64 events or 16 KiB) more can be held.
- `MaxAge` (default none): a kept event older than this cannot be read, and is deleted with its
  block.

Setting `MaxEvents` or `MaxBytes` below 1, or `MaxAge` to zero or less, throws
`ArgumentOutOfRangeException`.

### Where the history is stored

**With a storage provider**, the newest kept events (up to 64 events or 16 KiB of payload) are
saved inside the room record, by the same single write that saves the state. When that block is
full it is written once as a stored state of its own, named `grainwire-history-{number}`, under
the same grain id and the same provider. It is deleted when the limits push it out or the room
closes.

**Without a storage provider** the history lives in memory and ends with the room, which is when
its last member is gone. History that must outlive the people in a room needs a storage provider.

`CloseRoom` deletes the history.

## Deadlines

```csharp
Schedule("flag", TimeSpan.FromMinutes(5));

protected override Task OnDeadline(string name)
{
    if (name == "flag") { /* the clock ran out */ }
    return Task.CompletedTask;
}
```

A deadline is part of the room. In a persistent room it survives a restart; one that came due
while the room was not running fires as soon as the room runs again.

A deadline is removed only when `OnDeadline` succeeds and the result is saved. If the hook throws,
nothing it did is kept, the deadline stays, and it is tried again: after one second, then after
longer and longer waits up to a minute. Make `OnDeadline` safe to run again.

## Calling the room from elsewhere

To send the room a command from server code, use `IRoomCommands` (see
[Commands from the server](#commands-from-the-server)): it needs no grain interface of your own.
To change the room from your own grain methods instead (another grain calls in, say), wrap the
work in `ExecuteAsync`. Calling such a method activates the room even when it does not exist,
with an empty state. It gets the same copy, save, then send treatment as a command:

```csharp
public Task StartTournamentRound() => ExecuteAsync(() =>
{
    State.Round++;
    Broadcast("round-started", State.Round);
    return Task.CompletedTask;
});
```

Do not mark a room grain `[Reentrant]`, and do not add `[AlwaysInterleave]` or `[ReadOnly]`
methods to it. GrainWire refuses to start a silo that has one, because two operations could then
run at once.

## A channel for each user

Some things are for one user, not for a room: an invitation, a new message in a chat they are not
looking at, "your export is ready". A gateway with `UserChannels` on gives every player a channel
for those, and server code sends on it with `IRoomCommands`. To keep notices for users who have
nothing open, the channel needs a storage provider; without one they are dropped:

```csharp
builder.Services.AddGrainWireGateway(options => options.UserChannels = true);
silo.AddGrainWire(gw => gw.ConfigureUserChannels(channel => channel.StorageProvider = "notices"));

UserNoticeOutcome outcome = await rooms.SendToUserAsync(new PlayerId("bob"), "invite", new { game = "abc123" }, keep: true);
rooms.PostToUser(new PlayerId("bob"), "message", new { chatId, text }, keep: true); // one-way
```

The handlers go in the client's options, so that they see the notices kept while the user was
away, which arrive as the client connects:

```csharp
GrainWireClient client = await GrainWireClient.ConnectAsync(new GrainWireClientOptions
{
    Url = new Uri("wss://example.com/mqtt"),
    OnUserChannel = user => user.On<Invite>("invite", invite => ShowInvite(invite.Game)),  // .NET
});
```

```ts
const client = await connect({
  url: "wss://example.com/mqtt",
  onUserChannel: (user) => user.on<Invite>("invite", (invite) => showInvite(invite.game)), // browser
});
```

- **Every connection of the user gets it, and nobody else.** A client joins its channel as part of
  connecting, and again on every reconnect: there is nothing to create, join or leave, and a
  notice sent once `ConnectAsync` (`connect`) has returned reaches it. A client cannot join, read
  or send to another player's channel, and sends no commands to its own.
- **A notice for a user who has nothing open is dropped**, unless it is sent with `keep: true`.
  `SendToUserAsync` says what became of it: `Sent` (to at least one connection), `Kept` (nobody had
  it open, and it waits in the history) or `Dropped`. `PostToUser` does not wait to find out.
- **Kept notices are caught up on every join.** A new client gets the notices the channel still
  keeps, and a client that comes back gets what it missed, in order and marked as replayed, before
  anything live. One catch-up carries at most 100 notices and 32 KB; older ones are read with
  `GetHistoryAsync` (`history()`). A notice kept for a user who is reconnecting needs no storage.
  One for a user who has not been there since the grace period ended needs a storage provider for
  the channel; without one it is dropped, and `SendToUserAsync` says `Dropped`.
- **It is a room**, of the reserved type `$user`, one per player, with the usual grace period and
  history. It keeps less than a room does: the newest 100 notices, up to 64 KiB, for 7 days.
  `ConfigureAllRooms` applies to it too; change it with `ConfigureUserChannels`:

  ```csharp
  silo.AddGrainWire(gw => gw.ConfigureUserChannels(channel =>
  {
      channel.StorageProvider = "notices";             // keep notices for users who are away
      channel.History.MaxAge = TimeSpan.FromDays(30);
  }));
  ```
- **A notice is not de-duplicated.** There is no command id: a retry after an exception (a
  timeout, a lost silo) may deliver or keep it twice. A kept notice whose save fails throws
  `RoomNotCommittedException` when the channel read its storage back without it: nothing was sent
  or kept, and sending it again is safe. When storage may hold it all the same (the provider wrote
  and then failed, or could not be read back), it throws `RoomOutcomeUnknownException`: it was not
  sent, and sending it again may keep it twice.
- The name is an event name: not empty, and not starting with `$`. The player id is 1 to 256
  characters and not `PlayerId.Server`.

## Options

```csharp
silo.AddGrainWire(gw => gw
    .ConfigureAllRooms(room => room.GracePeriod = TimeSpan.FromSeconds(20))
    .ConfigureRoom("chess", room =>
    {
        room.StorageProvider = "games";
        room.GracePeriod = TimeSpan.FromSeconds(60);
    }));
```

| Option | Default | |
|---|---|---|
| `GracePeriod` | 30 s | How long a member may be without a connection before they are removed. |
| `MaxMembers` | 1000 | |
| `StorageProvider` | none | Name of an Orleans grain storage provider. Without it the room lives in memory only. |
| `Rollback` | `Copy` | `None` skips the copy. Only for large state whose handlers check everything before changing anything. |
| `LeaseTimeout` | 25 s | A gateway that has not been heard from for this long is treated as gone. |
| `DedupCapacity` / `DedupWindow` | 16,384 / 10 min | How many command ids the room remembers in all, and for how long, for safe retries. |
| `History.MaxEvents` | 1,000 | How many kept events can be read. See [How much is kept](#how-much-is-kept). |
| `History.MaxBytes` | 1 MiB | How many payload bytes of kept events are held. |
| `History.MaxAge` | none | How old a kept event may be and still be read. |

## Saving

**Without a storage provider** (the default) a room lives in memory. It stays alive while it
has members. If its server fails, the room is lost and clients are told (`onClosed`, reason
`lost`). When the last member is gone, the room ceases to exist, and its kept events with it. (A
[rules room](rules-services.md#departures) first tells its service who left.)

**With a storage provider**, the room is saved after every successful operation: the state, the
members and their roles, the newest remembered command ids, the deadlines, and the newest kept
events. If saving fails, the operation is undone and the caller gets the error `not-committed`.
Older kept events are stored apart from the room record; see
[Where the history is stored](#where-the-history-is-stored). So are older remembered command ids,
up to 128 to a stored state named `grainwire-dedup-{n}`, and older results, up to about 21 KiB in
base64 to a state named `grainwire-dedup-results-{n}`, so that what each save writes stays small
however busy the room is. A room reads the ids back at the first command with a command id after
it activates, and a state of results only for a retry whose result is in it.

After a restart, a persistent room carries on. Clients get a fresh snapshot without doing
anything, every member starts as "reconnecting", and the grace period starts over, so nobody is
removed because a server failed.

Presence, connections and event numbering are never saved. They start fresh every time the room
is activated.

A persistent room with no members stays in storage, with its kept events, until a handler calls
`CloseRoom`.

## The payload format

Payloads are JSON, written with System.Text.Json and camelCase names. Pass your own
`JsonSerializerOptions` with `gw.UseJson(options)`. A custom `IRoomSerializer` must also produce
JSON.

**MessagePack on the wire.** A client can have its messages in MessagePack, which is smaller, when
the gateway offers it:

```csharp
builder.Services.AddGrainWireGateway(options => options.MessagePack = true);
```

The client asks for it with `Format = WireFormat.MessagePack` (.NET) or `format: "msgpack"`
(TypeScript). A room does not notice. It reads and writes JSON as before, `RoomPayload.Raw` is JSON
whatever the client sent, and the gateway converts at the edge, so clients of both formats share a
room. What you should know when you turn it on:

- **It saves bytes, not work.** Small messages shrink the most: the `moved` event of the chess
  example in [the protocol](protocol.md#96-example) is 96 bytes in JSON and 65 in MessagePack.
  Payloads that are mostly long text shrink little, and payloads that are mostly fractions can
  grow, because every fraction takes 9 bytes. The gateway converts each event once, however many members
  get it, and each reply and snapshot once.
- **Numbers.** A number with a fraction or an exponent, or a whole number beyond 64 bits, travels as a
  double. Send a `decimal` with more than about 15 significant digits, or a 128-bit number, as a
  string.
- **The JSON must be valid.** JSON clients are sent what a serializer wrote as it is. When it is not
  valid JSON, or holds a number no double can hold (`1e400`) or an escape for half of a surrogate pair,
  it cannot be converted. The gateway then does not send that message to its MessagePack clients
  and logs an error with the room and the type of the message; the JSON clients still get it. After a
  lost event a client sees a gap and asks for a snapshot. A command whose reply is lost in this way
  was done, and its client reports the outcome as unknown. A kept event that cannot be converted does
  not hold up the others: a catch-up starts after it and tells of a gap, a page of history leaves out that
  event alone, and the error in the log names its type and history position.
