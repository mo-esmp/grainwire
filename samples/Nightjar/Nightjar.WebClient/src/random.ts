// Random numbers that are the same on every computer, so that everything painted by code looks the same everywhere.
export type Random = () => number;

export function rng(seed: number): Random {
  return () => ((seed = (Math.imul(seed ^ (seed >>> 15), 1 | seed) + 0x6d2b79f5) | 0) >>> 0) / 4294967296;
}

/** Strews light and dark specks over a picture. */
export function speckle(g: CanvasRenderingContext2D, w: number, h: number, n: number, alpha: number, r: Random): void {
  for (let i = 0; i < n; i++) {
    g.fillStyle = r() > 0.5 ? `rgba(255,255,255,${alpha * r()})` : `rgba(0,0,0,${alpha * r()})`;
    g.fillRect(r() * w, r() * h, 1 + r() * 2, 1 + r() * 2);
  }
}
