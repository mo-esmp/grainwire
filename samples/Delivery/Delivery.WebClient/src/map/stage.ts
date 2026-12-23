// The night map: draws the city, moves the camera, and keeps the labels at their places. The pages put riders, beacons
// and ways on it, and never touch the drawing itself.

import * as THREE from "three";
import type { GeoPoint } from "../delivery.contract";
import type { Spot } from "./city";
import { City } from "./city";
import { clock, ground } from "./ground";
import { Arc, Beacon, Rider, Way } from "./things";

/** Where the camera looks from: the place on the ground, how far away, how far around and how high. */
interface View {
  x: number;
  z: number;
  far: number;
  around: number;
  /** The angle above the ground, in radians. */
  high: number;
}

interface Label {
  element: HTMLElement;
  at: () => Spot;
  height: number;
}

const calm = matchMedia("(prefers-reduced-motion: reduce)");

/** The colours of the people and places on the map. */
export const COLORS = { courier: "#2bffa3", shop: "#ffb347", door: "#ff5fae", free: "#4aa8ff", way: "#2bffa3", wayToShop: "#ffb347" };

export class Stage {
  private readonly scene = new THREE.Scene();
  private readonly camera = new THREE.PerspectiveCamera(42, 1, 10, 9000);
  private readonly view: View = { x: 0, z: 0, far: 2600, around: 0.5, high: 0.72 };
  private goal: Partial<View> = {};
  /** What the camera follows until the visitor moves it. */
  private aim: (() => { spots: readonly Spot[]; far?: number } | undefined) | undefined;
  private turning = false;
  private held = false;
  private readonly labels = new Set<Label>();
  private readonly riders = new Set<Rider>();
  private readonly ways = new Set<Way>();
  private last = performance.now();
  private drawn = 0;
  private slow = 0;
  private ratio = Math.min(devicePixelRatio, 2);
  /** A click on the ground that was no drag. */
  onPick: ((spot: Spot) => void) | undefined;
  /** The visitor took the camera, or gave it back. */
  onHeld: ((held: boolean) => void) | undefined;

  private constructor(readonly city: City, private readonly renderer: THREE.WebGLRenderer, private readonly layer: HTMLElement) {
    this.scene.background = new THREE.Color().setRGB(0.012, 0.022, 0.06, THREE.SRGBColorSpace);
    this.scene.add(ground(city));
    this.listen(renderer.domElement);
    new ResizeObserver(() => this.resize()).observe(renderer.domElement);
    this.resize();
    renderer.setAnimationLoop((now) => this.frame(now));
  }

  /** Loads the map and starts to draw. Rejects when the browser has no WebGL. */
  static async open(canvas: HTMLCanvasElement, labels: HTMLElement): Promise<Stage> {
    const renderer = new THREE.WebGLRenderer({ canvas, antialias: true, powerPreference: "high-performance" });
    return new Stage(await City.load(), renderer, labels);
  }

  // ---- things on the map

  rider(at: GeoPoint, color: string, size: number, way?: Way): Rider {
    const rider = new Rider(this.city.spot(at), color, size, way);
    this.riders.add(rider);
    this.scene.add(rider.group);
    return rider;
  }

  way(color: string): Way {
    const way = new Way(color);
    this.ways.add(way);
    this.scene.add(way.mesh);
    return way;
  }

  beacon(at: GeoPoint, color: string, height?: number): Beacon {
    const beacon = new Beacon(this.city.spot(at), color, height);
    this.scene.add(beacon.group);
    return beacon;
  }

  arc(from: GeoPoint, to: GeoPoint, color: string): Arc {
    const arc = new Arc(this.city.spot(from), this.city.spot(to), color);
    this.scene.add(arc.line);
    return arc;
  }

  /** Puts an element over a place. The page fills it. */
  label(element: HTMLElement, at: () => Spot, height = 0): () => void {
    const label = { element, at, height };
    this.labels.add(label);
    element.classList.add("label");
    this.layer.append(element);
    return () => {
      this.labels.delete(label);
      element.remove();
    };
  }

  remove(thing: Rider | Way | Beacon | Arc): void {
    const object = "group" in thing ? thing.group : "mesh" in thing ? thing.mesh : thing.line;
    if (thing instanceof Rider) this.riders.delete(thing);
    if (thing instanceof Way) this.ways.delete(thing);
    this.scene.remove(object);
    object.traverse((part) => {
      if (part instanceof THREE.Mesh) {
        part.geometry.dispose();
        part.material.dispose();
      } else if (part instanceof THREE.Sprite) {
        part.material.dispose();
      }
    });
  }

  // ---- the camera

  /** Keeps places in view. Called for each picture, so what it returns may move. */
  follow(aim: () => { spots: readonly Spot[]; far?: number } | undefined, turning = false): void {
    this.aim = aim;
    this.turning = turning && !calm.matches;
    this.release();
  }

  /** Gives the camera back after the visitor moved it. */
  release(): void {
    if (!this.held) return;
    this.held = false;
    this.goal = {};
    this.onHeld?.(false);
  }

  private take(): void {
    if (this.held) return;
    this.held = true;
    this.goal = { ...this.view };
    this.onHeld?.(true);
  }

  private listen(canvas: HTMLCanvasElement): void {
    const pointers = new Map<number, { x: number; y: number }>();
    let moved = 0;
    canvas.addEventListener("pointerdown", (event) => {
      canvas.setPointerCapture(event.pointerId);
      pointers.set(event.pointerId, { x: event.clientX, y: event.clientY });
      moved = pointers.size > 1 ? 99 : 0;
    });
    canvas.addEventListener("pointermove", (event) => {
      const before = pointers.get(event.pointerId);
      if (!before) return;
      const now = { x: event.clientX, y: event.clientY };
      const [dx, dy] = [now.x - before.x, now.y - before.y];
      moved += Math.hypot(dx, dy);
      if (moved < 6) return;
      const other = [...pointers].find(([id]) => id !== event.pointerId)?.[1];
      pointers.set(event.pointerId, now);
      this.take();
      if (other) {
        const span = (point: { x: number; y: number }) => [Math.hypot(point.x - other.x, point.y - other.y), Math.atan2(point.y - other.y, point.x - other.x)] as const;
        const [wasFar, wasAngle] = span(before);
        const [far, angle] = span(now);
        this.zoom(wasFar / Math.max(1, far));
        this.goal.around = this.goal.around! + Math.atan2(Math.sin(angle - wasAngle), Math.cos(angle - wasAngle));
      } else if (event.buttons === 2 || event.shiftKey) {
        this.goal.around = this.goal.around! - dx * 0.005;
        this.goal.high = clamp(this.goal.high! + dy * 0.004, 0.3, 1.45);
      } else {
        const metres = this.view.far / canvas.clientHeight * 0.95;
        const [sin, cos] = [Math.sin(this.view.around), Math.cos(this.view.around)];
        const up = dy * metres / Math.sin(this.view.high);
        this.goal.x = clamp(this.goal.x! - dx * metres * cos - up * sin, -this.city.half[0], this.city.half[0]);
        this.goal.z = clamp(this.goal.z! + dx * metres * sin - up * cos, -this.city.half[1], this.city.half[1]);
      }
    });
    const up = (event: PointerEvent) => {
      if (!pointers.delete(event.pointerId) || moved >= 6 || event.type === "pointercancel" || event.button !== 0) return;
      const spot = this.spotAt(event.clientX, event.clientY);
      if (spot && this.city.holds(spot)) this.onPick?.(spot);
    };
    canvas.addEventListener("pointerup", up);
    canvas.addEventListener("pointercancel", up);
    canvas.addEventListener("contextmenu", (event) => event.preventDefault());
    canvas.addEventListener("wheel", (event) => {
      event.preventDefault();
      this.take();
      this.zoom(Math.exp(clamp(event.deltaY, -120, 120) * 0.0016));
    }, { passive: false });
    canvas.addEventListener("keydown", (event) => {
      const move = { ArrowLeft: [-1, 0], ArrowRight: [1, 0], ArrowUp: [0, -1], ArrowDown: [0, 1] }[event.key];
      if (!move && event.key !== "+" && event.key !== "-") return;
      event.preventDefault();
      this.take();
      if (!move) {
        this.zoom(event.key === "+" ? 0.8 : 1.25);
        return;
      }
      const [sin, cos] = [Math.sin(this.view.around), Math.cos(this.view.around)];
      this.goal.x = this.goal.x! + (move[0]! * cos + move[1]! * sin) * this.view.far * 0.12;
      this.goal.z = this.goal.z! + (move[1]! * cos - move[0]! * sin) * this.view.far * 0.12;
    });
  }

  private zoom(by: number): void {
    this.goal.far = clamp(this.goal.far! * by, 160, 4200);
  }

  /** The place on the ground under a point of the window. */
  spotAt(clientX: number, clientY: number): Spot | undefined {
    const box = this.renderer.domElement.getBoundingClientRect();
    const ray = new THREE.Raycaster();
    ray.setFromCamera(new THREE.Vector2(((clientX - box.left) / box.width) * 2 - 1, 1 - ((clientY - box.top) / box.height) * 2), this.camera);
    const hit = ray.ray.intersectPlane(new THREE.Plane(new THREE.Vector3(0, 1, 0), 0), new THREE.Vector3());
    return hit ? [hit.x, hit.z] : undefined;
  }

  /** Where a place is in the window, for a test that clicks on the map. */
  clientAt(point: GeoPoint): { x: number; y: number } {
    const [x, z] = this.city.spot(point);
    const at = new THREE.Vector3(x, 0, z).project(this.camera);
    const box = this.renderer.domElement.getBoundingClientRect();
    return { x: box.left + ((at.x + 1) / 2) * box.width, y: box.top + ((1 - at.y) / 2) * box.height };
  }

  // ---- drawing

  private resize(): void {
    const { clientWidth, clientHeight } = this.renderer.domElement;
    if (clientWidth === 0 || clientHeight === 0) return;
    this.renderer.setPixelRatio(this.ratio);
    this.renderer.setSize(clientWidth, clientHeight, false);
    this.camera.aspect = clientWidth / clientHeight;
    this.camera.updateProjectionMatrix();
  }

  private frame(now: number): void {
    // A reader who asked for less motion gets a calm map: a few pictures a second, and none of the waves.
    if (calm.matches && now - this.drawn < 180) return;
    const seconds = Math.min(0.25, (now - this.last) / 1000);
    this.last = now;
    this.drawn = now;
    if (!calm.matches) clock.value += seconds;
    for (const way of this.ways) way.step(calm.matches ? 9 : seconds);
    for (const rider of this.riders) rider.step(seconds);
    this.steer(seconds);
    this.renderer.render(this.scene, this.camera);
    this.lay();
    this.spare(seconds);
  }

  private steer(seconds: number): void {
    const { view } = this;
    if (!this.held) {
      const aim = this.aim?.();
      if (aim && aim.spots.length > 0) {
        const xs = aim.spots.map(([x]) => x);
        const zs = aim.spots.map(([, z]) => z);
        const [x, z] = [(Math.min(...xs) + Math.max(...xs)) / 2, (Math.min(...zs) + Math.max(...zs)) / 2];
        const spread = Math.hypot(Math.max(...xs) - Math.min(...xs), Math.max(...zs) - Math.min(...zs));
        const narrow = Math.max(1, 1.15 / this.free().aspect);
        this.goal = { x, z, far: aim.far ?? clamp(spread * 1.45 * narrow, 520, 3600), high: 0.82, ...(this.turning ? {} : { around: this.goal.around ?? view.around }) };
      }
      if (this.turning) view.around += seconds * 0.025;
    }
    const pull = calm.matches ? 1 : 1 - Math.exp(-seconds * (this.held ? 11 : 1.9));
    for (const key of ["x", "z", "far", "around", "high"] as const) {
      const goal = this.goal[key];
      if (goal !== undefined) view[key] += (goal - view[key]) * pull;
    }
    const flat = Math.cos(view.high) * view.far;
    this.camera.position.set(view.x + Math.sin(view.around) * flat, Math.sin(view.high) * view.far, view.z + Math.cos(view.around) * flat);
    this.camera.lookAt(view.x, 0, view.z);
    // The panel covers a part of the map: put what matters in the middle of the rest.
    const { width, height, shiftX, shiftY } = this.free();
    this.camera.setViewOffset(width, height, shiftX, shiftY, width, height);
  }

  /** The part of the map that the panels leave free. The style says how much they take. */
  private free(): { width: number; height: number; shiftX: number; shiftY: number; aspect: number } {
    const { clientWidth: width, clientHeight: height } = this.renderer.domElement;
    const style = getComputedStyle(this.layer);
    const left = Number.parseFloat(style.paddingLeft) || 0;
    const right = Number.parseFloat(style.paddingRight) || 0;
    const bottom = Number.parseFloat(style.paddingBottom) || 0;
    return { width, height, shiftX: (right - left) / 2, shiftY: bottom / 2, aspect: (width - left - right) / Math.max(1, height - bottom) };
  }

  private lay(): void {
    const { clientWidth: width, clientHeight: height } = this.renderer.domElement;
    const at = new THREE.Vector3();
    for (const { element, at: where, height: up } of this.labels) {
      const [x, z] = where();
      at.set(x, up, z).project(this.camera);
      const seen = at.z < 1 && Math.abs(at.x) < 1.1 && Math.abs(at.y) < 1.1;
      element.style.visibility = seen ? "visible" : "hidden";
      if (seen) element.style.transform = `translate(${((at.x + 1) / 2) * width}px, ${((1 - at.y) / 2) * height}px)`;
    }
  }

  /** Draws fewer pixels on a machine that cannot keep up. */
  private spare(seconds: number): void {
    if (calm.matches) return;
    this.slow = seconds > 0.034 ? this.slow + 1 : Math.max(0, this.slow - 2);
    if (this.slow > 40 && this.ratio > 0.6) {
      this.slow = 0;
      this.ratio = Math.max(0.6, this.ratio * 0.8);
      this.resize();
    }
  }
}

const clamp = (value: number, low: number, high: number) => Math.min(high, Math.max(low, value));
