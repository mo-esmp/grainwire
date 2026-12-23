// Hungry: choose a shop, a few dishes and a door, and order.

import type { GeoPoint } from "../delivery.contract";
import { OrderRoom } from "../delivery.contract";
import { euros, fill, h, nameOf, reasonOf } from "../dom";
import type { Spot } from "../map/city";
import { distance } from "../map/city";
import { COLORS } from "../map/stage";
import type { Beacon } from "../map/things";
import type { Desk } from "../page";
import { identity } from "../phone";
import type { OrderItem, Shop } from "../server";
import { doorNear, fetchJson } from "../server";
import { Traffic } from "../traffic";

const DELIVERY = 299;
/** Where the visitor lives until they click another place. */
const DOOR: GeoPoint = { lat: 52.3732, lng: 4.88273 };

/** The order this browser placed last. */
export const lastOrder = {
  get: () => localStorage.getItem("gracht.order"),
  set: (id: string) => localStorage.setItem("gracht.order", id),
  clear: () => localStorage.removeItem("gracht.order"),
};

export async function homePage(desk: Desk): Promise<void> {
  const { panel, stage } = desk;
  const name = identity("ada");
  const [shops, phone] = await Promise.all([fetchJson<Shop[]>("/api/shops"), desk.phone(name)]);
  if (!desk.open()) return;

  let shop = shops[0]!;
  let door = DOOR;
  const basket = new Map<string, number>([[shop.menu[0]!.id, 1]]);

  // ---- the panel

  const streetOf = (at: GeoPoint) => {
    const spot = stage?.city.spot(at);
    const street = spot && stage?.city.streetAt(spot, Infinity);
    return `${street || "Rozenstraat"} ${(Math.round(Math.abs(at.lng * 91_000 + at.lat * 57_000)) % 180) + 1}`;
  };
  const address = h("strong", null, streetOf(door));
  const list = h("div", { className: "shops", attr: { role: "radiogroup", "aria-label": "Shop" } });
  const menu = h("div", { className: "menu" });
  const order = h("button", { type: "button", className: "main stick" });
  const problem = h("p", { className: "problem", attr: { role: "alert" } });

  const total = () => [...basket].reduce((sum, [dish, count]) => sum + count * (shop.menu.find(({ id }) => id === dish)?.cents ?? 0), 0);
  const refresh = () => {
    for (const button of list.children) button.setAttribute("aria-checked", String((button as HTMLElement).dataset["shop"] === shop.id));
    const sum = total();
    order.disabled = sum === 0;
    order.textContent = sum === 0 ? "Choose a dish" : `Order for ${euros(sum + DELIVERY)}`;
  };
  const drawMenu = () => {
    menu.replaceChildren(...shop.menu.map((dish) => {
      const count = h("output", null, String(basket.get(dish.id) ?? 0));
      const change = (by: number) => {
        const next = Math.min(9, Math.max(0, (basket.get(dish.id) ?? 0) + by));
        if (next === 0) basket.delete(dish.id);
        else basket.set(dish.id, next);
        count.textContent = String(next);
        refresh();
      };
      return h("div", { className: "dish" },
        h("span", null, dish.name, h("small", null, euros(dish.cents))),
        h("button", { type: "button", onclick: () => change(-1), attr: { "aria-label": `One ${dish.name} less` } }, "−"),
        count,
        h("button", { type: "button", onclick: () => change(1), attr: { "aria-label": `One ${dish.name} more` } }, "+"));
    }));
  };
  const choose = (next: Shop) => {
    if (next !== shop) {
      shop = next;
      basket.clear();
      basket.set(shop.menu[0]!.id, 1);
    }
    drawMenu();
    refresh();
  };
  list.append(...shops.map((each) => h("button", { type: "button", data: { shop: each.id }, attr: { role: "radio" }, onclick: () => choose(each) },
    h("b", null, each.name), h("small", null, `${each.street}, about ${each.minutes} min to cook`))));

  const waiting = lastOrder.get();
  fill(panel,
    h("p", { className: "over" }, "Friday evening, Amsterdam"),
    h("h1", null, "Dinner comes by bicycle."),
    waiting ? h("a", { className: "resume", href: `#/order/${waiting}` }, "Your order is still open. Look where it is") : null,
    list, menu,
    h("p", { className: "door" }, "To ", address, h("small", null, stage ? "Click the map to live somewhere else." : "")),
    order, problem);
  choose(shop);

  order.onclick = async () => {
    order.disabled = true;
    problem.textContent = "";
    const items: OrderItem[] = [...basket].map(([dish, count]) => ({ dish, count }));
    const id = [...crypto.getRandomValues(new Uint8Array(10))].map((byte) => byte.toString(16).padStart(2, "0")).join("");
    try {
      // Placing an order creates its room. The room checks the menu and works out the price.
      const room = await phone.client.join(OrderRoom, id, { create: true, options: { shop: shop.id, items, address: address.textContent, door } });
      lastOrder.set(id);
      if (desk.open()) location.hash = `#/order/${id}`;
      else await room.leave();
    } catch (error) {
      problem.textContent = reasonOf(error);
      refresh();
    }
  };

  // ---- the map

  if (!stage) return;
  const beacons: Beacon[] = [];
  for (const each of shops) {
    const at = stage.city.spot(each.at);
    const label = h("button", { type: "button", className: "place shop", tabIndex: -1, onclick: () => choose(each) }, each.name);
    beacons.push(stage.beacon(each.at, COLORS.shop, 90));
    desk.onLeave(stage.label(label, () => at, 90));
  }
  let home = stage.beacon(door, COLORS.door);
  const label = h("span", { className: "place home" }, nameOf(name));
  desk.onLeave(stage.label(label, () => home.at, 130));
  desk.onLeave(() => [...beacons, home].forEach((beacon) => stage.remove(beacon)));
  let picks = 0;
  stage.onPick = async (spot: Spot) => {
    const mine = ++picks;
    const found = await doorNear(stage.city.point(spot)).catch(() => undefined);
    if (!found || mine !== picks || !desk.open()) return;
    door = found;
    address.textContent = streetOf(door);
    stage.remove(home);
    home = stage.beacon(door, COLORS.door);
  };
  const around = shops.map(({ at }) => stage.city.spot(at));
  stage.follow(() => ({ spots: around, far: Math.min(3000, distance(around[1]!, around[2]!) * 1.25) }), true);

  const traffic = await Traffic.open(phone, stage);
  desk.onLeave(() => traffic.close());
}
