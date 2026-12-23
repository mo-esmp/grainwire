import * as THREE from "three";
import { mergeGeometries } from "three/addons/utils/BufferGeometryUtils.js";
import type { PieceSymbol } from "chess.js";

type Profile = [radius: number, height: number][];

/** Turns a profile of [radius, height] points into a solid, as a lathe does. */
export function lathe(pts: Profile, smooth = false): THREE.LatheGeometry {
  const line = pts.map(([x, y]) => new THREE.Vector2(x, y));
  return new THREE.LatheGeometry(smooth ? new THREE.SplineCurve(line).getPoints(40).map((p) => p.setX(Math.max(0, p.x))) : line, 36);
}
const at = (g: THREE.BufferGeometry, x: number, y: number, z: number) => g.translate(x, y, z);
const join = (parts: THREE.BufferGeometry[]) => mergeGeometries(parts.map((g) => {
  const n = g.index ? g.toNonIndexed() : g;
  for (const k of Object.keys(n.attributes)) if (k !== "position" && k !== "normal") n.deleteAttribute(k);
  return n;
}));
const foot = (r: number): Profile => [[0, 0], [r, 0], [r, 0.07], [r * 0.95, 0.12], [r * 0.97, 0.17], [r * 0.8, 0.23], [r * 0.72, 0.27]];

function knight(): THREE.BufferGeometry {
  const s = new THREE.Shape(); // facing +x
  s.moveTo(-0.2, 0); s.lineTo(0.22, 0); s.quadraticCurveTo(0.2, 0.2, 0.08, 0.34); s.quadraticCurveTo(0.13, 0.4, 0.27, 0.38);
  s.quadraticCurveTo(0.36, 0.42, 0.34, 0.5); s.quadraticCurveTo(0.24, 0.62, 0.16, 0.76); s.lineTo(0.1, 0.92); s.lineTo(0.02, 0.8);
  s.quadraticCurveTo(-0.2, 0.74, -0.27, 0.46); s.quadraticCurveTo(-0.3, 0.2, -0.2, 0);
  const head = new THREE.ExtrudeGeometry(s, { depth: 0.13, bevelEnabled: true, bevelThickness: 0.06, bevelSize: 0.045, bevelSegments: 4, curveSegments: 10 });
  head.translate(0, 0.27, -0.065);
  return join([lathe([...foot(0.35), [0.27, 0.3], [0, 0.3]]), head]);
}

/** The shape of each piece, standing on y = 0 in the middle of a square of side 1. */
export const shapes: Record<PieceSymbol, THREE.BufferGeometry> = {
  p: join([lathe([...foot(0.3), [0.17, 0.36], [0.115, 0.52], [0.11, 0.6], [0.2, 0.64], [0.2, 0.67], [0.1, 0.71], [0, 0.71]]), at(new THREE.SphereGeometry(0.165, 28, 20), 0, 0.82, 0)]),
  r: join([lathe([...foot(0.36), [0.22, 0.4], [0.19, 0.74], [0.2, 0.8], [0.29, 0.86], [0.29, 1.0], [0.2, 1.0], [0.2, 0.94], [0, 0.94]]),
    ...[0, 1, 2, 3, 4, 5].map((i) => at(new THREE.BoxGeometry(0.13, 0.12, 0.09), 0, 1.04, 0.245).rotateY(i * Math.PI / 3))]),
  b: join([lathe([...foot(0.34), [0.18, 0.42], [0.115, 0.72], [0.11, 0.84], [0.22, 0.88], [0.22, 0.915], [0.12, 0.95], [0.185, 1.06], [0.175, 1.16], [0.09, 1.3], [0, 1.34]]), at(new THREE.SphereGeometry(0.06, 16, 12), 0, 1.38, 0)]),
  q: join([lathe([...foot(0.39), [0.2, 0.46], [0.125, 0.86], [0.12, 1.02], [0.25, 1.07], [0.25, 1.1], [0.14, 1.14], [0.17, 1.28], [0.265, 1.45], [0.2, 1.43], [0.1, 1.48], [0, 1.5]]), at(new THREE.SphereGeometry(0.075, 16, 12), 0, 1.55, 0),
    ...Array.from({ length: 9 }, (_, i) => at(new THREE.SphereGeometry(0.042, 10, 8), 0, 1.46, 0.245).rotateY(i * Math.PI * 2 / 9))]),
  k: join([lathe([...foot(0.4), [0.21, 0.48], [0.135, 0.9], [0.13, 1.08], [0.26, 1.13], [0.26, 1.16], [0.15, 1.2], [0.18, 1.36], [0.25, 1.52], [0.16, 1.6], [0, 1.63]]), at(new THREE.BoxGeometry(0.075, 0.26, 0.06), 0, 1.75, 0), at(new THREE.BoxGeometry(0.2, 0.075, 0.06), 0, 1.77, 0)]),
  n: knight(),
};
