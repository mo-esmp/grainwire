// The chess sample to play on the page about apps: two players, and the room between them. The visitor plays one of them,
// and src/opponent.ts the other. The room takes one command at a time, sends nothing before the commit, and brings a
// player who was away up to date with one snapshot. It is a picture of what GrainWire does; no server is involved.

import type { Chess, Color, PieceSymbol, Square } from "chess.js";
import { answer } from "./opponent";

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
  /** The trail that the last move left. */
  trail: SVGElement | undefined;
  /** The squares that show which piece is picked and where it can go. */
  marks: HTMLElement[];
  /** The square the keyboard is on, and the frame that shows it. */
  cursor: string;
  frame: HTMLElement;
  /** How many events this player has. */
  seen: number;
  /** How far the plug is out of its socket, from 0 to 1. */
  out: number;
  wire: { near: SVGPathElement; far: SVGPathElement; whole: SVGPathElement; plug: SVGGElement; socket: SVGGElement };
}

type Point = [x: number, y: number];

/** The first eight moves of Morphy's game at the opera, Paris 1858. The visitor takes over from there. */
const OPERA = "e4 e5 Nf3 d6 d4 Bg4 dxe5 Bxf3".split(" ");
const START_FEN = "rn1qkbnr/ppp2ppp/3p4/4P3/4P3/5b2/PPP2PPP/RNBQKB1R w KQkq - 0 5";
const REFUSED = "#ff7b71";
const FILES = "abcdefgh";
const NAMES: Record<PieceSymbol, string> = { p: "pawn", n: "knight", b: "bishop", r: "rook", q: "queen", k: "king" };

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

/** The square under a point of the window, or none outside the board. */
function squareAt(player: Player, clientX: number, clientY: number): string | undefined {
  const box = player.board.getBoundingClientRect();
  const x = Math.floor(((clientX - box.left) / box.width) * 8);
  const y = Math.floor(((clientY - box.top) / box.height) * 8);
  if (x < 0 || y < 0 || x > 7 || y > 7) return undefined;
  return player.color === "w" ? `${FILES[x]}${8 - y}` : `${FILES[7 - x]}${y + 1}`;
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
  player.trail?.remove();
  player.trail = undefined;
  if (last.length === 2) {
    const [[ax, ay], [bx, by]] = [place(player, last[0]!), place(player, last[1]!)];
    player.trail = make("svg", { class: "trail", viewBox: "0 0 8 8" }, player.board);
    make("path", { d: `M${ax + 0.5} ${ay + 0.5}L${bx + 0.5} ${by + 0.5}`, pathLength: 1 }, player.trail);
    make("circle", { cx: ax + 0.5, cy: ay + 0.5, r: 0.17 }, player.trail);
  }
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
    const board = seat.querySelector<HTMLElement>(".board")!;
    const frame = document.createElement("i");
    frame.className = "cursor";
    board.append(frame);
    return { color, name, paint, root: seat, board, cursor: color === "w" ? "e2" : "e7", frame, state: seat.querySelector<HTMLElement>("p span")!, online: true, men: new Map(), trail: undefined, marks: [], seen: 0, out: 0, wire };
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
      // On a narrow page a board is above the room, or below it.
      const below = from.top > middle.top;
      const down = below ? -1 : 1;
      const a: Point = beside ? [(left ? from.right : from.left) - box.left, from.top - box.top + from.height * 0.62] : [from.left - box.left + from.width / 2, (below ? from.top : from.bottom) - box.top];
      const z: Point = beside ? [(left ? middle.left : middle.right) - box.left, middle.top - box.top + middle.height * 0.4] : [middle.left - box.left + middle.width * (left ? 0.2 : 0.8), (below ? middle.bottom : middle.top) - box.top];
      const way: Point = beside ? [side, 0] : [0, down];
      const bend = beside ? 30 : 16;
      const half: Point = [(a[0] + z[0]) / 2, (a[1] + z[1]) / 2];
      const end: Point = beside ? [half[0] - side * 16 * out, half[1] + 34 * out] : [half[0] - side * 16 * out, half[1] - down * 9 * out];
      const curve = (p: Point, q: Point) => `C${p[0] + way[0] * bend} ${p[1] + way[1] * bend} ${q[0] - way[0] * bend} ${q[1] - way[1] * bend} ${q[0]} ${q[1]}`;
      wire.near.setAttribute("d", `M${a}${curve(a, end)}`);
      wire.far.setAttribute("d", `M${half}${curve(half, z)}`);
      wire.whole.setAttribute("d", `M${a}${curve(a, half)}${curve(half, z)}`);
      const turn = beside ? (left ? 0 : 180) : 90 * down;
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
    await tween(320, (k) => {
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
    await wait(220);
    room.classList.remove(kind);
  };

  for (const [i, san] of OPERA.entries()) row("event", i + 1, san);
  for (const player of players) {
    show(player, START_FEN, ["g4", "f3"]);
    receive(player);
  }
  const resized = new ResizeObserver(lay);
  for (const element of [stage, ada.root, ben.root]) resized.observe(element);

  let game: Chess;
  let Rules: typeof Chess;
  try {
    ({ Chess: Rules } = await import("chess.js"));
    game = new Rules();
  } catch {
    tell("The demo couldn’t load. The rest of the page works without it.");
    return;
  }

  const buttons = { cut: find<HTMLButtonElement>(".cut"), play: find<HTMLButtonElement>(".play"), cheat: find<HTMLButtonElement>(".cheat"), again: find<HTMLButtonElement>(".again") };
  const sides = [...root.querySelectorAll<HTMLInputElement>("input[name=side]")];
  const promotion = find(".promotion");
  const spoken = find(".spoken");
  let busy = false;
  /** The players the visitor moves. The page moves the others. */
  let mine: readonly Player[] = [ada];
  /** Goes up when the page's own player has to stop thinking. */
  let thought = 0;
  let thinking = false;
  let picked: { player: Player; square: string } | undefined;
  let last: string[] = [];
  const seatOf = (color: Color) => (color === "w" ? ada : ben);
  const count = () => game.history().length;

  const refresh = () => {
    const over = game.isGameOver();
    const turn = seatOf(game.turn());
    for (const player of players) {
      const behind = count() - player.seen;
      const moves = !over && turn === player;
      player.root.classList.toggle("off", !player.online);
      player.board.classList.toggle("ready", moves && player.online && !busy && mine.includes(player));
      player.state.textContent = !player.online ? (behind ? `${behind} behind` : "offline")
        : over ? (game.isCheckmate() ? (turn === player ? "checkmate" : "won") : "draw")
        : !moves ? "waiting" : thinking ? "thinking" : mine.includes(player) ? "your move" : "to move";
    }
    buttons.play.disabled = buttons.cheat.disabled = busy || over || !turn.online || !mine.includes(turn);
    buttons.cut.disabled = buttons.again.disabled = busy;
    for (const side of sides) side.disabled = busy;
    buttons.cut.textContent = ben.online ? "Cut Ben’s connection" : "Reconnect Ben";
  };

  /** How the game ended, or nothing while it goes on. */
  const ending = () => (game.isCheckmate() ? ` Checkmate, ${seatOf(game.turn()) === ada ? "Ben" : "Ada"} wins.`
    : game.isStalemate() ? " Stalemate, so it’s a draw." : game.isGameOver() ? " It’s a draw." : game.isCheck() ? " Check." : "");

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
    thought++;
    thinking = false;
    refresh();
    try {
      await work();
    } finally {
      busy = false;
      refresh();
      void respond();
    }
  };
  const clear = () => {
    for (const line of events.querySelectorAll(".bad")) line.remove();
  };

  /** Lets the page's own player move when it is their turn and they are connected. */
  const respond = async () => {
    const player = seatOf(game.turn());
    if (busy || game.isGameOver() || !player.online || mine.includes(player)) return;
    const turn = ++thought;
    const stopped = () => turn !== thought;
    thinking = true;
    refresh();
    const [move] = await Promise.all([answer(new Rules(game.fen()), stopped), wait(600)]);
    if (stopped() || !move) return;
    await command(player, move.from, move.to, move.promotion);
  };

  const command = (player: Player, from: string, to: string, promoted: PieceSymbol = "q") => run(async () => {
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
        san = game.move({ from, to, promotion: promoted }).san;
      } catch {
        // The room refuses it below.
      }
    }
    await flash(san ? "on" : "no");
    ask.remove();
    if (!san) {
      // A piece that was dropped goes back to where it was.
      const man = player.men.get(from);
      if (man) put(player, man.element, from);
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
    await wait(240);
    const end = ending();
    const now = seatOf(game.turn());
    const yours = !end && !mine.includes(player) && mine.includes(now) && now.online ? ` Your move, ${now.name}.` : "";
    if (yours) tell(`${player.name} played ${san}: event ${count()}, and both players have it.${yours}`, "good");
    else if (ben.online) tell(`Committed, then sent. Both players have event ${count()}, ${san}.${end}`, "good");
    else tell(`Ada has ${san}. Ben is offline, so his board is out of date.${end}`);
  });

  /** Plays a move for the visitor. */
  const next = async () => {
    const player = seatOf(game.turn());
    const turn = ++thought;
    const move = await answer(new Rules(game.fen()), () => turn !== thought);
    if (move && turn === thought) await command(player, move.from, move.to, move.promotion);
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
      const then = game.isGameOver() ? "" : game.turn() === "b" ? " It’s his turn, so reconnect him to go on." : mine.includes(ada) ? " Play a move while he’s away." : " Ada plays on without him.";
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
    await wait(240);
    tell(behind ? "Ben is back. One snapshot of the game brought his board up to date." : "Ben is back, and he missed nothing.", "good");
  });

  const reset = (moves: readonly string[]) => {
    for (const player of players) pick(player);
    game.reset();
    last = [];
    events.replaceChildren();
    for (const [i, san] of moves.entries()) {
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

  const invite = () => {
    const [player] = mine;
    if (mine.length === 2) return "You play both sides. Drag a piece, or click it and then a square.";
    const other = player === ada ? "Ben" : "Ada";
    return `You play ${player!.name}. Drag a piece, or click it and then a square: the room decides, and ${other} answers.`;
  };

  buttons.cut.onclick = () => void cut();
  buttons.play.onclick = () => void next();
  buttons.cheat.onclick = () => void cheat();
  buttons.again.onclick = () => void run(async () => {
    clear();
    if (!ben.online) await plug(ben, true);
    reset([]);
    tell(`A new game. ${invite()}`);
  });
  for (const side of sides) {
    side.onchange = () => void run(async () => {
      stage.dataset["side"] = side.value;
      mine = side.value === "both" ? players : side.value === "ada" ? [ada] : [ben];
      for (const each of players) pick(each);
      tell(invite());
      lay();
    });
  }

  // ---- the visitor's hands

  /** Asks which piece a pawn becomes. Returns nothing when the visitor changes their mind. */
  const choose = (player: Player) => new Promise<PieceSymbol | undefined>((resolve) => {
    const done = (kind?: PieceSymbol) => {
      promotion.hidden = true;
      promotion.replaceChildren();
      removeEventListener("pointerdown", away, true);
      removeEventListener("keydown", escape, true);
      resolve(kind);
    };
    const away = (event: Event) => {
      if (!promotion.contains(event.target as Node)) done();
    };
    const escape = (event: KeyboardEvent) => {
      if (event.key === "Escape") done();
    };
    for (const [kind, name] of [["q", "Queen"], ["r", "Rook"], ["b", "Bishop"], ["n", "Knight"]] as const) {
      const button = document.createElement("button");
      button.type = "button";
      button.setAttribute("aria-label", name);
      make("use", { href: `#piece-${kind}` }, make("svg", { class: player.color, viewBox: "0 0 45 45" }, button));
      button.onclick = () => done(kind);
      promotion.append(button);
    }
    player.root.append(promotion);
    promotion.hidden = false;
    promotion.querySelector("button")!.focus({ preventScroll: true });
    addEventListener("pointerdown", away, true);
    addEventListener("keydown", escape, true);
  });

  const ask = async (player: Player, from: string, to: string) => {
    const legal = game.moves({ verbose: true }).some((move) => move.from === from && move.to === to && move.promotion);
    const kind = legal ? await choose(player) : "q";
    const man = player.men.get(from);
    if (kind) await command(player, from, to, kind);
    else if (man) put(player, man.element, from);
  };

  /** True when the visitor may touch a board now. Says why when not. */
  const free = (player: Player) => {
    if (busy) return false;
    if (!player.online) tell("Ben is offline. Reconnect him first.");
    else if (!mine.includes(player)) tell(`The page plays ${player.name}. Choose “Both” to move ${player === ada ? "her" : "his"} pieces too.`);
    else return true;
    return false;
  };

  /** A click on a square, or Enter on it: the first picks a piece, the second says where it goes. */
  const touch = (player: Player, square: string) => {
    const own = player.men.get(square)?.kind[0] === player.color;
    const from = picked?.player === player ? picked.square : undefined;
    if (from && !own) {
      void ask(player, from, square);
      return;
    }
    for (const each of players) pick(each);
    if (!own || from === square) return;
    pick(player, square);
    tell(`${player.name} picks ${square}. Any square will do: the room decides if the move is legal.`);
  };

  for (const player of players) {
    const { board } = player;
    let drag: { pointer: number; from: string; man: Man; x: number; y: number; moved: boolean; over?: HTMLElement } | undefined;
    let dragged = false;

    /** Ends a drag. Without a square the piece goes back. */
    const drop = (square?: string) => {
      if (!drag) return;
      const { from, man, over, moved } = drag;
      drag = undefined;
      over?.remove();
      man.element.classList.remove("held");
      if (!moved) return;
      put(player, man.element, square && square !== from ? square : from);
      if (square && square !== from) void ask(player, from, square);
    };

    board.addEventListener("pointerdown", (event) => {
      const square = squareAt(player, event.clientX, event.clientY);
      const man = square && player.men.get(square);
      board.classList.remove("keys-on");
      if (event.button !== 0 || !square || !man || man.kind[0] !== player.color || busy || !player.online || !mine.includes(player)) return;
      drag = { pointer: event.pointerId, from: square, man, x: event.clientX, y: event.clientY, moved: false };
      board.setPointerCapture(event.pointerId);
    });
    board.addEventListener("pointermove", (event) => {
      if (drag?.pointer !== event.pointerId) return;
      if (!drag.moved) {
        if (Math.hypot(event.clientX - drag.x, event.clientY - drag.y) < 5) return;
        drag.moved = true;
        for (const each of players) pick(each);
        pick(player, drag.from);
        drag.man.element.classList.add("held");
        drag.over = mark(player, drag.from, "over-square");
      }
      const box = board.getBoundingClientRect();
      const size = box.width / 8;
      drag.man.element.style.transform = `translate(${event.clientX - box.left - size / 2}px, ${event.clientY - box.top - size / 2}px) scale(1.18)`;
      const over = squareAt(player, event.clientX, event.clientY);
      drag.over!.hidden = !over;
      if (over) put(player, drag.over!, over);
    });
    board.addEventListener("pointerup", (event) => {
      if (drag?.pointer !== event.pointerId) return;
      const { moved } = drag;
      const square = squareAt(player, event.clientX, event.clientY);
      // While a piece was in the air, the room may have been given something else to do.
      drop(busy ? undefined : square);
      if (moved) {
        pick(player);
        // The click that may follow belongs to the drag.
        dragged = true;
        setTimeout(() => (dragged = false));
      }
    });
    board.addEventListener("pointercancel", () => drop());
    board.addEventListener("click", (event) => {
      const square = squareAt(player, event.clientX, event.clientY);
      if (square && !dragged && free(player)) touch(player, square);
    });
    board.addEventListener("keydown", (event) => {
      const [dx, dy] = { ArrowLeft: [-1, 0], ArrowRight: [1, 0], ArrowUp: [0, -1], ArrowDown: [0, 1] }[event.key] ?? [];
      if (dx !== undefined && dy !== undefined) {
        const [x, y] = place(player, player.cursor);
        const column = Math.min(7, Math.max(0, x + dx));
        const line = Math.min(7, Math.max(0, y + dy));
        player.cursor = player.color === "w" ? `${FILES[column]}${8 - line}` : `${FILES[7 - column]}${line + 1}`;
        put(player, player.frame, player.cursor);
        board.classList.add("keys-on");
        const kind = player.men.get(player.cursor)?.kind;
        spoken.textContent = kind ? `${player.cursor}, ${kind[0] === "w" ? "white" : "black"} ${NAMES[kind[1] as PieceSymbol]}` : `${player.cursor}, empty`;
      } else if (event.key === "Enter" || event.key === " ") {
        board.classList.add("keys-on");
        if (free(player)) touch(player, player.cursor);
      } else if (event.key === "Escape") {
        pick(player);
      } else {
        return;
      }
      event.preventDefault();
    });
    put(player, player.frame, player.cursor);
  }

  reset(OPERA);
  refresh();
  tell(`Ben just played Bxf3. ${invite()}`);
}
