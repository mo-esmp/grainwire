# Live delivery tracking, a sample from the real world (design)

Date: 2026-12-23. Status: the scenario approved by the owner; the rest is proposed in the pull request.
Replaces: the feed sample ([its design](2026-12-22-retention-sample-design.md)).

## 1. Why

The feed sample showed message retention with notices that a team posts. It was correct and dull: nothing in it moved, and
nobody could see from it what a room is good for. The owner asked for an example from the real world in its place.

An order for dinner has everything a room is for. Three parties share one state and trust each other little; the state
changes by itself when somebody does nothing; one of them moves all the time; and phones lose their connection in the
middle of it.

## 2. The scenario

Friday evening in Amsterdam. One order is one room, and its members are Ada, the shop and Ben.

1. The shop accepts the order. If it does not answer in time, the room cancels it.
2. Ben takes the job and rides to the shop. Ada sees him move over the map, with the arrival time counting down.
3. Ada sends Ben a private note. The shop cannot see it.
4. Ada's metro enters a tunnel. Meanwhile Ben picks up the food and meets a closed bridge, so the arrival time changes.
5. Ada comes back. The steps she missed arrive in order, and Ben jumps to where he is now.
6. Ben is at the door and types in Ada's code. The room closes the order.

Besides, a visitor can stand in the kitchen, ride for others, and watch the whole city.

## 3. Decisions

1. **Steps and notes are kept, positions and routes are not.** Only the newest position matters, and it is in the
   snapshot. That is the line an app has to draw with retention, and here both sides of it are on the screen.
2. **The people are simulated, the messages are not.** A simulated courier, shop or customer has a connection of their own
   and uses the .NET client and the HTTP endpoints, nothing else, so a real phone or till can take the place of any of
   them. The simulator runs inside the server's process, so that one command starts it all, and only in Development.
3. **A shop's till speaks HTTP.** It is the system that is there already. Its calls become commands to the room with
   `IRoomCommands`, and the `Idempotency-Key` is the command id.
4. **The map is in the repository**: an extract of OpenStreetMap, about 850 KB, under its own licence, with the scripts
   that make it. A map service would need a key, a connection and somebody's terms. The server finds the ways itself, with
   A\* over the same file.
5. **The city is a second room.** Orders ask it for a courier, so that two orders never get the same one; it prefers a
   courier near the shop who had few jobs, which shares the work and gives a visitor who rides a job soon. It lives in
   memory: a second after a restart every phone has told it the position again. Its screens get one picture a second and
   not one event for each position.
6. **What an order tells others goes out from a deadline that is due at once.** A command may still be undone when it
   cannot be saved, and a notice cannot. A deadline runs after the change was saved, and is tried again until it works. So
   a shop can be told of an order twice, and the kitchen's page counts it once.
7. **An order asks the city and the city never asks back**, so the two rooms cannot wait for each other.
8. **A wrong code is an answer and not a rejection.** A rejection undoes the command, and the count of tries with it.
9. **The phone sends how long the rest of its way takes and not when it arrives**, so its clock does not matter.
10. **The city runs six times faster** than a real one. An order is watched in two minutes. `Pace=1` makes it real.
11. **The page is a dark 3D map**, in the look of the website, drawn with Three.js from the two files: canals full of
    digits, street lamps, lit windows. Without WebGL every page still works, without the map. With reduced motion set, it
    draws a few calm pictures a second.

## 4. What happens when somebody disappears

| Who | When | What the room does |
|---|---|---|
| The shop | Before it answers | Cancels the order after `ShopSeconds` |
| The shop | While it cooks | Cancels the order `LateSeconds` after the promised time, so that the courier is free again |
| A courier who was offered the job | | Offers it to the next one after `OfferSeconds` |
| The courier | Before they have the food | Looks for another one when the grace period is over, and lets the customer know |
| The courier | With the food | Waits for them, and cancels after `NoCourierSeconds` |
| The customer | On the way | Nothing: they are caught up when they are back |
| The customer | At the door | Cancels after `DoorSeconds` |

## 5. The page

A page asks for its rooms when it opens and leaves them when the visitor goes on; one that opens too late is not shown and
is left. Kept events are held by their position in the history, so one that comes live and again in a page of history is
there once, and a page that was on its way while the connection dropped does no harm. The order and the courier's job are
remembered in the browser, so a reload goes on with them.

## 6. Costs

Nothing in the packages changes. A position is one command and one save of the order a second for each courier who rides,
which is what the room does for every command. Three.js is a dependency of the sample's page alone.
