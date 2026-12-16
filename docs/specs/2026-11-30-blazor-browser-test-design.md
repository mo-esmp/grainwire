# An automated browser test of the Blazor clients

Date: 2026-11-30
Status: proposed by Claude together with its implementation, for
[issue #13](https://github.com/mo-esmp/grainwire/issues/13). The owner asked for the implementation directly, so
every decision here is Claude's and is the owner's to check in the pull request (section 7).
Amends:
- [GrainWire on MqttWire](2026-11-19-grainwire-on-mqttwire-design.md), point 5 of section 5.7, which has the
  Blazor client run by hand, and section 3, which left this test for later.
- [The chat sample](2026-11-19-chat-sample-design.md), "Tests", which says "No Playwright".

Amended 2026-12-16: CI no longer runs these tests, or the chess sample's browser test. Both run only on a
developer's machine, with the commands in `AGENTS.md` and `CONTRIBUTING.md`; the `blazor-samples` job of
section 4 and the `chess-sample` job were removed. Sections 1 and 6 still describe the tests as they were in CI.

## 1. Intent

`GrainWire.Client` is tested on .NET. In a browser it runs on WebAssembly, on one thread, with the browser's own
WebSocket, and nothing checks it there: the two Blazor clients are checked by hand, by playing a few moves in
two tabs and reloading one. This change has CI do that.

**Goals**

- A test in real browsers of each Blazor client, `Chess.BlazorClient` and `Chat.BlazorClient`, against its real
  server: two people, traffic both ways, a reload, and a dropped connection that comes back.
- It runs in CI on every pull request, and with one command on a developer's machine.
- It is cheap: no new package in the solution, no change to the samples, and a CI job that takes about as long
  as the chess sample's.

**Non-goals**

- A published (trimmed) build of the clients (section 3, approach 3).
- Browsers other than Chromium. The chess sample's test of the TypeScript client is Chromium only too.
- Every feature of the samples: groups in chat, dragging a piece in chess. The server rules have their own
  tests in `tests/GrainWire.Tests`, and the chess page's own behaviour is tested with the TypeScript client.
- A test of the two chess clients against each other.

**Anti-goal:** a test that passes or fails by timing. Every step waits for what the page shows, up to a bound,
and no step sleeps.

## 2. Constraints

- The samples keep their README: the client is served by its development server on one port and talks to the
  server on another, whose address it reads from `wwwroot/appsettings.json`.
- The chess server's default port is 5200, the chat server's and the chess bridge server's 5300, and the chess
  browser test uses 5210 and 5211. A developer may have any of them running.
- CI is Linux; most development is on Windows. The same commands must run on both.
- The chat server keeps its users in a database, and a user can register only once.

## 3. Approaches

**Which Playwright**

1. **The Node Playwright the chess sample already uses (chosen).** It starts and stops the servers itself
   (`webServer`), waits for the page instead of sleeping, and can cut one person's WebSocket, which the chess
   test already does. CI already installs Node and Chromium for it. It adds nothing to the solution.
2. **Playwright for .NET, in `tests/GrainWire.Tests`.** One language, but a new package in the test project, a
   PowerShell script to install the browser, hand-written starting and stopping of four processes, and a
   browser in the run of `dotnet test`, which today needs none.

**Where the tests live**

1. **One Node package for both clients, `tests/blazor-e2e` (chosen).** One `npm ci`, one browser, one CI job.
   It needs neither `clients/ts` nor the chess web page built, because it never opens the TypeScript client.
2. **Next to each sample.** The chess test could join `Chess.WebClient`'s package, but the chat sample has no
   Node package, so there would be two installs and two jobs for three tests.

**How the client is built and served**

1. **The Debug build, served by the client's development server with `dotnet run` (chosen).** It is what the
   README tells a reader to run, and what was checked by hand. It is the same runtime in the browser as a
   published build: the .NET interpreter on WebAssembly, on one thread.
2. **The sample's default ports.** No setting would have to change, but the run would fail, or worse talk to
   the wrong server, whenever a sample is already running.
3. **A published Release build behind a static file server.** Measured for `Chess.BlazorClient` on the
   machine of section 6: `dotnet publish -c Release` takes 14 s, and `_framework` is 14 MB in 147 files against
   28 MB in 428 files for the Debug build, so pages would load faster. It would also check that the client
   survives trimming, which nothing checks today. It needs a file server that answers `/g/<id>` with
   `index.html`, which the repository does not have, and trimming is a question about `GrainWire.Client`'s
   packaging, not about this issue. Left for an issue of its own if the owner wants it.

## 4. Design

**The package.** `tests/blazor-e2e`, private, with `@playwright/test`, `typescript` and `@types/node` as its
only dependencies. Its lock file pins the Playwright version of `samples/Chess/Chess.WebClient`, so one
downloaded Chromium serves both on a developer's machine.

| File | What it holds |
|---|---|
| `playwright.config.ts` | The four processes and the run's settings. |
| `e2e/sites.ts` | The addresses and ports of the run, in one place. |
| `e2e/visitor.ts` | One person: a browser context with its own storage, the client's settings, and a switch that cuts the connection. |
| `e2e/chess.spec.ts`, `e2e/chat.spec.ts` | The tests. |

**The processes.** Playwright starts four and stops them at the end: `Chess.Server` (5220), the development
server of `Chess.BlazorClient` (5222), `Chat.Server` (5230) and the development server of `Chat.BlazorClient`
(5232), each with `dotnet run --no-build --no-launch-profile`, on `127.0.0.1`, with their own Orleans ports.
`npm run build` builds the four projects first, one after another, so starting them does not build.

- The chat server gets its database and the allowed origin of the client through environment variables
  (`Chat__Database`, `Chat__ClientOrigins__0`), the settings the server already has.
- The database is a file in the package's folder, removed when a run starts. An in-memory SQLite database
  does not work: it is dropped when its last connection closes, and the server opens one for each request.
- Readiness is an HTTP answer: `/mqtt` on the chess server (it refuses a request that is not a WebSocket,
  which is an answer), `/api/chats` on the chat server (401), `/` on the two development servers.

**The client's settings.** The test answers the client's request for `appsettings.json` itself
(`context.route`), with the addresses of the run. The samples' files are not touched, and no test-only file is
shipped with a sample.

**The connection switch.** The .NET client's WebSocket in WebAssembly is the browser's WebSocket, so
Playwright's `routeWebSocket` sees it. `goOffline` closes the person's open socket and refuses new ones;
`goOnline` lets the client's own reconnect through. It is the switch of the chess test, moved to the browser
context so that it also covers a reloaded page.

**The tests.**

1. *Chess: two players play a game, one reloads and one drops, and both get the game back.* Alice creates a
   game and bob joins by the link. They play `1. f3 e5`; an illegal move is refused. Alice reloads and has her
   seat, the position and the move list again, and plays `2. g4` from the reloaded page. Bob's connection
   drops: alice sees "reconnecting…", bob the banner. He comes back without a reload and mates with `Qh4#`.
2. *Chess: a third visitor watches, and a link to a game that does not exist says so.* The watcher's role, a
   move seen by the watcher, a resignation that all three pages show, and the `room-not-found` answer.
3. *Chat: two users chat both ways, one reloads and one drops, and both get the chat back.* Two users sign
   up. Alice finds bob and writes; bob, with no chat open, gets the chat and its unread count through his
   inbox room, opens it and answers. Bob reloads: he is still signed in and has the history, receives a
   message live and sends one. Alice's connection drops, bob writes meanwhile, and she has the message when
   she is back.

Chess tests 1 and 2 follow the TypeScript client's tests step by step: the two pages use the same ids and
texts. The third TypeScript test, dragging, is about the page and is not repeated.

Each chat test signs up users with a random suffix, so tests do not depend on each other or on their order.

**CI.** A fourth job, `blazor-samples`: `npm ci`, the type check, the headless Chromium shell only
(`playwright install --with-deps --only-shell chromium`), the build, the tests. When a test fails, the job
uploads Playwright's trace of it; traces are recorded on CI only.

## 5. Documentation

- `AGENTS.md` and `CONTRIBUTING.md`: the folder, the command, the CI job.
- `samples/Chess/README.md` and `samples/Chat/README.md`: where the Blazor client's browser test is. The
  chat README no longer lists browser tests among what the sample leaves out.
- No entry in `CHANGELOG.md`: nothing a user of a package can see changes.

## 6. What it costs

On the development machine (Windows 11, .NET SDK 10.0.404, Node 24.20, Playwright 1.62.0), with the projects
built: `npm test` takes 35 s, of which about 15 s start the four processes; the three tests take 17 s to 22 s
each and run side by side. Four runs of each test in a row passed (12 of 12).

The time is the .NET runtime starting in the browser, not the client: measured with one page alone, the first
load in a browser context takes 3.0 s and a reload 1.6 s (214 requests), while connecting and creating a game
takes 0.7 s. The same steps in the TypeScript client's test take 1.4 s to 2.7 s for a whole test.

Three Chromium processes and seven pages, each with its own .NET runtime, run at once, next to two silos. One
local run died of memory when the machine had about 6 GB left to commit; `npx playwright test --workers 1`
runs the tests one after another on such a machine.

In CI (`ubuntu-latest`, the first run of
[pull request 25](https://github.com/mo-esmp/grainwire/pull/25), commit `bc30aa2`) the `blazor-samples` job
took 1 min 40 s: 14 s to install the headless shell, 42 s to build the four projects, and 34 s for the tests
(3 passed in 33.0 s, in two workers). The `chess-sample` job of the same run took 1 min 3 s, `dotnet`
1 min 16 s and `typescript` 1 min 9 s, and the jobs run side by side, so the pull request waits about 25 s
longer than before.

## 7. Proposed by Claude (owner to check)

1. Node Playwright, in one package under `tests/`, for both samples (section 3).
2. The Debug build on the development server, not a published build (section 3).
3. The reload and the dropped connection are both tested, in both samples. The issue asks for the reload; the
   drop is the path where the client's waits and timers matter most, and costs a few seconds.
4. The chess watcher test, which the issue does not ask for. It is the cheapest way to cover joining without
   a seat and the answer for a room that does not exist.
5. No retries, as in the chess sample's test: a test that fails once is looked at.
6. The folder is not in `GrainWire.slnx`. The solution has an `.esproj` for the chess web page because Visual
   Studio builds and runs that page; this package only holds tests.
7. The TypeScript files are indented by two spaces, as every TypeScript file in the repository is.
   `.editorconfig` names no TypeScript section, and its general default is four.
