// Drawing the board from a FEN string. The browser knows nothing about the rules of chess:
// the server decides what is legal, and every "moved" event carries the new position.

export type Color = "white" | "black";

export interface Piece {
  color: Color;
  kind: "k" | "q" | "r" | "b" | "n" | "p";
}

const names: Record<Piece["kind"], string> = { k: "king", q: "queen", r: "rook", b: "bishop", n: "knight", p: "pawn" };
const files = ["a", "b", "c", "d", "e", "f", "g", "h"] as const;

/** Reads the piece placement of a FEN into a map from square name ("e2") to piece. */
export function parseFen(fen: string): Map<string, Piece> {
  const position = new Map<string, Piece>();
  const rows = (fen.split(" ")[0] ?? "").split("/");
  rows.forEach((row, index) => {
    const rank = 8 - index;
    let file = 0;
    for (const char of row) {
      if (char >= "1" && char <= "8") {
        file += Number(char);
        continue;
      }

      const kind = char.toLowerCase() as Piece["kind"];
      position.set(`${files[file]}${rank}`, { color: char === kind ? "black" : "white", kind });
      file++;
    }
  });
  return position;
}

/** What changed between two positions, so that the board can show it as movement. */
export interface Motion {
  /** The squares a piece came to, and where it came from. */
  slides: Map<string, string>;
  /** The pieces that are gone, by the square they stood on. */
  taken: Map<string, Piece>;
  /** When it started, by the clock of performance.now(). */
  at: number;
}

/** How long a piece slides, in milliseconds. The animation in style.css is as long. */
const SLIDE = 420;

/** Pairs each piece that is new on its square with one of its kind that left another square. */
export function compare(before: Map<string, Piece>, after: Map<string, Piece>): Motion {
  const same = (a: Piece | undefined, b: Piece | undefined) => a?.color === b?.color && a?.kind === b?.kind;
  const left = [...before].filter(([square, piece]) => !same(piece, after.get(square)));
  const slides = new Map<string, string>();
  for (const [square, piece] of after) {
    if (same(before.get(square), piece)) continue;
    let index = left.findIndex(([, other]) => same(other, piece));
    // A pawn that was promoted has no piece of its new kind to come from.
    if (index < 0) index = left.findIndex(([, other]) => other.color === piece.color && other.kind === "p");
    if (index >= 0) slides.set(square, left.splice(index, 1)[0]![0]);
  }

  return { slides, taken: new Map(left), at: performance.now() };
}

export interface BoardOptions {
  /** Which side sits at the bottom. */
  orientation: Color;
  selected?: string;
  lastMove?: [string, string];
  motion?: Motion;
  /** Squares the viewer may click. */
  interactive: boolean;
}

const drawing = (kind: Piece["kind"]) => `<svg><use href="#${kind}" /></svg>`;

/** Renders the 64 squares as buttons. Clicks are handled by the caller through event delegation on the container. */
export function renderBoard(container: HTMLElement, position: Map<string, Piece>, options: BoardOptions): void {
  const ranks = options.orientation === "white" ? [8, 7, 6, 5, 4, 3, 2, 1] : [1, 2, 3, 4, 5, 6, 7, 8];
  const columns = options.orientation === "white" ? [...files] : [...files].reverse();
  const squares: string[] = [];
  // The page is drawn again whenever something changes, so an animation that is under way goes on from where it was.
  const elapsed = options.motion ? Math.round(performance.now() - options.motion.at) : SLIDE;
  const motion = elapsed < SLIDE ? options.motion : undefined;
  for (const rank of ranks) {
    for (const file of columns) {
      const square = `${file}${rank}`;
      const piece = position.get(square);
      const dark = (files.indexOf(file) + rank) % 2 === 1;
      const classes = ["square", dark ? "dark" : "light"];
      if (options.selected === square) classes.push("selected");
      const label = piece ? `${square}, ${piece.color} ${names[piece.kind]}` : `${square}, empty`;
      const from = motion?.slides.get(square);
      const slide = from
        ? ` style="--x: ${columns.indexOf(from[0] as (typeof files)[number]) - columns.indexOf(file)}; --y: ${ranks.indexOf(Number(from[1])) - ranks.indexOf(rank)}; animation-delay: -${elapsed}ms"`
        : "";
      const gone = motion?.taken.get(square);
      const content =
        (gone ? `<span class="taken ${gone.color}" style="animation-delay: -${elapsed}ms" aria-hidden="true">${drawing(gone.kind)}</span>` : "") +
        (piece ? `<span class="piece ${piece.color}${from ? " slide" : ""}"${slide} aria-hidden="true">${drawing(piece.kind)}</span>` : "");
      const corner =
        (file === columns[0] ? `<span class="coord rank">${rank}</span>` : "") +
        (rank === ranks[7] ? `<span class="coord file">${file}</span>` : "");
      squares.push(
        `<button type="button" class="${classes.join(" ")}" data-square="${square}" aria-label="${label}"${options.interactive ? "" : ' tabindex="-1"'}>${content}${corner}</button>`,
      );
    }
  }

  let trail = "";
  if (options.lastMove) {
    // The way the last piece came, from the middle of one square to the middle of the other.
    const [x1, y1, x2, y2] = options.lastMove.flatMap((square) => [columns.indexOf(square[0] as (typeof files)[number]) + 0.5, ranks.indexOf(Number(square[1])) + 0.5]);
    trail = `<svg class="trail" viewBox="0 0 8 8" aria-hidden="true"><line x1="${x1}" y1="${y1}" x2="${x2}" y2="${y2}" /><circle cx="${x1}" cy="${y1}" r="0.17" /></svg>`;
  }

  container.innerHTML = squares.join("") + trail;
  container.classList.toggle("interactive", options.interactive);
}
