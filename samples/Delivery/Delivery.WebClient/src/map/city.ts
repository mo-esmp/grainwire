// The map's data: the two files in samples/Delivery/map, and where a place on the earth is in the scene. The scene's
// unit is a metre; x goes east, z goes south, and the middle of the map is at 0.

import mapUrl from "../../../map/amsterdam.json?url";
import housesUrl from "../../../map/buildings.json?url";
import type { GeoPoint } from "../delivery.contract";

/** A point on the ground: metres to the east and to the south of the middle of the map. */
export type Spot = readonly [x: number, z: number];

/** An area: its border, then its holes. */
export type Area = Spot[][];

export interface Street {
  /** 0 is a main road, 1 a street, 2 a quiet street, 3 for people on foot, 4 for bicycles. */
  kind: number;
  bridge: boolean;
  tunnel: boolean;
  name: string;
  line: Spot[];
}

interface MapFile {
  box: { south: number; west: number; north: number; east: number };
  scale: number;
  names: string[];
  nodes: number[];
  streets: number[][];
  water: number[][][];
  parks: number[][][];
  rails: number[][];
}

const DEGREE = 111_320;

export class City {
  readonly streets: Street[];
  readonly water: Area[];
  readonly parks: Area[];
  readonly rails: Spot[][];
  /** Half the width and half the height of the map, in metres. */
  readonly half: Spot;
  private readonly middle: GeoPoint;
  private readonly east: number;

  readonly houses: Spot[][];

  constructor(private readonly file: MapFile, houses: number[][]) {
    const { box } = file;
    this.middle = { lat: (box.south + box.north) / 2, lng: (box.west + box.east) / 2 };
    this.east = DEGREE * Math.cos((this.middle.lat * Math.PI) / 180);
    this.half = [((box.east - box.west) / 2) * this.east, ((box.north - box.south) / 2) * DEGREE];
    const node = (i: number) => this.at(file.nodes[2 * i]!, file.nodes[2 * i + 1]!);
    this.streets = file.streets.map(([kind = 2, flags = 0, name = 0, ...nodes]) => ({
      kind, bridge: (flags & 2) !== 0, tunnel: (flags & 8) !== 0, name: file.names[name] ?? "", line: nodes.map(node),
    }));
    this.water = file.water.map((rings) => rings.map((ring) => this.follow(ring)));
    this.parks = file.parks.map((rings) => rings.map((ring) => this.follow(ring)));
    this.rails = file.rails.map((line) => this.follow(line));
    this.houses = houses.map((house) => this.follow(house));
  }

  static async load(): Promise<City> {
    const [file, { buildings }] = await Promise.all([read<MapFile>(mapUrl), read<{ buildings: number[][] }>(housesUrl)]);
    return new City(file, buildings);
  }

  spot({ lat, lng }: GeoPoint): Spot {
    return [(lng - this.middle.lng) * this.east, (this.middle.lat - lat) * DEGREE];
  }

  point([x, z]: Spot): GeoPoint {
    return { lat: round(this.middle.lat - z / DEGREE), lng: round(this.middle.lng + x / this.east) };
  }

  /** True for a place on the map. */
  holds([x, z]: Spot): boolean {
    return Math.abs(x) < this.half[0] && Math.abs(z) < this.half[1];
  }

  /** The name of the nearest street within some metres, or an empty string. */
  streetAt(spot: Spot, within = 40): string {
    let name = "";
    let best = within;
    for (const street of this.streets) {
      if (!street.name) continue;
      for (let i = 1; i < street.line.length; i++) {
        const { off } = nearest(spot, street.line[i - 1]!, street.line[i]!);
        if (off < best) {
          best = off;
          name = street.name;
        }
      }
    }
    return name;
  }

  private at(x: number, y: number): Spot {
    const { box, scale } = this.file;
    return this.spot({ lng: box.west + x / scale, lat: box.south + y / scale });
  }

  /** Reads a line whose points are written as steps from the one before. */
  private follow(steps: number[]): Spot[] {
    const line: Spot[] = [];
    let x = 0;
    let y = 0;
    for (let i = 0; i < steps.length; i += 2) {
      x += steps[i]!;
      y += steps[i + 1]!;
      line.push(this.at(x, y));
    }
    return line;
  }
}

const round = (degrees: number) => Math.round(degrees * 1e6) / 1e6;

async function read<T>(url: string): Promise<T> {
  const response = await fetch(url);
  if (!response.ok) throw new Error(`The map answered ${response.status}.`);
  return await response.json() as T;
}

export const distance = (a: Spot, b: Spot): number => Math.hypot(a[0] - b[0], a[1] - b[1]);

/** The point of a piece of line that is nearest to a place: how far along the piece, from 0 to 1, and how far off. */
export function nearest(spot: Spot, a: Spot, b: Spot): { part: number; off: number } {
  const dx = b[0] - a[0];
  const dz = b[1] - a[1];
  const square = dx * dx + dz * dz;
  const part = square === 0 ? 0 : Math.min(1, Math.max(0, ((spot[0] - a[0]) * dx + (spot[1] - a[1]) * dz) / square));
  return { part, off: Math.hypot(spot[0] - a[0] - dx * part, spot[1] - a[1] - dz * part) };
}

/** A line on the ground that knows how long it is. */
export class Path {
  readonly along: number[] = [0];

  constructor(readonly line: readonly Spot[]) {
    for (let i = 1; i < line.length; i++) this.along.push(this.along[i - 1]! + distance(line[i - 1]!, line[i]!));
  }

  get length(): number {
    return this.along.at(-1)!;
  }

  /** The place so many metres along the line. */
  at(metres: number): Spot {
    let i = 1;
    while (i < this.along.length - 1 && this.along[i]! < metres) i++;
    const a = this.line[i - 1]!;
    const b = this.line[i] ?? a;
    const piece = this.along[i]! - this.along[i - 1]!;
    const part = piece > 0 ? Math.min(1, Math.max(0, (metres - this.along[i - 1]!) / piece)) : 0;
    return [a[0] + (b[0] - a[0]) * part, a[1] + (b[1] - a[1]) * part];
  }

  /** How far along the line a place is, and how far from it. Looks ahead of `from` first, for a way that crosses itself. */
  find(spot: Spot, from = 0): { metres: number; off: number } {
    let best = { metres: 0, off: Infinity };
    for (let i = 1; i < this.line.length; i++) {
      const { part, off } = nearest(spot, this.line[i - 1]!, this.line[i]!);
      const metres = this.along[i - 1]! + (this.along[i]! - this.along[i - 1]!) * part;
      // A place behind the last one counts as a little further off.
      const cost = off + Math.max(0, from - metres) * 0.2;
      if (cost < best.off) best = { metres, off: cost };
    }
    return best;
  }
}
