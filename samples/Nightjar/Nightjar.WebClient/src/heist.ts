import type { TypedRoom } from "@grainwire/client";
import { HeistClock } from "./clock";
import { cameraAt, poseAt, turnTowards } from "./motion";
import type { Pose } from "./motion";
import type { HeistView, NightjarRoom, Suspicion } from "./nightjar.contract";

// The heist as this browser knows it: the last scene or snapshot, and the events since. What the other side alone may
// know never arrives here, so there is nothing to hide: a guard that is not in `view` is one this player cannot see.

/** Where the agent stands to work at the lock. */
export const Vault = { x: -6.35, z: 3.4 };

/** The camera in the gallery. */
export const Camera = { x: -7.45, y: 4.05, z: -5.5, reach: 7.4, angle: 0.2 };

/** Everything the two screens draw, at one moment. */
export interface World {
  /** Seconds, for what moves by itself: rain, lamps, dust. It goes on while the heist is paused. */
  time: number;
  /** The heist's clock, in milliseconds. */
  clock: number;
  agent: Pose & { /** 1 when sneaking, 0 when upright. */ crouch: number; /** Works at the lock. */ work: boolean };
  /** Undefined when this player cannot see the guard. */
  guard: Pose | undefined;
  /** The guard in the main hall, who never comes in: only the hacker's map shows them. */
  hall: Pose;
  camera: { dir: number; aim: [x: number, y: number, z: number] };
  looped: boolean;
  locked: boolean;
  lights: boolean;
  alarm: boolean;
  /** Seconds since the alarm went off. */
  alarmFor: number;
  open: boolean;
  /** How far a guard sees now. */
  guardReach: number;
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

  constructor(view: HeistView = restingView()) {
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
    room.on("guard", ({ walk }) => {
      if (walk) this.clock.heard(walk.at);
      this.view.guard = walk;
      changed("guard");
    });
    room.on("switched", ({ name, on, until, at }) => {
      this.clock.heard(at);
      if (name === "loop" || name === "door" || name === "lights") this.view[name] = { on, until };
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
    room.on("lock", ({ symbols }) => {
      this.view.lock = symbols;
      changed("lock");
    });
    room.on("alarm", (alarm) => {
      this.clock.heard(alarm.at);
      Object.assign(this.view, { stage: "alarm", alarm, tries: this.view.tries + 1 });
      this.view.loop = this.view.door = { on: false };
      changed("alarm");
    });
    room.on("opened", ({ at }) => {
      this.clock.heard(at);
      Object.assign(this.view, { stage: "open", openedAt: at });
      changed("opened");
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
    for (let wait = 500; !room.closed; wait = Math.min(wait * 1.3, 15_000)) {
      await new Promise((resolve) => setTimeout(resolve, wait));
      if (!this.clock.running || room.closed) continue;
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

  /** True while the agent stands at the vault's lock. */
  get atLock(): boolean {
    const { x, z, speed } = poseAt(this.view.agent, this.clock.time);
    return speed === 0 && Math.hypot(x - Vault.x, z - Vault.z) < 0.5;
  }

  /** Everything to draw now. `seconds` is a clock that never stands still. */
  world(seconds: number): World {
    const { view } = this;
    const clock = this.clock.time;
    const agent = poseAt(view.agent, clock);
    const alarm = view.stage === "alarm";
    const open = view.stage === "open";
    const work = this.atLock && !open;
    const passed = Math.max(0, Math.min(0.2, seconds - this.drawnAt));
    this.drawnAt = seconds;
    this.agentDir = turnTowards(this.agentDir, this.atLock ? -Math.PI / 2 : agent.dir, passed * 7);

    const dir = cameraAt(view.camera, clock);
    const inHall = clock * 0.00016;
    return {
      time: seconds,
      clock,
      agent: { ...agent, dir: this.agentDir, work, crouch: this.atLock ? 0 : alarm ? 0.15 : 1 },
      guard: view.guard ? poseAt(view.guard, clock) : undefined,
      hall: { x: 2 + Math.sin(inHall) * 8.5, z: 8.6, dir: Math.cos(inHall) > 0 ? Math.PI / 2 : -Math.PI / 2, look: 0, speed: 1 },
      camera: { dir, aim: [Camera.x + Math.sin(dir) * Camera.reach, 0, Camera.z + Math.cos(dir) * Camera.reach] },
      looped: view.loop.on,
      locked: view.door.on,
      lights: view.lights.on,
      alarm,
      alarmFor: view.alarm ? (clock - view.alarm.at) / 1000 : 0,
      open,
      guardReach: view.lights.on ? view.sight.guardReach : view.sight.guardReachDark,
    };
  }
}

/** A quiet gallery, to look at before there is a heist. */
function restingView(): HeistView {
  return {
    stage: "waiting",
    clock: 0,
    paused: false,
    agent: { path: [{ x: 1.25, z: 1.95 }], pace: 0, at: 0, from: Math.PI + 0.5, facing: Math.PI + 0.5, sway: 0 },
    camera: { middle: 0.865, swing: 0.56, rate: 0.42, phase: 0 },
    sight: { guardAngle: 0.42, guardReach: 8, guardReachDark: 4.5, cameraAngle: 0.2 },
    loop: { on: false },
    door: { on: false },
    lights: { on: true },
    tries: 0,
  };
}
