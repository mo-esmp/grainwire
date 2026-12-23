// Makes the two map files of the sample from what fetch.mjs read. Usage: node pack.mjs <folder with city.json and buildings.json>
//
// amsterdam.json has the streets, the water, the parks and the rails; the server finds ways through it and the page draws
// it. buildings.json has the outlines of the houses, for the page alone. README.md describes both.
import { readFile, writeFile } from "node:fs/promises";
import { join } from "node:path";

const from = process.argv[2] ?? ".";
const here = import.meta.dirname;
const city = JSON.parse(await readFile(join(from, "city.json"), "utf8"));
const { buildings } = JSON.parse(await readFile(join(from, "buildings.json"), "utf8"));
const { box } = city;
const scale = 100_000;
const width = Math.round((box.east - box.west) * scale);
const height = Math.round((box.north - box.south) * scale);
const metresX = (111_320 * Math.cos((((box.south + box.north) / 2) * Math.PI) / 180)) / scale;
const metresY = 111_320 / scale;

const pairs = (flat) => Array.from({ length: flat.length / 2 }, (_, i) => [flat[2 * i], flat[2 * i + 1]]);
const same = (a, b) => a[0] === b[0] && a[1] === b[1];
const inside = ([x, y]) => x >= 0 && y >= 0 && x <= width && y <= height;
const area = (ring) => Math.abs(ring.reduce((sum, [x, y], i) => {
  const [u, v] = ring[(i + 1) % ring.length];
  return sum + (x * v - u * y);
}, 0) / 2) * metresX * metresY;

/** Leaves out points that change a line by less than `metres` (Douglas and Peucker). */
function simplify(points, metres) {
  if (points.length < 3) return points;
  const [a, z] = [points[0], points.at(-1)];
  const dx = (z[0] - a[0]) * metresX;
  const dy = (z[1] - a[1]) * metresY;
  const length = Math.hypot(dx, dy);
  let far = 0;
  let at = 0;
  for (let i = 1; i < points.length - 1; i++) {
    const px = (points[i][0] - a[0]) * metresX;
    const py = (points[i][1] - a[1]) * metresY;
    const off = length === 0 ? Math.hypot(px, py) : Math.abs(px * dy - py * dx) / length;
    if (off > far) [far, at] = [off, i];
  }
  if (far <= metres) return [a, z];
  return [...simplify(points.slice(0, at + 1), metres).slice(0, -1), ...simplify(points.slice(at), metres)];
}

/** Cuts a ring to the box (Sutherland and Hodgman). */
function clip(ring) {
  const sides = [
    [(p) => p[0] >= 0, (a, b) => [0, a[1] + ((0 - a[0]) / (b[0] - a[0])) * (b[1] - a[1])]],
    [(p) => p[0] <= width, (a, b) => [width, a[1] + ((width - a[0]) / (b[0] - a[0])) * (b[1] - a[1])]],
    [(p) => p[1] >= 0, (a, b) => [a[0] + ((0 - a[1]) / (b[1] - a[1])) * (b[0] - a[0]), 0]],
    [(p) => p[1] <= height, (a, b) => [a[0] + ((height - a[1]) / (b[1] - a[1])) * (b[0] - a[0]), height]],
  ];
  let out = ring;
  for (const [ok, cut] of sides) {
    const cutRing = [];
    for (const [i, point] of out.entries()) {
      const before = out.at(i - 1);
      if (ok(point) !== ok(before)) cutRing.push(cut(before, point));
      if (ok(point)) cutRing.push(point);
    }
    out = cutRing;
  }
  return out.map(([x, y]) => [Math.round(x), Math.round(y)]);
}

/** Joins pieces of a border end to end into closed rings. A piece that does not close is closed with a straight line. */
function rings(lines) {
  const open = lines.map(pairs).filter((line) => line.length > 1);
  const closed = [];
  while (open.length > 0) {
    let ring = open.pop();
    while (!same(ring[0], ring.at(-1))) {
      const i = open.findIndex((line) => same(line[0], ring.at(-1)) || same(line.at(-1), ring.at(-1)));
      if (i < 0) break;
      const [next] = open.splice(i, 1);
      ring = [...ring, ...(same(next[0], ring.at(-1)) ? next : next.toReversed()).slice(1)];
    }
    if (ring.length > 3) closed.push(same(ring[0], ring.at(-1)) ? ring.slice(0, -1) : ring);
  }
  return closed;
}

/** The first point, then the way from each point to the next: small numbers, which compress well. */
function steps(points) {
  let [x, y] = [0, 0];
  return points.flatMap((point) => {
    const step = [point[0] - x, point[1] - y];
    [x, y] = point;
    return step;
  });
}

const tidy = (ring, metres) => {
  const cut = clip(ring);
  if (cut.length < 3) return [];
  const out = simplify([...cut, cut[0]], metres).slice(0, -1);
  return out.length > 2 ? out : [];
};

// ---- streets: [kind, flags, name, node, node, ...]

const kinds = ["major", "street", "quiet", "foot", "cycle"];
const kindOf = (kind) => (/^(motorway|trunk|primary|secondary)/.test(kind) ? 0 : /^(tertiary|unclassified)/.test(kind) ? 1 : /^(pedestrian)/.test(kind) ? 3 : kind === "cycleway" ? 4 : 2);
const names = [""];
const nodes = [];
const nodeAt = new Map();
const shared = new Map();
for (const { nodes: ids } of city.roads) for (const id of ids) shared.set(id, (shared.get(id) ?? 0) + 1);

const streets = [];
for (const road of city.roads) {
  const line = pairs(road.line).map((point, i) => ({ point, id: road.nodes[i] }));
  if (line.length !== road.nodes.length) continue;
  const noBicycles = /^(motorway|trunk)/.test(road.kind) || ["no", "use_sidepath", "dismount"].includes(road.bicycle) || (road.tunnel === "yes" && road.kind !== "cycleway" && !road.bicycle);
  const flags = (road.oneway === "yes" && road.bicycleOneway !== "no" ? 1 : 0)
    + (road.bridge && road.bridge !== "no" ? 2 : 0) + (noBicycles ? 4 : 0) + (road.tunnel && road.tunnel !== "no" && road.tunnel !== "building_passage" ? 8 : 0);
  let name = road.name ? names.indexOf(road.name) : 0;
  if (name < 0) name = names.push(road.name) - 1;

  // Runs inside the box. A point where no other street begins or crosses goes when the line stays straight without it.
  let run = [];
  const end = () => {
    if (run.length > 1) {
      const keep = [];
      let since = [run[0]];
      for (const step of run.slice(1)) {
        since.push(step);
        if (shared.get(step.id) > 1 || step === run.at(-1)) {
          const kept = simplify(since.map(({ point }) => point), 0.8);
          keep.push(...since.filter(({ point }) => kept.includes(point)).slice(keep.length ? 1 : 0));
          since = [step];
        }
      }
      const ids = keep.map(({ id, point }) => {
        if (!nodeAt.has(id)) nodeAt.set(id, nodes.push(point) - 1);
        return nodeAt.get(id);
      });
      streets.push([kindOf(road.kind), flags, name, ...ids]);
    }
    run = [];
  };
  for (const step of line) {
    if (inside(step.point)) run.push(step);
    else end();
  }
  end();
}

// ---- shapes: water and parks as [outer ring, hole, ...], rails as lines

const water = [];
const parks = [];
const rails = [];
for (const shape of city.shapes) {
  if (shape.tunnel && shape.tunnel !== "no") continue;
  if (shape.kind === "rail") {
    if (shape.sort !== "rail") continue;
    const line = simplify(pairs(shape.line).filter(inside), 1);
    if (line.length > 1) rails.push(steps(line));
    continue;
  }
  if (shape.kind === "water" && !shape.members && !same(...[pairs(shape.line)[0], pairs(shape.line).at(-1)])) continue;
  const outer = shape.members ? rings(shape.members.filter(({ role }) => role !== "inner").map(({ line }) => line)) : [pairs(shape.line)];
  const inner = shape.members ? rings(shape.members.filter(({ role }) => role === "inner").map(({ line }) => line)) : [];
  const target = shape.kind === "water" ? water : parks;
  for (const ring of outer) {
    const tidied = tidy(ring, 0.8);
    if (tidied.length === 0 || area(tidied) < (shape.kind === "water" ? 60 : 600)) continue;
    const holes = inner.map((hole) => tidy(hole, 0.8)).filter((hole) => hole.length > 0 && area(hole) > 20 && within(hole[0], tidied));
    target.push([tidied, ...holes].map(steps));
  }
}

function within([x, y], ring) {
  let odd = false;
  for (const [i, [ax, ay]] of ring.entries()) {
    const [bx, by] = ring.at(i - 1);
    if (ay > y !== by > y && x < ((bx - ax) * (y - ay)) / (by - ay) + ax) odd = !odd;
  }
  return odd;
}

// ---- houses: outlines without the sheds

const houses = [];
for (const flat of buildings) {
  const ring = pairs(flat);
  if (ring.length < 4 || !ring.every(inside)) continue;
  const outline = simplify(ring, 0.9).slice(0, -1);
  if (outline.length > 2 && area(outline) >= 28) houses.push(steps(outline));
}

const { source, taken } = city;
const write = async (name, content) => {
  const text = JSON.stringify(content);
  await writeFile(join(here, name), text + "\n");
  console.log(name, `${Math.round(text.length / 1024)} KB`);
};
await write("amsterdam.json", { source, taken, box, scale, kinds, names, nodes: nodes.flat(), streets, water, parks, rails });
await write("buildings.json", { source, taken, box, scale, buildings: houses });
console.log({ streets: streets.length, nodes: nodes.length, water: water.length, parks: parks.length, rails: rails.length, buildings: houses.length });
