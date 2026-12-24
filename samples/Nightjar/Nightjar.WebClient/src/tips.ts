import { Shutters } from "./heist";
import type { Heist, World } from "./heist";
import type { Side } from "./howto";

// The line on the screen that says what to do next. It follows from what this browser knows, so it cannot give away
// what the other side should be asked for.

/** The most useful thing to do now. `walked` says whether the agent has walked at all in this heist. */
export function tipFor(side: Side, heist: Heist, world: World, walked: boolean): string {
  return side === "agent" ? forAgent(heist, world, walked) : forHacker(heist, world);
}

function forAgent(heist: Heist, { guards, room, escape, hallLights }: World, walked: boolean): string {
  const { hands, escape: way } = heist.view;
  const at = heist.at ?? "";
  if (escape) {
    if (way?.open === Shutters) return "The last shutter is open. Run to the street door!";
    if (hands?.plate) return "Say the two symbols, the left one first. Your partner has the breakers.";
    return "Run to the next shutter, the one with the mark, and read what is on it.";
  }

  if (guards.length && !walked) return "A guard is in this room. Click or tap the floor to walk, and keep out of the torchlight.";
  if (guards.length) return "A guard is in this room. Keep out of the torchlight, or get behind something.";
  if (room === "cloakroom") {
    if (heist.has("card")) return "Now to the gallery. Ask your partner when both guards are far from the hall, then go south.";
    if (at.startsWith("coat-")) return "Is this the number your partner found? Then search the pockets.";
    if (hands?.memo) return `Ask your partner for the number of ${hands.memo}'s coat. Spell the name: some sound alike.`;
    return walked ? "Read the memo on the counter." : "Click or tap the memo on the counter to walk up to it.";
  }

  if (room === "hall") {
    if (!heist.has("card")) return "You need the key card from the cloakroom first.";
    if (at === "door") return "The door is open. Click it again to go in.";
    return hallLights
      ? "The gallery's door is in the middle of the long wall. Ask your partner when to go, and for the lights to go out."
      : "It is dark. Go to the gallery's door, in the middle of the long wall.";
  }

  if (room === "vault") return at === "lark" ? "Ready to run? Then take the Lark." : "There it is. Walk up to the Lark.";
  if (heist.has("vault")) return "The vault is open. Click its door to go in.";
  if (at === "lock" && hands?.symbols) return "Say the three symbols to your partner. Set the digits they tell you, then turn the handle.";
  if (hands?.symbols)
    return "You know the symbols now. Ask your partner to loop camera 1, and go to the vault, the round door on the left.";
  if (at.startsWith("picture-")) return "Tell your partner what is on it. If one thing is wrong, it is the fake: look behind it.";
  return "One of the four paintings is a fake. Ask your partner whether the way is clear, then walk up to one.";
}

function forHacker({ view }: Heist, { guards, clock, looped, locked, room, escape, hallLights }: World): string {
  const canLoop = !looped && (view.loop.until ?? 0) <= clock;
  if (escape) {
    const { open = 0, jamUntil } = view.escape ?? {};
    if ((jamUntil ?? 0) > clock) return "The breakers are jammed. Ask your agent to read the symbols once more.";
    return open === Shutters
      ? "All shutters are open. Your agent only has to run."
      : `Your agent runs to shutter ${open + 1}. Ask for its two symbols.`;
  }

  switch (view.desk?.suspicion.cause) {
    case "guard":
      return "A guard sees your agent! Tell them to get behind something.";
    case "camera":
      return canLoop ? "The camera sees your agent! Loop camera 1." : "The camera sees your agent! Tell them to get out of its beam.";
    case "door":
      return "Post 2 is at the locked door and gets suspicious. Open it before the needle is in the red.";
  }

  const near = guards.find((guard) => guard.room === room);
  const has = (step: string) => view.done.includes(step);
  if (room === "cloakroom") {
    if (near) return "Post 3 is in the cloakroom. Tell your agent to stay behind the coats.";
    if (has("card")) return "Your agent has the key card. Say when both guards are far from the hall.";
    return "Your agent will ask for the number of a coat. It is in the book, and some names sound alike.";
  }

  if (room === "hall") {
    if (near) return `Post ${near.post} is in the hall. Tell your agent which way the torch points.`;
    return hallLights
      ? "The hall is free. Switch its lights off and send your agent across."
      : "The hall is dark. Send your agent across now.";
  }

  if (room === "vault") return "Your agent is in the vault. Once the Lark is gone, you get eight breakers. Look at them side by side.";
  if (near) return "Post 2 is in the gallery. Tell your agent where, and which way the torch points.";
  if (!has("fake")) return "One painting is not as in your catalogue. Compare every detail your agent describes.";
  if (has("vault")) return "The vault is open. Your agent can go in and get the Lark.";
  if (locked) return "The door is locked. Post 2 will stand in front of it for ten seconds before the alarm goes off.";
  return canLoop
    ? "Loop camera 1 and send your agent to the vault. The digits for the symbols are on your note."
    : "Your agent needs three digits for the vault. They are on your note, one for each symbol.";
}
