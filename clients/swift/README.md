# GrainWire for Swift

Swift client for [GrainWire](https://github.com/mo-esmp/grainwire): real-time rooms over MQTT, with each room's state owned
by an Orleans grain on the server. It runs on iOS 18, macOS 15 and later, and on Linux.

```swift
import GrainWire

struct Move: Codable, Sendable { var from, to: String }
struct ChessView: Codable, Sendable { var fen, turn: String }

let client = try await GrainWireClient.connect(
    url: URL(string: "wss://example.com/mqtt")!,
    token: { try await fetchToken() })

let room = try await client.join("chess", id: gameID, create: true) { room in
    room.onSnapshot { @MainActor (view: ChessView, _) in render(view) }        // after joining, reconnecting, or catching up
    room.on("moved") { @MainActor (move: Move, _) in applyMove(move) }         // in order, each exactly once
    room.onPresence { @MainActor member in showStatus(member.player, member.status) }
    room.onClosed { @MainActor info in showClosed(info.reason) }               // closed, kicked, removed, lost
}

do {
    try await room.request("move", Move(from: "e2", to: "e4"))                 // returns once the move is committed
} catch GrainWireError.rejected(_, let reason) {
    showMessage(reason)                                                        // the room refused it; nothing changed
} catch GrainWireError.outcomeUnknown {
    try await room.sync()                                                      // no reply in time: look at the state
}
```

## Install

There is no release yet. Until there is, add the package from a clone of the repository:

```swift
// Package.swift
dependencies: [
    .package(name: "GrainWire", path: "../grainwire/clients/swift"),
],
targets: [
    .target(name: "MyApp", dependencies: ["GrainWire"]),
]
```

In Xcode, choose *File > Add Package Dependencies… > Add Local…* and pick the folder `clients/swift`. It needs Swift 6.2.3
(Xcode 26.2) or later.

## What it does for you

- **Ordering.** Events of a room arrive in order, each exactly once, public and private together.
- **Catching up.** After a reconnect, a lost message, or a server restart, the room gets a fresh snapshot
  (`onSnapshot`) and events continue from there. A quiet room is checked against the server every 15 seconds, so a
  lost last event cannot leave you stuck.
- **Kept events.** When the room keeps events (`keep: true` on the server), the ones you missed are replayed to your
  `on(...)` handlers before the snapshot, in order, each once. Older ones can be read page by page.
- **Safe retries.** A request without a reply is sent again with the same command id, so it never runs twice. If no reply
  arrives in time you get `outcomeUnknown`, never a false "rejected".
- **Reconnecting.** With back-off; rooms are joined again and requests in flight are sent again.
- **The life of a phone app.** `pause()` and `resume()` close and reopen the connection around the time the app is in
  the background. See [iOS](#ios).
- **No offline queue.** While disconnected, `request` and `send` fail at once with `notConnected`, so your UI can say so.
  After a reconnect `send` fails in the same way until its room is joined again; `request` waits for the room.

Events are not applied to `room.view` for you: `view` is the latest snapshot. Apply events to your own state in the
`on(...)` handlers, and replace it in `onSnapshot`.

## Handlers

Every member of the client and its rooms may be used from any thread or task. Your handlers are called one at a time and in
order. They run on Swift's own threads; a handler that changes the screen is marked `@MainActor`, as above. A handler may be
`async`: the next one waits until it has returned.

- **Add a room's handlers in the closure of `join`.** They are there before the first event. Handlers added to the room that
  `join` returns work too, but miss the events that arrive in between. `onSnapshot` is always called with the state there
  is.
- **A slow handler holds up the calls after it, not the connection.** Once 1,000 calls wait (`maxPendingHandlerCalls`),
  or calls for 16 MiB of messages (16 times `maxIncomingMessageBytes`), a room calls no handlers until yours have caught up,
  and then goes on from a fresh snapshot, as after a reconnect.
- **`request` can return before your handler of the event it caused has run**: the event waits its turn in the queue.
- **Each `on...` returns a `HandlerRegistration`**: call its `remove()` to remove the handler. Letting go of it does not.
- **What a handler throws** goes to `onHandlerError`, and the client carries on. Without that option it is written to the
  system's log, and on Linux to the standard error.

Keep the client for as long as you need it, and end it with `close()`: letting go of it does not close the connection.
Once it is closed it lets go of your handlers, and a room does so when it closes.

## Data

Data is JSON. Give a handler's parameter the type you want, `{ (move: Move, _) in … }` or `on("moved", as: Move.self)`, and it
is read with `Codable`. A handler whose parameter is a `RawJSON` gets the JSON as it came, to be read later with
`decode(_:)`. Set the options `encoder` and `decoder` for dates or key names of another style.

`request("move", move, as: Bool.self)` sends `move` and returns the handler's result as a `Bool`. A command without data is
`request("roll", as: Int.self)`, and one whose result does not matter is `request("resign")`. JSON you have already goes
through `request(_:json:)`. `send` does not wait for the outcome.

## iOS

iOS suspends an app a few seconds after it leaves the screen. Its connection then dies without the app noticing. Tell the
client when that happens. In SwiftUI:

```swift
@main
struct ChessApp: App {
    @Environment(\.scenePhase) private var phase
    @State private var game = Game()

    var body: some Scene {
        WindowGroup { BoardView(game: game) }
            .onChange(of: phase) {
                switch phase {
                case .background: game.client?.pause()
                case .active: game.client?.resume()
                default: break  // on the way, or behind a system sheet: stay connected
                }
            }
    }
}
```

In UIKit, call them in `sceneDidEnterBackground(_:)` and `sceneDidBecomeActive(_:)`.

- **`pause()`** closes the connection and stops every timer, so nothing runs in the background. Rooms and handlers stay,
  and `client.state` is `.paused`. Others in a room see the player as reconnecting. Requests that wait for a reply keep
  waiting under their id, up to their time limit.
- **`resume()`** connects again at once, without the reconnect back-off and with a new token. The rooms are joined again
  and catch up. On a client that was not paused it checks the connection, and replaces it when the server does not
  answer within 3 seconds.

Call `resume()` too when the phone changes networks, so that a dead connection is not noticed only at the next check:

```swift
let monitor = NWPathMonitor()  // import Network
monitor.pathUpdateHandler = { path in
    if path.status == .satisfied, client.state != .paused { client.resume() }
}
monitor.start(queue: .main)
```

What to know on the server's side:

- **The seat is kept for the room's grace period**, 30 seconds unless the room type sets another. A player who comes back
  later has left the room and is joined anew, if the room lets them. Give rooms that are played on phones a longer
  `GracePeriod`, such as five minutes.
- **Kept events that came meanwhile are replayed on return**, up to 100 events or 32 KiB for each room; beyond that
  `info.historyGap` is true and the older ones can be read with `history()`.
- **Nothing reaches an app that is suspended.** An alert on the lock screen needs a push message from your server
  through the Apple Push Notification service.

## Kept events

```swift
room.on("message") { @MainActor (message: ChatMessage, meta) in
    // meta.historyPosition: the event's position in the room's history, when the room keeps the event
    // meta.replayed: true for an event you missed; meta.seq is then 0
    append(message, meta.historyPosition)
}

room.onSnapshot { @MainActor (view: ChatView, info) in
    render(view)
    if info.historyGap { showLoadEarlier() }  // kept events were missed and not replayed
}

let page = try await room.history(limit: 20)  // oldest first
for kept in page.events { showEarlier(try kept.data.decode(ChatMessage.self), kept.position) }
if page.more { showLoadEarlier() }
```

`limit` is 1 to 100; without it the server returns 50, and fewer when their payloads are large. `before` returns the
events before that position. Without `before` the calls follow one another: the first returns the kept events just before
those the room has given you since you joined, and each further call the page before that.

## The user channel

When the gateway has `UserChannels` on, every player has a channel on which the server sends them notices outside any
room, such as an invitation. `client.user` is that channel, or `nil` while the server has none. The client joins it by
itself.

```swift
let client = try await GrainWireClient.connect(url: url, token: { try await fetchToken() }) { user in
    // Called before the first connection: these handlers also get the notices kept while you were away.
    user.on("invite") { @MainActor (invite: Invite, meta) in showInvite(invite.game, replayed: meta.replayed) }
}
```

## Errors

They are the cases of `GrainWireError`.

| Case | Meaning |
|---|---|
| `rejected(code:reason:)` | The room refused the command. Nothing changed. |
| `failed(code:reason:)` | It could not be processed (`handler-error`, `not-committed`, `room-not-found` ...). Nothing changed. |
| `outcomeUnknown(commandID:)` | No reply in time, or before the client was closed. The command may or may not have been applied. |
| `notConnected` | Not sent: there is no connection right now, or, for `send`, the room has not been joined again yet. |
| `notSent` | Not sent, and trying again would not help at once: the server takes no message at `commandQoS`, 1,000 requests are waiting already, or the network is so slow that 1,000 messages wait to be taken by the server. Nothing changed. |
| `roomClosed` | The room is closed for this client. |
| `connectFailed(_:reasonCode:)` | The first connection failed. After that the client reconnects by itself. |
| `invalidArgument` | An argument or option the client does not take. |

Data that does not fit the type you ask for fails with a `DecodingError`. When it is the result of a request, the command has
been applied. When a task that waits for a request is cancelled, the client stops waiting; the command may still be applied.

## Options

They are the properties of `GrainWireOptions`. `token` and `onUserChannel` are parameters of `connect`; `token` is called
again before each reconnect.

| Option | Default | |
|---|---|---|
| `username` | `"token"` | MQTT user name; its meaning is up to your server's authenticator |
| `clientID` | random | The MQTT client id |
| `maxPendingHandlerCalls` | 1000 | How many handler calls may wait before a room skips ahead |
| `onHandlerError` | writes to the log | Called with what a handler throws |
| `encoder` / `decoder` | `JSONEncoder()` / `JSONDecoder()` | How data is converted |
| `syncInterval` | 15 s | How long a room may be silent before it is checked against the server |
| `gapWait` | 250 ms | How long to wait for a missing event before asking for a snapshot |
| `requestTimeout` | 15 s | How long `request` waits before `outcomeUnknown`. 5 minutes at most: the server remembers a command for 10 |
| `retryInterval` | 3 s | How often a request without a reply is sent again |
| `reconnectDelay` / `maxReconnectDelay` | 500 ms / 15 s | Reconnect back-off: the wait doubles from the first value up to the second, and starts again once a connection has lasted as long as the second, or when the server closed it because its token expired |
| `connectTimeout` | 10 s | How long a connection attempt may take, the token included |
| `commandQoS` | 1 | The MQTT QoS requests are published with: 1 or 2 |
| `inboxQoS` | 0 | The MQTT QoS the inbox is subscribed with: 0, 1 or 2 |
| `maxIncomingMessageBytes` | 1,048,576 | The largest MQTT packet the client accepts, from 4,096 to 268,435,460 bytes, which bounds the largest snapshot, event or reply. The server is told the limit. A larger packet ends the connection, and the client reconnects. Raise it when a room's view or an event can grow past 1 MiB: what does not fit comes again with each join if the room keeps it. What waits for a slow handler has 16 times as many bytes at most, and so have the events of a room that wait for a missing one |

On Apple's systems an attempt that the server refuses, or whose certificate is not trusted, ends only after `connectTimeout`
and as timed out: the system keeps such a connection waiting for a better network. On Linux it ends at once.

Leave the two QoS options alone unless you have a reason: a higher level costs more packets and adds no guarantee across
reconnects. Those come from the client itself, at every level.

The client adds about 5 MB to an iOS app, which is 2 MB to download.

## Compatibility

| Client | Wire protocol | Not in this client yet |
|---|---|---|
| 0.1 | [version 1](https://github.com/mo-esmp/grainwire/blob/main/docs/protocol.md) | MessagePack; types written from a [room contract](https://github.com/mo-esmp/grainwire/blob/main/docs/contracts.md) |

The client passes the same [numbered checks](https://github.com/mo-esmp/grainwire/blob/main/docs/client-conformance.md)
as the .NET, the TypeScript, the Dart and the Kotlin client. The connection is made with
[MQTTNIO](https://github.com/swift-server-community/mqtt-nio) 3, which is a release candidate; the package names its exact
version.

## License

MIT
