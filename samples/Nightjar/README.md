# GrainWire heist sample: Nightjar

A heist for two. The **agent** stands in the gallery of a museum at night and sees what a person there would see. The
**hacker** sits at a desk with a map of the whole floor, three cameras, the switches, and the note with the vault's
code. Neither can open the vault alone, so they talk: on the phone, or across the table. The page has no voice chat.

It shows what a room does for a game that moves: two players who are told different things, a clock they share, and
nothing sent while nothing changes.

- [`Nightjar.Contracts/NightjarContract.cs`](Nightjar.Contracts/NightjarContract.cs): the commands and events,
  declared once. Its build writes [`nightjar.contract.ts`](Nightjar.WebClient/src/nightjar.contract.ts) for the page.
- [`Nightjar.Server/Heist/NightjarRoom.cs`](Nightjar.Server/Heist/NightjarRoom.cs): the room. It seats the two, runs
  the heist's clock, and sends each player what they may know.
- [`Nightjar.Server/Heist/HeistGame.cs`](Nightjar.Server/Heist/HeistGame.cs): the rules, plain code that knows
  nothing of rooms or of the time of day.
- [`Nightjar.WebClient/src`](Nightjar.WebClient/src): the page, in TypeScript on `@grainwire/client` and Three.js.
  [`heist.ts`](Nightjar.WebClient/src/heist.ts) holds what the room said, [`scene.ts`](Nightjar.WebClient/src/scene.ts)
  draws the gallery, [`desk.ts`](Nightjar.WebClient/src/desk.ts) the hacker's desk. All of the art is made in code:
  there are no model or picture files.

What it shows:

| | Where |
|---|---|
| Two players who know different things | The room sends the note, the suspicion and the radio to the hacker alone, and the lock's symbols to the agent alone, with `Send…To`. The agent is told of a guard only while the guard is in the gallery. `GetSnapshot` makes each player's view by the same rules. |
| Movement without a stream of positions | A `Walk` is sent once: a path, a pace and when it starts. Both browsers and the rules work out from it where someone is. |
| A game that runs without a loop | The rules say when the next thing happens: a guard turns, a loop ends, the camera's beam reaches the agent. The room sets one deadline for that moment and sleeps until then. |
| A shared clock | Every event says what the heist's clock read, and a browser asks for the time now and then. It sets its own clock by the quickest of all these messages ([`clock.ts`](Nightjar.WebClient/src/clock.ts)), so two browsers are apart by no more than the difference between their connections. |
| A player who drops | The clock stops, and both are told. When the player is back, each gets the whole scene and it goes on from the same moment. After 60 seconds, the grace period, the heist is over. |
| A seat nobody can take | There are no accounts. The page makes up a secret and sends it as the token, and the player id is a hash of it ([`SeatAuthenticator.cs`](Nightjar.Server/SeatAuthenticator.cs)), so whoever reads an id in the list of members cannot sit down as that player. |

## Run it

You need the .NET 11 SDK and Node.js. Run the commands from the repository root.

Build the TypeScript client once, then the page, which is written into the server's `wwwroot`:

```bash
cd clients/ts && npm ci && npm run build && cd ../..
cd samples/Nightjar/Nightjar.WebClient && npm ci && npm run build && cd ../../..
```

Start the server:

```bash
dotnet run -f net11.0 --project samples/Nightjar/Nightjar.Server
```

From now on the server's build also builds the page when something it is made of has changed
([`page.proj`](Nightjar.WebClient/page.proj)), so after a `git pull` this one command is enough. Only when
the npm packages or `clients/ts` have changed, run the two lines above again.

Open <http://localhost:5500>, choose a side, and open the link it gives you in a second tab, or send it to someone who
can reach your computer. Two tabs of one browser are two players. The page tells each of the two how to play, and the
heist begins when both have pressed "I am ready".

`npm run dev` in `Nightjar.WebClient` serves the page with hot reload on another port and forwards `/mqtt` to the
server.

## How to play

The page says the same: before the heist, with the "How to play" button during it, and in one line on the screen with
what to do next ([`howto.ts`](Nightjar.WebClient/src/howto.ts), [`tips.ts`](Nightjar.WebClient/src/tips.ts)). After an
alarm, each of the two is told what to do better.

- **Agent.** Click or tap the floor to walk, or use the Tab key for buttons that walk to a few places. Keep out of the
  guard's torch and the camera's green beam. At the vault you read three symbols: set the dials and turn the handle.
- **Hacker.** Follow the guard on the map and on the radio. Looping camera 1 blinds it for 20 seconds, and then it needs
  10 to tape a new loop. A locked corridor door keeps the guard out, but not for long before they get suspicious. In
  the dark the guard sees less far.
- When the needle reaches the end, the alarm goes off, and the two start again from the entrance with the same code.

## Things to try

- **Read the wire.** Open the DevTools of the agent's tab and look at the frames of the WebSocket. The code is not
  there, nor is the guard while they are in the corridor.
- **Drop out.** Turn off one browser's network (DevTools → Network → Offline) while the agent walks. Both stand still.
  Turn it on again.
- **Compare the two.** Open both pages with `?debug` (`http://localhost:5500/?debug#/h/…`): it shows the heist's clock,
  where the agent is, and how long a picture takes.

## What the sample leaves out

- **More than one room.** This is the first part of a game: one gallery, one guard, one vault. Two who know it
  are out in half a minute.
- **Voice.** The two call each other.
- **Heists that outlive the server.** The room has no storage provider: a heist lasts minutes.
- **A seat for whoever closes the tab.** The secret is kept for the tab: a reload finds the seat again, a closed tab
  does not.
- **The dashboard.** It shows a room's whole state, and so the code, to whoever opens it.

## Develop

The rules and the server are covered by tests in `tests/GrainWire.Tests`:
[`NightjarRulesTests.cs`](../../tests/GrainWire.Tests/NightjarRulesTests.cs), with a pair that plays 200 heists by
script and 300 random heists that check what each side is told, and
[`NightjarServerTests.cs`](../../tests/GrainWire.Tests/NightjarServerTests.cs), over the wire.

The page has browser tests, [`heist.spec.ts`](Nightjar.WebClient/e2e/heist.spec.ts): two browsers open the vault although
one drops out on the way, neither is ever sent the other's secret, both show the agent at the same place, and an alarm
starts the heist again. `npm run e2e` in `Nightjar.WebClient` builds the page and starts the server on ports of its own
(run `npm ci` and `npx playwright install chromium` once first). They take about three minutes on a machine without a
graphics card.
