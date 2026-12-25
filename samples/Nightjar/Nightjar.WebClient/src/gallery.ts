// The gallery with its paintings, the camera and the vault's round door, and the corridor behind it.
import * as THREE from "three";
import { RoundedBoxGeometry } from "three/addons/geometries/RoundedBoxGeometry.js";
import { wingedStatue } from "./figure";
import { Camera } from "./heist";
import type { World } from "./heist";
import { aimAt, ease, PHOS, TALL } from "./kit";
import type { Kit, Put, RoomSet } from "./kit";
import type { PictureView } from "./nightjar.contract";
import { rng } from "./random";
import * as T from "./textures";

const V3 = THREE.Vector3;

export function createGallery(kit: Kit) {
  const { M, std, turnGeo, polished, coneMat } = kit,
    room = kit.room(),
    { root, put, box, cyl, flat, contact, fx } = room,
    oak = T.herringbone();

  // The floor is drawn last, so hidden parts of it cost nothing.
  const wooden = polished(std({ map: oak.map, roughnessMap: oak.rough, roughness: 1, envMapIntensity: 0.6 }));
  flat(16, 12, wooden, 0, 0, 0).renderOrder = 0.5;
  flat(70, 70, M.slab, 0, -0.03, 0).receiveShadow = false;
  flat(3.2, 8, M.concrete, -9.7, 0.002, -2.2);
  flat(4.2, 3.8, M.concrete, -10.1, 0.002, 3.55);
  flat(2, 1.4, M.marble, 0, 0.002, 6.7);
  flat(7.6, 5, std({ map: T.rug(), roughness: 0.95 }), 0.4, 0.012, 0);
  const shadeEdge = new THREE.MeshBasicMaterial({ map: T.softEdge(), transparent: true, depthWrite: false });
  flat(16, 1, shadeEdge, 0, 0.018, -5.5);
  flat(12, 1, shadeEdge, -7.5, 0.018, 0).rotation.z = Math.PI / 2;

  // ---- walls
  const WX = [-4.6, 0.4, 5.4],
    arch = (sh: THREE.Shape, x: number, y: number, w: number, h: number) => {
      const p = new THREE.Path(),
        r = w / 2;
      p.moveTo(x - r, y);
      p.lineTo(x - r, y + h - r);
      p.absarc(x, y + h - r, r, Math.PI, 0, true);
      p.lineTo(x + r, y);
      p.lineTo(x - r, y);
      sh.holes.push(p);
    };
  const wallN = new THREE.Shape();
  wallN.moveTo(-8, 0);
  wallN.lineTo(8, 0);
  wallN.lineTo(8, TALL);
  wallN.lineTo(-8, TALL);
  WX.forEach((x) => arch(wallN, x, 1.3, 2.2, 3));
  put(new THREE.ExtrudeGeometry(wallN, { depth: 0.35, bevelEnabled: false, curveSegments: 24 }), M.paper, 0, 0, -6.35);
  const wallW = new THREE.Shape();
  wallW.moveTo(-6, 0);
  wallW.lineTo(6.35, 0);
  wallW.lineTo(6.35, TALL);
  wallW.lineTo(-6, TALL);
  const door = new THREE.Path();
  door.moveTo(2.8, 0.001);
  door.lineTo(2.8, 2.7);
  door.lineTo(4.4, 2.7);
  door.lineTo(4.4, 0.001);
  door.lineTo(2.8, 0.001);
  wallW.holes.push(door);
  const hole = new THREE.Path();
  hole.absarc(-3.4, 1.72, 1.32, 0, Math.PI * 2, true);
  wallW.holes.push(hole);
  put(new THREE.ExtrudeGeometry(wallW, { depth: 0.35, bevelEnabled: false, curveSegments: 40 }), M.paper, -8.35, 0, 0, 0, Math.PI / 2);
  box(16.7, 0.1, 0.5, M.cap, 0, TALL + 0.05, -6.17);
  box(0.5, 0.1, 12.4, M.cap, -8.17, TALL + 0.05, -0.1);
  box(16.2, 0.16, 0.16, M.gold, 0, TALL - 0.42, -5.93, 0.03);
  box(0.16, 0.16, 12, M.gold, -7.93, TALL - 0.42, 0, 0.03);
  box(16.2, 0.3, 0.2, M.plaster, 0, TALL - 0.16, -5.9, 0.04);
  box(0.2, 0.3, 12, M.plaster, -7.9, TALL - 0.16, 0, 0.04);
  const wains = (from: number, to: number, alongX: boolean) => {
    const L = to - from,
      c = (from + to) / 2,
      n = Math.max(1, Math.round(L / 1.05)),
      w = L / n,
      at = (l: number, h: number, d: number, mat: THREE.Material, u: number, y: number, off: number, r = 0) =>
        alongX ? box(l, h, d, mat, u, y, -6 + off, r) : box(d, h, l, mat, -8 + off, y, u, r);
    at(L, 1.16, 0.05, M.panel, c, 0.58, 0.025);
    at(L, 0.2, 0.1, M.trim, c, 0.1, 0.05, 0.02);
    at(L, 0.09, 0.13, M.trim, c, 1.17, 0.06, 0.03);
    for (let i = 0; i < n; i++) {
      at(w * 0.78, 0.66, 0.05, M.trim, from + w * (i + 0.5), 0.67, 0.06, 0.02);
      at(w * 0.62, 0.5, 0.05, M.panel, from + w * (i + 0.5), 0.67, 0.08, 0.02);
    }
  };
  wains(-8, 8, true);
  wains(-6, -4.52, false);
  wains(-2.68, 1.85, false);
  wains(4.95, 6, false);
  // window frames, bars, sills and drapes
  const ringGeo = (r: number, t: number, a = Math.PI) => new THREE.TorusGeometry(r, t, 8, 30, a);
  for (const x of WX) {
    put(ringGeo(1.1, 0.075), M.plaster, x, 3.2, -5.97);
    for (const s of [-1, 1]) box(0.15, 1.95, 0.13, M.plaster, x + s * 1.1, 2.25, -5.97, 0.02);
    box(2.6, 0.1, 0.34, M.plaster, x, 1.27, -5.88, 0.02);
    for (const dx of [-0.37, 0.37]) box(0.05, 2.85, 0.06, M.dark, x + dx, 2.68, -6.2);
    for (const y of [1.95, 2.6, 3.2]) box(2.2, 0.05, 0.06, M.dark, x, y, -6.2);
    put(ringGeo(0.55, 0.025), M.dark, x, 3.2, -6.2);
    box(3.1, 0.07, 0.07, M.brass, x, 4.18, -5.72);
    for (const s of [-1, 1]) put(new THREE.SphereGeometry(0.075, 12, 10), M.brass, x + s * 1.58, 4.18, -5.72);
    for (const s of [-1, 1]) {
      const g = new THREE.PlaneGeometry(0.62, 3.9, 36, 14),
        p = g.attributes.position!;
      for (let i = 0; i < p.count; i++) {
        const u = p.getX(i) / 0.62 + 0.5,
          v = p.getY(i) / 3.9 + 0.5,
          tie = Math.exp(-((v - 0.42) ** 2) / 0.012) * 0.42;
        p.setX(i, (u - 0.5) * 0.62 * (1 - tie) + s * tie * 0.16);
        p.setZ(i, Math.sin(u * 34 + v * 1.5) * 0.055 * (1 - tie * 0.6));
      }
      g.computeVertexNormals();
      put(g, M.drape, x + s * 1.36, 2.22, -5.74);
      cyl(0.17, 0.17, 0.06, M.gold, x + s * 1.42, 1.9, -5.74, 0, 0, 14);
    }
  }
  const sky = new THREE.ShaderMaterial({
    uniforms: { t: { value: 0 } },
    vertexShader: "varying vec2 u; void main(){ u = uv; gl_Position = projectionMatrix * modelViewMatrix * vec4(position,1.); }",
    fragmentShader: `varying vec2 u; uniform float t;
    float h(vec2 p){ return fract(sin(dot(p, vec2(41.3,289.1))) * 43758.5); }
    void main(){ vec2 p = u * vec2(150., 9.); float c = floor(p.x), s = h(vec2(c, 1.)); float d = fract(p.y * .5 + t * (.5 + s) + s * 9.);
      float rain = smoothstep(.72, 1., d) * step(.55, s) * smoothstep(.5, .1, abs(fract(p.x) - .5));
      vec3 col = mix(vec3(.030,.070,.150), vec3(.10,.19,.36), smoothstep(-.1, .9, u.y)); col += vec3(.42,.55,.75) * exp(-length((u - vec2(.32,.86)) * vec2(3.2,1.)) * 3.); gl_FragColor = vec4(col * 1.15 + rain * .16, 1.); }`,
  });
  const pane = new THREE.Mesh(new THREE.PlaneGeometry(16, 3.4), sky);
  pane.position.set(0, 2.9, -6.34);
  root.add(pane);
  const shutters = WX.map((x) => {
    const g = new THREE.Group();
    for (let i = 0; i < 15; i++) {
      const m = new THREE.Mesh(new RoundedBoxGeometry(2.3, 0.21, 0.06, 1, 0.02), M.steel);
      m.position.y = i * 0.215 - 0.02;
      m.castShadow = m.receiveShadow = true;
      g.add(m);
    }
    g.position.set(x, 4.8, -6.27);
    root.add(g);
    return g;
  });

  // west wall: service door, paintings, vault
  for (const z of [-4.48, -2.72]) box(0.2, 2.86, 0.17, M.trim, -7.95, 1.43, z, 0.03);
  box(0.2, 0.2, 1.95, M.trim, -7.95, 2.8, -3.6, 0.03);
  const leaf = new THREE.Group();
  {
    const a = new THREE.Mesh(new RoundedBoxGeometry(0.07, 2.68, 1.58, 2, 0.015), M.trim);
    a.position.set(0, 1.34, 0.79);
    leaf.add(a);
    for (const y of [0.75, 1.95])
      for (const s of [-1, 1]) {
        const b = new THREE.Mesh(new RoundedBoxGeometry(0.03, 0.85, 1.1, 1, 0.01), M.panel);
        b.position.set(s * 0.035, y, 0.79);
        leaf.add(b);
      }
    const k = new THREE.Mesh(new THREE.SphereGeometry(0.055, 12, 10), M.brass);
    k.position.set(0.09, 1.2, 1.42);
    leaf.add(k);
  }
  leaf.traverse((o) => void (o.castShadow = o.receiveShadow = true));
  leaf.position.set(-8.2, 0, -4.39);
  root.add(leaf);
  const led = new THREE.Mesh(new RoundedBoxGeometry(0.06, 0.2, 0.12, 1, 0.02), new THREE.MeshBasicMaterial());
  led.position.set(-7.93, 1.55, -2.48);
  root.add(led);
  const glowMat = new THREE.MeshBasicMaterial({
    map: (() => {
      const c = document.createElement("canvas");
      c.width = c.height = 128;
      const g = c.getContext("2d")!,
        a = g.createRadialGradient(64, 8, 4, 64, 20, 84);
      a.addColorStop(0, "#ffc878");
      a.addColorStop(0.4, "#6b4720");
      a.addColorStop(1, "#000");
      g.fillStyle = a;
      g.fillRect(0, 0, 128, 128);
      const t = new THREE.CanvasTexture(c);
      t.colorSpace = THREE.SRGBColorSpace;
      return t;
    })(),
    blending: THREE.AdditiveBlending,
    transparent: true,
    depthWrite: false,
  });
  const pictures: {
    mat: THREE.MeshStandardMaterial;
    halo: THREE.Mesh<THREE.PlaneGeometry, THREE.MeshBasicMaterial>;
    size: [number, number];
  }[] = [];
  const hang = (w: number, h: number, x: number, y: number, z: number, ry: number) => {
    const g = new THREE.Group(),
      mat = std({ roughness: 0.5, emissive: 0xffffff, emissiveIntensity: 0.5 });
    const canvas = new THREE.Mesh(new THREE.PlaneGeometry(w, h), mat);
    canvas.position.z = 0.05;
    g.add(canvas);
    for (const [bw, bh, bx, by] of [
      [w + 0.3, 0.15, 0, h / 2 + 0.06],
      [w + 0.3, 0.15, 0, -h / 2 - 0.06],
      [0.15, h + 0.1, w / 2 + 0.06, 0],
      [0.15, h + 0.1, -w / 2 - 0.06, 0],
    ] as const) {
      const a = new THREE.Mesh(new RoundedBoxGeometry(bw, bh, 0.13, 3, 0.045), M.gold);
      a.position.set(bx, by, 0.07);
      a.castShadow = true;
      g.add(a);
      const b = new THREE.Mesh(new RoundedBoxGeometry(bw * (bw > bh ? 0.9 : 0.4), bh * (bw > bh ? 0.4 : 0.92), 0.16, 2, 0.02), M.brass);
      b.position.set(bx, by, 0.07);
      g.add(b);
    }
    const lamp = new THREE.Mesh(new THREE.CapsuleGeometry(0.035, w * 0.45, 4, 10), M.brass);
    lamp.rotation.z = Math.PI / 2;
    lamp.position.set(0, h / 2 + 0.3, 0.28);
    g.add(lamp);
    const tube = new THREE.Mesh(new THREE.BoxGeometry(w * 0.42, 0.02, 0.04), M.lampOn);
    tube.position.set(0, h / 2 + 0.262, 0.28);
    g.add(tube);
    const halo = new THREE.Mesh(new THREE.PlaneGeometry(w + 1.3, h + 1.2), glowMat);
    halo.position.set(0, 0.08, 0.02);
    g.add(halo);
    g.position.set(x, y, z);
    g.rotation.y = ry;
    root.add(g);
    pictures.push({ mat, halo, size: [Math.round(w * 340), Math.round(h * 340)] });
  };
  hang(1.75, 1.25, -7.96, 2.5, -1.55, Math.PI / 2);
  hang(1.0, 1.32, -7.96, 2.5, 0.75, Math.PI / 2);
  hang(1.15, 0.95, -2.1, 3.25, -5.96, 0);
  hang(1.15, 0.95, 2.9, 3.25, -5.96, 0);

  // the vault
  put(new THREE.TorusGeometry(1.42, 0.15, 14, 60), M.steel, -7.95, 1.72, 3.4, 0, Math.PI / 2);
  put(new THREE.TorusGeometry(1.62, 0.07, 10, 60), M.dark, -7.96, 1.72, 3.4, 0, Math.PI / 2);
  for (let i = 0; i < 16; i++) {
    const a = (i / 16) * Math.PI * 2;
    cyl(0.05, 0.05, 0.1, M.brass, -7.86, 1.72 + Math.sin(a) * 1.42, 3.4 + Math.cos(a) * 1.42, 0, Math.PI / 2, 8);
  }
  const vault = new THREE.Group(),
    vd = new THREE.Group();
  vault.position.set(-7.86, 1.72, 2.02);
  root.add(vault);
  vault.add(vd);
  vd.position.z = 1.38;
  const vm = (geo: THREE.BufferGeometry, mat: THREE.Material, x: number, y: number, z: number, rx = 0, ry = 0, rz = 0) => {
    const m = new THREE.Mesh(geo, mat);
    m.position.set(x, y, z);
    m.rotation.set(rx, ry, rz);
    m.castShadow = m.receiveShadow = true;
    vd.add(m);
    return m;
  };
  vm(new THREE.CylinderGeometry(1.29, 1.22, 0.4, 64), M.steel, 0, 0, 0, 0, 0, -Math.PI / 2);
  vm(new THREE.CylinderGeometry(1.02, 1.02, 0.05, 64), M.dark, 0.22, 0, 0, 0, 0, -Math.PI / 2);
  vm(new THREE.TorusGeometry(1.03, 0.045, 10, 60), M.brass, 0.24, 0, 0, 0, Math.PI / 2);
  for (let i = 0; i < 12; i++) {
    const a = (i / 12) * Math.PI * 2;
    vm(new THREE.CapsuleGeometry(0.055, 0.24, 4, 10), M.steel, 0.27, Math.sin(a) * 0.74, Math.cos(a) * 0.74, a + Math.PI / 2);
    vm(new THREE.CylinderGeometry(0.06, 0.06, 0.22, 12), M.brass, -0.05, Math.sin(a) * 1.3, Math.cos(a) * 1.3, a + Math.PI / 2).visible =
      i % 2 === 0;
  }
  vm(new THREE.TorusGeometry(0.95, 0.05, 10, 60), M.brass, -0.21, 0, 0, 0, Math.PI / 2);
  vm(new THREE.CylinderGeometry(0.62, 0.62, 0.06, 48), M.steel, -0.21, 0, 0, 0, 0, Math.PI / 2);
  vm(new THREE.TorusGeometry(0.3, 0.04, 10, 40), M.brass, -0.25, 0, 0, 0, Math.PI / 2);
  for (let i = 0; i < 6; i++) {
    const a = (i / 6) * Math.PI * 2;
    vm(new THREE.CylinderGeometry(0.05, 0.05, 0.5, 12), M.steel, -0.24, Math.sin(a) * 0.88, Math.cos(a) * 0.88, Math.PI / 2 - a);
  }
  const wheel = new THREE.Group();
  wheel.position.x = 0.5;
  vd.add(wheel);
  {
    const add = (geo: THREE.BufferGeometry, mat: THREE.Material, rx = 0, ry = 0, rz = 0) => {
      const m = new THREE.Mesh(geo, mat);
      m.rotation.set(rx, ry, rz);
      m.castShadow = true;
      wheel.add(m);
      return m;
    };
    add(new THREE.TorusGeometry(0.4, 0.035, 10, 40), M.brass, 0, Math.PI / 2);
    for (let i = 0; i < 3; i++) add(new THREE.CylinderGeometry(0.024, 0.024, 0.94, 10), M.brass, (i * Math.PI) / 3);
    add(new THREE.CylinderGeometry(0.11, 0.11, 0.12, 24), M.steel, 0, 0, Math.PI / 2);
    add(new THREE.CylinderGeometry(0.05, 0.05, 0.5, 14), M.steel, 0, 0, Math.PI / 2).position.x = -0.2;
  }
  // inside the vault
  for (const z of [1.75, 5.45]) box(3.6, 4, 0.1, M.concrete, -10.2, 2, z);
  box(0.1, 4, 3.8, M.concrete, -12, 2, 3.6);
  for (const y of [0.6, 1.25, 1.9, 2.55]) {
    box(0.55, 0.05, 3.4, M.steel, -11.6, y, 3.6);
    for (let i = 0; i < 7; i++)
      box(
        0.34,
        0.16 + ((i * 7) % 4) * 0.07,
        0.3,
        i % 3 ? M.gold : M.velvet,
        -11.55,
        y + 0.14 + ((i * 7) % 4) * 0.035,
        2.2 + i * 0.47,
        0.015,
      );
  }
  for (let i = 0; i < 26; i++) {
    const r = Math.floor(i / 6),
      n = i % 6;
    box(0.3, 0.13, 0.2, M.gold, -11 + n * 0.34 + (r % 2) * 0.15, 0.07 + r * 0.135, 2.05 + (i % 3) * 0.04, 0.02);
  }
  for (let i = 0; i < 9; i++)
    box(0.3, 0.13, 0.2, M.gold, -8.75 + (i % 3) * 0.02, 0.07 + Math.floor(i / 3) * 0.135, 1.95 + (i % 3) * 0.24, 0.02, 1.571);
  // lock plate
  const plate = new THREE.Mesh(new RoundedBoxGeometry(0.1, 0.52, 0.34, 2, 0.03), M.dark);
  plate.position.set(-7.93, 1.5, 5.32);
  root.add(plate);
  const plateGlow = new THREE.Mesh(
    new THREE.PlaneGeometry(0.24, 0.4),
    new THREE.MeshBasicMaterial({ color: new THREE.Color(PHOS).multiplyScalar(1.5) }),
  );
  plateGlow.position.set(-7.87, 1.5, 5.32);
  plateGlow.rotation.y = Math.PI / 2;
  root.add(plateGlow);

  // ---- corridor, seen only by camera three
  box(0.2, TALL, 8, M.concrete, -11.2, TALL / 2, -2.2);
  box(3, TALL, 0.2, M.concrete, -9.7, TALL / 2, -6.2);
  box(3, TALL, 0.2, M.concrete, -9.7, TALL / 2, 1.7);
  box(0.12, 0.8, 7.6, M.ink, -11.06, 0.4, -2.2);
  for (const z of [-4.6, -0.4]) {
    box(0.12, 0.3, 0.3, M.brass, -11.04, 2.5, z, 0.03);
    box(0.1, 0.22, 0.22, M.lampOn, -10.96, 2.5, z, 0.05);
  }
  box(0.5, 1.9, 1.1, M.steel, -10.8, 0.95, -1.9, 0.02);
  box(0.02, 1.7, 0.5, M.dark, -10.54, 0.95, -2.16);
  box(0.02, 1.7, 0.5, M.dark, -10.54, 0.95, -1.62);
  box(0.45, 0.5, 0.6, M.wood, -10.8, 0.25, 0.7, 0.02);
  box(4.2, TALL, 0.05, M.void, -10.45, TALL / 2, 5.54);
  box(0.05, TALL, 13, M.void, -12.6, TALL / 2, -0.4);
  box(5.2, 0.1, 13, M.void, -10.95, TALL + 0.06, -0.4);
  box(60, 0.1, 40, M.void, 10, TALL + 0.02, -26.42);
  box(30, 0.1, 13, M.void, -28.5, TALL + 0.02, 0);

  // ---- things on the floor
  box(2.1, 0.22, 2.1, M.marble, 0.4, 0.11, 0, 0.03);
  box(1.62, 0.82, 1.62, M.marble, 0.4, 0.62, 0, 0.02);
  box(1.84, 0.12, 1.84, M.marble, 0.4, 1.08, 0, 0.03);
  box(0.62, 0.15, 0.03, M.brass, 0.4, 0.66, 0.815, 0.005);
  const statue = wingedStatue(M.statue);
  statue.position.set(0.4, 1.14, 0.05);
  statue.scale.setScalar(1.12);
  statue.rotation.y = 0.62;
  root.add(statue);
  contact(0.4, 0, 2.5, 2.5);
  const posts: [number, number][] = [
      [-1.05, 1.2],
      [1.85, 1.2],
      [1.85, -1.2],
      [-1.05, -1.2],
    ],
    post = turnGeo(
      [
        [0, 0],
        [0.15, 0],
        [0.15, 0.03],
        [0.05, 0.06],
        [0.024, 0.1],
        [0.024, 0.86],
        [0.045, 0.88],
        [0.05, 0.93],
        [0.03, 0.97],
        [0, 0.99],
      ],
      16,
    );
  posts.forEach(([x, z], i) => {
    put(post, M.brass, x, 0, z);
    contact(x, z, 0.34, 0.34);
    const [a, b] = posts[(i + 1) % 4]!,
      mid = new V3((x + a) / 2, 0.42, (z + b) / 2);
    put(new THREE.TubeGeometry(new THREE.QuadraticBezierCurve3(new V3(x, 0.88, z), mid, new V3(a, 0.88, b)), 22, 0.028, 8), M.velvet);
  });
  const glass = new THREE.MeshPhysicalMaterial({
    color: 0xcfe4ea,
    roughness: 0.03,
    metalness: 0,
    transparent: true,
    opacity: 0.13,
    envMapIntensity: 7,
    depthWrite: false,
  });
  const glow = [];
  const showcase = (x: number, z: number, ry: number, fill: (put: Put) => void) => {
    const g = new THREE.Group();
    g.position.set(x, 0, z);
    g.rotation.y = ry;
    root.add(g);
    const c = Math.cos(ry),
      s = Math.sin(ry),
      at = (geo: THREE.BufferGeometry, mat: THREE.Material, a: number, y: number, b: number, rx = 0, r2 = 0, rz = 0) =>
        put(geo, mat, x + a * c + b * s, y, z - a * s + b * c, rx, ry + r2, rz);
    at(new RoundedBoxGeometry(1.8, 0.8, 1.05, 2, 0.02), M.trim, 0, 0.44, 0);
    at(new RoundedBoxGeometry(1.86, 0.08, 1.11, 2, 0.02), M.brass, 0, 0.87, 0);
    at(new THREE.BoxGeometry(1.7, 0.03, 0.96), M.velvet, 0, 0.92, 0);
    at(new RoundedBoxGeometry(1.6, 0.08, 0.9, 1, 0.01), M.panel, 0, 0.04, 0);
    for (const a of [-1, 1]) for (const b of [-1, 1]) at(new THREE.BoxGeometry(0.03, 0.86, 0.03), M.brass, a * 0.86, 1.34, b * 0.48);
    for (const b of [-1, 1]) at(new THREE.BoxGeometry(1.75, 0.03, 0.03), M.brass, 0, 1.77, b * 0.48);
    for (const a of [-1, 1]) at(new THREE.BoxGeometry(0.03, 0.03, 0.99), M.brass, a * 0.86, 1.77, 0);
    const b = new THREE.Mesh(new THREE.BoxGeometry(1.72, 0.86, 0.96), glass);
    b.position.y = 1.34;
    g.add(b);
    const strip = new THREE.Mesh(new THREE.BoxGeometry(1.6, 0.02, 0.03), M.lampOn);
    strip.position.set(0, 1.745, -0.43);
    g.add(strip);
    glow.push(strip);
    contact(x, z, ry ? 1.5 : 2.2, ry ? 2.2 : 1.5);
    fill(at);
  };
  showcase(-4.3, 0.7, 0, (at) => {
    at(
      turnGeo([
        [0, 0],
        [0.1, 0],
        [0.09, 0.03],
        [0.17, 0.16],
        [0.2, 0.3],
        [0.14, 0.42],
        [0.07, 0.48],
        [0.075, 0.56],
        [0.11, 0.6],
      ]),
      M.glaze,
      -0.5,
      0.93,
      0,
    );
    at(
      turnGeo([
        [0, 0],
        [0.09, 0],
        [0.13, 0.1],
        [0.13, 0.2],
        [0.05, 0.29],
        [0.08, 0.34],
      ]),
      M.gold,
      0.02,
      0.93,
      0.05,
    );
    at(new THREE.TorusGeometry(0.17, 0.018, 8, 30), M.gold, 0.52, 1.17, 0, 0, 0.5);
    at(new THREE.TorusGeometry(0.13, 0.014, 8, 30), M.brass, 0.52, 1.17, 0, 1.1);
    at(new THREE.SphereGeometry(0.05, 12, 10), M.glaze, 0.52, 1.17, 0);
    at(new THREE.CylinderGeometry(0.02, 0.08, 0.1, 12), M.gold, 0.52, 0.98, 0);
  });
  showcase(5, 0.2, Math.PI / 2, (at) => {
    at(new THREE.CylinderGeometry(0.17, 0.15, 0.13, 24, 1, true), M.gold, 0, 1.12, 0);
    for (let i = 0; i < 8; i++) {
      const a = (i / 8) * 6.283;
      at(new THREE.ConeGeometry(0.04, 0.13, 6), M.gold, Math.cos(a) * 0.165, 1.24, Math.sin(a) * 0.165);
      at(new THREE.SphereGeometry(0.022, 8, 6), M.velvet, Math.cos(a) * 0.165, 1.32, Math.sin(a) * 0.165);
    }
    at(
      turnGeo([
        [0, 0],
        [0.2, 0],
        [0.16, 0.1],
        [0, 0.12],
      ]),
      M.ink,
      0,
      0.94,
      0,
    );
    at(new THREE.BoxGeometry(0.05, 0.02, 0.6), M.steel, -0.5, 0.96, 0, 0, 0.3);
    at(new THREE.BoxGeometry(0.2, 0.03, 0.04), M.gold, -0.43, 0.96, 0.2, 0, 0.3);
    at(
      turnGeo([
        [0, 0],
        [0.08, 0],
        [0.03, 0.05],
        [0.03, 0.16],
        [0.1, 0.24],
        [0.11, 0.34],
        [0.09, 0.34],
      ]),
      M.steel,
      0.52,
      0.93,
      0,
    );
  });
  for (const [x, k] of [
    [-2.1, 0],
    [2.9, 1],
  ] as const) {
    put(
      turnGeo(
        [
          [0, 0],
          [0.3, 0],
          [0.3, 0.1],
          [0.22, 0.16],
          [0.2, 0.3],
          [0.18, 1.1],
          [0.24, 1.2],
          [0.3, 1.24],
          [0.3, 1.34],
          [0, 1.34],
        ],
        24,
      ),
      M.marble,
      x,
      0,
      -5.3,
    );
    put(
      turnGeo([
        [0, 0],
        [0.12, 0],
        [0.07, 0.06],
        [0.07, 0.13],
        [0.2, 0.2],
        [0.26, 0.32],
        [0.2, 0.43],
        [0.075, 0.48],
        [0.065, 0.58],
        [0, 0.6],
      ]),
      M.statue,
      x,
      1.34,
      -5.3,
      0,
      0,
      0,
      [1.1, 1, 0.72],
    );
    put(new THREE.SphereGeometry(0.135, 22, 18), M.statue, x, 2.07, -5.28, 0, 0, 0, [0.86, 1.15, 1]);
    put(new THREE.SphereGeometry(0.145, 18, 12, 0, 6.3, 0, 1.7), M.statue, x, 2.09, -5.3, -0.4, 0, 0, [0.92, 1.15, 1.04]);
    put(new THREE.ConeGeometry(0.024, 0.07, 8), M.statue, x, 2.05, -5.145, -1.2);
    if (k) put(new THREE.SphereGeometry(0.1, 14, 10), M.statue, x, 1.95, -5.2, 0, 0, 0, [0.8, 1, 0.8]);
    contact(x, -5.3, 0.75, 0.75);
  }
  const crate = (x: number, y: number, z: number, w: number, h: number, d: number, ry: number) => {
    const rim = M.batten;
    box(w * 0.96, h * 0.96, d * 0.96, M.wood, x, y + h / 2, z, 0, ry);
    const c = Math.cos(ry),
      s = Math.sin(ry);
    for (const a of [-1, 1])
      for (const b of [-1, 1]) {
        box(
          0.09,
          h,
          0.09,
          rim,
          x + a * (w / 2 - 0.03) * c + b * (d / 2 - 0.03) * s,
          y + h / 2,
          z - a * (w / 2 - 0.03) * s + b * (d / 2 - 0.03) * c,
          0.01,
          ry,
        );
      }
    for (const yy of [0.05, h - 0.05]) {
      for (const b of [-1, 1]) box(w, 0.09, 0.05, rim, x + ((b * d) / 2) * s, y + yy, z + ((b * d) / 2) * c, 0.01, ry);
      for (const a of [-1, 1]) box(0.05, 0.09, d, rim, x + ((a * w) / 2) * c, y + yy, z - ((a * w) / 2) * s, 0.01, ry);
    }
  };
  crate(5.9, 0, 4.5, 1.5, 1.05, 1.05, 0.08);
  crate(6.95, 0, 3.1, 0.85, 0.85, 0.85, -0.25);
  crate(5.75, 1.05, 4.5, 0.8, 0.5, 0.7, 0.4);
  contact(5.9, 4.5, 2, 1.6);
  contact(6.95, 3.1, 1.3, 1.3);
  box(2.4, 0.16, 0.68, M.velvet, -1.5, 0.5, 4.5, 0.07);
  box(2.44, 0.07, 0.72, M.trim, -1.5, 0.4, 4.5, 0.02);
  for (const a of [-1, 1]) for (const b of [-1, 1]) cyl(0.035, 0.022, 0.38, M.brass, -1.5 + a * 1.08, 0.19, 4.5 + b * 0.26);
  contact(-1.5, 4.5, 2.6, 1);
  // cut-away walls towards the viewer, with the door to the hall
  for (const s of [-1, 1]) {
    box(7.1, 0.26, 0.3, M.cap, s * 4.6, 0.1, 6.17, 0.02);
    box(0.22, 0.95, 0.42, M.trim, s * 1.08, 0.47, 6.17, 0.03);
    box(0.28, 0.06, 0.48, M.gold, s * 1.08, 0.97, 6.17, 0.02);
  }
  box(0.3, 0.26, 12.3, M.cap, 8.17, 0.1, 0, 0.02);
  const shutter = room.shutter(0, 6.17, 2, true);

  // ---- security camera one
  const camHead = new THREE.Group();
  {
    const a = (geo: THREE.BufferGeometry, mat: THREE.Material, x: number, y: number, z: number, rx = 0) => {
      const m = new THREE.Mesh(geo, mat);
      m.position.set(x, y, z);
      m.rotation.x = rx;
      m.castShadow = true;
      camHead.add(m);
      return m;
    };
    a(new RoundedBoxGeometry(0.2, 0.19, 0.46, 2, 0.03), M.plaster, 0, 0, 0.05);
    a(new RoundedBoxGeometry(0.26, 0.03, 0.56, 1, 0.01), M.steel, 0, 0.12, 0.08);
    a(new THREE.CylinderGeometry(0.075, 0.075, 0.1, 20), M.dark, 0, 0, 0.31, Math.PI / 2);
  }
  camHead.position.set(Camera.x, Camera.y, Camera.z);
  root.add(camHead);
  const camLed = new THREE.Mesh(new THREE.CircleGeometry(0.055, 20), new THREE.MeshBasicMaterial());
  camLed.position.set(0, 0, 0.365);
  camHead.add(camLed);
  cyl(0.03, 0.03, 0.55, M.steel, -7.62, 4.1, -5.68, 0.6, 0.6);

  room.finish();
  // An unseen roof and outer walls, so moonlight comes in only through the windows.
  const blind = new THREE.MeshBasicMaterial({ colorWrite: false, depthWrite: false, side: THREE.DoubleSide });
  for (const [w, h, d, x, y, z] of [
    [36, 0.1, 30, 2, TALL + 0.2, 8.6],
    [14, TALL, 0.2, 15, TALL / 2, -6.2],
    [6, TALL, 0.2, -11, TALL / 2, -6.3],
  ] as const) {
    const m = new THREE.Mesh(new THREE.BoxGeometry(w, h, d), blind);
    m.position.set(x, y, z);
    m.castShadow = true;
    root.add(m);
  }

  // ---- what can be clicked
  room.hit("picture-0", 0.5, 1.8, 2.3, -7.8, 2.4, -1.55);
  room.hit("picture-1", 0.5, 1.9, 1.5, -7.8, 2.4, 0.75);
  room.hit("picture-2", 1.6, 1.5, 0.5, -2.1, 3.2, -5.8);
  room.hit("picture-3", 1.6, 1.5, 0.5, 2.9, 3.2, -5.8);
  room.hit("lock", 0.7, 3, 3, -7.9, 1.72, 3.4);
  room.hit("walk:0,6.9", 2, 0.9, 0.9, 0, 0.4, 6.75);
  room.hit("shutter-1", 2, 0.95, 0.3, 0, 0.5, 6.17);

  // ---- light
  const moon = new THREE.DirectionalLight(0x9dbdff, 5.2);
  moon.position.set(-5.2, 8.1, -15.4);
  moon.castShadow = true;
  moon.shadow.mapSize.set(2048, 2048);
  Object.assign(moon.shadow.camera, { left: -12, right: 12, top: 9, bottom: -9, near: 1, far: 36 });
  moon.shadow.bias = -0.0006;
  moon.shadow.normalBias = 0.02;
  moon.shadow.radius = 2.5;
  root.add(moon, moon.target);
  room.lamp(0xffb866, 62, [3.1, 4.6, 3.1], [0.4, 1.5, 0], 0.46, 0.8, 1024);
  room.lamp(0xffb765, 34, [-6.5, 3.9, -0.4], [-7.6, 1.5, -0.4], 1.05, 1);
  room.lamp(0xffcf94, 12, [-4.3, 3, 0.9], [-4.3, 0, 0.7], 0.75, 1);
  room.lamp(0xffcf94, 12, [5, 3, 0.2], [5, 0, 0.2], 0.75, 1);
  const beamLight = room.spot(PHOS, 60, [Camera.x, Camera.y, Camera.z], [0, 0, 0], Camera.angle, 0.12);
  const gold = room.spot(0xffb347, 0, [-10.6, 2.5, 3.4], [-5, 0.2, 3.4], 0.5, 0.6);
  const hoard = new THREE.PointLight(0xffb654, 0, 3.3, 1.3);
  hoard.position.set(-9.5, 2.9, 3);
  root.add(hoard);
  const corridor = new THREE.PointLight(0xffc98a, 11, 5, 1.4);
  corridor.position.set(-10.6, 2.9, -2);
  root.add(corridor);
  room.siren(-7.5, 3.7, 1.9, 512);
  room.siren(7.4, 4.2, -5.4);

  // ---- visible light: the camera's beam, moonbeams, dust
  const beam = room.cone(Camera.angle, 10, coneMat(PHOS, 0.05, 12, 0.8));
  const shaftMat = new THREE.ShaderMaterial({
    transparent: true,
    depthWrite: false,
    side: THREE.DoubleSide,
    blending: THREE.AdditiveBlending,
    uniforms: { p: { value: 1 }, t: { value: 0 } },
    vertexShader:
      "varying vec2 u; varying vec3 w; void main(){ u = uv; w = (modelMatrix * vec4(position,1.)).xyz; gl_Position = projectionMatrix * modelViewMatrix * vec4(position,1.); }",
    fragmentShader:
      "varying vec2 u; varying vec3 w; uniform float p, t; void main(){ float a = smoothstep(0.,.18,u.x) * smoothstep(1.,.82,u.x) * smoothstep(0.,.6,u.y) * (.7 + .3 * sin(w.x * 3. + t * .3) * sin(w.y * 2. - t * .2)); gl_FragColor = vec4(vec3(.32,.5,.95) * a * p * .05, 1.); }",
  });
  const md = moon.position.clone().normalize().negate();
  for (const x of WX)
    for (let i = 0; i < 6; i++) {
      const o = -1 + i * 0.4,
        g = new THREE.BufferGeometry(),
        a = new V3(x - 1.05, 1.5 + (o + 1) * 1.2, -6),
        b = new V3(x + 1.05, a.y, -6),
        t = a.y / -md.y,
        a2 = a.clone().addScaledVector(md, t),
        b2 = b.clone().addScaledVector(md, t);
      g.setAttribute("position", new THREE.Float32BufferAttribute([...a2, ...b2, ...b, ...a2, ...b, ...a], 3));
      g.setAttribute("uv", new THREE.Float32BufferAttribute([0, 0, 1, 0, 1, 1, 0, 0, 1, 1, 0, 1], 2));
      fx(new THREE.Mesh(g, shaftMat));
    }
  const dust = (() => {
    const n = 420,
      r = rng(9),
      p = new Float32Array(n * 3);
    for (let i = 0; i < n; i++) p.set([r() * 16 - 8, r() * 4.4, r() * 12 - 6], i * 3);
    const g = new THREE.BufferGeometry();
    g.setAttribute("position", new THREE.BufferAttribute(p, 3));
    return fx(
      new THREE.Points(
        g,
        new THREE.PointsMaterial({
          color: 0xbfd0ea,
          size: 0.028,
          transparent: true,
          opacity: 0.4,
          depthWrite: false,
          blending: THREE.AdditiveBlending,
        }),
      ),
    );
  })();

  let shut = 0,
    swing = 0,
    ajar = 0;
  const to = new V3();

  function update(w: World, dt: number, _: number, lit: number): void {
    const t = w.time,
      close = w.alarm || w.escape,
      atDoor = w.guards.some((guard) => Math.hypot(guard.x + 8, guard.z + 3.6) < 2) && !w.locked;
    swing = ease(swing, w.vaultOpen ? 1 : 0, 1.3, dt);
    shut = close ? Math.min(1, shut + dt * 0.8) : ease(shut, 0, 3, dt);
    ajar = ease(ajar, atDoor ? 1 : 0, 4, dt);
    to.set(...w.camera.aim);
    const live = !w.looped && !close;
    camHead.lookAt(to);
    aimAt(beam, camHead.position, to);
    beam.visible = live;
    beam.material.uniforms.t!.value = t;
    beamLight.target.position.copy(to);
    beamLight.intensity = live ? 60 : 0;
    camLed.material.color.set(w.looped ? 0x3a3f3a : close ? 0xff3b20 : PHOS).multiplyScalar(w.looped ? 1 : 3);
    // A light that is off still costs time in every pixel, so it is switched out of the scene.
    gold.visible = hoard.visible = swing > 0.01;
    gold.intensity = 190 * swing;
    hoard.intensity = 11 * swing;
    for (const p of pictures) {
      p.mat.emissiveIntensity = 0.02 + 0.48 * lit;
      p.halo.material.opacity = lit * 0.55;
    }
    shaftMat.uniforms.p!.value = 1 - shut;
    shaftMat.uniforms.t!.value = sky.uniforms.t!.value = t;
    shutters.forEach((s, i) => (s.position.y = 4.45 - 3.2 * Math.max(0, Math.min(1, shut * 1.4 - i * 0.2))));
    shutters.forEach((s) => (s.visible = shut > 0.01));
    shutter(w.shut[1]!, dt);
    vault.rotation.y = swing * 1.9;
    wheel.rotation.x = swing * 5 + (w.agent.work && !w.vaultOpen ? Math.sin(t * 2) * 0.5 : 0);
    plateGlow.material.color.set(w.vaultOpen ? 0xffc45a : PHOS).multiplyScalar(1.2 + Math.sin(t * 3) * 0.3);
    leaf.rotation.y = -ajar * 1.75;
    led.material.color.set(w.locked ? 0xff4326 : PHOS).multiplyScalar(2.6);
    dust.rotation.y = Math.sin(t * 0.05) * 0.06;
    dust.position.y = Math.sin(t * 0.13) * 0.15;
  }

  /** Paints the four canvases: as they hang tonight, or dark for a browser that is not told. */
  function repaint(views: readonly PictureView[] | undefined): void {
    pictures.forEach(({ mat, size }, i) => {
      mat.map?.dispose();
      mat.map = mat.emissiveMap = T.painting(views?.[i], ...size);
      mat.needsUpdate = true;
    });
  }

  const frame = { look: new V3(-0.75, 1.1, -0.1), high: 6.9, wide: 10.3, follow: 0.1 };
  return { ...room, frame, isLit: (w: World) => w.lights, update, repaint, camHead } satisfies RoomSet & Record<string, unknown>;
}
