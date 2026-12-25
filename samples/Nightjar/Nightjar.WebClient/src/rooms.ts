// The other rooms of the level: the cloakroom, the main hall with the lobby, and the inside of the vault. What stands where
// is in Nightjar.Server/Heist/Floor.cs, which decides what can be walked to and what hides the agent.
import * as THREE from "three";
import { RoundedBoxGeometry } from "three/addons/geometries/RoundedBoxGeometry.js";
import type { World } from "./heist";
import { ease, solid } from "./kit";
import type { Builder, Kit, Point, RoomSet } from "./kit";
import * as T from "./textures";

const V3 = THREE.Vector3;

/** A wall along x with openings, its front at `z`, for someone who looks north. */
function wallNorth(
  { put }: Builder,
  mat: THREE.Material,
  z: number,
  from: number,
  to: number,
  high: number,
  gaps: [middle: number, width: number, high: number][] = [],
) {
  const s = new THREE.Shape();
  s.moveTo(from, 0);
  for (const [x, w, h] of [...gaps].sort((a, b) => a[0] - b[0])) {
    s.lineTo(x - w / 2, 0);
    s.lineTo(x - w / 2, h);
    s.lineTo(x + w / 2, h);
    s.lineTo(x + w / 2, 0);
  }
  s.lineTo(to, 0);
  s.lineTo(to, high);
  s.lineTo(from, high);
  put(new THREE.ExtrudeGeometry(s, { depth: 0.35, bevelEnabled: false }), mat, 0, 0, z - 0.35);
}

/** The golden bird they came for. */
export function lark(M: Kit["M"]) {
  const bird = new THREE.Group(),
    ball = new THREE.SphereGeometry(0.2, 20, 14);
  const part = (geo: THREE.BufferGeometry, x: number, y: number, z: number, s: Point, rx = 0, rz = 0, mat: THREE.Material = M.gold) => {
    const m = new THREE.Mesh(geo, mat);
    m.position.set(x, y, z);
    m.scale.set(...s);
    m.rotation.set(rx, 0, rz);
    m.castShadow = true;
    bird.add(m);
  };
  part(ball, 0, 0.22, 0, [0.8, 0.8, 1.35], -0.35);
  part(ball, 0, 0.43, 0.2, [0.5, 0.5, 0.55]);
  part(new THREE.ConeGeometry(0.035, 0.16, 8), 0, 0.43, 0.36, [1, 1, 1], Math.PI / 2);
  for (const s of [-1, 1]) {
    part(ball, s * 0.17, 0.3, -0.12, [0.2, 0.75, 1.5], -0.7, s * 0.5);
    part(ball, s * 0.07, 0.46, 0.27, [0.09, 0.09, 0.09], 0, 0, M.ink);
  }
  part(ball, 0, 0.1, -0.34, [0.45, 0.12, 1], -0.3);
  // the key that winds it up
  part(new THREE.CylinderGeometry(0.014, 0.014, 0.16, 8), 0.2, 0.24, 0, [1, 1, 1], 0, Math.PI / 2, M.brass);
  part(new THREE.TorusGeometry(0.05, 0.014, 8, 20), 0.31, 0.24, 0, [1, 1, 1], 0, 0, M.brass);
  return solid(bird);
}

// ---------------------------------------------------------------- the cloakroom

const COATS = [0x8d2f2a, 0x2c4a6b, 0xb98a3e, 0x3f5b41, 0x5a3f63, 0x9a6a45, 0x2f3438, 0xa8a08e];

/** A coat on a hanger, cut around the middle of its shoulders. */
function coatGeometry() {
  const body = new THREE.CylinderGeometry(0.2, 0.3, 1.02, 40, 12, true),
    p = body.attributes.position!;
  for (let i = 0; i < p.count; i++) {
    const down = 0.5 - p.getY(i) / 1.02,
      a = Math.atan2(p.getZ(i), p.getX(i)),
      fold = 1 + Math.sin(a * 11 + down * 2) * 0.05 * down;
    p.setXYZ(i, p.getX(i) * fold * (1 - Math.max(0, 0.16 - down) * 1.6), p.getY(i), p.getZ(i) * fold * 0.52);
  }
  body.computeVertexNormals();
  return body;
}

export function createCloakroom(kit: Kit) {
  const { M, std, polished, turnGeo } = kit,
    room = kit.room(),
    { root, put, box, cyl, flat, contact } = room;
  const paper = std({ color: 0x9c7a44, roughness: 0.85 }),
    tiles = polished(std({ map: T.tiles("#c9bfa6", "#3f5148", [5.8 / 1.6, 5.4 / 1.6]), roughness: 0.42, envMapIntensity: 0.7 }));
  flat(5.8, 5.4, tiles, 10.9, 0, 3.3).renderOrder = 0.5;
  flat(1.4, 1.6, M.marble, 11, 0.002, 6.8);
  flat(60, 60, M.slab, 10.9, -0.03, 3.3).receiveShadow = false;

  // ---- walls, panelled to the height of a hand
  wallNorth(room, paper, 0.6, 8, 13.8, 3.5);
  box(0.35, 3.5, 5.75, paper, 7.825, 1.75, 3.12);
  box(6.2, 0.1, 0.5, M.cap, 10.75, 3.55, 0.42);
  box(0.5, 0.1, 5.8, M.cap, 7.83, 3.55, 3.1);
  box(5.8, 1.5, 0.05, M.panel, 10.9, 0.75, 0.625);
  box(5.8, 0.09, 0.14, M.trim, 10.9, 1.52, 0.66, 0.03);
  box(0.05, 1.5, 5.4, M.panel, 8.025, 0.75, 3.3);
  box(0.14, 0.09, 5.4, M.trim, 8.06, 1.52, 3.3, 0.03);
  for (let i = 0; i < 6; i++) box(0.74, 1.05, 0.05, M.trim, 8.48 + i * 0.965, 0.78, 0.64, 0.02);
  for (let i = 0; i < 6; i++) box(0.05, 1.05, 0.7, M.trim, 8.04, 0.78, 1.08 + i * 0.89, 0.02);
  // a shelf of hats and boxes
  box(5, 0.06, 0.42, M.wood, 10.9, 2.35, 0.84);
  for (const x of [8.7, 10.9, 13.1]) box(0.05, 0.3, 0.32, M.brass, x, 2.18, 0.8);
  const hat = turnGeo([
    [0, 0.2],
    [0.1, 0.2],
    [0.13, 0.17],
    [0.135, 0.04],
    [0.24, 0.02],
    [0.25, 0],
    [0, 0],
  ]);
  [9, 9.65, 10.9, 12.2, 12.85].forEach((x, i) => put(hat, [M.dark, M.velvet, M.wood, M.ink, M.panel][i]!, x, 2.38, 0.85));
  box(0.5, 0.28, 0.34, M.velvet, 10.27, 2.52, 0.84, 0.02);
  box(0.42, 0.2, 0.34, M.ink, 11.55, 2.48, 0.84, 0.02, 0.2);
  // a clock over the shelf
  put(new THREE.CylinderGeometry(0.34, 0.34, 0.06, 36), M.plaster, 10.9, 3, 0.63, Math.PI / 2);
  put(new THREE.TorusGeometry(0.34, 0.035, 10, 40), M.brass, 10.9, 3, 0.66);
  box(0.025, 0.2, 0.02, M.dark, 10.95, 3.07, 0.68, 0, 0);
  box(0.27, 0.02, 0.02, M.dark, 11, 3, 0.68);

  // ---- two racks with eight numbered coats
  const cloth = coatGeometry(),
    shoulders = new THREE.CapsuleGeometry(0.085, 0.36, 6, 14),
    sleeve = new THREE.CapsuleGeometry(0.066, 0.62, 5, 12),
    tags: THREE.MeshStandardMaterial[] = [];
  const colors = COATS.map((color) => std({ color, roughness: 0.92, side: THREE.DoubleSide }));
  [2, 3.7].forEach((z, row) => {
    for (const s of [-1, 1]) {
      cyl(0.03, 0.03, 1.85, M.brass, 10.85 + s * 1.62, 0.93, z);
      box(0.08, 0.05, 0.62, M.brass, 10.85 + s * 1.62, 0.04, z, 0.02);
    }
    cyl(0.026, 0.026, 3.3, M.brass, 10.85, 1.82, z, 0, Math.PI / 2);
    contact(10.85, z, 3.6, 0.7);
    for (let i = 0; i < 4; i++) {
      const n = row * 4 + i,
        x = 9.65 + i * 0.8,
        c = colors[(n * 3 + row) % 8]!,
        lining = colors[(n * 5 + 3) % 8]!;
      put(cloth, c, x, 1.02, z);
      put(shoulders, c, x, 1.5, z, 0, 0, Math.PI / 2, [1, 1, 0.9]);
      for (const s of [-1, 1]) put(sleeve, c, x + s * 0.27, 1.12, z + 0.02, 0, 0, s * 0.1);
      put(new THREE.TorusGeometry(0.085, 0.034, 8, 20), lining, x, 1.6, z + 0.01, 1.2);
      put(new THREE.TorusGeometry(0.05, 0.009, 6, 16, 4.4), M.steel, x, 1.76, z, 0, Math.PI / 2, -0.8);
      for (let k = 0; k < 4; k++) put(new THREE.SphereGeometry(0.018, 8, 6), M.brass, x + 0.03, 1.36 - k * 0.18, z + 0.115 + k * 0.012);
      if (n % 3 === 0) box(0.1, 0.62, 0.03, lining, x - 0.1, 1.28, z + 0.125, 0.01);
      const mat = std({ roughness: 0.6, emissive: 0xffffff, emissiveIntensity: 0.3 });
      // The tag right under the lamp would be too bright to read.
      mat.color.setScalar(Math.min(1, Math.max(0.3, Math.hypot(x - 11.6, z - 2.9, 1.9) - 1.3)));
      const tag = new THREE.Mesh(new THREE.PlaneGeometry(0.46, 0.33), mat);
      tag.position.set(x + 0.03, 1.12, z + 0.24);
      tag.rotation.set(-0.42, 0.3, 0);
      root.add(tag);
      tags.push(mat);
      room.hit(`coat-${n}`, 0.74, 1.5, 0.5, x, 1, z);
    }
  });

  // ---- the counter with the memo, and an umbrella stand
  box(0.8, 0.98, 1.2, M.panel, 13.1, 0.49, 5, 0.02);
  box(0.92, 0.06, 1.32, M.marble, 13.1, 1.01, 5, 0.02);
  for (const z of [4.6, 5, 5.4]) box(0.04, 0.6, 0.3, M.trim, 12.69, 0.5, z, 0.02);
  contact(13.1, 5, 1.2, 1.6);
  const memo = new THREE.Mesh(
    new THREE.PlaneGeometry(0.3, 0.4),
    std({ map: T.memo(), roughness: 0.8, emissive: 0xffffff, emissiveMap: T.memo(), emissiveIntensity: 0.3 }),
  );
  memo.rotation.set(-Math.PI / 2, 0, 0.35);
  memo.position.set(12.92, 1.05, 5.05);
  root.add(memo);
  put(
    turnGeo([
      [0, 0],
      [0.09, 0],
      [0.09, 0.02],
      [0.07, 0.05],
      [0.02, 0.08],
      [0, 0.085],
    ]),
    M.brass,
    13.2,
    1.04,
    5.42,
  );
  cyl(0.1, 0.12, 0.04, M.brass, 13.3, 1.06, 4.62);
  cyl(0.014, 0.014, 0.4, M.brass, 13.3, 1.26, 4.62);
  cyl(0.07, 0.17, 0.16, M.velvet, 13.3, 1.5, 4.62);
  cyl(0.15, 0.15, 0.01, M.lampOn, 13.3, 1.42, 4.62);
  cyl(0.2, 0.17, 0.62, M.brass, 8.45, 0.31, 1.05);
  [0x7c1a24, 0x1d2b3a, 0x2f4a35].forEach((color, i) =>
    put(
      new THREE.ConeGeometry(0.05, 0.75, 10),
      std({ color, roughness: 0.8 }),
      8.4 + i * 0.07,
      0.68,
      1 + (i % 2) * 0.09,
      Math.PI + 0.1,
      0,
      0.12 - i * 0.12,
    ),
  );
  box(0.9, 0.42, 0.42, M.velvet, 8.4, 0.24, 2.7, 0.05, Math.PI / 2);

  // ---- cut-away walls towards the viewer, with the way to the lobby
  for (const [a, b] of [
    [8, 10.3],
    [11.7, 13.8],
  ] as const)
    box(b - a, 0.26, 0.3, M.cap, (a + b) / 2, 0.1, 6.17, 0.02);
  box(0.3, 0.26, 5.8, M.cap, 13.97, 0.1, 3.3, 0.02);
  for (const x of [10.24, 11.76]) {
    box(0.16, 0.95, 0.42, M.trim, x, 0.47, 6.17, 0.03);
    box(0.22, 0.06, 0.48, M.brass, x, 0.97, 6.17, 0.02);
  }
  // the lamp over the racks
  cyl(0.01, 0.01, 1, M.dark, 11.6, 3.7, 2.9);
  put(
    turnGeo([
      [0.05, 0.22],
      [0.09, 0.2],
      [0.3, 0],
      [0.29, 0],
      [0.08, 0.17],
    ]),
    M.ink,
    11.6,
    3,
    2.9,
  );
  cyl(0.1, 0.1, 0.02, M.lampOn, 11.6, 3.05, 2.9);
  room.finish();

  room.hit("memo", 1, 0.5, 1.4, 13.1, 1.15, 5);
  room.hit("walk:11,6.9", 1.4, 0.9, 1.3, 11, 0.4, 6.5);
  room.lamp(0xffc47e, 26, [11.6, 3, 2.9], [10.9, 0, 3.4], 1.02, 0.7, 1024);
  room.lamp(0xffb866, 1.1, [13.3, 1.5, 4.62], [13, 1, 4.9], 1.1, 0.9);
  room.spot(0x7fa5e6, 34, [11, 3.2, 8.6], [10.6, 0.4, 3], 0.6, 0.9);
  room.siren(8.35, 3.1, 5.2);

  /** Writes tonight's numbers on the coats. The hacker's cameras do not see them. */
  function number(tickets: readonly number[]): void {
    tags.forEach((mat, i) => {
      mat.map?.dispose();
      mat.map = mat.emissiveMap = T.ticket(tickets[i]);
      mat.needsUpdate = true;
    });
  }

  return {
    ...room,
    frame: { look: new V3(10.75, 0.95, 3.45), high: 3.05, wide: 4.1, follow: 0.12 },
    isLit: () => true,
    update(_: World, __: number, ___: number, lit: number) {
      for (const mat of tags) mat.emissiveIntensity = 0.3 - 0.26 * lit;
    },
    number,
  } satisfies RoomSet & Record<string, unknown>;
}

// ---------------------------------------------------------------- the main hall and the lobby

export function createHall(kit: Kit) {
  const { M, std, polished, turnGeo } = kit,
    room = kit.room(),
    { root, put, box, cyl, flat, contact } = room,
    HIGH = 4.6;
  const stucco = std({ color: 0x8f7c68, roughness: 0.88 }),
    floor = polished(std({ map: T.tiles("#d8d0bf", "#23282c", [21.8 / 2.7, 2]), roughness: 0.36, envMapIntensity: 0.8 }));
  flat(21.8, 5.4, floor, 2.9, 0, 8.7).renderOrder = 0.5;
  flat(70, 70, M.slab, 3, -0.03, 8).receiveShadow = false;
  flat(2, 1.4, M.marble, 11, 0.002, 12);
  flat(1.4, 1.2, M.marble, 11, 0.002, 5.5);

  // ---- the north wall, with the gallery's door and the way to the cloakroom
  wallNorth(room, stucco, 6, -8, 13.8, HIGH, [
    [0, 2, 2.9],
    [11, 1.4, 2.5],
  ]);
  box(22.2, 0.1, 0.5, M.cap, 2.9, HIGH + 0.05, 5.83);
  box(21.8, 0.24, 0.2, M.plaster, 2.9, HIGH - 0.16, 6.1, 0.04);
  box(21.8, 0.1, 0.16, M.gold, 2.9, HIGH - 0.4, 6.07, 0.03);
  for (const [a, b] of [
    [-8, -1.15],
    [1.15, 10.2],
    [11.8, 13.8],
  ] as const) {
    box(b - a, 0.95, 0.07, M.marble, (a + b) / 2, 0.48, 6.035);
    box(b - a, 0.08, 0.14, M.trim, (a + b) / 2, 0.98, 6.07, 0.03);
  }
  const pilaster = (x: number) => {
    box(0.5, HIGH - 0.6, 0.14, M.plaster, x, HIGH / 2 - 0.2, 6.07, 0.02);
    box(0.62, 0.22, 0.22, M.gold, x, HIGH - 0.66, 6.1, 0.04);
    box(0.6, 0.3, 0.2, M.marble, x, 0.15, 6.1, 0.02);
  };
  for (const x of [-7.4, -3.65, 3.65, 7.4]) pilaster(x);
  for (const [x, w, h] of [
    [0, 2, 2.9],
    [11, 1.4, 2.5],
  ] as const) {
    for (const s of [-1, 1]) box(0.2, h + 0.1, 0.22, M.trim, x + s * (w / 2 + 0.08), h / 2, 6.06, 0.03);
    box(w + 0.56, 0.22, 0.26, M.trim, x, h + 0.1, 6.08, 0.03);
  }
  box(3, 0.16, 0.4, M.gold, 0, 3.12, 6.12, 0.04);
  put(new THREE.CylinderGeometry(0.42, 0.42, 0.1, 40, 1, false, -Math.PI / 2, Math.PI), M.gold, 0, 3.2, 6.1, Math.PI / 2);
  // what is behind the two openings
  box(3, 3.4, 0.1, M.void, 0, 1.7, 4.4);
  const beyond = new THREE.MeshBasicMaterial({ color: 0x3a2812 });
  box(2, 3, 0.1, beyond, 11, 1.5, 4.8);
  // the gallery's double door
  const leaves = [-1, 1].map((s) => {
    const g = new THREE.Group(),
      panel = new THREE.Mesh(new RoundedBoxGeometry(0.98, 2.84, 0.08, 2, 0.02), M.trim);
    panel.position.set(-s * 0.49, 1.42, 0);
    g.add(panel);
    for (const y of [0.75, 2.02]) {
      const inner = new THREE.Mesh(new RoundedBoxGeometry(0.7, 1.02, 0.05, 2, 0.02), M.panel);
      inner.position.set(-s * 0.49, y, 0.035);
      g.add(inner);
    }
    const knob = new THREE.Mesh(new THREE.SphereGeometry(0.05, 14, 12), M.brass);
    knob.position.set(-s * 0.88, 1.35, 0.1);
    g.add(knob);
    g.traverse((o) => void (o.castShadow = o.receiveShadow = true));
    solid(g);
    g.position.set(s * 0.99, 0, 5.86);
    root.add(g);
    return g;
  });
  box(0.16, 0.26, 0.08, M.dark, 1.42, 1.3, 6.1, 0.02);
  const reader = new THREE.Mesh(new THREE.PlaneGeometry(0.1, 0.12), new THREE.MeshBasicMaterial());
  reader.position.set(1.42, 1.33, 6.15);
  root.add(reader);

  // ---- the west wall, with the guards' door
  box(0.35, HIGH, 2.2, stucco, -8.175, HIGH / 2, 7.1);
  box(0.35, HIGH, 1.6, stucco, -8.175, HIGH / 2, 10.6);
  box(0.35, HIGH - 2.6, 1.6, stucco, -8.175, (HIGH + 2.6) / 2, 9);
  box(0.5, 0.1, 5.7, M.cap, -8.17, HIGH + 0.05, 8.6);
  box(0.1, 3, 2, M.void, -9.4, 1.5, 9);
  for (const z of [8.14, 9.86]) box(0.22, 2.7, 0.16, M.trim, -7.96, 1.35, z, 0.03);
  box(0.24, 0.2, 1.9, M.trim, -7.95, 2.7, 9, 0.03);

  // ---- eight pillars
  const drum = new THREE.CylinderGeometry(0.29, 0.33, 3.5, 40, 1, true),
    p = drum.attributes.position!;
  for (let i = 0; i < p.count; i++) {
    const a = Math.atan2(p.getZ(i), p.getX(i)),
      f = 1 - 0.05 * Math.abs(Math.sin(a * 10));
    p.setXYZ(i, p.getX(i) * f, p.getY(i), p.getZ(i) * f);
  }
  drum.computeVertexNormals();
  const foot = turnGeo([
      [0, 0.3],
      [0.34, 0.3],
      [0.38, 0.24],
      [0.36, 0.2],
      [0.43, 0.13],
      [0.43, 0],
    ]),
    crown = turnGeo([
      [0.3, 0],
      [0.34, 0.03],
      [0.31, 0.07],
      [0.42, 0.24],
      [0.44, 0.3],
      [0, 0.3],
    ]);
  for (const x of [-5.4, -1.9, 1.9, 5.4])
    for (const z of [7.5, 10]) {
      box(0.92, 0.1, 0.92, M.marble, x, 0.05, z, 0.02);
      put(foot, M.marble, x, 0.1, z);
      if (z < 9) {
        put(drum, M.marble, x, 2.1, z);
        put(crown, M.gold, x, 3.82, z);
        box(0.95, 0.14, 0.95, M.marble, x, 4.18, z, 0.02);
      } else {
        // The row towards the viewer is cut away like the walls there, or it would hide the hall.
        put(drum, M.marble, x, 0.95, z, 0, 0, 0, [1, 0.32, 1]);
        cyl(0.33, 0.33, 0.04, M.cap, x, 1.53, z, 0, 0, 32);
      }
      contact(x, z, 1.15, 1.15);
    }

  // ---- banners and lamps on the wall
  for (const [i, x] of [-5.55, -2.35, 2.35, 5.55].entries()) {
    const g = new THREE.PlaneGeometry(1.15, 2.5, 30, 10),
      q = g.attributes.position!;
    for (let k = 0; k < q.count; k++) q.setZ(k, Math.sin(q.getX(k) * 13 + i) * 0.035 * (0.7 - q.getY(k) / 2.5));
    g.computeVertexNormals();
    put(g, std({ map: T.banner(i % 2 === 0), roughness: 0.9, side: THREE.DoubleSide }), x, 2.62, 6.2);
    cyl(0.03, 0.03, 1.35, M.brass, x, 3.9, 6.2, 0, Math.PI / 2);
  }
  for (const x of [-1.55, 1.75, 9, 12.6]) {
    cyl(0.03, 0.05, 0.26, M.brass, x, 2.1, 6.16);
    put(new THREE.SphereGeometry(0.1, 16, 12), M.lampOn, x, 2.3, 6.17);
  }

  // ---- the lobby: an arch of two posts, the desk, the way to the street
  for (const [a, b] of [
    [6, 7.9],
    [10.1, 11.4],
  ] as const)
    box(0.3, 0.6, b - a, M.cap, 8, 0.3, (a + b) / 2, 0.02);
  for (const z of [7.9, 10.1]) {
    box(0.4, 1.7, 0.36, M.marble, 8, 0.85, z, 0.02);
    box(0.5, 0.12, 0.46, M.gold, 8, 1.74, z, 0.03);
    put(new THREE.SphereGeometry(0.17, 20, 14), M.marble, 8, 1.95, z);
  }
  box(0.74, 1, 2.14, M.panel, 12.3, 0.5, 8.9, 0.02);
  box(0.9, 0.07, 2.3, M.marble, 12.3, 1.03, 8.9, 0.02);
  for (let i = 0; i < 4; i++) box(0.04, 0.62, 0.4, M.trim, 11.92, 0.5, 8.12 + i * 0.52, 0.02);
  box(0.09, 0.36, 0.5, M.dark, 12.4, 1.32, 8.55, 0.02, 0.2);
  box(0.24, 0.05, 0.24, M.dark, 12.42, 1.09, 8.55, 0.01);
  cyl(0.1, 0.12, 0.04, M.brass, 12.25, 1.09, 9.6);
  cyl(0.014, 0.014, 0.36, M.brass, 12.25, 1.27, 9.6);
  put(new THREE.CapsuleGeometry(0.07, 0.24, 6, 14), M.glaze, 12.25, 1.46, 9.6, Math.PI / 2);
  box(0.3, 0.02, 0.22, M.plaster, 12.2, 1.08, 9.1, 0, 0.2);
  contact(12.3, 8.9, 1.2, 2.6);
  // a rack of postcards at the wall
  cyl(0.05, 0.22, 0.06, M.dark, 9.1, 0.03, 6.55);
  cyl(0.022, 0.022, 1.7, M.steel, 9.1, 0.85, 6.55);
  for (let i = 0; i < 20; i++) {
    const a = ((i % 5) / 5) * Math.PI * 2;
    put(
      new THREE.BoxGeometry(0.2, 0.27, 0.02),
      [M.velvet, M.glaze, M.plaster, M.batten][(i * 3) % 4]!,
      9.1 + Math.sin(a) * 0.17,
      0.62 + Math.floor(i / 5) * 0.32,
      6.55 + Math.cos(a) * 0.17,
      0,
      a,
    );
  }

  // ---- cut-away walls towards the viewer
  box(18, 0.26, 0.3, M.cap, 0.9, 0.1, 11.57, 0.02);
  box(2, 0.26, 0.3, M.cap, 13.1, 0.1, 11.57, 0.02);
  box(0.3, 0.26, 5.8, M.cap, 13.97, 0.1, 8.7, 0.02);
  for (const x of [9.9, 12.1]) {
    box(0.24, 0.95, 0.44, M.trim, x, 0.47, 11.57, 0.03);
    box(0.3, 0.06, 0.5, M.gold, x, 0.97, 11.57, 0.02);
  }
  box(1.8, 0.03, 0.9, M.velvet, 11, 0.02, 10.75);
  room.finish();
  const shutters = [room.shutter(8, 9, 1.8, false), room.shutter(11, 11.57, 1.9, true)];

  room.hit("door", 2.2, 2.9, 0.6, 0, 1.45, 5.95);
  room.hit("walk:11,5.2", 1.4, 2.4, 0.8, 11, 1.2, 5.8);
  room.hit("shutter-2", 0.3, 0.95, 1.8, 8, 0.5, 9);
  room.hit("shutter-3", 1.9, 0.95, 0.3, 11, 0.5, 11.57);

  // ---- light: the moon through a roof of glass, and warm lamps
  const moon = new THREE.DirectionalLight(0x9dbdff, 1.7);
  moon.position.set(-4.4, 14, 1.6);
  moon.target.position.set(2.9, 0, 8.9);
  moon.castShadow = true;
  moon.shadow.mapSize.set(2048, 2048);
  Object.assign(moon.shadow.camera, { left: -14, right: 14, top: 9, bottom: -9, near: 1, far: 34 });
  moon.shadow.bias = -0.0006;
  moon.shadow.normalBias = 0.02;
  moon.shadow.radius = 2.5;
  root.add(moon, moon.target);
  room.lamp(0xffb866, 78, [-4, 4.5, 9.6], [-4, 0.6, 7], 0.95, 0.9);
  room.lamp(0xffb866, 84, [3, 4.5, 9.6], [2.4, 0.6, 7], 0.95, 0.9);
  room.lamp(0xffc07a, 34, [10.8, 4.4, 9.6], [11, 0.4, 8.4], 0.95, 0.9);
  room.siren(-7.6, 3.9, 6.5);
  room.siren(8.5, 3.9, 6.4);

  let open = 0;
  return {
    ...room,
    frame: { look: new V3(0, 1.35, 8.35), high: 3.9, wide: 6.4, follow: 1, between: [-4.6, 11] satisfies [number, number] },
    isLit: (w: World) => w.hallLights,
    update(w: World, dt: number, red: number, lit: number) {
      moon.intensity = (0.9 + 0.8 * lit) * (1 - 0.6 * red);
      open = ease(open, w.galleryOpen ? 1 : 0, 3, dt);
      leaves.forEach((leaf, i) => (leaf.rotation.y = (i ? 1 : -1) * -open * 1.75));
      reader.material.color.set(w.galleryOpen ? 0x8df08a : 0xff4326).multiplyScalar(2.6);
      shutters.forEach((move, i) => move(w.shut[i + 2]!, dt));
    },
  } satisfies RoomSet;
}

// ---------------------------------------------------------------- inside the vault

export function createVault(kit: Kit) {
  const { M, std, polished, turnGeo, coneMat } = kit,
    room = kit.room(),
    { root, put, box, cyl, flat, contact } = room,
    HIGH = 3.6;
  const plates = polished(std({ map: T.tiles("#6b7276", "#596064", [2, 2.15]), roughness: 0.4, metalness: 0.3, envMapIntensity: 1 }));
  flat(4, 4.3, plates, -10, 0, 3.85).renderOrder = 0.5;
  flat(1.6, 1.5, M.marble, -7.3, 0.002, 3.4);
  flat(50, 50, M.slab, -10, -0.03, 3.8).receiveShadow = false;

  // ---- two walls of deposit boxes
  const wall = std({ color: 0x3b4247, metalness: 0.6, roughness: 0.5 }),
    front = std({ color: 0x7d868c, metalness: 0.9, roughness: 0.42, envMapIntensity: 3 });
  box(4.4, HIGH, 0.35, wall, -10.2, HIGH / 2, 1.525);
  box(0.35, HIGH, 4.6, wall, -12.175, HIGH / 2, 3.85);
  box(4.7, 0.1, 0.5, M.cap, -10.2, HIGH + 0.05, 1.5);
  box(0.5, 0.1, 4.6, M.cap, -12.2, HIGH + 0.05, 3.9);
  for (let row = 0; row < 8; row++) {
    for (let i = 0; i < 9; i++) {
      const y = 0.32 + row * 0.41;
      box(0.39, 0.36, 0.06, front, -11.72 + i * 0.43, y, 1.72, 0.015);
      cyl(0.025, 0.025, 0.05, M.brass, -11.6 + i * 0.43, y, 1.76, Math.PI / 2, 0, 10);
      if (i < 9) {
        box(0.06, 0.36, 0.42, front, -11.98, y, 2.02 + i * 0.46, 0.015);
        cyl(0.025, 0.025, 0.05, M.brass, -11.94, y, 2.14 + i * 0.46, 0, Math.PI / 2, 10);
      }
    }
  }

  // ---- shelves of treasure in the west
  for (const y of [0.12, 0.72, 1.32]) {
    box(0.56, 0.05, 4.2, M.steel, -11.6, y, 3.85, 0.01);
    for (let i = 0; i < 8; i++) {
      const z = 2.05 + i * 0.52,
        k = (i * 7 + Math.round(y * 5)) % 5;
      if (k === 0) box(0.3, 0.26, 0.36, M.velvet, -11.55, y + 0.16, z, 0.02);
      if (k === 1)
        for (let b = 0; b < 5; b++)
          box(
            0.3,
            0.075,
            0.12,
            M.gold,
            -11.55,
            y + 0.065 + Math.floor(b / 3) * 0.08,
            z - 0.13 + (b % 3) * 0.13 + (b > 2 ? 0.06 : 0),
            0.015,
          );
      if (k === 2)
        put(
          turnGeo([
            [0, 0],
            [0.07, 0],
            [0.13, 0.12],
            [0.11, 0.24],
            [0.05, 0.3],
            [0.07, 0.36],
          ]),
          M.glaze,
          -11.55,
          y + 0.03,
          z,
        );
      if (k === 3)
        put(
          turnGeo([
            [0, 0],
            [0.09, 0],
            [0.03, 0.05],
            [0.03, 0.13],
            [0.11, 0.2],
            [0.12, 0.32],
          ]),
          M.gold,
          -11.55,
          y + 0.03,
          z,
        );
      if (k === 4) box(0.34, 0.16, 0.4, M.wood, -11.55, y + 0.11, z, 0.01);
    }
  }
  for (const z of [1.8, 5.92]) box(0.5, 1.6, 0.05, M.steel, -11.6, 0.8, z);

  // ---- the pedestal
  put(
    turnGeo([
      [0, 0],
      [0.42, 0],
      [0.42, 0.1],
      [0.3, 0.17],
      [0.27, 0.72],
      [0.38, 0.82],
      [0.38, 0.92],
      [0, 0.92],
    ]),
    M.marble,
    -10.3,
    0,
    3.6,
  );
  put(
    turnGeo([
      [0, 0.09],
      [0.2, 0.08],
      [0.3, 0.03],
      [0.29, 0],
      [0, 0],
    ]),
    M.velvet,
    -10.3,
    0.92,
    3.6,
  );
  contact(-10.3, 3.6, 1.1, 1.1);
  const bird = lark(M);
  bird.position.set(-10.3, 1.0, 3.6);
  bird.scale.setScalar(1.15);
  root.add(bird);

  // ---- the round way out in the east, cut away like the walls towards the viewer
  box(0.3, 0.26, 1.1, M.cap, -8, 0.1, 2.25, 0.02);
  box(0.3, 0.26, 1.7, M.cap, -8, 0.1, 5.1, 0.02);
  box(4.3, 0.26, 0.3, M.cap, -10, 0.1, 6.1, 0.02);
  for (const z of [2.48, 4.32]) {
    box(0.42, 0.95, 0.24, M.steel, -8, 0.47, z, 0.03);
    box(0.48, 0.07, 0.3, M.brass, -8, 0.97, z, 0.02);
  }
  room.finish();
  const shutter = room.shutter(-8, 3.4, 1.7, false);

  room.hit("lark", 1, 2, 1, -10.3, 1, 3.6);
  room.hit("walk:-6.9,3.4", 0.9, 1, 1.5, -7.35, 0.5, 3.4);
  room.hit("shutter-0", 0.3, 0.95, 1.7, -8, 0.5, 3.4);
  room.lamp(0xffd08a, 34, [-10.1, 3.5, 3.9], [-10.3, 0.9, 3.6], 0.42, 0.7, 1024);
  room.lamp(0xffb866, 20, [-9.2, 3.3, 4.8], [-11.7, 0.8, 3.8], 0.8, 1);
  room.spot(0x9fc4ff, 75, [-8.4, 3.4, 5.6], [-10.8, 0.6, 2.8], 0.9, 1);
  room.siren(-11.7, 3.3, 5.7);
  const shaft = room.cone(0.3, 3, coneMat(0xffd08a, 0.055, 3.4, 1.2));
  shaft.position.set(-10.2, 3.5, 3.75);

  return {
    ...room,
    frame: { look: new V3(-10, 0.95, 3.75), high: 2.75, wide: 3.6, follow: 0.12 },
    isLit: () => true,
    update(w: World, dt: number, _: number, lit: number) {
      bird.visible = !w.escape;
      bird.rotation.y = 1.1 + w.time * 0.3;
      shaft.visible = lit > 0.05;
      shaft.material.uniforms.t!.value = w.time;
      shutter(w.shut[0]!, dt);
    },
  } satisfies RoomSet;
}
