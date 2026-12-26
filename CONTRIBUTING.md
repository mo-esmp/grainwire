# Contributing

Thanks for your interest in GrainWire. Issues and pull requests are welcome.

## Layout

| Path | What |
|---|---|
| `src/GrainWire.Abstractions` | Contracts, `RoomGrain<TState>` (the room pipeline), silo registration |
| `src/GrainWire.Server` | The MQTT gateway |
| `src/GrainWire.Client` | `GrainWire.Client`, the .NET client |
| `clients/ts` | `@grainwire/client`, the browser client |
| `clients/dart` | `grainwire`, the Dart and Flutter client |
| `clients/kotlin` | `grainwire-client`, the Kotlin and Java client |
| `clients/swift` | `GrainWire`, the Swift client |
| `clients/python` | `grainwire`, the Python client |
| `clients/go` | `grainwire`, the Go client |
| `clients/rust` | `grainwire`, the Rust client |
| `tests/GrainWire.Tests` | .NET tests: room pipeline, persistence, wire format, gateway, failover, the .NET client |
| `tests/GrainWire.TestHost` | A server with fault injection, used by the TypeScript, Dart, Kotlin, Swift, Python, Go and Rust tests |
| `tests/blazor-e2e` | The browser tests of the samples' Blazor clients |
| `samples/Chess` | The chess sample and its browser test |
| `bench/GrainWire.Bench` | The benchmark |
| `docs` | Documentation, the design, and decision records (`docs/adr`) |
| `site` | The website, grainwire.dev, which shows the pages of `docs` |

## Build and test

You need the .NET 11 SDK, the .NET 10 runtime with its ASP.NET Core (the .NET 10 SDK has both), and
Node.js 20 or later. `global.json` selects the .NET 11 SDK, which builds every project for .NET 10
and for .NET 11. The language version is fixed at C# 14, the newest that .NET 10 supports.

Build the TypeScript client once first: the chess sample's page, which is part of the solution, is compiled against it.

```bash
cd clients/ts && npm ci && npm run build && cd ../..
```

```bash
dotnet build -c Release
```

```bash
dotnet test
```

This runs every test on .NET 10 and then on .NET 11. `-f net11.0` runs them on one of the two.

The TypeScript tests start `tests/GrainWire.TestHost` themselves (and build it if needed):

```bash
cd clients/ts && npm ci && npm test
```

The host they start runs on .NET 11, and so do the servers of the browser tests below. Set
`GRAINWIRE_TEST_FRAMEWORK=net10.0` to run them on .NET 10.

The Dart client's tests do the same. They need the Dart SDK 3.14 or later, which Flutter brings, and Chrome for the last
command, which runs them again in a browser:

```bash
cd clients/dart && dart pub get --no-example && dart test && dart test -p chrome
```

So do the Kotlin client's. They need a JDK 17 or later:

```bash
cd clients/kotlin && ./gradlew build
```

The Swift client's, with Swift 6.2.3 or later:

```bash
cd clients/swift && swift test
```

The Python client's, with [uv](https://docs.astral.sh/uv/), which gets the Python it needs:

```bash
cd clients/python && uv run pytest
```

The Go client's, with Go 1.26 or later:

```bash
cd clients/go && go test ./...
```

And the Rust client's, with Rust 1.85 or later:

```bash
cd clients/rust && cargo test
```

The chess sample's browser test needs Playwright's Chromium once
(`npx playwright install chromium`):

```bash
cd samples/Chess/Chess.WebClient && npm ci && npm run e2e
```

The browser tests of the Blazor clients play chess and chat in the two samples' Blazor WebAssembly clients.
They build and start the servers and the clients themselves, and use the same Chromium:

```bash
cd tests/blazor-e2e && npm ci && npm run e2e
```

CI does not run the browser tests, so run them before a pull request that changes a sample, a client or the
gateway.

## What a change needs

- **Tests.** Most behaviour is tested through the grain interface with a fake gateway
  (`RoomCoreTests`), which is fast and needs no MQTT. Use the gateway and failover tests for
  anything that depends on real connections or on a server stopping.
- **The protocol.** If the wire format changes, update `docs/protocol.md` and the example
  messages in `docs/protocol-golden` in the same change. Both the .NET and the TypeScript tests
  read those files.
- **The guarantees.** `docs/guarantees.md` is a promise to users. A change that weakens one
  needs a discussion in an issue first.
- **Warnings are errors** in the .NET build.

## Design background

- [The design](docs/specs/2026-11-15-grainwire-design.md) explains why things are the way they are.
- [`docs/adr`](docs/adr) records what was learned while building it, including where the
  implementation differs from the design.
