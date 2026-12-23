import * as THREE from "three";
import { YARD, common, field, ground, motes, night, shared } from "./field";
import { HEIGHT, RADIUS, Silo, steel, works } from "./silos";
import type { Stage, World } from "./stage";
import { Bolt, cable, stream } from "./streams";
import type { Stream } from "./streams";
import { clamp, near, random, softDot, still } from "./tools";

// GrainWire as a place. A silo is a server, a circle in the field is a room, the lights in it are the people, and the
// streams are the MQTT connections that MqttWire carries. It is a picture of how GrainWire behaves; no server is involved.

const SILOS = [
  { x: -28.5, tint: [1, 0.5, 0.1] },
  { x: -9.5, tint: [0.06, 1, 0.46] },
  { x: 9.5, tint: [1, 0.16, 0.66] },
  { x: 28.5, tint: [0.5, 0.78, 1] },
] as const;
/** The silo that visitors can strike. */
export const STRUCK = 1;

/** Where each room is, how wide, which silo has it, and which takes over when that one is struck. */
const PLACES: readonly { x: number; z: number; radius: number; home: number; refuge?: number }[] = [
  { x: -27.5, z: -33, radius: 3.7, home: 0 },
  { x: 9, z: -13, radius: 2.8, home: 3 },
  { x: -10, z: -13, radius: 2.7, home: 0 },
  { x: 17.5, z: -25, radius: 3.4, home: 2 },
  { x: -13, z: -31, radius: 3.6, home: 1, refuge: 2 },
  { x: 11.5, z: -38, radius: 3.4, home: 3 },
  { x: -7.5, z: -22.5, radius: 2.2, home: 1, refuge: 0 },
  { x: 28, z: -38, radius: 4, home: 3 },
  { x: -20, z: -42, radius: 3.4, home: 1, refuge: 0 },
  { x: 8, z: -25, radius: 2.1, home: 2 },
];
/** The room that shows how an event travels. */
export const SHOWN = 0;

export type Step = "command" | "commit" | "event" | "done";

interface Room {
  x: number;
  z: number;
  radius: number;
  home: number;
  refuge: number;
  people: number;
  on: number;
  streams: Map<number, Stream>;
}

/** The people of every room: a light for each, and one in the middle for the room's own grain. */
function people(rooms: readonly Room[]) {
  const next = random(21);
  const places: number[] = [];
  const kinds: number[] = [];
  const links: number[] = [];
  const linkRooms: number[] = [];
  for (const [i, room] of rooms.entries()) {
    for (let k = 0; k < room.people; k++) {
      const turn = ((k + next() * 0.5) / room.people) * Math.PI * 2;
      const out = room.radius * (0.55 + next() * 0.32);
      const [x, z] = [room.x + Math.cos(turn) * out, room.z + Math.sin(turn) * out];
      places.push(x, 0.75 + next() * 0.4, z);
      kinds.push(i, 0.2 + next() * 0.6);
      links.push(x, 0.9, z, room.x, 1.5, room.z);
      linkRooms.push(i, 0, i, 1);
    }
    places.push(room.x, 1.55, room.z);
    kinds.push(i, 2);
  }
  const uniforms = { ...shared, uDot: { value: softDot() } };
  const find = `
    vec3 tint = vec3(0.);
    float on = 0.;
    for (int i = 0; i < ${rooms.length}; i++) if (abs(aRoom.x - float(i)) < .5) { tint = uTints[i]; on = uRooms[i].w; }`;
  const lights = new THREE.Points(
    new THREE.BufferGeometry().setAttribute("position", new THREE.Float32BufferAttribute(places, 3)).setAttribute("aRoom", new THREE.Float32BufferAttribute(kinds, 2)),
    new THREE.ShaderMaterial({
      uniforms,
      transparent: true,
      depthWrite: false,
      blending: THREE.AdditiveBlending,
      vertexShader: `${common}
        attribute vec2 aRoom;
        varying vec3 vColour;
        void main() {
          ${find}
          vec3 p = position;
          float wave = waves(p.xz), grain = step(1.5, aRoom.y);
          p.y += ground(p.xz) + wave * 1.1 + sin(uTime * 1.1 + aRoom.y * 70.) * .08;
          vec4 view = viewMatrix * vec4(p, 1.);
          float d = -view.z;
          vColour = mix(tint, vec3(1.), .28 + grain * .3) * on * (1. + wave * 2.5) * fade(d) * (1.1 + grain * (.5 + .3 * sin(uTime * 3.)));
          gl_PointSize = clamp(uScale * (.52 + aRoom.y * .3 + wave * .6) / d, 3., 150.);
          gl_Position = projectionMatrix * view;
        }`,
      fragmentShader: `
        uniform sampler2D uDot;
        varying vec3 vColour;
        void main() {
          float a = texture2D(uDot, gl_PointCoord).a, core = smoothstep(.17, .10, length(gl_PointCoord - .5));
          gl_FragColor = vec4(vColour * (a * .55 + core * .9), 1.);
        }`,
    }),
  );
  const lines = new THREE.LineSegments(
    new THREE.BufferGeometry().setAttribute("position", new THREE.Float32BufferAttribute(links, 3)).setAttribute("aRoom", new THREE.Float32BufferAttribute(linkRooms, 2)),
    new THREE.ShaderMaterial({
      uniforms,
      transparent: true,
      depthWrite: false,
      blending: THREE.AdditiveBlending,
      vertexShader: `${common}
        attribute vec2 aRoom;
        varying vec3 vColour;
        varying float vWay;
        void main() {
          ${find}
          vec3 p = position;
          float wave = waves(p.xz);
          p.y += ground(p.xz) + wave * 1.1;
          vWay = aRoom.y;
          vec4 view = viewMatrix * vec4(p, 1.);
          vColour = tint * on * (.30 + wave * 1.4) * fade(-view.z);
          gl_Position = projectionMatrix * view;
        }`,
      fragmentShader: `
        uniform float uTime;
        varying vec3 vColour;
        varying float vWay;
        void main() { gl_FragColor = vec4(vColour * (.6 + 2.6 * pow(fract(vWay * 1.5 - uTime * .8), 9.)), 1.); }`,
    }),
  );
  for (const object of [lights, lines]) {
    object.frustumCulled = false;
    object.renderOrder = 5;
  }
  return [lines, lights];
}

/** The grain inside the struck silo: a ball of light that keeps one room. */
function core() {
  const next = random(33);
  const count = 1500;
  const places = new Float32Array(count * 3);
  for (let i = 0; i < count; i++) {
    const height = 1 - (2 * (i + 0.5)) / count;
    const turn = i * 2.39996;
    const out = Math.sqrt(1 - height * height);
    places.set([Math.cos(turn) * out, height, Math.sin(turn) * out].map((v) => v * (next() < 0.8 ? 1 : 0.4 + next() * 0.5)), i * 3);
  }
  const uniforms = { ...shared, uDot: { value: softDot() }, uRun: { value: 0 }, uSend: { value: 0 }, uRefuse: { value: 0 } };
  const points = new THREE.Points(
    new THREE.BufferGeometry().setAttribute("position", new THREE.BufferAttribute(places, 3)),
    new THREE.ShaderMaterial({
      uniforms,
      transparent: true,
      depthWrite: false,
      blending: THREE.AdditiveBlending,
      vertexShader: `${common}
        uniform float uRun, uSend, uRefuse; // the grain at work, sending an event, and refusing a command
        varying vec3 vColour;
        void main() {
          float turn = uTime * .25, beat = pow(.5 + .5 * sin(uTime * 2.2), 6.);
          vec3 p = position;
          p.xz = mat2(cos(turn), -sin(turn), sin(turn), cos(turn)) * p.xz;
          float swell = sin(p.x * 4. + uTime) * sin(p.y * 5. - uTime * 1.3) * sin(p.z * 4. + uTime * .7);
          p *= 1.25 + swell * (.22 + uRun * .3) + beat * .07 - uRun * .16 + uSend * (.3 + .5 * fract(position.x * 91.7 + position.y * 57.3));
          vec4 view = modelViewMatrix * vec4(p, 1.);
          float d = -view.z, front = smoothstep(-1.6, 1.4, dot(normalize(cameraPosition - modelMatrix[3].xyz), p));
          vColour = mix(vec3(.05, .9, .45), vec3(.75, 1., .9), swell * .8 + beat * .5 + .15) * (.18 + front * .95) * smoothstep(.3, 1.2, d);
          vColour = mix(vColour * (1. + uRun * .8 + uSend * 1.4), vec3(1., .16, .10) * (.3 + front), uRefuse);
          gl_PointSize = clamp(uScale * (.075 + max(swell, 0.) * .10) / d, 2., 60.);
          gl_Position = projectionMatrix * view;
        }`,
      fragmentShader: `
        uniform sampler2D uDot;
        varying vec3 vColour;
        void main() { gl_FragColor = vec4(vColour * (texture2D(uDot, gl_PointCoord).a * .8 + smoothstep(.2, .1, length(gl_PointCoord - .5)) * .7), 1.); }`,
    }),
  );
  points.renderOrder = 5;
  return { points, uniforms };
}

export class DataField implements World {
  readonly silos: readonly Silo[];
  readonly rooms: readonly Room[];
  /** Whether the silo is struck. Set it before the first frame to show the field long after that. */
  stopped = false;
  /** Set for a field where every server is off. */
  asleep = false;
  /** Called with each step of an event on its way, and the place where it is. */
  travelled: (step: Step, count: number) => void = () => {};
  /** Called when the silo stops, when its rooms carry on elsewhere, and when it is back. */
  changed: (state: "struck" | "moved" | "back") => void = () => {};
  placed: (stage: Stage) => void = () => {};
  siloTapped: () => void = () => {};
  /** Where the packet of the shown event is. */
  readonly packet = new THREE.Vector3();

  private readonly bolt = new Bolt();
  private readonly grain: ReturnType<typeof core>;
  private readonly cableOn: { value: number };
  private time = 0;
  private struckAt = -99;
  private moved = true;
  private wave = 0;
  private count = 41;
  /** When the shown event left, or a negative number while there is none. */
  private sent = -1;
  private step: Step = "done";

  constructor(private readonly stage: Stage) {
    const { scene } = stage;
    const small = innerWidth < 760;
    const metal = steel();
    this.silos = SILOS.map(({ x, tint }) => new Silo(x, ground(x, YARD, 0) - 0.3, YARD, tint, metal));
    this.rooms = PLACES.map(({ x, z, radius, home, refuge }, i) => ({ x, z, radius, home, refuge: refuge ?? home, people: Math.round(4 + radius * 1.6 + (i % 3)), on: 1, streams: new Map() }));

    const yard = works(SILOS.map(({ x }) => x), metal);
    yard.position.set(0, ground(0, YARD, 0) - 0.3, YARD);
    const wire = cable();
    this.cableOn = wire.on;
    this.grain = core();
    this.grain.points.position.set(SILOS[STRUCK].x - 0.6, 7, YARD);
    scene.add(this.grain.points);
    scene.add(night(), field(small), motes(small ? 260 : 520), yard, wire.mesh, this.bolt.mesh, ...this.silos.map((silo) => silo.root), ...people(this.rooms));

    // The trunk line, from the visitor to the silos, and a stream from each room to its server.
    const white = new THREE.Vector3(0.5, 0.8, 1);
    scene.add(stream([[1.5, 16], [0.6, -4], [-1.2, -22], [0.4, -40], [0, YARD + 2]], 6.4, 26, white, { mixed: 1 }).mesh);
    for (const [i, room] of this.rooms.entries()) {
      for (const silo of new Set([room.home, room.refuge])) {
        const { x } = SILOS[silo]!;
        const foot = YARD + RADIUS + 0.35;
        const way: [number, number][] = [[room.x, room.z - room.radius * 0.9], [room.x + (x - room.x) * 0.22, room.z + (foot - room.z) * 0.45], [x + (i - 4) * 0.12, foot + 4], [x + (i - 4) * 0.12, foot]];
        const line = stream(way, 1.25, 6, new THREE.Vector3().copy(this.silos[silo]!.tint), { climb: 9 });
        room.streams.set(silo, line);
        scene.add(line.mesh);
      }
    }
  }

  /** Sends one event from the shown room: a command to its grain, a commit, and the event to everyone. */
  send(): void {
    if (this.sent >= 0) return;
    this.sent = this.time;
    this.count++;
    this.enter("command");
  }

  /** Shows on the grain in the silo what it does with a command. */
  work(what: "run" | "send" | "refuse"): void {
    const { uRun, uSend, uRefuse } = this.grain.uniforms;
    ({ run: uRun, send: uSend, refuse: uRefuse })[what].value = 1;
  }

  /** Sends a wave over the field. */
  ripple(x: number, z: number, reach: number): void {
    shared.uWaves.value[this.wave]!.set(x, z, shared.uTime.value, reach);
    this.wave = (this.wave + 1) % shared.uWaves.value.length;
  }

  /** Strikes the silo, or brings it back. */
  strike(): void {
    this.stopped = !this.stopped;
    if (this.stopped) {
      this.struckAt = this.time;
      this.moved = false;
      this.lightning(this.silos[STRUCK]!.root.position.clone().add(new THREE.Vector3(0, HEIGHT + 3.4, 0)));
    }
    this.changed(this.stopped ? "struck" : "back");
  }

  /** How many rooms a silo has now. */
  load(silo: number): number {
    return this.rooms.filter((room) => this.server(room) === silo).length;
  }

  tap(ray: THREE.Raycaster): void {
    if (ray.intersectObject(this.silos[STRUCK]!.target).length > 0) this.siloTapped();
    const place = this.under(ray.ray);
    if (place) this.ripple(place.x, place.z, 26);
  }

  update(dt: number, stage: Stage): void {
    this.time = stage.time;
    const { uTime, uScale, uFocus, uFlash, uHand, uRooms, uTints } = shared;
    uTime.value = still ? 40 : stage.time + 40;
    uScale.value = stage.scale;
    uFocus.value = stage.focus;
    const flash = this.time - this.struckAt;
    uFlash.value = flash > 1 ? 0 : Math.exp(-flash * 6) * (still ? 0.2 : 0.75 + 0.25 * Math.sin(flash * 60));
    this.bolt.mesh.visible = flash < 0.34;
    this.bolt.mesh.material.opacity = clamp(1 - flash / 0.36);

    const pointed = stage.hover ? this.under(stage.hover.ray) : undefined;
    if (pointed) uHand.value.lerp(new THREE.Vector2(pointed.x, pointed.z), uHand.value.y > 900 ? 1 : 1 - Math.exp(-9 * dt));

    if (!this.moved && this.stopped && flash > 2.2) {
      this.moved = true;
      this.changed("moved");
    }
    for (const [i, silo] of this.silos.entries()) {
      const { uOn, uLevel, uFall, uHit } = silo.wall.uniforms;
      const down = this.asleep || (this.stopped && i === STRUCK);
      uFall.value = down ? Math.min(flash, 6) : 0;
      uOn.value = near(uOn.value, down ? (flash < 0.5 ? 0.3 + Math.random() : 0) : 1, down ? 2.6 : 3, dt);
      uLevel.value = near(uLevel.value, 0.3 + 0.13 * this.load(i), 1.6, dt);
      uHit.value = near(uHit.value, 0, 3, dt);
    }
    for (const [i, room] of this.rooms.entries()) {
      const server = this.server(room);
      // A room whose server went away is dark until the next one has it.
      const lost = this.asleep || (this.stopped && room.home === STRUCK && server === STRUCK);
      const before = room.on;
      room.on = near(room.on, lost ? 0.05 : 1, 5, dt);
      if (this.stopped && before < 0.4 && room.on >= 0.4) this.ripple(room.x, room.z, room.radius * 1.7);
      uRooms.value[i]!.set(room.x, room.z, room.radius, room.on);
      uTints.value[i]!.lerp(this.silos[server]!.tint, 1 - Math.exp(-4 * dt));
      for (const [silo, line] of room.streams) line.uniforms.uOn.value = near(line.uniforms.uOn.value, silo === server && !lost ? 1 : 0, 4, dt);
    }
    this.cableOn.value = 1;
    const { uRun, uSend, uRefuse } = this.grain.uniforms;
    uRun.value = near(uRun.value, 0, 1.6, dt);
    uSend.value = near(uSend.value, 0, 1.9, dt);
    uRefuse.value = near(uRefuse.value, 0, 0.9, dt);
    this.travel();
  }

  private server(room: Room): number {
    const late = 1.1 + this.rooms.indexOf(room) * 0.12;
    return this.stopped && room.home === STRUCK && this.time - this.struckAt > late ? room.refuge : room.home;
  }

  /** Moves the shown event along: out for 1.1 seconds, a short stop in the grain, and back. */
  private travel(): void {
    if (this.sent < 0) return;
    const room = this.rooms[SHOWN]!;
    const line = room.streams.get(this.server(room))!;
    const { uPulse } = line.uniforms;
    const t = (this.time - this.sent) / 1.25;
    const go = (way: number) => {
      uPulse.value = way;
      this.packet.copy(line.at(clamp(way)));
      this.packet.y += ground(this.packet.x, this.packet.z, shared.uTime.value) + 0.6;
    };
    if (t < 1) go(0.02 + 0.9 * t * t * (3 - 2 * t));
    else if (t < 1.7) {
      if (this.step === "command") {
        this.silos[this.server(room)]!.wall.uniforms.uHit.value = 1;
        this.enter("commit");
      }
      uPulse.value = -1;
    } else if (t < 2.6) {
      if (this.step === "commit") this.enter("event");
      const k = (t - 1.7) / 0.9;
      go(0.92 - 0.92 * k * k * (3 - 2 * k));
    } else {
      uPulse.value = -1;
      this.sent = -1;
      this.ripple(room.x, room.z, room.radius * 1.35);
      this.enter("done");
    }
  }

  private enter(step: Step): void {
    this.step = step;
    this.travelled(step, this.count);
  }

  private lightning(target: THREE.Vector3): void {
    this.bolt.strike(target, this.stage.camera.position);
  }

  /** The place in the field that a ray hits. */
  private under(ray: THREE.Ray): THREE.Vector3 | undefined {
    const { origin, direction } = ray;
    if (direction.y > -0.012) return undefined;
    const place = new THREE.Vector3();
    let way = origin.y / -direction.y;
    for (let i = 0; i < 5; i++) {
      place.copy(origin).addScaledVector(direction, way);
      way = (origin.y - ground(place.x, place.z, shared.uTime.value)) / -direction.y;
    }
    return way > 0 && way < 95 ? place.copy(origin).addScaledVector(direction, way) : undefined;
  }
}
