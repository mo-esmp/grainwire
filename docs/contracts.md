# Room contracts

A room's commands and events are names in strings: `[OnMessage("move")]` and `Broadcast("moved", ...)` on the
server, `room.request("move", ...)` and `room.on("moved", ...)` in a client. A name spelled wrong on one side,
or a payload with another shape, shows only when the app runs.

A room contract declares them once, in a C# interface that the room and its clients share. After that a wrong
name or a wrong payload type fails the build: of the room, of a .NET client and of a TypeScript client.

Contracts are optional. Strings keep working everywhere, also in a room or a client that uses a contract, and
nothing changes on the wire: a client written from [the protocol](protocol.md) sees no difference. A contract and
the TypeScript written from it are the same for clients in JSON and in
[MessagePack](rooms.md#the-payload-format).

## Declare the contract

Put the contract in a project of its own that the server and the .NET clients reference. It needs the
`GrainWire.Contracts` package only, which has no dependencies. (`GrainWire.Server`, `GrainWire.Abstractions` and
`GrainWire.Client` bring that package with them, so the server and client projects need nothing more.)

```csharp
using GrainWire;

[RoomContract("chess", View = typeof(GameView))]
public interface IChessRoom
{
    [RoomCommand("move")]
    Task Move(MoveRequest request);

    [RoomCommand("resign")]
    Task Resign();

    [RoomEvent("moved")]
    void Moved(MovedEvent data);

    [RoomEvent("finished")]
    void Finished(FinishedEvent data);
}

public sealed record MoveRequest(string From, string To, string? Promotion = null);
public sealed record MovedEvent(string From, string To, string San, string Fen);
```

- `[RoomContract("chess")]` names the room type. `View` is the type the room returns from `GetSnapshot`; leave
  it out and clients get the view as raw JSON.
- A **command** is a method with `[RoomCommand(name)]`. It takes no parameter or one, the payload. What it
  returns says how a client sends it: `Task` waits for the outcome, `Task<T>` waits for the handler's result, and
  `void` sends without waiting for a reply.
- An **event** is a `void` method with `[RoomEvent(name)]`. It takes no parameter or one, the event's data.
- The names are the names on the wire, and are always written out. They follow the rule for command names:
  1 to 128 characters of `A-Z`, `a-z`, `0-9`, `_`, `.`, `~` and `-`.
- A contract may extend other interfaces; their commands and events are part of it.

Nothing implements the interface. It is a declaration that the build reads: a room's handlers also take the
sender and may be synchronous, and a client only listens to events.

## The room

```csharp
[RoomType("chess")]
[ImplementsContract(typeof(IChessRoom))]
public partial class ChessGameGrain : RoomGrain<GameState>
{
    [OnMessage("move", Roles = "white,black")]
    public void Move(PlayerId player, MoveRequest request)
    {
        ...
        BroadcastMoved(new MovedEvent(request.From, request.To, san, fen));
    }
}
```

`[ImplementsContract]` on a `partial` room does two things.

**It gives the room a typed sender for each event.** For the event method `Moved` the build writes
`BroadcastMoved(data, except, keep)` and `SendMovedTo(player, data, keep)`. They call `Broadcast` and `SendTo`
with the contract's name, so everything on [Rooms](rooms.md) about sending holds for them. They are `private` in
a `sealed` room and `protected` otherwise.

**It checks the room against the contract.** These fail the build:

- the room's `[RoomType]` is not the contract's;
- a command of the contract has no `[OnMessage]` handler that members may send. A handler is a method the room
  finds when it runs: an instance method of the room or one it inherits, so not a static method and not a
  private method of a base class. A room that overrides `OnCommand` is not asked for a handler of a command that
  has none, since the fallback takes it; a handler that only server code may send is still an error there,
  because the handler wins over the fallback and members would get `forbidden`;
- a handler takes a payload that [does not fit](#when-a-type-fits) the one the contract declares, or returns a
  result that does not fit for a command that returns `Task<T>`.

And these are warnings, which this repository and many others build as errors:

- a handler that members may send and the contract does not declare. Add it to the contract, or mark it
  `From = CommandSenders.Server` if only server code sends it;
- `Broadcast("name", ...)` or `SendTo(..., "name", ...)` with a constant name the contract does not declare, or
  with data that does not fit. So a room that keeps its string calls is checked too. The typed senders are
  checked the same way, for what the compiler lets through.

### When a type fits

A value fits where the contract declares a type when the other side can read it as that type:

- the compiler takes the one for the other without a conversion operator of your own: the same type, a derived
  one, a wider number, a list where a sequence is declared;
- the two are the same in JSON. A `byte[]` is an `IReadOnlyList<byte>` to the compiler, but it is written as
  one Base64 string and the list is read from an array of numbers, so the one does not fit the other. The same
  holds inside a collection (`List<byte[]>` for `IEnumerable<IReadOnlyList<byte>>`);
- a value that may be null does not go where the contract declares one that is not: a handler that returns
  `string?` for `Task<string>`, or a handler that takes `string` where the contract lets clients send `string?`.
  The other direction is fine. For the data of an event the check goes by what the compiler knows at the call,
  so a value that was tested for null fits. Code with nullable annotations off is not held to this.

A contract that declares `object` takes anything.

The check reads the types that are written down. A handler declared to return `IReadOnlyList<byte>` that hands
back a `byte[]` at run time is written by its run-time type, and no build can see that.

A handler may return more than the contract asks: for a `Task` or `void` command its result is not looked at.
Handlers for server code only (`From = CommandSenders.Server`) are not part of a contract; they stay on
[`IRoomCommands`](rooms.md#commands-from-the-server) with strings.

The room also checks itself when the silo starts, as it does for its other rules: the room type, and a handler
for every command. A silo does not start with a room that misses a command of its contract, also when the build
ran without the analyzer.

## The .NET client

```csharp
[RoomProxy(typeof(IChessRoom))]
public sealed partial class ChessRoom;
```

The build writes the rest of the class:

| Member | Purpose |
|---|---|
| `ChessRoom.JoinAsync(client, id, options, cancellationToken)` | Joins the room and returns the proxy. It is `client.JoinAsync<GameView>("chess", id, ...)`. |
| `new ChessRoom(room)` | A proxy over a `Room<GameView>` you joined yourself. |
| `chess.Room` | The room, for everything a contract does not cover: `OnSnapshot`, `OnPresence`, `Members`, `LeaveAsync`... |
| `ChessRoom.RoomType` | The constant `"chess"`. |
| `chess.Move(request, timeout, cancellationToken)` | One method for each command. For `Task` and `Task<T>` it is `Room.RequestAsync`, and fails as that does; for `void` it is `Room.Send`. |
| `chess.OnMoved(moved => ...)`, `chess.OnMoved((moved, meta) => ...)` | Two for each event: `Room.On` with the contract's name and data type, with and without the `EventMeta`. |

```csharp
ChessRoom chess = await ChessRoom.JoinAsync(client, gameId, new JoinOptions { Create = true });
chess.Room.OnSnapshot((view, info) => Render(view));
chess.OnMoved(moved => Apply(moved));
await chess.Move(new MoveRequest("e2", "e4"));
```

A proxy is a thin object over the room: joining the same room twice gives the same `Room`, and a handler added
through the proxy and one added with `Room.On` are called alike.

## The TypeScript client

Set one property in the project that declares the contracts:

```xml
<PropertyGroup>
  <GrainWireTypeScriptFile>../Chess.WebClient/src/chess.contract.ts</GrainWireTypeScriptFile>
</PropertyGroup>
```

Every build of that project writes the file (and leaves it alone when its text has not changed, so a watching
dev server is not woken). It holds an interface for every payload type the contracts reach, and for each
contract a type and a constant of the same name, taken from the interface's name without its `I`:

```ts
import { ChessRoom } from "./chess.contract";

const room = await client.join(ChessRoom, gameId);      // a TypedRoom<ChessRoom>
await room.request("move", { from: "e2", to: "e4" });   // a wrong name or shape is a compile error
room.on("moved", (moved) => apply(moved));              // moved is a MovedEvent
room.view;                                               // a GameView
```

`client.join` with a room definition returns a `TypedRoom`: the same `Room` object, whose `request`, `send` and
`on` take only the names the contract declares, with its payload, result and event types. Everything else on
the room is as it was. Commit the generated file, so that the page builds without building the server first.

### A contract project for several frameworks

A project with `<TargetFrameworks>net10.0;net11.0</TargetFrameworks>` compiles its contracts once for each framework,
and one of them writes the file: the first in the list. A build of all of them fails with `GW1003` when the contracts
make different TypeScript, because of an `#if` for example, and says which frameworks differ.

`GrainWireTypeScriptFramework` names the framework that writes the file instead:

```xml
<GrainWireTypeScriptFramework>net11.0</GrainWireTypeScriptFramework>
```

Set it in two cases. The contracts differ on purpose, and the file is to hold those of one framework; they are then not
compared. Or you often build for one framework alone (`dotnet run -f net11.0`, or a server for one framework that
references the project): such a build writes the file only when it is for that framework, and compares nothing.

### How .NET types are written

The types are written as the default serializer writes them (`System.Text.Json` with the web defaults, which is
what rooms and clients use unless you change it):

| .NET | TypeScript |
|---|---|
| A class, record or struct | An `interface` with its public properties (and public fields with `[JsonInclude]`), named in camelCase by the serializer's own rule |
| `[JsonPropertyName("x")]` | That name |
| `[JsonIgnore]` | Left out. With `Condition = WhenWritingNull` or `WhenWritingDefault` the property is optional |
| A nullable member (`string?`, `int?`) | Optional, and may be `null`: `note?: string \| null` |
| A nullable member that is `required` or has `[JsonRequired]` | Not optional: `note: string \| null`. The serializer refuses a payload without the key |
| `string`, `char`, `Guid`, `DateTime`, `DateTimeOffset`, `DateOnly`, `TimeOnly`, `TimeSpan`, `Uri`, `Version` | `string` |
| The number types | `number` |
| `bool` | `boolean` |
| An enum | Its numbers, as a constant object and a type of the same name; with `JsonStringEnumConverter`, a union of its names |
| An array, a list, a set, any `IEnumerable<T>` | `T[]` |
| `byte[]`, `Memory<byte>`, `ReadOnlyMemory<byte>` | `string` (Base64) |
| A dictionary with string keys | `{ [key: string]: T }` |
| `object`, `JsonElement`, a tuple, a type with its own `[JsonConverter]` | `unknown` |

A command result, an event's data or a view that may be `null` is typed `T | undefined`, because that is what
the client hands you for it.

What a build cannot see is not followed: serializer options an app sets in code (another naming policy,
converters added to the options) and polymorphic types (`[JsonDerivedType]`). If you use those for a type,
check its interface in the generated file.

## The checks

Errors:

| Id | Reported when |
|---|---|
| `GW0001` | `[RoomContract]` has a room type that is not a valid name. |
| `GW0002` | A command or an event has a name that is not valid. |
| `GW0003` | A member of a contract is not a method with `[RoomCommand]` or `[RoomEvent]`, or has both. |
| `GW0004` | A command is generic, takes more than one parameter or one by reference, or returns something other than `Task`, `Task<T>` or `void`. |
| `GW0005` | An event is generic, takes more than one parameter or one by reference, or does not return `void`. |
| `GW0006` | A contract declares a command or an event twice. |
| `GW0007` | Two members of a contract would give the proxy members with one name. |
| `GW0008` | A contract is generic. |
| `GW0009` | `[ImplementsContract]` or `[RoomProxy]` names a type that is not a contract. |
| `GW0010` | `[RoomProxy]` is on something other than a partial class. |
| `GW0011` | `[ImplementsContract]` is on something other than a partial class that derives from `RoomGrain<TState>`. |
| `GW0012` | A room's `[RoomType]` differs from its contract's. |
| `GW0013` | A room has no handler members may send for a command of its contract. |
| `GW0014` | A handler takes a payload that does not [fit](#when-a-type-fits) the one its contract declares. |
| `GW0015` | A handler returns a result that does not fit the one its contract declares. |

Warnings:

| Id | Reported when |
|---|---|
| `GW0016` | Members may send a command the room's contract does not declare. |
| `GW0017` | A room sends an event its contract does not declare. |
| `GW0018` | A room sends an event with data that does not fit what its contract declares. |
| `GW0019` | Two .NET types would be written as one TypeScript type. Only the first is written. |
| `GW1001` | `GrainWireTypeScriptFile` is set in a project that declares no contract. Nothing is written. |
| `GW1002` | `GrainWireTypeScriptFile` is set in a project where the generator did not run. Nothing is written. |

Errors of the build that writes the TypeScript file, in a project for
[several frameworks](#a-contract-project-for-several-frameworks):

| Id | Reported when |
|---|---|
| `GW1003` | The contracts make different TypeScript for two frameworks, and `GrainWireTypeScriptFramework` names none. |
| `GW1004` | `GrainWireTypeScriptFramework` names a framework the project does not build for. |

## What a contract does not cover

- Join data and the options a room is created with (`JoinOptions.Data`, `JoinOptions.Options`).
- The [user channel](rooms.md#a-channel-for-each-user).
- Commands that only server code sends.
- Roles: who may send a command stays with `[OnMessage(..., Roles = ...)]`, and the room answers `forbidden`.

## What it costs

Nothing while the app runs. A proxy method is one call of `Room.RequestAsync`, `Room.Send` or `Room.On` with a
constant name, a typed sender is one call of `Broadcast` or `SendTo`, and a `TypedRoom` is the `Room` itself: the
types are erased when TypeScript compiles. The check at start-up runs once for each room class.

The [chess sample](../samples/Chess/README.md) uses a contract in all three places:
[`ChessContract.cs`](../samples/Chess/Chess.Contracts/ChessContract.cs),
[`ChessGameGrain.cs`](../samples/Chess/Chess.Server/Game/ChessGameGrain.cs),
[`GameSession.cs`](../samples/Chess/Chess.BlazorClient/Game/GameSession.cs) and
[`main.ts`](../samples/Chess/Chess.WebClient/src/main.ts).
