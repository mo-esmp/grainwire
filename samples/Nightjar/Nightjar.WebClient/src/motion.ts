import type { CameraView, Walk } from "./nightjar.contract";

// Where someone is at a moment, from the one walk the server sent. This is Motion.When of the server
// (Nightjar.Server/Heist/Motion.cs) once more, so that both screens show what the rules judge.

/** Where someone is, which way they face, and how far they look aside from it. */
export interface Pose {
  x: number;
  z: number;
  /** The direction they face, in radians: 0 to the south, a quarter turn to the east. */
  dir: number;
  /** What to add to `dir` for the direction they look in. */
  look: number;
  /** Metres a second, 0 when they stand. */
  speed: number;
}

const TurnTime = 400;
const SwayRate = 1.1;

/** The shorter way round between two directions. */
export function between(from: number, to: number): number {
  const turn = (to - from) % (Math.PI * 2);
  return turn > Math.PI ? turn - Math.PI * 2 : turn < -Math.PI ? turn + Math.PI * 2 : turn;
}

/** Turns from one direction towards another, by so much at most. */
export function turnTowards(from: number, to: number, most: number): number {
  return from + Math.max(-most, Math.min(most, between(from, to)));
}

/** Where a walk has brought someone at a moment of the heist's clock. */
export function poseAt(walk: Walk, clock: number): Pose {
  const elapsed = Math.max(0, clock - walk.at);
  const look = walk.sway * Math.sin((elapsed / 1000) * SwayRate);
  const turned = (from: number, to: number, time: number) => from + between(from, to) * Math.min(1, time / TurnTime);
  let from = walk.from;
  let left = (elapsed / 1000) * walk.pace;
  let legStarted = 0;
  for (let i = 1; i < walk.path.length; i++) {
    const a = walk.path[i - 1]!;
    const b = walk.path[i]!;
    const leg = Math.hypot(b.x - a.x, b.z - a.z);
    const direction = Math.atan2(b.x - a.x, b.z - a.z);
    const last = i === walk.path.length - 1;
    if (left <= leg || last) {
      const done = leg < 1e-9 ? 1 : Math.min(1, left / leg);
      return {
        x: a.x + (b.x - a.x) * done,
        z: a.z + (b.z - a.z) * done,
        dir: turned(from, direction, elapsed - legStarted),
        look,
        speed: last && left >= leg ? 0 : walk.pace,
      };
    }

    left -= leg;
    legStarted += (leg / walk.pace) * 1000;
    from = direction;
  }

  const { x, z } = walk.path[0]!;
  return { x, z, dir: turned(from, walk.facing, elapsed), look, speed: 0 };
}

/** Which way the camera points at a moment of the heist's clock. */
export function cameraAt(camera: CameraView, clock: number): number {
  return camera.middle + camera.swing * Math.sin((camera.rate * clock) / 1000 + camera.phase);
}
