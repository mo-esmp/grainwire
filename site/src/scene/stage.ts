import * as THREE from "three";
import { clamp, ease, mix, near, still } from "./tools";
import type { Point } from "./tools";

/** A place of the camera: where it is, what it looks at, its angle, and the distance at which it is sharp. */
export interface View {
  from: Point;
  to: Point;
  angle: number;
  focus: number;
}

/** What happens in the scene. */
export interface World {
  update(dt: number, stage: Stage): void;
  /** Runs when the camera is in place, so that labels can follow what they name. */
  placed?(stage: Stage): void;
  tap?(ray: THREE.Raycaster): void;
}

/**
 * One canvas behind the page and one camera, which travels as the page scrolls.
 * Each element in `stops` has a view; while the element is in the window the camera is there.
 */
export class Stage {
  readonly scene = new THREE.Scene();
  readonly camera = new THREE.PerspectiveCamera(30, 1, 0.1, 900);
  /** The stop where the camera is, such as 1.5 for halfway between the second and the third. */
  at = 0;
  time = 0;
  focus = 20;
  /** Pixels for one unit at a distance of one. */
  scale = 900;
  /** The line from the camera through the mouse, once there is a mouse. */
  hover: THREE.Raycaster | undefined;
  /** Set to draw frames by hand, for tests and pictures. */
  paused = false;

  private readonly gl: THREE.WebGLRenderer;
  private readonly look = new THREE.Vector3();
  private readonly pointer = new THREE.Vector2();
  private readonly lean = new THREE.Vector2();
  private width = 1;
  private height = 1;
  private sharpness = 1;

  constructor(
    private readonly canvas: HTMLCanvasElement,
    private readonly stops: readonly HTMLElement[],
    private readonly views: (portrait: boolean) => readonly View[],
  ) {
    this.gl = new THREE.WebGLRenderer({ canvas, antialias: false, powerPreference: "high-performance" });
  }

  start(world: World): void {
    this.fit();
    new ResizeObserver(() => this.fit()).observe(this.canvas);
    addEventListener("pointermove", (event) => {
      if (event.pointerType !== "mouse") return;
      this.pointer.set((event.clientX / innerWidth) * 2 - 1, 1 - (event.clientY / innerHeight) * 2);
      this.hover ??= new THREE.Raycaster();
    }, { passive: true });
    this.canvas.addEventListener("click", (event) => {
      const ray = new THREE.Raycaster();
      ray.setFromCamera(new THREE.Vector2((event.clientX / this.width) * 2 - 1, 1 - (event.clientY / this.height) * 2), this.camera);
      world.tap?.(ray);
    });
    this.frame(world, 2);

    let last = 0;
    let began = 0;
    const times: number[] = [];
    const loop = (now: number) => {
      const ms = last ? now - last : 16;
      last = now;
      began ||= now;
      if (!this.paused && !this.covered()) {
        if (now - began > 2500 && ms < 250) times.push(ms);
        if (times.length === 50) this.tune(times.splice(0));
        this.frame(world, Math.min(0.05, ms / 1000));
      }
      requestAnimationFrame(loop);
    };
    requestAnimationFrame(loop);
  }

  /** Moves the scene on by dt seconds and draws it. More than one second means: go to the end of every movement. */
  frame(world: World, dt: number): void {
    this.time += dt;
    const stop = this.stop();
    this.at = still || dt > 1 ? stop : near(this.at, stop, 7, dt);
    if (!still) this.lean.set(near(this.lean.x, this.pointer.x, 2.5, dt), near(this.lean.y, this.pointer.y, 2.5, dt));
    this.aim();
    this.hover?.setFromCamera(this.pointer, this.camera);
    world.update(dt, this);
    world.placed?.(this);
    this.gl.render(this.scene, this.camera);
  }

  /** Puts a label at a point of the scene. */
  pin(label: HTMLElement, point: THREE.Vector3, show: boolean): void {
    const { x, y, z } = point.clone().project(this.camera);
    const seen = show && z < 1 && Math.abs(x) < 1.1 && Math.abs(y) < 1.1;
    label.classList.toggle("on", seen);
    if (!seen) return;
    const left = (((x + 1) / 2) * this.width).toFixed(1);
    const top = (((1 - y) / 2) * this.height).toFixed(1);
    label.style.transform = `translate(${left}px,${top}px) translate(-50%,-100%)`;
  }

  /** Whether the page has scrolled past the scene, so that nobody sees it. */
  private covered(): boolean {
    return document.hidden || (this.stops.at(-1)?.getBoundingClientRect().bottom ?? 0) < 0;
  }

  /** A stop lasts as long as its element fills the middle of the window; between two stops the camera travels. */
  private stop(): number {
    const middle = innerHeight / 2;
    let end = -Infinity;
    for (const [i, element] of this.stops.entries()) {
      const { top, bottom, height } = element.getBoundingClientRect();
      const reach = Math.min(height, innerHeight) / 2;
      if (top + reach >= middle) return i === 0 ? 0 : i - 1 + (middle - end) / (top + reach - end);
      end = bottom - reach;
      if (end >= middle) return i;
    }
    return this.stops.length - 1;
  }

  private aim(): void {
    const views = this.views(this.width / this.height < 0.85);
    const i = Math.min(views.length - 1, Math.floor(this.at));
    const a = views[i]!;
    const b = views[Math.min(views.length - 1, i + 1)]!;
    const k = ease(0.12, 0.88, this.at - i);
    const { camera, look } = this;
    camera.position.set(...a.from).lerp(new THREE.Vector3(...b.from), k);
    look.set(...a.to).lerp(new THREE.Vector3(...b.to), k);
    // The camera leans a little towards the mouse.
    const distance = camera.position.distanceTo(look);
    camera.lookAt(look);
    camera.translateX(this.lean.x * distance * 0.035);
    camera.translateY(this.lean.y * distance * 0.02);
    camera.lookAt(look);
    camera.fov = mix(a.angle, b.angle, k);
    camera.updateProjectionMatrix();
    camera.updateMatrixWorld();
    this.focus = mix(a.focus, b.focus, k);
    this.scale = (this.height * this.gl.getPixelRatio()) / (2 * Math.tan((camera.fov * Math.PI) / 360));
  }

  private fit(): void {
    this.width = this.canvas.clientWidth || innerWidth;
    this.height = this.canvas.clientHeight || innerHeight;
    this.camera.aspect = this.width / this.height;
    this.gl.setPixelRatio(Math.min(devicePixelRatio || 1, this.width < 700 ? 2 : 1.75) * this.sharpness);
    this.gl.setSize(this.width, this.height, false);
  }

  /** Follows the typical time of a frame: a slower device gets fewer pixels, so that it stays smooth. */
  private tune(times: number[]): void {
    const typical = times.sort((a, b) => a - b)[25]!;
    const next = typical > 24 ? this.sharpness - 0.14 : typical < 13 ? this.sharpness + 0.05 : this.sharpness;
    if (clamp(next, 0.5, 1) === this.sharpness) return;
    this.sharpness = clamp(next, 0.5, 1);
    this.fit();
  }
}
