# Declare a room's commands and events once (plan)

**Issue:** [#49](https://github.com/mo-esmp/grainwire/issues/49).

**Goal:** a room's commands and events are declared once, in a C# interface that the room and its clients share. A
name or a payload type that does not match fails the build: of the room, of a .NET client, and of a TypeScript
client. Strings keep working everywhere, and nothing changes on the wire.

```csharp
// Shared project (references GrainWire.Contracts only: no Orleans, no MQTT).
[RoomContract("chess", View = typeof(GameView))]
public interface IChessRoom
{
    [RoomCommand("move")]   Task Move(MoveRequest request);
    [RoomCommand("resign")] Task Resign();

    [RoomEvent("moved")]    void Moved(MovedEvent data);
    [RoomEvent("finished")] void Finished(FinishedEvent data);
}
```

```csharp
// Server: the build checks the handlers against the contract, and the events get typed senders.
[RoomType("chess")]
[ImplementsContract(typeof(IChessRoom))]
public partial class ChessGameGrain : RoomGrain<GameState>
{
    [OnMessage("move", Roles = "white,black")]
    public void Move(PlayerId player, MoveRequest request) { ...; BroadcastMoved(new MovedEvent(...)); }
}
```

```csharp
// .NET client: a typed room proxy.
[RoomProxy(typeof(IChessRoom))]
public sealed partial class ChessRoom;

ChessRoom chess = await ChessRoom.JoinAsync(client, id);
await chess.Move(new MoveRequest("e2", "e4"));
chess.OnMoved(moved => ...);
```

```ts
// Browser: types written by the contract project's build.
import { ChessRoom } from "./chess.contract.js";
const room = await client.join(ChessRoom, id);
await room.request("move", { from: "e2", to: "e4" });   // a wrong name or shape is a tsc error
room.on("moved", (moved) => ...);                         // moved is MovedEvent
```

**Base branch:** `main`. #50 (PR 63, command filters) changes the room's command pipeline; this change does not
touch it, so the two are independent. The shared file is `CHANGELOG.md`.

**Tech stack:** .NET 10, C# 14, Roslyn 5.0 (the compiler of the .NET 10 SDK), xUnit; TypeScript, Vitest.

## Decisions

1. **Where the contract lives: in an interface, in a project of the app's own, on a new package with no
   dependencies.** `GrainWire.Client` has no Orleans dependency and `GrainWire.Abstractions` is built on Orleans, so a
   contract both sides compile against cannot use a type of either. A new package, `GrainWire.Contracts`, holds three
   attributes and nothing else: `[RoomContract(type, View = ...)]` on the interface, `[RoomCommand(name)]` and
   `[RoomEvent(name)]` on its methods. `GrainWire.Abstractions` and `GrainWire.Client` both depend on it, so a
   project that has either already has the attributes and the build tools below.
   * A command is a method that returns `Task` (wait for the outcome), `Task<T>` (wait for the handler's result) or
     `void` (send without a reply, as `Room.Send` does), with no parameter or one, the payload.
   * An event is a `void` method with no parameter or one, the payload.
   * Names are written out (`"move"`), never derived from the method name: the wire names exist already, and third
     parties write clients from them.
   * The interface is a declaration only. Nothing implements it: a room's handlers also take the sender and may be
     synchronous, and a client cannot "implement" an event.
   * Rejected: descriptor objects (`static readonly RoomEvent<MovedEvent> Moved = new("moved")`) need no generator,
     but cannot name a handler (`[OnMessage]` takes a constant) and give no `room.Move(...)`. Attributes that the
     generator injects into each project would save the package, but two projects could then not share one contract.

2. **One source generator and one analyzer, in the `GrainWire.Contracts` package.** Project
   `src/GrainWire.Contracts.Generators` (`netstandard2.0`, as Roslyn requires), packed into `GrainWire.Contracts` under
   `analyzers/dotnet/cs`. One copy reaches every project, also one that references both the server and the client
   package (two packages each carrying it would generate everything twice).
   * **Client:** `[RoomProxy(typeof(IChessRoom))]` (in `GrainWire.Client`) on a `partial class` generates the proxy: a
     constructor over `Room<TView>`, the `Room` property (everything else a room has stays one step away), a static
     `JoinAsync(client, id, options, cancellationToken)`, one method per command (`timeout` and `cancellationToken`
     as on `RequestAsync`) and `On<Event>` per event, with and without `EventMeta`.
   * **Server:** `[ImplementsContract(typeof(IChessRoom))]` (in `GrainWire.Abstractions`) on a `partial` room
     generates `Broadcast<Event>(data, except, keep)` and `Send<Event>To(player, data, keep)`, which call `Broadcast`
     and `SendTo` with the contract's name.
   * **The analyzer** reports, as errors unless said otherwise:
     * a contract that is not well formed (a bad or repeated name, a member that is neither a command nor an event, a
       signature outside the rules above);
     * a room whose `[RoomType]` is not the contract's;
     * a contract command with no `[OnMessage]` handler that members may send (not checked in a room that overrides
       `OnCommand`), or whose handler takes another payload type or returns another result type;
     * (warning) a handler that members may send and the contract does not declare;
     * (warning) `Broadcast("name", ...)` or `SendTo(..., "name", ...)` with a constant name the contract does not
       declare, or with data of another type. So a room that keeps its string calls is checked too.
   * The room also checks itself when the silo starts (`RoomTypeInfo`, where the other checks of a room class are):
     the room type, and a handler for every command. A build without the analyzer still cannot ship a room that
     misses a command of its contract.
   * Rejected: scanning every referenced assembly for contracts and generating proxies unasked. It is the slow kind
     of generator (it reruns on every keystroke in the IDE), and an explicit `partial class` is what the logging,
     JSON and SignalR generators ask for too.

3. **TypeScript: the contract project's build writes one `.ts` file.** Setting
   `<GrainWireTypeScriptFile>../Chess.WebClient/src/chess.contract.ts</GrainWireTypeScriptFile>` in the project that
   declares the contract makes every build write that file (only when its text changes): an interface for every
   payload type the contracts reach, and per contract a type (`ChessRoom`: `view`, `commands`, `events`) and a
   constant of the same name that carries the room type.
   * `@grainwire/client` gets types only: `RoomContract`, `RoomDefinition<C>`, `TypedRoom<C>`, and an overload
     `client.join(definition, id, options)` that returns a `TypedRoom<C>`. A typed room is the same `Room` object;
     `request`, `send` and `on` take only the contract's names, with its payload and result types. The one runtime
     change is that `join` reads the room type from the definition.
   * Payload types are written as the default serializer (`System.Text.Json`, web defaults) writes them: camelCase
     with the serializer's own algorithm, `[JsonPropertyName]`, `[JsonIgnore]`, `[JsonInclude]`, enums as numbers or,
     with `JsonStringEnumConverter`, as names; a nullable member is optional and may be `null`; lists are arrays,
     dictionaries are index signatures, dates and GUIDs are strings; a type with a custom converter is `unknown`.
     Options an app sets in code are not visible to a build, and the doc says so.
   * **How the file gets to disk.** A generator may only add C# sources. The generator, which has the compiler's full
     view of the types (nullability, doc comments), adds the TypeScript as one comment-only source; a target in the
     package (`build/GrainWire.Contracts.targets`) turns on `EmitCompilerGeneratedFiles` for that project and copies
     the text out after the compile. No extra process, no extra dependency, and the file is current after every
     build, in the IDE too. A spike confirmed that the text survives MSBuild byte for byte.
   * Rejected: a `dotnet` tool that reads the built assembly. It needs either reflection with
     `MetadataLoadContext` (a new dependency, no doc comments, nullability by hand) or Roslyn shipped in the tool, a
     process start on every build, and a second package to publish.

4. **Strings keep working, and the two clients keep behaving the same, because nothing runs differently.** A proxy
   method is one call of `Room.RequestAsync`, `Room.Send` or `Room.On` with a constant name; a typed sender is one
   call of `Broadcast` or `SendTo`; a `TypedRoom` is a `Room`. Ordering, catch-up, retries and errors are the code
   they were. A room without `[ImplementsContract]`, and a client that never names a contract, change in nothing.

5. **The chess sample moves onto a contract**, as the proof and the example: a new `Chess.Contracts` project holds
   `IChessRoom` and the payload records (today the Blazor client keeps copies of the server's records, and the web
   client a third set by hand); the server's room, the Blazor client and the web client use it. The bridge server
   (rules in Python) and the chat sample stay on strings, to show that those still work.

6. **Not in this change:** typed join data and creation options; a contract for the user channel; polymorphic
   payloads (`[JsonDerivedType]`); contracts for commands that only server code sends (`From = Server`), which stay
   on `IRoomCommands` with strings.

## Performance and memory

* **Runtime: nothing is added to a hot path.** No file of the room pipeline, the gateway or the clients' ordering
  changes. A proxy is one object per joined room (a reference to the `Room`); its methods forward with constant
  strings and allocate what the string call allocates. Typed senders are private one-line methods the JIT inlines.
  The room's start-up check runs once per room class, with the reflection `RoomTypeInfo` already does. The browser
  client gains one `typeof` in `join`; the rest is erased by `tsc`. No benchmark claim is made, so none is run.
* **Build time.** The generator is incremental and finds its work through the compiler's attribute index
  (`ForAttributeWithMetadataName`); its models are value-equal, so typing anywhere else regenerates nothing. The
  analyzer registers nothing further in a compilation that has no `[ImplementsContract]` and no `[RoomContract]`.
  The TypeScript file is rewritten only when its text differs, so a watcher (Vite) is not woken by every build.

## Steps

1. `src/GrainWire.Contracts` (attributes, the targets file) and `src/GrainWire.Contracts.Generators` (models, the
   proxy and sender generators, the TypeScript writer, the analyzer); both in the solution; `Microsoft.CodeAnalysis.CSharp`
   5.0.0 pinned centrally, as a build-time reference of the generator and a reference of the tests.
2. `[ImplementsContract]` and the start-up check in `GrainWire.Abstractions`; `[RoomProxy]` in `GrainWire.Client`.
3. `@grainwire/client`: the contract types and the `join` overload.
4. Tests: the generator and analyzer through Roslyn's driver (each diagnostic, the generated text); a contract room
   in the test host, used through a generated proxy against a real gateway and from the TypeScript integration
   tests through the generated file; the TypeScript file checked against a copy both test suites read; type tests
   (`@ts-expect-error`) for wrong names and payloads; the start-up check.
5. The chess sample on `Chess.Contracts`.
6. Docs: a new `docs/contracts.md`; `docs/rooms.md`, `docs/api-reference.md`, `README.md`, `clients/ts/README.md`,
   `CHANGELOG.md`, `AGENTS.md` (the map), this plan as built in `docs/plans`.
7. All tests locally: `dotnet build -c Release` with 0 warnings, `dotnet test`, `npm run typecheck` and `npm test`,
   the chess browser tests and `tests/blazor-e2e`; a packed `GrainWire.Contracts` tried from a project outside the
   repository.

## As built

The plan held. What it did not foresee:

* **The TypeScript file from a package.** The target first turned `EmitCompilerGeneratedFiles` on as the targets
  file was read. That works for a project inside this repository, which imports the file before the SDK's own
  targets, and not for a package, whose targets are read after the compiler's have cleared
  `CompilerGeneratedFilesOutputPath`. Three projects outside the repository, on the packed packages, showed it. The
  two properties are now set by a target that runs before the compile, which works in both orders.
* **A contract that is removed.** The compiler never deletes a generated file it wrote earlier, so the target
  would have gone on copying the TypeScript of contracts that are gone. A project that sets
  `GrainWireTypeScriptFile` and declares no contract now gets a source without a TypeScript line; the target sees
  that, writes nothing and warns (`GW1001`). `GW1002` says that the generator did not run at all.
* **Doc comments without a documentation file.** The compiler hands a generator a type's documentation only in a
  project that writes a documentation file. The generator reads the `///` comments from the syntax when it gets
  none, so the TypeScript has its comments either way.
* **`null` results.** A reply without data reaches the browser client as `undefined`. A command result, an event's
  data and a view that may be null are written `T | undefined`; a nullable member of an object stays
  `name?: T | null`, which is what the serializer writes.
* **Generated documentation** names the user's types in `<c>` and not in `cref`, so that a project that checks its
  documentation comments gets no warning from a generated file.

Checked from outside the repository, with `GrainWire.Contracts`, `GrainWire.Server` and `GrainWire.Client` from the
packed packages: the generator and the analyzer reach a server project through `GrainWire.Server` and a client
project through `GrainWire.Client`; a wrong handler payload fails the build (`GW0014`); a build that changes
nothing does not touch the TypeScript file; and text with `;`, `%41`, `$(x)`, `@(y)` and quotes in a doc comment
arrives in the file as written.

## After the review of PR 64

The first review showed where the build-time promise had holes. What changed:

* **A type fits only when it is the same in JSON.** The analyzer asked the compiler whether one type converts to
  the other. A `byte[]` converts to `IReadOnlyList<byte>` and is written as a Base64 string where the other side
  reads an array. The shape a type has in JSON is now classified once (`WireShape`), for the TypeScript writer and
  the analyzer alike, and two types fit when the compiler converts them without an operator of the app's own and
  their shapes agree, also inside collections. The generated senders are checked too: the compiler takes a
  `byte[]` for their parameter, and the value is written as what it is.
* **Null is checked in the direction a value travels.** A handler that returns `string?` for `Task<string>` is an
  error, and so is one that takes `string` where the contract lets clients send `string?`. The data of an event is
  judged by the compiler's flow analysis at the call, so a value that was tested for null fits.
* **Handlers are found as the room finds them**: no static method, no private method of a base class.
* **`OnCommand` stands in only for a command without a handler**, at start-up as in the analyzer. A handler that
  only server code may send wins over the fallback, and members would get `forbidden`.
* **Keywords.** A symbol's name is the bare word, so `@event` was written back as `event`. Every identifier the
  generator writes goes through `Names.Identifier`; the test for it also found that the generated file's name
  took the `@`, which the compiler refuses.
* **`required` and `[JsonRequired]`** make a nullable member `name: T | null` in TypeScript, not optional.
* **`TypedRoom.request` and `send`** take the name and the payload as one list out of a union of lists, one for
  each command, so that a name that may be one of two commands goes with neither payload.

## For the owner to confirm in review

* A new package (`GrainWire.Contracts`) and a build-time reference to `Microsoft.CodeAnalysis.CSharp` in the
  generator project. The issue asks for a source generator, which needs both; neither adds a runtime dependency.
* The names: `RoomContract`, `RoomCommand`, `RoomEvent`, `ImplementsContract`, `RoomProxy`,
  `GrainWireTypeScriptFile`.
