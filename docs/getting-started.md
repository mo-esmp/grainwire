# Getting started

Build a small chat room: a server with one room class, and a web page that talks to it.
It takes about fifteen minutes. Your application needs the .NET 10 or the .NET 11 SDK;
building the packages yourself, as below, needs the .NET 11 SDK and Node.js 20 or later.

> GrainWire is in preview and its packages are not on NuGet or npm yet. Until they are, build
> them from this repository, in this order: `npm ci && npm run build && npm pack` in `clients/ts`,
> then `dotnet pack -c Release -o artifacts` at the root. The code below was run against packages built that way.

## 1. Create the server

```bash
dotnet new web -n MyRooms
```

```bash
cd MyRooms
```

```bash
dotnet add package GrainWire.Server --prerelease
```

`GrainWire.Server` brings in the room base class and Orleans.

## 2. Write a room

Replace `Program.cs` with:

```csharp
using GrainWire;
using GrainWire.Server;

var builder = WebApplication.CreateBuilder(args);

builder.UseOrleans(silo =>
{
    silo.UseLocalhostClustering();
    silo.AddGrainWire();
});
builder.Services.AddGrainWireGateway();

var app = builder.Build();
app.UseDefaultFiles();
app.UseStaticFiles();
app.MapGrainWire();
app.Run();

[GenerateSerializer]
public class ChatState
{
    [Id(0)] public List<ChatLine> Lines { get; set; } = new();
}

[GenerateSerializer]
public record ChatLine([property: Id(0)] string From, [property: Id(1)] string Text);

public record SayRequest(string Text);

[RoomType("chat")]
public class ChatRoom : RoomGrain<ChatState>
{
    [OnMessage("say")]
    public void Say(PlayerId player, SayRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.Text)) Reject("Say something first.");

        var line = new ChatLine(player.Value, request.Text.Trim());
        State.Lines.Add(line);
        if (State.Lines.Count > 100) State.Lines.RemoveAt(0);   // the snapshot carries the last 100 lines

        Broadcast("said", line);
    }
}
```

What is in there:

- `[RoomType("chat")]` names the room type. Every chat room is one `ChatRoom` grain, and its
  `State` belongs to that room alone.
- `[OnMessage("say")]` handles the `say` command. `player` comes from the connection, never
  from the message, so a client cannot pretend to be someone else.
- `Reject(...)` ends the command. Nothing the handler did is kept, and nothing is sent.
- `Broadcast(...)` is held back until the command has finished successfully. Then every member
  gets the event, in order.
- The state must be marked `[GenerateSerializer]` with an `[Id]` on each member. That is what
  lets GrainWire copy it (to undo a failed command) and save it.

## 3. Write the page

Create `wwwroot/index.html`:

```html
<!doctype html>
<meta charset="utf-8" />
<title>Chat</title>
<ul id="lines"></ul>
<form id="form"><input id="text" autocomplete="off" autofocus /> <button>Say</button></form>
<p id="status"></p>

<script type="module">
  import { connect, RejectedError } from "https://esm.sh/@grainwire/client";

  const name = prompt("Your name?") || "guest";
  const client = await connect({ url: `ws://${location.host}/mqtt`, username: name });
  const room = await client.join("chat", "lobby", { create: true });

  const lines = document.querySelector("#lines");
  const show = (line) => (lines.appendChild(document.createElement("li")).textContent = `${line.from}: ${line.text}`);

  // A snapshot arrives after joining, after a reconnect, and whenever the page had to catch up.
  room.onSnapshot((view) => {
    lines.replaceChildren();
    view.lines.forEach(show);
  });
  room.on("said", show);
  room.onPresence((p) => (document.querySelector("#status").textContent = `${p.player} is ${p.status}`));

  document.querySelector("#form").addEventListener("submit", async (event) => {
    event.preventDefault();
    const input = document.querySelector("#text");
    try {
      await room.request("say", { text: input.value });
      input.value = "";
    } catch (error) {
      alert(error instanceof RejectedError ? error.reason : error.message);
    }
  });
</script>
```

In a real project, install the client with `npm install @grainwire/client` and import it through
your bundler.

## 4. Run it

```bash
dotnet run
```

Open the address it prints in two browser windows, with two different names, and chat.

Things to try:

- **Send an empty message.** The room rejects it and tells only you.
- **Open a third window.** It gets the earlier lines right away, from the snapshot.
- **Go offline** in one window (DevTools → Network → Offline). The others see
  "… is reconnecting". Go back online: the page catches up by itself.

## Using the .NET client

The same room can be used from a .NET app: a desktop or mobile app, a bot, a service, or a test.
`GrainWire.Client` behaves like the browser client and does not depend on Orleans.

```bash
dotnet new console -n ChatConsole
```

```bash
cd ChatConsole
```

```bash
dotnet add package GrainWire.Client --prerelease
```

Replace `Program.cs` with the following, and put the port your server printed in the address:

```csharp
using GrainWire.Client;

Console.Write("Your name? ");
var name = Console.ReadLine() is { Length: > 0 } typed ? typed : "guest";

await using var client = await GrainWireClient.ConnectAsync(new GrainWireClientOptions
{
    Url = new Uri("ws://localhost:5000/mqtt"),
    Username = name,
});
var room = await client.JoinAsync<ChatView>("chat", "lobby", new JoinOptions { Create = true });

// A snapshot arrives after joining, after a reconnect, and whenever the client had to catch up.
room.OnSnapshot((view, _) => view?.Lines.ForEach(Show));
room.On<ChatLine>("said", Show);
room.OnPresence(p => Console.WriteLine($"({p.Player} is {p.Status})"));

while (Console.ReadLine() is { } text)
{
    try
    {
        await room.RequestAsync("say", new { text });   // completes once the room has committed it
    }
    catch (RejectedException rejected)
    {
        Console.WriteLine(rejected.Reason);
    }
}

static void Show(ChatLine line) => Console.WriteLine($"{line.From}: {line.Text}");

record ChatView(List<ChatLine> Lines);
record ChatLine(string From, string Text);
```

Run it next to the browser windows and chat between them. Handlers are called one at a time, in
order, on a background thread; in a UI app, switch to the UI thread inside them.

Requests fail in the same ways as in the browser client: `RejectedException` (the room refused),
`RoomException` (it could not be processed), `OutcomeUnknownException` (no reply in time, which is
not a rejection), `NotConnectedException`, `RoomClosedException`, and `NotSentException` for a
request the server does not take at the client's `CommandQoS` or, in .NET, at its size.

## What you did not have to write

Topics, subscriptions, message ordering, who is online, reconnecting, catching up after a lost
message, retrying a request safely, and undoing a failed command. That is what GrainWire is for.

## Next

- [Agent skills](agent-skills.md): what a coding assistant needs to help you with GrainWire.
- [Rooms](rooms.md): hooks, roles, private events, kicking, deadlines, saving.
- [API reference](api-reference.md): every room and client API, with its purpose.
- [Guarantees](guarantees.md): exactly what is promised about ordering and delivery.
- [Security](security.md): replace the development authenticator before going live.
- [Hosting](hosting.md): one process, a cluster, or separate gateways.
- [The chess sample](../samples/Chess/README.md): a complete small game.
