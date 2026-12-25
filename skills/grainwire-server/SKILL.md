---
name: grainwire-server
description: Build real-time rooms (games, chat, auctions, collaboration) in .NET with GrainWire, where an Orleans grain owns each room and clients connect over MQTT. Use when writing or reviewing RoomGrain classes, AddGrainWire or AddGrainWireGateway hosting, sign-in, kept events, user notices or server commands with the GrainWire.Server or GrainWire.Abstractions package.
license: MIT
---

# GrainWire server

You write one class per room type, derived from `RoomGrain<TState>`. GrainWire does connections, topics, groups,
ordering, presence, reconnecting and retries. It is **not SignalR**: no hubs, connection ids, groups or
`Clients.All`. Do not write locks, timers, a list of connections or MQTT topics.

```csharp
using GrainWire;
using GrainWire.Server;

var builder = WebApplication.CreateBuilder(args);
builder.UseOrleans(silo =>
{
    silo.UseLocalhostClustering();                    // one server; use a real provider for more
    silo.AddMemoryGrainStorage("rooms");              // package Microsoft.Orleans.Persistence.Memory; lost at a restart
    silo.AddGrainWire(gw => gw
        .ConfigureRoom("quiz", room => room.StorageProvider = "rooms")            // without it a room is in memory only
        .ConfigureUserChannels(channel => channel.StorageProvider = "rooms"));    // only for kept user notices
});
builder.Services.AddSingleton<IConnectionAuthenticator, MyAuthenticator>();
builder.Services.AddGrainWireGateway(options => options.UserChannels = true);     // UserChannels is off by default
builder.Services.AddAuthentication().AddCookie();     // your app's own sign-in, for its HTTP endpoints
builder.Services.AddAuthorizationBuilder().AddPolicy("staff", policy => policy.RequireRole("staff"));

var app = builder.Build();
app.MapGrainWire();                                   // /mqtt; adds the WebSocket middleware itself
app.MapPost("/admin/quiz/{id}/close", async (string id, CloseRequest body, IRoomCommands rooms, CancellationToken ct) =>
{
    RoomCommandResult result = await rooms.SendAsync(new RoomAddress("quiz", id), "admin-close", body, cancellationToken: ct);
    return result.Code == "room-not-found" ? Results.NotFound()       // a command never creates a room
        : result.Status == GrainWire.Protocol.ReplyStatus.Ok ? Results.NoContent() : Results.Problem(result.Reason);
}).RequireAuthorization("staff");                     // the room trusts SendAsync, so the endpoint must check the caller
app.Run();

public sealed record CloseRequest(string Reason);
public sealed record AnswerRequest(string Text);

[GenerateSerializer]
public sealed class QuizState                         // parameterless constructor; [Id] on every member
{
    [Id(0)] public string Host { get; set; } = "";
    [Id(1)] public DateTimeOffset EndsAt { get; set; }
    [Id(2)] public Dictionary<string, string> Answers { get; set; } = [];
    [Id(3)] public bool Over { get; set; }
}

[RoomType("quiz")]
public sealed class QuizRoom : RoomGrain<QuizState>
{
    protected override Task<CreateResult> OnCreate(CreateContext context)
    {
        State.Host = context.Creator.Value;
        State.EndsAt = Now.AddMinutes(5);             // Now, never DateTime.UtcNow
        Schedule("end", State.EndsAt);                // a durable deadline, not a timer
        return Task.FromResult(CreateResult.Allow());
    }

    protected override Task<JoinResult> OnJoin(JoinContext context) =>    // may this player in, and as what
        Task.FromResult(JoinResult.Accept(context.Player.Value == State.Host ? "host" : "guest"));

    [OnMessage("answer", Roles = "guest")]
    public int Answer(PlayerId player, AnswerRequest request)             // the return value is the sender's reply
    {
        if (State.Over || Now >= State.EndsAt) Reject("The quiz is over.", "over");
        State.Answers[player.Value] = request.Text;
        SendTo(new PlayerId(State.Host), "answered", new { player = player.Value, request.Text });   // private
        Broadcast("count", State.Answers.Count);
        return State.Answers.Count;
    }

    [OnMessage("admin-close", From = CommandSenders.Server)]              // no client can send this one
    public void AdminClose(CloseRequest request) => CloseRoom(request.Reason);

    protected override Task OnDeadline(string name)                       // may run again after a failure
    {
        if (name == "end" && !State.Over)
        {
            State.Over = true;
            Broadcast("ended");
        }
        return Task.CompletedTask;
    }

    protected override object GetSnapshot(PlayerId viewer) =>             // the default sends the whole State to everyone
        new { State.EndsAt, State.Over, State.Answers.Count, Mine = State.Answers.GetValueOrDefault(viewer.Value) };
}
```

## What is easy to get wrong

- **A handler is a transaction.** Change `State`, call `Broadcast`/`SendTo`; all of it is kept and sent only if the
  handler ends normally and the save succeeds. `Reject(reason, code)` throws and undoes everything. Fields of the
  class and calls to other services are *not* undone. `Kick`, `SetRole` and the like show in `Members` after the
  commit.
- **A client that reconnects gets `GetSnapshot`, not the events it missed.** Put in the snapshot all it needs to draw
  the screen. When every event matters (chat messages), use `Broadcast(name, data, keep: true)`: missed ones are
  replayed, and older ones read back page by page. The history holds 1,000 events and 1 MiB by default
  (`room.History`). Do not combine `keep: true` with `except: sender`, or the sender's own history misses it.
- **Everybody in a room sees every member's player id and role**, in the presence that GrainWire sends. Hiding a name
  in `GetSnapshot` is not enough: when members must be anonymous to each other, make the player id an opaque value in
  the authenticator and pass the name in the claims.
- **Secrets leak through more than the snapshot**: event data, replies, `Reject` texts, and `GetInspectedState()`,
  which the dashboard shows and which is the whole `State` by default.
- **`Members` holds who is here now.** A player is removed after `GracePeriod` (30 s) offline, and joins anew through
  `OnJoin`. Keep what must outlast that (the leading bidder, a seat) in `State`, by player id.
- **Check access in `OnCreate`, `OnJoin` and `OnRejoin`.** By default every signed-in player may create and join any
  room whose id they know. `context.Claims` holds the claims from the authenticator; `context.Data` and
  `context.Options` are what the client sent, so do not trust them. `OnRejoin` cannot change the role.
- **A deadline fires only while its room is active.** A pending one keeps the room active, but after a restart of the
  server nothing wakes the room until someone joins or sends it a command; then it fires. If it must fire on time
  anyway, keep the due rooms in a store of your own and send each a `From = CommandSenders.Server` command at start.
- **Storage.** GrainWire brings no storage provider: add the package of any Orleans grain storage (ADO.NET, Redis,
  Azure...) in the Orleans version that GrainWire uses. A room with storage is saved at every successful command and
  stays stored until `CloseRoom`, also when empty. A room without storage ends with its last member.
- **Sign-in.** Without an `IConnectionAuthenticator` of yours any user name is accepted, and the app refuses to start
  in Production. Return `AuthenticationResult.Success(new PlayerId(sub), claims, expiresAt)` with the token's expiry:
  the connection is closed then, and the client comes back with a fresh token.
- **`IConnectionAuthenticator` guards the MQTT connections only.** `IRoomCommands` speaks as the server, which passes
  `From = CommandSenders.Server`: every HTTP endpoint that uses it needs an authorization of its own.
- **Reaching a user outside any room**: `rooms.SendToUserAsync(new PlayerId(id), "invite", data, keep: true)`. Without
  `keep`, or without storage for the user channel, it is dropped for a user who is away. The channel keeps 100
  notices, 64 KiB and 7 days by default (`channel.History`).
- **The gateway limits each connection**: 20 requests a second with a burst of 40, history pages and typing notices
  included (`rate-limited`), 64 KB for a payload, and 5 connections for a player. Set them on `AddGrainWireGateway`.

Names as constants or, better in a larger app, a `[RoomContract]` interface shared with the clients: a wrong name or
payload then fails the build (`docs/contracts.md`).

## More

Read only what the task needs, at `https://raw.githubusercontent.com/mo-esmp/grainwire/main/docs/`: `rooms.md`
(everything a room can do), `api-reference.md`, `security.md` (JWT and cookie sign-in, limits), `hosting.md`
(clusters, separate gateways), `contracts.md`, `rules-services.md`, `metrics.md`, `dashboard.md`. They describe the
latest source, which can be ahead of the installed package; the XML documentation beside the package's DLL matches it.
