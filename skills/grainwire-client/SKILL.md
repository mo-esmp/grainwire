---
name: grainwire-client
description: Connect an app to GrainWire rooms from .NET (GrainWire.Client) or TypeScript (@grainwire/client). Use when writing or reviewing code that joins rooms, sends commands, shows events, snapshots or presence, loads history, or handles reconnects and request errors with a GrainWire client.
license: MIT
---

# GrainWire client

One client per app or page; it carries all rooms. It reconnects, joins its rooms again, retries requests with the same
id and drops duplicates by itself: do not write any of that. There are no hubs, groups or connection ids.

```csharp
await using GrainWireClient client = await GrainWireClient.ConnectAsync(new GrainWireClientOptions
{
    Url = new Uri("wss://example.com/mqtt"),
    AccessTokenProvider = async ct => await tokens.GetAsync(ct),         // called for every connection; AccessToken is one fixed token
    OnUserChannel = user => user.On<Invite>("invite", ShowInvite),       // here, or notices kept while away are missed
    OnHandlerError = error => log.LogError(error, "A handler failed"),   // otherwise swallowed
});

Room<ChatView> room = await client.JoinAsync<ChatView>("chat", id, new JoinOptions { Create = true });
room.OnSnapshot((view, info) => Reset(view));                            // the state as it is now: replace, do not merge
room.On<Message>("message", (message, meta) => Add(message, meta.History));
room.OnPresence(change => ShowStatus(change.Player, change.Status));
room.OnClosed(info => ShowClosed(info.Reason, info.Message));

try
{
    await room.RequestAsync("send", new { text });                       // done once the room has committed it
}
catch (RejectedException e) { ShowError(e.Reason, e.Code); }             // refused: nothing happened
catch (OutcomeUnknownException) { ShowUnknown(); await room.SyncAsync(); }   // it may have happened
catch (NotConnectedException) { ShowOffline(); }                         // not sent
```

TypeScript has the same shape: `connect({ url, token: () => getToken(), onUserChannel })`,
`client.join("chat", id, { create: true })`, `room.onSnapshot`, `room.on`, `room.request`, and `RejectedError`,
`OutcomeUnknownError`, `NotConnectedError`.

## What is easy to get wrong

- **Without `Create = true`** joining a room that does not exist fails with `RoomException`, code `room-not-found`.
- **`room.View` does not follow events.** It changes only with a snapshot. Apply events to your own model in `On`.
- **An event that was missed is not repeated**; its effect is in the next snapshot. The exception is an event the room
  keeps (`meta.History` is set, `h` in TypeScript): missed ones come to the same `On` handler with `meta.Replayed`,
  in order, each once, *before* the snapshot handler runs. So a message list built from kept events must not be
  cleared in `OnSnapshot`.
- **One catch-up carries at most 100 kept events or 32 KiB.** When more was missed, `info.HistoryGap` is true: read the
  rest with `GetHistoryAsync` and put them in place by their position (`HistoryEvent.Position`, `meta.History`).
- **`room.GetHistoryAsync(limit, before)`** returns a page to the caller, oldest first, and does not call `On`. Without
  `before`, repeated calls walk further back by themselves. `page.More` says whether to go on. Pages count as requests:
  a loop that reads far back can be refused with the code `rate-limited`, so wait and go on.
- **`OutcomeUnknownException` is not a failure.** Do not send the command again as a new one: it could run twice. Look
  at the state first, or put an id of your own in the payload that the room checks.
- **Other exceptions** derive from `GrainWireClientException`: `RoomException` (could not be processed), `NotSentException`,
  `RoomClosedException`, and `ConnectException` from the first connect, which is *not* retried by itself.
- **.NET handlers run one at a time on a thread-pool thread**: switch to the UI thread in them, and do not block.
- **`LeaveAsync` does not give up the seat**: the player stays a member until the grace period ends. Send a command for
  that.
- **`Send` is fire and forget**: nothing reports a refusal. Use it for typing notices only.

## More

Read only what the task needs, at `https://raw.githubusercontent.com/mo-esmp/grainwire/main/`: `docs/api-reference.md`
("The client API": every option, member and error), `docs/guarantees.md`, `docs/contracts.md` (typed rooms for .NET and
TypeScript), and `clients/<dart|kotlin|swift|python|go|rust>/README.md` for the other clients. They describe the latest
source, which can be ahead of the installed package; the XML documentation beside the package's DLL matches it.
