// Reads the streets, the water, the parks, the rails and the houses of the middle of Amsterdam from OpenStreetMap, and
// writes city.json and buildings.json, from which pack.mjs makes the files of the sample.
// Usage: node fetch.mjs <output folder>
import { mkdir, writeFile } from "node:fs/promises";
import { join } from "node:path";

const out = process.argv[2] ?? ".";
// The same box as in Delivery.Server/Cities/CityMap.cs.
const box = { south: 52.358, west: 4.878, north: 52.3865, east: 4.925 };
const server = "https://overpass-api.de/api/interpreter";

async function ask(body) {
  const data = `[out:json][timeout:180][bbox:${box.south},${box.west},${box.north},${box.east}];(${body});out body geom;`;
  let last;
  for (let attempt = 0; attempt < 5; attempt++) {
    // The server is shared by everyone, and answers 429 or 504 when it is busy.
    if (attempt > 0) await new Promise((resolve) => setTimeout(resolve, 10_000 * attempt));
    const response = await fetch(server, { method: "POST", body: new URLSearchParams({ data }), headers: { "User-Agent": "map-extract/1.0" } });
    if (response.ok) return (await response.json()).elements;
    last = response.status;
    console.log(`The server answered ${last}.`);
  }
  throw new Error(`The server answered ${last} each time.`);
}

// Whole numbers, in units of 0.00001 degree from the south-west corner: about a metre.
const flat = (points) => points.filter(Boolean).flatMap(({ lat, lon }) => [Math.round((lon - box.west) * 1e5), Math.round((lat - box.south) * 1e5)]);
const kindOf = (tags) => (tags.natural === "water" || tags.waterway ? "water" : tags.railway ? "rail" : "park");

const streets = await ask(`way[highway~"^(motorway|trunk|primary|secondary|tertiary|unclassified|residential|living_street|pedestrian|cycleway|road)(_link)?$"][area!=yes];`);
const land = await ask(`way[natural=water];rel[natural=water];way[waterway~"^(river|canal)$"];way[leisure~"^(park|garden)$"];rel[leisure=park];way[railway~"^(rail|subway|tram)$"];`);
const houses = await ask(`way[building];`);

const roads = streets.map(({ id, tags, nodes, geometry }) => ({
  id, kind: tags.highway, name: tags.name, oneway: tags.oneway, bicycleOneway: tags["oneway:bicycle"], bicycle: tags.bicycle,
  bridge: tags.bridge, tunnel: tags.tunnel, layer: tags.layer, nodes, line: flat(geometry),
}));
const shapes = land.map(({ type, id, tags, geometry, members }) => ({
  id, kind: kindOf(tags), sort: tags.railway ?? tags.waterway ?? tags.water ?? tags.leisure, name: tags.name, tunnel: tags.tunnel, layer: tags.layer,
  ...(type === "way" ? { line: flat(geometry) } : { members: members.filter((member) => member.geometry).map((member) => ({ role: member.role, line: flat(member.geometry) })) }),
}));
const buildings = houses.map(({ geometry }) => flat(geometry));

await mkdir(out, { recursive: true });
await writeFile(join(out, "city.json"), JSON.stringify({ box, source: "OpenStreetMap contributors, ODbL", taken: new Date().toISOString(), roads, shapes }));
await writeFile(join(out, "buildings.json"), JSON.stringify({ box, buildings }));
console.log({ roads: roads.length, shapes: shapes.length, buildings: buildings.length });
