// The screen in a shop's kitchen. New orders come on the shop's own channel, also those from while the screen was off.
// While it is open, the simulated till leaves the shop's orders to whoever stands here.

import type { TypedRoom } from "@grainwire/client";
import type { OrderView } from "../delivery.contract";
import { OrderRoom } from "../delivery.contract";
import { h, nameOf, reasonOf } from "../dom";
import { COLORS } from "../map/stage";
import type { Desk } from "../page";
import type { OrderNotice, Shop } from "../server";
import { fetchJson, takeOver } from "../server";

interface Ticket {
  room: TypedRoom<OrderRoom>;
  view: OrderView;
  problem: string;
}

export async function kitchenPage(desk: Desk, id: string): Promise<void> {
  const { panel, stage } = desk;
  const shops = await fetchJson<Shop[]>("/api/shops");
  if (!desk.open()) return;
  const shop = shops.find((each) => each.id === id);
  if (!shop) {
    panel.replaceChildren(
      h("p", { className: "over" }, "In the kitchen"), h("h1", null, "Whose kitchen is it?"),
      h("div", { className: "shops" }, ...shops.map((each) => h("a", { href: `#/kitchen/${each.id}` }, h("b", null, each.name), h("small", null, each.street)))));
    stage?.follow(() => ({ spots: [[0, 0]], far: 2700 }), true);
    return;
  }

  await takeOver(shop.id, true);
  desk.onLeave(() => void takeOver(shop.id, false));
  const close = () => void takeOver(shop.id, false);
  addEventListener("pagehide", close);
  desk.onLeave(() => removeEventListener("pagehide", close));

  const phone = await desk.phone(shop.player);
  if (!desk.open()) return;
  const tickets = new Map<string, Ticket>();
  const list = h("div", { className: "tickets", attr: { "aria-live": "polite" } });
  panel.replaceChildren(h("p", { className: "over" }, `${shop.name}, ${shop.street}`), h("h1", null, "The kitchen is yours"),
    h("p", null, "Every order waits a minute for you. The room cancels one that nobody accepts."), list);

  if (stage) {
    const beacon = stage.beacon(shop.at, COLORS.shop);
    desk.onLeave(() => stage.remove(beacon));
    desk.onLeave(stage.label(h("span", { className: "place shop" }, shop.name), () => beacon.at, 130));
    stage.follow(() => ({ spots: [beacon.at], far: 700 }), true);
  }

  const draw = () => {
    const open = [...tickets].filter(([, { view }]) => view.status === "placed" || view.status === "cooking" || view.status === "ready").reverse();
    list.replaceChildren(...open.map(([order, ticket]) => {
      const { view, room } = ticket;
      const act = (name: string, work: () => Promise<void>, className = "main") => {
        const button = h("button", { type: "button", className }, name);
        button.onclick = async () => {
          button.disabled = true;
          try {
            await work();
          } catch (error) {
            ticket.problem = reasonOf(error);
            draw();
          }
        };
        return button;
      };
      const state = view.status === "placed" ? "New" : view.status === "cooking" ? "Cooking" : "Ready";
      return h("article", { className: `ticket ${view.status}`, data: { order } },
        h("p", null, h("b", null, state), h("small", null, view.courier ? `${nameOf(view.courier)} picks it up` : view.status === "placed" ? "" : "looking for a courier")),
        h("ul", null, ...view.lines.map(({ count, name }) => h("li", null, `${count} × ${name}`))),
        ticket.problem ? h("p", { className: "problem" }, ticket.problem) : null,
        h("div", { className: "acts" },
          view.status === "placed" ? act(`Accept, ${shop.minutes} min`, () => room.request("accept", { minutes: shop.minutes })) : null,
          view.status === "cooking" ? act("Food is ready", () => room.request("ready")) : null,
          view.status !== "ready" ? act("Refuse", () => room.request("cancel", { reason: "The shop cannot cook it now." }), "quiet") : null));
    }));
    if (open.length === 0) list.replaceChildren(h("p", { className: "empty" }, "No orders yet. The city is hungry, one will come."));
  };
  draw();

  desk.onLeave(phone.onNotice(({ name, data }) => {
    if (name !== "order-placed") return;
    void open((data as OrderNotice).order);
  }));
  async function open(order: string): Promise<void> {
    if (tickets.has(order)) return;
    try {
      const room = await phone.client.join(OrderRoom, order);
      if (!desk.open()) {
        await room.leave();
        return;
      }
      const ticket: Ticket = { room, view: room.view!, problem: "" };
      tickets.set(order, ticket);
      desk.onLeave(() => void (room.closed || room.leave().catch(() => undefined)));
      room.onSnapshot((view) => {
        ticket.view = view;
        draw();
      });
      room.on("step", (step, { replayed }) => {
        if (replayed) return;
        ticket.view = { ...ticket.view, status: step.status, courier: step.courier };
        draw();
        // Once the food is gone, the kitchen has nothing to do with it.
        if (step.status !== "placed" && step.status !== "cooking" && step.status !== "ready") void room.leave().catch(() => undefined);
      });
    } catch {
      // An old notice: the order is over and its room is closed.
    }
  }
}
