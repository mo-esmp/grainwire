# GrainWire feed sample

Notice feeds for a team: release notes, incidents, deploys. A feed is a room, and the room **keeps** what is posted
([Keeping events](../../docs/rooms.md#keeping-events)). There is no database and no history API: a reader who was
away is caught up by GrainWire, and pages back through older notices with one call.

- [`Feed.Contracts/FeedContract.cs`](Feed.Contracts/FeedContract.cs): the feed's commands and events, declared once.
  Its build writes [`feed.contract.ts`](Feed.WebClient/src/feed.contract.ts) for the browser client.
- [`Feed.Server/Feeds/FeedRoom.cs`](Feed.Server/Feeds/FeedRoom.cs): the room. A notice is broadcast with
  `keep: true`; a `@name` in it sends that person a private kept event; the topic is state, and its event is not kept.
- [`Feed.Server/FeedServerHost.cs`](Feed.Server/FeedServerHost.cs): the storage provider and the history limits.
- [`Feed.Server/Feeds/AnnouncementEndpoints.cs`](Feed.Server/Feeds/AnnouncementEndpoints.cs): how another system
  posts to a feed, with `IRoomCommands`, also when nobody has it open.
- [`Feed.WebClient/src/main.ts`](Feed.WebClient/src/main.ts): the browser client, on `@grainwire/client`.

What it shows:

| | Where |
|---|---|
| An event the room keeps | `post` and `announce` broadcast `posted` with `keep: true`. |
| An event it does not keep | `set-topic` changes the state and broadcasts `topic-changed`. A reader who was away gets the topic with the snapshot. |
| Catching up | A reader whose connection dropped gets what was posted meanwhile, through the same `on("posted")` handler, marked `meta.replayed`. The page puts them under "While you were away". |
| A long absence | A reader away longer than the grace period is removed from the feed. When the client comes back it joins again, and is caught up the same way. |
| A gap | One catch-up carries at most 100 notices. Past that the snapshot says `historyGap`: the page starts again from the notices it got and says that some were missed. |
| Paging back | "Load earlier" calls `room.history({ limit: 30 })` until `more` is false. |
| A private kept event | `@bob` in a notice sends `mentioned` to bob with `keep: true`, also while bob is not in the feed. Only bob reads it. |
| History that outlives the readers | The feed's rooms have a storage provider, so a feed nobody has open keeps its notices, and an announcement can be posted to it. |
| Limits | `History.MaxEvents` (500) and `History.MaxAge` (30 days), in `FeedServerHost.cs`. |
| A safe retry from server code | The endpoint passes the `Idempotency-Key` header as the command id. |

### Why a feed, and not the chat sample

[The chat sample](../Chat/README.md) keeps its messages in its database. Two of its rules are not what a kept event
does: a member reads every public event a room kept, also one from before they joined, where a chat member sees only
messages sent after they were added; and a chat needs search, which the room's history does not offer. A feed wants
exactly the first: whoever opens it reads what it holds.

## Run it

You need the .NET 11 SDK and Node.js. Run the commands from the repository root.

Build the TypeScript client once, then the page, which is written into the server's `wwwroot`:

```bash
cd clients/ts && npm ci && npm run build && cd ../..
cd samples/Feed/Feed.WebClient && npm ci && npm run build && cd ../../..
```

Start the server:

```bash
dotnet run -f net11.0 --project samples/Feed/Feed.Server
```

Open <http://localhost:5400>, pick a feed (`releases`, say) and open it. Your name is made up for you and kept in
local storage; change it on the first page. Open the same feed in a second browser or a private window as someone
else.

`npm run dev` in `Feed.WebClient` serves the page with hot reload on another port and forwards `/mqtt` to the server.

Open <http://localhost:5400/grainwire/> to watch the feeds on the [dashboard](../../docs/dashboard.md). The server
maps it only in Development.

## Things to try

- **Post live.** Two readers in one feed. A notice appears for both.
- **Drop and come back.** Turn off one browser's network (DevTools → Network → Offline), post from the other, turn
  it back on. The notices arrive under "While you were away", in order, each once.
- **Stay away longer.** Stay offline for more than 30 seconds, the grace period. The other reader's page stops
  showing you as reconnecting: you were removed. Come back, and you are caught up all the same.
- **Mention someone.** Post `@name` with the other reader's name. It shows in their Mentions, and in nobody else's.
  Mention a name that has never opened the feed: when they open it, the mention is there.
- **Announce into an empty feed.** Close every tab of a feed, then:

  ```bash
  curl -X POST http://localhost:5400/api/feeds/releases/announcements \
    -H "Content-Type: application/json" -H "Idempotency-Key: build-41" \
    -d '{"author": "ci-bot", "text": "Build 41 passed"}'
  ```

  Send it twice: the second answers with the same notice and posts nothing. That is what makes a retry safe: when
  the server answers `503` with `outcome-unknown`, the notice may have been posted, so send it again with the same
  key, or, without a key, look at the feed first. Open the feed: the announcement is
  there. A feed that was never opened answers `404`; an announcement does not create one.
- **Miss a lot.** Go offline and post more than 100 notices (a loop of the `curl` above, without the key). Come back:
  the page says some were missed, and "Load earlier" reads them.
- **Change the topic.** Go offline in one browser, set the topic in the other, come back. The topic is there and no
  notice was replayed for it.

## What the sample leaves out

- **History across a restart.** The feeds' storage is Orleans' memory provider: a feed nobody has open keeps its
  notices, but nothing outlives the server. Name a durable provider (ADO.NET, Redis, Azure Storage, ...) in
  `FeedServerHost.cs` and nothing else changes.
- **Sign-in.** The gateway uses the development authenticator: the name a client gives is its identity, and it
  refuses to run in Production. A real app registers its own `IConnectionAuthenticator`
  ([Security](../../docs/security.md)). The announcements endpoint has no sign-in either, so it is mapped only in
  Development.
- **Who may post.** Anyone who opens a feed may post and set its topic. A real feed gives readers a role, and
  limits `post` and `set-topic` with `Roles`.
- **Mentions beyond five.** One notice tells at most five people. Every private event counts against the feed's
  500, so the bound stops one notice from pushing the public ones out.
- **Search, editing and deleting notices, read positions kept on the server.** A kept event cannot be changed or
  searched; an app that needs those keeps its notices in its own store, as the chat sample does.

## Develop

The server is covered by tests in `tests/GrainWire.Tests`:
[`FeedServerTests.cs`](../../tests/GrainWire.Tests/FeedServerTests.cs), through the .NET client and the endpoint,
[`FeedAnnouncementTimeoutTests.cs`](../../tests/GrainWire.Tests/FeedAnnouncementTimeoutTests.cs) and
[`FeedRulesTests.cs`](../../tests/GrainWire.Tests/FeedRulesTests.cs).

The client has browser tests, [`feed.spec.ts`](Feed.WebClient/e2e/feed.spec.ts): readers who drop, are removed,
miss more than one catch-up carries and page back (also with a page that was on its way when the gap came), mentions,
the topic, an announcement into an empty feed, Back while a feed is opening, and a name changed in another tab.
`npm run e2e` in `Feed.WebClient` builds the page and starts the server on ports of its own with a grace period of
3 seconds (run `npm ci` and `npx playwright install chromium` once first).
