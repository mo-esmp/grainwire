# A channel for each user, outside any room (plan)

**Issue:** [#48](https://github.com/mo-esmp/grainwire/issues/48). Builds on #47 (commands from server code, PR #54).

**Goal:** server code tells a user about something outside the rooms they have open, with one call, and every
connection the user has open gets it without the app building a room per user:

```csharp
// Server: a Web API endpoint, a background job, a room's handler.
UserNoticeOutcome outcome = await rooms.SendToUserAsync(new PlayerId("bob"), "invite", new { game = id }, keep: true);
rooms.PostToUser(new PlayerId("bob"), "activity", notice);            // one-way
```

```ts
// Browser: no join.
client.user?.on("invite", (invite) => show(invite));
```

```csharp
// .NET client: no join.
client.User?.On<Invite>("invite", Show);
```

**Base branch:** `main` (#47 is merged). **Tech stack:** .NET 10, C# 14, Orleans 10, xUnit; TypeScript, Vitest. No new
package dependency.

## Decisions

1. **A room under the hood.** The channel is a room of a reserved type, `$user`, one per player (the grain key is the
   player id), implemented by the framework as an internal `UserChannelGrain : RoomGrain<UserChannelState>`. So it
   gets, with no new code: one ordered stream per player across all their connections and gateways (`seq`, sync,
   snapshots), presence and the grace period, kept events with catch-up (`missed`, `gap`) and paging
   (`sys/history`), storage, leases and failover, the dashboard and the metrics. Something new would have needed a
   directory of each user's gateways, its own ordering and its own history, and new handling in both clients: the
   same machinery again, with new bugs. `$` cannot appear in an app's room type (`RoomTypeAttribute` checks the
   segment), so the name never collides; the framework's own class gets it through an internal constructor of the
   attribute.
2. **On the wire it is the room `$user/me`.** A player id can hold any character (the authenticator chooses it), so it
   cannot be a topic segment, and it need not be on the wire at all: a connection belongs to one player. Clients
   publish `rooms/$user/me/sys/{join|leave|sync|history}`, and every inbox message of the channel says
   `"room":"$user/me"`. The gateway maps `$user/me` to the connection's own channel (`$user/{player}`) before it asks
   the room, and writes `$user/me` back into every envelope of a `$user/...` room (reply, snapshot, event, closure).
   A client therefore cannot even name another user's channel; the room checks again all the same (only its owner
   may create or join it). `cmd/...` to `$user/me` is refused as a bad topic: the channel takes no commands from
   clients. Wire change: `docs/protocol.md` (CONNACK property, topics, a section on the channel) and a new golden
   file with an event of the channel, read by the tests of both clients.
3. **Opt-in on the gateway, announced in CONNACK.** `GrainWireGatewayOptions.UserChannels` (default `false`). When it
   is on, CONNACK carries the user property `gw-user-channel` (value `1`) and the gateway accepts `$user/me`; when it is
   off, nothing changes for anyone and `$user/me` gets `unknown-room-type`. An app that does not use the channel pays
   nothing: no grain per user, no join, no bytes. Nothing to register on the silo: the grain ships in
   `GrainWire.Abstractions`, and `AddGrainWire` sets its defaults.
4. **The client joins it as part of connecting, and never leaves it.** (Changed in review: it was joined lazily, the
   first time the app read it, and a connected client could miss notices until then.) Both clients expose the
   channel as `client.user` / `client.User`, a small `UserChannel` object (`on`, `onAny`, `onSnapshot`, `history`,
   `sync`), or `undefined`/`null` while the server of the current connection does not announce it; the object and
   its handlers live as long as the client. When the server announces it, the client joins `$user/me` right after
   subscribing, and `connect()` / `ConnectAsync` completes once that join is answered, so a notice sent from then on
   reaches it. It joins again on every reconnect, with its place in the channel's history, like any room it is in.
   The handlers that should see the first join's catch-up go in a new option, `onUserChannel` / `OnUserChannel`,
   called with the channel before the first connection. The cost: every connection of a gateway with
   `UserChannels` on activates its player's channel grain. The channel is
   permanent: a closure (`$closed`, `room-not-found`, `not-member`, `stale-room`) does not end it for the client; it
   joins again with its back-off. It has no `request`, `send` or `leave`. For a third-party client, the protocol says
   the same in a few lines: join `$user/me` after subscribing, on every connection, and treat it as any room.
   The gateway creates the channel on that join whatever `create` says, and it does not count against
   `MaxRoomsPerConnection` or `RoomCreationsPerMinute`.
5. **Sending: through `IRoomCommands` (#47), to a framework method of the channel.**
   * `Task<UserNoticeOutcome> SendToUserAsync(PlayerId player, string name, object? data = null, bool keep = false, CancellationToken cancellationToken = default)`
     and `void PostToUser(PlayerId player, string name, object? data = null, bool keep = false)` (one-way), on the
     same service, so that server code has one entry point for reaching rooms and users.
   * The payload is written once, by the caller, with its `IRoomSerializer`, and travels as bytes to the room and
     into the event as it is: it is not read or written again in the room. That is why the call goes to a grain
     method of the channel (`IUserChannelGrain.Notify` / `[OneWay] PostNotify`) and not through `ServerCommand` with
     a handler: a handler would read the payload into an object and write it again, and #47's rule that a command
     never creates a room does not fit a kept notice (decision 6). It is still one room operation: commit, then
     publish.
   * `UserNoticeOutcome`: `Sent` (the user has the channel open on a connection; the notice went to them, and was
     kept too when `keep` was set), `Kept` (nothing open; kept for them), `Dropped` (nothing open and not kept).
     A save that fails throws `RoomNotCommittedException` only when the channel read its storage back without the
     notice (nothing was kept; safe to send again), and `RoomOutcomeUnknownException` when storage may hold it (the
     provider wrote and then failed, or could not be read back). The grain answers a serializable result and
     `RoomCommands` turns it into the exception: an exception of the room would not cross Orleans. An Orleans failure
     throws, as for `SendAsync`.
   * Checks (`ArgumentException`, nothing sent): the player id is 1 to 256 characters (the gateway's own limit) and
     not `PlayerId.Server`; the event name is not empty and does not start with `$` (the rule of `Broadcast`).
   * No command id: a retry of a kept notice after a timeout may keep it twice. The app can carry its own id in the
     payload. (Easy to add later through the de-duplication log, if asked.)
6. **What happens to a notice.** In the channel, in one operation:
   * The owner is online (a connection is attached): `SendTo(owner, name, data, keep)`. Outcome `Sent`.
   * The owner is a member but reconnecting (in the grace period): kept when `keep`, otherwise dropped. A notice
     sent into a stream nobody receives would only be skipped by the next snapshot.
   * The owner is not a member: kept only when `keep` and the channel has a storage provider. The channel is then
     created by the notice if it does not exist yet (new incarnation), and the event is kept for the owner, as
     `SendTo(..., keep: true)` does today for a player who is not in a room. Without storage there is nowhere to keep
     it: an in-memory room ends with its last member (rooms.md), so the notice is `Dropped`, and the docs say that
     `keep` needs a storage provider for a user who has nothing open.
   * A channel left with no member deactivates when the operation ends (`DeactivateOnIdle`), so notices to users who
     are away never pile up activations.
7. **Catch-up.** As kept events are today: a client that comes back (a reconnect, a lost event, a restart of the
   channel) names its place and gets what was kept meanwhile in the snapshot's `missed`, marked replayed, before
   newer notices; `gap` when more was missed than one catch-up carries. (Changed in review:) a client that starts
   fresh (a new tab, the app started again) names `h: 0` without `ri`, which any room takes as the start of its
   history, so the first join replays what the channel keeps (at most 100 notices and 32 KiB, `gap` beyond). The
   channel also takes a place in another incarnation (one created anew while the client was away) as the start. `history()` / `GetHistoryAsync()` read older ones; a page without `before` waits for
   the channel's first snapshot, so it continues from the catch-up. Dropping or replaying "unread" state is the
   app's business; each kept notice has a history position it can remember.
8. **Limits, per user.** The channel's `RoomOptions` are named `$user`, set with
   `gw.ConfigureUserChannels(options => ...)` (and by `ConfigureAllRooms`). `AddGrainWire` sets these defaults first,
   lower than a room's, since a user channel holds notices and not content: `History.MaxEvents` 100,
   `History.MaxBytes` 64 KiB, `History.MaxAge` 7 days. `StorageProvider` none (in memory), `GracePeriod` 30 s as for
   any room. With a storage provider, a channel that has kept something stays in storage, with at most those
   limits, like any persistent room with no members.
9. **The chat sample** loses `InboxRoom`, its state, its owner checks and the client's join of it: `RoomNotifier.Inbox`
   becomes `rooms.PostToUser(...)`, and the Blazor client's `Inbox` subscribes to `client.User`. The chat server turns
   `UserChannels` on.

## Performance and memory

* **Nothing for an app that does not turn it on.** No CONNACK property, no join, no grain. The topic parser looks at
  `$user` only for a topic it would otherwise refuse, so a room's topic takes the same path as before.
* **Hot path of rooms unchanged.** The only addition on the delivery path is a first-character check of the room key
  where an envelope writes `room` (one byte compared per envelope; a `$user/...` key becomes the constant
  `$user/me`, no allocation). The room's command path is not touched. Checked with `bench/GrainWire.Bench run --runs 3`
  on `main` (twice) and on the branch, `DOTNET_GCDynamicAdaptationMode=0` for bytes allocated, same machine and
  session; the medians go in the PR.
* **What the channel costs when used:** per player online, one room activation; per connection, one more room
  attachment on its gateway (what a connection pays today for each room it is in) and one join round trip on
  connect, which the client does lazily. That is what the chat sample's `InboxRoom` costs today, without the app's
  code.
* **A notice:** the payload is serialized once (by the caller) and rendered once into an event template by the
  gateway; the room copies no state (the channel's state is empty; `RollbackMode` does not matter) and runs no
  handler. In memory, a notice saves nothing. With storage, a kept notice is one write; a dropped one is no write.
  `PostToUser` is one-way: no response message.
* **A user who is away:** a notice to them costs one activation (and one read with storage), which deactivates at
  once; no per-user state is left in memory.
* **Bounded:** the channel's history is bounded per user (decision 8), and everything else is the room's existing
  bounded state. The gateway's per-connection structures are those of any room.

## Steps

1. Abstractions: `UserChannel` constants (`$user`, `me`, `$user/me`), `RoomTypeAttribute` internal constructor for the
   reserved name, `UserChannelGrain` + `UserChannelState`, `IUserChannelGrain` + `UserNoticeRequest` (internal),
   `UserNoticeOutcome` (public), the notice operation in `RoomGrain` (`private protected`), `IRoomCommands`
   `SendToUserAsync` / `PostToUser`, defaults and `ConfigureUserChannels` in `AddGrainWire`.
2. Gateway: `UserChannels` option, CONNACK property, `ClientTopic` accepts `rooms/$user/me/sys/...`, the mapping to
   `$user/{player}` (made per request: the channel gets only joins, syncs and history requests), forced create, exemptions from the room count and the creation
   limit, `$user/me` in every envelope.
3. .NET client: announced flag from CONNACK, `UserChannel` facade, permanent room (rejoins instead of closing,
   joined lazily, rejoined on reconnect even before its first join succeeded).
4. TypeScript client: the same.
5. Tests:
   * Room tests (fake gateway): `Sent` to an online owner on all their connections; `Dropped` with nobody;
     reconnecting owner keeps only `keep`; `Kept` for a non-member with storage, created by the notice, caught up on
     join with the place and readable with history; in memory a non-member's kept notice is `Dropped`; only the owner
     may join; argument checks of `SendToUserAsync` / `PostToUser`; `PostToUser` delivers.
   * Gateway tests (Orleans test cluster): CONNACK property on/off; `$user/me` maps to the connection's own channel
     and envelopes say `$user/me`; two connections of a player on two gateways both receive; `cmd` to `$user/me`
     refused; option off answers `unknown-room-type`; the channel does not count against `MaxRoomsPerConnection`.
   * `ClientTopic` parse tests; envelope tests for the room name.
   * .NET client and TS client tests: `user` is absent without the property; joined during connect from `h: 0`;
     handlers from `onUserChannel` get the catch-up; the offer is followed per connection; notices arrive;
     a reconnect rejoins with the place and replays what was kept; a closure rejoins instead of closing; no
     request/send/leave; golden file.
6. Chat sample rewritten (decision 9).
7. Docs: `docs/protocol.md` + `docs/protocol-golden`, `docs/rooms.md` (a section "A channel for each user"),
   `docs/api-reference.md`, `docs/security.md` (who can read a channel; reserved `$user`), `docs/hosting.md` if it lists
   gateway options, `README.md`, `clients/ts/README.md`, `CHANGELOG.md`, and this plan as
   `docs/plans/2026-12-19-user-channel.md`.
8. Build with 0 warnings; all tests: .NET (with `GrainWire.Bench.Tests`), TypeScript typecheck and tests, the chess
   browser tests and `tests/blazor-e2e` (the chat sample changes). Benchmark before and after.
