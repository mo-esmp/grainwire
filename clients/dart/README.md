# grainwire

Flutter and Dart client for [GrainWire](https://github.com/mo-esmp/grainwire): real-time rooms over MQTT,
with each room's state owned by an Orleans grain on the server. It is a plain Dart package: it runs in Flutter
apps, in the browser, and in Dart servers and command-line programs.

```dart
import 'package:grainwire/grainwire.dart';

final client = await GrainWireClient.connect(url: Uri.parse('wss://example.com/mqtt'), token: fetchToken);
final room = await client.join('chess', gameId, create: true);

room.onSnapshot((view, info) => render(view));             // after joining, reconnecting, or catching up
room.on('moved', (data, meta) => applyMove(data));         // in order, each exactly once
room.onPresence((m) => showStatus(m.player, m.status));    // online, reconnecting, left
room.onClosed((info) => showClosed(info.reason));          // closed, kicked, removed, lost, left

try {
  await room.request('move', {'from': 'e2', 'to': 'e4'});  // completes once the move is committed
} on RejectedException catch (error) {
  showMessage(error.reason);                               // the room refused it; nothing changed
} on OutcomeUnknownException {
  await room.sync();                                       // no reply in time: look at the state
}
```

## Install

The package is not on pub.dev yet. Until it is, use it from the repository:

```yaml
dependencies:
  grainwire:
    git:
      url: https://github.com/mo-esmp/grainwire.git
      path: clients/dart
```

It needs Dart 3.14 or later (Flutter 3.50 or later).

## What it does for you

- **Ordering.** Events of a room arrive in order, each exactly once, public and private together.
- **Catching up.** After a reconnect, a lost message, or a server restart, the room gets a fresh snapshot
  (`onSnapshot`) and events continue from there. A quiet room is checked against the server every 15 seconds, so a
  lost last event cannot leave you stuck.
- **Kept events.** When the room keeps events (`keep: true` on the server), the ones you missed are replayed to your
  `on(...)` handlers before the snapshot, in order, each once. Older ones can be read page by page.
- **Safe retries.** A request without a reply is re-sent with the same command id, so it never runs twice. If no reply
  arrives in time you get `OutcomeUnknownException`, never a false "rejected".
- **Reconnecting.** With back-off; rooms are re-joined and requests in flight are re-sent.
- **The life of a phone app.** `pause()` and `resume()` close and reopen the connection around the time the app is in
  the background. See [Phones](#phones).
- **No offline queue.** While disconnected, `request()` and `send()` fail fast with `NotConnectedException`, so your UI
  can say so. After a reconnect `send()` fails in the same way until its room is joined again; `request()` waits for the
  room.

Events are not applied to `room.view` for you: `view` is the latest snapshot. Apply events to your own state in the
`on(...)` handlers, and replace it in `onSnapshot`.

Data is JSON as `dart:convert` reads it: `Map<String, dynamic>`, `List<dynamic>`, `String`, `num`, `bool` and `null`. What
you send may also be an object with a `toJson()` method.

## Phones

Android and iOS suspend an app soon after it goes to the background. Its connection then dies without the app noticing.
Tell the client, with the listener Flutter has for this:

```dart
_lifecycle = AppLifecycleListener(onPause: client.pause, onRestart: client.resume);
```

- **`pause()`** closes the connection and stops every timer, so nothing runs in the background. Rooms and handlers stay,
  and `client.state` is `ClientState.paused`. Others in a room see the player as reconnecting. Requests that wait for a
  reply keep waiting under their id, up to their time limit.
- **`resume()`** connects again at once, without the reconnect back-off and with a new token. The rooms are joined again
  and catch up. On a client that was not paused it checks the connection, and replaces it when the server does not
  answer within 3 seconds.

Call `resume()` too when the phone changes networks, for example with the package
[connectivity_plus](https://pub.dev/packages/connectivity_plus), so that a dead connection is not noticed only at the
next check:

```dart
_network = Connectivity().onConnectivityChanged.listen((_) {
  if (client.state != ClientState.paused) client.resume();
});
```

What to know on the server's side:

- **The seat is kept for the room's grace period**, 30 seconds unless the room type sets another. A player who comes back
  later has left the room and is joined anew, if the room lets them. Give rooms that are played on phones a longer
  `GracePeriod`, such as five minutes.
- **Kept events that came meanwhile are replayed on return**, up to 100 events or 32 KiB for each room; beyond that
  `info.historyGap` is true and the older ones can be read with `history()`.
- **Nothing reaches an app that is suspended.** An alert on the lock screen needs a push message from your server
  through Apple's and Google's services.

## Kept events

```dart
room.on('message', (data, meta) {
  // meta.historyPosition: the event's position in the room's history, when the room keeps the event
  // meta.replayed: true for an event you missed; meta.seq is then 0
  append(data, meta.historyPosition);
});

room.onSnapshot((view, info) {
  render(view);
  if (info.historyGap) showLoadEarlier(); // kept events were missed and not replayed
});

final page = await room.history(limit: 20); // oldest first
for (final kept in page.events) {
  showEarlier(kept.data, kept.position);
}
if (page.more) showLoadEarlier();
```

`limit` is 1 to 100; without it the server returns 50, and fewer when their payloads are large. `before` returns the
events before that position. Without `before` the calls follow one another: the first returns the kept events just before
those the room has given you since you joined, and each further call the page before that.

## The user channel

When the gateway has `UserChannels` on, every player has a channel on which the server sends them notices outside any
room, such as an invitation. `client.user` is that channel, or `null` while the server has none. The client joins it by
itself.

```dart
final client = await GrainWireClient.connect(
  url: url,
  token: fetchToken,
  // Called before the first connection: these handlers also get the notices kept while you were away.
  onUserChannel: (user) => user.on('invite', (data, meta) => showInvite(data['game'], replayed: meta.replayed)),
);
```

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

An exception your own handler throws goes to the zone in which you added the handler, as with a `Stream`. It stops
neither the other handlers nor the client. Data that `jsonEncode` cannot write fails with its `JsonUnsupportedObjectError`,
and nothing is sent.

## Options

| Option of `connect` | Default | |
|---|---|---|
| `url` | | The gateway endpoint, e.g. `wss://example.com/mqtt` |
| `token` | | A function that returns the access token, or a future of it. Called again before each reconnect |
| `username` | `'token'` | MQTT user name; its meaning is up to your server's authenticator |
| `clientId` | random | In a browser it is kept in `sessionStorage`, so a reload is recognised as the same tab |
| `onUserChannel` | | Adds handlers to [the user channel](#the-user-channel) before the first connection |
| `syncInterval` | 15 s | How long a room may be silent before it is checked against the server |
| `gapWait` | 250 ms | How long to wait for a missing event before asking for a snapshot |
| `requestTimeout` | 15 s | How long `request()` waits before `OutcomeUnknownException`. 5 minutes at most: the server remembers a command for 10 |
| `retryInterval` | 3 s | How often a request without a reply is re-sent |
| `reconnectDelay` / `maxReconnectDelay` | 500 ms / 15 s | Reconnect back-off: the wait doubles from the first value up to the second, and starts again once a connection has lasted as long as the second, or when the server closed it because its token expired |
| `connectTimeout` | 10 s | How long a connection attempt may take, the token included |
| `commandQos` | 1 | The MQTT QoS requests are published with: 1 or 2 |
| `inboxQos` | 0 | The MQTT QoS the inbox is subscribed with: 0, 1 or 2 |
| `maxIncomingMessageBytes` | 1,048,576 | The largest MQTT packet the client accepts, from 4,096 to 268,435,460 bytes, which bounds the largest snapshot, event or reply. The server is told the limit. A larger packet ends the connection, and the client reconnects. Raise it when a room's view or an event can grow past 1 MiB: what does not fit comes again with each join if the room keeps it. The events of a room that wait for a missing one have 16 times as many bytes at most |

Leave the two QoS options alone unless you have a reason: a higher level costs more packets and adds no guarantee across
reconnects. Those come from the client itself, at every level.

## Platforms

Android, iOS, macOS, Windows, Linux, the web and the Dart VM.

- **Android**: a release build needs `<uses-permission android:name="android.permission.INTERNET"/>` in
  `android/app/src/main/AndroidManifest.xml`. Flutter adds it for debug builds only.
- **macOS**: a sandboxed app needs the entitlement `com.apple.security.network.client`.
- **Web**: the client uses the browser's own WebSocket, which does not say why a connection failed.

## Compatibility

| Client | Wire protocol | Not in this client yet |
|---|---|---|
| 0.1 | [version 1](https://github.com/mo-esmp/grainwire/blob/main/docs/protocol.md) | MessagePack; types written from a [room contract](https://github.com/mo-esmp/grainwire/blob/main/docs/contracts.md) |

The client passes the same [numbered checks](https://github.com/mo-esmp/grainwire/blob/main/docs/client-conformance.md)
as the .NET and the TypeScript client. The connection is made with
[mqtt5_client](https://pub.dev/packages/mqtt5_client).

[`example/`](https://github.com/mo-esmp/grainwire/tree/main/clients/dart/example) is a small Flutter app that plays the
chess sample.

## License

MIT
