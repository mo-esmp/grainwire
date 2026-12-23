// Plays the chess sample on the page about apps: both players, and the room between them. The room takes one command at
// a time, sends nothing before the commit, and brings a player who was away up to date with one snapshot. It is a
// picture of what GrainWire does; no server is involved.

import type { Chess, Color, Square } from "chess.js";

declare global {
  interface DocumentEventMap {
    /** Sent when the room has committed a move, so that the scene behind the page can follow. */
    match: CustomEvent<void>;
  }
}

interface Man {
  /** The colour and the kind, such as "wn" for a white knight. */
  kind: string;
  element: SVGElement;
}

interface Player {
  color: Color;
  name: string;
  paint: string;
  root: HTMLElement;
  board: HTMLElement;
  state: HTMLElement;
  online: boolean;
  men: Map<string, Man>;
  /** The squares of the last move, and those that show which piece is picked and where it can go. */
  last: HTMLElement[];
  marks: HTMLElement[];
  /** How many events this player has. */
  seen: number;
  /** How far the plug is out of its socket, from 0 to 1. */
  out: number;
  wire: { near: SVGPathElement; far: SVGPathElement; whole: SVGPathElement; plug: SVGGElement; socket: SVGGElement };
}

type Point = [x: number, y: number];

/** Morphy's game at the opera, Paris 1858. The demo starts after eight moves. */
const OPERA = "e4 e5 Nf3 d6 d4 Bg4 dxe5 Bxf3 Qxf3 dxe5 Bc4 Nf6 Qb3 Qe7 Nc3 c6 Bg5 b5 Nxb5 cxb5 Bxb5+ Nbd7 O-O-O Rd8 Rxd7 Rxd7 Rd1 Qe6 Bxd7+ Nxd7 Qb8+ Nxb8 Rd8#".split(" ");
const START = 8;
const START_FEN = "rn1qkbnr/ppp2ppp/3p4/4P3/4P3/5b2/PPP2PPP/RNBQKB1R w KQkq - 0 5";
const REFUSED = "#ff7b71";
const FILES = "abcdefgh";

const calm = matchMedia("(prefers-reduced-motion: reduce)");
const wait = (ms: number) => new Promise((resolve) => setTimeout(resolve, calm.matches ? 0 : ms));

function make<K extends keyof SVGElementTagNameMap>(tag: K, attributes: Record<string, string | number>, parent: Element): SVGElementTagNameMap[K] {
  const element = document.createElementNS("http://www.w3.org/2000/svg", tag);
  for (const [name, value] of Object.entries(attributes)) element.setAttribute(name, String(value));
  parent.append(element);
  return element;
}

/** Calls `step` with a number that goes from 0 to 1, slow at both ends. */
function tween(ms: number, step: (k: number) => void): Promise<void> {
  return new Promise((resolve) => {
    if (calm.matches) {
      step(1);
      resolve();
      return;
    }
    let start: number | undefined;
    const frame = (now: number) => {
      start ??= now;
      const t = Math.min(1, (now - start) / ms);
      step(t < 0.5 ? 2 * t * t : 1 - (2 - 2 * t) ** 2 / 2);
      if (t < 1) requestAnimationFrame(frame);
      else resolve();
    };
    requestAnimationFrame(frame);
  });
}

// ---------------------------------------------------------------- boards

/** Where a square is on a player's board, in columns and rows from the top left. */
function place(player: Player, square: string): Point {
  const file = FILES.indexOf(square[0]!);
  const rank = Number(square[1]) - 1;
  return player.color === "w" ? [file, 7 - rank] : [7 - file, rank];
}

function put(player: Player, element: HTMLElement | SVGElement, square: string): void {
  const [x, y] = place(player, square);
  element.style.transform = `translate(${x * 100}%, ${y * 100}%)`;
}

function mark(player: Player, square: string, name: string): HTMLElement {
  const element = document.createElement("i");
  element.className = name;
  put(player, element, square);
  player.board.prepend(element);
  return element;
}

function read(fen: string): Map<string, string> {
  const men = new Map<string, string>();
  for (const [row, text] of fen.split(" ")[0]!.split("/").entries()) {
    let file = 0;
    for (const letter of text) {
      if (/\d/.test(letter)) file += Number(letter);
      else men.set(`${FILES[file++]}${8 - row}`, (letter < "a" ? "w" : "b") + letter.toLowerCase());
    }
  }
  return men;
}

/** Brings a board to a position. A piece that is missing somewhere slides there from where there is one too many. */
function show(player: Player, fen: string, last: readonly string[]): void {
  const wanted = read(fen);
  const spare: Man[] = [];
  for (const [square, man] of player.men) {
    if (wanted.get(square) === man.kind) continue;
    spare.push(man);
    player.men.delete(square);
  }
  for (const [square, kind] of wanted) {
    if (player.men.has(square)) continue;
    const i = spare.findIndex((man) => man.kind === kind);
    let man = i < 0 ? undefined : spare.splice(i, 1)[0];
    if (!man) {
      man = { kind, element: make("svg", { class: kind[0]!, viewBox: "0 0 45 45" }, player.board) };
      make("use", { href: `#piece-${kind[1]}` }, man.element);
    }
    man.element.classList.toggle("up", i >= 0);
    put(player, man.element, square);
    player.men.set(square, man);
  }
  for (const { element } of spare) {
    element.style.opacity = "0";
    setTimeout(() => element.remove(), 260);
  }
  for (const element of player.last) element.remove();
  player.last = last.map((square) => mark(player, square, "hit"));
}

// ---------------------------------------------------------------- the demo

export async function match(root: HTMLElement): Promise<void> {
  const find = <T extends Element = HTMLElement>(selector: string) => root.querySelector<T>(selector)!;
  const stage = find(".stage");
  const wires = find<SVGSVGElement>(".wires");
  const room = find(".log");
  const events = find("ol");
  const told = find(".told");
  const tell = (text: string, tone = "") => {
    told.textContent = text;
    told.dataset["tone"] = tone;
  };

  const player = (color: Color, name: string, paint: string): Player => {
    const seat = find(`.${name.toLowerCase()}`);
    const wire = {
      near: make("path", { stroke: paint }, wires),
      far: make("path", { stroke: paint }, wires),
      whole: make("path", { stroke: "none" }, wires),
      plug: make("g", {}, wires),
      socket: make("g", {}, wires),
    };
    make("rect", { x: -14, y: -9, width: 15, height: 18, rx: 5, fill: paint }, wire.plug);
    make("path", { d: "M3-4h7M3 4h7", stroke: paint, style: "stroke-width: 3.5" }, wire.plug);
    make("rect", { x: 1, y: -9, width: 15, height: 18, rx: 5, fill: "#060b1c", stroke: paint, "stroke-width": 4 }, wire.socket);
    return { color, name, paint, root: seat, board: seat.querySelector<HTMLElement>(".board")!, state: seat.querySelector<HTMLElement>("p span")!, online: true, men: new Map(), last: [], marks: [], seen: 0, out: 0, wire };
  };
  const ada = player("w", "Ada", "#3fe0cf");
  const ben = player("b", "Ben", "#6aabf8");
  const players = [ada, ben];

  /** Lays the wires. Each is one curve with a plug in the middle; `out` pulls the player's half away from the socket. */
  const lay = () => {
    const box = stage.getBoundingClientRect();
    const middle = room.getBoundingClientRect();
    const beside = middle.left > ada.root.getBoundingClientRect().right;
    for (const { root: seat, wire, out } of players) {
      const from = seat.getBoundingClientRect();
      const left = seat === ada.root;
      const side = left ? 1 : -1;
      const a: Point = beside ? [(left ? from.right : from.left) - box.left, from.top - box.top + from.height * 0.62] : [from.left - box.left + from.width / 2, from.bottom - box.top];
      const z: Point = beside ? [(left ? middle.left : middle.right) - box.left, middle.top - box.top + middle.height * 0.4] : [middle.left - box.left + middle.width * (left ? 0.2 : 0.8), middle.top - box.top];
      const way: Point = beside ? [side, 0] : [0, 1];
      const bend = beside ? 30 : 16;
      const half: Point = [(a[0] + z[0]) / 2, (a[1] + z[1]) / 2];
      const end: Point = beside ? [half[0] - side * 16 * out, half[1] + 34 * out] : [half[0] - side * 16 * out, half[1] - 9 * out];
      const curve = (p: Point, q: Point) => `C${p[0] + way[0] * bend} ${p[1] + way[1] * bend} ${q[0] - way[0] * bend} ${q[1] - way[1] * bend} ${q[0]} ${q[1]}`;
      wire.near.setAttribute("d", `M${a}${curve(a, end)}`);
      wire.far.setAttribute("d", `M${half}${curve(half, z)}`);
      wire.whole.setAttribute("d", `M${a}${curve(a, half)}${curve(half, z)}`);
      const turn = beside ? (left ? 0 : 180) : 90;
      const scale = beside ? 1 : 0.8;
      wire.plug.setAttribute("transform", `translate(${end}) rotate(${turn + side * 28 * out}) scale(${scale})`);
      wire.socket.setAttribute("transform", `translate(${half}) rotate(${turn}) scale(${scale})`);
      wire.near.style.opacity = wire.plug.style.opacity = String(1 - out / 2);
    }
  };

  /** Sends a light along a player's wire, to the room or from it. */
  const pulse = async (player: Player, toRoom: boolean, color = "#fff", size = 7) => {
    const light = make("g", { fill: color }, wires);
    make("circle", { r: size * 2.1, opacity: 0.28 }, light);
    make("circle", { r: size }, light);
    const length = player.wire.whole.getTotalLength();
    await tween(430, (k) => {
      const { x, y } = player.wire.whole.getPointAtLength(length * (toRoom ? k : 1 - k));
      light.setAttribute("transform", `translate(${x},${y})`);
    });
    light.remove();
  };

  const plug = async (player: Player, on: boolean) => {
    player.online = on;
    const from = player.out;
    await tween(380, (k) => {
      player.out = from + ((on ? 0 : 1) - from) * k;
      lay();
    });
  };

  /** Adds a line to the room's list. An event has a dot for each player, filled when that player has it. */
  const row = (kind: "event" | "ask" | "bad", number: number | string, text: string) => {
    const line = document.createElement("li");
    line.className = kind;
    const words = document.createElement("span");
    const count = document.createElement("b");
    count.textContent = String(number);
    words.append(count, text);
    line.append(words);
    if (kind === "event") line.append(document.createElement("i"), document.createElement("i"));
    events.append(line);
    while (events.children.length > 5) events.firstElementChild!.remove();
    return line;
  };
  const receive = (player: Player, lines: Iterable<Element> = events.querySelectorAll(".event")) => {
    for (const line of lines) line.querySelectorAll("i")[player === ada ? 0 : 1]!.classList.add("has");
  };
  const flash = async (kind: "on" | "no") => {
    room.classList.add(kind);
    await wait(300);
    room.classList.remove(kind);
  };

  for (const [i, san] of OPERA.slice(0, START).entries()) row("event", i + 1, san);
  for (const player of players) {
    show(player, START_FEN, ["g4", "f3"]);
    receive(player);
  }
  new ResizeObserver(lay).observe(stage);

  let game: Chess;
  try {
    game = new (await import("chess.js")).Chess();
  } catch {
    tell("The demo couldn’t load. The rest of the page works without it.");
    return;
  }

  const buttons = { cut: find<HTMLButtonElement>(".cut"), play: find<HTMLButtonElement>(".play"), cheat: find<HTMLButtonElement>(".cheat"), again: find<HTMLButtonElement>(".again") };
  let busy = false;
  let touched = false;
  let picked: { player: Player; square: string } | undefined;
  let last: string[] = [];
  const seatOf = (color: Color) => (color === "w" ? ada : ben);
  const count = () => game.history().length;

  const refresh = () => {
    const over = game.isGameOver();
    const turn = seatOf(game.turn());
    for (const player of players) {
      const behind = count() - player.seen;
      player.root.classList.toggle("off", !player.online);
      player.state.textContent = !player.online ? (behind ? `${behind} behind` : "offline") : over ? "game over" : turn === player ? "to move" : "waiting";
    }
    buttons.play.disabled = buttons.cheat.disabled = busy || over || !turn.online;
    buttons.cut.disabled = buttons.again.disabled = busy;
    buttons.cut.textContent = ben.online ? "Cut Ben’s connection" : "Reconnect Ben";
  };

  const pick = (player: Player, square?: string) => {
    for (const element of player.marks) element.remove();
    player.marks = [];
    picked = square ? { player, square } : undefined;
    if (!square) return;
    player.marks.push(mark(player, square, "picked"));
    if (game.turn() !== player.color) return;
    const targets = new Set(game.moves({ square: square as Square, verbose: true }).map((move) => move.to));
    for (const target of targets) player.marks.push(mark(player, target, "goal"));
  };

  /** Does one thing at a time: the buttons and the boards wait until it is done. */
  const run = async (work: () => Promise<void>) => {
    if (busy) return;
    busy = true;
    refresh();
    try {
      await work();
    } finally {
      busy = false;
      refresh();
    }
  };
  const clear = () => {
    for (const line of events.querySelectorAll(".bad")) line.remove();
  };

  const command = (player: Player, from: string, to: string) => run(async () => {
    pick(player);
    clear();
    tell(`${player.name} asks the room: move ${from} to ${to}.`);
    await pulse(player, true);
    const ask = row("ask", "…", `${player.name}: ${from} to ${to}`);
    let san: string | undefined;
    let reason = "It’s not your turn";
    if (game.turn() === player.color) {
      reason = "That move is not legal";
      try {
        san = game.move({ from, to, promotion: "q" }).san;
      } catch {
        // The room refuses it below.
      }
    }
    await flash(san ? "on" : "no");
    ask.remove();
    if (!san) {
      row("bad", "×", `${from} to ${to}, rejected`);
      await pulse(player, false, REFUSED);
      tell(`“${reason}.” Nothing changed, and ${player === ada ? "Ben" : "Ada"} never heard of it.`, "bad");
      return;
    }

    last = [from, to];
    const line = row("event", count(), san);
    document.dispatchEvent(new CustomEvent("match"));
    await Promise.all(players.filter(({ online }) => online).map(async (to) => {
      await pulse(to, false, to.paint);
      show(to, game.fen(), last);
      to.seen = count();
      receive(to, [line]);
    }));
    await wait(420);
    const end = game.isCheckmate() ? " Checkmate." : "";
    if (ben.online) tell(`Committed, then sent. Both players have event ${count()}, ${san}.${end}`, "good");
    else tell(`Ada has ${san}. Ben is offline, so his board is out of date.${end}`);
  });

  /** The next move of the opera game or, when the visitor has left it, checkmate or any legal move. */
  const next = async () => {
    const played = game.history();
    const moves = game.moves({ verbose: true });
    const known = played.every((san, i) => san === OPERA[i]) ? OPERA[played.length] : undefined;
    const move = moves.find(({ san }) => san === known) ?? moves.find(({ san }) => san.endsWith("#")) ?? moves[Math.floor(Math.random() * moves.length)];
    if (move) await command(seatOf(move.color), move.from, move.to);
  };

  /** Asks for a move that is not legal: a pawn, if there is one, goes three or four squares. */
  const cheat = async () => {
    const color = game.turn();
    const men = game.board().flat().filter((man) => man?.color === color).sort((a, b) => Number(b!.type === "p") - Number(a!.type === "p"));
    for (const man of men) {
      const { square } = man!;
      const legal = game.moves({ square, verbose: true }).map((move) => String(move.to));
      const target = [3, -3, 4, -4].map((step) => Number(square[1]) + (color === "w" ? step : -step))
        .filter((rank) => rank > 0 && rank < 9).map((rank) => `${square[0]}${rank}`).find((to) => !legal.includes(to));
      if (target) {
        await command(seatOf(color), square, target);
        return;
      }
    }
  };

  const cut = () => run(async () => {
    pick(ben);
    clear();
    if (ben.online) {
      const done = plug(ben, false);
      refresh();
      await done;
      await pulse(ada, false, ada.paint);
      const then = game.isGameOver() ? "" : game.turn() === "w" ? " Play a move while he’s away." : " It’s his turn, so reconnect him to go on.";
      tell(`The room tells Ada that Ben is reconnecting, and keeps his seat.${then}`);
      return;
    }
    const behind = count() - ben.seen;
    await plug(ben, true);
    await pulse(ben, true);
    await flash("on");
    await pulse(ben, false, ben.paint, 11);
    show(ben, game.fen(), last);
    ben.seen = count();
    receive(ben);
    refresh();
    await wait(420);
    tell(behind ? "Ben is back. One snapshot of the game brought his board up to date." : "Ben is back, and he missed nothing.", "good");
  });

  const reset = () => {
    for (const player of players) pick(player);
    game.reset();
    events.replaceChildren();
    for (const [i, san] of OPERA.slice(0, START).entries()) {
      const move = game.move(san);
      last = [move.from, move.to];
      row("event", i + 1, san);
    }
    for (const player of players) {
      show(player, game.fen(), last);
      player.seen = count();
      receive(player);
    }
  };

  buttons.cut.onclick = () => void cut();
  buttons.play.onclick = () => void next();
  buttons.cheat.onclick = () => void cheat();
  buttons.again.onclick = () => void run(async () => {
    if (!ben.online) await plug(ben, true);
    reset();
    tell("A fresh game. Click a piece to move it, or let the page play.");
  });
  for (const player of players) {
    player.board.addEventListener("click", (event) => {
      if (busy) return;
      if (!player.online) {
        tell("Ben is offline. Reconnect him first.");
        return;
      }
      const box = player.board.getBoundingClientRect();
      const x = Math.min(7, Math.floor(((event.clientX - box.left) / box.width) * 8));
      const y = Math.min(7, Math.floor(((event.clientY - box.top) / box.height) * 8));
      const square = player === ada ? `${FILES[x]}${8 - y}` : `${FILES[7 - x]}${y + 1}`;
      const mine = player.men.get(square)?.kind[0] === player.color;
      const from = picked?.player === player ? picked.square : undefined;
      if (from && !mine) {
        void command(player, from, square);
        return;
      }
      for (const each of players) pick(each);
      if (!mine || from === square) return;
      pick(player, square);
      tell(`${player.name} picks ${square}. Click any square: the room decides if the move is legal.`);
    });
  }

  reset();
  refresh();

  // One move by itself when the boards come into view, so that the first thing people see is the room at work.
  root.addEventListener("pointerdown", () => (touched = true), { once: true });
  root.addEventListener("keydown", () => (touched = true), { once: true });
  const seen = new IntersectionObserver((entries) => {
    if (!entries.some((entry) => entry.isIntersecting)) return;
    seen.disconnect();
    setTimeout(() => {
      if (!touched && !busy) void next();
    }, 1200);
  }, { threshold: 0.6 });
  if (!calm.matches) seen.observe(stage);
}
