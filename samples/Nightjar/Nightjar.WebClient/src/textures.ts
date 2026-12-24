// Every surface in the room is painted here at load time. No image files are used.
import * as THREE from "three";
import type { PictureView } from "./nightjar.contract";
import { paint } from "./paintings";
import { rng, speckle } from "./random";

type Draw = (g: CanvasRenderingContext2D, w: number, h: number) => void;

function canvas(w: number, h: number, draw: Draw): HTMLCanvasElement {
  const c = document.createElement("canvas");
  c.width = w;
  c.height = h;
  draw(c.getContext("2d")!, w, h);
  return c;
}

function texture(c: HTMLCanvasElement, repeat?: [number, number], srgb = true): THREE.CanvasTexture {
  const t = new THREE.CanvasTexture(c);
  t.colorSpace = srgb ? THREE.SRGBColorSpace : THREE.NoColorSpace;
  t.anisotropy = 8;
  if (repeat) {
    t.wrapS = t.wrapT = THREE.RepeatWrapping;
    t.repeat.set(...repeat);
  }
  return t;
}

// Herringbone oak. Returns colour and roughness that share one layout.
export function herringbone() {
  const S = 1024,
    L = 256,
    W = 64;
  const paint = (rough: boolean) =>
    canvas(S, S, (g, w, h) => {
      const r = rng(7);
      g.fillStyle = rough ? "#777" : "#2a170c";
      g.fillRect(0, 0, w, h);
      const plank = (x: number, y: number, pw: number, ph: number) => {
        const k = r(),
          tone = 25 + k * 13,
          hue = 24 + r() * 7;
        for (const ox of [-S, 0, S])
          for (const oy of [-S, 0, S]) {
            const X = x + ox,
              Y = y + oy;
            if (X > S || Y > S || X + pw < 0 || Y + ph < 0) continue;
            g.save();
            g.beginPath();
            g.rect(X + 1, Y + 1, pw - 2, ph - 2);
            g.clip();
            g.fillStyle = rough ? `hsl(0 0% ${26 + k * 16}%)` : `hsl(${hue} 46% ${tone}%)`;
            g.fillRect(X, Y, pw, ph);
            const q = rng(Math.floor(x * 31 + y * 17 + 5));
            g.lineWidth = 1.2;
            for (let i = 0; i < 13; i++) {
              g.strokeStyle = rough ? `rgba(255,255,255,${0.1 * q()})` : `rgba(20,8,2,${0.12 + 0.22 * q()})`;
              g.beginPath();
              if (pw > ph) {
                const yy = Y + q() * ph;
                g.moveTo(X, yy);
                g.bezierCurveTo(X + pw * 0.3, yy + q() * 8 - 4, X + pw * 0.6, yy + q() * 8 - 4, X + pw, yy + q() * 5);
              } else {
                const xx = X + q() * pw;
                g.moveTo(xx, Y);
                g.bezierCurveTo(xx + q() * 8 - 4, Y + ph * 0.3, xx + q() * 8 - 4, Y + ph * 0.6, xx + q() * 5, Y + ph);
              }
              g.stroke();
            }
            g.restore();
          }
      };
      // A herringbone cell repeats every 2L along the diagonal steps of W.
      for (let i = -20; i < 36; i++)
        for (let j = -3; j < 5; j++) {
          const x = i * W + j * L,
            y = i * W - j * L;
          plank(x, y, L, W);
          plank(x, y + W, W, L);
        }
    });
  return { map: texture(paint(false), [16 / 3.2, 12 / 3.2]), rough: texture(paint(true), [16 / 3.2, 12 / 3.2], false) };
}

export function damask() {
  return texture(
    canvas(512, 512, (g, w, h) => {
      const r = rng(3);
      g.fillStyle = "#17473f";
      g.fillRect(0, 0, w, h);
      const motif = (cx: number, cy: number, s: number) => {
        g.save();
        g.translate(cx, cy);
        g.scale(s, s);
        g.fillStyle = "#226055";
        g.strokeStyle = "#2b7264";
        g.lineWidth = 3;
        for (const m of [-1, 1]) {
          g.save();
          g.scale(m, 1);
          g.beginPath();
          g.moveTo(0, -112);
          g.bezierCurveTo(58, -78, 66, -22, 14, 6);
          g.bezierCurveTo(34, -30, 20, -62, 0, -76);
          g.fill();
          g.beginPath();
          g.moveTo(4, 12);
          g.bezierCurveTo(74, -8, 96, 44, 54, 66);
          g.bezierCurveTo(70, 38, 40, 24, 4, 34);
          g.fill();
          g.beginPath();
          g.moveTo(0, 40);
          g.bezierCurveTo(40, 58, 34, 96, 0, 116);
          g.fill();
          g.beginPath();
          g.moveTo(22, 92);
          g.bezierCurveTo(66, 96, 84, 76, 92, 52);
          g.stroke();
          g.beginPath();
          g.arc(94, 44, 8, 0, 7);
          g.fill();
          g.restore();
        }
        g.fillStyle = "#2f7a6b";
        g.beginPath();
        g.ellipse(0, -22, 9, 24, 0, 0, 7);
        g.fill();
        g.restore();
      };
      for (const [x, y] of [
        [128, 128],
        [384, 384],
      ] as const)
        for (const ox of [-512, 0, 512]) for (const oy of [-512, 0, 512]) motif(x + ox, y + oy, 1.02);
      speckle(g, w, h, 9000, 0.05, r);
    }),
    [1 / 1.9, 1 / 1.9],
  );
}

export function rug() {
  return texture(
    canvas(1024, 680, (g, w, h) => {
      const r = rng(11);
      const frame = (i: number, c: string) => {
        g.fillStyle = c;
        g.fillRect(i, i, w - 2 * i, h - 2 * i);
      };
      frame(0, "#c9a56a");
      frame(12, "#4d1016");
      frame(26, "#14263a");
      frame(96, "#c9a56a");
      frame(104, "#5a1a1a");
      frame(128, "#b98d4e");
      frame(133, "#5c1c1a");
      const flower = (x: number, y: number, s: number, a: string, b: string) => {
        g.fillStyle = a;
        for (let i = 0; i < 8; i++) {
          g.save();
          g.translate(x, y);
          g.rotate((i * Math.PI) / 4);
          g.beginPath();
          g.ellipse(0, -s, s * 0.34, s * 0.7, 0, 0, 7);
          g.fill();
          g.restore();
        }
        g.fillStyle = b;
        g.beginPath();
        g.arc(x, y, s * 0.42, 0, 7);
        g.fill();
      };
      const step = 66;
      for (let x = 61; x < w - 40; x += (w - 122) / 14) for (const y of [61, h - 61]) flower(x, y, 15, "#a9824e", "#6b1a22");
      for (let y = 61 + (h - 122) / 8; y < h - 70; y += (h - 122) / 8) for (const x of [61, w - 61]) flower(x, y, 15, "#a9824e", "#6b1a22");
      for (let y = 170, k = 0; y < h - 140; y += 42, k++)
        for (let x = 176 + ((k % 2) * step) / 2; x < w - 150; x += step) flower(x, y, 8, "#8f3a35", "#c9a56a");
      g.save();
      g.translate(w / 2, h / 2);
      (
        [
          ["#c9a56a", 1],
          ["#14263a", 0.95],
          ["#b5713f", 0.7],
          ["#5b141b", 0.65],
          ["#d5b27a", 0.32],
          ["#14263a", 0.27],
        ] as const
      ).forEach(([c, s]) => {
        g.fillStyle = c;
        g.beginPath();
        for (let i = 0; i <= 96; i++) {
          const t = (i / 96) * Math.PI * 2,
            q = s * (1 + 0.09 * Math.cos(t * 12));
          g.lineTo(Math.cos(t) * 250 * q, Math.sin(t) * 158 * q);
        }
        g.fill();
      });
      g.restore();
      for (let i = 0; i < 16; i++) {
        const t = (i / 16) * 7;
        flower(w / 2 + Math.cos(t) * 205, h / 2 + Math.sin(t) * 130, 11, "#a9824e", "#c9ad79");
      }
      flower(w / 2, h / 2, 26, "#c98a4b", "#e6cf9f");
      g.globalAlpha = 0.13;
      for (let y = 0; y < h; y += 3) {
        g.fillStyle = r() > 0.5 ? "#000" : "#fff";
        g.fillRect(0, y, w, 1);
      }
      g.globalAlpha = 1;
      speckle(g, w, h, 26000, 0.12, r);
    }),
  );
}

export function wood(base = "30 36% 40%") {
  return texture(
    canvas(256, 256, (g, w, h) => {
      const r = rng(23),
        [hue, sat, light] = base.split(" ");
      for (let i = 0; i < 4; i++) {
        g.fillStyle = `hsl(${hue} ${sat} ${parseFloat(light!) - 5 + r() * 9}%)`;
        g.fillRect(0, i * 64, w, 62);
        g.fillStyle = "#1a0f07";
        g.fillRect(0, i * 64 + 62, w, 2);
        for (let k = 0; k < 12; k++) {
          const y = i * 64 + r() * 60;
          g.strokeStyle = `rgba(30,14,4,${0.1 + r() * 0.25})`;
          g.beginPath();
          g.moveTo(0, y);
          g.bezierCurveTo(80, y + r() * 6 - 3, 170, y + r() * 6 - 3, w, y);
          g.stroke();
        }
      }
    }),
    [1, 1],
  );
}

export function marble() {
  return texture(
    canvas(512, 512, (g, w, h) => {
      const r = rng(5);
      g.fillStyle = "#d9d5cb";
      g.fillRect(0, 0, w, h);
      for (let i = 0; i < 34; i++) {
        g.strokeStyle = `rgba(96,100,108,${0.05 + r() * 0.2})`;
        g.lineWidth = 0.6 + r() * 3;
        g.beginPath();
        let x = r() * w,
          y = r() * h;
        g.moveTo(x, y);
        for (let k = 0; k < 9; k++) {
          x += 20 + r() * 40;
          y += r() * 60 - 26;
          g.lineTo(x, y);
        }
        g.stroke();
      }
      speckle(g, w, h, 5000, 0.05, r);
    }),
    [1, 1],
  );
}

/** One of the museum's paintings, or a dark canvas with no picture on it. */
export function painting(picture: PictureView | undefined, w: number, h: number): THREE.CanvasTexture {
  return texture(canvas(w, h, (g) => (picture ? paint(g, w, h, picture) : ((g.fillStyle = "#241a12"), g.fillRect(0, 0, w, h)))));
}

export function softDot() {
  return texture(
    canvas(128, 128, (g) => {
      const a = g.createRadialGradient(64, 64, 6, 64, 64, 64);
      a.addColorStop(0, "rgba(0,0,0,.85)");
      a.addColorStop(0.55, "rgba(0,0,0,.5)");
      a.addColorStop(1, "rgba(0,0,0,0)");
      g.fillStyle = a;
      g.fillRect(0, 0, 128, 128);
    }),
  );
}

export function softEdge() {
  return texture(
    canvas(8, 128, (g) => {
      const a = g.createLinearGradient(0, 0, 0, 128);
      a.addColorStop(0, "rgba(0,0,0,.8)");
      a.addColorStop(0.4, "rgba(0,0,0,.28)");
      a.addColorStop(1, "rgba(0,0,0,0)");
      g.fillStyle = a;
      g.fillRect(0, 0, 8, 128);
    }),
  );
}

// The uneven ring of light a real torch throws.
export function torchCookie() {
  return texture(
    canvas(256, 256, (g) => {
      g.fillStyle = "#000";
      g.fillRect(0, 0, 256, 256);
      const a = g.createRadialGradient(128, 128, 0, 128, 128, 126);
      (
        [
          [0, "#fff"],
          [0.22, "#fff"],
          [0.36, "#b9b3a6"],
          [0.62, "#a59f92"],
          [0.72, "#d8d0be"],
          [0.8, "#6d675c"],
          [1, "#000"],
        ] as const
      ).forEach(([at, color]) => a.addColorStop(at, color));
      g.fillStyle = a;
      g.fillRect(0, 0, 256, 256);
    }),
  );
}

/** A chequered stone floor. A picture of it is two tiles by two. */
export function tiles(light: string, dark: string, repeat: [number, number]) {
  return texture(
    canvas(512, 512, (g) => {
      const r = rng(31);
      for (const [x, y] of [
        [0, 0],
        [1, 0],
        [0, 1],
        [1, 1],
      ] as const) {
        g.save();
        g.beginPath();
        g.rect(x * 256, y * 256, 256, 256);
        g.clip();
        g.fillStyle = (x + y) % 2 ? dark : light;
        g.fillRect(x * 256, y * 256, 256, 256);
        for (let i = 0; i < 12; i++) {
          g.strokeStyle = (x + y) % 2 ? `rgba(255,255,255,${0.03 + r() * 0.08})` : `rgba(60,60,70,${0.04 + r() * 0.1})`;
          g.lineWidth = 0.6 + r() * 2.4;
          g.beginPath();
          let px = x * 256 + r() * 256,
            py = y * 256 + r() * 256;
          g.moveTo(px, py);
          for (let k = 0; k < 6; k++) g.lineTo((px += 14 + r() * 30), (py += r() * 50 - 24));
          g.stroke();
        }
        g.restore();
        g.strokeStyle = "rgba(0,0,0,.55)";
        g.lineWidth = 2;
        g.strokeRect(x * 256, y * 256, 256, 256);
      }
      speckle(g, 512, 512, 5000, 0.05, r);
    }),
    repeat,
  );
}

/** The number on a coat, or a blank tag for a browser that is not told. */
export function ticket(number: number | undefined) {
  return texture(
    canvas(184, 132, (g, w, h) => {
      g.fillStyle = "#f4ead0";
      g.fillRect(0, 0, w, h);
      g.strokeStyle = "#8a2a20";
      g.lineWidth = 7;
      g.strokeRect(9, 9, w - 18, h - 18);
      g.fillStyle = "#1d1812";
      g.font = '700 104px "Saira Semi Condensed", "Arial Narrow", sans-serif';
      g.textAlign = "center";
      g.textBaseline = "middle";
      if (number !== undefined) g.fillText(String(number), w / 2, h / 2 + 7);
    }),
  );
}

/** A handwritten page, too small to read from afar. */
export function memo() {
  return texture(
    canvas(96, 128, (g, w, h) => {
      const r = rng(4);
      g.fillStyle = "#f6edcf";
      g.fillRect(0, 0, w, h);
      g.strokeStyle = "#25305e";
      g.lineWidth = 2.5;
      for (let y = 24; y < 112; y += 15) {
        g.beginPath();
        for (let x = 12; x < 60 + r() * 26; x += 4) g.lineTo(x, y + r() * 6 - 3);
        g.stroke();
      }
    }),
  );
}

/** One of the museum's banners: a bird over a moon. */
export function banner(red: boolean) {
  return texture(
    canvas(230, 500, (g, w, h) => {
      const r = rng(17);
      g.fillStyle = red ? "#6d1620" : "#17364a";
      g.fillRect(0, 0, w, h);
      g.strokeStyle = "#c8963e";
      g.lineWidth = 7;
      g.strokeRect(14, 14, w - 28, h - 28);
      g.fillStyle = "#d9b265";
      g.beginPath();
      g.arc(w / 2, 190, 62, 0, 7);
      g.fill();
      g.fillStyle = red ? "#6d1620" : "#17364a";
      g.beginPath();
      g.moveTo(60, 200);
      g.quadraticCurveTo(95, 160, 115, 196);
      g.quadraticCurveTo(140, 150, 178, 178);
      g.quadraticCurveTo(142, 190, 128, 226);
      g.quadraticCurveTo(110, 246, 84, 240);
      g.quadraticCurveTo(98, 222, 60, 200);
      g.fill();
      g.fillStyle = "#d9b265";
      for (const y of [310, 336, 362]) g.fillRect(w / 2 - 58 + (y - 310) * 0.6, y, 116 - (y - 310) * 1.2, 8);
      speckle(g, w, h, 7000, 0.1, r);
    }),
  );
}
