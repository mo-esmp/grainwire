// The city: every courier on duty and every open order, for the people who watch over it.

import type { CityView } from "../delivery.contract";
import { h, nameOf } from "../dom";
import type { Desk } from "../page";
import { identity } from "../phone";
import type { Shop } from "../server";
import { fetchJson } from "../server";
import { Traffic } from "../traffic";

const STATE: Record<string, string> = { placed: "asking the shop", cooking: "cooking", ready: "ready to go", "on-the-way": "on the way", "at-door": "at the door" };

export async function cityPage(desk: Desk): Promise<void> {
  const { panel, stage } = desk;
  const [shops, phone] = await Promise.all([fetchJson<Shop[]>("/api/shops"), desk.phone(identity("ada"))]);
  const traffic = await Traffic.open(phone, stage, { orders: true });
  desk.onLeave(() => traffic.close());
  if (!desk.open()) return;

  let chosen: string | undefined;
  const numbers = h("dl", { className: "numbers" });
  const list = h("ul", { className: "couriers" });
  const nameOfShop = new Map(shops.map(({ id, name }) => [id, name]));
  panel.replaceChildren(
    h("p", { className: "over" }, "Friday evening, Amsterdam"), h("h1", null, "The whole city"), numbers, list,
    h("p", { className: "key" }, h("i", { className: "free" }), "free", h("i", { className: "to-shop" }), "to the shop", h("i", { className: "to-door" }), "to a door"));

  const overview = () => stage?.follow(() => ({ spots: [[0, 0]], far: 2700 }), true);
  // The picture is new every second. A courier keeps their button all the same, or a click could fall between two of them
  // and the keyboard would lose its place.
  const rows = new Map<string, { item: HTMLElement; button: HTMLElement; state: HTMLElement; words: HTMLElement }>();
  const rowOf = (name: string) => {
    let row = rows.get(name);
    if (!row) {
      const state = h("i", null);
      const words = h("small", null);
      const button = h("button", { type: "button" }, state, h("b", null, nameOf(name)), words);
      button.onclick = () => choose(name);
      row = { item: h("li", null, button), button, state, words };
      rows.set(name, row);
    }
    return row;
  };
  const choose = (name: string) => {
    chosen = chosen === name ? undefined : name;
    if (chosen) {
      stage?.follow(() => {
        const spot = traffic.spotOf(name);
        return spot && { spots: [spot], far: 620 };
      });
    } else {
      overview();
    }
    draw(traffic.view);
  };
  const draw = (view: CityView) => {
    const orders = new Map(view.orders.map((order) => [order.id, order]));
    const number = (name: string, value: number) => h("div", null, h("dd", null, String(value)), h("dt", null, name));
    numbers.replaceChildren(number("on duty", view.couriers.length), number("open orders", view.orders.length), number("delivered", view.delivered));
    const couriers = [...view.couriers].sort((a, b) => a.name.localeCompare(b.name));
    for (const { name, order: id, online } of couriers) {
      const order = id ? orders.get(id) : undefined;
      const { button, state, words } = rowOf(name);
      state.className = !order ? "free" : order.status === "on-the-way" || order.status === "at-door" ? "to-door" : "to-shop";
      words.textContent = !online ? "no signal" : order ? `${nameOfShop.get(order.shop) ?? order.shop}, ${STATE[order.status] ?? order.status}` : "free";
      button.setAttribute("aria-pressed", String(chosen === name));
    }
    const items = couriers.map(({ name }) => rowOf(name).item);
    if (items.length !== list.children.length || items.some((item, i) => item !== list.children[i])) list.replaceChildren(...items);
  };
  traffic.onView = draw;
  draw(traffic.view);
  overview();
}
