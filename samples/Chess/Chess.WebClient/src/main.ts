import { connect, NotConnectedError, OutcomeUnknownError, RejectedError } from "@grainwire/client";
import type { ConnectionState, GrainWireClient, TypedRoom } from "@grainwire/client";
import { compare, parseFen, renderBoard } from "./board";
import type { Color, Motion } from "./board";
import { ChessRoom } from "./chess.contract";
import type { GameView } from "./chess.contract";

// The whole browser side of the chess sample. It keeps a copy of the game it gets from the server's snapshot,
// applies the events that follow, and draws it. Everything about connections, ordering and catching up is
// done by @grainwire/client.
//
// The commands, the events and their data are declared once, in Chess.Contracts/ChessContract.cs. Building that
// project writes them as types into chess.contract.ts, so a wrong command name or a field that does not exist is
// an error here, before the page runs.

const app = document.querySelector<HTMLDivElement>("#app")!;
let client: GrainWireClient | undefined;
let room: TypedRoom<ChessRoom> | undefined;
let game: GameView | undefined;
let clockOffset = 0; // server time minus this computer's time
let selected: string | undefined;
let motion: Motion | undefined; // the last change of the position, which the board shows as movement
let dropped: string | undefined; // the square a piece was dropped on: it is there already, and need not slide
let notice = "";
let closedMessage = "";
let clockTimer: ReturnType<typeof setInterval> | undefined;

/** A press on one of your pieces. It becomes a drag once the pointer has moved a little. */
interface Drag {
  from: string;
  pointerId: number;
  startX: number;
  startY: number;
  /** The copy of the piece that follows the pointer. Set when the press has become a drag. */
  ghost?: HTMLElement;
  /** The square under the pointer. */
  over?: string;
}

let drag: Drag | undefined;

// ---------------------------------------------------------------- who you are

function playerName(): string {
  let name = localStorage.getItem("chess.name");
  if (!name) {
    name = `guest-${Math.random().toString(36).slice(2, 6)}`;
    localStorage.setItem("chess.name", name);
  }

  return name;
}

function escapeHtml(text: string): string {
  return text.replace(/[&<>"']/g, (c) => ({ "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;", "'": "&#39;" })[c]!);
}

// ---------------------------------------------------------------- pages

function route(): void {
  const match = /^#\/g\/([A-Za-z0-9_-]+)(?:\/new\/(\d+))?$/.exec(location.hash);
  if (match) void openGame(match[1]!, match[2] ? Number(match[2]) : undefined);
  else showHome();
}

function showHome(): void {
  void leaveGame();
  app.innerHTML = `
    <main class="home">
      <h1>GrainWire Chess</h1>
      <p class="lead">A sample for GrainWire. Each game lives in one Orleans grain on the server; moves travel over MQTT.</p>
      <label>Your name <input id="name" maxlength="24" autocomplete="nickname" value="${escapeHtml(playerName())}" /></label>
      <label>Minutes per player
        <select id="minutes"><option>1</option><option>3</option><option>5</option><option selected>10</option><option>30</option></select>
      </label>
      <button id="create" class="primary">Create a game</button>
      <p class="hint">You get a link to send to your opponent. Anyone else who opens it watches the game.</p>
    </main>`;
  const name = app.querySelector<HTMLInputElement>("#name")!;
  name.addEventListener("change", () => {
    const value = name.value.trim();
    if (value) localStorage.setItem("chess.name", value);
  });
  app.querySelector("#create")!.addEventListener("click", () => {
    const value = name.value.trim();
    if (value) localStorage.setItem("chess.name", value);
    const id = Array.from(crypto.getRandomValues(new Uint8Array(16)), (b) => b.toString(16).padStart(2, "0")).join("");
    location.hash = `#/g/${id}/new/${app.querySelector<HTMLSelectElement>("#minutes")!.value}`;
  });
}

async function openGame(id: string, createWithMinutes: number | undefined): Promise<void> {
  await leaveGame();
  closedMessage = "";
  notice = "";
  app.innerHTML = `<main class="game"><p class="status">Connecting…</p></main>`;
  try {
    if (!client) {
      client = await connect({
        url: `${location.protocol === "https:" ? "wss" : "ws"}://${location.host}/mqtt`,
        username: playerName(),
        token: "dev",
        // Nothing else on this page knows the difference: the same messages, in fewer bytes.
        format: new URLSearchParams(location.search).get("wire") === "msgpack" ? "msgpack" : "json",
      });
      client.onStateChange(() => render());
    }

    room = await client.join(ChessRoom, id, { create: createWithMinutes !== undefined, options: { minutes: createWithMinutes } });
  } catch (error) {
    app.innerHTML = `<main class="game"><p class="status">${escapeHtml(describe(error, "This game does not exist."))}</p><p><a href="#/">Create a new game</a></p></main>`;
    return;
  }

  // The link people share never carries the "create" part.
  if (createWithMinutes !== undefined) history.replaceState(null, "", `#/g/${id}`);

  room.onSnapshot((view) => {
    if (game) moveTo(view.fen);
    game = structuredClone(view);
    clockOffset = Date.parse(view.serverNow) - Date.now();
    selected = undefined;
    render();
  });
  room.on("started", (started) => {
    if (!game) return;
    Object.assign(game, { status: "playing", white: started.white, black: started.black, turnStartedAt: started.at });
    render();
  });
  room.on("moved", (moved) => {
    if (!game) return;
    game.moves.push(moved.san);
    moveTo(moved.fen);
    Object.assign(game, { fen: moved.fen, turn: moved.turn, check: moved.check, lastFrom: moved.from, lastTo: moved.to, whiteMs: moved.whiteMs, blackMs: moved.blackMs, turnStartedAt: moved.at });
    selected = undefined;
    render();
  });
  room.on("finished", (finished) => {
    if (!game) return;
    Object.assign(game, { status: "finished", result: finished.result, reason: finished.reason, whiteMs: finished.whiteMs, blackMs: finished.blackMs, turnStartedAt: null });
    render();
  });
  room.onPresence(() => render());
  room.onClosed((closed) => {
    closedMessage = closed.reason === "lost" ? "This game was lost on the server." : "This game was closed.";
    render();
  });

  clockTimer = setInterval(updateClocks, 250);
  render();
}

/** Notes what changes on the board, before the game takes its new position. */
function moveTo(fen: string): void {
  if (!game || game.fen === fen) return;
  motion = compare(parseFen(game.fen), parseFen(fen));
  if (dropped) motion.slides.delete(dropped);
  dropped = undefined;
}

async function leaveGame(): Promise<void> {
  if (clockTimer) clearInterval(clockTimer);
  clockTimer = undefined;
  endDrag();
  const leaving = room;
  room = undefined;
  game = undefined;
  selected = undefined;
  motion = undefined;
  dropped = undefined;
  await leaving?.leave().catch(() => undefined);
}

// ---------------------------------------------------------------- drawing

function myRole(): string {
  return room?.you?.role ?? "spectator";
}

function mySeat(): Color | undefined {
  const role = myRole();
  return role === "white" || role === "black" ? role : undefined;
}

function canMove(): boolean {
  return !!game && !!room && !room.closed && game.status === "playing" && game.turn === mySeat() && client?.state === "connected";
}

function remaining(seat: Color): number {
  if (!game) return 0;
  const base = seat === "white" ? game.whiteMs : game.blackMs;
  if (game.status !== "playing" || game.turn !== seat || !game.turnStartedAt) return base;
  return Math.max(0, base - Math.max(0, Date.now() + clockOffset - Date.parse(game.turnStartedAt)));
}

function clockText(ms: number): string {
  const total = Math.ceil(ms / 1000);
  return `${Math.floor(total / 60)}:${String(total % 60).padStart(2, "0")}`;
}

function updateClocks(): void {
  for (const seat of ["white", "black"] as const) {
    const element = app.querySelector<HTMLElement>(`[data-clock="${seat}"]`);
    if (element) element.textContent = clockText(remaining(seat));
  }
}

function seatCard(seat: Color): string {
  const player = seat === "white" ? game!.white : game!.black;
  const presence = player ? (room?.members.find((m) => m.player === player)?.status ?? "left") : undefined;
  const you = player !== null && player === room?.you?.player ? " (you)" : "";
  const badge =
    presence === "online" ? `<span class="presence online">online</span>`
    : presence === "reconnecting" ? `<span class="presence reconnecting">reconnecting…</span>`
    : presence === "left" ? `<span class="presence left">left</span>`
    : "";
  const active = game!.status === "playing" && game!.turn === seat ? " active" : "";
  return `
    <div class="seat ${seat}${active}" data-seat="${seat}">
      <span class="chip ${seat}" aria-hidden="true"></span>
      <span class="who">${player ? escapeHtml(player) + you : "Waiting for an opponent…"}</span>
      ${badge}
      <span class="clock" data-clock="${seat}">${clockText(remaining(seat))}</span>
    </div>`;
}

function statusText(): string {
  if (!game) return "";
  if (closedMessage) return closedMessage;
  const seat = mySeat();
  if (game.status === "waiting") return "Waiting for an opponent. Send them the invite link.";
  if (game.status === "finished") {
    const outcome = game.result === "draw" ? "Draw" : `${game.result === "white" ? "White" : "Black"} wins`;
    return `${outcome} (${game.reason}).`;
  }

  const mover = game.turn === "white" ? game.white : game.black;
  const turn = seat === game.turn ? "Your move" : `${mover ?? game.turn} to move`;
  return game.check ? `${turn}. Check!` : `${turn}.`;
}

/** Tells a player how to enter a move: by dragging, or with two clicks. It changes once a piece is picked by a click. */
function howToMove(): string {
  if (!game || !mySeat() || game.status !== "playing") return "";
  return selected
    ? "Now click the square to move it to. To cancel, click the same piece again."
    : "To move a piece, drag it to a square, or click it and then click the square.";
}

function connectionText(state: ConnectionState | undefined): string {
  return state === "connected" ? "" : state === "reconnecting" ? "Connection lost. Reconnecting…" : "Offline";
}

function render(): void {
  if (!game || !room) return;
  const orientation: Color = mySeat() ?? "white";
  const top: Color = orientation === "white" ? "black" : "white";
  const moves = game.moves
    .reduce<string[]>((rows, san, index) => {
      if (index % 2 === 0) rows.push(`<li><span class="num">${index / 2 + 1}.</span> <span>${escapeHtml(san)}</span>`);
      else rows[rows.length - 1] += ` <span>${escapeHtml(san)}</span>`;
      return rows;
    }, [])
    .map((row) => `${row}</li>`)
    .join("");
  const offline = connectionText(client?.state);

  app.innerHTML = `
    <main class="game">
      <div class="top">
        <header>
          <a href="#/">← New game</a>
          <span class="role" id="role">${mySeat() ? `You play ${mySeat()}` : "You are watching"}</span>
          <button id="copy" type="button">Copy invite link</button>
        </header>
        ${offline ? `<p class="banner" id="banner" role="status">${offline}</p>` : ""}
      </div>
      <section class="table ${orientation}${offline ? " offline" : ""}">
        ${seatCard(top)}
        <div id="board" class="board" role="group" aria-label="Chess board"></div>
        ${seatCard(orientation)}
      </section>
      <aside>
        <p class="status" id="status" role="status">${escapeHtml(statusText())}</p>
        ${howToMove() ? `<p class="how" id="how-to-move">${escapeHtml(howToMove())}</p>` : ""}
        ${notice ? `<p class="notice" id="notice" role="alert">${escapeHtml(notice)}</p>` : ""}
        <ol class="moves" id="moves">${moves}</ol>
        ${mySeat() && game.status === "playing" ? `<button id="resign" type="button">Resign</button>` : ""}
      </aside>
    </main>`;

  const board = app.querySelector<HTMLElement>("#board")!;
  renderBoard(board, parseFen(game.fen), {
    orientation,
    selected,
    lastMove: game.lastFrom && game.lastTo ? [game.lastFrom, game.lastTo] : undefined,
    motion,
    interactive: canMove(),
  });
  board.addEventListener("click", (event) => {
    const square = (event.target as HTMLElement).closest<HTMLElement>("[data-square]")?.dataset.square;
    if (square) void onSquare(square);
  });
  board.addEventListener("pointerdown", onPointerDown);
  markDrag(); // the board was just redrawn; a drag in progress is shown on the new squares
  app.querySelector("#copy")!.addEventListener("click", () => {
    void navigator.clipboard?.writeText(location.href).then(() => flash("Invite link copied."));
  });
  app.querySelector("#resign")?.addEventListener("click", () => void command((chess) => chess.request("resign")));
}

function flash(message: string): void {
  notice = message;
  render();
  setTimeout(() => {
    if (notice === message) {
      notice = "";
      render();
    }
  }, 4000);
}

// ---------------------------------------------------------------- playing

async function onSquare(square: string): Promise<void> {
  if (!game || !canMove()) return;
  const position = parseFen(game.fen);
  const piece = position.get(square);
  const mine = piece?.color === mySeat();

  if (selected && selected !== square && !mine) {
    const from = selected;
    selected = undefined;
    await playMove(from, square);
    return;
  }

  selected = mine && selected !== square ? square : undefined;
  render();
}

/** Sends a move to the server. A pawn that reaches the last rank always becomes a queen. */
async function playMove(from: string, to: string): Promise<void> {
  if (!game || !canMove()) return;
  const moving = parseFen(game.fen).get(from);
  const promotion = moving?.kind === "p" && (to.endsWith("8") || to.endsWith("1")) ? "q" : undefined;
  await command((chess) => chess.request("move", { from, to, promotion }));
}

// ---------------------------------------------------------------- dragging

/** A press on one of your own pieces may turn into a drag. A press that does not move stays a click. */
function onPointerDown(event: PointerEvent): void {
  if (drag || !game || !canMove() || !event.isPrimary || event.button !== 0) return;
  const target = event.target as HTMLElement;
  const square = target.closest<HTMLElement>("[data-square]")?.dataset.square;
  if (!square || parseFen(game.fen).get(square)?.color !== mySeat()) return;

  // A finger keeps sending its events to the square it first touched. Let go of that, so the events
  // reach the window even when the board is redrawn in the middle of the drag.
  if (target.hasPointerCapture(event.pointerId)) target.releasePointerCapture(event.pointerId);

  dropped = undefined;
  drag = { from: square, pointerId: event.pointerId, startX: event.clientX, startY: event.clientY };
  window.addEventListener("pointermove", onPointerMove);
  window.addEventListener("pointerup", onPointerUp);
  window.addEventListener("pointercancel", endDrag);
}

function onPointerMove(event: PointerEvent): void {
  if (!drag || event.pointerId !== drag.pointerId) return;
  if (!drag.ghost) {
    // A few pixels of movement during a click is not a drag.
    if (Math.hypot(event.clientX - drag.startX, event.clientY - drag.startY) < 6) return;
    const piece = app.querySelector<HTMLElement>(`#board [data-square="${drag.from}"] .piece`);
    if (!piece) {
      endDrag();
      return;
    }

    const ghost = piece.cloneNode(true) as HTMLElement;
    ghost.classList.add("ghost");
    ghost.classList.remove("slide");
    ghost.style.width = `${piece.clientWidth}px`; // pieces are sized by the board, and the ghost is outside it
    document.body.append(ghost);
    drag.ghost = ghost;

    // A piece picked up by dragging replaces one picked by clicking.
    if (selected) {
      selected = undefined;
      render();
    }
  }

  drag.ghost.style.left = `${event.clientX}px`;
  drag.ghost.style.top = `${event.clientY}px`;
  drag.over = squareAt(event.clientX, event.clientY);
  markDrag();
}

function onPointerUp(event: PointerEvent): void {
  if (!drag || event.pointerId !== drag.pointerId) return;
  const from = drag.from;
  const to = drag.ghost ? squareAt(event.clientX, event.clientY) : undefined;
  endDrag();

  // Dropped off the board, back where it came from, or on one of your own pieces: the piece goes back.
  if (!to || to === from || !game || parseFen(game.fen).get(to)?.color === mySeat()) return;
  dropped = to;
  void playMove(from, to);
}

function endDrag(): void {
  window.removeEventListener("pointermove", onPointerMove);
  window.removeEventListener("pointerup", onPointerUp);
  window.removeEventListener("pointercancel", endDrag);
  drag?.ghost?.remove();
  drag = undefined;
  markDrag();
}

/** The square of the board at a point of the page. The ghost piece lets clicks through, so it is never the answer. */
function squareAt(x: number, y: number): string | undefined {
  return document.elementFromPoint(x, y)?.closest<HTMLElement>("#board [data-square]")?.dataset.square;
}

/** Shows the drag on the board: the piece that was lifted, and the square under the pointer. */
function markDrag(): void {
  const dragging = drag?.ghost !== undefined;
  for (const element of app.querySelectorAll<HTMLElement>("#board [data-square]")) {
    const square = element.dataset.square;
    element.classList.toggle("lifted", dragging && square === drag?.from);
    element.classList.toggle("drop", dragging && square === drag?.over && square !== drag?.from);
  }
}

/** Sends a command of the room and tells the player when the room refuses it. */
async function command(send: (chess: TypedRoom<ChessRoom>) => Promise<void>): Promise<void> {
  if (!room) return;
  try {
    await send(room);
  } catch (error) {
    if (error instanceof OutcomeUnknownError) {
      // No answer in time: the move may or may not have been played. Ask the server for the current game.
      flash("No answer from the server. Checking the game…");
      await room.sync().catch(() => undefined);
    } else {
      flash(describe(error, "That did not work."));
    }
  }

  render();
}

function describe(error: unknown, fallback: string): string {
  if (error instanceof RejectedError) return error.reason ?? fallback;
  if (error instanceof NotConnectedError) return "You are offline. Reconnecting…";
  if (error instanceof Error && "code" in error && error.code === "room-not-found") return "This game does not exist.";
  return error instanceof Error ? error.message : fallback;
}

window.addEventListener("hashchange", route);
route();
