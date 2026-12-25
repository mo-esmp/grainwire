// What every room is built with: the materials, a set of simple shapes, floors that shine, lights and sirens.
import * as THREE from "three";
import { mergeGeometries } from "three/addons/utils/BufferGeometryUtils.js";
import { RoundedBoxGeometry } from "three/addons/geometries/RoundedBoxGeometry.js";
import type { World } from "./heist";
import * as T from "./textures";

export const TALL = 4.8,
  PHOS = 0xb9f29a;
const V3 = THREE.Vector3;

export type Point = [x: number, y: number, z: number];
export type Put = (
  geo: THREE.BufferGeometry,
  mat: THREE.Material,
  x: number,
  y: number,
  z: number,
  rx?: number,
  ry?: number,
  rz?: number,
) => void;

/** How the agent's camera shows a room. */
export interface Frame {
  look: THREE.Vector3;
  /** Half of what has to fit into the picture, in metres: up and down, and across. */
  high: number;
  wide: number;
  /** How much of the agent's way along the room the camera goes along with: 0 for none of it, 1 for all. */
  follow: number;
  /** How far along x it goes with them. */
  between?: [number, number];
}

/** A room: only the one that is looked at is in the picture, with its lights. */
export interface RoomSet {
  root: THREE.Group;
  /** Its floors, which are not in their own reflection. */
  ground: THREE.Group;
  frame: Frame;
  /** The lamps that go out in the dark and in an alarm. Each has its power in `userData`. */
  lamps: THREE.SpotLight[];
  sirens: Siren[];
  /** What can be clicked: a thing's name, or "walk:x,z" for a way out. */
  hits: Map<string, THREE.Mesh>;
  /** Whether its lamps are on. */
  isLit: (w: World) => boolean;
  /** Moves what moves in it. `red` is how much of an alarm there is, `lit` how bright the lamps are: both from 0 to 1. */
  update: (w: World, dt: number, red: number, lit: number) => void;
}

interface Siren {
  light: THREE.SpotLight;
  dome: THREE.Mesh<THREE.SphereGeometry, THREE.MeshBasicMaterial>;
  cone: THREE.Mesh<THREE.ConeGeometry, THREE.ShaderMaterial>;
}

export type Kit = ReturnType<typeof createKit>;
export type Builder = ReturnType<Kit["room"]>;

/** Moves a value towards another, faster while it is far from it. */
export const ease = (value: number, to: number, rate: number, dt: number) => value + (to - value) * (1 - Math.exp(-dt * rate));

const down = new V3(0, -1, 0);
/** Points a cone of light from one place to another. */
export function aimAt(cone: THREE.Object3D, from: THREE.Vector3, to: THREE.Vector3): void {
  cone.position.copy(from);
  cone.quaternion.setFromUnitVectors(down, to.clone().sub(from).normalize());
}

/**
 * Merges the pieces of a thing that do not move against each other, so that it is drawn at once for each material and not
 * piece by piece. What is named in `apart` stays as it is.
 */
export function solid<O extends THREE.Object3D>(thing: O, ...apart: THREE.Object3D[]): O {
  thing.updateMatrixWorld(true);
  const toThing = thing.matrixWorld.clone().invert(),
    alike = new Map<string, THREE.Mesh[]>();
  const gather = (o: THREE.Object3D): void => {
    if (apart.includes(o)) return;
    if (o instanceof THREE.Mesh) {
      const key = [(o.material as THREE.Material).uuid, o.castShadow, o.receiveShadow, o.layers.mask, o.renderOrder].join();
      alike.set(key, [...(alike.get(key) ?? []), o]);
    }
    o.children.forEach(gather);
  };
  gather(thing);
  for (const pieces of alike.values()) {
    const [first] = pieces;
    if (pieces.length < 2) continue;
    const indexed = pieces.every((piece) => piece.geometry.index);
    const whole = new THREE.Mesh(
      mergeGeometries(
        pieces.map((piece) => {
          const g = indexed || !piece.geometry.index ? piece.geometry.clone() : piece.geometry.toNonIndexed();
          return g.applyMatrix4(new THREE.Matrix4().multiplyMatrices(toThing, piece.matrixWorld));
        }),
      ),
      first!.material,
    );
    whole.castShadow = first!.castShadow;
    whole.receiveShadow = first!.receiveShadow;
    whole.layers.mask = first!.layers.mask;
    whole.renderOrder = first!.renderOrder;
    for (const piece of pieces) piece.removeFromParent();
    thing.add(whole);
  }
  return thing;
}

/**
 * Three.js works out in full what each light does to each point, also for a light that is dark or does not reach it. These
 * two places in its shaders make it skip such a light, so that dark lights cost next to nothing (see `createScene`).
 */
function skipDarkLights(): void {
  const { ShaderChunk } = THREE;
  ShaderChunk.lights_fragment_begin = ShaderChunk.lights_fragment_begin.replaceAll(
    "\t\tRE_Direct( directLight,",
    "\t\tif ( directLight.visible ) RE_Direct( directLight,",
  );
  ShaderChunk.lights_pars_begin = ShaderChunk.lights_pars_begin.replace(
    /(void getDirectionalLightInfo[^}]*light\.visible = )true;/,
    "$1( light.color != vec3( 0.0 ) );",
  );
}

export function createKit(scene: THREE.Scene) {
  skipDarkLights();
  // ---- materials
  const std = (o: THREE.MeshStandardMaterialParameters) => new THREE.MeshStandardMaterial(o),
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

  const turnGeo = (pts: [number, number][], n = 28) =>
    new THREE.LatheGeometry(
      pts.map((p) => new THREE.Vector2(...p)),
      n,
    );

  // ---- floors with a real mirror pass, blended by their own roughness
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
  /** Gives a floor the reflection of the room, blended by its own roughness. */
  const polished = (floor: THREE.MeshStandardMaterial) => {
    floor.onBeforeCompile = (s) => {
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
    return floor;
  };

  const shade = new THREE.MeshBasicMaterial({
    map: T.softDot(),
    transparent: true,
    depthWrite: false,
    polygonOffset: true,
    polygonOffsetFactor: -2,
  });
  const flatOn = (parent: THREE.Object3D, w: number, d: number, mat: THREE.Material, x: number, y: number, z: number) => {
    const m = new THREE.Mesh(new THREE.PlaneGeometry(w, d), mat);
    m.rotation.x = -Math.PI / 2;
    m.position.set(x, y, z);
    m.receiveShadow = true;
    parent.add(m);
    return m;
  };
  /** The soft shadow under something. */
  const contactOn = (parent: THREE.Object3D, x: number, z: number, w: number, d: number) => {
    const m = flatOn(parent, w * 1.5, d * 1.5, shade, x, 0.02, z);
    m.receiveShadow = false;
    m.renderOrder = 1;
    return m;
  };

  // ---- light
  const spotOn = (
    parent: THREE.Object3D,
    color: number,
    power: number,
    from: Point,
    to: Point,
    angle: number,
    soft: number,
    shadow?: number,
  ) => {
    const l = new THREE.SpotLight(color, power, 0, angle, soft, 2);
    l.position.set(...from);
    l.target.position.set(...to);
    if (shadow) {
      l.castShadow = true;
      l.shadow.mapSize.set(shadow, shadow);
      l.shadow.bias = -0.0012;
      l.shadow.normalBias = 0.02;
      l.shadow.radius = 3;
      l.shadow.camera.near = 0.3;
    }
    l.userData.power = power;
    parent.add(l, l.target);
    return l;
  };

  /** Puts something on layer 1, which the security cameras do not see: visible light, dust, marks. */
  const fxOn = <O extends THREE.Object3D>(parent: THREE.Object3D, o: O): O => {
    o.layers.set(1);
    parent.add(o);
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
  /** A cone of visible light, its tip at its place. */
  const coneOn = (parent: THREE.Object3D, angle: number, len: number, mat: THREE.ShaderMaterial) => {
    const g = new THREE.ConeGeometry(Math.tan(angle) * len, len, 48, 24, true);
    g.translate(0, -len / 2, 0);
    const m = new THREE.Mesh(g, mat);
    m.frustumCulled = false;
    return fxOn(parent, m);
  };

  /** Begins a room. Its static pieces are collected per material and merged by `finish`, so it costs a few dozen draw calls. */
  function room() {
    const root = new THREE.Group(),
      ground = new THREE.Group(),
      bins = new Map<THREE.Material, THREE.BufferGeometry[]>(),
      lamps: THREE.SpotLight[] = [],
      sirens: Siren[] = [],
      hits = new Map<string, THREE.Mesh>(),
      m4 = new THREE.Matrix4(),
      q = new THREE.Quaternion(),
      e = new THREE.Euler();
    root.add(ground);
    scene.add(root);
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
    const spot = (color: number, power: number, from: Point, to: Point, angle: number, soft: number, shadow?: number) =>
      spotOn(root, color, power, from, to, angle, soft, shadow);

    return {
      root,
      ground,
      lamps,
      sirens,
      hits,
      put,
      box,
      cyl: (a: number, b: number, h: number, mat: THREE.Material, x: number, y: number, z: number, rx = 0, rz = 0, n = 20) =>
        put(new THREE.CylinderGeometry(a, b, h, n), mat, x, y, z, rx, 0, rz),
      flat: (w: number, d: number, mat: THREE.Material, x: number, y: number, z: number) => flatOn(ground, w, d, mat, x, y, z),
      contact: (x: number, z: number, w: number, d: number) => contactOn(ground, x, z, w, d),
      spot,
      fx: <O extends THREE.Object3D>(o: O) => fxOn(root, o),
      cone: (angle: number, len: number, mat: THREE.ShaderMaterial) => coneOn(root, angle, len, mat),

      /** A lamp that goes out in the dark. */
      lamp(...light: Parameters<typeof spot>) {
        const l = spot(...light);
        lamps.push(l);
        return l;
      },

      /** A red light that turns in an alarm. */
      siren(x: number, y: number, z: number, shadow?: number) {
        const light = spot(0xff2a16, 0, [x, y, z], [0, 0, 0], 0.55, 0.7, shadow),
          dome = new THREE.Mesh(new THREE.SphereGeometry(0.15, 20, 14, 0, 6.3, 0, 1.6), new THREE.MeshBasicMaterial());
        dome.position.set(x, y, z);
        root.add(dome);
        put(new THREE.CylinderGeometry(0.17, 0.19, 0.08, 20), M.dark, x, y - 0.03, z);
        sirens.push({ light, dome, cone: coneOn(root, 0.4, 9, coneMat(0xff2412, 0.09, 9)) });
      },

      /** Makes a box of the room mean a thing, or a way out. */
      hit(name: string, w: number, h: number, d: number, x: number, y: number, z: number) {
        const m = new THREE.Mesh(new THREE.BoxGeometry(w, h, d), M.void);
        m.position.set(x, y, z);
        m.visible = false;
        root.add(m);
        hits.set(name, m);
      },

      /**
       * A shutter that comes down when the Lark is taken. The walls towards the viewer are cut away, and so is it: only its
       * lowest part is drawn. Call what comes back with whether it is down.
       */
      shutter(x: number, z: number, width: number, alongX: boolean) {
        const g = new THREE.Group();
        for (let i = 0; i < 5; i++) {
          const m = new THREE.Mesh(new RoundedBoxGeometry(width, 0.19, 0.07, 1, 0.025), M.steel);
          m.position.y = 0.1 + i * 0.195;
          m.castShadow = m.receiveShadow = true;
          g.add(m);
        }
        const edge = new THREE.Mesh(
          new THREE.BoxGeometry(width, 0.03, 0.09),
          new THREE.MeshBasicMaterial({ color: new THREE.Color(2.2, 0.3, 0.12) }),
        );
        edge.position.y = 1;
        g.add(edge);
        solid(g);
        g.position.set(x, 0, z);
        g.rotation.y = alongX ? 0 : Math.PI / 2;
        root.add(g);
        let at = 0;
        return (isDown: boolean, dt: number) => {
          at = isDown ? Math.min(1, at + dt * 2.5) : Math.max(0, at - dt * 1.6);
          g.visible = at > 0;
          g.position.y = (1 - at) * -1.05;
        };
      },

      finish(): void {
        for (const [mat, list] of bins) {
          const m = new THREE.Mesh(mergeGeometries(list), mat);
          m.castShadow = mat !== M.void && mat !== M.lampOn;
          m.receiveShadow = true;
          root.add(m);
        }
      },
    };
  }

  return { M, std, turnGeo, mirror, polished, coneMat, room, spotOn, contactOn, fxOn, coneOn };
}
