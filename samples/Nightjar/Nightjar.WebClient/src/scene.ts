// The building in 3D: the agent's view and the security camera feeds come from this one scene.
import * as THREE from "three";
import { mergeGeometries } from "three/addons/utils/BufferGeometryUtils.js";
import { RoundedBoxGeometry } from "three/addons/geometries/RoundedBoxGeometry.js";
import { RoomEnvironment } from "three/addons/environments/RoomEnvironment.js";
import { EffectComposer } from "three/addons/postprocessing/EffectComposer.js";
import { RenderPass } from "three/addons/postprocessing/RenderPass.js";
import { UnrealBloomPass } from "three/addons/postprocessing/UnrealBloomPass.js";
import { OutputPass } from "three/addons/postprocessing/OutputPass.js";
import { ShaderPass } from "three/addons/postprocessing/ShaderPass.js";
import * as T from "./textures";
import { figure, wingedStatue } from "./figure";
import { Camera } from "./heist";
import type { World } from "./heist";
import type { Pose } from "./motion";

const TALL = 4.8,
  PHOS = 0xb9f29a,
  V3 = THREE.Vector3;

type Point = [x: number, y: number, z: number];
type Put = (geo: THREE.BufferGeometry, mat: THREE.Material, x: number, y: number, z: number, rx?: number, ry?: number, rz?: number) => void;

export type Gallery = ReturnType<typeof createScene>;

/** Builds the gallery on a canvas. It throws where there is no WebGL. */
export function createScene(canvas: HTMLCanvasElement) {
  const gl = new THREE.WebGLRenderer({ canvas, antialias: false, powerPreference: "high-performance" });
  gl.shadowMap.enabled = true;
  gl.shadowMap.type = THREE.PCFShadowMap;
  gl.toneMapping = THREE.ACESFilmicToneMapping;
  gl.toneMappingExposure = 1.15;
  const scene = new THREE.Scene();
  scene.background = new THREE.Color(0x05080c);
  const fog = new THREE.Fog(0x05080c, 44, 62);
  scene.fog = fog;
  const pm = new THREE.PMREMGenerator(gl);
  scene.environment = pm.fromScene(new RoomEnvironment(), 0.04).texture;
  scene.environmentIntensity = 0.1;

  // ---- materials
  const std = (o: THREE.MeshStandardMaterialParameters) => new THREE.MeshStandardMaterial(o),
    oak = T.herringbone(),
    stone = T.marble();
  const M = {
    paper: std({ map: T.damask(), roughness: 0.82 }),
    panel: std({ color: 0x2b1a10, roughness: 0.42 }),
    trim: std({ color: 0x3a2415, roughness: 0.36 }),
    plaster: std({ color: 0xb7ad98, roughness: 0.9 }),
    cap: std({ color: 0x3b3a36, roughness: 1, emissive: 0x15171a }),
    void: new THREE.MeshBasicMaterial({ color: 0x05080c }),
    gold: std({ color: 0xc8963e, metalness: 1, roughness: 0.3, envMapIntensity: 5 }),
    brass: std({ color: 0xb58a45, metalness: 1, roughness: 0.36, envMapIntensity: 3 }),
    steel: std({ color: 0x8d959b, metalness: 1, roughness: 0.34, envMapIntensity: 4 }),
    dark: std({ color: 0x1a1c1f, metalness: 0.7, roughness: 0.45, envMapIntensity: 3 }),
    marble: std({ map: stone, roughness: 0.42 }),
    statue: std({ map: stone, roughness: 0.5 }),
    wood: std({ map: T.wood(), roughness: 0.7 }),
    velvet: std({ color: 0x7c1a24, roughness: 0.75 }),
    drape: std({ color: 0x651019, roughness: 0.85, side: THREE.DoubleSide }),
    batten: std({ color: 0x8a6238, roughness: 0.75 }),
    ink: std({ color: 0x0e2230, roughness: 0.4 }),
    glaze: std({ color: 0x2b6f86, roughness: 0.16, envMapIntensity: 4 }),
    concrete: std({ color: 0x5d615f, roughness: 0.9 }),
    slab: new THREE.MeshBasicMaterial({ color: 0x070a0d }),
    lampOn: new THREE.MeshBasicMaterial({ color: new THREE.Color(5, 3.4, 1.7) }),
  };
  // Static pieces are collected per material and merged, so the whole room costs a few dozen draw calls.
  const bins = new Map<THREE.Material, THREE.BufferGeometry[]>(),
    m4 = new THREE.Matrix4(),
    q = new THREE.Quaternion(),
    e = new THREE.Euler();
  const put = (geo: THREE.BufferGeometry, mat: THREE.Material, x = 0, y = 0, z = 0, rx = 0, ry = 0, rz = 0, s: Point = [1, 1, 1]) => {
    const g = geo.index ? geo.toNonIndexed() : geo.clone();
    g.applyMatrix4(m4.compose(new V3(x, y, z), q.setFromEuler(e.set(rx, ry, rz)), new V3(...s)));
    for (const k of Object.keys(g.attributes)) if (!["position", "normal", "uv"].includes(k)) g.deleteAttribute(k);
    const bin = bins.get(mat);
    if (bin) bin.push(g);
    else bins.set(mat, [g]);
  };
  const box = (w: number, h: number, d: number, mat: THREE.Material, x: number, y: number, z: number, r = 0, ry = 0) =>
    put(r ? new RoundedBoxGeometry(w, h, d, 2, r) : new THREE.BoxGeometry(w, h, d), mat, x, y, z, 0, ry);
  const cyl = (a: number, b: number, h: number, mat: THREE.Material, x: number, y: number, z: number, rx = 0, rz = 0, n = 20) =>
    put(new THREE.CylinderGeometry(a, b, h, n), mat, x, y, z, rx, 0, rz);
  const turnGeo = (pts: [number, number][], n = 28) =>
    new THREE.LatheGeometry(
      pts.map((p) => new THREE.Vector2(...p)),
      n,
    );

  // ---- ground, with a real mirror pass blended by the wood's own roughness
  const ground = new THREE.Group();
  scene.add(ground);
  const mirror = {
    rt: new THREE.WebGLRenderTarget(4, 4, {
      type: THREE.HalfFloatType,
      generateMipmaps: true,
      minFilter: THREE.LinearMipmapLinearFilter,
    }),
    cam: new THREE.PerspectiveCamera(),
    mat: { value: new THREE.Matrix4() },
    on: { value: 1 },
  };
  const floorMat = std({ map: oak.map, roughnessMap: oak.rough, roughness: 1, envMapIntensity: 0.6 });
  floorMat.onBeforeCompile = (s) => {
    Object.assign(s.uniforms, { uRef: { value: mirror.rt.texture }, uMat: mirror.mat, uOn: mirror.on });
    s.vertexShader = s.vertexShader
      .replace("#include <common>", "#include <common>\nvarying vec4 vRef; uniform mat4 uMat;")
      .replace("#include <begin_vertex>", "#include <begin_vertex>\nvRef = uMat * modelMatrix * vec4(position, 1.);");
    s.fragmentShader = s.fragmentShader
      .replace("#include <common>", "#include <common>\nvarying vec4 vRef; uniform sampler2D uRef; uniform float uOn;")
      .replace(
        "#include <opaque_fragment>",
        `vec2 rp = vRef.xy / vRef.w; vec3 rc = vec3(0.);
        for (int i = 0; i < 5; i++) rc += textureLod(uRef, rp + vec2(0., float(i) - 2.) * .0045, 1. + roughnessFactor * 4.).rgb * .2;
        outgoingLight += min(rc, vec3(3.)) * uOn * (.62 - roughnessFactor * .75) * vec3(1., .86, .7);
        #include <opaque_fragment>`,
      );
  };
  const flat = (w: number, d: number, mat: THREE.Material, x: number, y: number, z: number, parent: THREE.Object3D = ground) => {
    const m = new THREE.Mesh(new THREE.PlaneGeometry(w, d), mat);
    m.rotation.x = -Math.PI / 2;
    m.position.set(x, y, z);
    m.receiveShadow = true;
    parent.add(m);
    return m;
  };
  // The floor is drawn last, so hidden parts of it cost nothing.
  flat(16, 12, floorMat, 0, 0, 0).renderOrder = 0.5;
  flat(70, 70, M.slab, 0, -0.03, 0).receiveShadow = false;
  flat(3.2, 8, M.concrete, -9.7, 0.002, -2.2);
  flat(4.2, 3.8, M.concrete, -10.1, 0.002, 3.55);
  flat(7.6, 5, std({ map: T.rug(), roughness: 0.95 }), 0.4, 0.012, 0);
  const shade = new THREE.MeshBasicMaterial({
    map: T.softDot(),
    transparent: true,
    depthWrite: false,
    polygonOffset: true,
    polygonOffsetFactor: -2,
  });
  const shadeEdge = new THREE.MeshBasicMaterial({ map: T.softEdge(), transparent: true, depthWrite: false });
  const contact = (x: number, z: number, w: number, d: number) => {
    const m = flat(w * 1.5, d * 1.5, shade, x, 0.02, z);
    m.receiveShadow = false;
    m.renderOrder = 1;
    return m;
  };
  flat(16, 1, shadeEdge, 0, 0.018, -5.5);
  const se = flat(12, 1, shadeEdge, -7.5, 0.018, 0);
  se.rotation.z = Math.PI / 2;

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
  scene.add(pane);
  const shutters = WX.map((x) => {
    const g = new THREE.Group();
    for (let i = 0; i < 15; i++) {
      const m = new THREE.Mesh(new RoundedBoxGeometry(2.3, 0.21, 0.06, 1, 0.02), M.steel);
      m.position.y = i * 0.215 - 0.02;
      m.castShadow = m.receiveShadow = true;
      g.add(m);
    }
    g.position.set(x, 4.8, -6.27);
    scene.add(g);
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
  scene.add(leaf);
  const led = new THREE.Mesh(new RoundedBoxGeometry(0.06, 0.2, 0.12, 1, 0.02), new THREE.MeshBasicMaterial());
  led.position.set(-7.93, 1.55, -2.48);
  scene.add(led);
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
  const pictures: { mat: THREE.MeshStandardMaterial; halo: THREE.Mesh<THREE.PlaneGeometry, THREE.MeshBasicMaterial> }[] = [];
  const hang = (i: number, w: number, h: number, x: number, y: number, z: number, ry: number) => {
    const g = new THREE.Group(),
      tex = T.painting(i, Math.round(w * 340), Math.round(h * 340)),
      mat = std({ map: tex, roughness: 0.5, emissiveMap: tex, emissive: 0xffffff, emissiveIntensity: 0.5 });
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
    scene.add(g);
    pictures.push({ mat, halo });
  };
  hang(0, 1.75, 1.25, -7.96, 2.5, -1.55, Math.PI / 2);
  hang(1, 1.0, 1.32, -7.96, 2.5, 0.75, Math.PI / 2);
  hang(2, 1.15, 0.95, -2.1, 3.25, -5.96, 0);
  hang(3, 1.15, 0.95, 2.9, 3.25, -5.96, 0);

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
  scene.add(vault);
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
  put(
    turnGeo([
      [0, 0],
      [0.36, 0],
      [0.36, 0.08],
      [0.24, 0.14],
      [0.22, 0.62],
      [0.32, 0.7],
      [0.32, 0.78],
      [0, 0.78],
    ]),
    M.marble,
    -8.95,
    0,
    2.75,
  );
  for (let i = 0; i < 26; i++) {
    const r = Math.floor(i / 6),
      n = i % 6;
    box(0.3, 0.13, 0.2, M.gold, -11 + n * 0.34 + (r % 2) * 0.15, 0.07 + r * 0.135, 2.05 + (i % 3) * 0.04, 0.02);
  }
  for (let i = 0; i < 9; i++)
    box(0.3, 0.13, 0.2, M.gold, -8.75 + (i % 3) * 0.02, 0.07 + Math.floor(i / 3) * 0.135, 1.95 + (i % 3) * 0.24, 0.02, 1.571);
  const bird = new THREE.Group();
  {
    const b = (geo: THREE.BufferGeometry, x: number, y: number, z: number, s: Point, rx = 0, rz = 0) => {
        const m = new THREE.Mesh(geo, M.gold);
        m.position.set(x, y, z);
        m.scale.set(...s);
        m.rotation.set(rx, 0, rz);
        bird.add(m);
      },
      o = new THREE.SphereGeometry(0.2, 20, 14);
    b(o, 0, 0.22, 0, [0.8, 0.8, 1.35], -0.35);
    b(o, 0, 0.43, 0.2, [0.5, 0.5, 0.55]);
    b(new THREE.ConeGeometry(0.035, 0.16, 8), 0, 0.43, 0.36, [1, 1, 1], Math.PI / 2);
    for (const s of [-1, 1]) b(o, s * 0.17, 0.3, -0.12, [0.2, 0.75, 1.5], -0.7, s * 0.5);
    b(o, 0, 0.1, -0.34, [0.45, 0.12, 1], -0.3);
  }
  bird.position.set(-8.95, 0.72, 2.75);
  bird.scale.setScalar(1.55);
  bird.rotation.y = 1.1;
  scene.add(bird);
  // lock plate
  const plate = new THREE.Mesh(new RoundedBoxGeometry(0.1, 0.52, 0.34, 2, 0.03), M.dark);
  plate.position.set(-7.93, 1.5, 5.32);
  scene.add(plate);
  const plateGlow = new THREE.Mesh(
    new THREE.PlaneGeometry(0.24, 0.4),
    new THREE.MeshBasicMaterial({ color: new THREE.Color(PHOS).multiplyScalar(1.5) }),
  );
  plateGlow.position.set(-7.87, 1.5, 5.32);
  plateGlow.rotation.y = Math.PI / 2;
  scene.add(plateGlow);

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
  scene.add(statue);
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
    scene.add(g);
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
  // cut-away walls towards the viewer and the dark rooms beyond
  box(16.4, 0.26, 0.3, M.cap, 0, 0.1, 6.17, 0.02);
  box(0.3, 0.26, 4.4, M.cap, 8.17, 0.1, 4.1, 0.02);
  box(0.3, 0.26, 4.4, M.cap, 8.17, 0.1, -4, 0.02);
  box(0.3, 0.26, 6, M.cap, -2.5, 0.1, 9.3, 0.02);
  box(9, 0.26, 0.3, M.cap, 12.6, 0.1, 2, 0.02);
  crate(10.6, 0, 4.4, 1.4, 1.2, 1.2, 0.2);
  crate(3.4, 0, 8.2, 1.2, 0.9, 1.2, -0.1);
  for (const [x, z] of [
    [11, -3],
    [2, 9.8],
    [-5.6, 8.6],
  ] as const) {
    cyl(0.42, 0.5, 0.3, M.plaster, x, 0.15, z);
    cyl(0.32, 0.32, 1.1, M.plaster, x, 0.75, z, 0, 0, 26);
  }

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
  scene.add(camHead);
  const camLed = new THREE.Mesh(new THREE.CircleGeometry(0.055, 20), new THREE.MeshBasicMaterial());
  camLed.position.set(0, 0, 0.365);
  camHead.add(camLed);
  cyl(0.03, 0.03, 0.55, M.steel, -7.62, 4.1, -5.68, 0.6, 0.6);

  for (const [mat, list] of bins) {
    const m = new THREE.Mesh(mergeGeometries(list), mat);
    m.castShadow = mat !== M.void && mat !== M.lampOn;
    m.receiveShadow = true;
    scene.add(m);
  }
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
    scene.add(m);
  }

  // ---- people
  const agent = figure({
    top: std({ color: 0xc98f2f, roughness: 0.7 }),
    legs: std({ color: 0x23272c, roughness: 0.8 }),
    skin: std({ color: 0xb97b56, roughness: 0.6 }),
    hair: std({ color: 0x120c0a, roughness: 0.45 }),
    shoe: std({ color: 0x101010, roughness: 0.4 }),
    belt: std({ color: 0x3a2314, roughness: 0.5 }),
    coat: -0.35,
    pack: std({ color: 0x33413a, roughness: 0.7 }),
    collar: std({ color: 0xd9a546, roughness: 0.7 }),
  });
  const guard = figure({
    top: std({ color: 0x24344f, roughness: 0.7 }),
    legs: std({ color: 0x141b29, roughness: 0.8 }),
    skin: std({ color: 0xc79273, roughness: 0.6 }),
    shoe: std({ color: 0x0b0b0d, roughness: 0.25 }),
    belt: M.dark,
    cap: std({ color: 0x1a263b, roughness: 0.6 }),
    collar: std({ color: 0xcfd3d6, roughness: 0.8 }),
  });
  // Where something hides the agent, a flat gold shape shows through, so the player never loses them.
  const ghost = new THREE.MeshBasicMaterial({
    color: new THREE.Color(1.15, 0.72, 0.2),
    transparent: true,
    opacity: 0.36,
    depthWrite: false,
    depthFunc: THREE.GreaterDepth,
    stencilWrite: true,
    stencilRef: 1,
    stencilFunc: THREE.NotEqualStencilFunc,
    stencilZPass: THREE.ReplaceStencilOp,
  });
  const bodies: THREE.Mesh[] = [];
  agent.root.traverse((o) => o instanceof THREE.Mesh && bodies.push(o));
  for (const b of bodies) {
    Object.assign(b.material, {
      stencilWrite: true,
      stencilRef: 1,
      stencilFunc: THREE.AlwaysStencilFunc,
      stencilZPass: THREE.ReplaceStencilOp,
    });
    const g = new THREE.Mesh(b.geometry, ghost);
    g.layers.set(1);
    g.renderOrder = 6;
    b.add(g);
  }
  agent.root.scale.setScalar(1.24);
  guard.root.scale.setScalar(1.26);
  scene.add(agent.root, guard.root);
  const badge = new THREE.Mesh(new THREE.SphereGeometry(0.026, 8, 8), M.gold);
  badge.position.set(0.07, 0.43, 0.135);
  guard.torso.add(badge);
  const torchBody = new THREE.Group();
  {
    const a = new THREE.Mesh(new THREE.CylinderGeometry(0.026, 0.03, 0.26, 12), M.dark),
      b = new THREE.Mesh(new THREE.CylinderGeometry(0.05, 0.032, 0.08, 16), M.steel),
      c = new THREE.Mesh(new THREE.CircleGeometry(0.044, 16), new THREE.MeshBasicMaterial({ color: new THREE.Color(14, 12, 9) }));
    a.rotation.x = b.rotation.x = Math.PI / 2;
    b.position.z = 0.16;
    c.position.z = 0.203;
    torchBody.add(a, b, c);
  }
  scene.add(torchBody);
  const agentSpot = contact(0, 0, 0.75, 0.75),
    guardSpot = contact(0, 0, 0.75, 0.75);

  // ---- light
  const hemi = new THREE.HemisphereLight(0x7c9cc8, 0x3a2a1c, 0.32);
  scene.add(hemi);
  const moon = new THREE.DirectionalLight(0x9dbdff, 5.2);
  moon.position.set(-5.2, 8.1, -15.4);
  moon.target.position.set(0, 0, 0);
  moon.castShadow = true;
  moon.shadow.mapSize.set(2048, 2048);
  Object.assign(moon.shadow.camera, { left: -12, right: 12, top: 9, bottom: -9, near: 1, far: 36 });
  moon.shadow.bias = -0.0006;
  moon.shadow.normalBias = 0.02;
  moon.shadow.radius = 2.5;
  scene.add(moon, moon.target);
  const spot = (
    color: number,
    power: number,
    x: number,
    y: number,
    z: number,
    tx: number,
    ty: number,
    tz: number,
    angle: number,
    pen: number,
    shadow?: number,
  ) => {
    const l = new THREE.SpotLight(color, power, 0, angle, pen, 2);
    l.position.set(x, y, z);
    l.target.position.set(tx, ty, tz);
    if (shadow) {
      l.castShadow = true;
      l.shadow.mapSize.set(shadow, shadow);
      l.shadow.bias = -0.0012;
      l.shadow.normalBias = 0.02;
      l.shadow.radius = 3;
      l.shadow.camera.near = 0.3;
    }
    l.userData.power = power;
    scene.add(l, l.target);
    return l;
  };
  const key = spot(0xffb866, 62, 3.1, 4.6, 3.1, 0.4, 1.5, 0, 0.46, 0.8, 1024),
    pic1 = spot(0xffb765, 34, -6.5, 3.9, -0.4, -7.6, 1.5, -0.4, 1.05, 1),
    caseA = spot(0xffcf94, 12, -4.3, 3, 0.9, -4.3, 0, 0.7, 0.75, 1),
    caseB = spot(0xffcf94, 12, 5, 3, 0.2, 5, 0, 0.2, 0.75, 1);
  const torch = spot(0xffe2b4, 210, 0, 1.4, 0, 0, 0, 1, 0.4, 0.35, 1024);
  torch.map = T.torchCookie();
  const beamLight = spot(PHOS, 60, Camera.x, Camera.y, Camera.z, 0, 0, 0, Camera.angle, 0.12);
  const gold = spot(0xffb347, 0, -10.6, 2.5, 3.4, -5, 0.2, 3.4, 0.5, 0.6);
  const hoard = new THREE.PointLight(0xffb654, 0, 3.3, 1.3);
  hoard.position.set(-9.5, 2.9, 3);
  scene.add(hoard);
  const hall = new THREE.PointLight(0xffc98a, 11, 5, 1.4);
  hall.position.set(-10.6, 2.9, -2);
  scene.add(hall);
  const redA = spot(0xff2a16, 0, -7.5, 3.7, 1.9, 0, 0, 0, 0.55, 0.7, 512),
    redB = spot(0xff2a16, 0, 7.4, 4.2, -5.4, 0, 0, 0, 0.55, 0.7);
  // A light that is off still costs time in every pixel, so each group is switched out of the scene when it is dark.
  const groups = { warm: [key, pic1, caseA, caseB], alarm: [redA, redB], hoard: [gold, hoard] };
  const use = (name: keyof typeof groups, on: boolean) => {
    for (const l of groups[name]) l.visible = on;
  };
  const domes = [redA, redB].map((light) => {
    const g = new THREE.Group(),
      d = new THREE.Mesh(new THREE.SphereGeometry(0.15, 20, 14, 0, 6.3, 0, 1.6), new THREE.MeshBasicMaterial()),
      b = new THREE.Mesh(new THREE.CylinderGeometry(0.17, 0.19, 0.08, 20), M.dark);
    b.position.y = -0.03;
    g.add(d, b);
    g.position.copy(light.position);
    scene.add(g);
    return { light, dome: d };
  });

  // ---- visible light: cones, shafts, dust. Layer 1 is skipped by the security cameras.
  const fx = <O extends THREE.Object3D>(o: O): O => {
    o.layers.set(1);
    scene.add(o);
    return o;
  };
  const coneMat = (color: number, power: number, len: number, edge = 1.6) =>
    new THREE.ShaderMaterial({
      transparent: true,
      depthWrite: false,
      blending: THREE.AdditiveBlending,
      side: THREE.DoubleSide,
      uniforms: { c: { value: new THREE.Color(color) }, p: { value: power }, l: { value: len }, e: { value: edge }, t: { value: 0 } },
      vertexShader:
        "varying vec3 n, v; varying float d; varying vec3 w; void main(){ vec4 q = modelViewMatrix * vec4(position,1.); n = normalize(normalMatrix * normal); v = normalize(-q.xyz); d = -position.y; w = (modelMatrix * vec4(position,1.)).xyz; gl_Position = projectionMatrix * q; }",
      fragmentShader: `varying vec3 n, v, w; varying float d; uniform vec3 c; uniform float p, l, e, t; void main(){ float k = pow(abs(dot(normalize(n), normalize(v))), e), f = clamp(d / l, 0., 1.);
      float haze = .75 + .25 * sin(w.x * 2.3 + t * .5) * sin(w.z * 1.9 - t * .4) * sin(w.y * 3.1 + t * .3); gl_FragColor = vec4(c * p * k * haze * pow(1. - f, 1.7) * smoothstep(0., .03, f) / (.12 + f), 1.); }`,
    });
  const cone = (angle: number, len: number, mat: THREE.ShaderMaterial) => {
    const g = new THREE.ConeGeometry(Math.tan(angle) * len, len, 48, 24, true);
    g.translate(0, -len / 2, 0);
    const m = new THREE.Mesh(g, mat);
    m.frustumCulled = false;
    return fx(m);
  };
  const torchCone = cone(0.3, 7.5, coneMat(0xffd9a0, 0.12, 7.5)),
    beam = cone(Camera.angle, 10, coneMat(PHOS, 0.05, 12, 0.8)),
    alarmLamps = domes.map((lamp) => ({ ...lamp, cone: cone(0.4, 9, coneMat(0xff2412, 0.09, 9)) }));
  const down = new V3(0, -1, 0),
    aimAt = (m: THREE.Object3D, from: THREE.Vector3, to: THREE.Vector3) => {
      m.position.copy(from);
      m.quaternion.setFromUnitVectors(down, to.clone().sub(from).normalize());
    };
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
      r = T.rng(9),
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
  const marker = fx(
    new THREE.Mesh(
      new THREE.RingGeometry(0.2, 0.25, 36),
      new THREE.MeshBasicMaterial({ color: new THREE.Color(1.6, 1.15, 0.45), transparent: true, depthWrite: false }),
    ),
  );
  marker.rotation.x = -Math.PI / 2;
  marker.position.y = 0.03;
  marker.visible = false;
  const ring = fx(
    new THREE.Mesh(
      new THREE.RingGeometry(0.5, 0.55, 48),
      new THREE.MeshBasicMaterial({ color: new THREE.Color(1.3, 0.85, 0.28), transparent: true, opacity: 0.55, depthWrite: false }),
    ),
  );
  ring.rotation.x = -Math.PI / 2;
  ring.renderOrder = 2;

  // ---- cameras and output
  const view = new THREE.PerspectiveCamera(21, 1, 8, 90);
  view.layers.enable(1);
  const look = new V3(-0.75, 1.1, -0.1),
    dirv = new V3(),
    pan = new V3(),
    nudge = { x: 0, y: 0 };
  const feedRT = new THREE.WebGLRenderTarget(320, 240, { type: THREE.HalfFloatType });
  const watch = (fov: number, from: Point, at: Point = [0, 0, 0]) => {
    const cam = new THREE.PerspectiveCamera(fov, 4 / 3, 0.15, 40);
    cam.position.set(...from);
    cam.lookAt(...at);
    return cam;
  };
  const ownFeed = watch(62, [Camera.x, Camera.y, Camera.z]),
    feeds = [ownFeed, watch(58, [7.6, 4.3, 5.6], [-5.4, 0.7, 1.4]), watch(68, [-8.7, 3.5, 1.25], [-10, 0.9, -4.4])];
  const quad = new THREE.Mesh(
      new THREE.PlaneGeometry(2, 2),
      new THREE.ShaderMaterial({
        depthTest: false,
        uniforms: { m: { value: feedRT.texture }, t: { value: 0 }, bad: { value: 0 } },
        vertexShader: "varying vec2 u; void main(){ u = uv; gl_Position = vec4(position.xy, 0., 1.); }",
        fragmentShader: `varying vec2 u; uniform sampler2D m; uniform float t, bad; float h(vec2 p){ return fract(sin(dot(p, vec2(12.9,78.2))) * 43758.5); }
    void main(){ vec2 q = u; float row = floor(u.y * 120.); q.x += (h(vec2(row, floor(t * 14.))) - .5) * (.004 + bad * .06 * step(.6, h(vec2(floor(u.y * 9.), floor(t * 9.)))));
      vec3 c = texture2D(m, q).rgb * 7.; float g = dot(c, vec3(.35,.5,.15)); g = pow(g / (g + .42), .8); g += (h(u * 311. + t) - .5) * (.085 + bad * .16); g += .06 * smoothstep(.12, 0., abs(fract(u.y - t * .11) - .5)); g *= .86 + .14 * sin(u.y * 750.); g *= 1. - .55 * dot(u - .5, u - .5) * 2.;
      gl_FragColor = vec4(mix(vec3(.02,.05,.04), vec3(.80,.95,.82), clamp(g, 0., 1.)), 1.); }`,
      }),
    ),
    qScene = new THREE.Scene(),
    qCam = new THREE.Camera();
  qScene.add(quad);
  quad.frustumCulled = false;
  const composer = new EffectComposer(
      gl,
      new THREE.WebGLRenderTarget(4, 4, { type: THREE.HalfFloatType, samples: 4, stencilBuffer: true }),
    ),
    bloom = new UnrealBloomPass(new THREE.Vector2(4, 4), 0.42, 0.55, 0.9);
  const grade = new ShaderPass({
    uniforms: { tDiffuse: { value: null }, t: { value: 0 }, red: { value: 0 } },
    vertexShader: "varying vec2 u; void main(){ u = uv; gl_Position = vec4(position.xy, 0., 1.); }",
    fragmentShader: `varying vec2 u; uniform sampler2D tDiffuse; uniform float t, red; float h(vec2 p){ return fract(sin(dot(p, vec2(12.9,78.2))) * 43758.5); }
    void main(){ vec2 d = u - .5; float r = dot(d, d); vec3 c = vec3(texture2D(tDiffuse, u - d * r * .006).r, texture2D(tDiffuse, u).g, texture2D(tDiffuse, u + d * r * .006).b);
      float l = dot(c, vec3(.3,.6,.1)); c = mix(vec3(l), c, 1.12); c += vec3(-.006, .004, .016) * (1. - l); c *= 1. - smoothstep(.12, .62, r) * .72; c += (h(u * 917. + fract(t)) - .5) * .028; gl_FragColor = vec4(c, 1.); }`,
  });
  composer.addPass(new RenderPass(scene, view));
  composer.addPass(bloom);
  composer.addPass(new OutputPass());
  composer.addPass(grade);

  let width = 4,
    height = 4,
    scale = 1,
    red = 0,
    lit = 1,
    shut = 0,
    swing = 0,
    ajar = 0,
    markAt = -9,
    ready = false,
    frameNo = 0,
    shadowsDone = false;
  const hand = new V3(),
    fwd = new V3(),
    aim = new V3(),
    ray = new THREE.Raycaster();

  function resize(w: number, h: number, s = scale) {
    width = Math.max(320, w);
    height = Math.max(240, h);
    scale = s;
    const pr = Math.min(devicePixelRatio || 1, 1.75) * s;
    gl.setPixelRatio(pr);
    gl.setSize(width, height, false);
    composer.setPixelRatio(pr);
    composer.setSize(width, height);
    mirror.rt.setSize(Math.round(width * pr * 0.36), Math.round(height * pr * 0.36));
    view.aspect = width / height;
    view.updateProjectionMatrix();
  }

  // Shadow maps are drawn once per frame and shared by the mirror, the monitors and the main picture.
  function shadows() {
    gl.shadowMap.autoUpdate = false;
    gl.shadowMap.needsUpdate = !shadowsDone;
    shadowsDone = true;
  }

  function mirrored() {
    const c = mirror.cam;
    c.projectionMatrix.copy(view.projectionMatrix);
    c.position.copy(view.position);
    c.position.y *= -1;
    c.up.set(0, -1, 0);
    const at = look.clone().add(pan);
    at.y *= -1;
    c.lookAt(at);
    c.updateMatrixWorld();
    mirror.mat.value
      .set(0.5, 0, 0, 0.5, 0, 0.5, 0, 0.5, 0, 0, 0.5, 0.5, 0, 0, 0, 1)
      .multiply(c.projectionMatrix)
      .multiply(c.matrixWorldInverse);
    ground.visible = false;
    shadows();
    gl.setRenderTarget(mirror.rt);
    gl.clear();
    gl.render(scene, c);
    gl.setRenderTarget(null);
    ground.visible = true;
  }

  /** The guard, and the light of the torch in their hand. */
  function carryTorch(g: Pose, a: Pose, dt: number, t: number) {
    guard.root.position.set(g.x, 0, g.z);
    guard.root.rotation.y = g.dir;
    guard.pose(dt, g.speed / 1.35, 0, { aim: 1, look: g.look });
    guardSpot.position.set(g.x, 0.024, g.z);
    guard.root.updateMatrixWorld(true);
    guard.armR.c.getWorldPosition(hand);
    fwd.set(Math.sin(g.dir + g.look), 0, Math.cos(g.dir + g.look));
    hand.addScaledVector(fwd, 0.08);
    aim.copy(hand).addScaledVector(fwd, 6);
    aim.y = 0.35 + Math.sin(t * 1.3) * 0.12;
    torchBody.position.copy(hand);
    torchBody.lookAt(aim);
    torch.position.copy(hand).addScaledVector(fwd, 0.2);
    torch.target.position.copy(aim);
    aimAt(torchCone, torch.position, aim);
    torch.intensity = 210 * Math.min(1, 0.16 + Math.hypot(a.x - g.x, a.z - g.z) / 9);
  }

  /** Puts everything where it is at this moment. `dt` is the time since the last picture, in seconds. */
  function update(dt: number, w: World) {
    const t = w.time,
      ease = (v: number, to: number, k: number) => v + (to - v) * (1 - Math.exp(-dt * k)),
      a = w.agent,
      g = w.guard;
    red = ease(red, w.alarm ? 1 : 0, 6);
    lit = ease(lit, w.lights && !w.alarm ? 1 : 0, 9);
    swing = ease(swing, w.open ? 1 : 0, 1.3);
    shut = w.alarm ? Math.min(1, shut + dt * 0.8) : ease(shut, 0, 3);
    const doorway = g !== undefined && Math.hypot(g.x + 8, g.z + 3.6) < 2 && !w.locked;
    ajar = ease(ajar, doorway ? 1 : 0.0, 4);
    agent.root.position.set(a.x, 0, a.z);
    agent.root.rotation.y = a.dir;
    agent.pose(dt, a.speed / 1.7, a.crouch, { work: a.work ? 1 : 0, look: a.speed ? 0 : Math.sin(t * 0.7) * 0.5 });
    agentSpot.position.set(a.x, 0.024, a.z);
    ring.position.set(a.x, 0.03, a.z);
    ring.material.opacity = 0.26 + 0.1 * Math.sin(t * 2.2);
    // A guard this player cannot see is not in the picture at all: nothing here knows where that guard is.
    guard.root.visible = torchBody.visible = guardSpot.visible = g !== undefined;
    torchCone.visible = g !== undefined && g.x > -7.9;
    if (g) carryTorch(g, a, dt, t);
    else torch.intensity = 0;
    const from = camHead.position,
      to = new V3(...w.camera.aim),
      live = !w.looped && !w.alarm;
    camHead.lookAt(to);
    aimAt(beam, from, to);
    beam.visible = live;
    beamLight.target.position.copy(to);
    beamLight.intensity = live ? 60 : 0;
    camLed.material.color.set(w.looped ? 0x3a3f3a : w.alarm ? 0xff3b20 : PHOS).multiplyScalar(w.looped ? 1 : 3);
    ownFeed.position.copy(from).addScaledVector(to.clone().sub(from).normalize(), 0.45);
    ownFeed.lookAt(to);
    frameNo++;
    shadowsDone = false;
    use("warm", lit > 0.01);
    use("alarm", red > 0.01);
    use("hoard", swing > 0.01);
    const flick = red > 0.02 && red < 0.97 ? 0.4 + 0.6 * Math.random() : 1;
    for (const l of [key, pic1, caseA, caseB]) l.intensity = l.userData.power * lit * flick;
    M.lampOn.color.setRGB(5, 3.4, 1.7).multiplyScalar(0.03 + lit * 0.97);
    for (const p of pictures) {
      p.mat.emissiveIntensity = 0.02 + 0.48 * lit;
      p.halo.material.opacity = lit * 0.55;
    }
    moon.intensity = 5.2;
    shaftMat.uniforms.p!.value = 1 - shut;
    shaftMat.uniforms.t!.value = sky.uniforms.t!.value = t;
    shutters.forEach((s, i) => (s.position.y = 4.45 - 3.2 * Math.max(0, Math.min(1, shut * 1.4 - i * 0.2))));
    shutters.forEach((s) => (s.visible = shut > 0.01));
    hemi.color.set(0x7c9cc8).lerp(new THREE.Color(0xff3a22), red * 0.8);
    hemi.intensity = 0.32 + 0.18 * red;
    alarmLamps.forEach(({ light, cone, dome }, i) => {
      const turn = t * 2.6 + i * 2.4;
      light.intensity = 250 * red;
      light.target.position.set(light.position.x + Math.cos(turn) * 5, 0.9, light.position.z + Math.sin(turn) * 5);
      aimAt(cone, light.position, light.target.position);
      cone.visible = red > 0.03;
      cone.material.uniforms.p!.value = 0.09 * red;
      dome.material.color.setRGB(0.16 + 9 * red, 0.02 + 0.5 * red, 0.015 + 0.2 * red);
    });
    vault.rotation.y = swing * 1.9;
    wheel.rotation.x = swing * 5 + (a.work && !w.open ? Math.sin(t * 2) * 0.5 : 0);
    gold.intensity = 190 * swing;
    hoard.intensity = 11 * swing;
    bird.rotation.y = 1.1 + t * 0.3;
    plateGlow.material.color.set(w.open ? 0xffc45a : PHOS).multiplyScalar(1.2 + Math.sin(t * 3) * 0.3);
    leaf.rotation.y = -ajar * 1.75;
    led.material.color.set(w.locked ? 0xff4326 : PHOS).multiplyScalar(2.6);
    for (const m of [torchCone, beam, ...alarmLamps.map((lamp) => lamp.cone)]) m.material.uniforms.t!.value = t;
    dust.rotation.y = Math.sin(t * 0.05) * 0.06;
    dust.position.y = Math.sin(t * 0.13) * 0.15;
    const age = t - markAt;
    marker.visible = age < 0.9;
    if (marker.visible) {
      marker.scale.setScalar(1 + age * 0.8);
      marker.material.opacity = 1 - age / 0.9;
    }
    const half = Math.tan((view.fov * Math.PI) / 360),
      tall = Math.max(0, Math.min(1, (1.35 - view.aspect) / 0.5)),
      // On a phone held upright the whole room would be tiny: a part of it is shown, and the view goes with the agent.
      part = Math.max(0, Math.min(1, (0.8 - view.aspect) / 0.34)),
      dist = Math.max(6.9 / half, 10.3 / (half * Math.max(0.8, view.aspect))) * (view.aspect < 1.5 ? 0.93 - tall * 0.15 : 1);
    dirv.set(0.74, 0.78 + tall * 0.5, 1).normalize();
    pan.lerp(
      new V3(a.x * (0.1 + tall * 0.2 + part * 0.5) + nudge.x * 0.5, 0, a.z * (0.08 + tall * 0.16 + part * 0.5)),
      ready ? 1 - Math.exp(-dt * 2) : 1,
    );
    const jolt = w.alarm ? Math.exp(-w.alarmFor * 3) * 0.12 : 0;
    view.position.copy(look).add(pan).addScaledVector(dirv, dist);
    view.position.x += nudge.x * 1.6 + Math.sin(t * 60) * jolt;
    view.position.y += nudge.y * 1.2 + Math.cos(t * 53) * jolt;
    view.lookAt(look.clone().add(pan));
    view.updateMatrixWorld();
    fog.near = dist + 6;
    fog.far = dist + 24;
    grade.uniforms.t!.value = quad.material.uniforms.t!.value = t;
    grade.uniforms.red!.value = red;
    quad.material.uniforms.bad!.value = red;
    bloom.strength = 0.42 + red * 0.15;
    ready = true;
  }

  return {
    gl,
    resize,
    update,
    /** Draws the agent's picture. */
    render() {
      if (frameNo % 2) mirrored();
      shadows();
      composer.render();
    },
    /** Prepares the shaders for every light state ahead of time, so that the first alarm does not stutter. */
    warm() {
      for (const [w, r, h] of [
        [1, 0, 0],
        [0, 1, 0],
        [1, 1, 0],
        [1, 0, 1],
        [0, 0, 0],
        [0, 0, 1],
      ] as const) {
        use("warm", !!w);
        use("alarm", !!r);
        use("hoard", !!h);
        gl.compileAsync(scene, view).catch(() => {});
      }
    },
    /** Draws one of the three security cameras into a corner of the canvas, and copies it from there. */
    feed(i: number, target: CanvasRenderingContext2D) {
      shadows();
      gl.setRenderTarget(feedRT);
      gl.clear();
      camHead.visible = i !== 0;
      mirror.on.value = 0;
      gl.render(scene, feeds[i]!);
      mirror.on.value = 1;
      camHead.visible = true;
      gl.setRenderTarget(null);
      const pr = gl.getPixelRatio(),
        h = 240;
      gl.setViewport(0, 0, 320 / pr, h / pr);
      gl.render(qScene, qCam);
      gl.setViewport(0, 0, width, height);
      target.drawImage(canvas, 0, canvas.height - h, 320, h, 0, 0, 320, h);
    },
    /** The place on the floor under a point of the picture, from -1 to 1 across and up. */
    pick(nx: number, ny: number): [x: number, z: number] {
      ray.setFromCamera(new THREE.Vector2(nx, ny), view);
      const o = ray.ray.origin,
        d = ray.ray.direction,
        k = -o.y / d.y;
      return [o.x + d.x * k, o.z + d.z * k];
    },
    /** Shows for a moment where the agent was sent. */
    mark(x: number, z: number, t: number) {
      marker.position.x = x;
      marker.position.z = z;
      markAt = t;
    },
    /** Leans the view a little towards the pointer. */
    nudge(x: number, y: number) {
      nudge.x = x;
      nudge.y = y;
    },
    /** How sharp the picture is, 1 at most. */
    scale: () => scale,
  };
}
