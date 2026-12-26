// The couriers of the whole city, as the city's room tells them once a second.

import type { TypedRoom } from "@grainwire/client";
import type { CityOrder, CityView } from "./delivery.contract";
import { CityRoom } from "./delivery.contract";
import { nameOf, h } from "./dom";
import type { Arc, Rider } from "./map/things";
import type { Stage } from "./map/stage";
import { COLORS } from "./map/stage";
import type { Phone } from "./phone";

export class Traffic {
  private readonly riders = new Map<string, { rider: Rider; unlabel: () => void; label: HTMLElement }>();
  private readonly arcs = new Map<string, { arc: Arc; key: string }>();
  view: CityView = { couriers: [], orders: [], delivered: 0 };
  onView: ((view: CityView) => void) | undefined;
  private readonly stops: (() => void)[] = [];

  /** `hide` leaves out a courier who is on the map already. With `orders`, the open orders are arcs over the city. */
  private constructor(private readonly room: TypedRoom<CityRoom>, private readonly stage: Stage | undefined, private readonly options: { orders: boolean; hide: () => string | undefined }) {
    this.stops.push(room.onSnapshot((view) => this.show(view)), room.on("moved", (view) => this.show(view)));
  }

  static async open(phone: Phone, stage: Stage | undefined, options: { orders?: boolean; hide?: () => string | undefined } = {}): Promise<Traffic> {
    const room = await phone.client.join(CityRoom, "amsterdam", { create: true });
    return new Traffic(room, stage, { orders: options.orders ?? false, hide: options.hide ?? (() => undefined) });
  }

  close(): void {
    for (const stop of this.stops) stop();
    this.view = { ...this.view, couriers: [], orders: [] };
    this.draw();
    if (!this.room.closed) void this.room.leave().catch(() => undefined);
  }

  spotOf(courier: string): readonly [number, number] | undefined {
    return this.riders.get(courier)?.rider.at;
  }

  private show(view: CityView): void {
    this.view = view;
    this.draw();
    this.onView?.(view);
  }

  private draw(): void {
    const { stage, view } = this;
    if (!stage) return;
    const hidden = this.options.hide();
    const couriers = view.couriers.filter(({ name }) => name !== hidden);
    const names = new Set(couriers.map(({ name }) => name));
    for (const [name, { rider, unlabel }] of this.riders) {
      if (names.has(name)) continue;
      unlabel();
      stage.remove(rider);
      this.riders.delete(name);
    }
    const orders = new Map(view.orders.map((order) => [order.id, order]));
    for (const { name, at, order, online } of couriers) {
      const color = colorOf(order ? orders.get(order) : undefined);
      let known = this.riders.get(name);
      if (!known) {
        const rider = stage.rider(at, color, 24);
        const label = h("span", { className: "rider" }, nameOf(name));
        known = { rider, label, unlabel: stage.label(label, () => rider.at, 16) };
        this.riders.set(name, known);
      } else {
        known.rider.move(stage.city.spot(at));
      }
      known.rider.look(color, online ? (this.options.orders ? 1 : 0.62) : 0.25);
      known.label.dataset["state"] = !online ? "gone" : order ? "busy" : "free";
      known.label.hidden = !this.options.orders;
    }
    if (!this.options.orders) return;
    for (const [id, { arc }] of this.arcs) {
      if (orders.has(id)) continue;
      stage.remove(arc);
      this.arcs.delete(id);
    }
    for (const order of view.orders) {
      const color = colorOf(order);
      const known = this.arcs.get(order.id);
      if (known?.key === color) continue;
      if (known) stage.remove(known.arc);
      this.arcs.set(order.id, { key: color, arc: stage.arc(order.shopAt, order.door, color) });
    }
  }
}

/** Blue while a courier is free, amber until they have the food, green with it. */
function colorOf(order: CityOrder | undefined): string {
  if (!order) return COLORS.free;
  return order.status === "on-the-way" || order.status === "at-door" ? COLORS.courier : COLORS.shop;
}
