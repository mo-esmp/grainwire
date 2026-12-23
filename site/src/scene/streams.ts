import * as THREE from "three";
import { common, shared } from "./field";
import { HEIGHT } from "./silos";

/** Lanes of light on a strip: each has its own speed, and dashes of different lengths, as packets have. */
const lanes = `
uniform vec3 uTint;
uniform float uLanes, uOn, uMixed, uPulse, uLength;
/** along is a distance, across goes from 0 to 1. */
vec3 traffic(float along, float across) {
  float l = across * uLanes, id = floor(l), x = fract(l) - .5, own = chance(vec2(id, 5.3 + uLanes));
  float speed = mix(3., 13., own) * (chance(vec2(id, 9.1)) > .42 ? 1. : -1.), unit = mix(1.6, 6.5, chance(vec2(id, 2.2)));
  float q = (along - uTime * speed) / unit, cell = floor(q), f = fract(q), dice = chance(vec2(cell, id) * .137 + .5);
  float size = mix(.05, .72, dice * dice), thin = .15 + .12 * own;
  float wide = fwidth(l), ahead = fwidth(q);
  float a = smoothstep(thin + wide, thin - wide * .4, abs(x)) * smoothstep(size + ahead, size, f) * smoothstep(0., ahead + .01, f);
  a = mix(a, thin * 2. * size, smoothstep(.45, 1.2, wide));
  a *= step(.28, fract(dice * 7.7)) * (.35 + .65 * fract(dice * 3.3)) * (.35 + .65 * own);
  vec3 colour = mix(vec3(.02, .55, 1.), vec3(.55, .93, 1.), fract(dice * 5.1));
  colour = mix(colour, vec3(1., .36, .10), step(.78, fract(dice * 11.3)));
  colour = mix(uTint * (.55 + .7 * fract(dice * 5.1)), colour, uMixed);
  float packet = (along - uPulse * uLength) / 1.1;
  return colour * a * uOn * 1.6 + mix(uTint, vec3(1.), .55) * exp(-packet * packet) * exp(-pow((across - .5) * 7., 2.)) * 5. * step(0., uPulse);
}`;

function uniforms(tint: THREE.Vector3, count: number, mixed: number, length: number) {
  return { ...shared, uTint: { value: tint }, uLanes: { value: count }, uOn: { value: 1 }, uMixed: { value: mixed }, uPulse: { value: -1 }, uLength: { value: length } };
}

export interface Stream {
  mesh: THREE.Mesh;
  uniforms: ReturnType<typeof uniforms>;
  /** The place at a part of the way, from 0 to 1. The height is above the ground. */
  at(way: number): THREE.Vector3;
}

/** A strip of lanes that lies on the field, and climbs the last part of its way when it goes to a silo. */
export function stream(points: readonly (readonly [number, number])[], width: number, count: number, tint: THREE.Vector3, { mixed = 0, climb = 0 } = {}): Stream {
  const curve = new THREE.CatmullRomCurve3(points.map(([x, z]) => new THREE.Vector3(x, 0, z)), false, "centripetal");
  const flat = curve.getLength();
  const length = flat + climb;
  const steps = Math.ceil(length / 0.7);
  const places: number[] = [];
  const ways: number[] = [];
  const faces: number[] = [];
  const at = (way: number) => {
    const along = way * length;
    const point = curve.getPointAt(Math.min(1, along / flat));
    point.y = Math.max(0, along - flat);
    return point;
  };
  for (let i = 0; i <= steps; i++) {
    const point = at(i / steps);
    const along = Math.min(1, (i / steps) * (length / flat));
    const ahead = curve.getTangentAt(along);
    for (const side of [-1, 1]) {
      places.push(point.x - ahead.z * side * width * 0.5, point.y, point.z + ahead.x * side * width * 0.5);
      ways.push((i / steps) * length, (side + 1) / 2);
    }
    if (i) faces.push(i * 2 - 2, i * 2 - 1, i * 2, i * 2 - 1, i * 2 + 1, i * 2);
  }
  const geometry = new THREE.BufferGeometry();
  geometry.setAttribute("position", new THREE.Float32BufferAttribute(places, 3));
  geometry.setAttribute("uv", new THREE.Float32BufferAttribute(ways, 2));
  geometry.setIndex(faces);
  const own = uniforms(tint, count, mixed, length);
  const mesh = new THREE.Mesh(geometry, new THREE.ShaderMaterial({
    uniforms: own,
    transparent: true,
    depthWrite: false,
    side: THREE.DoubleSide,
    blending: THREE.AdditiveBlending,
    vertexShader: `${common}
      varying vec2 vWay;
      varying float vFar;
      void main() {
        vWay = uv;
        vec3 p = position;
        p.y += ground(p.xz) + .16 + waves(p.xz) * .95;
        vec4 view = viewMatrix * vec4(p, 1.);
        vFar = -view.z;
        gl_Position = projectionMatrix * view;
      }`,
    fragmentShader: `${common} ${lanes}
      varying vec2 vWay;
      varying float vFar;
      void main() {
        float ends = smoothstep(0., 3., vWay.x) * smoothstep(uLength, uLength - ${climb ? "6." : "1."}, vWay.x);
        gl_FragColor = vec4(traffic(vWay.x, vWay.y) * ends * fade(vFar) * smoothstep(1., 5., vFar), 1.);
      }`,
  }));
  mesh.frustumCulled = false;
  mesh.renderOrder = 3;
  return { mesh, uniforms: own, at };
}

/** Where the cable of the connections runs: from over the visitor's head to the top of the mast. */
export const CABLE = { from: new THREE.Vector3(17, 19, 16), to: new THREE.Vector3(0, 30, -60), radius: 2.1 } as const;

/** The cable: a tube with traffic on its wall and digits in the middle. The camera flies through it. */
export function cable(): { mesh: THREE.Group; on: { value: number } } {
  const group = new THREE.Group();
  const way = CABLE.to.clone().sub(CABLE.from);
  const length = way.length();
  const on = { value: 1 };
  for (const [radius, count, light] of [[CABLE.radius, 90, 1], [CABLE.radius * 0.6, 34, 0.7], [CABLE.radius * 1.5, 120, 0.4]] as const) {
    const tube = new THREE.CylinderGeometry(radius * 0.35, radius, length, 40, 40, true);
    const own = { ...uniforms(new THREE.Vector3(0.1, 0.8, 1), count, 1, length), uOn: on, uLight: { value: light } };
    const mesh = new THREE.Mesh(tube, new THREE.ShaderMaterial({
      uniforms: own,
      transparent: true,
      depthWrite: false,
      side: THREE.DoubleSide,
      blending: THREE.AdditiveBlending,
      vertexShader: `
        varying vec2 vUv;
        varying float vFar;
        void main() {
          vUv = uv;
          vec4 view = modelViewMatrix * vec4(position, 1.);
          vFar = -view.z;
          gl_Position = projectionMatrix * view;
        }`,
      fragmentShader: `${common} ${lanes}
        varying vec2 vUv;
        varying float vFar;
        uniform float uLight;
        void main() {
          float ends = smoothstep(0., .10, vUv.y) * smoothstep(1., .97, vUv.y);
          gl_FragColor = vec4(traffic(vUv.y * uLength, vUv.x) * uLight * ends * fade(vFar * .7) * smoothstep(.2, 1.6, vFar), 1.);
        }`,
    }));
    mesh.frustumCulled = false;
    mesh.renderOrder = 4;
    group.add(mesh);
  }
  group.position.copy(CABLE.from).lerp(CABLE.to, 0.5);
  group.quaternion.setFromUnitVectors(new THREE.Vector3(0, 1, 0), way.normalize());
  return { mesh: group, on };
}

/** Lightning, made of thin quads that face the camera. */
export class Bolt {
  readonly mesh: THREE.Mesh<THREE.BufferGeometry, THREE.MeshBasicMaterial>;

  constructor() {
    const geometry = new THREE.BufferGeometry().setAttribute("position", new THREE.BufferAttribute(new Float32Array(9 * 6 * 60), 3));
    this.mesh = new THREE.Mesh(geometry, new THREE.MeshBasicMaterial({ color: 0xd9ecff, side: THREE.DoubleSide, transparent: true, depthWrite: false }));
    this.mesh.frustumCulled = false;
    this.mesh.visible = false;
    this.mesh.renderOrder = 7;
  }

  strike(target: THREE.Vector3, camera: THREE.Vector3): void {
    const corners: THREE.Vector3[] = [];
    const jump = (size: number) => (Math.random() - 0.5) * size;
    const branch = (from: THREE.Vector3, to: THREE.Vector3, width: number, steps: number, main: boolean) => {
      let last = from;
      for (let i = 1; i <= steps; i++) {
        const t = i / steps;
        const next = from.clone().lerp(to, t);
        if (t < 1) next.x += jump(5) * (1 - t) * (main ? 1 : 0.5) + jump(1.6);
        const side = camera.clone().sub(last).cross(next.clone().sub(last)).normalize().multiplyScalar(width * (1 - t * 0.45));
        const [a, b, c, d] = [last.clone().sub(side), last.clone().add(side), next.clone().sub(side), next.clone().add(side)];
        corners.push(a, b, c, b, d, c);
        if (main && i % 4 === 2) branch(next, next.clone().add(new THREE.Vector3(jump(22), -7 - Math.random() * 8, 0)), width * 0.4, 5, false);
        last = next;
      }
    };
    branch(target.clone().add(new THREE.Vector3(8, HEIGHT * 2.6, -4)), target, 0.17, 18, true);
    const places = this.mesh.geometry.getAttribute("position");
    places.array.fill(0);
    corners.slice(0, places.count).forEach((corner, i) => places.setXYZ(i, corner.x, corner.y, corner.z));
    places.needsUpdate = true;
  }
}
