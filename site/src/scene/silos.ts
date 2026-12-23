import * as THREE from "three";
import { common, shared } from "./field";
import { Shapes } from "./tools";

export const RADIUS = 5.2;
export const HEIGHT = 17;

/** The steel of everything that is built: dark, with a cold light from the left and a glow from the field. */
export const steel = () => new THREE.ShaderMaterial({
  uniforms: shared,
  vertexColors: true,
  side: THREE.DoubleSide,
  vertexShader: `
    varying vec3 vWorld, vNormal, vPaint;
    void main() {
      vec4 w = modelMatrix * vec4(position, 1.);
      vWorld = w.xyz;
      vNormal = normalize(mat3(modelMatrix) * normal);
      vPaint = color;
      gl_Position = projectionMatrix * viewMatrix * w;
    }`,
  fragmentShader: `${common}
    varying vec3 vWorld, vNormal, vPaint;
    void main() {
      vec3 n = normalize(vNormal), view = normalize(cameraPosition - vWorld);
      if (dot(n, view) < 0.) n = -n;
      vec3 light = vec3(.010, .014, .028) + vec3(.26, .32, .42) * pow(max(dot(n, normalize(vec3(-.75, .3, .55))), 0.), 2.);
      light += vec3(.02, .09, .22) * pow(1. - max(dot(n, view), 0.), 2.) + vec3(.01, .05, .13) * max(-n.y, 0.) + uFlash * vec3(.3, .4, .6);
      gl_FragColor = film(mix(NIGHT, vPaint * light, fade(distance(vWorld, cameraPosition) * .8)), 1.);
    }`,
});

/**
 * The wall of a silo. Digits climb it up to its level, which shows how many rooms the server has.
 * uFall is the time since the server stopped, in seconds: the digits lose their hold and drop.
 */
function wall(tint: THREE.Vector3) {
  const uniforms = { ...shared, uTint: { value: tint }, uLevel: { value: 0.5 }, uOn: { value: 1 }, uFall: { value: 0 }, uHit: { value: 0 } };
  const material = new THREE.ShaderMaterial({
    uniforms,
    side: THREE.DoubleSide,
    vertexShader: `
      varying vec3 vWorld, vNormal;
      varying vec2 vUv;
      void main() {
        vec4 w = modelMatrix * vec4(position, 1.);
        vWorld = w.xyz;
        vNormal = normalize(mat3(modelMatrix) * normal);
        vUv = uv;
        gl_Position = projectionMatrix * viewMatrix * w;
      }`,
    fragmentShader: `${common}
      varying vec3 vWorld, vNormal;
      varying vec2 vUv;
      uniform vec3 uTint;
      uniform float uLevel, uOn, uFall, uHit;
      const vec2 CELLS = vec2(64., 27.);
      void main() {
        vec3 view = normalize(cameraPosition - vWorld), n = normalize(vNormal);
        float outside = gl_FrontFacing ? 1. : 0.;
        vec2 at = vec2(vUv.x, vUv.y) * CELLS;
        float column = floor(at.x), pace = chance(vec2(column, 1.7));
        // The columns climb at their own speed. When the server stops, each one falls.
        float moved = at.y - uTime * (.25 + pace * .9) + uFall * uFall * (9. + pace * 16.);
        float row = floor(moved), id = chance(vec2(column, row) * .173 + .31);
        float full = mix(1., smoothstep(uLevel + .10, uLevel - .16, vUv.y), outside);
        float there = step(id, mix(.12, .93, full));
        float flicker = floor(uTime * (.6 + id * 2.) + id * 20.);
        float mark = digit(step(.5, chance(vec2(id * 31., flicker * .13))), vec2(mix(1. - fract(at.x), fract(at.x), outside) * 1.3 - .15, fract(moved)));
        float stream = pow(fract(moved * .055 + pace * 7.), 7.);
        float light = there * mark * (.30 + .55 * id + stream * 2.4 + uHit * 1.8);
        // From far away the digits melt together into an even glow.
        float detail = clamp(1.45 - length(fwidth(at)) * 1.1, 0., 1.);
        light = mix(there * (.10 + stream * .7 + uHit * .4), light, detail);
        vec3 digits = mix(uTint, vec3(1.), stream * .35 * detail) * light * uOn * 1.7;

        // Rings and seams of the steel plates, with a hard light from the left.
        vec2 plate = vec2(vUv.x * 14., vUv.y * 6.);
        vec2 seam = smoothstep(vec2(.012, .03), vec2(0.), min(fract(plate), 1. - fract(plate)));
        vec3 bent = normalize(n + vec3(0., sin(vUv.y * 420.) * .05, 0.));
        float sun = max(dot(bent, normalize(vec3(-.80, .12, .58))), 0.), back = max(dot(bent, normalize(vec3(.95, .1, -.05))), 0.);
        vec3 metal = vec3(.012, .016, .028) + vec3(.34, .40, .50) * (pow(sun, 7.) * .55 + pow(sun, 44.) * .8) + vec3(.05, .14, .30) * pow(back, 3.) * .5;
        metal *= 1. - .45 * max(seam.x, seam.y);
        metal += uTint * uOn * smoothstep(.10, 0., vUv.y) * .10 + uFlash * vec3(.35, .45, .65) * (.2 + sun);
        metal = mix(vec3(.002, .004, .012), metal, outside);

        vec3 c = metal + digits * mix(1.15, 1., outside);
        gl_FragColor = film(mix(NIGHT, c, fade(distance(vWorld, cameraPosition) * .8)), 1.);
      }`,
  });
  return Object.assign(material, { uniforms });
}

/** A server: a silo filled with the state of its rooms. */
export class Silo {
  readonly root = new THREE.Group();
  readonly target: THREE.Mesh;
  readonly wall: ReturnType<typeof wall>;
  readonly tint: THREE.Vector3;

  constructor(x: number, y: number, z: number, tint: readonly [number, number, number], metal: THREE.Material) {
    this.tint = new THREE.Vector3(...tint);
    this.wall = wall(this.tint);
    this.root.position.set(x, y, z);
    const body = new THREE.Mesh(new THREE.CylinderGeometry(RADIUS, RADIUS, HEIGHT, 72, 1, true), this.wall);
    body.position.y = HEIGHT / 2;

    const s = new Shapes();
    s.add(new THREE.LatheGeometry([[RADIUS + 0.3, HEIGHT - 0.1], [RADIUS + 0.34, HEIGHT + 0.12], [0.8, HEIGHT + 3], [0.8, HEIGHT + 3.5], [0, HEIGHT + 3.5]].map(([r, h]) => new THREE.Vector2(r, h)), 56), "#8d97a5");
    for (const h of [2.4, HEIGHT - 0.4]) {
      s.add(new THREE.CylinderGeometry(RADIUS + 0.55, RADIUS + 0.55, 0.12, 56), "#5b6573", [0, h, 0]);
      s.add(new THREE.TorusGeometry(RADIUS + 0.55, 0.035, 5, 64), "#8d97a5", [0, h + 0.95, 0], [Math.PI / 2, 0, 0]);
      for (let i = 0; i < 28; i++) {
        const turn = (i / 28) * Math.PI * 2;
        s.bar([Math.cos(turn) * (RADIUS + 0.55), h, Math.sin(turn) * (RADIUS + 0.55)], [Math.cos(turn) * (RADIUS + 0.55), h + 0.95, Math.sin(turn) * (RADIUS + 0.55)], 0.025, "#8d97a5", 4);
      }
    }
    this.root.add(body, new THREE.Mesh(s.merge(), metal));
    this.target = new THREE.Mesh(new THREE.CylinderGeometry(RADIUS + 1, RADIUS + 1, HEIGHT + 4, 10), new THREE.MeshBasicMaterial({ visible: false }));
    this.target.position.y = HEIGHT / 2;
    this.root.add(this.target);
  }
}

/** What stands between the silos: the mast in the middle, the bridge over the roofs, and the stairs. */
export function works(places: readonly number[], metal: THREE.Material): THREE.Mesh {
  const s = new Shapes();
  const grey = "#7c8796";
  const top = HEIGHT + 3.4;
  const [first, last] = [places[0]!, places.at(-1)!];
  for (const y of [top, top + 0.9]) for (const z of [-0.5, 0.5]) s.bar([first - 1.5, y, z], [last + 1.5, y, z], 0.09, grey, 6);
  for (let x = first - 1; x < last; x += 1.6) {
    s.bar([x, top, 0.5], [x + 0.8, top + 0.9, 0.5], 0.05, grey, 5);
    s.bar([x + 0.8, top + 0.9, 0.5], [x + 1.6, top, 0.5], 0.05, grey, 5);
  }
  const mast = 31;
  for (const [x, z] of [[-0.7, -0.7], [0.7, -0.7], [0.7, 0.7], [-0.7, 0.7]] as const) s.bar([x, 0, z], [x * 0.7, mast, z * 0.7], 0.09, grey, 6);
  for (let i = 0; i < 20; i++) {
    const y = (i * mast) / 20;
    const w = 0.7 * (1 - (0.3 * i) / 20);
    const step = mast / 20;
    s.bar([-w, y, w], [w, y + step, w], 0.045, grey, 5);
    s.bar([w, y, w], [-w, y + step, w], 0.045, grey, 5);
    s.bar([-w, y, w], [w, y, w], 0.05, grey, 5);
    s.bar([-w, y, -w], [-w, y + step, w], 0.045, grey, 5);
    s.bar([w, y, w], [w, y + step, -w], 0.045, grey, 5);
  }
  for (const side of [-1, 1]) {
    s.bar([0, mast - 1, 0], [side * 9.5, top + 0.9, 0], 0.05, grey, 5);
    s.bar([0, mast - 1, 0], [side * 28, top + 0.9, 0], 0.035, grey, 5);
  }
  for (let i = 0; i < 6; i++) {
    const side = i % 2 ? 1 : -1;
    s.bar([side * -2.6, i * 2.9, 1.9], [side * 2.6, i * 2.9 + 2.9, 1.9], 0.09, grey, 6);
    s.bar([side * -2.6, i * 2.9 + 0.9, 1.9], [side * 2.6, i * 2.9 + 3.8, 1.9], 0.03, grey, 5);
    s.add(new THREE.BoxGeometry(1.5, 0.1, 1.2), grey, [side * 3.1, i * 2.9 + 2.9, 1.9]);
  }
  return new THREE.Mesh(s.merge(), metal);
}
