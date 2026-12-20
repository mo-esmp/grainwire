# A channel for each user: amendment to the GrainWire design and the chat sample design

Date: 2026-12-19
Status: built in the pull request for issue [#48](https://github.com/mo-esmp/grainwire/issues/48). The plan, with
the decisions and their reasons, is [2026-12-19-user-channel.md](../plans/2026-12-19-user-channel.md).
Amends: sections 7.5 (topics), 7.7 (join and leave), 7.13 (TypeScript client) and 7.15 (security and limits) of
[the GrainWire design](2026-11-15-grainwire-design.md), and the sections "Constraints from GrainWire", "The rooms"
(the `inbox` room and "How the pieces call each other") and "The Blazor client" (`Chat/Inbox.cs`) of
[the chat sample design](2026-11-19-chat-sample-design.md).

## 1. What changes

Server code can tell one user something outside any room. A gateway with `GrainWireGatewayOptions.UserChannels`
on gives every player a channel: a room of the reserved type `$user`, keyed by the player id, that only that
player can create or join, that holds no state and takes no commands. Server code sends on it with
`IRoomCommands.SendToUserAsync` and `PostToUser`, which return `Sent`, `Kept` or `Dropped`. The clients have it
as `client.User` (`client.user`) and join it as part of connecting, from the start of what it keeps, then again
after every reconnect and whenever the server takes it away. A join with `h: 0` and no `ri` asks for a catch-up from
the start of the history.

## 2. The GrainWire design

- **7.5, topics.** A client also publishes `rooms/$user/me/sys/{join|leave|sync|history}`. `$user/me` names the
  channel of the connection's own player; the gateway maps it to `$user/{player}` and writes `$user/me` back into
  every envelope about the channel, so no player id is ever a topic segment or a `room` value. A command to
  `$user/me` is refused in the PUBACK. CONNACK carries the user property `gw-user-channel: 1` when the gateway
  offers the channel. The wire protocol has the details in its section 8.
- **7.7, join and leave.** The gateway creates the channel on join whatever `create` says. The client never
  leaves it: a closure, `room-not-found` or `not-member` makes it join again with its back-off instead of closing
  the room for the app.
- **7.13, TypeScript client** (and the .NET client the same): `client.user` / `client.User`, a `UserChannel` with
  `on`, `onAny`, `onSnapshot`, `history` and `sync`, and no `request`, `send` or `leave`.
- **7.15, security and limits.** The channel's room lets only its player in, and the gateway gives a client no
  way to name another player's. It is not counted against `MaxRoomsPerConnection` or `RoomCreationsPerMinute`.
  Its history is bounded per user, by default to 100 notices, 64 KiB and 7 days.

## 3. The chat sample design

- **Constraints from GrainWire.** The client joins only the chat on screen; the user's channel is not a room it
  joins, and does not count against the 20 rooms. The inbox join at sign-in no longer counts against the creation
  limit.
- **The rooms.** The `inbox` room is removed, with its owner checks and its `Notify` method. The API and the chat
  rooms send `activity`, `added` and `removed` to the user with `IRoomCommands.PostToUser`, one-way as before. A
  user who has nothing open misses them, as before: the chat list is loaded from the API when they come back.
- **The Blazor client, `Chat/Inbox.cs`.** It subscribes to `client.User` instead of joining the inbox room, and
  reloads the chat list on every snapshot of the channel. It no longer joins again after `Lost`: the client does
  that for the channel.
