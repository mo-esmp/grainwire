# Agent Guidelines

GrainWire is real-time rooms for .NET 10 and .NET 11 (C# 14): MQTT 5 over WebSockets carries the
connections, and an Orleans 10 grain owns each room's state. A room developer writes one
`RoomGrain<TState>` with the room's rules; GrainWire handles topics, delivery across servers,
ordering, presence, reconnecting and recovery. [The design](docs/specs/2026-11-15-grainwire-design.md)
is the authority, and [ADR 0002](docs/adr/0002-implementation-notes.md) records where the code
differs from it.

## Map

| Path | What it holds |
|---|---|
| `src/GrainWire.Abstractions` | Package `GrainWire.Abstractions`: `RoomGrain<TState>` (the room pipeline), the room API (`RoomApi/`), identities (`RoomIdentity/`), the grain contracts and wire envelope (`Protocol/`), stored records (`Storage/`, with the history of kept events) and silo registration (`Hosting/`). Its internals are in `Internal/`, with the history log and its block stores. |
| `src/GrainWire.Server` | Package `GrainWire.Server`: the MQTT gateway for ASP.NET Core, on MqttWire's server, and the authenticators (`Authentication/`). Runs inside a silo or as a standalone Orleans client. Its internals are in `Internal/`. |
| `src/GrainWire.Client` | Package `GrainWire.Client`: the .NET client, on MqttWire's client, with no Orleans dependency. Its internals are in `Internal/`. |
| `src/GrainWire.Contracts` | Package `GrainWire.Contracts`: the attributes of a room contract (`[RoomContract]`, `[RoomCommand]`, `[RoomEvent]`), with no dependency, and the build target that writes a project's contracts as TypeScript (`build/`). `GrainWire.Abstractions` and `GrainWire.Client` depend on it. It carries the generator below. |
| `src/GrainWire.Contracts.Generators` | The source generator and analyzer for contracts (`netstandard2.0`, on Roslyn; not a package of its own): typed room proxies for `[RoomProxy]`, typed senders for `[ImplementsContract]`, the checks `GW0001` to `GW0019`, and the TypeScript text. A project inside the repository references it as an analyzer and imports the target by hand; a package reference brings both. |
| `src/GrainWire.Dashboard` | Package `GrainWire.Dashboard`: the live page of a cluster's active rooms and its HTTP API, for any ASP.NET Core host that is a silo or an Orleans client. The API, access and answer cache are in `Internal/`; the page (HTML, CSS and JavaScript modules, no build step) is in `page/`, embedded in the assembly. It reads what the silos' inspectors in `GrainWire.Abstractions` (`Internal/Inspection/`) answer. |
| `src/GrainWire.Rules` | Package `GrainWire.Rules`: rules rooms, whose rules run as an HTTP service in any language. `RulesRoomGrain` and `PresenceRulesRoomGrain`, `RulesOptions` and `AddRules`. Its internals are in `Internal/`: the client (slots, timeout, bounded read), the request writer and signer, the decision reader and its checks, the views. It references `GrainWire.Abstractions` only, and uses its public and protected API and one internal hook of `RoomGrain`, `HoldsEmptyRoom`, which keeps an in-memory room with no member until its departures are delivered. |
| `src/Shared` | Source linked into more than one package, not a project of its own: the MessagePack codec (`MessagePack/`), internal in `GrainWire.Server` and `GrainWire.Client`, and linked into the benchmark. |
| `clients/ts` | Package `@grainwire/client`: the browser client in TypeScript, on MQTT.js. Tests in `test/` (Vitest, fast-check). |
| `clients/dart` | Package `grainwire` (pub.dev): the client for Dart and Flutter, on `mqtt5_client`, which only `lib/src/transport/` names. Tests in `test/`, a Flutter app for the chess sample in `example/`. It has a version and a changelog of its own. |
| `clients/kotlin` | Package `dev.grainwire:grainwire-client` (Maven Central): the client for Android and the JVM, on the HiveMQ MQTT client, which only `HiveMqTransport` in `internal/` names. `GrainWireAsyncClient` is its face for Java. One coroutine lane owns the state of a client; the app's code never runs on it. Tests in `src/test`, one of them in Java, and an app in `src/shrunkApp` that a test runs after R8 has shrunk it. It has a version and a changelog of its own. |
| `clients/swift` | Package and module `GrainWire` (Swift Package Manager): the client for iOS, macOS and Linux, on SwiftNIO. Its MQTT part is our own: `MQTTPackets`, `MQTTHandler` and `MQTTTransport` in `Internal/`, the only files that name SwiftNIO. The actor `ClientCore`, on a queue of its own (`Lane`), owns the state of a client; the app's code never runs there. Tests in `Tests/GrainWireTests`. It has a version and a changelog of its own. |
| `clients/python` | Package `grainwire` (PyPI): the client for Python, on asyncio and `websockets`, which only `_connection.py` names; `_mqtt.py` has the part of MQTT 5 it needs. `ClientCore` owns the state of a client, and nothing in it waits. Every module but the package itself starts with an underscore: `__init__.py` is the public API. Tests in `tests/`. It has a version and a changelog of its own. |
| `clients/go` | Module `github.com/mo-esmp/grainwire/clients/go`, package `grainwire`: the client for Go, on `coder/websocket` and the packets of `paho.golang`, which only `connection.go` names. `core` owns the state of a client, behind one mutex; the app's code never runs with it held, and nothing in it waits. Tests beside the code, those without a server in virtual time (`testing/synctest`). It has a version and a changelog of its own. |
| `clients/rust` | Crate `grainwire` (crates.io): the client for Rust, on Tokio, `tokio-tungstenite` and rustls, which only `connection.rs` names; `mqtt.rs` has the part of MQTT 5 it needs. `Core` owns the state of a client, behind one lock; it wakes no reader and no caller while the lock is held, and nothing in it waits. What a room tells the app is a stream, `Updates`. Tests in `src/tests`, those without a server in Tokio's paused time. It has a version and a changelog of its own. |
| `clients/check-conformance.mjs` | The check, on the results of a client's test run, that a test ran and passed for every number in `docs/client-conformance.md`; its own tests are beside it. |
| `tests/GrainWire.Tests` | The .NET tests: the room pipeline through a fake gateway, persistence, the wire format, the gateway and failover on Orleans test clusters, the dashboard's API, and the .NET client (`Client/`). Shared rooms and fixtures are in `Support/`. |
| `tests/GrainWire.TestHost` | A server with fault injection that the TypeScript, Dart, Kotlin, Swift, Python, Go and Rust tests start. It compiles `tests/GrainWire.Tests/Support/TestRooms.cs` and `ContractRooms.cs` as linked files, and its build writes the contract of the test rooms to `clients/ts/test/generated/contracts.ts`, which is committed and which a .NET test compares with what the generator writes. |
| `tests/blazor-e2e` | The browser tests of the two Blazor WebAssembly clients (Playwright, a Node package outside the solution): they start the chess and chat servers and each client's development server, on ports of their own ([the design](docs/specs/2026-11-30-blazor-browser-test-design.md)). |
| `samples/Chess` | The chess sample: the room's contract (`Chess.Contracts`, whose build writes `Chess.WebClient/src/chess.contract.ts`), the server (`Chess.Server`), a browser client (`Chess.WebClient`) with its Playwright tests, the dashboard's among them, a Blazor WebAssembly client (`Chess.BlazorClient`), tested in `tests/blazor-e2e`, and a second server whose rules room calls a rules service in Python (`Chess.BridgeServer`, `rules-python/`, with its own tests). |
| `samples/Delivery` | The delivery sample, live tracking of an order through Amsterdam, which shows kept events (message retention): the contracts of an order's room and the city's (`Delivery.Contracts`, whose build writes `Delivery.WebClient/src/delivery.contract.ts`), the server with the tills' endpoints and the street map (`Delivery.Server`), the simulated couriers, shops and customers, who use only the .NET client and HTTP (`Delivery.Simulator`), a browser client with a 3D map (`Delivery.WebClient`, Three.js) with its Playwright tests, and the map data from OpenStreetMap with the scripts that make it (`map/`, its own licence). |
| `samples/Chat` | The chat sample: GrainWire inside an ordinary ASP.NET app with a database, a Web API, JWT sign-in and, in Development, the dashboard (`Chat.Server`), and a Blazor client (`Chat.BlazorClient`), tested in `tests/blazor-e2e`. |
| `samples/Nightjar` | The heist sample, a 3D game for two players who are told different things: the room's contract (`Nightjar.Contracts`, whose build writes `Nightjar.WebClient/src/nightjar.contract.ts`), the server with the rules in `Heist/` (`Nightjar.Server`), and a browser client on Three.js (`Nightjar.WebClient`) with its Playwright tests. `HeistGame.View` and `HeistGame.Tell` are the only ways anything leaves the rules: a secret must not reach the other side. |
| `bench/GrainWire.Bench` | The benchmark: a silo and two gateways in separate processes, with simulated players (`run`), and the idle-connection memory measurement against a bare WebSocket floor (`idle`, `floor-run`). It names no type of the MQTT server, so that it also builds against the last gateway on MQTTnet. |
| `tests/GrainWire.Bench.Tests` | Tests of the benchmark's own measuring code. |
| `docs` | The user docs, the wire protocol (`protocol.md`), its example messages (`protocol-golden/`) and ordering traces (`protocol-golden/ordering/`), what every client is tested for (`client-conformance.md`), the rules protocol (`rules-protocol.md`) and its example messages (`rules-golden/`), the guarantees, security, hosting and the benchmark reports (`benchmarks.md`, `step-0-idle-memory.md`, `step-7-measure-again.md`). |
| `site` | The website, grainwire.dev, on Astro and Starlight ([its README](site/README.md)): the home page and its 3D field of rooms and servers (`src/scene`, Three.js, no server), which is behind the other pages too, the pages about features, MqttWire, apps, fit, benchmarks and status, and the docs, which `scripts/docs.mjs` writes from `docs/*.md`, the clients' READMEs and `CHANGELOG.md` at each build, and from the copy of MqttWire's docs in `mqttwire/` (made by `npm run mqttwire`, never edited here). `scripts/docs-pages.mjs` lists the docs pages. |
| `skills` | The agent skills for developers who use the packages, one for each package that carries one: `grainwire-server` in `GrainWire.Server`, `grainwire-client` in `GrainWire.Client`. They are not guidelines for work in this repository. |
| `docs/specs`, `docs/plans`, `docs/adr` | Designs, implementation plans, decision records. [GrainWire on MqttWire](docs/specs/2026-11-19-grainwire-on-mqttwire-design.md) sets the next releases and the order of work. |
| `.github` | CI (`workflows/ci.yml`, and a workflow for each client but the .NET one, and one for the website) and the issue templates. |

## Commands

The solution holds the chess sample's page, which is compiled against the TypeScript client: in a fresh clone, build
that first (`cd clients/ts && npm ci && npm run build`).

```
dotnet build -c Release
dotnet test -c Release
dotnet test tests/GrainWire.Tests -c Release -f net11.0 --filter "FullyQualifiedName~RoomCoreTests"
dotnet pack -c Release -o artifacts
```

The TypeScript client (its integration tests start `tests/GrainWire.TestHost` and build it if needed):

```
cd clients/ts && npm ci && npm run typecheck && npm test
```

The Dart client (the Dart SDK comes with Flutter; the live tests start the same test host; the tests run on the Dart VM and
in Chrome, whose path `CHROME_EXECUTABLE` can name; the example needs Flutter):

```
cd clients/dart && dart pub get --no-example && dart format . && dart analyze lib test
cd clients/dart && dart test --file-reporter json:test-results.jsonl && node ../check-conformance.mjs test-results.jsonl
cd clients/dart && dart test -p chrome --file-reporter json:test-results-chrome.jsonl && node ../check-conformance.mjs test-results-chrome.jsonl
cd clients/dart/example && flutter pub get && flutter analyze && flutter test
```

The Kotlin client (a JDK 17 or later; the live tests start the same test host; `build` runs the check for Android 7.0 and
the tests):

```
cd clients/kotlin && ./gradlew build && node ../check-conformance.mjs build/test-results/test
```

The Swift client (Swift 6.2.3 or later; the live tests start the same test host). CI also runs its tests on macOS and in the
iOS simulator:

```
cd clients/swift && swift test --xunit-output test-results.xml && node ../check-conformance.mjs test-results-swift-testing.xml
```

The Python client (Python 3.11 or later, and [uv](https://docs.astral.sh/uv/); the live tests start the same test host). CI also
runs its tests on Windows:

```
cd clients/python && uv sync && uv run ruff format && uv run ruff check && uv run mypy && uv run pyright
cd clients/python && uv run pytest --junit-xml test-results.xml && node ../check-conformance.mjs test-results.xml
```

The Go client (Go 1.26 or later; the live tests start the same test host). CI also runs its tests on Windows:

```
cd clients/go && gofmt -w . && go vet ./... && go test -race -count=1 -json ./... > test-results.jsonl && node ../check-conformance.mjs test-results.jsonl
```

The Rust client (Rust 1.85 or later; the live tests start the same test host). CI also runs its tests on Windows:

```
cd clients/rust && cargo fmt && cargo clippy --all-targets -- -D warnings
cd clients/rust && cargo test > test-results.txt && node ../check-conformance.mjs test-results.txt
```

`npm run traces` in `clients/ts` writes `docs/protocol-golden/ordering/random.json` anew, after a change to the simulation or to
an ordering rule. `npm run test:conformance` there runs the tests and then checks that one ran and passed for every number
of `docs/client-conformance.md`. For the .NET client, and for the check itself (delete old results first):

```
dotnet test tests/GrainWire.Tests -c Release --logger "trx;LogFilePrefix=test-results"
node clients/check-conformance.mjs tests/GrainWire.Tests/TestResults/*.trx
node --test clients/check-conformance.test.mjs
```

The chess sample's browser tests (a game, and the dashboard the server maps at `/grainwire`) need `clients/ts`
built, and Playwright's Chromium once (`npx playwright install chromium`):

```
cd samples/Chess/Chess.WebClient && npm ci && npm run e2e
```

The same games against `Chess.BridgeServer`, whose rules run in Python, with signed requests; and the Python
service's own tests (python-chess, from `requirements.txt`, in a virtual environment):

```
cd samples/Chess/Chess.WebClient && PYTHON=<venv>/bin/python npm run e2e:bridge
cd samples/Chess/rules-python && python -m unittest
```

The delivery sample's browser tests (a customer in a tunnel, a kitchen run by hand, a visitor who rides, the map) need
the same:

```
cd samples/Delivery/Delivery.WebClient && npm ci && npm run e2e
```

The heist sample's browser tests (two browsers play a whole heist, about eight minutes without a graphics card) too:

```
cd samples/Nightjar/Nightjar.WebClient && npm ci && npm run e2e
```

The browser tests of the Blazor clients build the two samples' servers and clients themselves, and use the
same Chromium (`npm test` runs the tests alone, once the projects are built):

```
cd tests/blazor-e2e && npm ci && npm run e2e
```

The website (the build checks every link; its browser tests need Playwright's Chromium):

```
cd site && npm ci && npm run typecheck && npm run build
cd site && npm run e2e
```

The benchmarks (the remarks at the top of `bench/GrainWire.Bench/Program.cs` list every option):

```
dotnet run -c Release -f net10.0 --project bench/GrainWire.Bench -- run --rooms 5000 --members 1000 --seconds 30
dotnet run -c Release -f net10.0 --project bench/GrainWire.Bench -- run --runs 3
dotnet run -c Release -f net10.0 --project bench/GrainWire.Bench -- idle --connections 3000
dotnet run -c Release -f net10.0 --project bench/GrainWire.Bench -- floor-run --connections 3000
```

Every project builds for `net10.0` and `net11.0` with the .NET 11 SDK (`global.json`), in C# 14
(`Directory.Build.props`), except the contract generator (`netstandard2.0`). `dotnet test` runs every test on
both runtimes, one after the other, so the .NET 10 runtime is needed too; `dotnet run` needs `-f`. The server
that the TypeScript tests and the browser tests start runs on `net11.0`, or on what `GRAINWIRE_TEST_FRAMEWORK`
names. The build treats warnings as errors, and the Security category of the .NET analyzers is an error. Code
style in `.editorconfig` is not enforced by the build, so follow it by hand; the IDE shows it.

## Design

* Follow the .NET Framework Design Guidelines and library-design best practices.
* `internal` by default; a type becomes public only when a consumer needs it. Tests, the test host and `GrainWire.Server` reach internals through `InternalsVisibleTo`.
* Classes are `sealed` unless designed for inheritance. A change to a public API is a breaking change once it ships; until then, say it in `CHANGELOG.md`.
* **Both frameworks are built from one source** ([the design](docs/specs/2026-12-22-net11-target-amendment-design.md)). A code path for one framework only (`#if NET11_0_OR_GREATER`) in a package is a design decision: say so in a design, measure it on both runtimes and keep both paths tested. Runtime-async stays off: it does not work in Blazor WebAssembly, where the .NET client runs.
* **The contract generator stays on Roslyn 5.0.0**, the compiler of the first .NET 10 SDK. An older compiler does not load a generator built on a newer one, so raising it breaks the build of users with an older SDK.
* No new package dependency in the packages without the owner's approval; versions are pinned centrally in `Directory.Packages.props`.
* **A room processes one operation at a time.** `RoomGrain` is non-reentrant and refuses `[Reentrant]`, `[MayInterleave]`, `[AlwaysInterleave]` and `[ReadOnly]` at startup; framework timers do not interleave. Never weaken this: handlers rely on it to need no locks.
* **Commit, then publish.** A room sends nothing until its state is committed: a rejection, an exception or a failed save drops the outbox. Any new way for a room to send must go through the outbox. An event sent with `keep: true` joins the room's history in the same commit, so it is kept exactly when its command commits ([the design](docs/specs/2026-11-30-message-retention-design.md)). Restoring the state is automatic only in the default `RollbackMode.Copy`. With `RollbackMode.None` a rejection is trusted to have changed nothing (except the one `RoomPayload.As<T>()` throws for a payload it cannot read), so the handler must validate before it changes anything. After an exception, a room with storage reloads its last saved state, and an in-memory room keeps whatever the handler changed.
* **The room is the authority.** It re-checks membership, role and room identity on every command; the gateway's checks are a first filter, never the only one.
* **The clients behave the same.** `GrainWire.Client`, `@grainwire/client`, `grainwire` (Dart), `grainwire-client` (Kotlin), `GrainWire` (Swift), `grainwire` (Python), `grainwire` (Go) and `grainwire` (Rust) implement the same ordering, catch-up, sync, reconnect and retry rules. A fix in one is checked against the others, and fixed there too when they have the same fault. MessagePack is in the first two only, and `pause()` and `resume()` in the Dart, Kotlin, Swift, Python, Go and Rust clients only. A rule of ordering gets a trace in `docs/protocol-golden/ordering`, which the tests of every client run, and a behaviour that every client must have gets a number in `docs/client-conformance.md`, which the name of a test in each client starts with.
* **`docs/guarantees.md` is a promise to users.** A change that weakens one needs an issue and the owner's decision first.
* **The wire format is shared** by the gateway, the clients and clients others write from `docs/protocol.md`. A change to it updates `docs/protocol.md`, `docs/protocol-golden` and its MessagePack form in `docs/protocol-golden/msgpack` in the same change; the tests of every client read the JSON files, the .NET and the TypeScript tests the MessagePack ones.
* **The rules protocol is shared** by `GrainWire.Rules` and the rules services others write from `docs/rules-protocol.md`, as the wire format is with clients. A change to it updates `docs/rules-protocol.md` and `docs/rules-golden` in the same change; the .NET tests read those files. A change that would break a version 1 service is version 2.
* The gateway and the .NET client are on MqttWire ([the design](docs/specs/2026-11-19-grainwire-on-mqttwire-design.md), [ADR 0003](docs/adr/0003-mqttwire.md)). Keep MqttWire's types out of the public API. MQTTnet's client stays in the tests and the benchmark only, so that the gateway is checked by an MQTT implementation that is not MqttWire's.

## Concurrency and Async

* Grain code runs on the grain's scheduler: never `ConfigureAwait(false)`, `Task.Run` or a thread-pool callback that touches grain state inside a grain. `GrainWire.Client` is library code and uses `ConfigureAwait(false)`.
* Methods end in `Async`; `CancellationToken` is the last parameter; never `async void`, `.Result` or `.Wait()`.
* Every queue, backlog and pending set is bounded, and says what happens at the bound (see `BatchSequencer` and `DetachRetryQueue`). Orleans may deliver one-way calls out of order: never assume the order of two of them.

## Errors

* Malformed or unauthorized client input is a rejection or a refusal, never an exception that reaches the host.
* A room handler refuses a command with `Reject(...)`. An exception thrown by a handler fails the command: nothing it sent is published, and its state changes are undone as the room's `RollbackMode` says.
* Argument checks use the throw helpers: `ArgumentNullException.ThrowIfNull`, `ArgumentOutOfRangeException.ThrowIfNegative` and the like.

## Code Style

Follow `.editorconfig`; these supplement it:

* File-scoped namespaces. Public types of a package live in its root namespace (`GrainWire`, `GrainWire.Client`, `GrainWire.Dashboard`), whatever their folder; internal ones in `<Package>.Internal`.
* Primary constructors for services; constructor injection only.
* Name the type on the left and infer it on the right: no `var`, and target-typed `new` (`List<string> filters = [];`, `RoomState state = new();`).
* Private fields take `_`, private and internal static fields `s_`. No `this.`. Braces on every control statement; guard clauses and early return.
* Nullable reference types are on. No `!` without a comment saying why it is safe.
* Every public type and member has XML documentation, and so does any internal one whose signature does not say enough. Say what the signature cannot: what a `false` or a rejection means, what throws and why, whether a failed call changes state. A comment in the code says why, not what.
* TypeScript is `strict`, with `noUncheckedIndexedAccess`. `npm run typecheck` covers `src` and `test`.
* Kotlin follows the official code style with lines of 120, in explicit API mode; a warning fails the build. Every public member has documentation. The library uses nothing newer than Java 11 and Android 7.0 (API 24).
* Swift is in language mode 6, with the upcoming features `Package.swift` turns on, and has lines of 130 at most and no warnings. Every public member has documentation. No type of SwiftNIO is in the public API.
* Python follows the rules of `ruff` in `clients/python/pyproject.toml`, with lines of 120, and passes mypy in strict mode and pyright. Every public member has documentation. No type of `websockets` is in the public API.
* Go is what `gofmt` writes and `go vet` accepts, with lines of 130 at most. Every exported name has documentation. No type of `coder/websocket` or `paho.golang` is in the public API.
* Rust is what `cargo fmt` writes, with lines of 120, and passes clippy with its pedantic lints. It has no `unsafe` code. Every public item has documentation. No type of `tungstenite` or `rustls` is in the public API.
* Dart follows `clients/dart/analysis_options.yaml` (strict modes, lines of 120) and `dart format`. Every public member has documentation.

## Testing

* xUnit with its `Assert`, and hand-written fakes and scripts (`FakeGateway`, `ScriptedGateway`, `TestClient`); no mocking library.
* Test names are sentences that state the behaviour, e.g. `A_batch_that_never_arrives_is_skipped_after_a_short_wait_and_duplicates_are_dropped`.
* Test room behaviour through the grain interface with the fake gateway (`RoomCoreTests`): it is fast and needs no MQTT. Use the gateway and failover tests, on Orleans test clusters of two or more silos, only for what depends on real connections or on a silo or gateway stopping.
* The failure tests of design 7.16 (a failed save, a lost reply, a lost last event, a failed silo, a late disconnect) must keep passing.
* Every wait in a test is bounded (`WaitAsync` with a timeout), so a broken run fails instead of hanging the suite. No outcome may depend on the bound.
* Tests that share a cluster use its collection (`[Collection(GatewayCollection.Name)]`).
* A fix for a bug comes with a test that fails without it, in each client the fix touches.

## Benchmarks

* A performance or memory claim needs a run of `bench/GrainWire.Bench` before and after, on the same machine in the same session.
* Two versions are compared by the medians of three runs each (`run --runs 3`), with the same benchmark source on both sides. The older version is first run against itself; a difference smaller than that spread is not a result ([the method](docs/step-7-measure-again.md)).
* Bytes allocated are compared only between runs made with `DOTNET_GCDynamicAdaptationMode=0` in the environment. With the server collector's dynamic adaptation on, the runtime's count went backwards and stood still during runs of the old gateway; latencies and CPU time are taken from runs with the default collector.
* The memory an idle connection costs is measured with `idle`, against the `floor-run` floor, as the slope between two connection counts in fresh processes ([the method](docs/step-0-idle-memory.md)).
* A report (`docs/benchmarks.md`, `docs/step-0-idle-memory.md`, `docs/step-7-measure-again.md`) names the commit measured, the machine, the method and the run counts, and keeps every number it relies on.

## Build, CI & Docs

* Before every commit: `dotnet build -c Release` with 0 warnings and `dotnet test` green; for a change in `clients/ts`, `npm run typecheck` and `npm test` too; for one in `clients/dart`, `clients/kotlin`, `clients/swift`, `clients/python`, `clients/go` or `clients/rust`, its commands above. For a change to a sample, a client, the gateway or the dashboard, run the chess sample's browser tests, the delivery sample's and the browser tests of the Blazor clients (`tests/blazor-e2e`) as well: CI does not run them.
* CI runs on Linux (`.github/workflows/ci.yml`): the .NET build, tests and pack, for both frameworks, the conformance check on the .NET client's results, and that check's own tests. Every other client has a workflow of its own, with the conformance check too: `typescript.yml`, with the test host on each runtime, `dart.yml`, `kotlin.yml`, `swift.yml`, on macOS too, and `python.yml`, `go.yml` and `rust.yml`, on Windows too. On a pull request it runs only when the client or a file that all clients share changes (the protocol's golden files, `docs/client-conformance.md`, the check); on `main` also when the server changes. A server change that breaks a client therefore shows only after the merge, unless the client's workflow is run by hand on the branch before (`gh workflow run go.yml --ref <branch>`). The browser tests of the samples run only locally. A change in `site`, `docs`, `CHANGELOG.md` or the README of a client runs `site.yml`, which builds the website and checks its links. A green run on Windows is not enough, since timing differs; check CI after every push.
* `docs/specs` is the authority. Code that has to diverge from a spec records it in `docs/adr` (or updates the spec) in the same pull request. A change to an approved design is written as a dated amendment design that names the section it amends.
* Keep these in step with the code in the same pull request:
  * `CHANGELOG.md`: an entry for every change a user can see, by package.
  * `docs/protocol.md` and `docs/protocol-golden`: whenever the wire format changes.
  * `docs/client-conformance.md`: whenever a behaviour that every client must have is added or changed, or the test host's control endpoints change.
  * `docs/rules-protocol.md` and `docs/rules-golden`: whenever what a rules room sends to its service, or accepts from it, changes; `docs/rules-services.md` whenever `RulesOptions` or what a rules room does changes.
  * `docs/rooms.md`, `docs/api-reference.md`: whenever the room or client API changes.
  * `docs/contracts.md`: whenever a contract attribute, what the generator writes, a check (`GW…`) or the TypeScript a .NET type becomes changes.
  * `docs/security.md`: whenever a limit, a default or a check changes.
  * `docs/dashboard.md`: whenever the dashboard's page, its API or who may open it changes.
  * `docs/clients.md`: whenever a client is added, or what it needs, where it comes from or what it leaves out changes. A new client also gets a page (`site/scripts/docs-pages.mjs`) and its code in the panel on the home page (`site/src/components/Trial.astro`).
  * `docs/dotnet-client.md`: whenever how an app uses `GrainWire.Client` changes.
  * `skills`: whenever an API, a default or a behaviour a skill names changes; compile its code against the change. A stale skill makes assistants write wrong code. Keep each under 150 lines: add only what an assistant gets wrong or has to search for, and leave the rest to the docs. `docs/agent-skills.md` lists them and says how to add them.
  * `README.md` and the `README.md` of `clients/ts`, `clients/dart`, `clients/kotlin`, `clients/swift`, `clients/python`, `clients/go` and `clients/rust`: whenever usage changes; the `CHANGELOG.md` of the last six too, for what a user of that package can see.
  * `site`: whenever what a page there says changes, such as a feature, a limit, a benchmark figure, the state of the packages or a sample. A new page in `docs` for users is added to `site/scripts/docs-pages.mjs`. A new version of MqttWire in `Directory.Packages.props` brings its docs along (`site/README.md`).

## Branches, Commits & Pull Requests

* Branch: `<kind>/<brief-title>`, kebab-case, where the kind is `feat`, `fix`, `samples`, `bench` or `docs`, e.g. `feat/room-command-fallback`.
* Commit message: one imperative sentence ending with a period, e.g. `Add an API reference for rooms and clients.`
* Commit only the files of the change; leave unrelated local files untracked.
* Pull request title: `#<IssueNumber> - <IssueTitle>`, e.g. `#10 - Step 7: measure GrainWire on MqttWire and write it up`; the squash commit on `main` takes it, with the PR number appended. The description links the issue with `Closes #<IssueNumber>`. A pull request without an issue takes one imperative sentence as its title.
* Answer each review comment in its thread. Resolve the thread when the change is pushed; leave it open when the answer is a disagreement or a deferral to another issue.
* Tags, GitHub releases and publishing to nuget.org, npm, pub.dev or Maven Central are the owner's call. Ask first. Nothing has been published yet.

## Code Review Rules

For the review of a pull request. Codex reads them on GitHub, where it reports P0 and P1 findings only.

* Read the linked issue (`Closes #<IssueNumber>`) and evaluate every acceptance criterion; without an issue, use the pull request's description. A missing or partly implemented requirement is P1.
* Trace authorization through the whole request: `IConnectionAuthenticator`, `Gateway`, then `RoomGrain`, which must itself check the membership, role, sender (`From`) and incarnation the request needs; for the dashboard, `DashboardAccess`. A missing check, or one that only the gateway makes, is P1.
* After every `await` or lock in `Gateway`, `RoomAttachments` and the clients, check what may have changed meanwhile: the connection closed, the member was kicked, the room was left and joined again. Acting on the old state is P1. Operations inside a `RoomGrain` do not interleave.
* Follow a success to the client. Once a command has committed, its reply, result and snapshot must be readable in JSON and in MessagePack, not an error, and hold nothing that player may not see (`GetSnapshot(viewer)`, `SendTo`, kept events). A fault here is P1.
* Check compatibility for what others build on: `docs/protocol.md`, `docs/rules-protocol.md`, and the `[Id]` members in `Storage/` and `Protocol/`, which saved rooms and older silos read. An unintended break is P1; so is a break of the public API that `CHANGELOG.md` does not mention.
* Look for tests that pass although the behaviour is wrong: a `FakeGateway` or `ScriptedGateway` that stands in for the faulty layer, an assertion that expects the wrong outcome, a test that is skipped. It is P1 when no other test covers the requirement.
* Follow a request whose reply is lost through pause, reconnect, rejoin and close. A command that can run twice, is sent after its deadline, or is reported as not sent although it may have run is P1.
* When one client has a fault, look for it in the others (`src/GrainWire.Client` and every folder of `clients/`), and name each one that has it.
* Follow a failure that repeats: a save, the rules service, a slow network, a kept event that cannot be converted. It is P1 when it blocks what comes after it, loses a kept event or lets a queue grow without a bound.
* Do not run or trigger tests; review the existing results. They are in the pull request's checks (`ci.yml`, and a workflow for each client the change touches). CI does not run the samples' browser tests or the benchmarks: their results are in the description. A change to Markdown files alone may start no run.
