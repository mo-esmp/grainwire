// How to play: what each side has to know before the first heist. It is read on the first page, while the two get ready,
// and with the button on the screen during a heist.

export type Side = "agent" | "hacker";

/** One thing to know: a small picture, a headline and a sentence. */
type Step = [picture: string, title: string, text: string];

const floor = `<path class="floor" d="M4 34 32 22l28 12-28 12Z"/>`;
const person = (x: number, y: number, kind: string) =>
  `<g class="${kind}"><circle cx="${x}" cy="${y - 13}" r="3.4"/><rect x="${x - 3.6}" y="${y - 9}" width="7.2" height="10" rx="3"/></g>`;
const toggle = (on: boolean) =>
  `<rect class="box" x="12" y="12" width="40" height="24" rx="5"/><rect class="${on ? "lit" : "knob"}" x="${on ? 33 : 15}" y="15" width="16" height="18" rx="3"/>`;

const pictures = {
  walk: `${floor}<ellipse class="ring" cx="42" cy="33" rx="8" ry="4"/>${person(20, 36, "agent")}<path class="line" d="m26 35 8-1m-3-2 3 2-2 3"/>`,
  torch: `${floor}<path class="torch" d="M46 25 14 28v14Z"/>${person(48, 33, "guard")}<rect class="crate" x="21" y="25" width="11" height="11" rx="1"/>${person(14, 37, "agent")}`,
  beam: `${floor}<path class="beam" d="M12 6 24 38l18-6Z"/><path class="steel" d="m7 5 8-3 3 6-8 3Z"/>${person(50, 36, "agent")}`,
  vault: `<circle class="steel" cx="32" cy="24" r="19"/><circle class="box" cx="32" cy="24" r="14"/><path class="brass" d="M32 13v22M21 24h22m-19-8 16 16m0-16L24 32"/><circle class="brass" cx="32" cy="24" r="7"/>`,
  map: `<rect class="box" x="6" y="6" width="52" height="36" rx="4"/><path class="phos" d="M13 13h38v22H13Zm12 0v9m0 6v7"/><path class="sees" d="m44 19-12 9 8 5Z"/><circle class="guard" cx="44" cy="19" r="3.2"/><circle class="agent" cx="20" cy="29" r="3.2"/>`,
  camera: toggle(true),
  door: `<path class="phos" d="M16 42V8h22v34M12 42h40"/><rect class="guard" x="33" y="24" width="14" height="11" rx="2"/><path class="lock" d="M36 24v-4a4 4 0 0 1 8 0v4"/>`,
  lights: `<circle class="lit" cx="32" cy="19" r="10"/><path class="steel" d="M27 31h10v7H27Z"/><path class="line" d="M32 1v4M12 19h4m32 0h4M18 5l3 3m25-3-3 3"/>`,
  note: `<path class="paper" d="m10 9 43-3 2 34-43 3Z"/><path class="ink" d="M24 13a7 7 0 1 0 5 10 6 6 0 0 1-5-10Z"/><text class="ink" x="38" y="31">7</text>`,
  needle: `<rect class="paper" x="7" y="7" width="50" height="34" rx="4"/><path class="tick" d="M15 26a22 22 0 0 1 22-10"/><path class="red" d="M37 16a22 22 0 0 1 12 9"/><path class="tick" d="m32 40 11-18"/>`,
};

const steps: Record<Side, Step[]> = {
  agent: [
    [pictures.walk, "Walk", "Click or tap the floor, and the agent sneaks there."],
    [
      pictures.torch,
      "Keep out of the torch",
      "A guard walks through the gallery. Stay out of the light, or stand behind the crates or a showcase.",
    ],
    [pictures.beam, "Mind the green beam", "It is a camera. Your partner can blind it for 20 seconds, so ask before you cross."],
    [
      pictures.vault,
      "Open the vault",
      "The round door on the left. Say its three symbols, set the digits your partner reads to you, and turn the handle.",
    ],
  ],
  hacker: [
    [
      pictures.map,
      "Watch the map",
      "Red is a guard and what they see, yellow is your agent. The radio tells where the guard goes next. Say it out loud.",
    ],
    [pictures.camera, "Loop camera 1", "It sees nothing for 20 seconds. Then it needs 10 seconds before you can do it again."],
    [pictures.door, "Lock the corridor door", "The guard cannot get in. After about ten seconds in front of it, they raise the alarm."],
    [pictures.lights, "Switch the lights off", "In the dark the guard sees only about half as far."],
    [pictures.note, "Read out the code", "Your agent finds three symbols on the vault. Your note has the digit for each."],
    [pictures.needle, "Mind the needle", "It shows how suspicious the guards are. At the end of the red, the alarm goes off."],
  ],
};

const list = (side: Side) =>
  `<ul class="steps">${steps[side]
    .map(
      ([picture, title, text]) => `<li><svg viewBox="0 0 64 48" aria-hidden="true">${picture}</svg><div><b>${title}</b>${text}</div></li>`,
    )
    .join("")}</ul>`;

const goal = "You want the golden bird in the vault, and you need each other: neither sees the other's screen, so talk all the time.";
const alarm = "When the alarm goes off, you start again from the entrance. The code stays the same.";

/** What one side has to know. */
export const howToPlay = (side: Side) => `<h2>You are the ${side}</h2><p>${goal}</p>${list(side)}<p>${alarm}</p>`;

/** The game for someone who has not chosen a side yet. */
export const howItWorks = () =>
  `<h2>How to play</h2><p>${goal} ${alarm}</p><h3>The agent, in the gallery</h3>${list("agent")}<h3>The hacker, at the desk</h3>${list("hacker")}`;

/** What went wrong, and what each side can do about it the next time. */
export const alarms: Record<string, Record<Side, [what: string, next: string]>> = {
  guard: {
    agent: [
      "The guard saw you.",
      "Next time, ask your partner where the guard is before you walk, and hide behind the crates or a showcase.",
    ],
    hacker: ["The guard saw your agent.", "Next time, tell them when the guard comes in and which way the torch points."],
  },
  camera: {
    agent: ["The camera saw you.", "Next time, ask your partner to loop camera 1 before you cross the green beam."],
    hacker: ["The camera saw your agent.", "Next time, loop camera 1 before they cross its beam."],
  },
  door: {
    agent: ["The guard stood too long at the locked door.", "Next time, be quick while the door is locked."],
    hacker: ["The guard stood too long at the locked door.", "Next time, open it within ten seconds after the guard gets there."],
  },
  lock: {
    agent: ["The guard heard you at the lock.", "Next time, say each symbol twice: every wrong try makes a noise."],
    hacker: ["The guard heard your agent at the lock.", "Next time, go through the three symbols again before they turn the handle."],
  },
};
