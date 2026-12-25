# @grainwire/client

Browser client for [GrainWire](https://github.com/mo-esmp/grainwire): real-time rooms over MQTT,
with each room's state owned by an Orleans grain on the server.

```ts
import { connect, RejectedError, OutcomeUnknownError } from "@grainwire/client";

const client = await connect({ url: "wss://example.com/mqtt", token });
const room = await client.join<ChessView>("chess", gameId, { create: true });

room.onSnapshot((view) => render(view));               // after joining, reconnecting, or catching up
room.on<Move>("moved", (move) => applyMove(move));     // in order, each exactly once
room.onPresence((p) => showStatus(p.player, p.status)); // "online" | "reconnecting" | "left"
room.onClosed((c) => showClosed(c.reason));            // "closed" | "kicked" | "removed" | "lost"

try {
  await room.request("move", { from: "e2", to: "e4" }); // resolves once the move is committed
} catch (error) {
  if (error instanceof RejectedError) showMessage(error.reason);   // the room refused it; nothing changed
  else if (error instanceof OutcomeUnknownError) await room.sync(); // no reply in time: look at the state
  else throw error;
}
```

## What it does for you

- **Ordering.** Events of a room arrive in order, each exactly once, public and private together.
- **Catching up.** After a reconnect, a lost message, or a server restart, the room gets a fresh
  snapshot (`onSnapshot`) and events continue from there. A quiet room is checked against the
  server every 15 seconds, so a lost last event cannot leave you stuck.
- **Kept events.** When the room keeps events (`keep: true` on the server), the ones you missed
  are replayed to your `on(...)` handlers before the snapshot, in order, each once. Older ones
  can be read page by page with `room.history()`. See [Kept events](#kept-events).
- **Safe retries.** A request without a reply is re-sent with the same command id, so it never
  runs twice. If no reply arrives in time you get `OutcomeUnknownError`, never a false "rejected".
- **Reconnecting.** With back-off; rooms are re-joined and requests in flight are re-sent.
- **A channel for each user.** When the server has user channels, `client.user` gets the notices
  server code sends this user, outside any room. See [The user channel](#the-user-channel).
- **No offline queue.** While disconnected, `request()` and `send()` fail fast with
  `NotConnectedError`, so your UI can say so. After a reconnect `send()` fails in the same way until its room is
  joined again; `request()` waits for the room.

Events are not applied to `room.view` for you: `view` is the latest snapshot. Apply events to
your own state in the `on(...)` handlers, and replace it in `onSnapshot`.

## Typed rooms

The names and types above (`"moved"`, `Move`) are yours to keep right. When the server declares a
[room contract](https://github.com/mo-esmp/grainwire/blob/main/docs/contracts.md), its build writes them
as a TypeScript file, and `join` takes the room definition from that file in place of the room type:

```ts
import { ChessRoom } from "./chess.contract"; // written by the build of the project that declares the contract

const room = await client.join(ChessRoom, gameId, { create: true }); // a TypedRoom<ChessRoom>

await room.request("move", { from: "e2", to: "e4" }); // the payload must be a MoveRequest
room.on("moved", (moved) => applyMove(moved));        // moved is a MovedEvent
room.view;                                             // the contract's view type

await room.request("mvoe", { from: "e2", to: "e4" }); // error: "mvoe" is not a command of the contract
```

A `TypedRoom` is the same `Room` object, and behaves the same: only the types of `request`, `send` and `on`
differ, and they are gone once TypeScript has compiled. Joining with a string keeps working, also for the
same room. To send a name the contract does not declare, use the untyped room: `room as unknown as Room`.

## Kept events

A room can keep events, for example the messages of a chat. After a reconnect, a lost message, a
server restart, or joining again when you were removed, the kept events you missed arrive first,
then the snapshot, then live events.

```ts
room.on<Message>("message", (message, meta) => {
  // meta.h: the event's position in the room's history, when the room keeps the event
  // meta.replayed: true for an event you missed; meta.seq is then 0
  append(message, meta.h);
});

room.onSnapshot((view, info) => {
  render(view);
  if (info.historyGap) showLoadEarlier(); // kept events were missed and not replayed
});

const page = await room.history<Message>({ limit: 20 }); // { events: [{ name, h, data }], more }
for (const kept of page.events) showEarlier(kept.data, kept.h); // oldest first
if (page.more) showLoadEarlier();
```

- One catch-up carries at most 100 events and 32 KiB of payload. If you missed more than that,
  or more than the room still keeps, you get the newest ones and `info.historyGap` is `true`.
- `room.history()` returns a page. It does not call your `on(...)` handlers.
- `limit` is 1 to 100; without it the server returns 50, and fewer when their payloads are large.
  `before` returns the events before that history position.
- Without `before`, the calls follow one another: the first returns the kept events just before
  those the room has given you since you joined, and each further call the page before that, so
  nothing is returned twice.
- `more` is `true` when older kept events may still be read.
- `history()` throws `RangeError` for a `limit` outside 1 to 100 or a `before` below 1.
  Otherwise it fails like `request()`.

You read the kept events that were sent to you, including public ones kept before you joined.

## The user channel

When the gateway has `UserChannels` on, every player has a channel on which the server sends them
notices: an invitation, a message in a chat they are not looking at. `client.user` is that channel,
or `undefined` while the server of the current connection has none. The client joins it as part of
connecting (`connect()` resolves once it is joined) and again after every reconnect; you never join
or leave it.

```ts
const client = await connect({
  url: "wss://example.com/mqtt",
  // Called before the first connection: these handlers also get the notices kept while you were away.
  onUserChannel: (user) => {
    user.on<Invite>("invite", (invite, meta) => showInvite(invite.game, meta.replayed));
    user.onSnapshot(() => reloadNotifications()); // joined, or back after a reconnect
  },
});

const page = await client.user?.history<Invite>({ limit: 20 }); // older notices the server kept, oldest first
```

Only you get your notices. One the server did not keep reaches only the clients that have the
channel open at that moment. A kept one is replayed, before anything live, to the next client that
joins: a new one gets what the channel still keeps (up to 100 notices and 32 KB at a time, with
`historyGap` when there is more), and one that comes back gets what it missed. `history()` reads
older ones; it waits for the channel's first snapshot, so pages asked for at once continue from the
catch-up.

`join()` takes a room type and id of 1 to 128 characters of `A-Z a-z 0-9 _ . ~ -`, like the .NET
client, and rejects anything else with `RangeError`; the user channel cannot be joined as a room.

## MessagePack

Messages are JSON unless you ask for MessagePack:

```ts
const client = await connect({ url: "wss://example.com/mqtt", token, format: "msgpack" });
client.format; // "msgpack", or "json" when the server does not offer it
```

Your data and handlers stay the same. The server decides for each connection: its gateway must have
the option `MessagePack` on, and without it the client carries on in JSON.

- **What it saves.** Bytes, most for small messages: a chess move is 96 bytes in JSON and 65 in
  MessagePack. Payloads that are mostly long text shrink little, and payloads that are mostly fractions
  can grow, because every fraction takes 9 bytes.
- **What it costs.** The messages are read and written in JavaScript here, and not by the browser's
  built-in `JSON`. They are also harder to read in the browser's network tools.
- **Numbers** are what they are with JSON: a whole number beyond 2^53 arrives as the nearest number
  JavaScript has, as with `JSON.parse`. Have the server send such a value as a string. A whole number you
  send arrives with the digits `JSON.stringify` gives it, up to 64 bits, so a handler can read it as a `long`.
- **Text.** Half of a surrogate pair in a string is sent as U+FFFD.

The client asks with `gw-format=msgpack` in the query of `url`. A `url` that has a `gw-format` of its own
is left as it is. A `path` in the `mqtt` option takes the place of the URL's path and query, this
parameter included.

## Errors from `request()`

| Error | Meaning |
|---|---|
| `RejectedError` (`code`, `reason`) | The room refused the command. Nothing changed. |
| `RoomError` (`code`, `reason`) | It could not be processed (`handler-error`, `not-committed`, `room-not-found` ...). Nothing changed. |
| `OutcomeUnknownError` | No reply in time, or before the client was closed. The command may or may not have been applied. |
| `NotConnectedError` | Not sent: there is no connection right now, or, for `send()`, the room has not been joined again yet. |
| `NotSentError` | Not sent, and trying again would not help at once: the server takes no message at the QoS of `commandQos`, or 1,000 messages are waiting for a slow network already. Nothing changed. |
| `RoomClosedError` | The room is closed for this client. |

## Options

| Option | Default | |
|---|---|---|
| `url` | | The gateway endpoint, e.g. `wss://example.com/mqtt` |
| `token` | | Access token, or a function returning one (called again before each reconnect). When the server closes the connection because its token expired, the client reconnects at once, after `reconnectDelayMs`, with the token the function returns then |
| `username` | `"token"` | MQTT user name; its meaning is up to your server's authenticator |
| `clientId` | per-tab random id | Kept in `sessionStorage`, so a reconnect is recognised as the same tab |
| `syncIntervalMs` | 15000 | How long a room may be silent before it is checked against the server |
| `gapWaitMs` | 250 | How long to wait for a missing event before asking for a snapshot |
| `requestTimeoutMs` | 15000 | How long `request()` waits before `OutcomeUnknownError`. 5 minutes at most: the server remembers a command for 10 |
| `retryIntervalMs` | 3000 | How often a request without a reply is re-sent |
| `reconnectDelayMs` / `maxReconnectDelayMs` | 500 / 15000 | Reconnect back-off: the wait doubles from the first value up to the second, and starts again once a connection has lasted as long as the second, or when the server closed it because its token expired |
| `commandQos` | 1 | The MQTT QoS requests are published with: 1 or 2 |
| `inboxQos` | 0 | The MQTT QoS the inbox is subscribed with: 0, 1 or 2. The server may grant less |
| `maxIncomingMessageBytes` | 1,048,576 | The largest MQTT packet the client accepts, from 4,096 to 268,435,460 bytes, which bounds the largest snapshot, event or reply. The server is told the limit. A larger packet ends the connection, and the client reconnects. Raise it when a room's view or an event can grow past 1 MiB: what does not fit comes again with each join if the room keeps it. The events of a room that wait for a missing one have 16 times as many bytes at most |
| `format` | `"json"` | The format to ask the server for: `"json"` or `"msgpack"`. See [MessagePack](#messagepack) |

Leave `commandQos` and `inboxQos` alone unless you have a reason. An MQTT QoS level holds inside
one connection only, so a higher level costs more packets and **adds no guarantee across
reconnects**. Those come from the client itself, at every level: a request carries a command id,
so sending it again is safe, and an event carries a sequence number, so a missing one is noticed
and made up for with a snapshot. A server whose highest QoS is below `commandQos` gets no
request at all: `request()`, `join()` and `send()` fail with `NotSentError`.

The wire protocol is documented in
[docs/protocol.md](https://github.com/mo-esmp/grainwire/blob/main/docs/protocol.md).

## License

MIT
