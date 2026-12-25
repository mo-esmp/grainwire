# What every client is tested for

GrainWire has more than one client, and they behave the same. This page is how that is checked, and
what a new client has to pass. The rules themselves are in [the wire protocol](protocol.md).

There are three kinds of checks:

- **Example messages** ([`protocol-golden/`](protocol-golden/)): what the messages look like.
- **Ordering traces** ([`protocol-golden/ordering/`](protocol-golden/ordering/)): what arrives and
  when, and what the app must be given. They run without a server and without waiting.
- **Scenarios**: the numbered list below, run by each client's own tests.

## The numbered list

Each client has at least one test for each number, with the number at the start of the test's name:
`C07: repairs a gap in the middle of the stream`, `C07_Repairs_a_gap_in_the_middle_of_the_stream`
in C#, `test_C07_repairs_a_gap_in_the_middle_of_the_stream` in Python, the same with `Test_` in Go
and with `c07_` in Rust, or `C07 repairs a gap in the middle of the stream` in Kotlin and Swift.
`node clients/check-conformance.mjs <results>...` reads the results of a client's test run and
fails when no test ran for a number, or when one of its tests was skipped or failed. CI runs it after
the tests of each client. A number keeps its meaning: a scenario that is dropped leaves its number unused, and a new one takes the next.

### Against a real server

Run these against `tests/GrainWire.TestHost`, a server that loses messages and cuts connections when
told to (below). Room types and commands are those of `tests/GrainWire.Tests/Support/TestRooms.cs`.

| No. | What the client must do | How to bring it about |
|---|---|---|
| C01 | Join, send commands, and give the app the events in order. With the default QoS, and with QoS 2 for commands and the inbox. | Two players in a `counter`; 20 times `add`. |
| C02 | Complete a join only once the room has its first snapshot, also when that snapshot is lost. | `drop` one `$snapshot`, then join. |
| C03 | Report a refusal by the room and a failure as different errors, with code and reason; and a refused connection as a connect error. | `add-then-reject`, `add-then-throw`, an unknown room and command; a client id that is too short. |
| C04 | Follow the presence of others: reconnecting, back online, left. | Two players in `short-grace`; one closes. |
| C05 | Reconnect by itself, get the state back, and go on without giving an event twice. With both QoS settings of C01. | `disconnect` one of two players; `add` while it is away. |
| C06 | Notice that the last event was lost when the room goes quiet. | A short sync interval; `drop` one `changed`. |
| C07 | Repair a gap in the middle of the stream. | `drop` one `changed`, then `add` again. |
| C08 | Send a request again when its reply was lost, with the same command id: the command runs once. | A short retry interval; `drop` one `$reply`. |
| C09 | Report an unknown outcome, not a rejection, when no reply ever comes. | `drop` 1,000 `$reply`; a short request timeout. |
| C10 | Finish a request that was in flight when the connection was lost. | `add-async`, `drop` its `$reply`, `disconnect`. |
| C11 | Fail a request at once while there is no connection, and not queue it. | `disconnect` with a long reconnect delay. |
| C12 | Keep a player with two connections online while both reconnect. | Two clients of one player in `quick`; `disconnect` both. |
| C13 | Reconnect after the first delay, with a new token, when the server closes the connection because the token expired; the player keeps their seat. | A token provider that returns `expires-in-ms:1500` twice. |
| C14 | Close a room whose rejoin the room cannot read, and not try again. | `strict-return`, joined with data it cannot read later; `disconnect`. |
| C15 | Tell the app when it was kicked, when the room closed, and when the room is lost. | `kick`, `close`, and `deactivate` in a `counter`. |
| C16 | Follow a room with storage that restarted, without the app doing anything. | `deactivate` in a `pcounter`. |
| C17 | Stop following a room after leaving it. | Leave, then another player's `add`. |
| C18 | Give the app every kept event once and in order across a reconnect, and page back to older ones. | `say` before, during and after a `disconnect`; read the history. |
| C19 | Replay kept events that were lost on the way, before the snapshot that repairs the gap. | `drop` two `said`. |
| C20 | Get what was kept while the player was out of the room, when they had seen no kept event before. | `quiet`; stay away until removed; `say`. |
| C21 | Follow a room again after the player was removed while away. | `quick`; stay away until removed. |
| C22 | Give notices for the user to each of their connections from the moment it is connected. | `notify`, right after connecting. |
| C23 | Give a new client the notices kept while the user had nothing open, before live ones. | `notify` with `keep=true`, then connect. |
| C24 | Go on from the catch-up when a new client pages the user channel's history. | Three `notify` with `keep=true&pad=20000`. |

### Against a scripted server

These need a server, or a stand-in for the MQTT library, that sends what the test tells it to.

| No. | What the client must do |
|---|---|
| C25 | Connect to a server that names protocol version 1, once or more, and to one that names none. |
| C26 | Fail a first connection to a server that names another version, with an error that names both versions, before it subscribes to anything. Also when the server names version 1 beside it, before or after. |
| C27 | After a reconnect, close a connection to a server that names another version, and keep trying with the back-off until one speaks version 1. |
| C28 | Keep the reconnect delay it had reached when connections end soon after they are made, and start from the first delay again after one that lasted as long as the longest delay. |
| C29 | After a reconnect, join the rooms again first, and then send the unanswered commands again with their own command ids. |
| C30 | Hold a command back while its room is not joined again yet: one that waits for its reply, and one that is made meanwhile. Send it once the room is joined, and fail it when its own time is up first. |
| C31 | Leave a room whose join has an unknown outcome: no reply, or no snapshot after it. |
| C32 | Stay on its epoch when the snapshot that answers a sync is lost and a late one of an older epoch arrives in its place. |
| C35 | Not send a request again once its time is up, and report an unknown outcome. Let no app make that time longer than 5 minutes, since the server remembers a command for 10. Also when no timer ran in the meantime because the device slept or the app was paused, and the room is joined again before the first one does. |
| C36 | Not send a leave again once its room is joined anew, whether the app asked for the leave or it cleans up after a join of unknown outcome. |
| C37 | Fail a command without a reply (`noreply`) at once while its room is not joined on the current connection: in the moment the client is connected again, and while the join has to be tried again. Send it from the snapshot of the join on. |
| C38 | Fail a page of the user channel's history at once while the server of the current connection offers no user channel. |
| C39 | Drop a sync that waits for its reply when the connection ends: it is not sent on the next connection, and does not end the sync made there. |
| C40 | Drop a join of the user channel that was under way when the connection ended, when the next server offers no user channel. Join it again, from its place, once a server does. |
| C41 | When the app closes the client, report an unknown outcome for a command that was sent and has no reply yet, and that nothing was sent for one that was still held back. |
| C42 | Announce the largest packet it accepts, and take one of exactly that size. End the connection at a larger one, and reconnect. |
| C43 | Keep no more members of a room than a snapshot of the largest size it accepts could list, at 20 bytes and the length of the player's id and role for each, as the language counts it. Call the presence handlers for the others too, and count anew at each snapshot. |

### Files

| No. | What the client must do |
|---|---|
| C33 | Pass the ordering traces. |
| C34 | Read every message a server sends in `protocol-golden/`, and write its own as the `client-*.json` files show. |

## The test host

```
dotnet run -f net11.0 --project tests/GrainWire.TestHost -- --port 5080
```

The endpoint is `ws://127.0.0.1:5080/mqtt`, and `GET /health` answers `ok` once it is up. The user name
is the player's id. The password can be empty; `expires-in-ms:N` is a token that expires N ms after
the client connects with it. These are `POST` requests:

| Path | What it does |
|---|---|
| `/control/drop?clientId=…&type=…&count=N` | Loses the next N messages of that type (`t`) to that client. `count=0` ends it. |
| `/control/disconnect?clientId=…` | Cuts the client's connection, like a network failure. |
| `/control/fail-writes?roomId=…&on=true` | Makes saving fail for a room with storage. |
| `/control/notify?player=…&name=…&game=…&keep=…&pad=N` | Sends a notice to a user, `{"game": …, "pad": "xx…"}`; answers `Sent`, `Kept` or `Dropped`. |

## The ordering traces

A trace is what one client is told about one room, in order, and what it gives its app for it.

| File | What is in it |
|---|---|
| `stream.json` | Written by hand: snapshots, events, gaps, epochs and syncs ([section 5](protocol.md#5-what-a-client-must-do)). |
| `history.json` | Written by hand: kept events, the place and the catch-up ([section 5.1](protocol.md#51-kept-events)). |
| `handler-queue.json` | Written by hand, for a client that queues the calls of the app's handlers and drops them when the app falls behind (section 5.1, rule 6). Another client leaves it out. |
| `random.json` | 300 random runs of a room behind a network that loses, repeats and delays messages. Written by the TypeScript client's tests (`npm run traces` in `clients/ts`); not edited by hand. |

Each file is `{"about": …, "traces": […]}`. A trace has a `name`, its `steps`, and `options` where it
needs others than these:

| Option | Default | Meaning |
|---|---|---|
| `gapWaitMs` | 250 | How long to wait for a missing event before a sync. |
| `syncIntervalMs` | 15000 | A room that has been silent this long is checked with a sync. |
| `syncRetryMs` | 2000 | The least time between two syncs while the client is behind. |
| `maxBuffered` | 2000 | Events held while waiting for a missing one. The oldest is dropped. |
| `maxBufferedBytes` | 16777216 | The most bytes those events may have. The oldest is dropped, but one event is always held. |

A step happens at `ms`, counted from the moment the client starts to follow the room. It has at most
one of these:

| Field | What happens |
|---|---|
| `joined` | The join was accepted, and no snapshot has come yet. |
| `event` | An event arrives: `ri`, `se`, `seq`, and `h` when the room keeps it. `bytes` is the size it counts for; without it, 0. |
| `snapshot` | A snapshot arrives: `ri`, `se`, `at`, and `h`, `after`, `missed` (the `h` of each event) and `gap` where it has them. |
| `inSync` | The answer to a sync arrives: `in-sync`. |
| `resynced` | The answer to a sync arrives: `resynced`, with the reply's `ri`, `se` and `at` (none, for a reply that names no snapshot). |
| `notGiven` | Only in `handler-queue.json`: the app was not given the kept events from this position on. |
| none | Time passes: the client looks at the clock. |

`gives` is what the client does then, in order; without it, nothing:

| Entry | Meaning |
|---|---|
| `event i1/e1/5` | The app gets the event with this `ri`, `se` and `seq`. |
| `replayed 4` | The app gets the kept event at this history position, from a snapshot's catch-up. |
| `snapshot i1/e1/3` | The app gets the snapshot with this `ri`, `se` and `at`. With ` gap` behind it, the app is told that kept events may be missing. |
| `sync` | The client sends a sync. |

`current`, where a step has it, is what the client's next sync would name afterwards: `ri`, `se`, `seq`,
and `h`, which is absent when the client names no place.

**The clock.** The client looks at the clock every 10 ms: at 10, 20, 30 and so on, up to and
including the moment of the last step. At one moment, what arrives comes before the look at the clock. A look that has no step gives
nothing: a client that syncs too early fails the trace, as one that syncs too late does.
