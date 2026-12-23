import * as THREE from "three";
import { noiseTexture, random } from "./tools";

// The field at night. Every point of light is a grain; circles in it are rooms. All of it is worked out in shaders, from
// the uniforms below, so moving the camera or changing a room costs nothing on the CPU.

export const ROOMS = 10;
export const WAVES = 4;
/** Where the silos stand. The ground is level there. */
export const YARD = -60;

export const shared = {
  uTime: { value: 0 },
  uNoise: { value: noiseTexture() },
  uDigits: { value: digits() },
  /** Pixels for one unit at a distance of one. */
  uScale: { value: 900 },
  /** The distance at which the camera is sharp. */
  uFocus: { value: 24 },
  uFlash: { value: 0 },
  /** Where the mouse points in the field. */
  uHand: { value: new THREE.Vector2(0, 999) },
  /** x, z, radius, and how alive it is from 0 to 1. */
  uRooms: { value: Array.from({ length: ROOMS }, () => new THREE.Vector4(0, 999, 1, 0)) },
  uTints: { value: Array.from({ length: ROOMS }, () => new THREE.Vector3(1, 1, 1)) },
  /** x, z, when it started, and how far it goes. */
  uWaves: { value: Array.from({ length: WAVES }, () => new THREE.Vector4(0, 0, -99, 0)) },
};

/** A 0 and a 1 side by side, for the shaders. */
function digits(): THREE.CanvasTexture {
  const canvas = document.createElement("canvas");
  canvas.width = 128;
  canvas.height = 64;
  const pen = canvas.getContext("2d")!;
  pen.fillStyle = "#000";
  pen.fillRect(0, 0, 128, 64);
  pen.fillStyle = "#fff";
  pen.font = '600 58px "JetBrains Mono", ui-monospace, monospace';
  pen.textAlign = "center";
  pen.textBaseline = "middle";
  pen.fillText("0", 32, 35);
  pen.fillText("1", 96, 35);
  const texture = new THREE.CanvasTexture(canvas);
  // Without smaller versions of the picture there are no seams where one digit ends.
  texture.generateMipmaps = false;
  texture.minFilter = THREE.LinearFilter;
  return texture;
}

/** The height of the field without rooms and waves. The shader below has the same sum. */
export function ground(x: number, z: number, time: number): number {
  const smooth = (a: number, b: number, v: number) => {
    const t = Math.min(1, Math.max(0, (v - a) / (b - a)));
    return t * t * (3 - 2 * t);
  };
  const level = smooth(34, 15, Math.hypot(x * 0.45, z - YARD));
  const size = (1.05 + 1.9 * smooth(12, 50, Math.abs(x + 6)) + 1.1 * smooth(-24, -9, z)) * (1 - 0.94 * level);
  const swell = Math.sin(x * 0.11 + 1.3 + time * 0.1) * 0.8 + Math.sin(z * 0.085 + x * 0.04 - time * 0.13);
  return (swell + Math.sin(x * 0.27 - z * 0.23 + time * 0.21) * 0.42) * size - 0.6;
}

/** What every shader of the scene starts with. */
export const common = `
uniform float uTime, uScale, uFocus, uFlash;
uniform vec2 uHand;
uniform sampler2D uNoise, uDigits;
uniform vec4 uRooms[${ROOMS}];
uniform vec3 uTints[${ROOMS}];
uniform vec4 uWaves[${WAVES}];
const vec3 NIGHT = vec3(.0016, .0030, .0115);

float chance(vec2 p) {
  p = fract(p * vec2(123.34, 456.21));
  p += dot(p, p + 45.32);
  return fract(p.x * p.y);
}
float ground(vec2 p) {
  float level = smoothstep(34., 15., length(vec2(p.x * .45, p.y - (${YARD.toFixed(1)}))));
  float size = (1.05 + 1.9 * smoothstep(12., 50., abs(p.x + 6.)) + 1.1 * smoothstep(-24., -9., p.y)) * (1. - .94 * level);
  float swell = sin(p.x * .11 + 1.3 + uTime * .1) * .8 + sin(p.y * .085 + p.x * .04 - uTime * .13);
  return (swell + sin(p.x * .27 - p.y * .23 + uTime * .21) * .42) * size - .6;
}
/** How much of the waves is at a place. */
float waves(vec2 p) {
  float sum = 0.;
  for (int i = 0; i < ${WAVES}; i++) {
    float t = uTime - uWaves[i].z, far = uWaves[i].w, d = distance(p, uWaves[i].xy);
    if (far > 0. && t > 0.) {
      float k = (d - t * min(15., far * 1.5)) / (.45 + far * .035);
      sum += exp(-k * k) * smoothstep(far, far * .6, d);
    }
  }
  return sum;
}
float fade(float d) { return exp(-pow(d * .0125, 1.5)); }
vec4 film(vec3 x, float alpha) {
  x = (x * (2.51 * x + .03)) / (x * (2.43 * x + .59) + .14);
  return vec4(pow(clamp(x, 0., 1.), vec3(1. / 2.2)), alpha);
}
/** A digit in a square: which is 0 or 1, and at goes from 0 to 1. */
float digit(float which, vec2 at) {
  return texture2D(uDigits, vec2((which + clamp(at.x, .02, .98)) * .5, at.y)).r;
}
`;

const pointFragment = `${common}
varying vec3 vColour;
varying vec4 vPoint; // how much of the square is the point, how soft it is, whether it is a digit, which digit
void main() {
  vec2 q = gl_PointCoord * 2. - 1.;
  float r = length(q), a;
  if (vPoint.z > .5) {
    vec2 at = vec2(gl_PointCoord.x, 1. - gl_PointCoord.y);
    a = digit(vPoint.w, at) * 1.25 + .10 * exp(-r * r * 4.);
  } else {
    float edge = r / vPoint.x;
    a = smoothstep(1., 1. - vPoint.y, edge) * (1. - .25 * vPoint.y) + .13 * exp(-r * r * 4.5);
  }
  a *= smoothstep(1., .8, r);
  if (a < .004) discard;
  gl_FragColor = vec4(vColour * a, 1.);
}`;

/** The size of a point with the blur of a lens: out of focus it gets larger and fainter. */
const lens = `
void focus(float world, float d, float glyph, float which, inout float light) {
  float sharp = world * uScale / d;
  float seen = max(sharp, 1.5);
  light *= min(1., sharp / seen + .22);
  float blur = min(abs(1. / d - 1. / uFocus) * uScale * .034, uScale * .06);
  float core = seen + blur;
  light *= mix(1., pow(seen / core, 1.35), .93);
  float square = glyph > .5 ? core * 1.15 : core * 2.3;
  gl_PointSize = min(square, 190.);
  vPoint = vec4(core / square, clamp(1.2 - blur * .16, .16, 1.), glyph * step(blur, seen * .55), which);
}`;

/** Points on a grid that moves along with the camera, in steps of one cell, so that the field has no end. */
function sheet(columns: number, rows: number, cell: number, near: boolean, reach: number): THREE.Points {
  const cells = new Float32Array(columns * rows * 3);
  for (let i = 0; i < columns * rows; i++) cells.set([((i % columns) - columns / 2) * cell, 0, (Math.floor(i / columns) - rows / 2) * cell], i * 3);
  const geometry = new THREE.BufferGeometry().setAttribute("position", new THREE.BufferAttribute(cells, 3));
  const material = new THREE.ShaderMaterial({
    uniforms: { ...shared, uMiddle: { value: new THREE.Vector2() }, uNear: { value: new THREE.Vector3(0, 0, reach) } },
    defines: { CELL: cell.toFixed(3), ...(near ? { NEAR: "" } : {}) },
    transparent: true,
    depthWrite: false,
    blending: THREE.AdditiveBlending,
    vertexShader: `${common}
      uniform vec2 uMiddle;
      uniform vec3 uNear;
      varying vec3 vColour;
      varying vec4 vPoint;
      ${lens}
      void main() {
        vec2 c = position.xz + uMiddle;
        float id = chance(floor(c / CELL + .5) * .0137), other = fract(id * 71.7);
        float edge = smoothstep(uNear.z, uNear.z * .8, distance(c, uNear.xy));
        #ifndef NEAR
          edge = 1. - edge;
        #endif
        float height = ground(c), wave = waves(c), y = height, room = 0., rim = 0.;
        vec3 tint = vec3(0.);
        for (int i = 0; i < ${ROOMS}; i++) {
          float d = distance(c, uRooms[i].xy) / uRooms[i].z;
          if (d > 1.5) continue;
          float in1 = smoothstep(1.04, .96, d) * uRooms[i].w, ring = exp(-pow((d - 1.) * 9., 2.)) * uRooms[i].w;
          float ripple = .5 + .5 * sin(d * 21. - uTime * 2.6);
          tint += uTints[i] * (in1 * (.22 + .5 * ripple * ripple) + ring * 1.5);
          room = max(room, max(in1, ring));
          rim += ring;
          y += ring * .42 - in1 * .12 + in1 * ripple * .1;
        }
        y += wave * .95;
        // Crests are bright and pink, slopes are cyan, and the valleys are deep blue.
        float slope = clamp((ground(c + vec2(0., .7)) - height) * 1.6 + .5, 0., 1.);
        float tall = 1.05 + 1.9 * smoothstep(12., 50., abs(c.x + 6.)) + 1.1 * smoothstep(-24., -9., c.y);
        float crest = smoothstep(-.1, 1.25, (height + .6) / tall), part = texture2D(uNoise, c * .011 + vec2(.13, .02) + uTime * .002).r;
        vec3 colour = mix(vec3(.02, .10, .72), vec3(.03, .50, 1.), slope);
        colour = mix(colour, vec3(.04, .95, .88), smoothstep(.56, .74, part) * .75);
        colour = mix(colour, vec3(1., .16, .78), crest * smoothstep(.60, .40, part));
        colour = mix(colour, vec3(1., .48, .12), step(.982, id));
        float light = .55 + slope * .85 + crest * 1.25 + step(.982, id) * 1.6;
        light *= 1. + .9 * smoothstep(-26., -4., c.y);
        // Data runs through the rows.
        float row = floor(c.x / CELL + .5), run = fract(c.y * .021 + uTime * (.05 + .09 * chance(vec2(row, 3.))) + chance(vec2(row, 7.)));
        light += pow(run, 26.) * 3.;
        light *= .72 + .28 * sin(uTime * (1. + other * 2.) + id * 90.);
        colour = mix(colour * light, tint * 1.15, min(room, 1.));
        colour += wave * (vec3(.25, .75, 1.) * 1.5 + tint) + rim * .06;
        float hand = distance(c, uHand);
        colour += exp(-hand * hand * .16) * vec3(.12, .55, .9) * 1.3;
        colour += uFlash * vec3(.10, .16, .34);

        vec4 view = viewMatrix * vec4(c.x, y, c.y, 1.);
        float d = -view.z, glyph = 0., size = .074 + crest * .02 + rim * .03;
        #ifdef NEAR
          glyph = step(other, .34 + room * .25) * smoothstep(34., 22., d);
          glyph = step(chance(vec2(id, 5.)) * .98 + .01, glyph);
          size = mix(size, .20 + .12 * smoothstep(8., 24., d), glyph);
        #else
          size = .15 + crest * .05;
        #endif
        float power = 1.15;
        focus(size, max(d, .1), glyph, step(.5, fract(id * 13.7 + floor(uTime * .35 + id * 9.) * .37)), power);
        vColour = colour * power * edge * fade(d) * smoothstep(.5, 2., d);
        if (edge < .01 || d < .3) gl_PointSize = 0.;
        gl_Position = projectionMatrix * view;
      }`,
    fragmentShader: pointFragment,
  });
  const points = new THREE.Points(geometry, material);
  points.frustumCulled = false;
  points.renderOrder = 2;
  points.onBeforeRender = (_renderer, _scene, camera) => {
    const ahead = camera.getWorldDirection(new THREE.Vector3());
    const x = camera.position.x + ahead.x * reach * 0.62;
    const z = camera.position.z + ahead.z * reach * 0.62;
    material.uniforms["uNear"]!.value.set(x, z, reach);
    const far = near ? 0 : (rows * cell) / 2 - 14;
    material.uniforms["uMiddle"]!.value.set(Math.round((x + ahead.x * far * 0.9) / cell) * cell, Math.round((z + ahead.z * far) / cell) * cell);
    material.uniformsNeedUpdate = true;
  };
  return points;
}

/** The field: fine near the camera, and coarser far away. */
export function field(small: boolean): THREE.Group {
  const group = new THREE.Group();
  group.add(small ? sheet(110, 110, 0.32, true, 17) : sheet(170, 170, 0.28, true, 23), small ? sheet(170, 130, 1.15, false, 17) : sheet(270, 180, 0.86, false, 23));
  return group;
}

/** Lights that float over the field, far out of focus when they are near. */
export function motes(count: number): THREE.Points {
  const next = random(6);
  const places = new Float32Array(count * 3);
  for (let i = 0; i < count; i++) places.set([next(), next(), next()], i * 3);
  const material = new THREE.ShaderMaterial({
    uniforms: shared,
    transparent: true,
    depthWrite: false,
    blending: THREE.AdditiveBlending,
    vertexShader: `${common}
      varying vec3 vColour;
      varying vec4 vPoint;
      ${lens}
      void main() {
        vec3 size = vec3(70., 26., 70.);
        vec3 p = position * size + vec3(uTime * .25, uTime * .18, uTime * .4);
        p = mod(p - cameraPosition + size * .5, size) - size * .5 + cameraPosition;
        vec4 view = viewMatrix * vec4(p, 1.);
        float d = max(-view.z, .1), id = position.x, power = .5 + .5 * sin(uTime * 1.3 + id * 70.);
        focus(.055, d, 0., 0., power);
        vec3 colour = id < .72 ? vec3(.10, .55, 1.) : id < .9 ? vec3(.75, .9, 1.) : vec3(1., .45, .16);
        vColour = colour * power * .9 * fade(d) * smoothstep(.8, 3., d) * smoothstep(-1., 1.5, p.y - ground(p.xz));
        gl_Position = projectionMatrix * view;
      }`,
    fragmentShader: pointFragment,
  });
  const points = new THREE.Points(new THREE.BufferGeometry().setAttribute("position", new THREE.BufferAttribute(places, 3)), material);
  points.frustumCulled = false;
  points.renderOrder = 6;
  return points;
}

/** The night: black above, and a blue glow behind the silos. */
export function night(): THREE.Mesh {
  const dome = new THREE.Mesh(
    new THREE.SphereGeometry(400, 32, 20),
    new THREE.ShaderMaterial({
      uniforms: shared,
      side: THREE.BackSide,
      depthWrite: false,
      vertexShader: `
        varying vec3 vWay;
        void main() {
          vWay = position;
          gl_Position = projectionMatrix * viewMatrix * vec4(position + cameraPosition, 1.);
        }`,
      fragmentShader: `${common}
        varying vec3 vWay;
        void main() {
          vec3 n = normalize(vWay);
          float up = max(n.y, -n.y * 5.), middle = exp(-n.x * n.x * 2.2) * smoothstep(.2, -.6, n.z);
          vec3 c = NIGHT + vec3(.002, .016, .07) * exp(-up * 7.) * (.25 + middle) + vec3(.012, .07, .19) * exp(-up * 22.) * middle;
          c += uFlash * vec3(.10, .15, .32) * (.35 + texture2D(uNoise, n.xz / (up + .3) * .12).r) * exp(-up * 1.6);
          vec3 grid = n * 150., cell = floor(grid);
          float id = chance(cell.xy + cell.z * 17.3);
          c += step(.985, id) * smoothstep(.2, 0., length(fract(grid) - .5)) * smoothstep(.05, .5, n.y) * vec3(.35, .5, .8);
          c += (chance(gl_FragCoord.xy * .013) - .5) * .0016;
          gl_FragColor = film(c, 1.);
        }`,
    }),
  );
  dome.renderOrder = -10;
  dome.frustumCulled = false;
  return dome;
}
