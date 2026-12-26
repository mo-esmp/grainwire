# GrainWire chat sample

A small chat app with private chats and groups: a database, a Web API, real sign-in and a Blazor client.
Chess shows GrainWire on its own. This sample shows GrainWire inside an ordinary ASP.NET app that already has
a database and an API.

The database holds the data. GrainWire rooms carry only what happens live.

![A group chat: the messages on the left, and on the right the room with the people who have it open](../../site/src/assets/shots/chat.jpg)

The picture behind the page is the live part, drawn. Each chat is a circle of light. The people who have the open chat
on their screen stand on its circle, and the other members stand outside it. A message runs from its sender to the
room and from there to everyone else, and stays as a ring on the tower in the middle.

- [`Chat.Server/Data/ChatStore.cs`](Chat.Server/Data/ChatStore.cs): the database rules. Users, chats, members,
  messages, who sees which messages, unread counts.
- [`Chat.Server/Rooms/ChatRoom.cs`](Chat.Server/Rooms/ChatRoom.cs): one room per open chat. It checks the
  database before anyone joins, and its `send` command saves a message and then broadcasts it.
- [`Chat.Server/Rooms/RoomNotifier.cs`](Chat.Server/Rooms/RoomNotifier.cs): how the API and the chat rooms tell
  users and rooms about changes, with `IRoomCommands`. A user hears of things that happen in chats they do not
  have open on their user channel (`PostToUser`); nothing is sent to a user who has nothing open. An open chat
  gets `members-changed`, whose handler is marked `From = CommandSenders.Server`, so no client can send it, and a
  room nobody has open is not started for it.
- [`Chat.BlazorClient/Chat/Inbox.cs`](Chat.BlazorClient/Chat/Inbox.cs): the client's side of that: the
  notices on `client.User`, and a reload of the chat list whenever the channel has caught up.
- [`Chat.Server/Api/ChatEndpoints.cs`](Chat.Server/Api/ChatEndpoints.cs): the Web API for everything that does
  not need a live connection: search, start a chat, add a member, leave, list chats, load history, mark read.
- [`Chat.BlazorClient/Chat/ChatSession.cs`](Chat.BlazorClient/Chat/ChatSession.cs): the open chat in the Blazor
  client, written against `GrainWire.Client` and the API. Who has the chat open now is the room's member list
  (`Room.Members` and `OnPresence`); the page asks for nothing extra to show it.
- [`Chat.BlazorClient/wwwroot/js/field.js`](Chat.BlazorClient/wwwroot/js/field.js): the picture behind the page, in
  WebGL 2 without a library. It only draws what the page tells it, through
  [`Field.cs`](Chat.BlazorClient/Services/Field.cs), and the chat works without it: the members are then a list.

Why the data is not in the rooms:

- **Membership is presence.** A room member is removed when its grace period runs out after the last
  connection drops. Being in a group has to last for days, so membership lives in the database. A room's
  member list only means "has this chat open right now".
- **A connection can be in 20 rooms at most.** The client joins only the chat on screen, not all its chats.
- **The inbox.** Because the client is in only a few rooms, a new message in a chat that is not open, or being
  added to or removed from a group, arrives on the user's own channel: the server sends it with
  `IRoomCommands.PostToUser`, and the client reads it from `client.User`. The gateway has `UserChannels` on.

Everything else (connections, ordering, reconnecting, command retries) is GrainWire. The sign-in is a JWT that
both the API and the GrainWire connection accept.

## Run it

You need the .NET 11 SDK. There is nothing else to set up: the database is SQLite, created on first start.

Run the commands from the repository root. Start the server:

```bash
dotnet run -f net11.0 --project samples/Chat/Chat.Server
```

It listens on <http://localhost:5300> and keeps its data in `chat.db` next to the server project (git ignores
it). The development signing key for the JWT is in
[`appsettings.Development.json`](Chat.Server/appsettings.Development.json).

In a second terminal, start the client:

```bash
dotnet run -f net11.0 --project samples/Chat/Chat.BlazorClient
```

Open <http://localhost:5302> and sign up. Then open it again as a second user. The sign-in is kept in local
storage, which is shared by every tab of one browser, so use a second browser or a private window for the
second user.

The server address is set in [`Chat.BlazorClient/wwwroot/appsettings.json`](Chat.BlazorClient/wwwroot/appsettings.json).

Open <http://localhost:5300/grainwire/> to watch the rooms on the [dashboard](../../docs/dashboard.md): each chat
someone has open (`chat/<id>`) and the user channel of each signed-in user (`$user/<username>`). The server maps it
only in Development, where it needs no sign-in; see [`ChatServerHost.cs`](Chat.Server/ChatServerHost.cs).

## Things to try

- **Chat live.** Sign up two users in two browsers. Find the other by name and start a private chat. Messages
  arrive as they are sent.
- **See who is here.** Let the second user open and close the chat. Their light walks into the circle and out of it.
- **Unread counts.** Send a message while the other user has a different chat open or none. A badge appears in
  their list, and that chat's circle turns pink. When they open the chat, a line shows where they left off.
- **Add someone to a group.** Create a group with one other user, then add a third user. The group appears in
  their list at once. They see only the messages sent after they were added.
- **Leave a group.** The group disappears from your list, and the others' member list updates.
- **Restart the server.** Stop it and start it again. Both clients show "Connection lost. Reconnecting…", come
  back by themselves, the history is still there, and sending works.
- **Go offline.** Turn off one browser's network (DevTools → Network → Offline). The others keep working. Turn
  it back on: the chat catches up by itself, with no reload, and marks what came while you were away. A message
  you try to send while you are offline goes back into the box, so you can send it later.
- **Watch the rooms.** Open the dashboard while two users chat. A chat is listed only while someone has it open,
  with how many people have; its state is what the room loaded from the database: the kind, the title and every member.
  Its members are only the people who have it open. Each signed-in user's channel is listed too, with no state. The
  total of members online counts a user once in their channel and once more in the chat they have open. A member
  whose last connection dropped stays in the room as reconnecting for its grace period (30 seconds by default), so a
  chat can be listed with a member and none of them online; it leaves the list when the last member's grace runs out.

## What the sample leaves out

- **Migrations.** The schema is created at startup with `EnsureCreated`. A real app uses EF Core migrations.
- **A real key store.** The JWT signing key sits in `appsettings.Development.json`. A real app keeps it in a
  secret store, and the server refuses to start without a key outside development.
- **Token refresh.** The sign-in token lasts 7 days and is not renewed. When the server refuses it at connect time
  the client signs the user out. The gateway closes a connection when its token runs out; the client reconnects at
  once with the token it has, which the server then refuses, and keeps trying with it: nothing signs the user out
  until the next call to the API. A real app would renew the token before then.
- **The dashboard outside Development.** It is not mapped there. The API's bearer tokens cannot open it, since a
  browser that opens a page sends none: a real app adds a cookie scheme for its operators and maps the dashboard
  with `RequireAuthorization(...)` ([Dashboard](../../docs/dashboard.md#a-cookie-next-to-bearer-tokens)). It shows
  every open chat's title and members, and the usernames of everyone online.
- **Sign-up limits and password reset.** Anyone can sign up as often as they like, and a forgotten password
  cannot be recovered.
- **GrainWire's kept events.** A room can keep its events, catch up a client that was away and page back
  ([Keeping events](../../docs/rooms.md#keeping-events)), but this sample keeps its messages in its database: a member
  reads every public event a room kept, also those from before they joined, where a chat member sees only what was
  sent after they were added; and the messages are searched. The [delivery sample](../Delivery/README.md) shows kept events.
- **Message history for people who were out.** The server has no per-user copy. Someone who leaves a group and
  is added again sees only what is said after they come back, not what they saw before. A phone app would keep
  the old messages on the device.
- **Group admins and more.** There are no admin roles, removing other members, renaming groups, invitations to
  accept, typing or read indicators, editing or deleting messages, attachments, or push notifications.

## Develop

The server is covered by tests in `tests/GrainWire.Tests`:
[`ChatStoreTests.cs`](../../tests/GrainWire.Tests/ChatStoreTests.cs),
[`ChatAuthTests.cs`](../../tests/GrainWire.Tests/ChatAuthTests.cs) and
[`ChatServerTests.cs`](../../tests/GrainWire.Tests/ChatServerTests.cs).

The client has browser tests, [`chat.spec.ts`](../../tests/blazor-e2e/e2e/chat.spec.ts): two users chat in two
real browsers with Playwright, one reloads and one loses the connection; the chat shows who has it open and what a
person missed; a phone shows the list or the chat; and an operator finds an open chat and
both users' channels on the dashboard. `npm run e2e` in `tests/blazor-e2e/` builds and starts the server and the
client on ports of its own, with an empty database (run `npm ci` and `npx playwright install chromium` once first).
