import type { Heist, World } from "./heist";
import type { Side } from "./howto";

// The line on the screen that says what to do next. It follows from what this browser knows, so it cannot give away
// what the other side should be asked for.

/** The most useful thing to do now. `walked` says whether the agent has walked at all in this heist. */
export function tipFor(side: Side, heist: Heist, world: World, walked: boolean): string {
  return side === "agent" ? forAgent(heist, world, walked) : forHacker(heist, world);
}

function forAgent(heist: Heist, { guard }: World, walked: boolean): string {
  if (heist.atLock) return "Say the three symbols to your partner. Set the digits they tell you, then turn the handle.";
  if (guard && !walked) return "The guard is in the gallery. Click or tap the floor to walk, and keep out of the torchlight.";
  if (guard) return "The guard is in the gallery. Keep out of the torchlight, or get behind something.";
  if (!walked) return "Click or tap the floor to walk.";
  if (heist.view.lock) return "You know the symbols now. Get the digits from your partner and go back to the vault.";
  return "Get to the vault, the round door on the left. Ask your partner whether the way is clear.";
}

function forHacker({ atLock, view }: Heist, { guard, clock, looped }: World): string {
  const canLoop = !looped && (view.loop.until ?? 0) <= clock;
  switch (view.desk?.suspicion.cause) {
    case "guard":
      return "The guard sees your agent! Tell them to get behind something.";
    case "camera":
      return canLoop ? "The camera sees your agent! Loop camera 1." : "The camera sees your agent! Tell them to get out of its beam.";
    case "door":
      return "The guard is at the locked door and gets suspicious. Open it before the needle is in the red.";
  }

  if (atLock) return "Your agent is at the vault. Ask for the three symbols, and read out their digits from your note.";
  if (guard && guard.x > -8) return "The guard is in the gallery. Tell your agent where, and which way the torch points.";
  if (looped) return "Camera 1 sees nothing for now. Tell your agent to go to the vault.";
  return canLoop
    ? "The guard is outside. Loop camera 1 and send your agent to the vault."
    : "The guard is outside. Lock the corridor door if your agent needs more time.";
}
