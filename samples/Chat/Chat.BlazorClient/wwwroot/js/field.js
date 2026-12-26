// What is behind the page: a field of digits at night, with a circle of light for each of the user's chats. The members
// of the open chat stand around its circle, inside while they have the chat open and outside while they do not. Each
// message is a ring on the tower in the middle, and a light that goes from its sender to the room and on to the others.
// The page tells it what to show through the functions at the end. It is WebGL 2 without a library, and the page works
// without it: the names of the members are then a list.

const ROOMS = 12;
const WAVES = 6;
const LIGHTS = 900; // at most this many lights in one picture
const PARTS = 10; // the numbers for each light
const RADIUS = 2.6;
const TOWER = 24;
const FLOOR = 0.22; // from one ring of the tower to the next
const LENS = 1 / Math.tan(0.35);
const UNREAD = [1, 0.37, 0.68];
const LAMP = [0.17, 1, 0.64];
const QUIET = [0.29, 0.62, 1];

const [GLOW, BEAM, RING] = [0, 1, 2];

const groundVertex = `#version 300 es
void main() { gl_Position = vec4(vec2(gl_VertexID & 1, gl_VertexID >> 1) * 4. - 1., 0., 1.); }`;

const groundFragment = `#version 300 es
precision highp float;
uniform vec2 uSize, uShift;
uniform vec3 uEye, uRight, uUp, uAhead;
uniform float uTime, uAway;
uniform sampler2D uDigits;
uniform vec4 uRooms[${ROOMS}]; // x, z, radius, how bright
uniform vec3 uTints[${ROOMS}];
uniform vec4 uWaves[${WAVES}]; // x, z, age in seconds, how far it goes
out vec4 colour;

float chance(vec2 p) {
  p = fract(p * vec2(123.34, 456.21));
  p += dot(p, p + 45.32);
  return fract(p.x * p.y);
}
float smoothChance(vec2 p) {
  vec2 i = floor(p), f = fract(p);
  f = f * f * (3. - 2. * f);
  return mix(mix(chance(i), chance(i + vec2(1, 0)), f.x), mix(chance(i + vec2(0, 1)), chance(i + 1.), f.x), f.y);
}
void main() {
  vec2 at = gl_FragCoord.xy / uSize * 2. - 1. - uShift;
  vec3 ray = normalize(uAhead + uRight * at.x * uSize.x / uSize.y / ${LENS.toFixed(4)} + uUp * at.y / ${LENS.toFixed(4)});
  vec3 night = vec3(.010, .017, .052) + vec3(.02, .06, .16) * exp(-abs(ray.y + .02) * 9.);
  colour = vec4(night, 1.);
  float t = -uEye.y / min(ray.y, -.004);
  vec2 p = uEye.xz + ray.xz * t;
  vec2 cell = p / vec2(.30, .42);
  float blur = max(fwidth(cell.x), fwidth(cell.y));
  if (ray.y > -.004) { return; }

  float lit = 0.;
  vec3 tint = vec3(0.), lines = vec3(0.);
  float thin = max(.035, t * .0022);
  for (int i = 0; i < ${ROOMS}; i++) {
    vec4 room = uRooms[i];
    if (room.w <= 0.) { continue; }
    float d = distance(p, room.xy), edge = d - room.z;
    lines += uTints[i] * room.w * (exp(-pow(edge / thin, 2.)) + .22 * exp(-abs(edge) * 3.2) + .10 * exp(-pow((edge - room.z * .42) / thin, 2.)));
    float near = room.w * (.75 * smoothstep(room.z * 1.05, room.z * .3, d) + .5 * exp(-max(edge, 0.) * .55));
    lit += near;
    tint += uTints[i] * near;
  }
  for (int i = 0; i < ${WAVES}; i++) {
    vec4 wave = uWaves[i];
    if (wave.w <= 0.) { continue; }
    float d = distance(p, wave.xy), k = (d - wave.z * 7.) / .55;
    float hit = exp(-k * k) * smoothstep(wave.w, wave.w * .3, d);
    lit += hit * 1.3;
    tint += vec3(.30, .80, 1.) * hit * 1.3;
  }

  // Each row of digits moves at its own pace, and brightness runs along it like traffic on a line.
  vec2 id = floor(cell);
  float row = chance(vec2(id.y, 7.)), run = cell.x + uTime * (1.2 + 5. * row) * (row > .5 ? 1. : -1.);
  float traffic = pow(smoothChance(vec2(run * .11, id.y * 3.7)), 5.) * 1.9;
  float swell = smoothChance(p * .13 + uTime * .05);
  float which = step(.5, chance(id + floor(uTime * .35 + chance(id) * 9.)));
  vec2 in_ = fract(cell);
  float digit = textureLod(uDigits, vec2((which + clamp(in_.x, .03, .97)) * .5, in_.y), 0.).r;
  digit = mix(digit, .24, smoothstep(.22, .75, blur));
  float power = .10 + .34 * swell * swell + traffic + lit * .8;
  vec3 ink = mix(vec3(.10, .34, .95), vec3(.35, .85, 1.), min(1., traffic));
  ink = mix(ink, tint / max(lit, .001), min(1., lit * 1.3));
  float fog = exp(-pow(t * .021, 1.7));
  vec3 sum = night + (ink * digit * power + lines) * fog;
  float grey = dot(sum, vec3(.3, .5, .2));
  colour = vec4(mix(sum, vec3(grey * .55, grey * .62, grey * .8), uAway), 1.);
}`;

const lightVertex = `#version 300 es
layout(location = 0) in vec4 aPlace; // x, y, z, and what it is
layout(location = 1) in vec2 aSize;
layout(location = 2) in vec4 aColour;
uniform vec2 uSize, uShift;
uniform vec3 uEye, uRight, uUp, uAhead;
out vec2 vAt;
out vec4 vColour;
flat out vec2 vWhat;
void main() {
  vec2 at = vec2(gl_VertexID & 1, gl_VertexID >> 1) * 2. - 1.;
  vec3 p = aPlace.xyz;
  if (aPlace.w < .5) { p += (uRight * at.x + uUp * at.y) * aSize.x; }
  else if (aPlace.w < 1.5) { p += uRight * at.x * aSize.x + vec3(0., (at.y * .5 + .5) * aSize.y, 0.); }
  else { p.xz += at * aSize.x; }
  vec3 d = p - uEye;
  float z = dot(d, uAhead);
  gl_Position = z < .3 ? vec4(2., 2., 2., 1.)
    : vec4(dot(d, uRight) * ${LENS.toFixed(4)} * uSize.y / uSize.x + uShift.x * z, dot(d, uUp) * ${LENS.toFixed(4)} + uShift.y * z, 0., z);
  vAt = at;
  vColour = aColour;
  vWhat = vec2(aPlace.w, aSize.y);
}`;

const lightFragment = `#version 300 es
precision highp float;
in vec2 vAt;
in vec4 vColour;
flat in vec2 vWhat;
uniform float uAway;
out vec4 colour;
void main() {
  float r = length(vAt), a;
  vec3 ink = vColour.rgb;
  if (vWhat.x < .5) {
    float core = exp(-r * r * 26.);
    a = core + .30 * exp(-r * r * 5.);
    ink = mix(ink, vec3(1.), core * .75);
    a *= smoothstep(1., .7, r);
  } else if (vWhat.x < 1.5) {
    float up = vAt.y * .5 + .5, across = abs(vAt.x);
    a = (exp(-across * across * 40.) + .28 * exp(-across * across * 6.)) * (1. - up) * smoothstep(0., .04, up);
  } else {
    // A ring with gaps, so that it can be seen to turn. The size's second number is where it starts.
    float turn = atan(vAt.y, vAt.x) + vWhat.y;
    float soft = fwidth(r) * 1.2;
    float gaps = smoothstep(-.55, -.45, sin(turn * 3.)) * .75 + .25;
    a = smoothstep(1., 1. - soft, r) * smoothstep(.74 - soft, .74 + soft, r) * gaps + .10 * smoothstep(1., .2, r);
  }
  float grey = dot(ink, vec3(.3, .5, .2));
  colour = vec4(mix(ink, vec3(grey * .6), uAway) * a * vColour.a, 0.);
}`;

const still = matchMedia("(prefers-reduced-motion: reduce)").matches;
const chats = new Map(); // chat id: { slot, title, unread, glow, seen }
const people = new Map(); // name: { colour, state, angle, reach, light, flash }
const rings = new Map(); // message id: { colour, size, y, born }
let open = null; // the open chat: { id, me }
let away = false;
let flights = []; // messages on their way
let waves = [];
let canvas = null;
let gl = null;
let ground = null;
let lights = null;
let numbers = null;
let clock = 0;
let ratio = 1;
let slow = 0;
let last = 0;
let greyed = 0;
let nextWave = 0;
const camera = { x: 0, z: 0, far: 26, pitch: 0.62, shiftX: 0, shiftY: 0, right: [1, 0, 0], up: [0, 1, 0], ahead: [0, 0, -1], eye: [0, 9, 9], set: false };

function program(vertex, fragment) {
  const made = gl.createProgram();
  for (const [kind, text] of [[gl.VERTEX_SHADER, vertex], [gl.FRAGMENT_SHADER, fragment]]) {
    const shader = gl.createShader(kind);
    gl.shaderSource(shader, text);
    gl.compileShader(shader);
    gl.attachShader(made, shader);
  }
  gl.linkProgram(made);
  if (!gl.getProgramParameter(made, gl.LINK_STATUS) && !gl.isContextLost()) {
    throw new Error([...gl.getAttachedShaders(made)].map((shader) => gl.getShaderInfoLog(shader)).join("\n") || gl.getProgramInfoLog(made));
  }
  const places = {};
  return { made, at: (name) => (places[name] ??= gl.getUniformLocation(made, name)) };
}

function prepare() {
  ground = program(groundVertex, groundFragment);
  lights = program(lightVertex, lightFragment);

  const picture = document.createElement("canvas");
  picture.width = 128;
  picture.height = 64;
  const pen = picture.getContext("2d");
  pen.fillStyle = "#fff";
  pen.font = "600 56px ui-monospace, Consolas, monospace";
  pen.textAlign = "center";
  pen.textBaseline = "middle";
  pen.fillText("0", 32, 34);
  pen.fillText("1", 96, 34);
  gl.bindTexture(gl.TEXTURE_2D, gl.createTexture());
  gl.pixelStorei(gl.UNPACK_FLIP_Y_WEBGL, true);
  gl.texImage2D(gl.TEXTURE_2D, 0, gl.RGBA, gl.RGBA, gl.UNSIGNED_BYTE, picture);
  gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_MIN_FILTER, gl.LINEAR);
  gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_WRAP_S, gl.CLAMP_TO_EDGE);
  gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_WRAP_T, gl.CLAMP_TO_EDGE);

  numbers = new Float32Array(LIGHTS * PARTS);
  gl.bindVertexArray(gl.createVertexArray());
  gl.bindBuffer(gl.ARRAY_BUFFER, gl.createBuffer());
  gl.bufferData(gl.ARRAY_BUFFER, numbers.byteLength, gl.DYNAMIC_DRAW);
  for (const [place, size, from] of [[0, 4, 0], [1, 2, 4], [2, 4, 6]]) {
    gl.enableVertexAttribArray(place);
    gl.vertexAttribPointer(place, size, gl.FLOAT, false, PARTS * 4, from * 4);
    gl.vertexAttribDivisor(place, 1);
  }
}

/** Where a chat's circle is. The first one is in the middle, and the others are around it. */
function spot(slot) {
  const angle = slot * 2.4 + 0.6;
  const reach = 8.6 * Math.sqrt(slot);
  return { x: Math.sin(angle) * reach, z: Math.cos(angle) * reach };
}

function ease(now, to, speed, step) {
  return still || !camera.set ? to : now + (to - now) * (1 - Math.exp(-speed * step));
}

function middle() {
  const chat = open && chats.get(open.id);
  if (chat) {
    return spot(chat.slot);
  }
  const all = [...chats.values()].map((other) => spot(other.slot));
  const mean = (axis) => all.reduce((sum, at) => sum + at[axis], 0) / Math.max(1, all.length);
  return { x: mean("x"), z: mean("z") };
}

/** How far from the middle there is something to see. */
function reachOfAll() {
  if (open) {
    return RADIUS * 1.7;
  }
  const centre = middle();
  return Math.max(7, ...[...chats.values()].map(({ slot }) => Math.hypot(spot(slot).x - centre.x, spot(slot).z - centre.z) + 2.5));
}

function stand(person) {
  const centre = middle();
  return { x: centre.x + Math.sin(person.angle) * person.reach, z: centre.z + Math.cos(person.angle) * person.reach };
}

/** The part of the window that the page leaves free, in which the open room is shown. */
function stage() {
  const box = document.getElementById("stage")?.getBoundingClientRect();
  if (box && box.width > 40 && box.height > 40) {
    return box;
  }
  const left = innerWidth > 1000 ? innerWidth * 0.4 : 0; // beside the sign-in
  return { left, top: 0, width: innerWidth - left, height: innerHeight };
}

function aim(step) {
  const box = stage();
  const centre = middle();
  const reach = reachOfAll();
  const fits = Math.min(box.width * 0.5 / reach, box.height * 0.5 / (open ? 4.4 : reach * 0.75));
  const far = Math.min(48, Math.max(9, LENS * innerHeight / 2 / fits));
  const shiftX = (box.left + box.width / 2) / innerWidth * 2 - 1;
  const shiftY = 1 - (box.top + box.height * (open ? 0.6 : 0.5)) / innerHeight * 2;
  const speed = 2.6;
  camera.x = ease(camera.x, centre.x, speed, step);
  camera.z = ease(camera.z, centre.z, speed, step);
  camera.far = ease(camera.far, far, speed, step);
  camera.shiftX = ease(camera.shiftX, shiftX, speed * 2, step);
  camera.shiftY = ease(camera.shiftY, shiftY, speed * 2, step);
  camera.set = true;
  const yaw = 0.5 + (still ? 0 : Math.sin(clock * 0.11) * 0.16);
  const [sy, cy, sp, cp] = [Math.sin(yaw), Math.cos(yaw), Math.sin(camera.pitch), Math.cos(camera.pitch)];
  camera.eye = [camera.x + sy * cp * camera.far, sp * camera.far, camera.z + cy * cp * camera.far];
  camera.ahead = [-sy * cp, -sp, -cy * cp];
  camera.right = [cy, 0, -sy];
  camera.up = [-sy * sp, cp, -cy * sp];
}

/** Where a place in the field is on the screen, in CSS pixels, or null when it is behind the camera. */
function project(x, y, z) {
  const d = [x - camera.eye[0], y - camera.eye[1], z - camera.eye[2]];
  const dot = (a) => a[0] * d[0] + a[1] * d[1] + a[2] * d[2];
  const depth = dot(camera.ahead);
  if (depth < 0.3) {
    return null;
  }
  const px = dot(camera.right) * LENS * innerHeight / innerWidth / depth + camera.shiftX;
  const py = dot(camera.up) * LENS / depth + camera.shiftY;
  return { x: (px + 1) / 2 * innerWidth, y: (1 - py) / 2 * innerHeight };
}

let count = 0;
function light(what, x, y, z, width, height, colour, strength) {
  if (count < LIGHTS && strength > 0.004) {
    numbers.set([x, y, z, what, width, height, colour[0], colour[1], colour[2], strength], count++ * PARTS);
  }
}

/** A row of small lights in an arc from one place to another. The ones that a message has just passed are brighter. */
function thread(a, b, high, colour, strength, message = -1) {
  const steps = 16;
  for (let i = 0; i <= steps; i++) {
    const k = i / steps;
    const behind = message - k;
    const passed = behind >= 0 && behind < 0.45 ? 1 - behind / 0.45 : 0;
    light(GLOW, a.x + (b.x - a.x) * k, a.y + (b.y - a.y) * k + Math.sin(k * Math.PI) * high, a.z + (b.z - a.z) * k,
      0.07 + passed * 0.16, 0, colour, strength + passed);
  }
}

function towerTop() {
  const centre = middle();
  return { x: centre.x, y: 0.5 + rings.size * FLOOR, z: centre.z };
}

function collect(step) {
  count = 0;
  const centre = middle();
  const top = towerTop();

  // Dust, so that there is air above the ground.
  for (let i = 0; i < 70; i++) {
    const a = i * 2.4, r = 3 + (i * 7.7) % 21;
    light(GLOW, camera.x + Math.sin(a) * r, 0.4 + (i * 1.37) % 5 + Math.sin(clock * 0.3 + i) * 0.3, camera.z + Math.cos(a) * r, 0.05, 0, QUIET, 0.34);
  }

  let level = 0;
  for (const ring of rings.values()) {
    const height = 0.35 + level++ * FLOOR;
    ring.y = ease(ring.y, height, 9, step);
    const age = clock - ring.born;
    const fresh = Math.max(0, 1 - age / 1.6);
    const old = level / rings.size;
    light(RING, centre.x, ring.y, centre.z, ring.size * (1 + fresh * 0.25), ring.turn + (still ? 0 : clock * ring.speed), ring.colour, 0.5 + 0.4 * old + fresh * 0.9);
  }
  if (open) {
    light(BEAM, centre.x, 0, centre.z, 0.5, 6.5, LAMP, 0.28);
  }

  for (const person of people.values()) {
    const here = person.state === "here";
    person.reach = ease(person.reach, person.state === "out" ? RADIUS * 1.46 : RADIUS, 3, step);
    person.light = ease(person.light, here ? 1 : person.state === "lost" ? 0.4 : 0.12, 4, step);
    person.flash = Math.max(0, person.flash - step * 1.4);
    const blink = person.state === "lost" && !still ? 0.5 + 0.5 * Math.sin(clock * 7) : 1;
    const strength = person.light * blink + person.flash * 0.8;
    const at = stand(person);
    light(BEAM, at.x, 0, at.z, 0.42, 3.1, person.colour, strength * 0.9);
    light(GLOW, at.x, 0.9, at.z, 0.5 + person.flash * 0.5, 0, person.colour, 0.25 + strength * 0.9);
    light(RING, at.x, 0.02, at.z, 0.42, clock * 0.4, person.colour, 0.25 + strength * 0.6);
    thread({ ...at, y: 0.9 }, top, 0.5, person.colour, here ? 0.22 : 0.05);
  }

  flights = flights.filter((flight) => clock - flight.born < 2.4);
  for (const flight of flights) {
    const age = clock - flight.born;
    if (flight.room !== open?.id) {
      // News from a chat that is not open: from its circle to the user.
      const chat = chats.get(flight.room);
      const me = people.get(open?.me);
      if (chat) {
        const from = spot(chat.slot);
        const to = me ? { ...stand(me), y: 0.9 } : { x: camera.eye[0], y: 1, z: camera.eye[2] };
        thread({ x: from.x, y: 0.2, z: from.z }, to, 2.6, UNREAD, 0.03, age / 1.3);
      }
      continue;
    }

    const sender = people.get(flight.from);
    if (sender && age < 0.9) {
      const k = Math.min(1, age / 0.5);
      const from = stand(sender);
      thread({ ...from, y: 0.9 }, top, 0.9, sender.colour, 0, age / 0.5);
      if (age < 0.5) {
        light(GLOW, from.x + (top.x - from.x) * k, 0.9 + (top.y - 0.9) * k + Math.sin(k * Math.PI) * 0.9, from.z + (top.z - from.z) * k, 0.8, 0, sender.colour, 1.2);
      }
    }
    if (age > 0.5) {
      for (const [name, person] of people) {
        if (name !== flight.from) {
          const here = person.state === "here";
          const k = (age - 0.5) / (here ? 0.5 : 1.1);
          thread(top, { ...stand(person), y: 0.9 }, 0.9, here ? person.colour : UNREAD, 0, k);
          if (k >= 1 && !flight.landed.has(name)) {
            flight.landed.add(name);
            person.flash = here ? 1 : 0.5;
          }
        }
      }
    }
  }
}

function draw(step) {
  const box = canvas.getBoundingClientRect();
  const width = Math.max(1, Math.round(box.width * ratio));
  const height = Math.max(1, Math.round(box.height * ratio));
  if (canvas.width !== width || canvas.height !== height) {
    canvas.width = width;
    canvas.height = height;
  }

  aim(step);
  collect(step);
  greyed = ease(greyed, away ? 1 : 0, 5, step);
  gl.viewport(0, 0, width, height);

  const rooms = new Float32Array(ROOMS * 4);
  const tints = new Float32Array(ROOMS * 3);
  let used = 0;
  for (const [id, chat] of chats) {
    chat.glow = ease(chat.glow, id === open?.id ? 1 : chat.unread > 0 ? 0.95 : 0.42, 4, step);
    if (used < ROOMS) {
      const at = spot(chat.slot);
      const beat = chat.unread > 0 && id !== open?.id && !still ? 0.75 + 0.25 * Math.sin(clock * 3.2) : 1;
      rooms.set([at.x, at.z, id === open?.id ? RADIUS : 1.7, chat.glow * beat], used * 4);
      tints.set(id === open?.id ? LAMP : chat.unread > 0 ? UNREAD : QUIET, used++ * 3);
    }
  }
  if (used === 0 && document.querySelector(".login")) {
    // Nobody has signed in: a few circles, and now and then a wave from one of them.
    for (let i = 1; i < 8; i++) {
      const at = spot(i);
      rooms.set([at.x, at.z, 1.7, 0.5], used * 4);
      tints.set(i % 3 === 1 ? LAMP : QUIET, used++ * 3);
    }
    if (!still && clock > nextWave) {
      nextWave = clock + 0.9;
      waves.push({ ...spot(1 + Math.floor(Math.random() * 7)), born: clock, far: 6 });
    }
  }
  waves = waves.filter((wave) => clock - wave.born < 2.2);
  const rippled = new Float32Array(WAVES * 4);
  waves.slice(-WAVES).forEach((wave, i) => rippled.set([wave.x, wave.z, clock - wave.born, clock > wave.born ? wave.far : 0], i * 4));

  gl.disable(gl.BLEND);
  for (const pass of [ground, lights]) {
    gl.useProgram(pass.made);
    gl.uniform2f(pass.at("uSize"), width, height);
    gl.uniform2f(pass.at("uShift"), camera.shiftX, camera.shiftY);
    gl.uniform3fv(pass.at("uEye"), camera.eye);
    gl.uniform3fv(pass.at("uRight"), camera.right);
    gl.uniform3fv(pass.at("uUp"), camera.up);
    gl.uniform3fv(pass.at("uAhead"), camera.ahead);
    gl.uniform1f(pass.at("uAway"), greyed);
    if (pass === ground) {
      gl.uniform1f(pass.at("uTime"), still ? 12 : clock % 3600);
      gl.uniform4fv(pass.at("uRooms"), rooms);
      gl.uniform3fv(pass.at("uTints"), tints);
      gl.uniform4fv(pass.at("uWaves"), rippled);
      gl.drawArrays(gl.TRIANGLES, 0, 3);
    } else {
      gl.enable(gl.BLEND);
      gl.blendFunc(gl.ONE, gl.ONE);
      gl.bufferSubData(gl.ARRAY_BUFFER, 0, numbers, 0, count * PARTS);
      gl.drawArraysInstanced(gl.TRIANGLE_STRIP, 0, 4, count);
    }
  }
  label();
}

/** Puts the names where the people and the rooms are. The names of the people are the page's own list. */
function label() {
  const names = [];
  const box = stage();
  for (const seat of document.querySelectorAll("#seats [data-seat]")) {
    const person = people.get(seat.dataset.seat);
    if (person) {
      const { x, z } = stand(person);
      const at = project(x, person.state === "here" ? 2.5 : 1.5, z);
      if (at) {
        // A name near the edge moves in, so that all of it can be read.
        const half = seat.scrollWidth / 2 + 8;
        at.x = Math.min(box.left + box.width - half, Math.max(box.left + half, at.x));
        names.push(at);
        seat.style.transform = `translate(${at.x.toFixed(1)}px, ${at.y.toFixed(1)}px)`;
      }
    }
  }

  const signs = document.getElementById("signs");
  for (const [id, chat] of chats) {
    const { x, z } = spot(chat.slot);
    const at = id === open?.id ? null : project(x + 0.9, 0, z + 1.7);
    const half = chat.sign.offsetWidth / 2;
    const free = at && at.x > box.left + half && at.x < box.left + box.width - half && at.y > box.top + 60 && at.y < box.top + box.height - 40
      && !names.some((name) => Math.abs(name.x - at.x) < half + 60 && Math.abs(name.y - 20 - at.y) < 50);
    chat.sign.hidden = !free;
    if (free) {
      chat.sign.style.transform = `translate(${at.x.toFixed(1)}px, ${at.y.toFixed(1)}px) translateX(-50%)`;
    }
    if (chat.sign.parentNode !== signs) {
      signs?.append(chat.sign);
    }
  }
}

function frame(now) {
  requestAnimationFrame(frame);
  const passed = now - last;
  // A computer that cannot keep up gets fewer points, and then fewer pictures, so that the chat itself stays quick.
  if (slow > 40 && ratio <= 0.4 && passed < 160) {
    return;
  }
  last = now;
  if (passed < 400) {
    slow = slow * 0.92 + passed * 0.08;
    if (slow > 40 && ratio > 0.4) {
      ratio = Math.max(0.4, ratio * 0.75);
      slow = 24;
    }
  }
  if (gl.isContextLost()) {
    return;
  }
  // The first picture's time can be a little before the start.
  const step = Math.min(0.1, Math.max(0, passed / 1000));
  clock += step;
  draw(step);
}

function rgb(hex) {
  return [1, 3, 5].map((from) => parseInt(hex.slice(from, from + 2), 16) / 255);
}

/** Starts drawing on the page's canvas. Does nothing where WebGL 2 is not available. */
export function start() {
  canvas = document.getElementById("field");
  gl = canvas?.getContext("webgl2", { alpha: false, antialias: false, powerPreference: "high-performance" }) ?? null;
  if (!gl) {
    return;
  }
  ratio = Math.min(devicePixelRatio || 1, 2);
  prepare();
  canvas.addEventListener("webglcontextlost", (event) => event.preventDefault());
  canvas.addEventListener("webglcontextrestored", prepare);
  document.documentElement.classList.add("lit");
  last = performance.now();
  requestAnimationFrame(frame);
}

/** Shows a circle for each chat: { id, title, unread }. A chat keeps its place for as long as the page is open. */
export function showChats(list) {
  const ids = new Set(list.map((chat) => chat.id));
  for (const [id, chat] of chats) {
    if (!ids.has(id) && id !== open?.id) {
      chat.sign.remove();
      chats.delete(id);
    }
  }
  for (const { id, title, unread } of list) {
    const chat = place(id);
    chat.unread = unread;
    chat.sign.textContent = unread > 0 ? `${title} · ${unread}` : title;
    chat.sign.classList.toggle("unread", unread > 0);
  }
}

function place(id) {
  let chat = chats.get(id);
  if (!chat) {
    const taken = new Set([...chats.values()].map((other) => other.slot));
    let slot = 0;
    while (taken.has(slot)) {
      slot++;
    }
    const sign = document.createElement("span");
    sign.hidden = true;
    chat = { slot, unread: 0, glow: 0, sign };
    chats.set(id, chat);
  }
  return chat;
}

/** Shows the open chat, or none: { id, me, people: [{ name, colour, state }], messages: [{ id, colour, length }] }. */
export function showRoom(room) {
  if (room?.id !== open?.id) {
    people.clear();
    rings.clear();
    flights = [];
  }
  const first = rings.size === 0;
  open = room && { id: room.id, me: room.me };
  if (!room) {
    return;
  }

  place(room.id);
  const names = new Set(room.people.map((person) => person.name));
  for (const name of people.keys()) {
    if (!names.has(name)) {
      people.delete(name);
    }
  }

  // The user stands in front, on the left, and the others around the rest of the circle.
  const others = room.people.filter((person) => person.name !== room.me);
  for (const { name, colour, state } of room.people) {
    const turn = name === room.me ? 0 : Math.PI + (others.findIndex((other) => other.name === name) - (others.length - 1) / 2) * Math.min(1.1, 4.9 / others.length);
    const known = people.get(name) ?? { reach: RADIUS * 1.46, light: 0, flash: 0 };
    people.set(name, Object.assign(known, { colour: rgb(colour), state, angle: 0.5 - 0.85 + turn }));
  }

  const shown = room.messages.slice(-TOWER);
  const ids = new Set(shown.map((message) => message.id));
  for (const id of rings.keys()) {
    if (!ids.has(id)) {
      rings.delete(id);
    }
  }
  const before = new Map(rings);
  rings.clear();
  shown.forEach(({ id, colour, length }, i) => rings.set(id, before.get(id) ?? {
    colour: rgb(colour),
    size: 0.62 + Math.min(1, length / 140) * 0.75,
    turn: (id * 1.7) % 6.28,
    speed: 0.12 + ((id * 0.37) % 1) * 0.3,
    y: first ? 0 : 0.35 + i * FLOOR + 2.6,
    born: first ? clock - 9 : clock,
  }));
}

/** A message came in: it goes from its sender through the room to everyone else. */
export function hear(id, from) {
  if (!gl || still || document.hidden) {
    return;
  }
  const chat = chats.get(id);
  if (chat) {
    flights.push({ room: id, from, born: clock, landed: new Set() });
    waves.push({ ...spot(chat.slot), born: clock + (id === open?.id ? 0.5 : 0), far: id === open?.id ? 9 : 5 });
  }
}

/** Without a connection the last picture stays, without its colours. */
export function showAway(value) {
  away = value;
}
