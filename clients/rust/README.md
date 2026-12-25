# grainwire

Rust client for [GrainWire](https://github.com/mo-esmp/grainwire): real-time rooms over MQTT, with each room's state owned by
an Orleans grain on the server. For services, bots, games, desktop apps and command-line tools, on Tokio.

```rust,no_run
use grainwire::{Client, Error, JoinOptions, Options, Update};
use serde_json::json;

# async fn fetch_token() -> Result<String, std::io::Error> { Ok(String::new()) }
# fn show(what: impl std::fmt::Debug) {}
# async fn play(game_id: &str) -> Result<(), Error> {
let options = Options::new().token_provider(fetch_token);
let client = Client::connect("wss://example.com/mqtt", options).await?;
let (room, mut updates) = client.join("chess", game_id, JoinOptions::new().create(true)).await?;

tokio::spawn(async move {
    while let Some(update) = updates.next().await {
        match update {
            Update::Snapshot(snapshot) => show(snapshot.view), // after joining, reconnecting, or catching up
            Update::Event(event) => show(event),               // in order, each exactly once
            Update::Presence(member) => show(member.status),   // online, reconnecting, left
            Update::Closed(closed) => show(closed.reason),     // closed, kicked, removed, lost: the last one
            _ => {}
        }
    }
});

match room.request("move", &json!({ "from": "e2", "to": "e4" })).await {
    Ok(result) => show(result),                               // the move is committed
    Err(Error::Rejected { reason, .. }) => show(reason),      // the room refused it; nothing changed
    Err(Error::OutcomeUnknown { .. }) => room.sync().await?,  // no reply: look at the state
    Err(error) => return Err(error),
}
# Ok(())
# }
```

## Install

```toml
[dependencies]
grainwire = { git = "https://github.com/mo-esmp/grainwire" }
```

It has no release yet, so this takes the newest commit. It needs Rust 1.85 or later and runs on
[Tokio](https://tokio.rs). It is built on [tokio-tungstenite](https://github.com/snapview/tokio-tungstenite) and
[rustls](https://github.com/rustls/rustls), whose cryptography ([aws-lc-rs](https://github.com/aws/aws-lc-rs)) needs a C
compiler to build. It has no `unsafe` code of its own.

## What it does for you

- **Ordering.** Events of a room arrive in order, each exactly once, public and private together.
- **Catching up.** After a reconnect, a lost message, or a server restart, the room gets a fresh snapshot
  (`Update::Snapshot`) and events continue from there. A quiet room is checked against the server every 15 seconds, so a
  lost last event cannot leave you stuck.
- **Kept events.** When the room keeps events (`keep: true` on the server), the ones you missed are replayed before the
  snapshot, in order, each once. Older ones can be read page by page.
- **Safe retries.** A request without a reply is re-sent with the same command id, so it never runs twice. If no reply
  arrives in time you get `Error::OutcomeUnknown`, never a false "rejected".
- **Reconnecting.** With back-off; rooms are re-joined and requests in flight are re-sent.
- **Limits.** What waits for a slow app or a slow network has a limit, so memory does not grow without end. See
  [Updates](#updates) and `Error::NotSent`.
- **No offline queue.** While disconnected, `request` and `send` fail at once with `Error::NotConnected`. After a reconnect
  `send` fails in the same way until its room is joined again; `request` waits for the room.

Events are not applied to the view for you: `room.snapshot().view` is that of the latest snapshot. Apply events to your own
state, and replace it when an `Update::Snapshot` comes.

What you send is anything that `serde` writes as JSON. What arrives is `Data`: `event.data.decode::<Moved>()?` reads it into
a type of yours.

## Updates

`join` returns the room and its `Updates`, which start with the first snapshot and miss nothing after it. Read them in a
task or a loop of your own, one after the other; the client goes on reading its connection meanwhile. `Updates` is also a
`Stream`.

- **More readers.** `room.updates()` makes another one. It starts with the snapshot the room has.
- **An app that is too slow.** When 1,000 updates wait (`Options::max_pending_updates`), or updates from 16 MiB of messages
  (16 times `Options::max_incoming_message_bytes`), the room skips ahead: it queues no more until half of them are read, and
  then goes on from a fresh snapshot, as after a reconnect. Kept events are not lost: they are replayed before that snapshot. All readers of a room skip together, so read every one that you make, or drop it.
- **Leaving.** `room.leave()` stops following the room. So does dropping the last `Room` and `Updates` of it. In both cases
  the player stays a member until the room's grace period ends.
- **Closing.** `client.close()` gives what was sent before a moment to leave. A client that is dropped with all its rooms
  closes too, without waiting.

A `Client`, a `Room` and a `UserChannel` are handles: clone them, and use them from any thread. A call whose future is
dropped is not waited for any more, but its command may have reached the room.

## Kept events

```rust,no_run
# use grainwire::{Error, HistoryOptions, Room, Update, Updates};
# fn show(what: impl std::fmt::Debug) {}
# fn show_load_earlier() {}
# async fn read(room: Room, mut updates: Updates) -> Result<(), Error> {
match updates.next().await {
    // event.history_position: its position in the room's history, when the room keeps the event
    // event.replayed: true for an event you missed; event.seq is then None
    Some(Update::Event(event)) => show(event),
    Some(Update::Snapshot(snapshot)) if snapshot.history_gap => show_load_earlier(), // some were missed and not replayed
    _ => {}
}

let page = room.history(HistoryOptions::new().limit(20)).await?; // oldest first
page.events.iter().for_each(|event| show(event));
if page.more {
    show_load_earlier();
}
# Ok(())
# }
```

`limit` is 1 to 100; without it the server returns 50, and fewer when their payloads are large. `before` returns the events
before that position. Without `before` the calls follow one another: the first returns the kept events just before those the
room has given you since you joined, and each further call the page before that.

## The user channel

When the gateway has `UserChannels` on, every player has a channel on which the server sends them notices outside any room,
such as an invitation. `client.user()` is that channel, or `None` while the server has none. The client joins it by itself.

```rust,no_run
# use grainwire::{Client, Update};
# fn show(what: impl std::fmt::Debug) {}
# async fn listen(client: Client) {
if let Some(user) = client.user() {
    // The first reader gets everything since the client connected, also the notices kept while you were away.
    let mut updates = user.updates();
    while let Some(update) = updates.next().await {
        match update {
            Update::Event(event) if event.name == "invite" => show(event.data),
            _ => {}
        }
    }
}
# }
```

## Errors

| `Error` | Meaning |
|---|---|
| `Rejected { code, reason }` | The room refused the command. Nothing changed. |
| `Room { code, reason }` | It could not be processed (`handler-error`, `not-committed`, `room-not-found` ...). Nothing changed. |
| `OutcomeUnknown { command_id }` | No reply in time, or before the client was closed. The command may or may not have been applied. |
| `NotConnected` | Not sent: there is no connection right now, or, for `send`, the room has not been joined again yet. |
| `NotSent { message }` | Not sent, and trying again would not help at once: the server takes no message at `command_qos`, 1,000 requests are waiting for a reply already, or 1,000 messages for a slow network. Nothing changed. |
| `RoomClosed { reason }` | The room is closed for this client. |
| `Connect(error)` | The first connection failed; `error.reason_code()` has the server's reason. After that the client reconnects by itself. |
| `InvalidArgument { message }` | An argument is not one the client takes. Nothing was sent. |
| `Decode { message }` | What the server sent does not fit the type you read it into. |

## Options

| Method of `Options` | Default | |
|---|---|---|
| `token` / `token_provider` | | The access token, or an async function that gets it, called again before each reconnect |
| `username` | `"token"` | MQTT user name; its meaning is up to your server's authenticator |
| `client_id` | random | The MQTT client id |
| `root_certificates` | | Certificates to trust beside the system's, as PEM |
| `sync_interval` | 15 s | How long a room may be silent before it is checked against the server |
| `gap_wait` | 250 ms | How long to wait for a missing event before asking for a snapshot |
| `request_timeout` | 15 s | How long a request waits before `OutcomeUnknown`, 5 minutes at most. To wait less for one call, use `tokio::time::timeout` |
| `retry_interval` | 3 s | How often a request without a reply is re-sent |
| `reconnect_delay` / `max_reconnect_delay` | 500 ms / 15 s | Reconnect back-off: the wait doubles from the first value up to the second, and starts again once a connection has lasted as long as the second, or when the server closed it because its token expired |
| `connect_timeout` | 10 s | How long a connection attempt may take, the token included |
| `command_qos` | 1 | The MQTT QoS requests are published with: 1 or 2 |
| `inbox_qos` | 0 | The MQTT QoS the inbox is subscribed with: 0, 1 or 2 |
| `max_pending_updates` | 1000 | How many updates may wait for each reader. See [Updates](#updates) |
| `max_incoming_message_bytes` | 1,048,576 | The largest MQTT packet the client accepts, from 4,096 to 268,435,460 bytes, which bounds the largest snapshot, event or reply. The server is told the limit. A larger packet ends the connection, and the client reconnects. Raise it when a room's view or an event can grow past 1 MiB: what does not fit comes again with each join if the room keeps it. What waits for each reader has 16 times as many bytes at most, and so have the events of a room that wait for a missing one |

Leave the two QoS options alone unless you have a reason: a higher level costs more packets and adds no guarantee across
reconnects. Those come from the client itself, at every level.

The client connects directly: it does not use an HTTP proxy.

## A program that stands still

`pause` closes the connection and stops every timer, and `resume` connects again at once, without the reconnect back-off
and with a new token. In between the rooms and their updates stay, and others in a room see the player as reconnecting, for
as long as the room's grace period lasts. On a client that was not paused, `resume` checks the connection, and replaces it
when the server does not answer within 3 seconds: call it when the network has changed. A client that finds that the
computer has slept does so by itself.

## Compatibility

| Client | Wire protocol | Not in this client yet |
|---|---|---|
| 0.1 | [version 1](https://github.com/mo-esmp/grainwire/blob/main/docs/protocol.md) | MessagePack; types written from a [room contract](https://github.com/mo-esmp/grainwire/blob/main/docs/contracts.md); WebAssembly |

The client passes the same [numbered checks](https://github.com/mo-esmp/grainwire/blob/main/docs/client-conformance.md) as
the other GrainWire clients.

## License

MIT
