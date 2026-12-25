// The introduction: who the Lark belongs to, and what the two are about to do. Five pictures of the museum with a line each,
// seen by both once the second player is here. Nothing in it is from the heist that follows.
import type { Shot, World } from "./heist";
import type { Side } from "./howto";
import { poseAt } from "./motion";
import type { Pose } from "./motion";
import type { HandsView, Walk } from "./nightjar.contract";
import type { Cue } from "./sound";

type Point = Shot["eye"];

/** One picture. The view goes from one place to another while the line is read. */
interface Scene {
  line: string | Record<Side, string>;
  /** Seconds. */
  long: number;
  from: Point;
  to: Point;
  at: Point;
  angle: number;
  light?: number;
  /** What is in the picture, by how long it has been shown in milliseconds. */
  world: (ms: number) => Partial<World>;
  /** What is heard: when, in milliseconds, and what. */
  cues: [ms: number, cue: Cue][];
}

const walk = (pace: number, from: number, ...path: Walk["path"]): Walk => ({ path, pace, at: 600, from, facing: from, sway: 0.25 });
const round = walk(1, -1.9, { x: 6.1, z: -3.2 }, { x: 1.5, z: -3.9 });
const inside = walk(0.95, Math.PI, { x: 11.5, z: 7.2 }, { x: 11.2, z: 5.6 }, { x: 10.3, z: 4.3 });
const nobody: Pose = { x: 0, z: 90, dir: 0, look: 0, speed: 0 };
const agent = (pose: Pose): Pick<World, "agent"> => ({ agent: { ...pose, crouch: 1, work: false } });

const SCENES: Scene[] = [
  {
    line: "A toymaker built a bird of brass and gold. Wind it up, and it sings.",
    long: 6.5,
    from: [-7.7, 1.35, 6],
    to: [-8.3, 1.6, 5],
    at: [-10.15, 1.15, 3.5],
    angle: 30,
    light: 0.55,
    // The Lark turns with the time, and is seen from the side in the middle of its picture.
    world: (ms) => ({ room: "vault", time: 0.9 + ms / 1000, ...agent(nobody) }),
    cues: [[100, "wind"]],
  },
  {
    line: "A collector took the Lark and never paid. Now it sits in a vault behind the gallery, and nobody hears it.",
    long: 6.5,
    from: [-1.6, 1.5, 3.7],
    to: [-0.6, 1.5, 3.9],
    at: [-8, 1.75, 2.7],
    angle: 42,
    world: () => agent(nobody),
    cues: [[0, "slam"]],
  },
  {
    line: "Two guards walk the rooms all night, and a camera watches the paintings.",
    long: 5.5,
    from: [1.5, 2, 0.2],
    to: [1.1, 1.9, 0.5],
    at: [5.4, 1.2, -4],
    angle: 44,
    world: (ms) => ({ ...agent(nobody), guards: [{ ...poseAt(round, ms), post: 2, room: "gallery", reach: 8 }] }),
    cues: [600, 1320, 2040, 2760, 3480, 4200, 4920].map((ms) => [ms, "heel"]),
  },
  {
    line: {
      agent: "Tonight two friends bring it home. You are the one who goes in.",
      hacker: "Tonight two friends bring it home. Your partner is the one who goes in.",
    },
    long: 5.5,
    from: [13.1, 1.9, 5.7],
    to: [12.7, 1.75, 5.3],
    at: [10, 0.95, 3.2],
    angle: 46,
    world: (ms) => ({ room: "cloakroom", ...agent(poseAt(inside, ms)) }),
    cues: [700, 1300, 1900, 2500, 3100, 3700].map((ms) => [ms, "sneak"]),
  },
  {
    line: {
      agent: "Your partner stays outside, with the map, the papers and the switches.",
      hacker: "You stay outside, with the map, the papers and the switches.",
    },
    long: 6,
    from: [9.6, 12, 14],
    to: [10.6, 13, 15],
    at: [-0.75, 0.5, 0],
    angle: 38,
    world: (ms) => ({ ...agent({ x: 0.9, z: 4.4, dir: 3.6, look: 0, speed: 0 }), lights: ms < 2400 }),
    cues: [
      [2300, "press"],
      [2400, "dark"],
    ],
  },
];

/** What hangs in the museum and on the coats while there is no heist. Tonight's are others. */
export const onShow: Pick<HandsView, "pictures" | "tickets"> = {
  pictures: ["harbour", "lady", "hills", "fruit"].map((name) => ({ name, details: [0, 0, 0] })),
  tickets: [11, 12, 13, 14, 15, 16, 17, 18],
};

export type Story = ReturnType<typeof createStory>;

/** Tells the introduction in `root`, and calls `over` at its end or when the player has had enough of it. */
export function createStory(root: HTMLElement, side: Side, cue: (name: Cue) => void, still: boolean, over: () => void) {
  const line = root.querySelector<HTMLElement>("p")!,
    dots = root.querySelector<HTMLElement>(".dots")!,
    skip = root.querySelector<HTMLElement>("button")!;
  let number = -1,
    since = 0,
    said = 0,
    ended = false;

  const end = () => {
    if (ended) return;
    ended = true;
    root.hidden = true;
    skip.removeEventListener("click", end);
    over();
  };
  const show = (next: number, now: number) => {
    number = next;
    since = now;
    said = 0;
    const words = SCENES[next]!.line;
    line.textContent = typeof words === "string" ? words : words[side];
    // The same animation starts again for each line.
    line.classList.remove("said");
    void line.offsetWidth;
    line.classList.add("said");
    [...dots.children].forEach((dot, i) => dot.classList.toggle("on", i <= next));
  };

  dots.replaceChildren(...SCENES.map(() => document.createElement("i")));
  skip.addEventListener("click", end);
  root.hidden = false;
  skip.focus({ preventScroll: true });

  return {
    end,

    /** What to draw now. The first picture starts the clock: a slow computer needs seconds for it. */
    world(base: World): World {
      const now = performance.now();
      if (number < 0) show(0, now);
      else if (now - since > SCENES[number]!.long * 1000) {
        if (number + 1 < SCENES.length) show(number + 1, now);
        else end();
      }

      const { from, to, at, angle, light = 1, long, world, cues } = SCENES[number]!,
        ms = now - since,
        way = still ? 0.5 : Math.min(1, ms / (long * 1000));
      while (!ended && said < cues.length && cues[said]![0] <= ms) cue(cues[said++]![1]);
      const eye = from.map((value, i) => value + (to[i]! - value) * way) as Point;
      return { ...base, hints: [], ...world(ms), shot: { eye, at, angle, light, number } };
    },
  };
}
