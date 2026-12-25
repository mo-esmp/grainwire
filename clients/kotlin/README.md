# grainwire-client

Kotlin and Java client for [GrainWire](https://github.com/mo-esmp/grainwire): real-time rooms over MQTT, with each room's
state owned by an Orleans grain on the server. It runs on Android 7.0 (API 24) and later, and on Java 11 and later.

```kotlin
import dev.grainwire.*
import kotlinx.serialization.Serializable

@Serializable data class Move(val from: String, val to: String)
@Serializable data class ChessView(val fen: String, val turn: String)

val client = GrainWireClient.connect("wss://example.com/mqtt") {
    token { fetchToken() }
    handlerDispatcher = Dispatchers.Main                           // where your handlers run
}

val room = client.join("chess", gameId, create = true) {
    onSnapshot<ChessView> { view, _ -> render(view) }              // after joining, reconnecting, or catching up
    on<Move>("moved") { move, _ -> applyMove(move) }               // in order, each exactly once
    onPresence { member -> showStatus(member.player, member.status) }
    onClosed { info -> showClosed(info.reason) }                   // closed, kicked, removed, lost
}

try {
    room.request<Move, Unit>("move", Move("e2", "e4"))             // returns once the move is committed
} catch (error: RejectedException) {
    showMessage(error.reason)                                      // the room refused it; nothing changed
} catch (error: OutcomeUnknownException) {
    room.sync()                                                    // no reply in time: look at the state
}
```

`connect`, `join` and `request` are suspend functions. For Java, see [below](#java).

## Install

The package is not on Maven Central yet. Until it is, build it from a clone of the repository, which Gradle does by
itself (it needs a JDK 17 or later for that):

```kotlin
// settings.gradle.kts
includeBuild("../grainwire/clients/kotlin")

// build.gradle.kts
dependencies {
    implementation("dev.grainwire:grainwire-client:0.1.0")
}
```

It needs Kotlin 2.4 or later. Classes of your own as event data need the Kotlin serialization plugin
(`org.jetbrains.kotlin.plugin.serialization`).

## What it does for you

- **Ordering.** Events of a room arrive in order, each exactly once, public and private together.
- **Catching up.** After a reconnect, a lost message, or a server restart, the room gets a fresh snapshot
  (`onSnapshot`) and events continue from there. A quiet room is checked against the server every 15 seconds, so a
  lost last event cannot leave you stuck.
- **Kept events.** When the room keeps events (`keep: true` on the server), the ones you missed are replayed to your
  `on(...)` handlers before the snapshot, in order, each once. Older ones can be read page by page.
- **Safe retries.** A request without a reply is sent again with the same command id, so it never runs twice. If no reply
  arrives in time you get `OutcomeUnknownException`, never a false "rejected".
- **Reconnecting.** With back-off; rooms are joined again and requests in flight are sent again.
- **The life of a phone app.** `pause()` and `resume()` close and reopen the connection around the time the app is in
  the background. See [Android](#android).
- **No offline queue.** While disconnected, `request()` and `send()` fail at once with `NotConnectedException`, so your UI
  can say so. After a reconnect `send()` fails in the same way until its room is joined again; `request()` waits for the
  room.

Events are not applied to `room.view` for you: `view` is the latest snapshot. Apply events to your own state in the
`on(...)` handlers, and replace it in `onSnapshot`.

## Handlers and threads

Every member of the client and its rooms may be used from any thread. Your handlers are called one at a time and in order,
on `handlerDispatcher`: `Dispatchers.Default` unless you set another. An app that changes its screen in them sets
`Dispatchers.Main`; an `Executor` becomes a dispatcher with `asCoroutineDispatcher()`.

- **Add a room's handlers in the block of `join`.** They are there before the first event. Handlers added to the room that
  `join` returns work too, but miss the events that arrive in between. `onSnapshot` is always called with the state there
  is.
- **A slow handler holds up the calls after it, not the connection.** Once 1,000 calls wait (`maxPendingHandlerCalls`),
  or calls for 16 MiB of messages (16 times `maxIncomingMessageBytes`), a room calls no handlers until yours have caught up,
  and then goes on from a fresh snapshot, as after a reconnect.
- **`request` can return before your handler of the event it caused has run**: the event waits its turn in the queue.
- **Each `on...` returns an `AutoCloseable`**: close it to remove the handler.
- **What a handler throws** goes to `onHandlerError`, and the client carries on. Without that option it goes to the
  thread's uncaught exception handler, which on Android ends the app.

## Data

Data is JSON. Ask for the type you want, `on<Move>("moved")`, and it is read with
[kotlinx.serialization](https://github.com/Kotlin/kotlinx.serialization); fields your class does not have are ignored. Ask
for `JsonElement` to get the JSON as it came, and for `Unit` when it does not matter. The option `json` sets another
configuration.

`request<Move, Boolean>("move", move)` sends a `Move` and returns the handler's result as a `Boolean`. A command without
data is `request<Int>("roll")`, and `request("resign")` returns the result as JSON. `send` does not wait for the outcome.

## Android

An app needs the permission to use the network in its `AndroidManifest.xml`:

```xml
<uses-permission android:name="android.permission.INTERNET" />
```

The build stops at two files that several of the libraries bring. Leave them out:

```kotlin
// build.gradle.kts of the app
android {
    packaging {
        resources.excludes += setOf("META-INF/INDEX.LIST", "META-INF/io.netty.versions.properties")
    }
}
```

The rules R8 needs are in the package. A shrunk app grows by about 1.3 MB, which is 0.6 MB to download.

Android suspends an app soon after it leaves the screen. Its connection then dies without the app noticing. Tell the
client, with [ProcessLifecycleOwner](https://developer.android.com/reference/androidx/lifecycle/ProcessLifecycleOwner)
(`androidx.lifecycle:lifecycle-process`):

```kotlin
ProcessLifecycleOwner.get().lifecycle.addObserver(object : DefaultLifecycleObserver {
    override fun onStop(owner: LifecycleOwner) = client.pause()
    override fun onStart(owner: LifecycleOwner) = client.resume()
})
```

- **`pause()`** closes the connection and stops every timer, so nothing runs in the background. Rooms and handlers stay,
  and `client.state` is `ClientState.PAUSED`. Others in a room see the player as reconnecting. Requests that wait for a
  reply keep waiting under their id, up to their time limit.
- **`resume()`** connects again at once, without the reconnect back-off and with a new token. The rooms are joined again
  and catch up. On a client that was not paused it checks the connection, and replaces it when the server does not
  answer within 3 seconds.

Call `resume()` too when the phone changes networks, so that a dead connection is not noticed only at the next check. It
needs the permission `android.permission.ACCESS_NETWORK_STATE`:

```kotlin
connectivityManager.registerDefaultNetworkCallback(object : ConnectivityManager.NetworkCallback() {
    override fun onAvailable(network: Network) {
        if (client.state != ClientState.PAUSED) client.resume()
    }
})
```

What to know on the server's side:

- **The seat is kept for the room's grace period**, 30 seconds unless the room type sets another. A player who comes back
  later has left the room and is joined anew, if the room lets them. Give rooms that are played on phones a longer
  `GracePeriod`, such as five minutes.
- **Kept events that came meanwhile are replayed on return**, up to 100 events or 32 KiB for each room; beyond that
  `info.historyGap` is true and the older ones can be read with `history()`.
- **Nothing reaches an app that is suspended.** An alert on the lock screen needs a push message from your server
  through Firebase Cloud Messaging or a service like it.

## Kept events

```kotlin
room.on<ChatMessage>("message") { message, meta ->
    // meta.historyPosition: the event's position in the room's history, when the room keeps the event
    // meta.replayed: true for an event you missed; meta.seq is then 0
    append(message, meta.historyPosition)
}

room.onSnapshot<ChatView> { view, info ->
    render(view)
    if (info.historyGap) showLoadEarlier() // kept events were missed and not replayed
}

val page = room.history(limit = 20) // oldest first
for (kept in page.events) showEarlier(Json.decodeFromJsonElement<ChatMessage>(kept.data), kept.position)
if (page.more) showLoadEarlier()
```

`limit` is 1 to 100; without it the server returns 50, and fewer when their payloads are large. `before` returns the
events before that position. Without `before` the calls follow one another: the first returns the kept events just before
those the room has given you since you joined, and each further call the page before that.

## The user channel

When the gateway has `UserChannels` on, every player has a channel on which the server sends them notices outside any
room, such as an invitation. `client.user` is that channel, or `null` while the server has none. The client joins it by
itself.

```kotlin
val client = GrainWireClient.connect(url) {
    token { fetchToken() }
    // Called before the first connection: these handlers also get the notices kept while you were away.
    onUserChannel {
        on<Invite>("invite") { invite, meta -> showInvite(invite.game, replayed = meta.replayed) }
    }
}
```

## Java

`GrainWireAsyncClient` is the same client for apps written in Java: its calls return a `CompletableFuture`, and its
handlers are ordinary listeners.

```java
GrainWireAsyncClient.builder("wss://example.com/mqtt")
    .token(() -> fetchToken())
    .converter(new GsonConverter())
    .handlerExecutor(mainThread)
    .connect()
    .thenCompose(client -> client.join("chess", gameId, new JoinRequest()
        .create(true)
        .listeners(room -> {
            room.onSnapshot(ChessView.class, (view, info) -> render(view));
            room.on("moved", Move.class, (move, meta) -> applyMove(move));
        })))
    .thenCompose(room -> room.request("move", new Move("e2", "e4")))
    .exceptionally(error -> {
        showError(error);
        return null;
    });
```

Data is JSON text (`onJson`, `requestJson`, `viewJson`) or objects of your own classes, which the JSON library your app
has already converts. This is the whole of a converter for Gson:

```java
class GsonConverter implements JsonConverter {
    private final Gson gson = new Gson();

    @Override public <T> T fromJson(String json, Class<T> type) { return gson.fromJson(json, type); }
    @Override public String toJson(Object value) { return gson.toJson(value); }
}
```

Listeners are called, and futures completed, on `handlerExecutor` (on Android, `ContextCompat.getMainExecutor(context)` is
the main thread). An executor that would run them at once on the calling thread (`Runnable::run`) does not hold up the
client: they run on background threads then. Do not wait for a future there with `get()`: it would never be completed.

## Errors

All of them extend the sealed class `GrainWireException`.

| Exception | Meaning |
|---|---|
| `RejectedException` (`code`, `reason`) | The room refused the command. Nothing changed. |
| `RoomException` (`code`, `reason`) | It could not be processed (`handler-error`, `not-committed`, `room-not-found` ...). Nothing changed. |
| `OutcomeUnknownException` (`commandId`) | No reply in time, or before the client was closed. The command may or may not have been applied. |
| `NotConnectedException` | Not sent: there is no connection right now, or, for `send()`, the room has not been joined again yet. |
| `NotSentException` | Not sent, and trying again would not help at once: the server takes no message at `commandQos`, 1,000 requests are waiting for a reply already, or 1,000 messages for a slow network. Nothing changed. |
| `RoomClosedException` (`reason`) | The room is closed for this client. |
| `ConnectException` (`reasonCode`) | The first connection failed. After that the client reconnects by itself. |

Data that does not fit the type you ask for fails with kotlinx.serialization's `SerializationException`. When it is the
result of a request, the command has been applied. When a coroutine that waits for a request is cancelled, the client
stops waiting; the command may still be applied.

## Options

They are set in the block of `connect`; the Java builder has a method for each, with times in milliseconds
(`syncIntervalMillis`).

| Option | Default | |
|---|---|---|
| `token { }` | | Returns the access token. Called again before each reconnect, on a thread that may be blocked |
| `username` | `"token"` | MQTT user name; its meaning is up to your server's authenticator |
| `clientId` | random | The MQTT client id |
| `onUserChannel { }` | | Adds handlers to [the user channel](#the-user-channel) before the first connection |
| `handlerDispatcher` | `Dispatchers.Default` | [Where your handlers run](#handlers-and-threads) |
| `maxPendingHandlerCalls` | 1000 | How many handler calls may wait before a room skips ahead |
| `onHandlerError { }` | uncaught exception handler | Called with what a handler throws |
| `json` | ignores unknown fields | How data is converted |
| `syncInterval` | 15 s | How long a room may be silent before it is checked against the server |
| `gapWait` | 250 ms | How long to wait for a missing event before asking for a snapshot |
| `requestTimeout` | 15 s | How long `request()` waits before `OutcomeUnknownException`. 5 minutes at most: the server remembers a command for 10 |
| `retryInterval` | 3 s | How often a request without a reply is sent again |
| `reconnectDelay` / `maxReconnectDelay` | 500 ms / 15 s | Reconnect back-off: the wait doubles from the first value up to the second, and starts again once a connection has lasted as long as the second, or when the server closed it because its token expired |
| `connectTimeout` | 10 s | How long a connection attempt may take, the token included |
| `commandQos` | 1 | The MQTT QoS requests are published with: 1 or 2 |
| `inboxQos` | 0 | The MQTT QoS the inbox is subscribed with: 0, 1 or 2 |
| `maxIncomingMessageBytes` | 1,048,576 | The largest MQTT packet the client accepts, from 4,096 to 268,435,460 bytes, which bounds the largest snapshot, event or reply. The server is told the limit. A larger packet ends the connection, and the client reconnects. Raise it when a room's view or an event can grow past 1 MiB: what does not fit comes again with each join if the room keeps it. What waits for a slow handler has 16 times as many bytes at most, and so have the events of a room that wait for a missing one |

Leave the two QoS options alone unless you have a reason: a higher level costs more packets and adds no guarantee across
reconnects. Those come from the client itself, at every level.

## Compatibility

| Client | Wire protocol | Not in this client yet |
|---|---|---|
| 0.1 | [version 1](https://github.com/mo-esmp/grainwire/blob/main/docs/protocol.md) | MessagePack; types written from a [room contract](https://github.com/mo-esmp/grainwire/blob/main/docs/contracts.md) |

The client passes the same [numbered checks](https://github.com/mo-esmp/grainwire/blob/main/docs/client-conformance.md)
as the .NET, the TypeScript and the Dart client. The connection is made with the
[HiveMQ MQTT client](https://github.com/hivemq/hivemq-mqtt-client). It has been tested on the JVM; every build checks that
it uses nothing newer than Android 7.0, and runs an app that R8 has shrunk.

## License

MIT
