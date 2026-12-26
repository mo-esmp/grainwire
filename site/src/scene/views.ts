import * as THREE from "three";
import type { View } from "./stage";
import { CABLE } from "./streams";

/** The places of the camera on a page, one for each element with `data-stop`, in order. */
export type Views = (portrait: boolean) => readonly View[];

/** Inside the cable, looking along it, with the text on the left or on the right. */
function insideTheWire(portrait: boolean, side = 1): View {
  const point = (way: number) => new THREE.Vector3().lerpVectors(CABLE.from, CABLE.to, way);
  const from = point(0.2);
  const to = point(0.42);
  return portrait
    ? { from: [from.x, from.y - 0.5, from.z], to: [to.x, to.y - 2.4, to.z], angle: 74, focus: 14 }
    : { from: [from.x + 0.3, from.y - 0.4, from.z], to: [to.x - 2.6 * side, to.y - 0.6, to.z], angle: 66, focus: 14 };
}

/** Inside the silo, beside the grain. */
const insideTheSilo = (portrait: boolean): View =>
  portrait ? { from: [-7.6, 7, -58], to: [-12.5, 5, -61.5], angle: 78, focus: 5 } : { from: [-6.4, 7.2, -57.4], to: [-9.2, 7.2, -61.5], angle: 62, focus: 6 };

/** Inside the silo, with the grain above the code: on the right of the heading, or over it on a phone. */
const aboveTheCode = (portrait: boolean): View =>
  portrait ? { from: [-6.4, 7.2, -57.4], to: [-10.1, 5, -60], angle: 78, focus: 5 } : { from: [-6.4, 7.2, -57.4], to: [-11, 6.35, -58.7], angle: 74, focus: 6 };

/** Close to a room: on the left of the window, or in its upper half on a phone. */
const besideRoom = (portrait: boolean, x: number, z: number): View =>
  portrait ? { from: [x - 1, 5.6, z + 10], to: [x, -3.4, z], angle: 56, focus: 11 } : { from: [x + 2.5, 4.4, z + 9.5], to: [x + 4.6, 1.8, z], angle: 50, focus: 10 };

export const views: Record<string, Views> = {
  home: (portrait) => [
    portrait ? { from: [-7, 4.6, 9], to: [-2, 10.4, -40], angle: 62, focus: 20 } : { from: [-23, 2.9, 7], to: [-24.6, 7.9, -40], angle: 47, focus: 22 },
    portrait ? { from: [-26, 6.4, -16.5], to: [-27.5, 1.6, -36], angle: 62, focus: 14 } : { from: [-28.5, 4.9, -20.5], to: [-33.5, 4.8, -36], angle: 48, focus: 13 },
    portrait ? { from: [0, 8, 3], to: [0, 1, -60], angle: 62, focus: 60 } : { from: [-4, 7, -3], to: [-4, 19.4, -60], angle: 48, focus: 50 },
    insideTheWire(portrait),
    aboveTheCode(portrait),
    portrait ? { from: [0, 30, 14], to: [0, -9, -36], angle: 58, focus: 50 } : { from: [-30, 24, 6], to: [-28.5, 3, -42], angle: 48, focus: 50 },
  ],
  features: (portrait) => [
    portrait ? { from: [10, 9, 6], to: [9, 6, -40], angle: 62, focus: 24 } : { from: [2, 6, 3], to: [-3, 4.5, -40], angle: 48, focus: 24 },
    insideTheSilo(portrait),
    portrait ? besideRoom(true, 9, -13) : { from: [5.6, 4.4, -3], to: [3.4, 2.2, -13], angle: 50, focus: 10 },
    insideTheWire(portrait, -1),
    portrait ? { from: [0, 8, 3], to: [0, 1, -60], angle: 62, focus: 60 } : { from: [6, 7, -8], to: [-14, 9, -60], angle: 50, focus: 50 },
    portrait ? { from: [-9.5, 9, -20], to: [-9.5, 0, -60], angle: 62, focus: 40 } : { from: [-6, 6, -26], to: [2.5, 9, -60], angle: 50, focus: 34 },
  ],
  mqttwire: (portrait) => [insideTheWire(portrait)],
  "built-with": (portrait) => [
    portrait ? { from: [10, 11, 4], to: [9, 4, -40], angle: 62, focus: 26 } : { from: [4, 11, 6], to: [-1, 3, -30], angle: 48, focus: 26 },
    portrait ? besideRoom(true, 9, -13) : { from: [9, 7.4, 0], to: [9, 1.4, -13], angle: 50, focus: 14 },
    besideRoom(portrait, 17.5, -25),
    besideRoom(portrait, -13, -31),
  ],
  "is-it-for-you": (portrait) => [
    portrait ? { from: [-19, 6, -14], to: [-19, 10, -60], angle: 58, focus: 40 } : { from: [-22, 4.4, -22], to: [-31, 7.4, -60], angle: 50, focus: 36 },
  ],
  benchmarks: (portrait) => [
    portrait ? { from: [1.4, 4.4, 0], to: [0, 9.5, -50], angle: 62, focus: 18 } : { from: [2.4, 3.6, -3], to: [-11, 6, -50], angle: 52, focus: 18 },
  ],
  status: (portrait) => [
    portrait ? { from: [44, 9, -30], to: [6, 12, -58], angle: 60, focus: 40 } : { from: [46, 6, -37], to: [-10, 7, -53], angle: 46, focus: 34 },
  ],
  404: (portrait) => [
    portrait ? { from: [-9.5, 3, -30], to: [-9.5, 12, -60], angle: 62, focus: 26 } : { from: [-13, 2.2, -36], to: [-16, 7.5, -60], angle: 56, focus: 22 },
  ],
};
