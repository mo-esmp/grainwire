# GrainWire delivery sample

Friday evening in Amsterdam. Ada is hungry and orders noodles. The shop on Zeedijk takes the order, Ben gets on his
bicycle, and Ada watches him come over a live map of the city. Then her metro goes into a tunnel.

Every order is a **room** with three members: the customer, the shop and the courier. The room holds where the order
stands, decides who may do what, does by itself what nobody does in time, and catches up a phone that was away. There is
no database and no polling, and no map service: the streets are in the repository.

![Ada's order on its way, on the night map](../../site/src/assets/shots/delivery.jpg)

## Run it

You need the .NET 11 SDK and Node.js 20 or later. Run the commands from the repository root.

Build the TypeScript client once, then the page, which is written into the server's `wwwroot`:

```bash
cd clients/ts && npm ci && npm run build && cd ../..
cd samples/Delivery/Delivery.WebClient && npm ci && npm run build && cd ../../..
```

Start the server:

```bash
dotnet run -f net11.0 --project samples/Delivery/Delivery.Server
```

Open <http://localhost:5400>. The city is busy already: nine simulated couriers, four shops and seven other hungry
people. It runs six times faster than a real one, so an order takes about two minutes and not a quarter of an hour.

`npm run dev` in `Delivery.WebClient` serves the page with hot reload on another port and forwards `/mqtt` and `/api` to
the server. Open <http://localhost:5400/grainwire/> to watch the rooms on the [dashboard](../../docs/dashboard.md),
which the server maps only in Development.

## Things to try

- **Order, and take the metro into a tunnel.** The button cuts the phone's connection without a word to the server.
  Ben rides on. When you leave the tunnel, the steps you missed arrive in order, marked "while you were away", and Ben
  jumps to where he is now. "On the wire" shows each message from the room, and which ones it keeps.
- **Send Ben a note.** "The bell is broken, call me." Only he gets it. The shop cannot read it, not even in the room's
  history.
- **Run a kitchen.** Open "Kitchen" in a second window, choose a shop, and order from it in the first. Accept it, or
  refuse it, or do nothing: after a minute the room cancels the order by itself.
- **Ride yourself.** Open "Courier" and wait for a job. Click the map to take another way; the customer sees your new
  route at once. At the door you need the code that only the customer can see.
- **Answer as a till.** A real shop has a till, and a till speaks HTTP. Take the kitchen over, order, copy the order's id
  from the address, and send:

  ```bash
  curl -X POST http://localhost:5400/api/orders/<id>/accept \
    -H "Content-Type: application/json" -H "Idempotency-Key: till-41" -d '{"minutes": 8}'
  ```

  Send it twice: it is done once. When the answer is `503` with `outcome-unknown`, send it again with the same key.
- **Watch the whole city.** "City" shows every courier and every open order. Click a courier to ride along.

## Where the data comes from

| In the sample | In a real app |
|---|---|
| A courier's position, once a second, from a simulated phone or from the "Courier" page | The phone's GPS, sent with the same `position` command |
| The shop's "accept" and "ready", from a simulated till over HTTP or from the "Kitchen" page | The till the shop has already, over the same HTTP calls |
| The way through the streets, from the server's own street map | A routing service |
| The streets, the canals and the houses, from [OpenStreetMap](map/README.md) | The same, or a map service |

The simulated people are not a shortcut. Each has a connection of their own, on the .NET client, and they use nothing
but the room's commands and the HTTP endpoints. The server cannot tell them from real ones.

## How it works

- [`Delivery.Contracts/OrderContract.cs`](Delivery.Contracts/OrderContract.cs): what an order's room takes and sends,
  declared once. Its build writes
  [`delivery.contract.ts`](Delivery.WebClient/src/delivery.contract.ts) for the page.
- [`Delivery.Server/Orders/OrderRoom.cs`](Delivery.Server/Orders/OrderRoom.cs): the order.
- [`Delivery.Server/Cities/CityRoom.cs`](Delivery.Server/Cities/CityRoom.cs): the city, a second room. It knows who is
  on duty, finds a courier for an order, and sends its screens one picture a second.
- [`Delivery.Server/Orders/TillEndpoints.cs`](Delivery.Server/Orders/TillEndpoints.cs): how a till talks to an order.
- [`Delivery.Server/Streets/StreetMap.cs`](Delivery.Server/Streets/StreetMap.cs): the shortest way for a bicycle, with
  or without a closed bridge.
- [`Delivery.Simulator`](Delivery.Simulator): the people of the city.
- [`Delivery.WebClient`](Delivery.WebClient): the page, on `@grainwire/client` and Three.js.
- [`map`](map/README.md): the map data, with its own licence, and the scripts that made it.

| What it shows | Where |
|---|---|
| Events the room keeps | Every step of the order: `BroadcastStep(..., keep: true)`. A phone that was away gets the ones it missed, in order, each once. |
| Events it does not keep | The courier's position and route. Only the newest matters, and that one is in the snapshot, so an hour of riding stores nothing. |
| A private event that is kept | The note, for the customer and the courier alone. |
| A view for each member | `GetSnapshot`: the code at the door is in the customer's view and in no other. |
| Deadlines | The shop answers in time or the order is cancelled, and so is one whose food never gets ready; a job that is not taken goes to the next courier; nobody waits at a door for ever. They run with every phone in a pocket, and after a restart when the storage lasts. |
| Someone who disappears | A courier whose phone is silent for longer than the grace period loses the job before they have the food. With the food, the order waits for them. |
| Rooms that talk to each other | An order asks the city for a courier with `IRoomCommands`, from a deadline: what it tells others leaves only after its own change is saved. |
| Notices to a person | A new order reaches the shop on its own channel, also when its screen was off; a job offer reaches the courier. |
| Commands from outside | The tills' HTTP calls run the same code as the buttons on the page, with the `Idempotency-Key` as the command id. |

## Settings

In the section `Delivery` of `appsettings.json`, or on the command line, such as `--Delivery:Pace=1`:

| Setting | Default | |
|---|---|---|
| `Pace` | 6 | How many times faster than a real city it runs |
| `Couriers`, `Customers` | 9, 7 | How many simulated ones |
| `Simulate` | on in Development | Runs the simulated city at all |
| `ShopSeconds` | 60 | How long a shop has to accept |
| `LateSeconds` | 300 | How long after the promised time the food may be late |
| `OfferSeconds` | 30 | How long a courier has to take a job |
| `NoCourierSeconds` | 300 | How long an order waits for a courier |
| `DoorSeconds` | 300 | How long a courier waits at the door |
| `GraceSeconds` | 30 | How long a phone may be silent before its owner counts as gone |

## What the sample leaves out

- **Sign-in.** The gateway uses the development authenticator: the name a client gives is its identity, and it refuses
  to run in Production. A real app registers its own `IConnectionAuthenticator`
  ([Security](../../docs/security.md)). The tills' endpoints and the dashboard have no sign-in either, so they are
  mapped only in Development.
- **Orders that outlive the server.** The orders' storage is Orleans' memory provider. Name a durable one (ADO.NET,
  Redis, Azure Storage, ...) in `DeliveryServerHost.cs`, and nothing else changes.
- **A real phone's GPS.** A browser gives a page the position only over HTTPS, so the "Courier" page rides by itself.
- **More than one city, payment, and a menu that a shop can change.**

## Develop

The server is covered by tests in `tests/GrainWire.Tests`:
[`DeliveryServerTests.cs`](../../tests/GrainWire.Tests/DeliveryServerTests.cs), through the .NET client and the tills'
endpoints, [`DeliveryTillTimeoutTests.cs`](../../tests/GrainWire.Tests/DeliveryTillTimeoutTests.cs), and
[`DeliveryRulesTests.cs`](../../tests/GrainWire.Tests/DeliveryRulesTests.cs), which has the street map's too.

The page has browser tests, [`delivery.spec.ts`](Delivery.WebClient/e2e/delivery.spec.ts): the tunnel, a reload, a kitchen
run by hand, a visitor who rides, the map, and a page that opens too late. `npm run e2e` in `Delivery.WebClient` builds
the page and starts a faster server on ports of its own (run `npm ci` and `npx playwright install chromium` once first).
