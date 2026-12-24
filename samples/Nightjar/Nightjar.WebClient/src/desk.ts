// The hacker's desk: a live map of the floor, three cameras, switches, a needle and a radio.
import { Camera, Shutters, suspicionAt } from "./heist";
import type { RoomName, World } from "./heist";
import type { Pose } from "./motion";
import type { DeskView, HeistView, SwitchView } from "./nightjar.contract";
import { paint, shapeOf, titleOf, wordsFor } from "./paintings";
import { drawPlan, ROOMS } from "./plan";
import type { Plan } from "./plan";
import type { Museum } from "./scene";
import { icon } from "./symbols";

type Place = [x: number, z: number, y?: number];
type Ink = (alpha: number) => string;

const INK: Ink = (a) => `rgba(205,250,170,${a})`;
const HOT: Ink = (a) => `rgba(255,112,74,${a})`;
const SUN: Ink = (a) => `rgba(255,214,128,${a})`;
/** The rounds of the two guards. How long they stop, and where else they look, only the radio tells. */
const ROUTES: Place[][] = [
  [
    [-9.6, 0.7],
    [-9.6, -3.6],
    [-7.4, -3.6],
    [-3.3, -3.7],
    [3.4, -3.75],
    [6.4, -3.3],
  ],
  [
    [-9.6, -3.6],
    [-11.2, -3],
    [-11.7, -0.9],
    [-14.6, -0.9],
    [-14.6, 0.8],
    [-12.8, 1.2],
    [-12.8, 4.9],
    [-13.6, 6],
    [-12.5, 7.2],
    [-8.8, 9],
    [-6.8, 8.75],
    [3.7, 8.75],
    [8, 9],
    [10.6, 8.6],
    [11, 6.5],
    [11, 5.3],
  ],
];
/** The rooms the agent can be in, by their place in `ROOMS`. */
const AT: Partial<Record<RoomName, number>> = { gallery: 0, vault: 2, hall: 5, cloakroom: 8 };
const LOBBY = 9;
type SwitchName = "loop" | "door" | "lights" | "hall";
/** The papers on the desk, and the room each is for. On a phone the cameras are behind the last tab. */
const PAPERS = { book: "Cloakroom", catalogue: "Paintings", note: "Vault", cameras: "Cameras" } as const;
type Paper = keyof typeof PAPERS;
/** What the wall clock says when a heist begins: 02:14. */
const NIGHT = (2 * 60 + 14) * 60;

/** How long the way out is still open. */
export const secondsLeft = ({ escape }: HeistView, clock: number) => Math.max(0, Math.ceil(((escape?.until ?? 0) - clock) / 1000));

/** Two digits. */
const two = (n: number) => String(n).padStart(2, "0");

/** What the desk asks of the room. */
export interface Orders {
  flip: (name: string, on: boolean) => void;
  breaker: (number: number) => void;
}

/** The desk in `root`. */
export function createDesk(root: HTMLElement, museum: Museum, { flip, breaker }: Orders) {
  const $ = <E extends Element = HTMLElement>(selector: string) => root.querySelector<E>(selector)!;
  $("#ticks").innerHTML = Array.from({ length: 11 }, (_, i) => `<path d="M100 38v-9" transform="rotate(${-46 + i * 9.2} 100 132)"/>`).join(
    "",
  );
  const keys = [...root.querySelectorAll<HTMLButtonElement>("[data-flip]")];
  for (const key of keys) {
    key.addEventListener("click", () => flip(key.dataset.flip!, key.getAttribute("aria-checked") !== "true"));
  }

  // ---- map. The floor model is one still picture, drawn again only when its size changes. People, beams and routes are
  // drawn over it.
  const map = $<HTMLCanvasElement>("#map"),
    g = map.getContext("2d")!;
  let plan: Plan,
    k = 10,
    dpr = 1;
  const trace = (pts: Place[]) => {
    g.beginPath();
    for (const p of pts) g.lineTo(...plan.at(...p));
  };
  const room = (i: number) => {
    const [, a, b, c, d] = ROOMS[i]!;
    trace([
      [a, b],
      [c, b],
      [c, d],
      [a, d],
    ]);
    g.closePath();
  };
  const label = (text: string, x: number, y: number, color: string, size: number, back = 0.78) => {
    g.font = `700 ${size}px "Saira Semi Condensed", sans-serif`;
    g.textBaseline = "middle";
    const w = g.measureText(text).width;
    g.fillStyle = `rgba(7,19,13,${back})`;
    g.beginPath();
    g.roundRect(x - size * 0.35, y - size * 0.66, w + size * 0.7, size * 1.3, size * 0.25);
    g.fill();
    g.fillStyle = color;
    g.fillText(text, x, y);
  };

  /** What someone sees: from a place, in a direction, to both sides, so far. */
  function wedge(x: number, z: number, dir: number, half: number, reach: number, color: Ink, alpha: number) {
    const pts: Place[] = [[x, z]];
    for (let i = 0; i <= 14; i++) {
      const a = dir - half + (half * 2 * i) / 14;
      pts.push([x + Math.sin(a) * reach, z + Math.cos(a) * reach]);
    }
    const c = plan.at(x, z),
      gr = g.createRadialGradient(...c, 0, ...c, reach * k);
    gr.addColorStop(0, color(alpha));
    gr.addColorStop(1, color(alpha * 0.12));
    g.fillStyle = gr;
    trace(pts);
    g.fill();
  }

  function person(b: Pose, color: Ink, name: string) {
    const dir = b.dir + b.look;
    const [x, y] = plan.at(b.x, b.z),
      top = plan.at(b.x, b.z, 2.1)[1],
      h = y - top,
      tip = plan.at(b.x + Math.sin(dir) * 1.25, b.z + Math.cos(dir) * 1.25),
      l = plan.at(b.x + Math.sin(dir + 0.5) * 0.72, b.z + Math.cos(dir + 0.5) * 0.72),
      r = plan.at(b.x + Math.sin(dir - 0.5) * 0.72, b.z + Math.cos(dir - 0.5) * 0.72);
    g.fillStyle = "rgba(0,0,0,.5)";
    g.beginPath();
    g.ellipse(x, y, k * 0.62, k * 0.44, 0, 0, 7);
    g.fill();
    g.strokeStyle = color(1);
    g.lineWidth = k * 0.1;
    g.beginPath();
    g.ellipse(x, y, k * 0.55, k * 0.4, 0, 0, 7);
    g.stroke();
    g.fillStyle = color(1);
    g.beginPath();
    g.moveTo(...tip);
    g.lineTo(...l);
    g.lineTo(...r);
    g.fill();
    g.save();
    g.shadowColor = color(1);
    g.shadowBlur = k * 0.8;
    g.fillStyle = color(1);
    g.beginPath();
    g.roundRect(x - k * 0.3, y - h * 0.7, k * 0.6, h * 0.72, k * 0.28);
    g.fill();
    g.beginPath();
    g.arc(x, y - h * 0.9, k * 0.27, 0, 7);
    g.fill();
    g.restore();
    const s = Math.max(12.5 * dpr, k * 0.72),
      right = x < map.width * 0.7;
    g.font = `700 ${s}px "Saira Semi Condensed", sans-serif`;
    label(name, right ? x + k * 0.75 : x - k * 0.75 - g.measureText(name).width, y - h * 0.95, color(1), s);
  }

  function drawMap(t: number, world: World, sight: HeistView["sight"]) {
    const w = Math.round(map.clientWidth * dpr),
      h = Math.round(map.clientHeight * dpr);
    if (!w || !h) return;
    if (!plan || map.width !== w || map.height !== h) {
      map.width = w;
      map.height = h;
      plan = drawPlan(museum.gl, w, h);
      k = plan.at(1, 2)[0] - plan.at(0, 2)[0];
    }

    g.drawImage(plan.canvas, 0, 0);
    const { guards, agent } = world,
      small = Math.max(12.5 * dpr, k * 0.6);
    if (world.alarm) {
      room(AT[world.room] ?? 0);
      g.fillStyle = HOT(0.2 + 0.1 * Math.sin(t * 5));
      g.fill();
    }
    if (world.escape) {
      // The room the agent has to get out of.
      room(AT[world.room] ?? 0);
      g.fillStyle = SUN(0.22 + 0.1 * Math.sin(t * 4));
      g.fill();
    }
    for (const [i, on] of [
      [0, world.lights],
      [5, world.hallLights],
      [LOBBY, world.hallLights],
    ] as const) {
      if (on) continue;
      room(i);
      g.fillStyle = "rgba(0,8,4,.62)";
      g.fill();
    }
    g.save();
    room(0);
    g.clip();
    if (!world.looped && !world.alarm && !world.escape) wedge(Camera.x, Camera.z, world.camera.dir, sight.cameraAngle, 12, INK, 0.6);
    g.restore();
    for (const guard of guards) {
      g.save();
      // What a guard sees ends at the walls. The hall and the lobby are one room.
      const place = { gallery: [0], corridor: [1], cloakroom: [8], hall: [5, LOBBY], vault: [2], back: [] }[guard.room];
      if (place.length) {
        const path = new Path2D();
        for (const i of place) {
          const [, x0, z0, x1, z1] = ROOMS[i]!;
          for (const [n, p] of (
            [
              [x0, z0],
              [x1, z0],
              [x1, z1],
              [x0, z1],
            ] as Place[]
          ).entries())
            path[n ? "lineTo" : "moveTo"](...plan.at(...p));
          path.closePath();
        }
        g.clip(path);
        wedge(guard.x, guard.z, guard.dir + guard.look, sight.guardAngle, guard.reach, HOT, 0.75);
      }
      g.restore();
    }

    if (!world.escape) {
      g.setLineDash([k * 0.3, k * 0.42]);
      g.lineDashOffset = -t * k * 1.1;
      g.lineWidth = Math.max(1.5, k * 0.12);
      ROUTES.forEach((route, i) => {
        g.strokeStyle = HOT(i ? 0.45 : 0.9);
        trace(route);
        g.stroke();
      });
      g.setLineDash([]);
    }
    /** A door in a wall: its middle, its width, how high it is drawn, and whether it is shut. */
    const doors: [x: number, z: number, alongX: boolean, size: number, high: number, shut: boolean][] = [
      [-8, -3.6, false, 1.6, 1.5, world.locked],
      [-8, 3.4, false, 2.3, 1.7, world.escape ? world.shut[0]! : !world.vaultOpen],
      [0, 6, true, 2, 1.6, world.escape ? world.shut[1]! : !world.galleryOpen],
      [8, 9, false, 2, 1.6, world.shut[2]!],
      [11, 11.4, true, 2, 1.6, world.escape ? world.shut[3]! : true],
    ];
    doors.forEach(([x, z, alongX, size, high, shut], i) => {
      const end = (s: number, y: number): Place => (alongX ? [x + (s * size) / 2, z, y] : [x, z + (s * size) / 2, y]);
      g.fillStyle = shut ? HOT(0.85) : INK(0.4);
      g.strokeStyle = shut ? HOT(1) : INK(1);
      g.lineWidth = Math.max(1, k * 0.07);
      const p: Place[] = [end(-1, 0), end(1, 0), end(1, high), end(-1, high)];
      trace(p);
      g.closePath();
      g.fill();
      g.stroke();
      g.lineWidth = k * 0.2;
      trace(p.slice(2));
      g.stroke();
      if (world.escape && i > 0) {
        const [cx, cy] = plan.at(x, z, high);
        label(String(i), cx - small * 0.25, cy - small * 0.7, shut ? HOT(1) : INK(1), small * 1.15, 0.9);
      }
    });
    for (const [name, x0, , x1, z1, kind] of ROOMS) {
      const [x, y] = plan.at(x0, z1);
      if (small * name.length * 0.5 > (x1 - x0) * k) continue;
      label(name, x + k * 0.55, y - small * 1.05, INK(kind ? 1 : 0.85), small, 0.6);
    }
    const ping = (t * 0.55) % 1,
      [ax, ay] = plan.at(agent.x, agent.z);
    g.strokeStyle = SUN(1 - ping);
    g.lineWidth = Math.max(1.5, k * 0.1);
    g.beginPath();
    g.ellipse(ax, ay, k * (0.6 + ping * 2.4), k * (0.6 + ping * 2.4) * 0.78, 0, 0, 7);
    g.stroke();
    const [cx, cy] = plan.at(Camera.x, Camera.z, 1.9);
    g.fillStyle = world.looped ? "#5b7a50" : world.alarm ? HOT(1) : INK(1);
    g.beginPath();
    g.arc(cx, cy, k * 0.32, 0, 7);
    g.fill();
    label(world.looped ? "Cam 1 looped" : "Cam 1", cx + k * 0.6, cy, INK(1), small);
    const people: [Pose, Ink, string][] = guards.map((guard) => [guard, HOT, `Post ${guard.post}`]);
    people.push([agent, SUN, "Agent"]);
    // The nearest last, so that they stand in front.
    for (const [pose, color, name] of people.sort(([a], [b]) => a.z - b.z)) person(pose, color, name);
  }

  // ---- radio
  const wave = $<HTMLCanvasElement>("#wave"),
    wg = wave.getContext("2d")!;
  let loud = 0;
  function drawRadio(t: number, dt: number, alarm: boolean) {
    const w = Math.round(wave.clientWidth * dpr),
      h = Math.round(wave.clientHeight * dpr);
    if (!w) return;
    if (wave.width !== w || wave.height !== h) {
      wave.width = w;
      wave.height = h;
    }

    loud = Math.max(alarm ? 0.55 : 0.06, loud - dt * 0.32);
    wg.clearRect(0, 0, w, h);
    wg.strokeStyle = alarm ? HOT(1) : INK(1);
    wg.lineWidth = 1.6 * dpr;
    wg.beginPath();
    for (let x = 0; x <= w; x += 2 * dpr) {
      const u = x / w,
        env = Math.sin(u * Math.PI) * loud,
        n = Math.sin(u * 61 + t * 23) * 0.5 + Math.sin(u * 113 - t * 31) * 0.32 + Math.sin(u * 23 + t * 11) * 0.3;
      wg.lineTo(x, h / 2 + n * env * h * 0.46 * (0.5 + 0.5 * Math.sin(u * 9 - t * 5)));
    }
    wg.stroke();
  }

  // ---- monitors. The first keeps a few seconds of picture, and that is what it shows while its camera is looped.
  const mons = $(".mons");
  const monitors = [...root.querySelectorAll<HTMLCanvasElement>(".mon canvas")].map((canvas) => canvas.getContext("2d")!);
  const tape = Array.from({ length: 20 }, () => {
    const c = Object.assign(document.createElement("canvas"), { width: 320, height: 240 });
    return { canvas: c, pen: c.getContext("2d")! };
  });
  let head = 0,
    turn = 0,
    play = 0,
    kept = 0;
  function drawFeed(i: number, looped: boolean) {
    const monitor = monitors[i]!;
    if (i === 0 && looped && kept) {
      monitor.drawImage(tape[(kept < tape.length ? play++ : head + play++) % kept]!.canvas, 0, 0);
      return;
    }

    museum.feed(i, monitor);
    if (i === 0) {
      tape[head]!.pen.drawImage(monitor.canvas, 0, 0);
      head = (head + 1) % tape.length;
      play = 0;
      kept = Math.min(tape.length, kept + 1);
    }
  }

  // ---- needle, clocks and switches
  const needle = $<SVGGElement>("#needle"),
    level = $(".level i"),
    times = [...root.querySelectorAll<HTMLElement>("time")];
  let shown = 0,
    second = "";
  function drawPanel(dt: number, world: World, view: HeistView) {
    const suspicion = view.desk ? suspicionAt(view.desk.suspicion, world.clock) : 0;
    shown += ((world.alarm ? 1 + Math.random() * 0.03 : suspicion) - shown) * Math.min(1, dt * 8);
    needle.style.transform = `rotate(${-46 + 92 * Math.min(1.04, shown)}deg)`;
    level.style.transform = `scaleX(${Math.min(1, shown)})`;

    // The rest changes once a second at most.
    const at = NIGHT + Math.floor(world.clock / 1000);
    const now = `${two(Math.floor(at / 3600))}:${two(Math.floor(at / 60) % 60)}:${two(at % 60)}`;
    const state = stateOf(world, view);
    if (now + state === second) return;
    second = now + state;
    for (const time of times) if (!world.looped || !time.closest(".loop")) time.textContent = now;
    $("#state").textContent = state;
    countDown(world.clock, view);
  }

  function stateOf(world: World, view: HeistView): string {
    if (view.paused) return "On hold";
    if (world.alarm) return "Alarm";
    if (view.stage === "escape") return `Police in ${secondsLeft(view, world.clock)} s`;
    return "All quiet";
  }

  const dark = ({ on, until }: SwitchView, clock: number) => {
    const left = Math.max(0, Math.ceil(((until ?? 0) - clock) / 1000));
    return !on ? `off for ${left} s` : left > 0 ? `guards watch them, ${left} s` : "on";
  };
  const labels: Record<SwitchName, (s: SwitchView, clock: number) => string> = {
    loop: ({ on, until }, clock) => {
      const left = Math.max(0, Math.ceil(((until ?? 0) - clock) / 1000));
      return on ? `${left} s left` : left > 0 ? `new tape in ${left} s` : "20 s of old pictures";
    },
    door: ({ on }) => (on ? "locked, guards wonder" : "open"),
    lights: dark,
    hall: dark,
  };
  function countDown(clock: number, view: HeistView) {
    for (const key of keys) {
      const name = key.dataset.flip as SwitchName;
      key.querySelector("small")!.textContent = labels[name](view[name], clock);
    }
    if (view.stage === "escape") showJam(view, clock);
  }

  // ---- papers. The one for the agent's room lies on top; the hacker can pull out another.
  const tabs = $("#tabs"),
    paper = $("#paper"),
    pictures = new Map<string, HTMLCanvasElement>();
  let onTop: Paper = "book",
    shownPaper = "";
  for (const [name, text] of Object.entries(PAPERS)) {
    const tab = Object.assign(document.createElement("button"), { type: "button", textContent: text });
    tab.dataset.paper = name;
    tab.setAttribute("role", "tab");
    tab.addEventListener("click", () => {
      onTop = name as Paper;
      if (shownView) showPaper(shownView);
    });
    tabs.append(tab);
  }

  const lists: Record<Paper, (desk: DeskView) => Node[]> = {
    book: ({ book }) =>
      book.map(({ name, ticket }) => {
        const line = document.createElement("li");
        line.append(name, Object.assign(document.createElement("b"), { textContent: String(ticket) }));
        return line;
      }),
    catalogue: ({ catalogue }) =>
      catalogue.map((picture) => {
        const line = document.createElement("li"),
          words = document.createElement("div"),
          key = JSON.stringify(picture);
        let canvas = pictures.get(key);
        if (!canvas) {
          canvas = Object.assign(document.createElement("canvas"), { width: Math.round(200 * shapeOf(picture)), height: 200 });
          paint(canvas.getContext("2d")!, canvas.width, canvas.height, picture);
          pictures.set(key, canvas);
        }

        words.append(Object.assign(document.createElement("b"), { textContent: titleOf(picture) }), wordsFor(picture).join(", "));
        line.append(canvas, words);
        return line;
      }),
    note: ({ note }) =>
      note.map(({ symbol, digit }) => {
        const line = document.createElement("li");
        line.dataset.symbol = symbol;
        line.innerHTML = `${icon(symbol)}<b>${digit}</b>`;
        return line;
      }),
    cameras: () => [],
  };
  const titles: Record<Paper, string> = {
    book: "Whose coat is whose",
    catalogue: "How they should look",
    note: "Vault symbols",
    cameras: "",
  };

  let shownView: HeistView | undefined;
  function showPaper(view: HeistView): void {
    const { desk } = view;
    if (!desk) return;
    const escape = view.stage === "escape" && !!desk.breakers;
    root.classList.toggle("escape", escape);
    root.dataset.paper = onTop;
    const key = escape ? JSON.stringify(desk.breakers) : JSON.stringify([onTop, desk.book, desk.catalogue, desk.note]);
    for (const tab of tabs.querySelectorAll<HTMLElement>("button")) tab.setAttribute("aria-selected", String(tab.dataset.paper === onTop));
    if (key === shownPaper) return;
    shownPaper = key;
    paper.className = escape ? "breakers" : onTop;
    const head = Object.assign(document.createElement("p"), { textContent: escape ? "Breakers of the shutters" : titles[onTop] });
    if (!escape) {
      const list = document.createElement("ul");
      list.append(...lists[onTop](desk));
      paper.replaceChildren(head, list);
      return;
    }

    const rows = document.createElement("div");
    rows.append(
      ...desk.breakers!.map(([first, second], i) => {
        const button = Object.assign(document.createElement("button"), { type: "button", innerHTML: icon(first!) + icon(second!) });
        button.dataset.symbols = `${first} ${second}`;
        button.setAttribute("aria-label", `Breaker with ${first}, then ${second}`);
        button.addEventListener("click", () => breaker(i));
        return button;
      }),
    );
    paper.replaceChildren(head, rows, Object.assign(document.createElement("small"), { id: "jam" }));
  }

  /** What the breakers are good for right now. */
  function showJam(view: HeistView, clock: number): void {
    const jam = root.querySelector("#jam");
    if (!jam || !view.escape) return;
    const left = Math.ceil(((view.escape.jamUntil ?? 0) - clock) / 1000);
    const text =
      left > 0
        ? `Wrong one. All are jammed for ${left} s.`
        : view.escape.open < Shutters
          ? `Ask for the two symbols on shutter ${view.escape.open + 1}, in order.`
          : "All shutters are open. Run!";
    if (jam.textContent !== text) jam.textContent = text;
    paper.classList.toggle("jammed", left > 0);
  }

  return {
    /** Puts the paper for a room on top: call it when the agent gets there. */
    turnTo(room: RoomName) {
      onTop = room === "gallery" ? (shownView?.done.includes("fake") ? "note" : "catalogue") : room === "vault" ? "note" : "book";
      if (shownView) showPaper(shownView);
    },

    /** Shows what changed: call it after every event. */
    sync(view: HeistView, clock: number, event: string) {
      for (const key of keys) key.setAttribute("aria-checked", String(view[key.dataset.flip as SwitchName].on));
      $(".mon").classList.toggle("loop", view.loop.on);
      const { desk } = view;
      if (desk) {
        if ($("#heard").textContent !== desk.radio) $("#heard").textContent = desk.radio;
      }

      shownView = view;
      showPaper(view);
      if (event === "radio") loud = 1;
      if (event === "scene") kept = head = 0;
      countDown(clock, view);
    },

    /** Draws everything that moves. */
    draw(dt: number, world: World, view: HeistView) {
      dpr = Math.min(devicePixelRatio || 1, 2);
      // One camera in every second picture is enough for a screen of 320 by 240, and it is what costs the most here.
      if (++turn % 2 === 0 && mons.clientWidth > 0) drawFeed((turn / 2) % 3, world.looped);
      drawMap(world.time, world, view.sight);
      drawRadio(world.time, dt, world.alarm);
      drawPanel(dt, world, view);
    },
  };
}
