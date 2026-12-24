// Every surface in the room is painted here at load time. No image files are used.
import * as THREE from "three";

type Draw = (g: CanvasRenderingContext2D, w: number, h: number) => void;
type Random = () => number;

export function rng(seed: number): Random {
  return () => ((seed = (Math.imul(seed ^ (seed >>> 15), 1 | seed) + 0x6d2b79f5) | 0) >>> 0) / 4294967296;
}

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

function speckle(g: CanvasRenderingContext2D, w: number, h: number, n: number, alpha: number, r: Random): void {
  for (let i = 0; i < n; i++) {
    g.fillStyle = r() > 0.5 ? `rgba(255,255,255,${alpha * r()})` : `rgba(0,0,0,${alpha * r()})`;
    g.fillRect(r() * w, r() * h, 1 + r() * 2, 1 + r() * 2);
  }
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

type Painter = (g: CanvasRenderingContext2D, w: number, h: number, r: Random) => void;

const PAINT: Painter[] = [
  (g, w, h, r) => {
    // A ship in moonlight
    const s = g.createLinearGradient(0, 0, 0, h);
    s.addColorStop(0, "#26364a");
    s.addColorStop(0.5, "#a98f63");
    s.addColorStop(0.56, "#3b5058");
    s.addColorStop(1, "#0f1c23");
    g.fillStyle = s;
    g.fillRect(0, 0, w, h);
    for (let i = 0; i < 46; i++) {
      g.fillStyle = `rgba(${200 + r() * 40},${180 + r() * 30},${130 + r() * 40},${r() * 0.16})`;
      g.beginPath();
      g.ellipse(r() * w, r() * h * 0.46, 40 + r() * 80, 8 + r() * 18, 0, 0, 7);
      g.fill();
    }
    g.fillStyle = "#f5e6b8";
    g.beginPath();
    g.arc(w * 0.68, h * 0.27, 24, 0, 7);
    g.fill();
    for (let i = 0; i < 130; i++) {
      const y = h * 0.57 + r() * h * 0.42;
      g.fillStyle = `rgba(240,220,160,${r() * 0.5 * (1 - Math.abs(y / h - 0.6))})`;
      g.fillRect(w * 0.68 + (r() - 0.5) * (y - h * 0.5) * 0.9, y, 8 + r() * 30, 2);
    }
    g.fillStyle = "#1d130d";
    g.beginPath();
    g.moveTo(w * 0.22, h * 0.6);
    g.lineTo(w * 0.52, h * 0.6);
    g.lineTo(w * 0.47, h * 0.7);
    g.lineTo(w * 0.27, h * 0.7);
    g.fill();
    for (const [x, t] of [
      [0.3, 0.2],
      [0.38, 0.13],
      [0.46, 0.24],
    ] as const) {
      g.fillStyle = "#1d130d";
      g.fillRect(w * x, h * t, 3, h * (0.6 - t));
      g.fillStyle = "#d8c398";
      g.beginPath();
      g.moveTo(w * x + 4, h * (t + 0.03));
      g.quadraticCurveTo(w * (x + 0.1), h * 0.4, w * x + 4, h * 0.56);
      g.fill();
    }
  },
  (g, w, h, r) => {
    // Portrait with a ruff
    const s = g.createRadialGradient(w * 0.45, h * 0.35, 20, w * 0.5, h * 0.5, h * 0.7);
    s.addColorStop(0, "#6b4a2c");
    s.addColorStop(1, "#1b0f0a");
    g.fillStyle = s;
    g.fillRect(0, 0, w, h);
    g.fillStyle = "#5b1318";
    g.beginPath();
    g.moveTo(w * 0.06, h);
    g.bezierCurveTo(w * 0.1, h * 0.62, w * 0.32, h * 0.6, w * 0.5, h * 0.58);
    g.bezierCurveTo(w * 0.72, h * 0.6, w * 0.9, h * 0.64, w * 0.95, h);
    g.fill();
    g.fillStyle = "#c8973f";
    for (let i = 0; i < 7; i++) {
      g.beginPath();
      g.arc(w * 0.5, h * (0.68 + i * 0.05), 5, 0, 7);
      g.fill();
    }
    for (let i = 0; i < 26; i++) {
      const t = (i / 26) * 6.283;
      g.fillStyle = i % 2 ? "#efe6d2" : "#bfb296";
      g.beginPath();
      g.ellipse(w * 0.5 + Math.cos(t) * w * 0.2, h * 0.56 + Math.sin(t) * h * 0.06, 17, 13, t, 0, 7);
      g.fill();
    }
    g.fillStyle = "#d9a981";
    g.beginPath();
    g.ellipse(w * 0.5, h * 0.38, w * 0.13, h * 0.155, 0, 0, 7);
    g.fill();
    g.fillStyle = "rgba(80,36,20,.5)";
    g.beginPath();
    g.ellipse(w * 0.56, h * 0.39, w * 0.075, h * 0.145, 0, 0, 7);
    g.fill();
    g.fillStyle = "#1c100b";
    g.beginPath();
    g.ellipse(w * 0.5, h * 0.25, w * 0.16, h * 0.09, 0, 0, 7);
    g.fill();
    g.fillRect(w * 0.43, h * 0.37, 11, 4);
    g.fillRect(w * 0.53, h * 0.37, 11, 4);
    g.fillStyle = "#8f3a30";
    g.fillRect(w * 0.465, h * 0.46, 20, 5);
  },
  (g, w, h, r) => {
    // Hills at harvest
    const s = g.createLinearGradient(0, 0, 0, h);
    s.addColorStop(0, "#6d8a92");
    s.addColorStop(0.5, "#e3c587");
    g.fillStyle = s;
    g.fillRect(0, 0, w, h);
    ["#6f7d5b", "#8f7f3f", "#b98a35", "#5e5b2a", "#33401f"].forEach((c, i) => {
      g.fillStyle = c;
      g.beginPath();
      g.moveTo(0, h);
      for (let x = 0; x <= w; x += 12) g.lineTo(x, h * (0.42 + i * 0.115) + Math.sin(x / (70 + i * 25) + i * 2) * 22);
      g.lineTo(w, h);
      g.fill();
    });
    for (let i = 0; i < 520; i++) {
      const y = h * (0.46 + r() * 0.54);
      g.fillStyle = `hsla(${34 + r() * 30} 60% ${28 + r() * 36}% / .5)`;
      g.fillRect(r() * w, y, 9 + r() * 14, 3);
    }
    for (const x of [0.16, 0.24, 0.8]) {
      g.fillStyle = "#1e2c17";
      g.beginPath();
      g.ellipse(w * x, h * 0.5, 13, 62, 0, 0, 7);
      g.fill();
    }
  },
  (g, w, h, r) => {
    // Fruit on a dark table
    g.fillStyle = "#1c1510";
    g.fillRect(0, 0, w, h);
    g.fillStyle = "#4a2c18";
    g.fillRect(0, h * 0.68, w, h);
    g.fillStyle = "#d6c7a4";
    g.beginPath();
    g.moveTo(w * 0.1, h * 0.7);
    g.lineTo(w * 0.62, h * 0.7);
    g.lineTo(w * 0.5, h * 0.95);
    g.lineTo(w * 0.2, h * 0.9);
    g.fill();
    for (const [x, y, q, c] of [
      [0.3, 0.6, 0.1, 18],
      [0.43, 0.56, 0.11, 40],
      [0.55, 0.63, 0.09, 6],
      [0.36, 0.48, 0.085, 48],
      [0.68, 0.66, 0.075, 340],
    ] as const) {
      const a = g.createRadialGradient(w * (x - 0.03), h * (y - 0.04), 3, w * x, h * y, w * q);
      a.addColorStop(0, `hsl(${c} 70% 68%)`);
      a.addColorStop(0.6, `hsl(${c} 70% 38%)`);
      a.addColorStop(1, `hsl(${c} 60% 14%)`);
      g.fillStyle = a;
      g.beginPath();
      g.arc(w * x, h * y, w * q, 0, 7);
      g.fill();
    }
    g.fillStyle = "#5d7c74";
    g.beginPath();
    g.ellipse(w * 0.78, h * 0.5, w * 0.075, h * 0.2, 0, 0, 7);
    g.fill();
    g.fillRect(w * 0.755, h * 0.2, w * 0.05, h * 0.16);
  },
];

export function painting(i: number, w: number, h: number): THREE.CanvasTexture {
  return texture(
    canvas(w, h, (g) => {
      const r = rng(40 + i);
      PAINT[i]!(g, w, h, r);
      speckle(g, w, h, 14000, 0.16, r);
      const v = g.createRadialGradient(w / 2, h / 2, h * 0.3, w / 2, h / 2, h * 0.8);
      v.addColorStop(0, "transparent");
      v.addColorStop(1, "rgba(20,10,0,.55)");
      g.fillStyle = v;
      g.fillRect(0, 0, w, h);
    }),
  );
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
