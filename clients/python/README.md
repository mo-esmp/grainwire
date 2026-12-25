# grainwire

Python client for [GrainWire](https://github.com/mo-esmp/grainwire): real-time rooms over MQTT, with each room's state
owned by an Orleans grain on the server. It runs on asyncio, for bots, services, command-line tools and tests.

```python
import asyncio

from grainwire import GrainWireClient, OutcomeUnknownError, RejectedError


async def main():
    async with await GrainWireClient.connect("wss://example.com/mqtt", token=fetch_token) as client:
        room = await client.join("chess", game_id, create=True)

        room.on_snapshot(lambda view, info: render(view))  # after joining, reconnecting, or catching up
        room.on("moved", lambda data, meta: apply_move(data))  # in order, each exactly once
        room.on_presence(lambda m: show_status(m.player, m.status))  # online, reconnecting, left
        room.on_closed(lambda info: show_closed(info.reason))  # closed, kicked, removed, lost, left

        try:
            await room.request("move", {"from": "e2", "to": "e4"})  # returns once the move is committed
        except RejectedError as error:
            show_message(error.reason)  # the room refused it; nothing changed
        except OutcomeUnknownError:
            await room.sync()  # no reply in time: look at the state


asyncio.run(main())
```

## Install

The package is not on PyPI yet. Until it is, install it from the repository:

```bash
pip install "grainwire @ git+https://github.com/mo-esmp/grainwire.git#subdirectory=clients/python"
```

It needs Python 3.11 or later. Its one dependency is [websockets](https://pypi.org/project/websockets/), which has none.
The package has type annotations, checked with mypy in its strict mode and with pyright.

## What it does for you

- **Ordering.** Events of a room arrive in order, each exactly once, public and private together.
- **Catching up.** After a reconnect, a lost message, or a server restart, the room gets a fresh snapshot
  (`on_snapshot`) and events continue from there. A quiet room is checked against the server every 15 seconds, so a
  lost last event cannot leave you stuck.
- **Kept events.** When the room keeps events (`keep: true` on the server), the ones you missed are replayed to your
  `on(...)` handlers before the snapshot, in order, each once. Older ones can be read page by page.
- **Safe retries.** A request without a reply is re-sent with the same command id, so it never runs twice. If no reply
  arrives in time you get `OutcomeUnknownError`, never a false "rejected".
- **Reconnecting.** With back-off; rooms are re-joined and requests in flight are re-sent.
- **Limits.** What waits for a slow handler or a slow network has a limit, so memory does not grow without end. See
  [Handlers](#handlers) and `NotSentError`.
- **No offline queue.** While disconnected, `request()` and `send()` fail at once with `NotConnectedError`. After a
  reconnect `send()` fails in the same way until its room is joined again; `request()` waits for the room.

Events are not applied to `room.view` for you: `view` is the latest snapshot. Apply events to your own state in the
`on(...)` handlers, and replace it in `on_snapshot`.

Data is JSON as the `json` module reads and writes it: `dict`, `list`, `str`, `int`, `float`, `bool` and `None`.

## Handlers

A handler is a plain function or an `async def`. The client calls the handlers one at a time, in the order things
happened, and waits for one before it calls the next. Meanwhile it goes on reading its connection, so a handler can wait
for a request of its own:

```python
async def on_turn(data, meta):
    if data["player"] == room.you.player:
        await room.request("move", choose_move(data))


remove = room.on("turn", on_turn)
remove()  # on(...) returns a function that takes the handler away again
```

- **Handlers that miss nothing.** `room = await client.join(...)` returns with the first snapshot. Handlers added
  right behind it, before the next `await`, miss no event, and `on_snapshot` is called with the snapshot the room
  has. When you must wait for something first, add them in `join(..., handlers=lambda room: room.on(...))`.
- **Handlers that are too slow.** When 1,000 calls wait (`max_pending_handler_calls`), or calls for 16 MiB of
  messages (16 times `max_incoming_message_bytes`), a room skips ahead: it calls no handlers for its events until half
  of them are done, and then goes on from a fresh snapshot, as after a reconnect. Kept events are not lost: they are
  replayed before that snapshot.
- **A handler that blocks** (`time.sleep`, a long calculation) blocks the whole event loop, the client with it. Move
  such work to `asyncio.to_thread`.
- **A handler that raises** stops neither the other handlers nor the client. The error goes to the logger
  `grainwire`, or to the function you give as `on_handler_error`.

Use a client on the event loop it was made on. From another thread, go through `asyncio.run_coroutine_threadsafe`.

## Kept events

```python
def on_message(data, meta):
    # meta.history_position: the event's position in the room's history, when the room keeps the event
    # meta.replayed: True for an event you missed; meta.seq is then 0
    append(data, meta.history_position)


def on_snapshot(view, info):
    render(view)
    if info.history_gap:
        show_load_earlier()  # kept events were missed and not replayed


page = await room.history(limit=20)  # oldest first
for kept in page.events:
    show_earlier(kept.name, kept.data, kept.position)
if page.more:
    show_load_earlier()
```

`limit` is 1 to 100; without it the server returns 50, and fewer when their payloads are large. `before` returns the
events before that position. Without `before` the calls follow one another: the first returns the kept events just
before those the room has given you since you joined, and each further call the page before that.

## The user channel

When the gateway has `UserChannels` on, every player has a channel on which the server sends them notices outside any
room, such as an invitation. `client.user` is that channel, or `None` while the server has none. The client joins it by
itself.

```python
client = await GrainWireClient.connect(
    url,
    token=fetch_token,
    # Called before the first connection: these handlers also get the notices kept while you were away.
    on_user_channel=lambda user: user.on("invite", lambda data, meta: show_invite(data["game"], meta.replayed)),
)
```

## Errors

All of them extend `GrainWireError`.

| Error | Meaning |
|---|---|
| `RejectedError` (`code`, `reason`) | The room refused the command. Nothing changed. |
| `RoomError` (`code`, `reason`) | It could not be processed (`handler-error`, `not-committed`, `room-not-found` ...). Nothing changed. |
| `OutcomeUnknownError` (`command_id`) | No reply in time, or before the client was closed. The command may or may not have been applied. |
| `NotConnectedError` | Not sent: there is no connection right now, or, for `send()`, the room has not been joined again yet. |
| `NotSentError` | Not sent, and trying again would not help at once: the server takes no message at `command_qos`, 1,000 requests are waiting for a reply already, or 1,000 messages for a slow network. Nothing changed. |
| `RoomClosedError` (`reason`) | The room is closed for this client. |
| `ConnectError` (`reason_code`) | The first connection failed. After that the client reconnects by itself. |

An argument the client does not take, or data that is not JSON, is a `ValueError` or a `TypeError`, and nothing is sent.
A call you cancel, with `asyncio.timeout` say, is not taken back: the command may have reached the room.

## Options

All times are in seconds.

| Option of `connect` | Default | |
|---|---|---|
| `url` | | The gateway endpoint, e.g. `wss://example.com/mqtt` |
| `token` | | A function, plain or `async`, that returns the access token. Called again before each reconnect |
| `username` | `"token"` | MQTT user name; its meaning is up to your server's authenticator |
| `client_id` | random | The MQTT client id |
| `on_user_channel` | | Adds handlers to [the user channel](#the-user-channel) before the first connection |
| `ssl` | the system's certificates | An `ssl.SSLContext`, for a server whose certificate your system does not trust |
| `sync_interval` | 15 | How long a room may be silent before it is checked against the server |
| `gap_wait` | 0.25 | How long to wait for a missing event before asking for a snapshot |
| `request_timeout` | 15 | How long `request()` waits before `OutcomeUnknownError`; `request(..., timeout=)` sets it for one call. 300 at most: the server remembers a command for 10 minutes |
| `retry_interval` | 3 | How often a request without a reply is re-sent |
| `reconnect_delay` / `max_reconnect_delay` | 0.5 / 15 | Reconnect back-off: the wait doubles from the first value up to the second, and starts again once a connection has lasted as long as the second, or when the server closed it because its token expired |
| `connect_timeout` | 10 | How long a connection attempt may take, the token included |
| `command_qos` | 1 | The MQTT QoS requests are published with: 1 or 2 |
| `inbox_qos` | 0 | The MQTT QoS the inbox is subscribed with: 0, 1 or 2 |
| `max_pending_handler_calls` | 1000 | How many handler calls may wait. See [Handlers](#handlers) |
| `max_incoming_message_bytes` | 1,048,576 | The largest MQTT packet the client accepts, from 4,096 to 268,435,460 bytes, which bounds the largest snapshot, event or reply. The server is told the limit. A larger packet ends the connection, and the client reconnects. Raise it when a room's view or an event can grow past 1 MiB: what does not fit comes again with each join if the room keeps it. What waits for a slow handler has 16 times as many bytes at most, and so have the events of a room that wait for a missing one |
| `on_handler_error` | the logger `grainwire` | Called with what a handler raises |

Leave the two QoS options alone unless you have a reason: a higher level costs more packets and adds no guarantee across
reconnects. Those come from the client itself, at every level.

## A program that stands still

`pause()` closes the connection and stops every timer, and `resume()` connects again at once, without the reconnect
back-off and with a new token. In between the rooms and handlers stay, and others in a room see the player as
reconnecting, for as long as the room's grace period lasts. On a client that was not paused, `resume()` checks the
connection, and replaces it when the server does not answer within 3 seconds: call it when the network has changed. A
client that finds that the computer has slept does so by itself.

## Compatibility

| Client | Wire protocol | Not in this client yet |
|---|---|---|
| 0.1 | [version 1](https://github.com/mo-esmp/grainwire/blob/main/docs/protocol.md) | MessagePack; types written from a [room contract](https://github.com/mo-esmp/grainwire/blob/main/docs/contracts.md) |

It runs on Linux, macOS and Windows, on every event loop of asyncio. The client passes the same
[numbered checks](https://github.com/mo-esmp/grainwire/blob/main/docs/client-conformance.md) as the other GrainWire
clients. The small part of MQTT 5 it needs is in the package itself.

## License

MIT
