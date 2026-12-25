// The building in 3D: the agent's view and the security camera feeds come from this one scene. Each room is a set of its own
// (gallery.ts, rooms.ts), and only the one that is looked at is in the picture.
import * as THREE from "three";
import { RoomEnvironment } from "three/addons/environments/RoomEnvironment.js";
import { EffectComposer } from "three/addons/postprocessing/EffectComposer.js";
import { RenderPass } from "three/addons/postprocessing/RenderPass.js";
import { UnrealBloomPass } from "three/addons/postprocessing/UnrealBloomPass.js";
import { OutputPass } from "three/addons/postprocessing/OutputPass.js";
import { ShaderPass } from "three/addons/postprocessing/ShaderPass.js";
import { figure } from "./figure";
import { createGallery } from "./gallery";
import { Camera } from "./heist";
import type { RoomName, World } from "./heist";
import { aimAt, createKit, ease } from "./kit";
import type { Point, RoomSet } from "./kit";
import type { HandsView } from "./nightjar.contract";
import { createCloakroom, createHall, createVault, lark } from "./rooms";
import * as T from "./textures";

const V3 = THREE.Vector3;
/** The angle of the agent's view, in degrees: a long lens, so that a room looks like a model of it. */
const LENS = 21;
const EXPOSURE = 1.15;

export type Museum = ReturnType<typeof createScene>;

/** Builds the museum on a canvas. It throws where there is no WebGL. */
export function createScene(canvas: HTMLCanvasElement) {
  const gl = new THREE.WebGLRenderer({ canvas, antialias: false, powerPreference: "high-performance" });
  gl.shadowMap.enabled = true;
  gl.shadowMap.type = THREE.PCFShadowMap;
  gl.toneMapping = THREE.ACESFilmicToneMapping;
  gl.toneMappingExposure = EXPOSURE;
  const scene = new THREE.Scene();
  scene.background = new THREE.Color(0x05080c);
  const fog = new THREE.Fog(0x05080c, 44, 62);
  scene.fog = fog;
  const pm = new THREE.PMREMGenerator(gl);
  scene.environment = pm.fromScene(new RoomEnvironment(), 0.04).texture;
  scene.environmentIntensity = 0.1;
  const kit = createKit(scene),
    { M, std, mirror } = kit;

  // ---- the rooms
  const gallery = createGallery(kit),
    cloakroom = createCloakroom(kit),
    hall = createHall(kit),
    vault = createVault(kit),
    sets: RoomSet[] = [gallery, cloakroom, hall, vault];
  /** The set a room is part of. The corridor is behind the gallery's wall; nobody sees the rooms at the back. */
  const setOf = (room: RoomName): RoomSet | undefined => ({ gallery, corridor: gallery, cloakroom, hall, vault, back: undefined })[room];
  let shown: RoomSet | undefined;

  // ---- people
  const agent = figure({
    top: std({ color: 0xc98f2f, roughness: 0.7 }),
    legs: std({ color: 0x23272c, roughness: 0.8 }),
    skin: std({ color: 0xb97b56, roughness: 0.6 }),
    hair: std({ color: 0x120c0a, roughness: 0.45 }),
    shoe: std({ color: 0x101010, roughness: 0.4 }),
    belt: std({ color: 0x3a2314, roughness: 0.5 }),
    coat: -0.35,
    pack: std({ color: 0x33413a, roughness: 0.7 }),
    collar: std({ color: 0xd9a546, roughness: 0.7 }),
  });
  // Where something hides the agent, a flat gold shape shows through, so the player never loses them.
  const ghost = new THREE.MeshBasicMaterial({
    color: new THREE.Color(1.15, 0.72, 0.2),
    transparent: true,
    opacity: 0.36,
    depthWrite: false,
    depthFunc: THREE.GreaterDepth,
    stencilWrite: true,
    stencilRef: 1,
    stencilFunc: THREE.NotEqualStencilFunc,
    stencilZPass: THREE.ReplaceStencilOp,
  });
  const bodies: THREE.Mesh[] = [];
  agent.root.traverse((o) => o instanceof THREE.Mesh && bodies.push(o));
  for (const b of bodies) {
    Object.assign(b.material, {
      stencilWrite: true,
      stencilRef: 1,
      stencilFunc: THREE.AlwaysStencilFunc,
      stencilZPass: THREE.ReplaceStencilOp,
    });
    const g = new THREE.Mesh(b.geometry, ghost);
    g.layers.set(1);
    g.renderOrder = 6;
    b.add(g);
  }
  agent.root.scale.setScalar(1.24);
  scene.add(agent.root);
  const loot = lark(M);
  loot.position.set(0, 0.36, -0.3);
  loot.scale.setScalar(0.62);
  agent.torso.add(loot);
  const uniform = {
    top: std({ color: 0x24344f, roughness: 0.7 }),
    legs: std({ color: 0x141b29, roughness: 0.8 }),
    skin: std({ color: 0xc79273, roughness: 0.6 }),
    shoe: std({ color: 0x0b0b0d, roughness: 0.25 }),
    belt: M.dark,
    cap: std({ color: 0x1a263b, roughness: 0.6 }),
    collar: std({ color: 0xcfd3d6, roughness: 0.8 }),
  };
  /** A guard, with a torch in their hand. */
  const makeGuard = (shadow?: number) => {
    const body = figure(uniform);
    body.root.scale.setScalar(1.26);
    const badge = new THREE.Mesh(new THREE.SphereGeometry(0.026, 8, 8), M.gold);
    badge.position.set(0.07, 0.43, 0.135);
    body.torso.add(badge);
    const torchBody = new THREE.Group(),
      a = new THREE.Mesh(new THREE.CylinderGeometry(0.026, 0.03, 0.26, 12), M.dark),
      b = new THREE.Mesh(new THREE.CylinderGeometry(0.05, 0.032, 0.08, 16), M.steel),
      c = new THREE.Mesh(new THREE.CircleGeometry(0.044, 16), new THREE.MeshBasicMaterial({ color: new THREE.Color(14, 12, 9) }));
    a.rotation.x = b.rotation.x = Math.PI / 2;
    b.position.z = 0.16;
    c.position.z = 0.203;
    torchBody.add(a, b, c);
    const torch = kit.spotOn(scene, 0xffe2b4, 210, [0, 1.4, 0], [0, 0, 1], 0.4, 0.35, shadow);
    if (shadow) torch.map = cookie;
    scene.add(body.root, torchBody);
    return {
      body,
      torchBody,
      torch,
      cone: kit.coneOn(scene, 0.3, 7.5, kit.coneMat(0xffd9a0, 0.12, 7.5)),
      spot: kit.contactOn(scene, 0, 0, 0.75, 0.75),
      room: undefined as RoomName | undefined,
    };
  };
  const cookie = T.torchCookie(),
    // The first throws shadows. The second shows up only when both are in one room, or on the hacker's cameras.
    guards = [makeGuard(1024), makeGuard()];
  const agentSpot = kit.contactOn(scene, 0, 0, 0.75, 0.75);

  // ---- light that every room has
  const hemi = new THREE.HemisphereLight(0x7c9cc8, 0x3a2a1c, 0.32);
  scene.add(hemi);

  // ---- marks: where the agent was sent, where they stand, and what there is to do
  const marker = kit.fxOn(
    scene,
    new THREE.Mesh(
      new THREE.RingGeometry(0.2, 0.25, 36),
      new THREE.MeshBasicMaterial({ color: new THREE.Color(1.6, 1.15, 0.45), transparent: true, depthWrite: false }),
    ),
  );
  marker.rotation.x = -Math.PI / 2;
  marker.position.y = 0.03;
  marker.visible = false;
  const ring = kit.fxOn(
    scene,
    new THREE.Mesh(
      new THREE.RingGeometry(0.5, 0.55, 48),
      new THREE.MeshBasicMaterial({ color: new THREE.Color(1.3, 0.85, 0.28), transparent: true, opacity: 0.55, depthWrite: false }),
    ),
  );
  ring.rotation.x = -Math.PI / 2;
  ring.renderOrder = 2;

  const jewel = new THREE.MeshBasicMaterial({ color: new THREE.Color(3.2, 2.1, 0.7) }),
    hints = Array.from({ length: 4 }, () => {
      const m = kit.fxOn(scene, new THREE.Mesh(new THREE.OctahedronGeometry(0.1), jewel));
      m.scale.y = 1.5;
      return m;
    });

  // ---- cameras and output
  const view = new THREE.PerspectiveCamera(LENS, 1, 8, 90);
  view.layers.enable(1);
  const look = new V3(),
    dirv = new V3(),
    pan = new V3(),
    nudge = { x: 0, y: 0 };
  const feedRT = new THREE.WebGLRenderTarget(320, 240, { type: THREE.HalfFloatType });
  const watch = (fov: number, from: Point, at: Point = [0, 0, 0]) => {
    const cam = new THREE.PerspectiveCamera(fov, 4 / 3, 0.15, 40);
    cam.position.set(...from);
    cam.lookAt(...at);
    return cam;
  };
  const ownFeed = watch(62, [Camera.x, Camera.y, Camera.z]),
    feeds: [RoomSet, THREE.PerspectiveCamera][] = [
      [gallery, ownFeed],
      [hall, watch(66, [8.4, 4.2, 11.2], [-3.2, 0.2, 7.9])],
      [gallery, watch(68, [-8.7, 3.5, 1.25], [-10, 0.9, -4.4])],
    ];
  const quad = new THREE.Mesh(
      new THREE.PlaneGeometry(2, 2),
      new THREE.ShaderMaterial({
        depthTest: false,
        uniforms: { m: { value: feedRT.texture }, t: { value: 0 }, bad: { value: 0 } },
        vertexShader: "varying vec2 u; void main(){ u = uv; gl_Position = vec4(position.xy, 0., 1.); }",
        fragmentShader: `varying vec2 u; uniform sampler2D m; uniform float t, bad; float h(vec2 p){ return fract(sin(dot(p, vec2(12.9,78.2))) * 43758.5); }
    void main(){ vec2 q = u; float row = floor(u.y * 120.); q.x += (h(vec2(row, floor(t * 14.))) - .5) * (.004 + bad * .06 * step(.6, h(vec2(floor(u.y * 9.), floor(t * 9.)))));
      vec3 c = texture2D(m, q).rgb * 7.; float g = dot(c, vec3(.35,.5,.15)); g = pow(g / (g + .42), .8); g += (h(u * 311. + t) - .5) * (.085 + bad * .16); g += .06 * smoothstep(.12, 0., abs(fract(u.y - t * .11) - .5)); g *= .86 + .14 * sin(u.y * 750.); g *= 1. - .55 * dot(u - .5, u - .5) * 2.;
      gl_FragColor = vec4(mix(vec3(.02,.05,.04), vec3(.80,.95,.82), clamp(g, 0., 1.)), 1.); }`,
      }),
    ),
    qScene = new THREE.Scene(),
    qCam = new THREE.Camera();
  qScene.add(quad);
  quad.frustumCulled = false;
  const composer = new EffectComposer(
      gl,
      new THREE.WebGLRenderTarget(4, 4, { type: THREE.HalfFloatType, samples: 4, stencilBuffer: true }),
    ),
    bloom = new UnrealBloomPass(new THREE.Vector2(4, 4), 0.42, 0.55, 0.9);
  const grade = new ShaderPass({
    uniforms: { tDiffuse: { value: null }, t: { value: 0 }, cut: { value: 0 } },
    vertexShader: "varying vec2 u; void main(){ u = uv; gl_Position = vec4(position.xy, 0., 1.); }",
    fragmentShader: `varying vec2 u; uniform sampler2D tDiffuse; uniform float t, cut; float h(vec2 p){ return fract(sin(dot(p, vec2(12.9,78.2))) * 43758.5); }
    void main(){ vec2 d = u - .5; float r = dot(d, d); vec3 c = vec3(texture2D(tDiffuse, u - d * r * .006).r, texture2D(tDiffuse, u).g, texture2D(tDiffuse, u + d * r * .006).b);
      float l = dot(c, vec3(.3,.6,.1)); c = mix(vec3(l), c, 1.12); c += vec3(-.006, .004, .016) * (1. - l); c *= 1. - smoothstep(.12, .62, r) * .72; c += (h(u * 917. + fract(t)) - .5) * .028; gl_FragColor = vec4(c * (1. - cut), 1.); }`,
  });
  composer.addPass(new RenderPass(scene, view));
  composer.addPass(bloom);
  composer.addPass(new OutputPass());
  composer.addPass(grade);

  // ---- how many lights there are
  // A shader is built for one number of lights of each kind. Built anew for every room and every light that comes on, there
  // were some 290 of them, and Safari draws nothing while it builds one. So the number is always that of the room with the
  // most: the other rooms get dark lights in addition, and a light that is off is dark instead of gone. `kit` makes the
  // shaders skip a dark light.
  const kindOf = (light: THREE.Light) => light.type + (light.castShadow ? " with a shadow" : "");
  const lightsOf = (root: THREE.Object3D) => {
    const kinds = new Map<string, THREE.Light[]>();
    root.traverse((o) => {
      if (o instanceof THREE.Light) kinds.set(kindOf(o), [...(kinds.get(kindOf(o)) ?? []), o]);
    });
    return kinds;
  };
  const own = new Map(sets.map((set) => [set, lightsOf(set.root)]));
  const spares = new Map<string, THREE.Light[]>();
  for (const [kind, lights] of [...own.values()].flatMap((kinds) => [...kinds]))
    while ((spares.get(kind)?.length ?? 0) < lights.length) {
      const spare = lights[0]!.clone();
      spare.intensity = 0;
      if (spare instanceof THREE.SpotLight || spare instanceof THREE.DirectionalLight) spare.shadow.mapSize.set(4, 4);
      scene.add(spare);
      spares.set(kind, [...(spares.get(kind) ?? []), spare]);
    }

  const shadowy: (THREE.SpotLight | THREE.DirectionalLight)[] = [];
  scene.traverse((o) => (o instanceof THREE.SpotLight || o instanceof THREE.DirectionalLight) && o.castShadow && shadowy.push(o));

  let width = 4,
    height = 4,
    scale = 1,
    red = 0,
    flick = 1,
    cut = 0,
    markAt = -9,
    ready = false,
    frameNo = 0,
    shadowsDone = false,
    now: World | undefined,
    shotNo: number | undefined,
    simple = false,
    hands = "";
  const lit = new Map(sets.map((set) => [set, 1]));
  const hand = new V3(),
    fwd = new V3(),
    aim = new V3(),
    away = new V3(),
    ray = new THREE.Raycaster();

  function resize(w: number, h: number, s = scale) {
    width = Math.max(320, w);
    height = Math.max(240, h);
    scale = s;
    const pr = Math.min(devicePixelRatio || 1, simple ? 1 : 1.75) * s;
    gl.setPixelRatio(pr);
    gl.setSize(width, height, false);
    composer.setPixelRatio(pr);
    composer.setSize(width, height);
    mirror.rt.setSize(Math.round(width * pr * 0.36), Math.round(height * pr * 0.36));
    view.aspect = width / height;
    view.updateProjectionMatrix();
  }

  /** Changes the lens of the agent's view: its angle, and how near it can see. */
  function lens(angle: number, near: number): void {
    if (view.fov === angle && view.near === near) return;
    view.fov = angle;
    view.near = near;
    view.updateProjectionMatrix();
  }

  /** Puts one room into the picture, with who is in it. */
  function enter(set: RoomSet): void {
    if (set !== shown) {
      for (const other of sets) other.root.visible = other === set;
      for (const [kind, lights] of spares) lights.forEach((light, i) => (light.visible = i >= (own.get(set)!.get(kind)?.length ?? 0)));
      shown = set;
      shadowsDone = false;
    }

    if (!now) return;
    const bright = lit.get(set)!;
    M.lampOn.color.setRGB(5, 3.4, 1.7).multiplyScalar(0.03 + bright * 0.97);
    const agentHere = setOf(now.room) === set;
    agent.root.visible = agentSpot.visible = ring.visible = agentHere;
    for (const g of guards) {
      const here = g.room !== undefined && setOf(g.room) === set;
      g.body.root.visible = g.torchBody.visible = g.spot.visible = here;
      g.cone.visible = here && g.room !== "corridor";
      g.torch.intensity = here ? (g.torch.userData.now as number) : 0;
    }
  }

  // Shadow maps are drawn once per frame and shared by the mirror and the main picture. A dark light needs none, but
  // its shader wants a map to be there. The moon shines on a whole room, so its map costs the most, and nothing in its light
  // moves fast: `moon` says whether to draw it.
  function shadows(moon = true) {
    for (const light of shadowy)
      light.shadow.autoUpdate = !light.shadow.map || (light.intensity > 0 && (moon || light instanceof THREE.SpotLight));
    gl.shadowMap.autoUpdate = false;
    gl.shadowMap.needsUpdate = !shadowsDone;
    shadowsDone = true;
  }

  function mirrored() {
    const c = mirror.cam,
      { ground } = shown!;
    c.projectionMatrix.copy(view.projectionMatrix);
    c.position.copy(view.position);
    c.position.y *= -1;
    c.up.set(0, -1, 0);
    const at = look.clone().add(pan);
    at.y *= -1;
    c.lookAt(at);
    c.updateMatrixWorld();
    mirror.mat.value
      .set(0.5, 0, 0, 0.5, 0, 0.5, 0, 0.5, 0, 0, 0.5, 0.5, 0, 0, 0, 1)
      .multiply(c.projectionMatrix)
      .multiply(c.matrixWorldInverse);
    ground.visible = false;
    shadows(false);
    gl.setRenderTarget(mirror.rt);
    gl.clear();
    gl.render(scene, c);
    gl.setRenderTarget(null);
    ground.visible = true;
  }

  /** A guard, and the light of the torch in their hand. */
  function carryTorch(
    { body, torchBody, torch, cone, spot }: (typeof guards)[0],
    g: World["guards"][0],
    a: World["agent"],
    dt: number,
    t: number,
  ) {
    body.root.position.set(g.x, 0, g.z);
    body.root.rotation.y = g.dir;
    body.pose(dt, g.speed / 1.35, 0, { aim: 1, look: g.look });
    spot.position.set(g.x, 0.024, g.z);
    body.root.updateMatrixWorld(true);
    body.armR.c.getWorldPosition(hand);
    fwd.set(Math.sin(g.dir + g.look), 0, Math.cos(g.dir + g.look));
    hand.addScaledVector(fwd, 0.08);
    aim.copy(hand).addScaledVector(fwd, 6);
    aim.y = 0.35 + Math.sin(t * 1.3) * 0.12;
    torchBody.position.copy(hand);
    torchBody.lookAt(aim);
    torch.position.copy(hand).addScaledVector(fwd, 0.2);
    torch.target.position.copy(aim);
    aimAt(cone, torch.position, aim);
    cone.material.uniforms.t!.value = t;
    torch.userData.now = 210 * Math.min(1, 0.16 + Math.hypot(a.x - g.x, a.z - g.z) / 9);
  }

  /** Puts everything where it is at this moment. `dt` is the time since the last picture, in seconds. */
  function update(dt: number, w: World) {
    const t = w.time,
      a = w.agent,
      before = now && setOf(now.room),
      set = setOf(w.room)!;
    now = w;
    red = ease(red, w.alarm ? 1 : w.escape ? 0.7 : 0, 6, dt);
    flick = red > 0.02 && red < 0.67 ? 0.4 + 0.6 * Math.random() : 1;
    agent.root.position.set(a.x, 0, a.z);
    agent.root.rotation.y = a.dir;
    agent.pose(dt, a.speed / 1.7, a.crouch, { work: a.work ? 1 : 0, look: a.speed ? 0 : Math.sin(t * 0.7) * 0.5 });
    agentSpot.position.set(a.x, 0.024, a.z);
    ring.position.set(a.x, 0.03, a.z);
    ghost.visible = ring.material.visible = !w.shot;
    ring.material.opacity = 0.26 + 0.1 * Math.sin(t * 2.2);
    loot.visible = w.escape;
    // A guard this player cannot see is not in the picture at all: nothing here knows where that guard is.
    guards.forEach((figure, i) => {
      const g = w.guards[i];
      figure.room = g?.room;
      if (g) carryTorch(figure, g, a, dt, t);
    });
    ownFeed.position.set(Camera.x, Camera.y, Camera.z);
    away
      .set(...w.camera.aim)
      .sub(ownFeed.position)
      .normalize();
    ownFeed.position.addScaledVector(away, 0.45);
    ownFeed.lookAt(...w.camera.aim);
    frameNo++;
    shadowsDone = false;
    hemi.color.set(0x7c9cc8).lerp(new THREE.Color(0xff3a22), red * 0.8);
    hemi.intensity = 0.32 + 0.18 * red;
    for (const each of sets) {
      const bright = ease(lit.get(each)!, w.alarm ? 0 : w.escape ? 0.45 : each.isLit(w) ? 1 : 0, 9, dt);
      lit.set(each, bright);
      for (const l of each.lamps) {
        l.intensity = bright > 0.01 ? l.userData.power * bright * flick : 0;
      }
      each.sirens.forEach(({ light, cone, dome }, i) => {
        const turn = t * 2.6 + i * 2.4;
        light.intensity = red > 0.01 ? 250 * red : 0;
        light.target.position.set(light.position.x + Math.cos(turn) * 5, 0.9, light.position.z + Math.sin(turn) * 5);
        aimAt(cone, light.position, light.target.position);
        cone.visible = red > 0.03;
        cone.material.uniforms.t!.value = t;
        cone.material.uniforms.p!.value = 0.09 * red;
        dome.material.color.setRGB(0.07 + 9 * red, 0.01 + 0.5 * red, 0.015 + 0.2 * red);
      });
      each.update(w, dt, red, bright);
    }

    const age = t - markAt;
    marker.visible = age < 0.9;
    if (marker.visible) {
      marker.scale.setScalar(1 + age * 0.8);
      marker.material.opacity = 1 - age / 0.9;
    }
    hints.forEach((m, i) => {
      const thing = set.hits.get(w.hints[i] ?? "");
      m.visible = thing !== undefined;
      if (!thing) return;
      const { height } = (thing.geometry as THREE.BoxGeometry).parameters;
      m.position.copy(thing.position);
      m.position.y += height / 2 + 0.22 + Math.sin(t * 2.4 + i) * 0.06;
      m.rotation.y = t * 1.6;
    });

    // Going through a door is a cut: the picture goes dark and comes up in the next room.
    if (before !== set || w.shot?.number !== shotNo) {
      if (before) cut = 1;
      ready = false;
      shotNo = w.shot?.number;
    }
    cut = ease(cut, 0, 5, dt);

    const { frame } = set,
      half = Math.tan((LENS * Math.PI) / 360),
      tall = Math.max(0, Math.min(1, (1.35 - view.aspect) / 0.5)),
      // On a phone held upright the whole room would be tiny: a part of it is shown, and the view goes with the agent.
      part = Math.max(0, Math.min(1, (0.8 - view.aspect) / 0.34)),
      dist = Math.max(frame.high / half, frame.wide / (half * Math.max(0.8, view.aspect))) * (view.aspect < 1.5 ? 0.93 - tall * 0.15 : 1),
      [from, till] = frame.between ?? [-Infinity, Infinity],
      along = Math.min(1, frame.follow + tall * 0.2 + part * 0.5),
      across = 0.08 + tall * 0.16 + part * 0.5;
    look.copy(frame.look);
    dirv.set(0.74, 0.78 + tall * 0.5, 1).normalize();
    pan.lerp(
      aim.set((Math.max(from, Math.min(till, a.x)) - look.x) * along + nudge.x * 0.5, 0, (a.z - look.z) * across),
      ready ? 1 - Math.exp(-dt * 2) : 1,
    );
    const jolt = w.alarm ? Math.exp(-w.alarmFor * 3) * 0.12 : 0;
    view.position.copy(look).add(pan).addScaledVector(dirv, dist);
    view.position.x += nudge.x * 1.6 + Math.sin(t * 60) * jolt;
    view.position.y += nudge.y * 1.2 + Math.cos(t * 53) * jolt;
    fog.near = dist + 6;
    fog.far = dist + 24;
    if (w.shot) {
      const { eye, at, angle, light } = w.shot,
        across = Math.tan((angle * Math.PI) / 360);
      view.position.set(...eye);
      look.set(...at);
      pan.set(0, 0, 0);
      lens(view.aspect < 1 ? (Math.atan(across / view.aspect) * 360) / Math.PI : angle, 0.2);
      const away = view.position.distanceTo(look);
      fog.near = away + 6;
      fog.far = away + 24;
      gl.toneMappingExposure = EXPOSURE * light;
    } else {
      lens(LENS, 8);
      gl.toneMappingExposure = EXPOSURE;
    }
    view.lookAt(look.clone().add(pan));
    view.updateMatrixWorld();
    grade.uniforms.t!.value = quad.material.uniforms.t!.value = t;
    grade.uniforms.cut!.value = cut;
    quad.material.uniforms.bad!.value = red;
    bloom.strength = 0.42 + red * 0.15;
    ready = true;
    enter(set);
  }

  return {
    gl,
    resize,
    update,

    /** Hangs the paintings and numbers the coats as the agent sees them tonight. The hacker's browser is not told. */
    dress(view: Pick<HandsView, "pictures" | "tickets"> | null | undefined) {
      const next = JSON.stringify([view?.pictures, view?.tickets]);
      if (next === hands) return;
      hands = next;
      gallery.repaint(view?.pictures);
      cloakroom.number(view?.tickets ?? []);
    },

    /** Draws the agent's picture. The reflection and the moon's shadows take turns. */
    render() {
      if (frameNo % 2 && !simple) mirrored();
      shadows();
      composer.render();
    },

    /**
     * Leaves out what costs the most: shadows, the reflection in the floors, the glow around the lights and the smooth
     * edges. Everything a player has to see stays.
     */
    simplify(on: boolean) {
      if (on === simple) return;
      simple = on;
      mirror.on.value = on ? 0 : 1;
      bloom.enabled = !on;
      for (const light of shadowy) light.castShadow = !on;
      for (const target of [composer.renderTarget1, composer.renderTarget2]) {
        target.samples = on ? 0 : 4;
        target.dispose();
      }
      resize(width, height, 1);
      shown = undefined;
    },

    /** Builds the shaders of every room ahead of time, so that no new room stutters. */
    async warm() {
      if (!shown) enter(gallery);
      // The shaders for a picture that goes through the composer are not those for one that goes straight to the page.
      gl.setRenderTarget(composer.renderTarget1);
      const built = gl.compileAsync(scene, view);
      gl.setRenderTarget(null);
      await built.catch(() => {});
    },

    /** Draws one of the three security cameras into a corner of the canvas, and copies it from there. */
    feed(i: number, target: CanvasRenderingContext2D) {
      const [set, cam] = feeds[i]!;
      enter(set);
      shadows();
      gl.setRenderTarget(feedRT);
      gl.clear();
      gallery.camHead.visible = i !== 0;
      mirror.on.value = 0;
      gl.render(scene, cam);
      mirror.on.value = simple ? 0 : 1;
      gallery.camHead.visible = true;
      gl.setRenderTarget(null);
      const pr = gl.getPixelRatio(),
        h = 240;
      gl.setViewport(0, 0, 320 / pr, h / pr);
      gl.render(qScene, qCam);
      gl.setViewport(0, 0, width, height);
      target.drawImage(canvas, 0, canvas.height - h, 320, h, 0, 0, 320, h);
    },

    /**
     * What is under a point of the picture, from -1 to 1 across and up: a thing or a way out by its name, and the place on
     * the floor.
     */
    pick(nx: number, ny: number): { name: string | undefined; x: number; z: number } {
      ray.setFromCamera(new THREE.Vector2(nx, ny), view);
      const [first] = shown ? ray.intersectObjects([...shown.hits.values()], false) : [];
      const o = ray.ray.origin,
        d = ray.ray.direction,
        k = -o.y / d.y;
      const name = first && [...shown!.hits].find(([, mesh]) => mesh === first.object)?.[0];
      return { name, x: o.x + d.x * k, z: o.z + d.z * k };
    },

    /** Shows for a moment where the agent was sent. */
    mark(x: number, z: number, t: number) {
      marker.position.x = x;
      marker.position.z = z;
      markAt = t;
    },
    /** Leans the view a little towards the pointer. */
    nudge(x: number, y: number) {
      nudge.x = x;
      nudge.y = y;
    },
    /** How sharp the picture is, 1 at most. */
    scale: () => scale,
  };
}
