// What the page asks the server over plain HTTP: the shops, the ways through the streets, and the switch of the
// simulated tills.

import type { GeoPoint } from "./delivery.contract";

// The build writes the types of the rooms. These are the ones that travel outside a room: over HTTP, as the options an
// order is created with, and as notices. They follow Delivery.Contracts/Notices.cs and OrderContract.cs.

export interface Dish {
  id: string;
  name: string;
  cents: number;
}

export interface Shop {
  id: string;
  name: string;
  street: string;
  at: GeoPoint;
  minutes: number;
  menu: Dish[];
  /** The name the shop connects with. */
  player: string;
}

export interface OrderItem {
  dish: string;
  count: number;
}

export interface StreetRoute {
  line: GeoPoint[];
  metres: number;
  seconds: number;
}

/** The notice order-placed, for a shop. */
export interface OrderNotice {
  order: string;
}

/** The notice job-offered, for a courier. */
export interface JobOffer {
  order: string;
  shopName: string;
  shopAt: GeoPoint;
  door: GeoPoint;
  until: string;
}

export async function fetchJson<T>(url: string): Promise<T> {
  const response = await fetch(url);
  if (!response.ok) throw new Error(`The server answered ${response.status}.`);
  return await response.json() as T;
}

/** The way a bicycle takes between two places. */
export const routeBetween = (from: GeoPoint, to: GeoPoint) =>
  fetchJson<StreetRoute>(`/api/route?from=${from.lat},${from.lng}&to=${to.lat},${to.lng}`);

/** The place itself when a courier can come there, or else the nearest one where they can. Nobody lives in the water. */
export const doorNear = (at: GeoPoint) => fetchJson<GeoPoint>(`/api/door?at=${at.lat},${at.lng}`);

/** Takes a shop over from its simulated till, or gives it back. A server without the simulated city answers 404. */
export async function takeOver(shop: string, byHand: boolean): Promise<void> {
  await fetch(`/api/simulator/shops/${encodeURIComponent(shop)}?byHand=${byHand}`, { method: "POST", keepalive: true }).catch(() => undefined);
}
