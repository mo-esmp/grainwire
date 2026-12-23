import * as THREE from "three";
import { mergeGeometries } from "three/addons/utils/BufferGeometryUtils.js";

export type Point = readonly [number, number, number];

/** The visitor asked for less motion: nothing moves by itself, and changes happen at once. */
export const still = matchMedia("(prefers-reduced-motion: reduce)").matches;

export const clamp = (x: number, low = 0, high = 1) => Math.min(high, Math.max(low, x));
export const mix = (a: number, b: number, t: number) => a + (b - a) * t;
export const ease = (from: number, to: number, x: number) => {
  const t = clamp((x - from) / (to - from));
  return t * t * (3 - 2 * t);
};
/** Moves a towards b, at the same speed for any frame rate. */
export const near = (a: number, b: number, rate: number, dt: number) => mix(b, a, Math.exp(-rate * dt));

/** Random numbers that are the same on every visit. */
export function random(seed: number): () => number {
  let s = seed >>> 0;
  return () => {
    s = (s + 0x6d2b79f5) | 0;
    let t = Math.imul(s ^ (s >>> 15), 1 | s);
    t = (t + Math.imul(t ^ (t >>> 7), 61 | t)) ^ t;
    return ((t ^ (t >>> 14)) >>> 0) / 4294967296;
  };
}

const UP = new THREE.Vector3(0, 1, 0);

/** Collects coloured shapes and merges them, so that a whole object is one draw call. */
export class Shapes {
  private list: THREE.BufferGeometry[] = [];

  add(shape: THREE.BufferGeometry, colour: THREE.ColorRepresentation, at: Point = [0, 0, 0], turn: Point = [0, 0, 0], scale: Point = [1, 1, 1]): THREE.BufferGeometry {
    const geometry = shape.index ? shape.toNonIndexed() : shape.clone();
    const rotation = new THREE.Quaternion().setFromEuler(new THREE.Euler(...turn));
    geometry.applyMatrix4(new THREE.Matrix4().compose(new THREE.Vector3(...at), rotation, new THREE.Vector3(...scale)));
    for (const name of Object.keys(geometry.attributes)) {
      if (name !== "position" && name !== "normal") geometry.deleteAttribute(name);
    }
    const { r, g, b } = new THREE.Color(colour);
    const colours = new Float32Array(geometry.getAttribute("position").count * 3);
    for (let i = 0; i < colours.length; i += 3) colours.set([r, g, b], i);
    geometry.setAttribute("color", new THREE.BufferAttribute(colours, 3));
    this.list.push(geometry);
    return geometry;
  }

  /** A round bar from one point to another. */
  bar(from: Point, to: Point, radius: number, colour: THREE.ColorRepresentation, sides = 8): void {
    this.along(from, to, colour, (length) => new THREE.CylinderGeometry(radius, radius, length, sides, 1));
  }

  /** A bar with round ends, for arms and legs. */
  limb(from: Point, to: Point, radius: number, colour: THREE.ColorRepresentation): void {
    this.along(from, to, colour, (length) => new THREE.CapsuleGeometry(radius, length, 5, 12));
  }

  merge(): THREE.BufferGeometry {
    const merged = mergeGeometries(this.list);
    this.list = [];
    return merged;
  }

  private along(from: Point, to: Point, colour: THREE.ColorRepresentation, make: (length: number) => THREE.BufferGeometry): void {
    const way = new THREE.Vector3(...to).sub(new THREE.Vector3(...from));
    const geometry = make(way.length());
    geometry.translate(0, way.length() / 2, 0);
    geometry.applyQuaternion(new THREE.Quaternion().setFromUnitVectors(UP, way.normalize()));
    this.add(geometry, colour, from);
  }
}

/** A soft round spot, for glows and for flecks of snow. */
export function softDot(): THREE.CanvasTexture {
  const canvas = document.createElement("canvas");
  canvas.width = canvas.height = 128;
  const pen = canvas.getContext("2d")!;
  const spot = pen.createRadialGradient(64, 64, 0, 64, 64, 64);
  spot.addColorStop(0, "rgba(255,255,255,1)");
  spot.addColorStop(0.18, "rgba(255,255,255,.5)");
  spot.addColorStop(0.45, "rgba(255,255,255,.14)");
  spot.addColorStop(1, "rgba(255,255,255,0)");
  pen.fillStyle = spot;
  pen.fillRect(0, 0, 128, 128);
  return new THREE.CanvasTexture(canvas);
}

/** Smooth noise that repeats without a seam. */
export function noiseTexture(): THREE.DataTexture {
  const size = 256;
  const data = new Uint8Array(size * size * 4);
  const grids = [8, 16, 32, 64].map((cells, k) => ({ cells, values: Float32Array.from({ length: cells * cells }, random(40 + k)) }));
  const smooth = (t: number) => t * t * (3 - 2 * t);
  for (let y = 0; y < size; y++) {
    for (let x = 0; x < size; x++) {
      let sum = 0;
      let strength = 0.5;
      for (const { cells, values } of grids) {
        const px = (x / size) * cells;
        const py = (y / size) * cells;
        const i = Math.floor(px);
        const j = Math.floor(py);
        const at = (column: number, row: number) => values[(row % cells) * cells + (column % cells)]!;
        const a = smooth(px - i);
        const b = smooth(py - j);
        sum += strength * ((at(i, j) * (1 - a) + at(i + 1, j) * a) * (1 - b) + (at(i, j + 1) * (1 - a) + at(i + 1, j + 1) * a) * b);
        strength *= 0.5;
      }
      const value = Math.min(255, (sum / 0.9375) * 255);
      data.set([value, value, value, 255], (y * size + x) * 4);
    }
  }
  const texture = new THREE.DataTexture(data, size, size);
  texture.wrapS = texture.wrapT = THREE.RepeatWrapping;
  texture.minFilter = THREE.LinearMipmapLinearFilter;
  texture.magFilter = THREE.LinearFilter;
  texture.generateMipmaps = true;
  texture.needsUpdate = true;
  return texture;
}
