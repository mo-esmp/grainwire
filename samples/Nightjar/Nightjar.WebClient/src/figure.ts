// A jointed figure built from simple solids, posed by code. Also used, in marble, for the statue.
import * as THREE from "three";
import { solid } from "./kit";

type Material = THREE.MeshStandardMaterial;

const lathe = (pts: [number, number][], n = 20) =>
  new THREE.LatheGeometry(
    pts.map((p) => new THREE.Vector2(...p)),
    n,
  );
const mesh = <M extends THREE.Material>(geo: THREE.BufferGeometry, mat: M, parent: THREE.Object3D, x = 0, y = 0, z = 0) => {
  const m = new THREE.Mesh(geo, mat);
  m.position.set(x, y, z);
  m.castShadow = m.receiveShadow = true;
  parent.add(m);
  return m;
};
const joint = (parent: THREE.Object3D, x: number, y: number, z = 0) => {
  const g = new THREE.Group();
  g.position.set(x, y, z);
  parent.add(g);
  return g;
};

/** What a figure wears. What is left out it goes without. */
export interface Clothes {
  top: Material;
  legs: Material;
  skin: Material;
  shoe: Material;
  hair?: Material;
  belt?: Material;
  /** How far a coat reaches below the belt. */
  coat?: number;
  cap?: Material;
  pack?: Material;
  collar?: Material;
}

export type Figure = ReturnType<typeof figure>;

export function figure({ top, legs, skin, hair, shoe, belt, coat = 0, cap, pack, collar }: Clothes) {
  const root = new THREE.Group(),
    hips = joint(root, 0, 0.93);
  const torso = joint(hips, 0, 0.02);
  const chest = mesh(
    lathe([
      [0, 0],
      [0.155, 0],
      [0.16, 0.1],
      [0.15, 0.2],
      [0.185, 0.36],
      [0.2, 0.46],
      [0.165, 0.54],
      [0.07, 0.585],
      [0, 0.59],
    ]),
    top,
    torso,
  );
  chest.scale.z = 0.68;
  if (belt) mesh(new THREE.CylinderGeometry(0.166, 0.166, 0.05, 20), belt, torso, 0, 0.04).scale.z = 0.72;
  if (coat) {
    const skirt = mesh(
      lathe(
        [
          [0.158, 0.08],
          [0.18, -0.1],
          [0.2 + coat * 0.06, -0.3],
          [0.21 + coat * 0.1, -0.3 - coat * 0.22],
        ],
        26,
      ),
      top,
      torso,
    );
    skirt.scale.z = 0.8;
    skirt.material.side = THREE.DoubleSide;
  }
  if (collar) {
    const c = mesh(
      lathe(
        [
          [0.075, 0.53],
          [0.12, 0.56],
          [0.115, 0.65],
          [0.09, 0.66],
        ],
        18,
      ),
      collar,
      torso,
    );
    c.scale.z = 0.85;
  }
  const head = joint(torso, 0, 0.6);
  mesh(new THREE.CylinderGeometry(0.052, 0.06, 0.12, 12), skin, head, 0, 0.02);
  const skull = mesh(new THREE.SphereGeometry(0.112, 22, 18), skin, head, 0, 0.17, 0.01);
  skull.scale.set(0.88, 1.16, 1);
  mesh(new THREE.ConeGeometry(0.018, 0.05, 8), skin, head, 0, 0.155, 0.122).rotation.x = -1.2;
  if (hair) {
    const h = mesh(new THREE.SphereGeometry(0.122, 22, 14, 0, 6.3, 0, 1.75), hair, head, 0, 0.19, -0.012);
    h.scale.set(0.94, 1.12, 1.02);
    h.rotation.x = -0.42;
    mesh(new THREE.SphereGeometry(0.05, 12, 10), hair, head, 0, 0.2, -0.14);
  }
  if (cap) {
    mesh(
      lathe(
        [
          [0.118, 0],
          [0.12, 0.05],
          [0.165, 0.1],
          [0.15, 0.125],
          [0, 0.14],
        ],
        22,
      ),
      cap,
      head,
      0,
      0.215,
      -0.01,
    );
    const v = mesh(new THREE.CylinderGeometry(0.12, 0.12, 0.014, 20, 1, false, -1.15, 2.3), shoe, head, 0, 0.222, 0.035);
    v.rotation.x = 0.28;
    v.scale.z = 1.15;
  }
  if (pack) {
    const p = mesh(new THREE.CapsuleGeometry(0.115, 0.2, 6, 14), pack, torso, 0, 0.3, -0.17);
    p.scale.set(1.15, 1, 0.62);
  }

  const limb = (
    parent: THREE.Object3D,
    x: number,
    y: number,
    r1: number,
    l1: number,
    r2: number,
    l2: number,
    m1: Material,
    m2: Material,
    end: (joint: THREE.Object3D) => void,
  ) => {
    const a = joint(parent, x, y),
      b = joint(a, 0, -l1);
    mesh(new THREE.CapsuleGeometry(r1, l1 - r1, 5, 12), m1, a, 0, -l1 / 2);
    mesh(new THREE.CapsuleGeometry(r2, l2 - r2, 5, 12), m2, b, 0, -l2 / 2);
    const c = joint(b, 0, -l2);
    end(c);
    return { a, b, c };
  };
  const foot = (c: THREE.Object3D) => {
    const f = mesh(new THREE.CapsuleGeometry(0.047, 0.15, 5, 10), shoe, c, 0, -0.03, 0.05);
    f.rotation.x = Math.PI / 2;
    f.scale.y = 1;
  };
  const hand = (c: THREE.Object3D) => void mesh(new THREE.SphereGeometry(0.045, 10, 8), skin, c, 0, -0.03);
  const legL = limb(hips, 0.085, -0.02, 0.078, 0.43, 0.058, 0.42, legs, legs, foot),
    legR = limb(hips, -0.085, -0.02, 0.078, 0.43, 0.058, 0.42, legs, legs, foot);
  const armL = limb(torso, 0.215, 0.48, 0.055, 0.29, 0.045, 0.26, top, top, hand),
    armR = limb(torso, -0.215, 0.48, 0.055, 0.29, 0.045, 0.26, top, top, hand);

  const ease = { crouch: 0, move: 0 };
  let phase = 0;
  return {
    root,
    torso,
    armR,
    /** Moves the figure on by `dt` seconds: `speed` 1 is a walk, `crouch` 1 is a sneak. */
    pose(dt: number, speed: number, crouch: number, { aim = 0, work = 0, look = 0 } = {}) {
      const k = 1 - Math.exp(-dt * 7);
      ease.crouch += (crouch - ease.crouch) * k;
      ease.move += (Math.min(1, speed) - ease.move) * k;
      phase += dt * speed * (4.6 - ease.crouch * 0.4);
      const c = ease.crouch,
        m = ease.move;
      for (const [leg, s] of [
        [legL, 0],
        [legR, Math.PI],
      ] as const) {
        const sw = Math.sin(phase + s) * 0.58 * m,
          bend = Math.max(0, Math.cos(phase + s)) * 0.85 * m;
        leg.a.rotation.x = -1.36 * c - sw - c * (s ? 0.22 : -0.1) * (1 - m);
        leg.b.rotation.x = 2.2 * c + bend * (1 - c * 0.4) + (1 - m) * c * (s ? 0.3 : 0);
        leg.c.rotation.x = -0.84 * c - bend * 0.3;
      }
      hips.position.y = 0.93 - c * 0.46 + Math.abs(Math.cos(phase)) * 0.028 * m;
      torso.rotation.x = 0.74 * c + 0.05 * m;
      torso.rotation.y = Math.sin(phase) * 0.1 * m;
      head.rotation.x = -0.6 * c;
      head.rotation.y = look;
      const as = Math.sin(phase) * 0.5 * m;
      armL.a.rotation.set(as - 0.5 * c, 0, 0.1);
      armL.b.rotation.x = -0.35 - 0.7 * c;
      armR.a.rotation.set(-as - 0.5 * c, 0, -0.1);
      armR.b.rotation.x = -0.35 - 0.7 * c;
      if (aim) {
        armR.a.rotation.set(-1.02, 0, -0.06);
        armR.b.rotation.x = -0.42;
      }
      if (work) {
        const w = Math.sin(performance.now() / 190) * 0.1;
        armL.a.rotation.set(-1.35 + w, 0, -0.12);
        armR.a.rotation.set(-1.25 - w, 0, 0.12);
        armL.b.rotation.x = armR.b.rotation.x = -0.5;
      }
    },
  };
}

// A headless winged statue in the classical manner.
export function wingedStatue(mat: THREE.Material) {
  const g = new THREE.Group();
  const body = lathe(
    [
      [0, 0],
      [0.46, 0],
      [0.42, 0.12],
      [0.33, 0.5],
      [0.25, 0.95],
      [0.2, 1.18],
      [0.17, 1.3],
      [0.2, 1.46],
      [0.24, 1.62],
      [0.2, 1.74],
      [0.08, 1.8],
      [0.07, 1.86],
      [0, 1.87],
    ],
    72,
  );
  const p = body.attributes.position!;
  for (let i = 0; i < p.count; i++) {
    const x = p.getX(i),
      y = p.getY(i),
      z = p.getZ(i),
      a = Math.atan2(z, x),
      low = Math.max(0, 1 - y / 1.4);
    const f = 1 + (Math.sin(a * 13 + y * 2.6) * 0.1 + Math.sin(a * 7 - y * 4) * 0.09) * low + Math.sin(a * 17 + y * 5) * 0.02;
    const sweep = low * low * 0.34;
    p.setXYZ(i, x * f, y, z * f * 0.82 - sweep + (z < 0 ? -low * 0.14 : 0));
  }
  body.computeVertexNormals();
  mesh(body, mat, g);
  const fwd = mesh(new THREE.CapsuleGeometry(0.12, 0.72, 6, 14), mat, g, 0.1, 0.56, 0.17);
  fwd.rotation.x = -0.24;
  for (const s of [-1, 1]) {
    const bust = mesh(new THREE.SphereGeometry(0.092, 14, 12), mat, g, s * 0.085, 1.56, 0.125);
    bust.scale.z = 0.8;
    const arm = mesh(new THREE.CapsuleGeometry(0.062, 0.2, 5, 10), mat, g, s * 0.27, 1.6, -0.02);
    arm.rotation.z = s * 0.75;
    const wing = joint(g, s * 0.13, 1.52, -0.14);
    wing.rotation.set(-0.35, s * -0.62, 0);
    for (let row = 0; row < 3; row++)
      for (let i = 0; i < 9 - row; i++) {
        const L = (1.22 - row * 0.3) * (1 - i * 0.055),
          feather = mesh(new THREE.SphereGeometry(0.5, 10, 8), mat, wing);
        feather.scale.set(0.15 - row * 0.015, L, 0.045);
        const rot = s * -(0.28 + i * 0.165 + row * 0.06);
        feather.rotation.z = rot;
        feather.rotation.y = s * 0.2;
        feather.position.set(-Math.sin(rot) * L * 0.46 + s * i * 0.012, Math.cos(rot) * L * 0.46 - i * 0.028, row * 0.034 - i * 0.008);
      }
  }
  return solid(g);
}
