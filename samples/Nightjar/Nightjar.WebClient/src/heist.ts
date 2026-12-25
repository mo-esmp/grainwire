import type { TypedRoom } from "@grainwire/client";
import { HeistClock } from "./clock";
import { cameraAt, poseAt, turnTowards } from "./motion";
import type { Pose } from "./motion";
import type { HeistView, NightjarRoom, Suspicion } from "./nightjar.contract";

// The heist as this browser knows it: the last scene or snapshot, and the events since. What the other side alone may
// know never arrives here, so there is nothing to hide: a guard that is not in `view` is one this player cannot see.

/** The rooms of the storey, as the server tells them apart (Rooms in Nightjar.Server/Heist/Floor.cs). */
export type RoomName = "cloakroom" | "hall" | "gallery" | "vault" | "corridor" | "back";

/** The room a place is in. The last two are for guards only. */
export function roomOf(x: number, z: number): RoomName {
  if (x < -8) return z > 6 || x < -11.2 ? (x > -12 && z > 1.7 && z < 6 ? "vault" : "back") : z > 1.7 ? "vault" : "corridor";
  return z >= 6 ? "hall" : x > 8 ? "cloakroom" : "gallery";
}

/** What stands for a thing the agent can walk up to, by the names of Things in the contract. */
export const Things = {
  memo: "memo",
  door: "door",
  lock: "lock",
  lark: "lark",
  coat: (i: number) => `coat-${i}`,
  picture: (i: number) => `picture-${i}`,
  shutter: (i: number) => `shutter-${i}`,
};

/** The camera in the gallery. */
export const Camera = { x: -7.45, y: 4.05, z: -5.5, reach: 7.4, angle: 0.2 };

/** How many shutters there are on the way out. */
export const Shutters = 4;

/** A guard this browser knows of. */
export interface Guard extends Pose {
  post: number;
  room: RoomName;
  /** How far they see now. */
  reach: number;
}

/** A picture from a place of its own, for the introduction. */
export interface Shot {
  eye: [x: number, y: number, z: number];
  at: [x: number, y: number, z: number];
  /** How much of the room it takes in, in degrees: up and down, or across on a screen that is taller than wide. */
  angle: number;
  /** How bright the picture is, 1 as usual. */
  light: number;
  /** Which of the pictures it is. Between two of them there is a cut. */
  number: number;
}

/** Everything the two screens draw, at one moment. */
export interface World {
  /** Seconds, for what moves by itself: rain, lamps, dust. It goes on while the heist is paused. */
  time: number;
  /** The heist's clock, in milliseconds. */
  clock: number;
  agent: Pose & { /** 1 when sneaking, 0 when upright. */ crouch: number; /** Uses the thing before them. */ work: boolean };
  /** The room the agent is in. */
  room: RoomName;
  /** The agent's screen has those in the same room, the hacker's both. */
  guards: Guard[];
  camera: { dir: number; aim: [x: number, y: number, z: number] };
  looped: boolean;
  locked: boolean;
  /** The lights in the gallery. */
  lights: boolean;
  hallLights: boolean;
  alarm: boolean;
  /** Seconds since the alarm went off. */
  alarmFor: number;
  /** The Lark is taken, and the shutters came down. It stays so when the heist is over. */
  escape: boolean;
  /** The way into the gallery and the one into the vault. */
  galleryOpen: boolean;
  vaultOpen: boolean;
  /** Which of the shutters are down, on the way from the vault to the street. */
  shut: boolean[];
  /** What there is to do in the agent's room, for a mark over it: names as in `pick`. */
  hints: string[];
  /** Where it is seen from, if not from the agent's own place. */
  shot?: Shot;
}

/** What suspicion is at a moment. */
export function suspicionAt({ value, toward, rate, at }: Suspicion, clock: number): number {
  const change = (rate * Math.max(0, clock - at)) / 1000;
  return value < toward ? Math.min(toward, value + change) : Math.max(toward, value - change);
}

export class Heist {
  readonly clock = new HeistClock();
  view: HeistView;
  private agentDir = Math.PI;
  private drawnAt = 0;

  constructor(view: HeistView = structuredClone(resting)) {
    this.view = view;
  }

  /** Follows a room. `changed` runs after everything that arrives, with the event's name. */
  follow(room: TypedRoom<NightjarRoom>, changed: (event: string) => void): void {
    const take = (view: HeistView) => {
      this.view = structuredClone(view);
      if (view.paused || !this.hasBegun) this.clock.stop(view.clock);
    };
    room.onSnapshot((view) => {
      take(view);
      if (!view.paused && this.hasBegun) {
        if (this.clock.running) this.clock.heard(view.clock);
        else this.clock.start(view.clock);
      }

      changed("snapshot");
    });
    room.on("scene", (view) => {
      take(view);
      this.clock.start(view.clock);
      changed("scene");
    });
    room.on("briefing", ({ ready }) => {
      Object.assign(this.view, { stage: "briefing", ready });
      changed("briefing");
    });
    room.on("agent", (walk) => {
      this.clock.heard(walk.at);
      this.view.agent = walk;
      changed("agent");
    });
    room.on("guard", (guard) => {
      if (guard.walk) this.clock.heard(guard.walk.at);
      this.view.guards = [...this.view.guards.filter(({ post }) => post !== guard.post), ...(guard.walk ? [guard] : [])];
      changed("guard");
    });
    room.on("switched", ({ name, on, until, at }) => {
      this.clock.heard(at);
      if (name === "loop" || name === "door" || name === "lights" || name === "hall") this.view[name] = { on, until };
      changed("switched");
    });
    room.on("suspicion", (suspicion) => {
      this.clock.heard(suspicion.at);
      if (this.view.desk) this.view.desk.suspicion = suspicion;
      changed("suspicion");
    });
    room.on("radio", ({ text, at }) => {
      this.clock.heard(at);
      if (this.view.desk) this.view.desk.radio = text;
      changed("radio");
    });
    room.on("hands", (hands) => {
      this.view.hands = hands;
      changed("hands");
    });
    room.on("done", ({ step, at }) => {
      this.clock.heard(at);
      this.view.done = [...this.view.done, step];
      changed("done");
    });
    room.on("escape", (escape) => {
      this.view.escape = escape;
      changed("escape");
    });
    room.on("alarm", (alarm) => {
      this.clock.heard(alarm.at);
      Object.assign(this.view, { stage: "alarm", alarm, tries: this.view.tries + 1 });
      this.view.loop = this.view.door = { on: false };
      this.view.lights = this.view.hall = { on: true };
      changed("alarm");
    });
    room.on("over", ({ won, at }) => {
      this.clock.heard(at);
      Object.assign(this.view, { stage: won ? "won" : "lost", overAt: at, tries: this.view.tries + (won ? 0 : 1) });
      changed("over");
    });
    room.on("paused", ({ at }) => {
      this.view.paused = true;
      this.clock.stop(at);
      changed("paused");
    });
    void this.askTime(room);
  }

  /**
   * Asks for the time, often at first and then less. Every answer took a while to get here, and a page that is busy with
   * its first pictures reads it late: the quickest of many is close.
   */
  private async askTime(room: TypedRoom<NightjarRoom>): Promise<void> {
    let wait = 500;
    while (!room.closed) {
      await new Promise((resolve) => setTimeout(resolve, wait));
      if (room.closed) return;
      if (!this.clock.running) {
        wait = 500; // often again once it runs
        continue;
      }

      wait = Math.min(wait * 1.3, 15_000);
      try {
        const { clock } = await room.request("time");
        this.clock.heard(clock);
      } catch {
        // The next one will do.
      }
    }
  }

  /** False while there is only one player, and while the two read how to play. */
  get hasBegun(): boolean {
    return this.view.stage !== "waiting" && this.view.stage !== "briefing";
  }

  /** The thing the agent stands at, as the agent's own screen knows it. */
  get at(): string | undefined {
    return this.view.hands?.at ?? undefined;
  }

  has(step: "card" | "door" | "fake" | "vault" | "lark"): boolean {
    return this.view.done.includes(step);
  }

  /** What the agent can do next in a room. It says nothing the agent does not know. */
  private hints(room: RoomName): string[] {
    const { hands, escape } = this.view;
    if (!hands) return [];
    if (escape) {
      return escape.open < Shutters ? [Things.shutter(escape.open)] : [];
    }

    if (room === "cloakroom") return this.has("card") ? ["walk:11,6.9"] : hands.memo ? [] : [Things.memo];
    if (room === "hall") return this.has("card") ? [Things.door] : ["walk:11,5.2"];
    if (room === "vault") return [Things.lark];
    return this.has("fake") ? [Things.lock] : this.has("door") ? [0, 1, 2, 3].map(Things.picture) : [];
  }

  /** Everything to draw now. `seconds` is a clock that never stands still. */
  world(seconds: number): World {
    // Until the heist begins there is only the quiet gallery to look at.
    const view = this.hasBegun ? this.view : resting;
    const clock = this.clock.time;
    const agent = poseAt(view.agent, clock);
    const alarm = view.stage === "alarm";
    const escape = this.has("lark");
    const work = view.stage === "playing" && agent.speed === 0 && !!this.at;
    const passed = Math.max(0, Math.min(0.2, seconds - this.drawnAt));
    this.drawnAt = seconds;
    this.agentDir = turnTowards(this.agentDir, agent.dir, passed * 7);

    const dir = cameraAt(view.camera, clock);
    const open = view.escape?.open ?? 0;
    return {
      time: seconds,
      clock,
      agent: { ...agent, dir: this.agentDir, work, crouch: work || escape ? 0 : alarm ? 0.15 : 1 },
      room: roomOf(agent.x, agent.z),
      guards: view.guards.map(({ post, walk }) => {
        const pose = poseAt(walk!, clock);
        const room = roomOf(pose.x, pose.z);
        const dark = room === "gallery" ? !view.lights.on : room === "hall" && !view.hall.on;
        return { ...pose, post, room, reach: dark ? view.sight.guardReachDark : view.sight.guardReach };
      }),
      camera: { dir, aim: [Camera.x + Math.sin(dir) * Camera.reach, 0, Camera.z + Math.cos(dir) * Camera.reach] },
      looped: view.loop.on,
      locked: view.door.on,
      lights: view.lights.on,
      hallLights: view.hall.on,
      alarm,
      alarmFor: view.alarm ? (clock - view.alarm.at) / 1000 : 0,
      escape,
      galleryOpen: this.has("door"),
      vaultOpen: this.has("vault"),
      shut: Array.from({ length: Shutters }, (_, i) => escape && i >= open),
      hints: view.stage === "playing" || view.stage === "escape" ? this.hints(roomOf(agent.x, agent.z)) : [],
    };
  }
}

/** A quiet gallery, to look at before there is a heist. */
const resting: HeistView = {
  stage: "waiting",
  clock: 0,
  paused: false,
  agent: { path: [{ x: 1.25, z: 1.95 }], pace: 0, at: 0, from: Math.PI + 0.5, facing: Math.PI + 0.5, sway: 0 },
  guards: [],
  camera: { middle: 0.865, swing: 0.56, rate: 0.42, phase: 0 },
  sight: { guardAngle: 0.42, guardReach: 8, guardReachDark: 4.5, cameraAngle: 0.2 },
  loop: { on: false },
  door: { on: false },
  lights: { on: true },
  hall: { on: true },
  done: [],
  tries: 0,
};
