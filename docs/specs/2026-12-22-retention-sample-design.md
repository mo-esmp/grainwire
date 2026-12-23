# A sample that shows message retention (design)

Date: 2026-12-22
Status: built for [#23](https://github.com/mo-esmp/grainwire/issues/23), and replaced a day later by
[the delivery sample](2026-12-23-delivery-sample-design.md), which shows the same with an app from the real world.
Builds on: [message retention](2026-11-30-message-retention-design.md), whose non-goals name this sample.

## 1. Intent

Retention lets a room keep events, catch a returning client up and page back
([the design](2026-11-30-message-retention-design.md)). No sample showed it: `samples/Chat` keeps its own history in
SQLite. The issue asked the design to settle three things; this document answers them.

## 2. Decisions

1. **A new sample beside Chat, `samples/Feed`, and Chat stays as it is.** A feed of notices reads a kept event the way
   retention defines it: whoever opens the feed reads every public notice it holds, also those from before they
   came. Chat does not, and moving it would need:
   - a public hook in `RoomGrain` for who may read which kept event, applied to catch-ups and pages, for its rule that
     a member sees only messages sent after they were added (retention design, section 9, item 3);
   - its messages in SQLite still, for search, so every message would be stored twice, in two stores that one commit
     does not cover;
   - and its history beyond the room's bound still paged from the database, so the client would stitch two sources,
     which is what a retention sample should not show.
2. **No read hook in GrainWire.** Nothing in the feed needs it. Section 9, item 3 of the retention design stands.
3. **The feed's rooms have a storage provider**, Orleans' memory provider as in the chess sample. A feed nobody has
   open stays with its notices, and server code can post to it. Nothing outlives the server; the README says which
   one line changes for a durable provider. A storage provider written for the sample would show history across a
   restart, at the cost of a provider (versions, a serializer) that is not what the sample is about.

## 3. The sample

- A room per feed, `feed/{id}`, created by the first reader who opens it with a title. Anyone whose name fits the
  sample's name rule (3 to 24 of `a-z 0-9 _ . -`, starting and ending with a letter or digit) may open it; the rule
  is checked on create and on join, so a name a mention cannot spell neither joins nor creates a feed.
- `post` (members) and `announce` (server code, `From = CommandSenders.Server`) broadcast `posted` with `keep: true`.
  A notice is 1 to 1,000 characters once trimmed, with no control character but line breaks and tabs and no half of
  a surrogate pair.
- Each `@name` in a notice, at most five, distinct, not the author, gets `mentioned` with `keep: true`, also when they
  are not in the feed. The bound keeps one notice from filling the history, which keeps the newest events by count,
  with private copies.
- `set-topic` changes the state and broadcasts `topic-changed` without `keep`: a returning reader gets it with the
  snapshot.
- Limits: `History.MaxEvents = 500`, `History.MaxAge = 30 days`. Grace period 30 seconds (3 in the browser tests).
- `POST /api/feeds/{id}/announcements`, in Development only (it has no sign-in): `IRoomCommands.SendAsync`, with the
  `Idempotency-Key` header (1 to 64 visible ASCII characters) as the command id, prefixed so it meets no other server
  code's ids. 200 with the notice, 400 for what is not valid, 404 for a feed that does not exist (a command never
  creates a room), 503 when the room did not answer. On a timeout the notice may have been posted: the answer says to
  send it again with the same key when the call had one, and otherwise to check the feed first.
- The browser client (TypeScript, no framework) keys notices by history position, marks a catch-up, starts again
  from the replayed notices after a gap, pages with `history()`, holds at most 1,000 notices (past that, pages name
  where they end), and writes every value into the page as text. A page asked for before a gap is dropped when it
  comes, since it ends before a hole the page no longer shows. A connection or join that finishes after the reader
  opened another route is not shown, and the feed is left unless the new route shows it. The name is the player id
  and local storage is shared by tabs, so a tab connects again whenever the name it opens a feed with is not the one
  its connection was made with.

## 4. Costs

Nothing in the packages changes, so nothing is measured. A post is one storage write, and every 64th kept event one
more (retention design, 5.5); a notice with five mentions is six kept events, which the mention bound limits.

## 5. Testing

- .NET (`FeedServerTests`, `FeedRulesTests`): kept and read later with its position; an announcement into an empty
  feed and into one that does not exist; the idempotency key, once and refused; a member cannot announce; text,
  topic, title, author and name rules; mentions to a reader who never joined, read by no one else, once, at most
  five; the topic in the snapshot and in no page; the history limit.
- Browser (`samples/Feed/Feed.WebClient/e2e`): live; caught up after a dropped connection and after removal; an
  announcement into an empty feed; more missed than one catch-up, then paging back to the first with no duplicate;
  mentions; the topic; markup shown as text; a page asked for before a gap; Back while a join is on its way; a name
  changed in another tab.
