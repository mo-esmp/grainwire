// What moves on the map or comes and goes: the way of a courier, the couriers, and the places with a light over them.

import * as THREE from "three";
import type { Spot } from "./city";
import { distance, Path } from "./city";
import { clock, ribbon } from "./ground";

/** The way a courier is on: a bright band with light running along it. What is behind the courier fades. */
export class Way {
  readonly mesh: THREE.Mesh<THREE.BufferGeometry, THREE.ShaderMaterial>;
  path: Path | undefined;

  constructor(color: string) {
    this.mesh = new THREE.Mesh(new THREE.BufferGeometry(), new THREE.ShaderMaterial({
      uniforms: { time: clock, color: { value: new THREE.Color(color) }, done: { value: 0 }, shown: { value: 0 } },
      transparent: true, depthTest: false, depthWrite: false, side: THREE.DoubleSide, blending: THREE.AdditiveBlending,
      vertexShader: /* glsl */ `attribute vec3 band; varying vec3 vBand; void main() { vBand = band; gl_Position = projectionMatrix * modelViewMatrix * vec4(position, 1.0); }`,
      fragmentShader: /* glsl */ `
        uniform float time, done, shown; uniform vec3 color; varying vec3 vBand;
        void main() {
          float side = abs(vBand.y);
          float core = smoothstep(0.42, 0.2, side);
          float glow = pow(1.0 - side, 2.0) * 0.4;
          float run = smoothstep(0.55, 1.0, fract(vBand.x / 90.0 - time * 0.9));
          float ahead = smoothstep(done - 4.0, done + 4.0, vBand.x);
          float light = (core * (0.62 + run) + glow) * mix(0.16, 1.0, ahead) * step(vBand.x, shown);
          gl_FragColor = vec4(color * light, 1.0);
        }`,
    }));
    this.mesh.frustumCulled = false;
    this.mesh.renderOrder = 5;
    this.mesh.visible = false;
  }

  /** Shows a way, or none. A new way draws itself from its start. */
  set(line: readonly Spot[] | undefined): void {
    this.path = line && line.length > 1 ? new Path(line) : undefined;
    this.mesh.visible = this.path !== undefined;
    if (!this.path) return;
    this.mesh.geometry.dispose();
    this.mesh.geometry = ribbon([{ line: this.path.line, width: 22, y: 2.5 }]);
    this.uniform("done", 0);
    this.uniform("shown", 0);
  }

  done(metres: number): void {
    this.uniform("done", metres);
  }

  step(seconds: number): void {
    const shown = this.mesh.material.uniforms["shown"]!;
    if (this.path && shown.value < this.path.length) shown.value += seconds * Math.max(900, this.path.length);
  }

  private uniform(name: string, value: number): void {
    this.mesh.material.uniforms[name]!.value = value;
  }
}

/** A soft round light. */
function glow(): THREE.Texture {
  const canvas = document.createElement("canvas");
  canvas.width = canvas.height = 128;
  const pen = canvas.getContext("2d")!;
  const light = pen.createRadialGradient(64, 64, 0, 64, 64, 64);
  light.addColorStop(0, "rgba(255,255,255,1)");
  light.addColorStop(0.16, "rgba(255,255,255,0.95)");
  light.addColorStop(0.24, "rgba(255,255,255,0.4)");
  light.addColorStop(1, "rgba(255,255,255,0)");
  pen.fillStyle = light;
  pen.fillRect(0, 0, 128, 128);
  return new THREE.CanvasTexture(canvas);
}
let light: THREE.Texture | undefined;

/** How long a courier takes on the map from one position to the next. The phone sends one a second. */
const STEP = 1.05;

/**
 * A courier on the map. The phone says once a second where they are; in between, the light goes on along the way at the
 * same speed. After a gap (a tunnel) it hurries to where they are now.
 */
export class Rider {
  readonly group = new THREE.Group();
  private readonly dot: THREE.Sprite;
  private readonly halo: THREE.Sprite;
  private from: Spot;
  private to: Spot;
  private fromMetres = 0;
  private toMetres = 0;
  private onWay = false;
  private part = 1;
  private pace = STEP;
  at: Spot;

  constructor(at: Spot, color: string, size: number, private readonly way?: Way) {
    this.at = this.from = this.to = at;
    light ??= glow();
    const make = (scale: number, opacity: number, tint: string) => {
      const sprite = new THREE.Sprite(new THREE.SpriteMaterial({ map: light!, color: tint, transparent: true, opacity, depthTest: false, depthWrite: false, blending: THREE.AdditiveBlending }));
      sprite.scale.setScalar(scale);
      sprite.renderOrder = 8;
      return sprite;
    };
    this.halo = make(size * 3.4, 0.55, color);
    this.dot = make(size, 1, "#ffffff");
    this.group.add(this.halo, this.dot);
    this.place();
  }

  /** The phone said where the courier is. */
  move(to: Spot): void {
    if (this.part >= 1 && distance(this.to, to) < 0.5) return;
    const far = distance(this.at, to);
    const path = this.way?.path;
    this.onWay = false;
    if (path) {
      const start = path.find(this.at, this.toMetres);
      const end = path.find(to, start.metres);
      // Off the way, or back along it: straight there.
      if (start.off < 30 && end.off < 30 && end.metres >= start.metres) {
        this.fromMetres = start.metres;
        this.toMetres = end.metres;
        this.onWay = true;
      }
    }
    this.from = this.at;
    this.to = to;
    this.part = 0;
    this.pace = far > 180 ? 0.9 : STEP;
  }

  /** The way changed under the courier. */
  rerouted(): void {
    this.toMetres = 0;
    this.onWay = false;
  }

  look(color: string, strength: number): void {
    (this.halo.material as THREE.SpriteMaterial).color.set(color);
    this.halo.material.opacity = 0.55 * strength;
    this.dot.material.opacity = strength;
  }

  step(seconds: number): void {
    if (this.part < 1) {
      this.part = Math.min(1, this.part + seconds / this.pace);
      if (this.onWay && this.way?.path) {
        const metres = this.fromMetres + (this.toMetres - this.fromMetres) * this.part;
        this.at = this.way.path.at(metres);
        this.way.done(metres);
      } else {
        this.at = [this.from[0] + (this.to[0] - this.from[0]) * this.part, this.from[1] + (this.to[1] - this.from[1]) * this.part];
      }
      this.place();
    }
    this.halo.material.rotation = clock.value;
  }

  private place(): void {
    this.group.position.set(this.at[0], 7, this.at[1]);
  }
}

/** A place with a beam of light over it and rings that spread around it. */
export class Beacon {
  readonly group = new THREE.Group();

  constructor(readonly at: Spot, color: string, height = 130) {
    const uniforms = { time: clock, color: { value: new THREE.Color(color) } };
    const beam = new THREE.Mesh(new THREE.CylinderGeometry(3.2, 3.2, height, 16, 1, true).translate(0, height / 2, 0), new THREE.ShaderMaterial({
      uniforms, transparent: true, depthWrite: false, depthTest: false, side: THREE.DoubleSide, blending: THREE.AdditiveBlending,
      vertexShader: /* glsl */ `varying float vUp; void main() { vUp = uv.y; gl_Position = projectionMatrix * modelViewMatrix * vec4(position, 1.0); }`,
      fragmentShader: /* glsl */ `uniform vec3 color; varying float vUp; void main() { gl_FragColor = vec4(color * pow(1.0 - vUp, 1.6) * 0.75, 1.0); }`,
    }));
    const rings = new THREE.Mesh(new THREE.PlaneGeometry(130, 130).rotateX(-Math.PI / 2).translate(0, 3, 0), new THREE.ShaderMaterial({
      uniforms, transparent: true, depthWrite: false, depthTest: false, side: THREE.DoubleSide, blending: THREE.AdditiveBlending,
      vertexShader: /* glsl */ `varying vec2 vAt; void main() { vAt = uv * 2.0 - 1.0; gl_Position = projectionMatrix * modelViewMatrix * vec4(position, 1.0); }`,
      fragmentShader: /* glsl */ `
        uniform float time; uniform vec3 color; varying vec2 vAt;
        void main() {
          float off = length(vAt);
          float ring = fract(time * 0.42);
          float again = fract(time * 0.42 + 0.5);
          float light = smoothstep(0.05, 0.0, abs(off - ring)) * (1.0 - ring) + smoothstep(0.05, 0.0, abs(off - again)) * (1.0 - again);
          gl_FragColor = vec4(color * (light * 0.9 + smoothstep(0.16, 0.08, off)), 1.0);
        }`,
    }));
    beam.renderOrder = rings.renderOrder = 6;
    this.group.add(rings, beam);
    this.group.position.set(at[0], 0, at[1]);
  }
}

/** An arc of light from a shop to a door, for an order on the city screen. */
export class Arc {
  readonly line: THREE.Mesh<THREE.TubeGeometry, THREE.ShaderMaterial>;

  constructor(from: Spot, to: Spot, color: string) {
    const far = distance(from, to);
    const curve = new THREE.QuadraticBezierCurve3(
      new THREE.Vector3(from[0], 4, from[1]), new THREE.Vector3((from[0] + to[0]) / 2, 40 + far * 0.5, (from[1] + to[1]) / 2), new THREE.Vector3(to[0], 4, to[1]));
    this.line = new THREE.Mesh(new THREE.TubeGeometry(curve, 48, 2, 5), new THREE.ShaderMaterial({
      uniforms: { time: clock, color: { value: new THREE.Color(color) } },
      transparent: true, depthWrite: false, depthTest: false, blending: THREE.AdditiveBlending,
      vertexShader: /* glsl */ `varying float vAlong; void main() { vAlong = uv.x; gl_Position = projectionMatrix * modelViewMatrix * vec4(position, 1.0); }`,
      fragmentShader: /* glsl */ `uniform float time; uniform vec3 color; varying float vAlong; void main() { gl_FragColor = vec4(color * (0.16 + 0.95 * smoothstep(0.7, 1.0, fract(vAlong - time * 0.35))), 1.0); }`,
    }));
    this.line.renderOrder = 4;
    this.line.frustumCulled = false;
  }
}
