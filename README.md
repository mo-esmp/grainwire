# GrainWire

[![CI](https://github.com/mo-esmp/GrainWire/actions/workflows/ci.yml/badge.svg)](https://github.com/mo-esmp/GrainWire/actions/workflows/ci.yml)

Real-time rooms for .NET. **MQTT** carries the connections; an **Orleans grain** owns each
room's state.

You write one class with your room's rules. GrainWire handles topics, delivery across servers,
ordering, presence, reconnecting, and recovery when something fails. It is for turn-based and
event-driven apps: board and card games, chat rooms, collaborative tools.

> **Status: preview.** The packages are not on NuGet or npm yet. The API may still change.

```csharp
[RoomType("chess")]
public class ChessGameGrain : RoomGrain<GameState>
{
    [OnMessage("move", Roles = "white,black")]
    public void Move(PlayerId player, MoveRequest request)
    {
        if (!State.IsLegal(player, request)) Reject("That move is not legal.");
        State.Apply(request);
        Broadcast("moved", request);     // sent only after the move is committed
    }
}
```

```ts
const client = await connect({ url: "wss://example.com/mqtt", token });
const room = await client.join<GameView>("chess", gameId);

room.onSnapshot((view) => render(view));              // after joining, reconnecting, or catching up
room.on("moved", (move) => applyMove(move));          // in order, each exactly once
room.onPresence((p) => showStatus(p.player, p.status)); // "online" | "reconnecting" | "left"

await room.request("move", { from: "e2", to: "e4" }); // resolves once the move is committed
```

## What you get

- **One grain per room.** State is isolated per room and changed one command at a time, so
  handlers need no locks.
- **Commit, then publish.** If a handler rejects, throws, or the save fails, the state is
  restored and nothing is sent. Clients never see a change the room later forgets.
- **Ordered events.** Each player gets one ordered stream per room, public and private events
  together, with no duplicates.
- **Presence and reconnection.** Others see a dropped player as "reconnecting". When they come
  back, even on another server, they get the current state. A quiet room is checked against the
  server, so a lost last message cannot leave a client stuck. A connection whose token expires is
  closed, and comes back at once with a fresh token, keeping its seat.
- **Kept events.** A handler keeps an event with `Broadcast("message", message, keep: true)`. A
  client that comes back gets the kept events it missed, in order and each once, before the
  current state, and can page back through older ones. The history is bounded by count, bytes
  and age.
- **Safe retries.** A request without a reply is re-sent with the same id and never runs twice.
- **Commands from your server code.** A Web API endpoint, a background job or another grain sends a
  room a command with `IRoomCommands`: `await rooms.SendAsync(new RoomAddress("chess", gameId), "admin-close")`.
  It runs through the same pipeline as a player's, but only in handlers marked
  `[OnMessage("admin-close", From = CommandSenders.Server)]`, which no client can reach.
- **A channel for each user.** With `UserChannels` on, server code sends one user a notice wherever
  they are, outside any room: `await rooms.SendToUserAsync(new PlayerId("bob"), "invite", invite)`.
  Every tab of that user gets it on `client.User` (`client.user`), joined as the client connects,
  and nobody else can. A notice sent with `keep: true` waits for a user who is away (with a storage
  provider for the channel, when they have nothing open) and reaches their next client.
- **Commands and events declared once.** A [room contract](docs/contracts.md) is a C# interface that names
  a room's commands and events with their types. The room is checked against it, a .NET client gets a typed
  proxy (`await chess.Move(request)`, `chess.OnMoved(...)`), and a TypeScript client gets types written by
  the build, so a wrong name or payload fails the build and not the game. It is optional: strings keep
  working, and nothing changes on the wire.
- **Recovery from server failures.** A saved room carries on from another server without
  anyone reconnecting, and nobody loses their seat because a server failed.
- **A live view of the rooms.** The dashboard charts what the rooms of a cluster do, names the commands
  used most, failing most and slowest, lists the rooms with the ones
  that are stuck or failing first, and opens one to show its state, members and latest problems.
  It is closed outside Development until you require authorization for it, and shows all of a
  room's state unless the room [hides part of it](docs/dashboard.md#it-shows-all-of-a-rooms-state).
- **Smaller messages when you want them.** Messages are JSON. With `MessagePack` on at the gateway, a
  client can ask for [MessagePack](docs/rooms.md#the-payload-format) instead (`Format`, `format`).
  Rooms and handlers stay the same, and clients of both formats share a room.
- **Two ways to host.** The MQTT endpoint runs inside your Orleans silo, or in separate gateway
  processes. Your room code is the same.

## Packages

| Package | For |
|---|---|
| `GrainWire.Server` (NuGet) | The host: the MQTT gateway, plus everything below. |
| `GrainWire.Abstractions` (NuGet) | Projects that only contain room grains: `RoomGrain<TState>` and silo registration. |
| `@grainwire/client` (npm) | Browsers. TypeScript, built on MQTT.js. |
| `GrainWire.Client` (NuGet) | .NET apps: desktop, mobile, services, bots, tests. Built on [MqttWire](https://github.com/mo-esmp/mqttwire); no Orleans dependency. |
| `grainwire` (pub.dev) | [Flutter and Dart](clients/dart/README.md) apps: Android, iOS, desktop, the web, servers. Built on mqtt5_client. |
| `dev.grainwire:grainwire-client` (Maven Central) | [Kotlin and Java](clients/kotlin/README.md) apps: Android, and servers and desktop apps on the JVM. Built on the HiveMQ MQTT client. |
| `GrainWire` (Swift package) | [Swift](clients/swift/README.md) apps: iOS and macOS, and services on Linux. Built on SwiftNIO. |
| `grainwire` (PyPI) | [Python](clients/python/README.md) programs: bots, services, tools and tests, on asyncio. Built on websockets. |
| `github.com/mo-esmp/grainwire/clients/go` (Go module) | [Go](clients/go/README.md) programs: services, bots, tools and load tests. Built on coder/websocket and the packets of paho.golang. |
| `grainwire` (crates.io) | [Rust](clients/rust/README.md) programs: services, bots, games and desktop apps, on Tokio. Built on tokio-tungstenite and rustls. |
| `GrainWire.Contracts` (NuGet) | A project that only declares [room contracts](docs/contracts.md), shared by a server and its clients. No dependencies. The packages above bring it, with the source generator and analyzer for contracts. |
| `GrainWire.Dashboard` (NuGet) | A live page of the active rooms of a cluster, and its HTTP API, for operators. In any host that is a silo or an Orleans client of the cluster. |
| `GrainWire.Rules` (NuGet) | [Rules rooms](docs/rules-services.md): a room whose rules run as an HTTP service in any language. One line of C# per room type. |

Requires .NET 10 or .NET 11, and Orleans 10. Each package has a build for both. The gateway's MQTT 5
layer is [MqttWire](https://github.com/mo-esmp/mqttwire), a connection server over WebSockets; the
[decision record](docs/adr/0003-mqttwire.md) says why, and what changed with it.

## Documentation

- [Getting started](docs/getting-started.md): a chat room in fifteen minutes
- [Agent skills](docs/agent-skills.md): what a coding assistant needs to use GrainWire and MqttWire
- [Rooms](docs/rooms.md): commands, commands from the server, a step around every command, hooks, roles, private state, kept events, deadlines, saving
- [Room contracts](docs/contracts.md): declare a room's commands and events once, for the room, .NET clients and TypeScript clients
- [Clients](docs/clients.md): which of the eight clients fits your app, and what differs
- [API reference](docs/api-reference.md): every room and client API, with its purpose
- [Guarantees](docs/guarantees.md): what is promised about ordering, delivery and commands
- [Security](docs/security.md): authentication, limits, a checklist for going live
- [Hosting](docs/hosting.md): one process, a cluster, or separate gateways
- [Metrics](docs/metrics.md): what a server reports, and how to read it
- [Dashboard](docs/dashboard.md): the live page of the active rooms, who may open it, and its API
- [Rules services](docs/rules-services.md): a room whose rules run as an HTTP service, in any language
- [Wire protocol](docs/protocol.md): for building other clients
- [What every client is tested for](docs/client-conformance.md): the scenarios and traces a client has to pass
- [Rules protocol](docs/rules-protocol.md): for building a rules service
- [Benchmarks](docs/benchmarks.md)
- [Chess sample](samples/Chess/README.md): a complete small game with a browser client
- [Chat sample](samples/Chat/README.md): private and group chat with a database, a Web API and a Blazor client
- [Delivery sample](samples/Delivery/README.md): dinner by bicycle through Amsterdam, live on a map, with a customer, a shop and a courier in one room
- [Heist sample](samples/Nightjar/README.md): a 3D game for two players who are told different things

## With a coding assistant

`GrainWire.Server` and `GrainWire.Client` each carry a small [agent skill](https://agentskills.io): what an assistant
needs to use the package well, and what is easy to get wrong. Until the packages are published, copy the folders of
[`skills`](skills) into your repository, to `.claude/skills` for Claude Code or `.agents/skills` for other assistants.
`grainwire-client` covers .NET and TypeScript, and points to the READMEs of the other clients. A skill is text your
assistant follows, so read it first.

Once the packages are on NuGet, `dotnet-package-skills install` copies the skills that match the versions you use.
[Agent skills](docs/agent-skills.md) has the commands, and what we measured.

## Limits of v1

- Rooms of up to about 1,000 members.
- Not for fast action games that need many state updates per second.
- Not an unbounded message log. A room can keep a bounded history of its events (1,000 events
  and 1 MiB by default); in a room without storage it ends with the room. An event that is not
  kept is not stored: a client that missed it catches up from a snapshot of the state.
- Clients for browsers (TypeScript), .NET, Flutter (Dart), Kotlin and Java, Swift, Python, Go, and Rust
  only. The [protocol](docs/protocol.md) is documented so that clients for other platforms can be written.

## Building

```bash
cd clients/ts && npm ci && npm run build && npm test && cd ../..
```

```bash
dotnet test
```

See [CONTRIBUTING.md](CONTRIBUTING.md).

## License

[MIT](LICENSE)
