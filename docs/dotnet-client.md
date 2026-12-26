# The .NET client

`GrainWire.Client` joins rooms from any .NET app: a desktop or mobile app, Blazor WebAssembly, a service, a bot or a test.
It is built on [MqttWire](https://github.com/mo-esmp/mqttwire) and does not depend on Orleans.

```csharp
using GrainWire.Client;

await using GrainWireClient client = await GrainWireClient.ConnectAsync(new GrainWireClientOptions
{
    Url = new Uri("wss://example.com/mqtt"),
    AccessTokenProvider = async cancellationToken => await FetchTokenAsync(cancellationToken),
});

Room<ChessView> room = await client.JoinAsync<ChessView>("chess", gameId, new JoinOptions { Create = true });

room.OnSnapshot((view, info) => Render(view));                       // after joining, reconnecting, or catching up
room.On<Move>("moved", move => ApplyMove(move));                     // in order, each exactly once
room.OnPresence(change => ShowStatus(change.Player, change.Status)); // Online, Reconnecting, Left
room.OnClosed(info => ShowClosed(info.Reason));                      // Closed, Kicked, Removed, Lost

try
{
    await room.RequestAsync("move", new Move("e2", "e4"));           // completes once the move is committed
}
catch (RejectedException error)
{
    ShowMessage(error.Reason);                                       // the room refused it; nothing changed
}
catch (OutcomeUnknownException)
{
    await room.SyncAsync();                                          // no reply in time: look at the state
}
```

## Install

```bash
dotnet add package GrainWire.Client --prerelease
```

The package is not on NuGet yet. Until it is, build it from the repository, as [Getting started](getting-started.md) says. It
has a build for .NET 10 and one for .NET 11.

## Handlers and threads

Every member of the client and its rooms may be used from any thread. Your handlers are called one at a time and in order, on
a thread-pool thread.

- **An app with a screen** switches to its UI thread inside the handler: `Dispatcher.Invoke` in WPF,
  `MainThread.BeginInvokeOnMainThread` in MAUI, `InvokeAsync(StateHasChanged)` in a Blazor component.
- **A slow handler holds up the calls after it, not the connection.** Once 1,000 calls wait (`MaxPendingHandlerCalls`), or
  calls for 16 MiB of messages (16 times `MaxIncomingMessageBytes`), a room skips ahead and goes on from a fresh snapshot, as
  after a reconnect. Kept events that were skipped are replayed first.
- **Each `On...` returns an `IDisposable`**: dispose it to remove the handler.
- **What a handler throws** goes to the option `OnHandlerError`, and the client carries on. Without that option it is ignored,
  so set it.

Events are not applied to `room.View` for you: it is the latest snapshot. Apply events to your own state in the `On`
handlers, and replace it in `OnSnapshot`.

## Data

Data is JSON, read and written with `System.Text.Json` and camelCase names. `SerializerOptions` changes that.
`RequestAsync<TResult>` returns what the handler on the server returned, and `JoinAsync` without a type leaves the view as a
`JsonElement`.

With `Format = WireFormat.MessagePack` the messages are smaller, when the server offers it
([MessagePack](api-reference.md#messagepack)). Your code stays the same.

## Typed rooms

When the server declares a [room contract](contracts.md), the client gets a proxy with a method for each command and event, and
a wrong name does not compile:

```csharp
[RoomProxy(typeof(IChessRoom))]
public sealed partial class ChessRoom;

ChessRoom chess = await ChessRoom.JoinAsync(client, gameId, new JoinOptions { Create = true });
chess.OnMoved(moved => Apply(moved));
await chess.Move(new MoveRequest("e2", "e4"));
```

## Blazor WebAssembly

The client runs in the browser too, on the browser's own WebSocket. Most settings of `ConfigureWebSocket` are not supported
there. The [chess](../samples/Chess/README.md) and [chat](../samples/Chat/README.md) samples each have a Blazor client.

## Look something up

- [Connecting](api-reference.md#connecting): every option, with its default
- [The room](api-reference.md#the-room): what it tells you and what you can do with it
- [The user channel](api-reference.md#the-user-channel): notices outside any room
- [Kept events](api-reference.md#kept-events): what a client that was away gets, and reading older ones
- [Errors](api-reference.md#errors): how a request can fail, and what to do then
