import * as THREE from "three";
import { RoomEnvironment } from "three/addons/environments/RoomEnvironment.js";
import { Chess } from "chess.js";
import type { Color, PieceSymbol, Square } from "chess.js";
import { lathe, shapes } from "./pieces";

// What the demo shows: two boards on a table, the room between them, and a wire to each.
// It knows no rules. demo.ts decides what happens and calls it.

export const colours = { sent: 0xffffff, ok: 0x19f2a6, presence: 0x17c2d6, refused: 0xff5a4f };

const GLOW = 0.5;
const GRAIN = 0x08d98c;

type Paint = "light" | "dark" | "frame" | "w" | "b" | "last";

interface Man {
  mesh: THREE.Mesh;
  type: PieceSymbol;
  color: Color;
}

export interface Board {
  colour: Color;
  name: string;
  online: boolean;
  /** The position it shows, which is behind the room's while its player is away. */
  fen: string;
  men: Map<Square, Man>;
  group: THREE.Group;
  top: THREE.Group;
  paints: Record<Paint, THREE.MeshPhysicalMaterial>;
  full: Record<Paint, THREE.Color>;
  tiles: Map<Square, { mesh: THREE.Mesh; base: THREE.Material }>;
  ring: THREE.Mesh<THREE.BufferGeometry, THREE.MeshBasicMaterial>;
  marks: THREE.Mesh[];
  lamp: THREE.Mesh<THREE.BufferGeometry, THREE.MeshBasicMaterial>;
  power: number;
  wire: Wire;
}

interface Wire {
  mesh: THREE.Mesh<THREE.BufferGeometry, THREE.MeshStandardMaterial>;
  plug: THREE.Mesh;
  socket: THREE.Mesh;
  /** 0 when plugged in, 1 when it lies on the table. */
  out: number;
  start: THREE.Vector3;
  end: THREE.Vector3;
  away: THREE.Vector3;
  side: THREE.Vector3;
  curve: THREE.CatmullRomCurve3;
}

interface Tween {
  t: number;
  ms: number;
  step: (k: number) => void;
  done: () => void;
}

const squareAt = (file: number, rank: number) => `${"abcdefgh"[file]}${rank + 1}` as Square;
const place = (square: Square) => new THREE.Vector3(square.charCodeAt(0) - 100.5, 0, 4.5 - Number(square[1]));
const ease = (t: number) => (t < 0.5 ? 2 * t * t : 1 - (2 - 2 * t) ** 2 / 2);

export class Scene {
  readonly ada: Board;
  readonly ben: Board;
  readonly boards: readonly [Board, Board];

  private readonly renderer: THREE.WebGLRenderer;
  private readonly scene = new THREE.Scene();
  private readonly fog = new THREE.Fog(0x071634, 34, 62);
  private readonly camera = new THREE.PerspectiveCamera(27, 2, 1, 120);
  private readonly steel = new THREE.MeshStandardMaterial({ color: 0x9fb4cf, roughness: 0.28, metalness: 0.95 });
  private readonly grainPaint = new THREE.MeshStandardMaterial({ color: 0x0a9c70, emissive: GRAIN, emissiveIntensity: GLOW, roughness: 0.3 });
  private readonly grain = new THREE.Mesh(lathe([[0, -0.85], [0.17, -0.74], [0.36, -0.42], [0.43, 0], [0.38, 0.4], [0.2, 0.74], [0, 0.88]], true), this.grainPaint);
  private readonly glow = new THREE.PointLight(colours.ok, 16, 9, 1.8);
  private readonly halo = haloTexture();
  private readonly mark = new THREE.CylinderGeometry(0.15, 0.15, 0.03, 28);
  private readonly ray = new THREE.Raycaster();
  private readonly calm = matchMedia("(prefers-reduced-motion: reduce)");
  private readonly tweens = new Set<Tween>();
  private corners: THREE.Vector3[] = [];
  private tall: boolean | undefined;
  private last = 0;
  private asked = false;

  constructor(private readonly stage: HTMLElement, private readonly canvas: HTMLCanvasElement, private readonly tags: Record<Color, HTMLElement>) {
    this.renderer = new THREE.WebGLRenderer({ canvas, antialias: true, powerPreference: "high-performance" });
    this.renderer.shadowMap.enabled = true;
    this.renderer.shadowMap.type = THREE.PCFShadowMap;
    this.renderer.toneMapping = THREE.ACESFilmicToneMapping;
    this.renderer.toneMappingExposure = 1.08;

    this.scene.background = new THREE.Color(0x071634);
    this.scene.fog = this.fog;
    this.scene.environment = new THREE.PMREMGenerator(this.renderer).fromScene(new RoomEnvironment(), 0.04).texture;
    this.scene.environmentIntensity = 0.32;
    this.addLights();
    this.addTable();
    this.addRoom();
    this.ada = this.addBoard("w", "Ada");
    this.ben = this.addBoard("b", "Ben");
    this.boards = [this.ada, this.ben];

    this.layout();
    new ResizeObserver(() => this.layout()).observe(stage);
    canvas.addEventListener("webglcontextrestored", () => this.draw());
  }

  /** Brings a board to a position. A piece that is missing somewhere moves there from where there is one too many. */
  async show(board: Board, fen: string, last?: readonly [Square, Square]): Promise<void> {
    const want = new Map(new Chess(fen).board().flat().flatMap((piece) => (piece ? [[piece.square, piece] as const] : [])));
    const spare = [...board.men].filter(([square, man]) => {
      const piece = want.get(square);
      return piece?.type !== man.type || piece.color !== man.color;
    });
    for (const [square] of spare) board.men.delete(square);

    const moves: Promise<void>[] = [];
    for (const [square, piece] of want) {
      if (board.men.has(square)) continue;
      const index = spare.findIndex(([, man]) => man.type === piece.type && man.color === piece.color);
      const found = index < 0 ? undefined : spare.splice(index, 1)[0];
      if (!found) {
        this.addMan(board, square, piece.type, piece.color);
        continue;
      }
      const [, man] = found;
      const from = man.mesh.position.clone();
      const to = place(square);
      board.men.set(square, man);
      moves.push(this.tween(420, (k) => {
        man.mesh.position.lerpVectors(from, to, k);
        man.mesh.position.y = from.y * (1 - k) + Math.sin(k * Math.PI) * 0.75 * Number(k < 1);
      }));
    }
    for (const [, man] of spare) moves.push(this.tween(300, (k) => man.mesh.scale.setScalar(1 - k)).then(() => void board.top.remove(man.mesh)));

    for (const [square, tile] of board.tiles) tile.mesh.material = last?.includes(square) ? board.paints.last : tile.base;
    board.fen = fen;
    this.draw();
    await Promise.all(moves);
  }

  /** Marks the chosen piece and the squares it may go to, or clears the marks. */
  choose(board: Board, square?: Square, targets: readonly Square[] = []): void {
    board.top.remove(...board.marks);
    board.marks = targets.map((target) => {
      const dot = new THREE.Mesh(this.mark, board.ring.material);
      dot.position.copy(place(target)).setY(0.02);
      board.top.add(dot);
      return dot;
    });
    board.ring.visible = square !== undefined;
    if (square) board.ring.position.copy(place(square)).setY(0.03);
    this.draw();
  }

  /** Lifts a piece while the room decides, or puts it back. */
  lift(board: Board, square: Square, up: boolean): Promise<void> {
    const man = board.men.get(square);
    return man ? this.tween(170, (k) => void (man.mesh.position.y = 0.35 * (up ? k : 1 - k))) : Promise.resolve();
  }

  /** Sends a light along a player's wire. */
  async pulse(board: Board, to: "room" | "player", color: number, size = 1.5, ms = 520): Promise<void> {
    const light = new THREE.Sprite(new THREE.SpriteMaterial({ map: this.halo, color, blending: THREE.AdditiveBlending, depthTest: false, transparent: true }));
    light.scale.setScalar(size);
    this.scene.add(light);
    await this.tween(ms, (k) => void board.wire.curve.getPointAt(to === "room" ? 1 - k : k, light.position));
    this.scene.remove(light);
    light.material.dispose();
    this.draw();
  }

  /** The room handles one command. */
  think(refused = false): Promise<void> {
    return this.tween(360, (k) => {
      const up = Math.sin(k * Math.PI);
      const red = refused && up > 0.02;
      this.grain.scale.setScalar(1 + up * 0.13);
      this.grainPaint.emissiveIntensity = GLOW + up * 1.6;
      this.grainPaint.emissive.set(red ? colours.refused : GRAIN);
      this.glow.color.set(red ? colours.refused : colours.ok);
      this.glow.intensity = 16 + up * 40;
    });
  }

  /** Pulls a player's plug or puts it back, and darkens or lights their board. */
  async connect(board: Board, online: boolean): Promise<void> {
    board.online = online;
    const from = board.power;
    const to = Number(online);
    await this.tween(400, (k) => {
      board.power = from + (to - from) * k;
      board.wire.out = 1 - board.power;
      board.wire.mesh.material.emissiveIntensity = 0.55 * board.power;
      this.lay(board.wire);
      for (const paint of Object.keys(board.paints) as Paint[]) board.paints[paint].color.copy(board.full[paint]).multiplyScalar(0.26 + 0.74 * board.power);
      board.lamp.material.color.set(board.power > 0.5 ? colours.ok : colours.refused);
    });
  }

  /** What is under the pointer: the square on the table, and the piece in front of it, which may stand elsewhere. */
  under(event: MouseEvent): { board: Board; square: Square }[] {
    const box = this.canvas.getBoundingClientRect();
    this.ray.setFromCamera(new THREE.Vector2(((event.clientX - box.left) / box.width) * 2 - 1, 1 - ((event.clientY - box.top) / box.height) * 2), this.camera);
    const found: { board: Board; square: Square }[] = [];
    for (const board of this.boards) {
      const origin = board.top.worldToLocal(this.ray.ray.origin.clone());
      const way = board.top.worldToLocal(this.ray.ray.origin.clone().add(this.ray.ray.direction)).sub(origin);
      const point = origin.clone().addScaledVector(way, -origin.y / way.y);
      const [file, rank] = [Math.floor(point.x + 4), Math.floor(4 - point.z)];
      if (file >= 0 && file < 8 && rank >= 0 && rank < 8) found.push({ board, square: squareAt(file, rank) });
    }
    const men = this.boards.flatMap((board) => [...board.men].map(([square, man]) => ({ board, square, mesh: man.mesh })));
    const hit = this.ray.intersectObjects(men.map((man) => man.mesh), false)[0];
    const man = hit && men.find((other) => other.mesh === hit.object);
    if (man) found.push({ board: man.board, square: man.square });
    return found;
  }

  /** Where the middle of a square is on the page. The browser tests click there. */
  where(board: Board, square: Square): { x: number; y: number } {
    const point = board.top.localToWorld(place(square)).project(this.camera);
    const box = this.canvas.getBoundingClientRect();
    return { x: box.left + ((point.x + 1) / 2) * box.width, y: box.top + ((1 - point.y) / 2) * box.height };
  }

  private addLights(): void {
    const key = new THREE.DirectionalLight(0xffe9cf, 2.7);
    key.position.set(-9, 17, 7);
    key.castShadow = true;
    key.shadow.mapSize.set(2048, 2048);
    Object.assign(key.shadow.camera, { left: -14, right: 14, top: 14, bottom: -14, near: 4, far: 40 });
    key.shadow.bias = -0.0006;
    key.shadow.normalBias = 0.025;
    key.shadow.radius = 5;
    const rim = new THREE.DirectionalLight(0x4f8cff, 1.5);
    rim.position.set(10, 7, -14);
    this.scene.add(key, rim);
  }

  private addTable(): void {
    const table = new THREE.Mesh(new THREE.PlaneGeometry(160, 160), new THREE.MeshStandardMaterial({ color: 0x0c2553, roughness: 0.62, metalness: 0.15 }));
    table.rotation.x = -Math.PI / 2;
    table.receiveShadow = true;
    this.scene.add(table);
  }

  private addRoom(): void {
    const base = new THREE.Mesh(lathe([[0, 0], [1.3, 0], [1.3, 0.22], [1.22, 0.32], [1.02, 0.36], [1.02, 0.5], [0.94, 0.56], [0, 0.56]]), this.steel);
    base.castShadow = base.receiveShadow = true;
    const glass = new THREE.Mesh(
      lathe([[0.88, 0.56], [0.9, 1.7], [0.82, 2.15], [0.58, 2.5], [0.26, 2.66], [0, 2.7]]),
      new THREE.MeshPhysicalMaterial({ color: 0xbfe6ff, roughness: 0.05, transparent: true, opacity: 0.17, clearcoat: 1, side: THREE.DoubleSide, depthWrite: false, envMapIntensity: 2.4 }),
    );
    this.grain.position.y = 1.52;
    this.grain.rotation.z = 0.16;
    this.grain.castShadow = true;
    this.glow.position.y = 1.6;
    this.scene.add(base, this.grain, glass, this.glow);
  }

  private addBoard(colour: Color, name: string): Board {
    const paint = (color: number, roughness: number, clearcoat: number) => new THREE.MeshPhysicalMaterial({ color, roughness, clearcoat, clearcoatRoughness: 0.25 });
    const paints: Board["paints"] = {
      light: paint(0xe6d3ae, 0.5, 0.3), dark: paint(0x2f6f86, 0.5, 0.3), last: paint(0x5fd9b4, 0.5, 0.3),
      frame: paint(0x3a2417, 0.42, 0.5), w: paint(0xf6ead2, 0.32, 0.6), b: paint(0x14233c, 0.26, 0.9),
    };
    const full = Object.fromEntries(Object.entries(paints).map(([key, material]) => [key, material.color.clone()])) as Board["full"];

    const group = new THREE.Group();
    const top = new THREE.Group();
    const frame = new THREE.Mesh(new THREE.BoxGeometry(9, 0.42, 9), paints.frame);
    frame.position.y = 0.21;
    frame.castShadow = frame.receiveShadow = true;
    top.position.y = 0.5;
    if (colour === "b") top.rotation.y = Math.PI; // each player sits behind their own pieces

    const tiles: Board["tiles"] = new Map();
    const tile = new THREE.BoxGeometry(1, 0.12, 1);
    for (let file = 0; file < 8; file++) {
      for (let rank = 0; rank < 8; rank++) {
        const base = (file + rank) % 2 ? paints.light : paints.dark;
        const mesh = new THREE.Mesh(tile, base);
        mesh.position.copy(place(squareAt(file, rank))).setY(-0.06);
        mesh.receiveShadow = true;
        tiles.set(squareAt(file, rank), { mesh, base });
        top.add(mesh);
      }
    }

    const ring = new THREE.Mesh(new THREE.TorusGeometry(0.42, 0.035, 10, 40).rotateX(Math.PI / 2), new THREE.MeshBasicMaterial({ color: colours.ok }));
    ring.visible = false;
    top.add(ring);
    const lamp = new THREE.Mesh(new THREE.SphereGeometry(0.13, 20, 14), new THREE.MeshBasicMaterial({ color: colours.ok }));
    group.add(frame, top, lamp);
    this.scene.add(group);
    return { colour, name, online: true, fen: "", men: new Map(), group, top, paints, full, tiles, ring, marks: [], lamp, power: 1, wire: this.addWire(colour) };
  }

  private addMan(board: Board, square: Square, type: PieceSymbol, color: Color): void {
    const mesh = new THREE.Mesh(shapes[type], board.paints[color]);
    mesh.castShadow = mesh.receiveShadow = true;
    mesh.position.copy(place(square));
    if (type === "n") mesh.rotation.y = color === "w" ? 0.6 : Math.PI + 0.6;
    board.top.add(mesh);
    board.men.set(square, { mesh, type, color });
  }

  private addWire(colour: Color): Wire {
    const [color, emissive] = colour === "w" ? [0x12a7a0, 0x17c2d6] : [0x2a62d8, 0x3d7bff];
    const mesh = new THREE.Mesh(new THREE.BufferGeometry(), new THREE.MeshStandardMaterial({ color, emissive, emissiveIntensity: 0.55, roughness: 0.4 }));
    const plug = new THREE.Mesh(new THREE.CapsuleGeometry(0.17, 0.4, 6, 18).rotateZ(Math.PI / 2), this.steel);
    const socket = new THREE.Mesh(new THREE.CylinderGeometry(0.27, 0.27, 0.16, 28).rotateZ(Math.PI / 2), this.steel);
    mesh.castShadow = plug.castShadow = true;
    this.scene.add(mesh, plug, socket);
    const zero = () => new THREE.Vector3();
    return { mesh, plug, socket, out: 0, start: zero(), end: zero(), away: zero(), side: zero(), curve: new THREE.CatmullRomCurve3() };
  }

  private lay(wire: Wire): void {
    const { start, away, side, out } = wire;
    const plug = wire.end.clone().addScaledVector(away, out * 1.35).addScaledVector(side, out * 0.7).setY(0.3 - out * 0.13);
    const tail = plug.clone().addScaledVector(away, 0.45);
    const middle = start.clone().lerp(tail, 0.5).addScaledVector(side, 0.75 + out * 0.25).setY(0.09);
    wire.curve = new THREE.CatmullRomCurve3([start, start.clone().lerp(middle, 0.45).setY(0.12), middle, tail]);
    wire.mesh.geometry.dispose();
    wire.mesh.geometry = new THREE.TubeGeometry(wire.curve, 48, 0.085, 10);
    wire.plug.position.copy(plug);
    wire.plug.rotation.y = Math.atan2(-away.z, away.x) + out * 0.55;
  }

  /** The boards stand side by side on a wide stage, and one behind the other on a phone. */
  private arrange(tall: boolean): void {
    for (const board of this.boards) {
      const s = board === this.ada ? -1 : 1;
      const wire = board.wire;
      if (tall) {
        board.group.position.set(0, 0, -s * 6.1);
        board.group.rotation.y = 0;
        board.lamp.position.set(-4.2, 0.5, 4.25);
        wire.start.set(0.95, 0.25, -s * 0.6);
        wire.end.set(1.9, 0.3, -s * 1.36);
        wire.away.set(0, 0, s);
        wire.side.set(1, 0, 0);
      } else {
        board.group.position.set(s * 6.9, 0, 0);
        board.group.rotation.y = -s * 0.13;
        board.lamp.position.set(0, 0.5, 4.27);
        wire.start.set(s * 1.1, 0.25, 0.5);
        wire.end.set(s * 2.2, 0.3, 1.9);
        wire.away.set(-s, 0, 0.06).normalize();
        wire.side.set(0, 0, 1);
      }
      wire.socket.position.copy(wire.end).addScaledVector(wire.away, -0.22);
      wire.socket.rotation.y = Math.atan2(-wire.away.z, wire.away.x);
      this.lay(wire);
    }
    this.corners = this.boards.flatMap((board) => [-4.6, 4.6].flatMap((x) => [-4.6, 4.6].flatMap((z) => [0, z < 0 ? 1.9 : 0.5].map((y) => board.group.localToWorld(new THREE.Vector3(x, y, z))))));
  }

  private layout(): void {
    const [width, height] = [this.stage.clientWidth, this.stage.clientHeight];
    if (!width || !height) return;
    this.renderer.setPixelRatio(Math.min(devicePixelRatio || 1, 2));
    this.renderer.setSize(width, height, false);
    const tall = width / height < 1.15;
    if (tall !== this.tall) this.arrange((this.tall = tall));

    // The nearest camera that still sees both boards.
    const way = tall ? new THREE.Vector3(0, 1.5, 0.72).normalize() : new THREE.Vector3(0, 0.98, 1).normalize();
    const aim = new THREE.Vector3(0, 0, 0.15);
    this.camera.aspect = width / height;
    this.camera.updateProjectionMatrix();
    const stand = (distance: number) => {
      this.camera.position.copy(way).multiplyScalar(distance).add(aim);
      this.camera.lookAt(aim);
      this.camera.updateMatrixWorld();
    };
    let [near, far] = [8, 100];
    for (let i = 0; i < 24; i++) {
      const middle = (near + far) / 2;
      stand(middle);
      const fits = this.corners.every((corner) => {
        const point = corner.clone().project(this.camera);
        return Math.abs(point.x) < 0.975 && Math.abs(point.y) < 0.95;
      });
      if (fits) far = middle;
      else near = middle;
    }
    stand(far);
    this.fog.near = far * 1.05;
    this.fog.far = far * 2;

    for (const board of this.boards) {
      const x = board.group.localToWorld(new THREE.Vector3(0, 0, 4.5)).project(this.camera).x;
      const above = tall && board === this.ben;
      Object.assign(this.tags[board.colour].style, { left: tall ? "50%" : `${(x + 1) * 50}%`, top: above ? "0" : "auto", bottom: above ? "auto" : "0" });
    }
    this.renderer.render(this.scene, this.camera); // now, so that a resize never shows an empty canvas
  }

  private tween(ms: number, step: (k: number) => void): Promise<void> {
    return new Promise((done) => {
      if (this.calm.matches) {
        step(1);
        done();
      } else {
        this.tweens.add({ t: 0, ms, step, done });
      }
      this.draw();
    });
  }

  /** Asks for a frame. Nothing is drawn while nothing changes. */
  private draw(): void {
    if (this.asked) return;
    this.asked = true;
    requestAnimationFrame((now) => {
      this.asked = false;
      const passed = Math.min(50, now - this.last);
      this.last = now;
      for (const tween of [...this.tweens]) {
        tween.t = Math.min(1, tween.t + passed / tween.ms);
        tween.step(ease(tween.t));
        if (tween.t === 1) {
          this.tweens.delete(tween);
          tween.done();
        }
      }
      this.renderer.render(this.scene, this.camera);
      if (this.tweens.size) this.draw();
    });
  }
}

function haloTexture(): THREE.Texture {
  const canvas = document.createElement("canvas");
  canvas.width = canvas.height = 64;
  const pen = canvas.getContext("2d")!; // a new canvas always gives a 2D context
  const fade = pen.createRadialGradient(32, 32, 0, 32, 32, 32);
  fade.addColorStop(0, "rgba(255,255,255,1)");
  fade.addColorStop(0.25, "rgba(255,255,255,.55)");
  fade.addColorStop(1, "rgba(255,255,255,0)");
  pen.fillStyle = fade;
  pen.fillRect(0, 0, 64, 64);
  return new THREE.CanvasTexture(canvas);
}
