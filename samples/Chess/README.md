# GrainWire chess sample

An online chess game: one server and two clients that can play each other.

- [`Chess.Contracts/ChessContract.cs`](Chess.Contracts/ChessContract.cs): the room's commands and events with
  their data, declared once as a [room contract](../../docs/contracts.md). The server and both clients are
  built against it, so a wrong name or a wrong field fails their build.
- [`Chess.Server/Game/ChessGameGrain.cs`](Chess.Server/Game/ChessGameGrain.cs): the game. Seats, turns, clocks, resigning and
  forfeits, in about 100 lines. The rules of chess come from the MIT-licensed
  [Gera.Chess](https://www.nuget.org/packages/Gera.Chess) library.
- [`Chess.WebClient/src/main.ts`](Chess.WebClient/src/main.ts): the browser client in TypeScript. It draws what the
  server sends and sends moves. Its types are in `src/chess.contract.ts`, which the build of `Chess.Contracts`
  writes.
- [`Chess.BlazorClient/Game/GameSession.cs`](Chess.BlazorClient/Game/GameSession.cs): the same client in Blazor
  WebAssembly, written against `GrainWire.Client`. See [The Blazor client](#the-blazor-client).

Everything else (connections, ordering, presence, reconnecting, saving) is GrainWire.

## Run it

You need the .NET 11 SDK and Node.js 20 or later. The projects are also built for .NET 10: with its runtime installed,
`-f net10.0` in the commands below runs them on it.

Build the browser client once (it is written into `Chess.Server/wwwroot`):

```bash
cd clients/ts && npm ci && npm run build
```

```bash
cd samples/Chess/Chess.WebClient && npm ci && npm run build
```

Start the server:

```bash
dotnet run -f net11.0 --project samples/Chess/Chess.Server
```

Open <http://localhost:5200>, create a game, and open the invite link in a second browser (or a
private window) under a different name. A third visitor watches.

Open <http://localhost:5200/?wire=msgpack> instead and the page asks the server for MessagePack in place of JSON
([docs/protocol.md](../../docs/protocol.md), section 9). The game is the same, and players in either format can play each
other; the browser's network tools show the difference.

Open <http://localhost:5200/grainwire/> to watch the games on the [dashboard](../../docs/dashboard.md): the
active games, what each one is doing, and one game's state (the position, the moves and the clocks), players and
deadlines. [`Program.cs`](Chess.Server/Program.cs) maps it only in Development, where it needs no sign-in. It shows
the whole state of every game; an app that keeps it in Production maps it with `RequireAuthorization(...)`.

## The Blazor client

`Chess.BlazorClient` is a second client for the same server. It runs in the browser as WebAssembly and uses
`GrainWire.Client`, the .NET client library, over the same WebSocket endpoint as the TypeScript client.

With the server running, start it in a second terminal:

```bash
dotnet run -f net11.0 --project samples/Chess/Chess.BlazorClient
```

Open <http://localhost:5202>. A game created in one client can be joined from the other: the invite id is
the last part of the address in both (`/g/<id>` here, `#/g/<id>` in the TypeScript client).

The server address is set in [`Chess.BlazorClient/wwwroot/appsettings.json`](Chess.BlazorClient/wwwroot/appsettings.json).

## Rules in Python

`Chess.BridgeServer` is a second server for the same clients, with the rules of the game written in Python.
Its room grain, [`ChessRoom`](Chess.BridgeServer/ChessRoom.cs), is one line: it derives from `RulesRoomGrain`
([rules rooms](../../docs/rules-services.md), the package `GrainWire.Rules`), and everything, including which
commands exist and who may send them, is decided by a rules service.

- [`Chess.BridgeServer/Program.cs`](Chess.BridgeServer/Program.cs): `AddRules("chess", ...)` points the room type at
  the service, from the settings `Rules:Url` (the full address, `http://localhost:5310/decide` by default),
  `Rules:TimeoutSeconds` (3), `Rules:MaxConcurrentCalls` (16) and `Rules:Secret` (none).
- [`rules-python/chess_rules.py`](rules-python/chess_rules.py): the game, as one function that takes the state
  and what happened and returns the new state and what to send. The contract it implements is
  [the rules protocol](../../docs/rules-protocol.md).

The grain still does everything GrainWire promises: one command at a time, nothing sent before the commit,
retries that never run twice, saving, and recovery. The Python service keeps no state, so it can be restarted
or run as several copies. If it fails or is too slow, the command is undone and the player gets an error.

Run it (after building the browser client as above). Start the rules service as described in
[`rules-python/README.md`](rules-python/README.md#run-it), then:

```bash
dotnet run -f net11.0 --project samples/Chess/Chess.BridgeServer
```

Open <http://localhost:5300>. It serves the same browser client. The Blazor client can use it too: set `Chess:ServerUrl`
in its [`appsettings.json`](Chess.BlazorClient/wwwroot/appsettings.json) to `ws://localhost:5300/mqtt`.

To sign the requests, give both sides the same secret of at least 32 characters: `RULES_SECRET` in the service's
environment, and `Rules:Secret` for the server (for example `--Rules:Secret=...` or the environment variable
`Rules__Secret`). The service then refuses unsigned requests.

`npm run e2e:bridge` in `Chess.WebClient/` plays the same browser games as `npm run e2e`, against this server,
with signed requests. It starts the rules service with `python` (set `PYTHON` to use another one, such as a
virtual environment's).

## One contract for all of them

[`IChessRoom`](Chess.Contracts/ChessContract.cs) declares the commands `move` and `resign` and the events
`started`, `moved` and `finished`.

- The server's room has `[ImplementsContract(typeof(IChessRoom))]`: its handlers are checked against the
  contract, and it sends with `BroadcastMoved(...)`, which the build writes.
- The Blazor client's [`ChessRoom`](Chess.BlazorClient/Game/ChessRoom.cs) is one line with
  `[RoomProxy(typeof(IChessRoom))]`; the build writes `chess.Move(...)`, `chess.OnMoved(...)` and the rest.
- The browser client joins with `client.join(ChessRoom, id)`, from
  [`chess.contract.ts`](Chess.WebClient/src/chess.contract.ts). `dotnet build samples/Chess/Chess.Contracts`
  writes that file again after a change to the contract; it is committed, so the page builds without it.

`Chess.BridgeServer` uses no contract, and speaks to the same clients: a contract changes nothing on the wire.

## Things to try

- **Drop a player.** Turn off one browser's network (DevTools → Network → Offline). The opponent
  sees "reconnecting…". Turn it back on: the game is back, with no reload.
- **Stay away for a minute.** After the 60-second grace period the absent player forfeits.
- **Play an illegal move.** The server refuses it and the board does not change.
- **Let the clock run out.** The flag falls on the server, even if nobody is connected.
- **Watch a game on the dashboard.** Open it at `/grainwire/`, find the game by a part of its id
  and open it. Each move shows in its state within a few seconds.

## What the sample leaves out

- **Real sign-in.** The name you type is trusted as your identity (GrainWire's development
  authenticator). A real app registers its own `IConnectionAuthenticator`, for example one that
  validates a JWT.
- **Durable storage.** Games are saved with Orleans' in-memory storage, so they survive a grain
  restart but not a server restart. Swap in any Orleans storage provider in `Program.cs`.
- **Chess niceties.** Pawns always promote to a queen in the UI, and there are no draw offers.

## Develop

`npm run dev` in `Chess.WebClient/` serves the site with hot reload and forwards `/mqtt` to the server on
port 5200. `npm run e2e` builds the site and plays a game in two real browsers with Playwright
(run `npx playwright install chromium` once first). It also runs the dashboard's tests,
[`dashboard.spec.ts`](Chess.WebClient/e2e/dashboard.spec.ts); `npm run e2e:bridge` leaves them out, since the
Python-rules server has no dashboard.

The Blazor client has the same test, [`chess.spec.ts`](../../tests/blazor-e2e/e2e/chess.spec.ts): `npm run e2e`
in `tests/blazor-e2e/` builds and starts the server and the Blazor client on ports of its own and plays the
game there (run `npm ci` once first; it uses the same Chromium).
