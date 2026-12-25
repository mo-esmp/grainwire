# grainwire

Go client for [GrainWire](https://github.com/mo-esmp/grainwire): real-time rooms over MQTT, with each room's state owned by
an Orleans grain on the server. For services, bots, command-line tools and load tests.

```go
import grainwire "github.com/mo-esmp/grainwire/clients/go"

client, err := grainwire.Connect(ctx, "wss://example.com/mqtt", &grainwire.Options{Token: fetchToken})
if err != nil {
	return err
}
defer client.Close()

room, err := client.Join(ctx, "chess", gameID, &grainwire.JoinOptions{
	Create: true,
	Handlers: func(room *grainwire.Room) {
		room.OnSnapshot(func(s grainwire.Snapshot) { render(s) })                // after joining, reconnecting, or catching up
		room.On("moved", func(e grainwire.Event) { applyMove(e) })               // in order, each exactly once
		room.OnPresence(func(m grainwire.Member) { show(m.Player, m.Status) })   // online, reconnecting, left
		room.OnClosed(func(info grainwire.ClosedInfo) { showEnd(info.Reason) }) // closed, kicked, removed, lost
	},
})
if err != nil {
	return err
}

var result MoveResult
err = room.Request(ctx, "move", Move{From: "e2", To: "e4"}, &result) // returns once the move is committed
if rejected, ok := errors.AsType[*grainwire.RejectedError](err); ok {
	showMessage(rejected.Reason) // the room refused it; nothing changed
} else if _, ok := errors.AsType[*grainwire.OutcomeUnknownError](err); ok {
	err = room.Sync(ctx) // no reply in time: look at the state
}
```

## Install

```bash
go get github.com/mo-esmp/grainwire/clients/go@main
```

It has no release yet, so this takes the newest commit. It needs Go 1.26 or later. It is built on
[coder/websocket](https://github.com/coder/websocket) and on the MQTT 5 packets of
[paho.golang](https://github.com/eclipse-paho/paho.golang).

## What it does for you

- **Ordering.** Events of a room arrive in order, each exactly once, public and private together.
- **Catching up.** After a reconnect, a lost message, or a server restart, the room gets a fresh snapshot (`OnSnapshot`)
  and events continue from there. A quiet room is checked against the server every 15 seconds, so a lost last event cannot
  leave you stuck.
- **Kept events.** When the room keeps events (`keep: true` on the server), the ones you missed are replayed to your
  `On(...)` handlers before the snapshot, in order, each once. Older ones can be read page by page.
- **Safe retries.** A request without a reply is re-sent with the same command id, so it never runs twice. If no reply
  arrives in time you get an `OutcomeUnknownError`, never a false "rejected".
- **Reconnecting.** With back-off; rooms are re-joined and requests in flight are re-sent.
- **Limits.** What waits for a slow handler or a slow network has a limit, so memory does not grow without end. See
  [Handlers](#handlers) and `ErrNotSent`.
- **No offline queue.** While disconnected, `Request` and `Send` fail at once with `ErrNotConnected`. After a reconnect
  `Send` fails in the same way until its room is joined again; `Request` waits for the room.

Events are not applied to the view for you: `room.Snapshot().View` is that of the latest snapshot. Apply events to your own
state in the `On(...)` handlers, and replace it in `OnSnapshot`.

What you send is anything `json.Marshal` writes. What arrives is raw JSON: `event.Decode(&value)` and
`snapshot.Decode(&view)` read it into your own types.

## Handlers

The client calls the handlers one at a time, in the order things happened, on a goroutine of its own, and waits for one
before it calls the next. Meanwhile it goes on reading its connection, so a handler can wait for a request of its own:

```go
remove := room.On("turn", func(e grainwire.Event) {
	var turn struct{ Player string }
	if e.Decode(&turn) == nil && turn.Player == room.You().Player {
		if err := room.Request(ctx, "move", chooseMove(e), nil); err != nil {
			log.Print(err)
		}
	}
})
remove() // it is not called any more from now on
```

- **Handlers that miss nothing.** Add a room's handlers in `JoinOptions.Handlers`: they are there before the first event.
  Those added to the room that `Join` returned miss the events that arrived in between; `OnSnapshot` is called with the
  snapshot the room has.
- **Handlers that are too slow.** When 1,000 calls wait (`Options.MaxPendingHandlerCalls`), or calls for 16 MiB of messages
  (16 times `Options.MaxIncomingMessageBytes`), a room skips ahead: it calls no handlers for its events until half of them
  are done, and then goes on from a fresh snapshot, as after a reconnect. Kept events are not lost: they are replayed
  before that snapshot.
- **State that you share** with other goroutines needs a lock of yours: the handlers run beside them.
- **A panic in a handler** is not recovered, as in any goroutine.

A `Client` and its rooms can be used from any goroutine.

## Kept events

```go
room.On("said", func(e grainwire.Event) {
	// e.HistoryPosition: the event's position in the room's history, when the room keeps the event
	// e.Replayed: true for an event you missed; e.Seq is then 0
	show(e)
})
room.OnSnapshot(func(s grainwire.Snapshot) {
	render(s)
	if s.HistoryGap {
		showLoadEarlier() // kept events were missed and not replayed
	}
})

page, err := room.History(ctx, &grainwire.HistoryOptions{Limit: 20}) // oldest first
for _, event := range page.Events {
	showEarlier(event)
}
if page.More {
	showLoadEarlier()
}
```

`Limit` is 1 to 100; without it the server returns 50, and fewer when their payloads are large. `Before` returns the events
before that position. Without `Before` the calls follow one another: the first returns the kept events just before those the
room has given you since you joined, and each further call the page before that.

## The user channel

When the gateway has `UserChannels` on, every player has a channel on which the server sends them notices outside any room,
such as an invitation. `client.User()` is that channel, or nil while the server has none. The client joins it by itself.

```go
client, err := grainwire.Connect(ctx, address, &grainwire.Options{
	Token: fetchToken,
	// Called before the first connection: these handlers also get the notices kept while you were away.
	UserChannel: func(user *grainwire.UserChannel) {
		user.On("invite", func(e grainwire.Event) { showInvite(e) })
	},
})
```

## Errors

| Error | Meaning |
|---|---|
| `*RejectedError` (`Code`, `Reason`) | The room refused the command. Nothing changed. |
| `*RoomError` (`Code`, `Reason`) | It could not be processed (`handler-error`, `not-committed`, `room-not-found` ...). Nothing changed. |
| `*OutcomeUnknownError` (`CommandID`) | No reply in time, or before the client was closed or your context ended; it then wraps the context's error. The command may or may not have been applied. |
| `ErrNotConnected` | Not sent: there is no connection right now, or, for `Send`, the room has not been joined again yet. |
| `ErrNotSent` | Not sent, and trying again would not help at once: the server takes no message at `CommandQoS`, 1,000 requests are waiting for a reply already, or 1,000 messages for a slow network. Nothing changed. |
| `*RoomClosedError` (`Reason`) | The room is closed for this client. |
| `*ConnectError` (`ReasonCode`) | The first connection failed. After that the client reconnects by itself. |

Any other error means that an argument was not one the client takes, or data that `json.Marshal` cannot write, and that
nothing was sent.

A context ends your wait, not the command: it may have reached the room. The context of `Connect` is for that call only.

## Options

| Field of `Options` | Default | |
|---|---|---|
| `Token` | | Returns the access token. Called again before each reconnect |
| `Username` | `"token"` | MQTT user name; its meaning is up to your server's authenticator |
| `ClientID` | random | The MQTT client id |
| `UserChannel` | | Adds handlers to [the user channel](#the-user-channel) before the first connection |
| `TLSConfig` | the system's certificates | For a server whose certificate your system does not trust |
| `SyncInterval` | 15 s | How long a room may be silent before it is checked against the server |
| `GapWait` | 250 ms | How long to wait for a missing event before asking for a snapshot |
| `RequestTimeout` | 15 s | How long a request waits before `OutcomeUnknownError`, 5 minutes at most; a context can only make it shorter |
| `RetryInterval` | 3 s | How often a request without a reply is re-sent |
| `ReconnectDelay` / `MaxReconnectDelay` | 500 ms / 15 s | Reconnect back-off: the wait doubles from the first value up to the second, and starts again once a connection has lasted as long as the second, or when the server closed it because its token expired |
| `ConnectTimeout` | 10 s | How long a connection attempt may take, the token included |
| `CommandQoS` | 1 | The MQTT QoS requests are published with: 1 or 2 |
| `InboxQoS` | 0 | The MQTT QoS the inbox is subscribed with: 0, 1 or 2 |
| `MaxPendingHandlerCalls` | 1000 | How many handler calls may wait. See [Handlers](#handlers) |
| `MaxIncomingMessageBytes` | 1,048,576 | The largest MQTT packet the client accepts, from 4,096 to 268,435,460 bytes, which bounds the largest snapshot, event or reply. The server is told the limit. A larger packet ends the connection, and the client reconnects. Raise it when a room's view or an event can grow past 1 MiB: what does not fit comes again with each join if the room keeps it. What waits for a slow handler has 16 times as many bytes at most, and so have the events of a room that wait for a missing one |

Leave the two QoS options alone unless you have a reason: a higher level costs more packets and adds no guarantee across
reconnects. Those come from the client itself, at every level.

The client uses the proxy that `HTTPS_PROXY`, `HTTP_PROXY` and `NO_PROXY` name, as `net/http` does.

## A program that stands still

`Pause` closes the connection and stops every timer, and `Resume` connects again at once, without the reconnect back-off
and with a new token. In between the rooms and handlers stay, and others in a room see the player as reconnecting, for as
long as the room's grace period lasts. On a client that was not paused, `Resume` checks the connection, and replaces it when
the server does not answer within 3 seconds: call it when the network has changed. A client that finds that the computer has
slept does so by itself.

## Compatibility

| Client | Wire protocol | Not in this client yet |
|---|---|---|
| 0.1 | [version 1](https://github.com/mo-esmp/grainwire/blob/main/docs/protocol.md) | MessagePack; types written from a [room contract](https://github.com/mo-esmp/grainwire/blob/main/docs/contracts.md) |

The client passes the same [numbered checks](https://github.com/mo-esmp/grainwire/blob/main/docs/client-conformance.md) as
the other GrainWire clients.

## License

MIT
