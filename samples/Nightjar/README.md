# GrainWire heist sample: Nightjar

A heist for two. The **agent** is in a museum at night and sees what a person there would see: one room at a time, from
the cloakroom through the main hall and the gallery to the vault. The **hacker** sits at a desk with a map of the whole
floor, three cameras, the switches and the papers. The agent finds the questions and the hacker has the answers, so
they talk: on the phone, or across the table. The page has no voice chat. A heist takes about five minutes, and who
wears which coat, which painting is the fake, the code, the shutters and the guards' round differ each time.

It shows what a room does for a game that moves: two players who are told different things, a clock they share, and
nothing sent while nothing changes.

- [`Nightjar.Contracts/NightjarContract.cs`](Nightjar.Contracts/NightjarContract.cs): the commands and events,
  declared once. Its build writes [`nightjar.contract.ts`](Nightjar.WebClient/src/nightjar.contract.ts) for the page.
- [`Nightjar.Server/Heist/NightjarRoom.cs`](Nightjar.Server/Heist/NightjarRoom.cs): the room. It seats the two, runs
  the heist's clock, and sends each player what they may know.
- [`Nightjar.Server/Heist/HeistGame.cs`](Nightjar.Server/Heist/HeistGame.cs): the rules, plain code that knows
  nothing of rooms or of the time of day. [`Floor.cs`](Nightjar.Server/Heist/Floor.cs) has the walls, the doors and the
  things, [`GuardRound.cs`](Nightjar.Server/Heist/GuardRound.cs) what the guards do.
- [`Nightjar.WebClient/src`](Nightjar.WebClient/src): the page, in TypeScript on `@grainwire/client` and Three.js.
  [`heist.ts`](Nightjar.WebClient/src/heist.ts) holds what the room said, [`scene.ts`](Nightjar.WebClient/src/scene.ts)
  draws the rooms ([`gallery.ts`](Nightjar.WebClient/src/gallery.ts), [`rooms.ts`](Nightjar.WebClient/src/rooms.ts)),
  [`hand.ts`](Nightjar.WebClient/src/hand.ts) what the agent has before them, and
  [`desk.ts`](Nightjar.WebClient/src/desk.ts) the hacker's desk. [`story.ts`](Nightjar.WebClient/src/story.ts) tells the
  introduction, and [`sound.ts`](Nightjar.WebClient/src/sound.ts) makes everything that is heard. Pictures and sounds are
  made in code: there are no model, picture or sound files.

What it shows:

| | Where |
|---|---|
| Two players who know different things | The room sends the papers, the suspicion and the radio to the hacker alone, and what the agent has read or found to the agent alone, with `Send…To`. The agent is told of a guard only while the two are in the same room. `GetSnapshot` makes each player's view by the same rules. |
| Movement without a stream of positions | A `Walk` is sent once: a path, a pace and when it starts. Both browsers and the rules work out from it where someone is. |
| A game that runs without a loop | The rules say when the next thing happens: a guard turns, a loop ends, the camera's beam reaches the agent, the police arrive. The room sets one deadline for that moment and sleeps until then. |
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
can reach your computer. Two tabs of one browser are two players. When the second player is there, both see a short
introduction, which can be skipped. Then the page tells each of the two how to play, and the heist begins when both have
pressed "I am ready".

`npm run dev` in `Nightjar.WebClient` serves the page with hot reload on another port and forwards `/mqtt` to the
server.

## How to play

The page says the same: before the heist, with the "How to play" button during it, and in one line on the screen with
what to do next ([`howto.ts`](Nightjar.WebClient/src/howto.ts), [`tips.ts`](Nightjar.WebClient/src/tips.ts)). After an
alarm, each of the two is told what to do better.

Click or tap the floor to walk, and a thing to walk up to it, or use the Tab key for buttons that do the same. Keep out
of the guards' torches and the camera's green beam. The hacker sees both guards on the map and hears them on the radio.

1. **The cloakroom.** The memo on the counter names a person. The hacker's book has the number of that person's coat,
   and some names in it sound alike. The key card is in the pocket.
2. **The main hall.** The hacker says when both guards are elsewhere and switches the lights off, for 20 seconds. In the
   dark the guards see less far.
3. **The gallery.** One of the four paintings differs in one detail from the hacker's catalogue. Behind it are the three
   symbols of the vault. Looping camera 1 blinds it for 20 seconds, and then it needs 10 to tape a new loop. A locked
   corridor door keeps one guard out, but not for long before they get suspicious.
4. **The vault.** The hacker's note has the digit for each symbol.
5. **The way out.** With the Lark in the agent's hands four shutters come down, and the police are 90 seconds away. Each
   shutter shows two symbols, and the hacker has to find their breaker among eight that look alike. A wrong one jams them
   all for eight seconds.

When the needle on the hacker's desk reaches the end, the alarm goes off, and the agent starts again from the door of the
room. What the two have solved stays solved. When the police are faster, they can try the way out again.

## Sound and picture

The page makes sounds from the first click on: no browser lets it earlier. The agent hears their own steps, those of a
guard in the same room, and the switches the hacker throws. The hacker hears the desk and the guards' radio. The heart
under it beats faster as a guard comes near the agent, or as the needle on the desk goes up. No sound says something a
player needs that is not on their screen, so the heist can be played without it. A tab in the background is silent.

The button with the loudspeaker turns the sound off and on, and "How to play" has the volume. The same page has **Simple
picture**: no shadows, no reflections in the floors, no glow around the lights. It takes about half the time to draw. A
computer that stays too slow although the picture is less sharp gets it by itself, unless the player has set it. Both
settings are kept in the browser.

The agent's picture is drawn about 60 times a second, the hacker's desk about 30 times. Every room has the same number of
lights, dark ones included, because a shader is built for one number of lights, and Safari draws nothing while it builds
one. So all rooms share about 30 shaders, which are built before the heist begins. In a change to a room, make a light
dark and do not take it out of the scene.

On a phone held upright the hacker's desk fits on the screen: the needle becomes a bar over the map, and the cameras are
behind a tab.

## Things to try

- **Read the wire.** Open the DevTools of the agent's tab and look at the frames of the WebSocket. Neither
  the code nor the catalogue is there, nor are the guards in the other rooms.
- **Drop out.** Turn off one browser's network (DevTools → Network → Offline) while the agent walks. Both stand still.
  Turn it on again.
- **Compare the two.** Open both pages with `?debug` (`http://localhost:5500/?debug#/h/…`): it shows the heist's clock,
  where the agent is, and how long a picture takes.

## What the sample leaves out

- **Voice.** The two call each other.
- **Heists that outlive the server.** The room has no storage provider: a heist lasts minutes.
- **A seat for whoever closes the tab.** The secret is kept for the tab: a reload finds the seat again, a closed tab
  does not.
- **The dashboard.** It shows a room's whole state, and so the code, to whoever opens it.

## Develop

The rules and the server are covered by tests in `tests/GrainWire.Tests`:
[`NightjarRulesTests.cs`](../../tests/GrainWire.Tests/NightjarRulesTests.cs), with a pair that plays 150 whole heists by
script and 300 random heists that check what each side is told, and
[`NightjarServerTests.cs`](../../tests/GrainWire.Tests/NightjarServerTests.cs), over the wire.

The page has browser tests, [`heist.spec.ts`](Nightjar.WebClient/e2e/heist.spec.ts): two browsers play a whole heist
although one drops out on the way, neither is ever sent the other's secrets, both show the agent at the same place,
the hacker's desk fits on a phone, and an alarm is heard by both and sends the agent back to the door. `npm run e2e` in `Nightjar.WebClient` builds the page and starts the
server on ports of its own (run `npm ci` and `npx playwright install chromium` once first). They take about eight
minutes on a machine without a graphics card.

`dotnet build -p:SkipPage=true` leaves the page as it is, for work on the rules alone.
