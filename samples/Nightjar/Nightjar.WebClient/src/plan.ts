// The hacker's floor model: the whole storey as a lit 3D maquette, rendered once per size and tinted like an old green tube.
import * as THREE from "three";
import { wingedStatue } from "./figure";

/** A room of the storey: its name, its corners, and 1 for the gallery or 2 for the vault. */
type Room = [name: string, x0: number, z0: number, x1: number, z1: number, kind?: 1 | 2];
/** A gap in a wall: its middle, its width, and 1 for a window, which has a wall below it. */
type Gap = [middle: number, width: number, low?: 1];
type Wall = [alongZ: 0 | 1, at: number, from: number, to: number, gaps: Gap[]];

export const ROOMS: Room[] = [
  ["Gallery", -8, -6, 8, 6, 1],
  ["Corridor", -11.2, -6, -8, 1.7],
  ["Vault", -12, 1.7, -8, 6, 2],
  ["Archive", -17.6, -6, -11.2, 0],
  ["Workshop", -17.6, 0, -12, 6],
  ["Main hall", -8, 6, 8, 11.4],
  ["Guard room", -17.6, 6, -8, 11.4],
  ["Stairs", 8, -6, 13.8, 0.6],
  ["Cloakroom", 8, 0.6, 13.8, 6],
  ["Lobby", 8, 6, 13.8, 11.4],
];
// Walls run along x (v = 0) or z (v = 1): fixed coordinate, from, to, gaps [centre, width].
const WALLS: Wall[] = [
  [
    0,
    -6,
    -17.6,
    13.8,
    [
      [-4.6, 2.2, 1],
      [0.4, 2.2, 1],
      [5.4, 2.2, 1],
    ],
  ],
  [0, 11.4, -17.6, 13.8, [[11, 2]]],
  [1, -17.6, -6, 11.4, []],
  [1, 13.8, -6, 11.4, []],
  [
    1,
    -8,
    -6,
    11.4,
    [
      [-3.6, 1.6],
      [3.4, 2.3],
      [9, 1.6],
    ],
  ],
  [
    1,
    8,
    -6,
    11.4,
    [
      [-0.9, 1.6],
      [9, 2],
    ],
  ],
  [
    0,
    6,
    -17.6,
    13.8,
    [
      [-13.6, 1.3],
      [0, 2.6],
      [11, 1.6],
    ],
  ],
  [1, -11.2, -6, 1.7, [[-3, 1.3]]],
  [0, 1.7, -12, -8, []],
  [1, -12, 0, 6, []],
  [0, 0, -17.6, -11.2, [[-14.6, 1.3]]],
  [0, 0.6, 8, 13.8, []],
];
const HIGH = 1.7;

/** The model on the hacker's map. */
export interface Plan {
  canvas: HTMLCanvasElement;
  /** The pixel over a place on the floor, or at a height above it. */
  at: (x: number, z: number, y?: number) => [x: number, y: number];
}

let model: { scene: THREE.Scene; cam: THREE.PerspectiveCamera } | undefined;
function build() {
  const scene = new THREE.Scene();
  const cam = new THREE.PerspectiveCamera(17, 1, 5, 500);
  const mat = (c: number) => new THREE.MeshLambertMaterial({ color: new THREE.Color(c, c, c) }),
    wall = mat(0.62),
    solid = mat(0.42),
    pale = mat(0.95),
    line = new THREE.LineBasicMaterial({ color: 0xffffff, transparent: true, opacity: 0.55 }),
    bright = new THREE.LineBasicMaterial({ color: new THREE.Color(2.4, 2.4, 2.4) });
  const add = (g: THREE.BufferGeometry, m: THREE.Material, x: number, y: number, z: number, ry = 0, l: THREE.Material | null = line) => {
    const o = new THREE.Mesh(g, m);
    o.position.set(x, y, z);
    o.rotation.y = ry;
    o.castShadow = o.receiveShadow = true;
    scene.add(o);
    if (l) {
      const e = new THREE.LineSegments(new THREE.EdgesGeometry(g, 25), l);
      e.position.copy(o.position);
      e.rotation.copy(o.rotation);
      scene.add(e);
    }
    return o;
  };
  const box = (
    w: number,
    h: number,
    d: number,
    x: number,
    z: number,
    y = 0,
    m: THREE.Material = solid,
    ry = 0,
    l?: THREE.Material | null,
  ) => add(new THREE.BoxGeometry(w, h, d), m, x, y + h / 2, z, ry, l);
  for (const [, x0, z0, x1, z1, k] of ROOMS) {
    const f = new THREE.Mesh(new THREE.PlaneGeometry(x1 - x0, z1 - z0), mat(k === 1 ? 0.2 : k === 2 ? 0.26 : 0.085));
    f.rotation.x = -Math.PI / 2;
    f.position.set((x0 + x1) / 2, 0, (z0 + z1) / 2);
    f.receiveShadow = true;
    scene.add(f);
  }
  for (const [v, at, from, to, gaps] of WALLS) {
    const put = (a: number, b: number, h: number) =>
      v ? box(0.34, h, b - a, at, (a + b) / 2, 0, wall, 0, bright) : box(b - a, h, 0.34, (a + b) / 2, at, 0, wall, 0, bright);
    let p = from - 0.17;
    for (const [c, w, low] of [...gaps].sort((a, b) => a[0] - b[0])) {
      put(p, c - w / 2, HIGH);
      if (low) put(c - w / 2, c + w / 2, 0.55);
      p = c + w / 2;
    }
    put(p, to + 0.17, HIGH);
  }
  // gallery
  for (const s of [
    [7.6, 5],
    [6.6, 4],
    [3.4, 2.2],
  ] as const) {
    const e = new THREE.LineLoop(
      new THREE.BufferGeometry().setFromPoints(
        (
          [
            [-1, -1],
            [1, -1],
            [1, 1],
            [-1, 1],
          ] as const
        ).map(([a, b]) => new THREE.Vector3(0.4 + (a * s[0]) / 2, 0.02, (b * s[1]) / 2)),
      ),
      line,
    );
    scene.add(e);
  }
  box(2.1, 0.22, 2.1, 0.4, 0);
  box(1.7, 0.9, 1.7, 0.4, 0, 0.22);
  const st = wingedStatue(pale);
  st.position.set(0.4, 1.12, 0);
  st.rotation.y = 0.5;
  st.scale.setScalar(1.1);
  scene.add(st);
  for (const [x, z, r] of [
    [-4.3, 0.7, 0],
    [5, 0.2, 1.571],
  ] as const) {
    box(1.8, 0.85, 1.05, x, z, 0, solid, r);
    box(1.7, 0.8, 0.95, x, z, 0.87, mat(0.3), r);
  }
  for (const x of [-2.1, 2.9]) {
    add(new THREE.CylinderGeometry(0.24, 0.3, 1.35, 16), solid, x, 0.67, -5.3, 0, null);
    add(new THREE.SphereGeometry(0.26, 14, 12), pale, x, 1.75, -5.3, 0, null);
  }
  box(2.4, 0.5, 0.7, -1.5, 4.5);
  box(1.5, 1.05, 1.05, 5.9, 4.5, 0, solid, 0.08);
  box(0.8, 0.5, 0.7, 5.75, 4.5, 1.05, solid, 0.4);
  box(0.85, 0.85, 0.85, 6.95, 3.1, 0, solid, -0.25);
  // the other rooms
  for (const z of [-4.9, -3.4, -1.9]) {
    box(5, 1.5, 0.5, -14.6, z);
    for (let i = 0; i < 9; i++) box(0.42, 0.22 + ((i * 5) % 4) * 0.1, 0.4, -16.8 + i * 0.55, z, 1.5, i % 3 ? solid : pale, 0, null);
  }
  box(0.5, 1.6, 1.1, -10.8, -1.9);
  for (const y of [0, 0.55, 1.1]) box(0.55, 0.45, 3.6, -11.6, 3.8, y);
  add(new THREE.CylinderGeometry(0.2, 0.32, 1, 18), pale, -9.8, 0.5, 3.4, 0, null);
  add(new THREE.SphereGeometry(0.24, 14, 12), pale, -9.8, 1.2, 3.4, 0, null);
  box(2.6, 0.8, 1.3, -14.8, 3);
  box(0.6, 1.4, 4, -17, 3);
  box(0.7, 0.5, 0.5, -14.3, 3, 0.8, pale, 0.5);
  box(0.5, 0.3, 0.8, -15.4, 3, 0.8, solid, 0.2);
  add(new THREE.CylinderGeometry(0.5, 0.5, 0.5, 20), solid, -13, 0.25, 4.9);
  box(2.6, 0.75, 1.1, -15.3, 8.4);
  box(0.9, 0.6, 0.2, -15.8, 8.3, 0.75, pale);
  box(0.9, 0.6, 0.2, -14.7, 8.3, 0.75, pale);
  box(2.6, 1.5, 0.6, -10.4, 10.8);
  add(new THREE.CylinderGeometry(0.32, 0.32, 0.5, 16), solid, -15.2, 0.25, 9.6);
  for (const x of [-5.4, 5.4])
    for (const z of [7.4, 10]) {
      add(new THREE.CylinderGeometry(0.42, 0.5, 0.25, 20), solid, x, 0.12, z, 0, null);
      add(new THREE.CylinderGeometry(0.33, 0.33, 1.9, 20), wall, x, 1, z, 0, null);
    }
  box(1.2, 0.9, 1.2, 2.6, 10.3);
  box(2.6, 0.5, 0.8, -2, 10.4);
  for (let i = 0; i < 9; i++) box(0.5, 0.19 * (i + 1), 2.6, 9.2 + i * 0.5, -4.3);
  box(1.4, 0.8, 0.7, 11.6, -0.7);
  for (let i = 0; i < 3; i++) {
    box(3.6, 0.08, 0.08, 11.2, 2 + i * 1.2, 1.5, solid);
    for (let k = 0; k < 9; k++) box(0.12, 1, 0.5, 9.6 + k * 0.4, 2 + i * 1.2, 0.5, k % 4 ? solid : pale, 0, null);
  }
  box(2.8, 1, 0.8, 11, 8.2);
  box(0.7, 0.4, 0.5, 11.6, 8.2, 1, pale);
  const sun = new THREE.DirectionalLight(0xffffff, 3.2);
  sun.position.set(-16, 22, -14);
  sun.castShadow = true;
  sun.shadow.mapSize.set(4096, 4096);
  Object.assign(sun.shadow.camera, { left: -22, right: 22, top: 18, bottom: -18, near: 1, far: 70 });
  sun.shadow.bias = -0.001;
  sun.shadow.normalBias = 0.03;
  sun.shadow.radius = 3;
  sun.shadow.autoUpdate = true;
  scene.add(sun, new THREE.HemisphereLight(0xffffff, 0x555555, 0.75));
  return { scene, cam };
}

const v = new THREE.Vector3();

/** Draws the model once, for a map of this size. */
export function drawPlan(gl: THREE.WebGLRenderer, w: number, h: number): Plan {
  const { scene, cam } = (model ??= build());
  cam.aspect = w / h;
  const target = new THREE.Vector3(-1.9, 0, 2.9),
    dir = new THREE.Vector3(0.0, 1.75, 1).normalize(),
    half = Math.tan((cam.fov * Math.PI) / 360);
  const d = Math.max(17.6 / (half * cam.aspect), 9.3 / half);
  cam.position.copy(target).addScaledVector(dir, d);
  cam.lookAt(target);
  cam.updateProjectionMatrix();
  cam.updateMatrixWorld();
  const rt = new THREE.WebGLRenderTarget(w, h, { samples: 4 }),
    px = new Uint8Array(w * h * 4),
    clear = gl.getClearColor(new THREE.Color()).clone();
  gl.shadowMap.autoUpdate = true;
  gl.setRenderTarget(rt);
  gl.setClearColor(0);
  gl.clear();
  gl.render(scene, cam);
  gl.readRenderTargetPixels(rt, 0, 0, w, h, px);
  gl.setRenderTarget(null);
  gl.setClearColor(clear);
  rt.dispose();
  const c = document.createElement("canvas");
  c.width = w;
  c.height = h;
  const g = c.getContext("2d")!,
    im = g.createImageData(w, h),
    o = im.data;
  for (let y = 0; y < h; y++)
    for (let x = 0; x < w; x++) {
      const s = ((h - 1 - y) * w + x) * 4,
        t = (y * w + x) * 4,
        l = Math.min(1, Math.pow(px[s]! / 255, 0.95));
      o[t] = 6 + 60 * l + 150 * l * l;
      o[t + 1] = 17 + 150 * l + 82 * l * l;
      o[t + 2] = 13 + 66 * l + 94 * l * l;
      o[t + 3] = 255;
    }
  g.putImageData(im, 0, 0);
  g.globalCompositeOperation = "lighter";
  g.filter = `blur(${Math.max(2, w / 190)}px)`;
  g.globalAlpha = 0.32;
  g.drawImage(c, 0, 0);
  g.filter = "none";
  g.globalAlpha = 1;
  g.globalCompositeOperation = "source-over";
  return {
    canvas: c,
    at: (x, z, y = 0) => {
      v.set(x, y, z).project(cam);
      return [((v.x + 1) / 2) * w, ((1 - v.y) / 2) * h];
    },
  };
}
