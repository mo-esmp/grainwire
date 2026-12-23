// What stands still on the map: the canals full of digits, the streets, the parks and the houses. Each is one mesh, so
// the whole city takes a handful of draw calls.

import * as THREE from "three";
import type { Area, City, Spot } from "./city";

/** The time in seconds, shared by every material that moves. */
export const clock = { value: 0 };

const FOG = /* glsl */ `
  varying float vFar;
  vec3 haze(vec3 color) { return mix(vec3(0.012, 0.022, 0.06), color, exp(-vFar * vFar * 0.000000032)); }`;
// What is flat on the ground is painted one layer over the other. From far above, the few centimetres between them are
// less than the depth of the picture can tell apart.
const LAYER = { depthTest: false, depthWrite: false };
const FAR = /* glsl */ `vFar = length((modelViewMatrix * vec4(position, 1.0)).xyz);`;

/** One geometry from areas, flat on the ground. */
function flat(areas: readonly Area[], y: number): THREE.BufferGeometry {
  const position: number[] = [];
  const index: number[] = [];
  for (const [border, ...holes] of areas) {
    const start = position.length / 3;
    const rings = [border!, ...holes].map((ring) => ring.map(([x, z]) => new THREE.Vector2(x, z)));
    for (const face of THREE.ShapeUtils.triangulateShape(rings[0]!, rings.slice(1))) index.push(...face.map((i) => i + start));
    for (const { x, y: z } of rings.flat()) position.push(x, y, z);
  }
  const geometry = new THREE.BufferGeometry();
  geometry.setAttribute("position", new THREE.Float32BufferAttribute(position, 3));
  geometry.setIndex(index);
  return geometry;
}

/** Bands of a width along lines. `along` counts the metres, `across` goes from -1 to 1. */
export function ribbon(lines: readonly { line: readonly Spot[]; width: number; y?: number; tint?: number }[]): THREE.BufferGeometry {
  const position: number[] = [];
  const band: number[] = [];
  const index: number[] = [];
  for (const { line, width, y = 0, tint = 0 } of lines) {
    let along = 0;
    for (const [i, [x, z]] of line.entries()) {
      const before = line[i - 1] ?? line[i]!;
      const after = line[i + 1] ?? line[i]!;
      const [ax, az] = unit(x - before[0], z - before[1]);
      const [bx, bz] = unit(after[0] - x, after[1] - z);
      const [dx, dz] = unit(ax + bx, az + bz);
      // Wider in a bend, so that the band keeps its width.
      const bend = Math.min(2, 1 / Math.max(0.5, Math.abs(dx * (bx || ax) + dz * (bz || az))));
      along += Math.hypot(x - before[0], z - before[1]);
      const reach = (width / 2) * bend;
      const n = position.length / 3;
      position.push(x - dz * reach, y, z + dx * reach, x + dz * reach, y, z - dx * reach);
      band.push(along, -1, tint, along, 1, tint);
      if (i > 0) index.push(n - 2, n - 1, n, n - 1, n + 1, n);
    }
  }
  const geometry = new THREE.BufferGeometry();
  geometry.setAttribute("position", new THREE.Float32BufferAttribute(position, 3));
  geometry.setAttribute("band", new THREE.Float32BufferAttribute(band, 3));
  geometry.setIndex(index);
  return geometry;
}

function unit(x: number, z: number): Spot {
  const length = Math.hypot(x, z);
  return length === 0 ? [0, 0] : [x / length, z / length];
}

/** A picture with a 0 and a 1 beside each other. */
function digits(): THREE.Texture {
  const canvas = document.createElement("canvas");
  canvas.width = 128;
  canvas.height = 64;
  const pen = canvas.getContext("2d")!;
  pen.fillStyle = "#fff";
  pen.font = "600 58px ui-monospace, Menlo, Consolas, monospace";
  pen.textAlign = "center";
  pen.textBaseline = "middle";
  pen.fillText("0", 32, 34);
  pen.fillText("1", 96, 34);
  const texture = new THREE.CanvasTexture(canvas);
  texture.generateMipmaps = true;
  texture.minFilter = THREE.LinearMipmapLinearFilter;
  return texture;
}

function water(city: City): THREE.Object3D {
  const material = new THREE.ShaderMaterial({
    side: THREE.DoubleSide, ...LAYER,
    uniforms: { time: clock, digits: { value: digits() } },
    vertexShader: /* glsl */ `varying vec2 vAt; varying float vFar; void main() { vAt = position.xz; ${FAR} gl_Position = projectionMatrix * modelViewMatrix * vec4(position, 1.0); }`,
    fragmentShader: /* glsl */ `
      uniform float time; uniform sampler2D digits; varying vec2 vAt; ${FOG}
      float hash(vec2 p) { return fract(sin(dot(p, vec2(127.1, 311.7))) * 43758.5453); }
      float noise(vec2 p) { vec2 i = floor(p), f = fract(p); f = f * f * (3.0 - 2.0 * f);
        return mix(mix(hash(i), hash(i + vec2(1, 0)), f.x), mix(hash(i + vec2(0, 1)), hash(i + vec2(1, 1)), f.x), f.y); }
      void main() {
        // Waves of light go through the water, and it is made of digits that change now and then.
        float wave = noise(vAt * 0.012 + vec2(time * 0.16, -time * 0.11)) * 0.65 + noise(vAt * 0.045 - time * 0.22) * 0.35;
        vec2 at = vAt / vec2(6.4, 8.0) + vec2(0.0, time * 0.12);
        vec2 cell = floor(at);
        float one = step(0.5, hash(cell + floor(time * 0.35 + hash(cell) * 7.0)));
        vec2 inside = fract(at);
        float ink = texture2D(digits, vec2((inside.x + one) * 0.5, 1.0 - inside.y), -0.6).a;
        float bright = smoothstep(0.38, 0.78, wave) * (0.35 + 0.65 * hash(cell + 3.1));
        vec3 color = mix(vec3(0.012, 0.11, 0.34), vec3(0.03, 0.36, 0.82), wave);
        color += ink * mix(vec3(0.05, 0.35, 1.0), vec3(0.25, 0.95, 1.0), bright) * (0.3 + bright * 1.5) * smoothstep(4400.0, 900.0, vFar);
        gl_FragColor = vec4(haze(color), 1.0);
      }`,
  });
  const group = new THREE.Group();
  group.add(new THREE.Mesh(flat(city.water, 0.2), material));
  // A thin bright line where the water meets the quay.
  const quays = city.water.flat().map((ring) => ({ line: [...ring, ring[0]!], width: 1.7, y: 0.7 }));
  group.add(new THREE.Mesh(ribbon(quays), new THREE.ShaderMaterial({
    side: THREE.DoubleSide, ...LAYER,
    vertexShader: /* glsl */ `varying float vFar; void main() { ${FAR} gl_Position = projectionMatrix * modelViewMatrix * vec4(position, 1.0); }`,
    fragmentShader: /* glsl */ `${FOG} void main() { gl_FragColor = vec4(haze(vec3(0.08, 0.72, 1.0)), 1.0); }`,
  })));
  return group;
}

const WIDTH = [11, 8, 5.5, 4.5, 3.2];

function streets(city: City): THREE.Object3D {
  const lines = city.streets.filter(({ tunnel }) => !tunnel).map(({ line, kind, bridge }) => ({ line, width: WIDTH[kind]! + (bridge ? 2.5 : 0), y: bridge ? 1.6 : 1, tint: kind + (bridge ? 10 : 0) }));
  return new THREE.Mesh(ribbon(lines), new THREE.ShaderMaterial({
    uniforms: { time: clock },
    side: THREE.DoubleSide, ...LAYER,
    vertexShader: /* glsl */ `attribute vec3 band; varying vec3 vBand; varying float vFar; void main() { vBand = band; ${FAR} gl_Position = projectionMatrix * modelViewMatrix * vec4(position, 1.0); }`,
    fragmentShader: /* glsl */ `
      uniform float time; varying vec3 vBand; ${FOG}
      void main() {
        float bridge = step(9.5, vBand.z);
        float kind = vBand.z - bridge * 10.0;
        float side = abs(vBand.y);
        vec3 color = kind < 0.5 ? vec3(0.3, 0.42, 0.78) : kind < 1.5 ? vec3(0.2, 0.31, 0.64) : vec3(0.12, 0.2, 0.45);
        color *= 1.0 - 0.45 * smoothstep(0.3, 1.0, side);
        // Street lamps on both sides, one every 26 metres. From far away they run together into a warm line.
        float lamp = abs(fract(vBand.x / 26.0 + step(0.0, vBand.y) * 0.5) - 0.5) * 26.0;
        float near = exp(-lamp * lamp * 0.09) * smoothstep(0.1, 0.7, side) * 1.25;
        color = mix(color, color * 0.6, smoothstep(700.0, 2000.0, vFar) * (1.0 - bridge));
        color += vec3(1.0, 0.56, 0.2) * mix(near, 0.5, smoothstep(700.0, 2000.0, vFar)) * (kind < 2.5 ? 1.0 : 0.55) * (1.0 - bridge * 0.5);
        // Lights of the traffic: white one way, red the other.
        if (kind < 1.5) {
          float way = vBand.y > 0.0 ? 1.0 : -1.0;
          float at = fract(vBand.x / 70.0 - way * time * 0.16);
          float light = smoothstep(0.06, 0.0, at) * smoothstep(0.42, 0.1, abs(side - 0.45));
          color += light * (way > 0.0 ? vec3(1.0, 0.92, 0.72) : vec3(1.0, 0.16, 0.2)) * 1.2;
        }
        color = mix(color, color * 1.5 + vec3(0.02, 0.1, 0.12), bridge);
        gl_FragColor = vec4(haze(color), 1.0);
      }`,
  }));
}

function parks(city: City): THREE.Object3D {
  const group = new THREE.Group();
  group.add(new THREE.Mesh(flat(city.parks, 0.35), new THREE.ShaderMaterial({
    side: THREE.DoubleSide, ...LAYER,
    vertexShader: /* glsl */ `varying vec2 vAt; varying float vFar; void main() { vAt = position.xz; ${FAR} gl_Position = projectionMatrix * modelViewMatrix * vec4(position, 1.0); }`,
    fragmentShader: /* glsl */ `
      varying vec2 vAt; ${FOG}
      void main() {
        vec2 cell = fract(vAt / 7.0) - 0.5;
        float dot = smoothstep(0.17, 0.05, length(cell)) * smoothstep(2200.0, 300.0, vFar);
        gl_FragColor = vec4(haze(vec3(0.008, 0.06, 0.055) + dot * vec3(0.05, 0.6, 0.36)), 1.0);
      }`,
  })));
  group.add(new THREE.Mesh(ribbon(city.rails.map((line) => ({ line, width: 3, y: 0.9 }))), new THREE.ShaderMaterial({
    side: THREE.DoubleSide, ...LAYER,
    vertexShader: /* glsl */ `attribute vec3 band; varying vec3 vBand; varying float vFar; void main() { vBand = band; ${FAR} gl_Position = projectionMatrix * modelViewMatrix * vec4(position, 1.0); }`,
    fragmentShader: /* glsl */ `varying vec3 vBand; ${FOG} void main() { gl_FragColor = vec4(haze(vec3(0.16, 0.12, 0.3) * (0.4 + 0.6 * step(0.5, fract(vBand.x / 6.0)))), 1.0); }`,
  })));
  return group;
}

/** The houses, as dark glass with a few lit windows. */
function houses(city: City): THREE.Object3D {
  const position: number[] = [];
  const wall: number[] = [];
  const index: number[] = [];
  for (const [n, outline] of city.houses.entries()) {
    const seed = (Math.sin(n * 12.9898) * 43758.5453) % 1;
    const random = Math.abs(seed);
    const box = new THREE.Box2().setFromPoints(outline.map(([x, z]) => new THREE.Vector2(x, z))).getSize(new THREE.Vector2());
    const height = (Math.min(box.x, box.y) > 45 ? 13 : 8) + random * 8;
    let along = 0;
    // The rings go around either way; the walls are drawn from both sides.
    for (const [i, a] of outline.entries()) {
      const b = outline[(i + 1) % outline.length]!;
      const length = Math.hypot(b[0] - a[0], b[1] - a[1]);
      const start = position.length / 3;
      position.push(a[0], 0, a[1], b[0], 0, b[1], a[0], height, a[1], b[0], height, b[1]);
      wall.push(along, 0, random, along + length, 0, random, along, height, random, along + length, height, random);
      index.push(start, start + 1, start + 2, start + 1, start + 3, start + 2);
      along += length;
    }
    const start = position.length / 3;
    const ring = outline.map(([x, z]) => new THREE.Vector2(x, z));
    for (const face of THREE.ShapeUtils.triangulateShape(ring, [])) index.push(...face.map((i) => i + start));
    for (const { x, y } of ring) {
      position.push(x, height, y);
      wall.push(-1, height, random);
    }
  }
  const geometry = new THREE.BufferGeometry();
  geometry.setAttribute("position", new THREE.Float32BufferAttribute(position, 3));
  geometry.setAttribute("wall", new THREE.Float32BufferAttribute(wall, 3));
  geometry.setIndex(index);
  return new THREE.Mesh(geometry, new THREE.ShaderMaterial({
    uniforms: { time: clock },
    side: THREE.DoubleSide,
    vertexShader: /* glsl */ `attribute vec3 wall; varying vec3 vWall; varying float vFar; void main() { vWall = wall; ${FAR} gl_Position = projectionMatrix * modelViewMatrix * vec4(position, 1.0); }`,
    fragmentShader: /* glsl */ `
      uniform float time; varying vec3 vWall; ${FOG}
      float hash(vec2 p) { return fract(sin(dot(p, vec2(41.3, 289.1))) * 43758.5453); }
      void main() {
        vec3 color;
        if (vWall.x < 0.0) {
          color = mix(vec3(0.03, 0.055, 0.135), vec3(0.055, 0.1, 0.22), vWall.z);
        } else {
          color = vec3(0.02, 0.036, 0.09) + vec3(0.03, 0.07, 0.16) * (vWall.y / 16.0);
          vec2 at = vec2(vWall.x / 2.1, vWall.y / 2.9);
          vec2 cell = floor(at);
          vec2 inside = fract(at);
          float lit = step(0.68, hash(cell + vWall.z * 91.0));
          float glass = step(0.24, inside.x) * step(inside.x, 0.76) * step(0.22, inside.y) * step(inside.y, 0.8);
          vec3 lamp = hash(cell * 1.7 + vWall.z) > 0.8 ? vec3(0.2, 0.75, 1.0) : vec3(1.0, 0.66, 0.3);
          color += glass * (lit * lamp * 1.25 + vec3(0.02, 0.04, 0.08)) * smoothstep(4200.0, 700.0, vFar);
        }
        gl_FragColor = vec4(haze(color), 1.0);
      }`,
  }));
}

/** Everything that stands still. */
export function ground(city: City): THREE.Group {
  const group = new THREE.Group();
  const floor = new THREE.Mesh(new THREE.PlaneGeometry(city.half[0] * 6, city.half[1] * 8).rotateX(-Math.PI / 2), new THREE.ShaderMaterial({
    uniforms: { extent: { value: new THREE.Vector2(...city.half) } },
    vertexShader: /* glsl */ `varying vec2 vAt; varying float vFar; void main() { vAt = position.xz; ${FAR} gl_Position = projectionMatrix * modelViewMatrix * vec4(position, 1.0); }`,
    fragmentShader: /* glsl */ `
      uniform vec2 extent; varying vec2 vAt; ${FOG}
      void main() {
        vec2 over = max(abs(vAt) - extent, 0.0);
        float beyond = length(over);
        // Beyond the map there is only a grid of points.
        vec2 cell = fract(vAt / 40.0) - 0.5;
        float dot = smoothstep(0.1, 0.03, length(cell)) * smoothstep(1.0, 60.0, beyond) * smoothstep(2600.0, 100.0, beyond);
        gl_FragColor = vec4(haze(mix(vec3(0.026, 0.044, 0.105), vec3(0.012, 0.022, 0.06), smoothstep(0.0, 200.0, beyond)) + dot * vec3(0.08, 0.5, 1.0)), 1.0);
      }`,
  }));
  floor.position.y = -0.5;
  (floor.material as THREE.ShaderMaterial).setValues(LAYER);
  for (const [order, layer] of [floor, parks(city), water(city), streets(city), houses(city)].entries()) {
    layer.traverse((part) => {
      if (part instanceof THREE.Mesh) part.renderOrder = order - 5;
    });
    group.add(layer);
  }
  return group;
}
