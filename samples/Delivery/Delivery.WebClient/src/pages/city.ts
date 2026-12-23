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
  const draw = (view: CityView) => {
    const orders = new Map(view.orders.map((order) => [order.id, order]));
    const number = (name: string, value: number) => h("div", null, h("dd", null, String(value)), h("dt", null, name));
    numbers.replaceChildren(number("on duty", view.couriers.length), number("open orders", view.orders.length), number("delivered", view.delivered));
    list.replaceChildren(...[...view.couriers].sort((a, b) => a.name.localeCompare(b.name)).map(({ name, order: id, online }) => {
      const order = id ? orders.get(id) : undefined;
      const state = !order ? "free" : order.status === "on-the-way" || order.status === "at-door" ? "to-door" : "to-shop";
      const words = !online ? "no signal" : order ? `${nameOfShop.get(order.shop) ?? order.shop}, ${STATE[order.status] ?? order.status}` : "free";
      const button = h("button", { type: "button", attr: { "aria-pressed": String(chosen === name) } }, h("i", { className: state }), h("b", null, nameOf(name)), h("small", null, words));
      button.onclick = () => {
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
      return h("li", null, button);
    }));
  };
  traffic.onView = draw;
  draw(traffic.view);
  overview();
}
