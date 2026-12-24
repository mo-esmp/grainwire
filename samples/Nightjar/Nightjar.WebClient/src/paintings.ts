// The four paintings, and what each of the three details of a painting can be. One of those that hang in the gallery is a
// fake, which differs from the hacker's catalogue in one detail, so every detail has to be easy to see and to say.
import type { PictureView } from "./nightjar.contract";
import { rng, speckle } from "./random";
import type { Random } from "./random";

type Pen = CanvasRenderingContext2D;
type Painter = (g: Pen, w: number, h: number, r: Random, details: readonly number[]) => void;

interface Painting {
  title: string;
  /** What each detail can be, in words. */
  details: [string, string, string][];
  /** Its width by its height. */
  shape: number;
  paint: Painter;
}

const dot = (g: Pen, x: number, y: number, rx: number, ry: number, color: string, turn = 0) => {
  g.fillStyle = color;
  g.beginPath();
  g.ellipse(x, y, rx, ry, turn, 0, 7);
  g.fill();
};
const shape = (g: Pen, color: string, ...points: [x: number, y: number][]) => {
  g.fillStyle = color;
  g.beginPath();
  for (const p of points) g.lineTo(...p);
  g.fill();
};

const harbour: Painter = (g, w, h, r, [sails, moon, flag]) => {
  const sky = g.createLinearGradient(0, 0, 0, h);
  sky.addColorStop(0, "#26364a");
  sky.addColorStop(0.5, "#a98f63");
  sky.addColorStop(0.56, "#3b5058");
  sky.addColorStop(1, "#0f1c23");
  g.fillStyle = sky;
  g.fillRect(0, 0, w, h);
  for (let i = 0; i < 46; i++) {
    const pale = `rgba(${200 + r() * 40},${180 + r() * 30},${130 + r() * 40},${r() * 0.16})`;
    dot(g, r() * w, r() * h * 0.46, w * (0.07 + r() * 0.13), h * (0.02 + r() * 0.04), pale);
  }
  const at = w * [0.13, 0.5, 0.87][moon!]!;
  dot(g, at, h * 0.2, h * 0.075, h * 0.075, "#f9ebbf");
  for (let i = 0; i < 130; i++) {
    const y = h * 0.57 + r() * h * 0.42;
    g.fillStyle = `rgba(240,220,160,${r() * 0.5 * (1 - Math.abs(y / h - 0.6))})`;
    g.fillRect(at + (r() - 0.5) * (y - h * 0.5) * 0.9, y, w * (0.015 + r() * 0.05), h * 0.005);
  }
  const dark = "#1d130d";
  shape(g, dark, [w * 0.26, h * 0.61], [w * 0.74, h * 0.61], [w * 0.67, h * 0.74], [w * 0.33, h * 0.74]);
  const masts = [[0.5], [0.4, 0.58], [0.35, 0.49, 0.62]][sails!]!;
  for (const x of masts) {
    g.fillStyle = dark;
    g.fillRect(w * x, h * 0.16, w * 0.008, h * 0.46);
    g.fillStyle = "#eadbb4";
    g.beginPath();
    g.moveTo(w * x + w * 0.012, h * 0.21);
    g.quadraticCurveTo(w * (x + 0.13), h * 0.42, w * x + w * 0.012, h * 0.57);
    g.fill();
  }
  g.fillStyle = dark;
  g.fillRect(w * 0.27, h * 0.34, w * 0.008, h * 0.28);
  g.fillStyle = ["#d23425", "#f4f0e4", "#2f6fd0"][flag!]!;
  g.fillRect(w * 0.15, h * 0.34, w * 0.12, h * 0.11);
};

const lady: Painter = (g, w, h, _, [feather, dress, jewel]) => {
  const back = g.createRadialGradient(w * 0.45, h * 0.35, w * 0.05, w * 0.5, h * 0.5, h * 0.7);
  back.addColorStop(0, "#7a5836");
  back.addColorStop(1, "#1b0f0a");
  g.fillStyle = back;
  g.fillRect(0, 0, w, h);
  g.fillStyle = ["#8a1c22", "#1f4f8a", "#2e6b3c"][dress!]!;
  g.beginPath();
  g.moveTo(w * 0.04, h);
  g.bezierCurveTo(w * 0.1, h * 0.66, w * 0.32, h * 0.63, w * 0.5, h * 0.6);
  g.bezierCurveTo(w * 0.72, h * 0.63, w * 0.9, h * 0.66, w * 0.97, h);
  g.fill();
  const gold = "#f0c355";
  if (jewel === 0)
    for (let i = 0; i < 9; i++)
      dot(g, w * (0.3 + i * 0.05), h * (0.7 + Math.sin((i / 8) * Math.PI) * 0.1), w * 0.026, w * 0.026, "#f6f1e4");
  if (jewel === 1) {
    g.fillStyle = gold;
    g.fillRect(w * 0.475, h * 0.7, w * 0.05, h * 0.2);
    g.fillRect(w * 0.4, h * 0.75, w * 0.2, h * 0.04);
  }
  if (jewel === 2) {
    dot(g, w * 0.5, h * 0.79, w * 0.085, w * 0.085, gold);
    dot(g, w * 0.5, h * 0.79, w * 0.05, w * 0.05, "#a3142a");
  }
  for (let i = 0; i < 26; i++) {
    const t = (i / 26) * 6.283;
    dot(g, w * 0.5 + Math.cos(t) * w * 0.2, h * 0.59 + Math.sin(t) * h * 0.05, w * 0.05, w * 0.038, i % 2 ? "#efe6d2" : "#bfb296", t);
  }
  dot(g, w * 0.5, h * 0.42, w * 0.135, h * 0.145, "#dfb08a");
  dot(g, w * 0.56, h * 0.43, w * 0.075, h * 0.135, "rgba(80,36,20,.4)");
  for (const x of [0.445, 0.545]) {
    dot(g, w * x, h * 0.41, w * 0.026, h * 0.01, "#f4ecdf");
    dot(g, w * x, h * 0.41, w * 0.011, h * 0.01, "#1c100b");
  }
  g.fillStyle = "#a03a34";
  g.fillRect(w * 0.465, h * 0.495, w * 0.07, h * 0.013);
  dot(g, w * 0.5, h * 0.29, w * 0.25, h * 0.035, "#120b08");
  dot(g, w * 0.5, h * 0.24, w * 0.15, h * 0.085, "#120b08");
  const plume = ["#f5efe2", "#d8372b", undefined][feather!];
  if (plume)
    for (let i = 0; i < 9; i++)
      dot(g, w * (0.6 + i * 0.03), h * (0.225 - Math.sin((i / 8) * 2) * 0.13), w * 0.05, h * 0.022, plume, -0.9 + i * 0.2);
};

const hills: Painter = (g, w, h, r, [trees, sky, house]) => {
  const s = g.createLinearGradient(0, 0, 0, h);
  s.addColorStop(0, "#6d8a92");
  s.addColorStop(0.5, "#e3c587");
  g.fillStyle = s;
  g.fillRect(0, 0, w, h);
  if (sky === 0) dot(g, w * 0.55, h * 0.2, h * 0.085, h * 0.085, "#e0452a");
  if (sky === 1)
    for (const [x, y, q] of [
      [0.46, 0.2, 0.07],
      [0.54, 0.16, 0.09],
      [0.62, 0.2, 0.075],
    ] as const)
      dot(g, w * x, h * y, w * q, h * 0.07, "#fbf6ea");
  if (sky === 2) {
    g.strokeStyle = "#17191a";
    g.lineWidth = h * 0.014;
    for (const [x, y] of [
      [0.42, 0.2],
      [0.55, 0.12],
      [0.66, 0.22],
    ] as const) {
      g.beginPath();
      g.arc(w * (x - 0.03), h * y, w * 0.032, -2.7, -0.3);
      g.arc(w * (x + 0.03), h * y, w * 0.032, -2.8, -0.4);
      g.stroke();
    }
  }
  ["#6f7d5b", "#8f7f3f", "#b98a35", "#5e5b2a", "#33401f"].forEach((c, i) => {
    g.fillStyle = c;
    g.beginPath();
    g.moveTo(0, h);
    for (let x = 0; x <= w; x += w / 40) g.lineTo(x, h * (0.42 + i * 0.115) + Math.sin(x / (w * (0.18 + i * 0.064)) + i * 2) * h * 0.065);
    g.lineTo(w, h);
    g.fill();
  });
  for (let i = 0; i < 520; i++) {
    g.fillStyle = `hsla(${34 + r() * 30} 60% ${28 + r() * 36}% / .5)`;
    g.fillRect(r() * w, h * (0.52 + r() * 0.48), w * (0.023 + r() * 0.036), h * 0.009);
  }
  for (const x of [[0.16], [0.13, 0.23], [0.1, 0.19, 0.28]][trees!]!) dot(g, w * x, h * 0.5, w * 0.034, h * 0.2, "#1e2c17");
  if (house !== 2) {
    g.fillStyle = "#efe4cb";
    g.fillRect(w * 0.66, h * 0.52, w * 0.2, h * 0.17);
    g.fillStyle = "#3a2c22";
    g.fillRect(w * 0.73, h * 0.59, w * 0.05, h * 0.1);
    shape(g, house === 0 ? "#b92f20" : "#2c5fae", [w * 0.63, h * 0.53], [w * 0.76, h * 0.38], [w * 0.89, h * 0.53]);
  }
};

const fruit: Painter = (g, w, h, _, [count, jug, beside]) => {
  g.fillStyle = "#2a2019";
  g.fillRect(0, 0, w, h);
  g.fillStyle = "#5b371f";
  g.fillRect(0, h * 0.68, w, h);
  shape(g, "#d6c7a4", [w * 0.12, h * 0.7], [w * 0.64, h * 0.7], [w * 0.52, h * 0.95], [w * 0.22, h * 0.9]);
  for (const [x, y] of [
    [
      [0.26, 0.64],
      [0.4, 0.66],
      [0.33, 0.5],
    ],
    [
      [0.22, 0.64],
      [0.36, 0.66],
      [0.29, 0.5],
      [0.43, 0.51],
    ],
    [
      [0.19, 0.64],
      [0.33, 0.67],
      [0.47, 0.65],
      [0.26, 0.5],
      [0.4, 0.5],
    ],
  ][count!]!) {
    const a = g.createRadialGradient(w * (x! - 0.03), h * (y! - 0.05), 1, w * x!, h * y!, w * 0.08);
    a.addColorStop(0, "#ff9d7a");
    a.addColorStop(0.55, "#c22a1c");
    a.addColorStop(1, "#5a0f0c");
    g.fillStyle = a;
    g.beginPath();
    g.arc(w * x!, h * y!, w * 0.076, 0, 7);
    g.fill();
  }
  const glaze = ["#3f7ed0", "#4c9a57", "#f1ead9"][jug!]!;
  dot(g, w * 0.66, h * 0.55, w * 0.085, h * 0.2, glaze);
  g.fillStyle = glaze;
  g.fillRect(w * 0.625, h * 0.22, w * 0.07, h * 0.2);
  g.strokeStyle = glaze;
  g.lineWidth = w * 0.018;
  g.beginPath();
  g.arc(w * 0.735, h * 0.42, w * 0.05, -1.7, 1.8);
  g.stroke();
  if (beside === 0) {
    g.fillStyle = "#f3ead0";
    g.fillRect(w * 0.86, h * 0.38, w * 0.036, h * 0.38);
    dot(g, w * 0.878, h * 0.3, w * 0.02, h * 0.075, "#ffc34a");
    dot(g, w * 0.878, h * 0.77, w * 0.06, h * 0.03, "#c8963e");
  }
  if (beside === 1) {
    dot(g, w * 0.88, h * 0.49, w * 0.055, h * 0.11, "#7c1230");
    g.strokeStyle = "#cfe3e8";
    g.lineWidth = w * 0.009;
    g.beginPath();
    g.ellipse(w * 0.88, h * 0.46, w * 0.06, h * 0.14, 0, 0, 7);
    g.moveTo(w * 0.88, h * 0.6);
    g.lineTo(w * 0.88, h * 0.76);
    g.moveTo(w * 0.83, h * 0.77);
    g.lineTo(w * 0.93, h * 0.77);
    g.stroke();
  }
  if (beside === 2) {
    dot(g, w * 0.88, h * 0.71, w * 0.06, h * 0.085, "#d9c22e");
    dot(g, w * 0.88, h * 0.6, w * 0.034, h * 0.08, "#d9c22e");
    g.fillStyle = "#3a2412";
    g.fillRect(w * 0.876, h * 0.47, w * 0.01, h * 0.07);
  }
};

const PAINTINGS: Record<string, Painting> = {
  harbour: {
    title: "The harbour",
    details: [
      ["one sail", "two sails", "three sails"],
      ["moon on the left", "moon in the middle", "moon on the right"],
      ["red flag", "white flag", "blue flag"],
    ],
    shape: 1.4,
    paint: harbour,
  },
  lady: {
    title: "The lady",
    details: [
      ["white feather", "red feather", "no feather"],
      ["red dress", "blue dress", "green dress"],
      ["pearls", "gold cross", "round brooch"],
    ],
    shape: 1 / 1.32,
    paint: lady,
  },
  hills: {
    title: "The hills",
    details: [
      ["one tree", "two trees", "three trees"],
      ["red sun", "white cloud", "three birds"],
      ["red roof", "blue roof", "no house"],
    ],
    shape: 1.15 / 0.95,
    paint: hills,
  },
  fruit: {
    title: "The fruit",
    details: [
      ["three apples", "four apples", "five apples"],
      ["blue jug", "green jug", "white jug"],
      ["a candle", "a glass of wine", "a pear"],
    ],
    shape: 1.15 / 0.95,
    paint: fruit,
  },
};

/** How a painting is called. */
export const titleOf = ({ name }: PictureView): string => PAINTINGS[name]!.title;

/** What is on a painting, in words. */
export const wordsFor = ({ name, details }: PictureView): string[] => details.map((value, i) => PAINTINGS[name]!.details[i]![value]!);

/** A painting's width by its height. */
export const shapeOf = ({ name }: PictureView): number => PAINTINGS[name]!.shape;

/** Paints a painting over a whole canvas. */
export function paint(g: Pen, w: number, h: number, { name, details }: PictureView): void {
  const r = rng(40);
  PAINTINGS[name]!.paint(g, w, h, r, details);
  speckle(g, w, h, (w * h) / 14, 0.13, r);
  const v = g.createRadialGradient(w / 2, h / 2, h * 0.3, w / 2, h / 2, h * 0.95);
  v.addColorStop(0, "transparent");
  v.addColorStop(1, "rgba(20,10,0,.45)");
  g.fillStyle = v;
  g.fillRect(0, 0, w, h);
}
