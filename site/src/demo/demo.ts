import { Chess } from "chess.js";
import type { Color, Move, Square } from "chess.js";
import { Scene, colours } from "./scene";
import type { Board } from "./scene";

// The demo of the home page. It plays both players and the room in the page, with no server, and keeps to what
// docs/guarantees.md promises: one command at a time, nothing sent before the commit, a snapshot after a reconnect.

/** Morphy's opera game, which the "next move" button plays as long as nobody leaves it. */
const opera = ("e4 e5 Nf3 d6 d4 Bg4 dxe5 Bxf3 Qxf3 dxe5 Bc4 Nf6 Qb3 Qe7 Nc3 c6 Bg5 b5 Nxb5 cxb5 Bxb5+ Nbd7 O-O-O Rd8 "
  + "Rxd7 Rxd7 Rd1 Qe6 Bxd7+ Nxd7 Qb8+ Nxb8 Rd8#").split(" ");
const opening = 8;

function element<T extends HTMLElement>(id: string): T {
  const found = document.getElementById(id);
  if (!found) throw new Error(`The page has no #${id}.`);
  return found as T;
}

export async function start(): Promise<void> {
  const stage = element("stage");
  const canvas = element<HTMLCanvasElement>("view");
  const say = element("say");
  const tags: Record<Color, HTMLElement> = { w: element("tag-w"), b: element("tag-b") };
  const buttons = { cut: element<HTMLButtonElement>("cut"), play: element<HTMLButtonElement>("play"), cheat: element<HTMLButtonElement>("cheat"), again: element<HTMLButtonElement>("again") };

  const scene = new Scene(stage, canvas, tags);
  const { ada, ben } = scene;
  const game = new Chess();
  let busy = false;
  let chosen: { board: Board; square: Square } | undefined;
  let lastMove: [Square, Square] | undefined;

  const player = (color: Color) => (color === "w" ? ada : ben);
  const other = (board: Board) => (board === ada ? ben : ada);

  function tell(text: string, tone: "" | "good" | "bad" = ""): void {
    say.textContent = text;
    say.dataset["tone"] = tone;
  }

  function refresh(): void {
    const over = game.isGameOver();
    const turn = player(game.turn());
    for (const board of scene.boards) {
      const tag = tags[board.colour];
      tag.classList.toggle("off", !board.online);
      tag.querySelector("span")!.textContent = !board.online ? "offline" : over ? "game over" : turn === board ? "to move" : "waiting";
    }
    buttons.play.disabled = buttons.cheat.disabled = busy || over || !turn.online;
    buttons.cut.disabled = buttons.again.disabled = busy;
    buttons.cut.textContent = ben.online ? "Cut Ben’s connection" : "Reconnect Ben";
  }

  function choose(board: Board, square?: Square): void {
    chosen = square && { board, square };
    const targets = square && game.turn() === board.colour ? game.moves({ square, verbose: true }).map((move) => move.to) : [];
    scene.choose(board, square, targets);
  }

  /** One thing happens at a time, as in a room. */
  async function run(work: () => Promise<void>): Promise<void> {
    if (busy) return;
    busy = true;
    refresh();
    try {
      await work();
    } finally {
      busy = false;
      refresh();
    }
  }

  const command = (board: Board, from: Square, to: Square) => run(async () => {
    choose(board);
    tell(`${board.name} asks the room: move ${from} to ${to}.`);
    await scene.lift(board, from, true);
    await scene.pulse(board, "room", colours.sent);

    let refusal = "";
    let done: Move | undefined;
    if (game.turn() !== board.colour) {
      refusal = "It’s not your turn";
    } else {
      try {
        done = game.move({ from, to, promotion: "q" });
      } catch {
        refusal = "That move is not legal";
      }
    }

    await scene.think(!done);
    if (!done) {
      await scene.pulse(board, "player", colours.refused);
      await scene.lift(board, from, false);
      tell(`Rejected: “${refusal}.” Nothing changed, and ${other(board).name} never heard of it.`, "bad");
      return;
    }

    lastMove = [done.from, done.to];
    await Promise.all(scene.boards.filter((to) => to.online).map(async (to) => {
      await scene.pulse(to, "player", colours.ok);
      await scene.show(to, game.fen(), lastMove);
    }));
    const end = game.isCheckmate() ? " Checkmate." : "";
    if (ben.online) tell(`Committed, then sent. Both players got event ${game.history().length}: ${done.san}.${end}`, "good");
    else tell(`Committed. Ada sees ${done.san}. Ben’s board is now out of date.${end}`, "bad");
  });

  async function reset(): Promise<void> {
    for (const board of scene.boards) choose(board);
    game.reset();
    for (const san of opera.slice(0, opening)) game.move(san);
    const last = game.history({ verbose: true }).at(-1);
    lastMove = last && [last.from, last.to];
    await Promise.all(scene.boards.map((board) => scene.show(board, game.fen(), lastMove)));
  }

  buttons.play.onclick = () => {
    const played = game.history();
    const moves = game.moves({ verbose: true });
    const scripted = played.every((san, i) => san === opera[i]) ? opera[played.length] : undefined;
    const move = moves.find((m) => m.san === scripted) ?? moves.find((m) => m.san.endsWith("#")) ?? moves[Math.floor(Math.random() * moves.length)];
    if (move) void command(player(move.color), move.from, move.to);
  };

  buttons.cheat.onclick = () => {
    // A pawn that runs three squares, or any other jump of three or four that the rules refuse.
    const color = game.turn();
    const men = game.board().flat().filter((piece) => piece?.color === color).sort((a, b) => Number(b?.type === "p") - Number(a?.type === "p"));
    for (const man of men) {
      if (!man) continue;
      const legal = game.moves({ square: man.square, verbose: true }).map((move) => move.to);
      const goal = [3, -3, 4, -4]
        .map((step) => Number(man.square[1]) + (color === "w" ? step : -step))
        .filter((rank) => rank >= 1 && rank <= 8)
        .map((rank) => `${man.square[0]}${rank}` as Square)
        .find((square) => !legal.includes(square));
      if (goal) {
        void command(player(color), man.square, goal);
        return;
      }
    }
  };

  buttons.cut.onclick = () => run(async () => {
    choose(ben);
    if (ben.online) {
      await scene.connect(ben, false);
      refresh();
      await scene.think();
      await scene.pulse(ada, "player", colours.presence);
      tell(`Ada is told Ben is reconnecting. His seat is kept. ${game.isGameOver() ? "The game is over, but the room is still there." : game.turn() === "w" ? "Play a move while he’s away." : "It’s his turn, so reconnect him to go on."}`);
      return;
    }

    const behind = ben.fen !== game.fen();
    await scene.connect(ben, true);
    refresh();
    await scene.pulse(ben, "room", colours.sent);
    await scene.think();
    await scene.pulse(ben, "player", colours.ok, 2.8, 620);
    await scene.show(ben, game.fen(), lastMove);
    tell(behind ? "Ben is back. The room sent him one snapshot, and his board caught up without a reload." : "Ben is back. The snapshot shows he missed nothing.", "good");
  });

  buttons.again.onclick = () => run(async () => {
    if (!ben.online) await scene.connect(ben, true);
    await reset();
    tell("A fresh game. Click a piece to move it, or let the page play.");
  });

  canvas.addEventListener("click", (event) => {
    if (busy) return;
    const under = scene.under(event);
    const target = under[0];
    if (!target) return;

    const mine = ({ board, square }: { board: Board; square: Square }) => board.men.get(square)?.color === board.colour;
    if (chosen && target.board === chosen.board && !mine(target)) {
      void command(chosen.board, chosen.square, target.square);
      return;
    }

    const own = under.find(mine);
    if (own && !own.board.online) {
      tell("Ben is offline. Reconnect him first.");
      return;
    }
    const again = own?.board === chosen?.board && own?.square === chosen?.square;
    for (const board of scene.boards) choose(board);
    if (own && !again) {
      choose(own.board, own.square);
      tell(`${own.board.name} picks ${own.square}. Click any square: the room decides if the move is legal.`);
    }
  });

  await reset();
  stage.classList.add("ready");
  refresh();
  if (import.meta.env.DEV || location.hash === "#test") Object.assign(window, { demo: { scene, game } });
}
