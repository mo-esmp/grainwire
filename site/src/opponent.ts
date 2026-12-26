// The player who answers when a visitor plays the chess sample on the page. It looks two moves ahead, follows captures
// to their end, and prefers pieces in the middle. That beats a careless visitor and loses to a careful one.

import type { Chess, Move, PieceSymbol } from "chess.js";

const WORTH: Record<PieceSymbol, number> = { p: 100, n: 310, b: 325, r: 500, q: 900, k: 0 };
const MATE = 100_000;

/** What a place on the board adds to a piece. `rank` counts from the piece's own side, both from 0. */
function place(type: PieceSymbol, file: number, rank: number, ending: boolean): number {
  const middle = 3.5 - Math.max(Math.abs(file - 3.5), Math.abs(rank - 3.5));
  switch (type) {
    case "p": return rank * rank * 1.6 + (file > 1 && file < 6 ? rank * 5 : 0);
    case "n": return middle * 14 - 20;
    case "b": return middle * 7 + (rank === 0 ? -12 : 0);
    case "r": return rank === 6 ? 18 : file > 2 && file < 5 ? 6 : 0;
    case "q": return middle * 2;
    case "k": return ending ? middle * 14 : rank * -22 + (file === 6 || file === 2 ? 26 : 0);
  }
}

/** How good the position is for the player who is to move, in hundredths of a pawn. */
function judge(game: Chess): number {
  const men = game.board().flat().filter((man) => man !== null);
  const ending = men.reduce((sum, { type }) => sum + (type === "p" ? 0 : WORTH[type]), 0) < 2600;
  let white = 0;
  for (const { type, color, square } of men) {
    const file = square.charCodeAt(0) - 97;
    const rank = Number(square[1]) - 1;
    const value = WORTH[type] + place(type, file, color === "w" ? rank : 7 - rank, ending);
    white += color === "w" ? value : -value;
  }
  return game.turn() === "w" ? white : -white;
}

/** The most promising moves first, so that the others are left early. */
const promise = (move: Move) => (move.captured ? 10 * WORTH[move.captured] - WORTH[move.piece] : 0) + (move.promotion ? WORTH[move.promotion] : 0);
const ordered = (moves: Move[]) => moves.sort((a, b) => promise(b) - promise(a));

function search(game: Chess, depth: number, low: number, high: number): number {
  const moves = game.moves({ verbose: true });
  if (moves.length === 0) return game.isCheck() ? -MATE - depth : 0;
  if (game.isInsufficientMaterial() || game.isThreefoldRepetition() || game.isDrawByFiftyMoves()) return 0;
  let best = -Infinity;
  let open = moves;
  if (depth <= 0) {
    // Nobody has to capture, so the position as it stands counts too.
    best = judge(game);
    if (best >= high || depth < -2) return best;
    low = Math.max(low, best);
    open = moves.filter((move) => move.captured);
  }
  for (const move of ordered(open)) {
    game.move(move);
    const score = -search(game, depth - 1, -high, -low);
    game.undo();
    best = Math.max(best, score);
    low = Math.max(low, score);
    if (low >= high) break;
  }
  return best;
}

/**
 * Picks a move for whoever is to move, or none when `stopped` says so meanwhile. It works in short pieces, so that the
 * page keeps drawing.
 */
export async function answer(game: Chess, stopped: () => boolean): Promise<Move | undefined> {
  let best: Move | undefined;
  let high = -Infinity;
  let since = performance.now();
  for (const move of ordered(game.moves({ verbose: true }))) {
    game.move(move);
    // A little chance, so that no two games are the same.
    const score = -search(game, 1, -Infinity, -(high - 12)) + Math.random() * 12;
    game.undo();
    if (score > high) {
      high = score;
      best = move;
    }
    if (performance.now() - since > 12) {
      await new Promise((resolve) => setTimeout(resolve));
      if (stopped()) return undefined;
      since = performance.now();
    }
  }
  return best;
}
