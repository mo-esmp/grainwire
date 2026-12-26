// One order as the customer sees it. The room keeps every step, so a phone that comes out of a tunnel gets what it
// missed, in order; where the courier is comes with the snapshot, and every second after that.

import type { TypedRoom } from "@grainwire/client";
import type { CourierRoute, OrderNote, OrderStep, OrderView } from "../delivery.contract";
import { OrderRoom } from "../delivery.contract";
import { euros, h, nameOf, reasonOf } from "../dom";
import type { Spot } from "../map/city";
import { distance } from "../map/city";
import { COLORS } from "../map/stage";
import type { Rider } from "../map/things";
import type { Desk } from "../page";
import { identity } from "../phone";
import { Traffic } from "../traffic";
import { lastOrder } from "./home";

interface Entry {
  h: number;
  missed: boolean;
  step?: OrderStep;
  note?: OrderNote;
}

const over = (status: string) => status === "delivered" || status === "cancelled";

export async function orderPage(desk: Desk, id: string): Promise<void> {
  const { panel, stage } = desk;
  const me = identity("ada");
  const phone = await desk.phone(me);
  const room = await phone.client.join(OrderRoom, id);
  if (!desk.open()) {
    await room.leave();
    return;
  }
  desk.onLeave(() => void (room.closed || room.leave().catch(() => undefined)));

  let view: OrderView = room.view!;
  /** How far the server's clock is ahead of this one, in milliseconds. */
  let ahead = 0;
  let courierOnline = true;
  let away: { since: number; missed: number } | undefined;
  const entries = new Map<number, Entry>();

  // ---- the panel

  const big = h("p", { className: "big" });
  const headline = h("h1", { attr: { "aria-live": "polite" } });
  const where = h("p", { className: "where" });
  const bar = h("ol", { className: "bar", attr: { "aria-hidden": "true" } }, ...["Shop", "Kitchen", "Street", "Door"].map((name) => h("li", null, name)));
  const code = h("section", { className: "code", hidden: true });
  const steps = h("ol", { className: "steps" });
  const text = h("input", { type: "text", maxLength: 200, autocomplete: "off", attr: { "aria-label": "Note to the courier" } });
  const send = h("button", { type: "submit" }, "Send");
  const note = h("form", { className: "note" }, text, send);
  const problem = h("p", { className: "problem", attr: { role: "alert" } });
  const cancel = h("button", { type: "button", className: "quiet" }, "Cancel the order");
  const again = h("a", { className: "main button", href: "#/", hidden: true }, "Order something else");
  const tunnel = h("button", { type: "button", className: "tunnel" });
  const hint = h("small", null);
  const bill = h("p", { className: "bill" });
  panel.replaceChildren(big, headline, where, bar, code, steps, note, problem, h("div", { className: "metro" }, tunnel, hint), bill, cancel, again);

  const minutes = (ms: number) => (ms * view.pace) / 60_000;
  const drawTime = () => {
    if (view.status === "delivered") big.textContent = "Enjoy your meal";
    else if (view.status === "cancelled") big.textContent = "Cancelled";
    else if (view.status === "at-door") big.textContent = "At the door";
    else if (!view.arrivesAt) big.textContent = "Asking the shop";
    else {
      // In a tunnel the clock stands still: this phone knows no better.
      const now = (away ? away.since : Date.now()) + ahead;
      const left = Math.ceil(minutes(Date.parse(view.arrivesAt) - now));
      big.replaceChildren(left <= 1 ? "Any moment" : h("span", null, String(left), h("small", null, " min")));
    }
  };

  const courier = () => (view.courier ? nameOf(view.courier) : "A courier");
  const drawWords = () => {
    const words: Record<string, string> = {
      placed: `${view.shopName} has your order`,
      cooking: view.courier ? `${view.shopName} is cooking, and ${courier()} is coming for it` : `${view.shopName} is cooking`,
      ready: view.courier ? `Your food is ready for ${courier()}` : "Your food is ready, and we are looking for a courier",
      "on-the-way": `${courier()} is on the way to you`,
      "at-door": `${courier()} is outside`,
      delivered: `${courier()} brought your food`,
      cancelled: view.reason ?? "The order was cancelled",
    };
    headline.textContent = words[view.status] ?? view.status;
    const stage_ = { placed: 0, cooking: 1, ready: 1, "on-the-way": 2, "at-door": 3, delivered: 4, cancelled: -1 }[view.status] ?? 0;
    [...bar.children].forEach((item, i) => (item.className = i < stage_ ? "done" : i === stage_ ? "now" : ""));
    bar.hidden = view.status === "cancelled";

    const street = !over(view.status) && view.courierAt && stage?.city.streetAt(stage.city.spot(view.courierAt));
    where.textContent = away
      ? `No signal. What you see is ${Math.max(1, Math.round((Date.now() - away.since) / 1000))} seconds old.`
      : street ? `${courier()} is on ${street}${courierOnline ? "" : ", with no signal"}` : `To ${view.address}`;
    note.hidden = !view.courier || over(view.status);
    text.placeholder = `Tell ${courier()}: the bell is broken, call me`;
    cancel.hidden = view.status !== "placed";
    again.hidden = !over(view.status);
    code.hidden = view.status !== "at-door";
    if (!code.hidden && view.code && code.dataset["code"] !== view.code) {
      code.dataset["code"] = view.code;
      const tell = h("button", { type: "button", className: "main" }, `Tell ${courier()} the code`);
      tell.onclick = () => void write(`The code is ${view.code}.`, tell);
      code.replaceChildren(h("p", null, `${courier()} asks for your code. Only you can see it.`), h("p", { className: "digits" }, ...[...view.code].map((digit) => h("b", null, digit))), tell);
    }
    tunnel.hidden = over(view.status) && !phone.inTunnel;
    hint.hidden = tunnel.hidden;
    tunnel.textContent = phone.inTunnel ? "Leave the tunnel" : "Take the metro into a tunnel";
    hint.textContent = phone.inTunnel ? "The courier rides on. This phone hears nothing." : "Your phone goes offline. See what happens when it comes back.";
    document.body.classList.toggle("away", away !== undefined);
    if (over(view.status) && lastOrder.get() === id) lastOrder.clear();
  };

  const WORDS: Record<string, (step: OrderStep) => string> = {
    placed: () => "You placed the order",
    accepted: () => `${view.shopName} accepted it`,
    "courier-found": (step) => `${nameOf(step.courier ?? "")} took the job`,
    "courier-lost": () => "The courier’s phone went silent. Looking for another one",
    ready: () => "The food is ready",
    "picked-up": (step) => `${nameOf(step.courier ?? "")} has the food`,
    delayed: (step) => step.text ?? "It takes a little longer",
    "at-door": (step) => `${nameOf(step.courier ?? "")} is at the door`,
    delivered: () => "Handed over",
    cancelled: (step) => step.text ?? "Cancelled",
  };
  const drawSteps = () => {
    const start = Date.parse(view.placedAt);
    steps.replaceChildren(...[...entries.values()].sort((a, b) => b.h - a.h).map(({ h: position, missed, step, note: written }) => {
      const at = Math.round(minutes(Date.parse((step ?? written)!.at) - start));
      const words = step ? WORDS[step.kind]?.(step) ?? step.kind : `${written!.from === me ? "You" : nameOf(written!.from)}: “${written!.text}”`;
      return h("li", { className: [step ? step.kind : "written", missed ? "missed" : ""].join(" ").trim(), data: { h: String(position) } },
        h("time", null, at <= 0 ? "now" : `${at} min`), h("span", null, words, missed ? h("em", null, "while you were away") : null));
    }));
    const first = steps.querySelector("time");
    if (first && steps.children.length > 0) steps.lastElementChild!.querySelector("time")!.textContent = "start";
  };
  const draw = () => {
    drawTime();
    drawWords();
    drawSteps();
    bill.textContent = `${view.lines.map(({ name, count }) => `${count} × ${name}`).join(", ")}, ${euros(view.totalCents)} with delivery`;
  };

  const write = async (words: string, button: HTMLButtonElement) => {
    button.disabled = true;
    problem.textContent = "";
    try {
      await room.request("note", { text: words });
      return true;
    } catch (error) {
      problem.textContent = reasonOf(error);
      return false;
    } finally {
      button.disabled = false;
    }
  };
  note.onsubmit = async (event) => {
    event.preventDefault();
    if (text.value.trim() && await write(text.value, send)) text.value = "";
  };
  cancel.onclick = async () => {
    cancel.disabled = true;
    try {
      await room.request("cancel", { reason: "You cancelled it." });
    } catch (error) {
      problem.textContent = reasonOf(error);
    }
    cancel.disabled = false;
  };
  tunnel.onclick = () => {
    if (phone.inTunnel) phone.leaveTunnel();
    else phone.enterTunnel();
    drawWords();
  };

  // ---- the map

  const way = stage?.way(COLORS.way);
  let rider: Rider | undefined;
  let unlabel: (() => void) | undefined;
  let arrived: number | undefined;
  const drawWay = (route: CourierRoute | null | undefined) => {
    if (!stage || !way) return;
    way.set(route?.line.map((point) => stage.city.spot(point)));
    way.mesh.material.uniforms["color"]!.value.set(route?.to === "shop" ? COLORS.wayToShop : COLORS.way);
    rider?.rerouted();
  };
  const drawCourier = () => {
    if (!stage) return;
    if (!view.courier || !view.courierAt) {
      if (rider) stage.remove(rider);
      unlabel?.();
      rider = unlabel = undefined;
      return;
    }
    if (rider) {
      rider.move(stage.city.spot(view.courierAt));
      return;
    }
    const born = rider = stage.rider(view.courierAt, COLORS.courier, 34, way);
    unlabel = stage.label(h("span", { className: "place courier" }, courier()), () => born.at, 26);
  };
  if (stage && way) {
    const shop = stage.beacon(view.shopAt, COLORS.shop);
    const door = stage.beacon(view.door, COLORS.door);
    desk.onLeave(stage.label(h("span", { className: "place shop" }, view.shopName), () => shop.at, 130));
    desk.onLeave(stage.label(h("span", { className: "place home" }, nameOf(me)), () => door.at, 130));
    stage.follow(() => {
      const spots: Spot[] = view.status === "on-the-way" || view.status === "at-door" ? [door.at] : [shop.at, door.at];
      if (rider && !over(view.status)) spots.push(rider.at);
      // Close to the door the camera comes down.
      const near = rider && view.status !== "cooking" && distance(rider.at, door.at) < 60;
      return near ? { spots, far: 430 } : { spots };
    });
    desk.onLeave(() => {
      unlabel?.();
      for (const thing of [shop, door, way, rider]) if (thing) stage.remove(thing);
    });
  }

  // ---- what the room says

  let first = true;
  const keep = (position: number | undefined, entry: Omit<Entry, "h" | "missed">, replayed = false) => {
    if (position === undefined || entries.has(position)) return;
    // What comes again on the first visit is no surprise. What comes again after a tunnel was missed.
    const missed = replayed && !first;
    entries.set(position, { h: position, missed, ...entry });
    if (missed && away) away.missed++;
  };

  // Pages of history, for what happened before this phone opened the order. Entries are kept by their position, so one
  // that comes twice, live and in a page, is there once. For the same reason a page that was on its way while the
  // connection dropped does no harm. After a gap the pages start again before what was sent with it.
  const loadEarlier = async (before?: number) => {
    const page = await room.history<OrderStep | OrderNote>({ limit: 100, ...(before === undefined ? {} : { before }) });
    if (!desk.open()) return;
    for (const { name, h: position, data } of page.events) {
      if (name === "step") keep(position, { step: data as OrderStep });
      if (name === "note") keep(position, { note: data as OrderNote });
    }
    draw();
    if (page.more && page.events[0]) await loadEarlier(page.events[0].h);
  };

  listen(room);
  function listen(order: TypedRoom<OrderRoom>): void {
    desk.onLeave(order.on("step", (step, meta) => {
      keep(meta.h, { step }, meta.replayed);
      // A step that was missed is the past: how the order stands now comes with the snapshot right after it.
      if (!meta.replayed) {
        view = { ...view, status: step.status, courier: step.courier, readyAt: step.readyAt, arrivesAt: step.arrivesAt, reason: step.status === "cancelled" ? step.text : null };
        if (step.kind === "picked-up" || step.kind === "courier-lost" || over(step.status)) drawWay(undefined);
        if (step.kind === "courier-lost") view.courierAt = null;
        if (over(step.status)) arrived ??= Date.now();
        drawCourier();
      }
      draw();
    }));
    desk.onLeave(order.on("note", (written, meta) => {
      keep(meta.h, { note: written }, meta.replayed);
      draw();
    }));
    desk.onLeave(order.on("route", (route) => {
      view = { ...view, route, arrivesAt: route.arrivesAt, courierAt: route.line[0] ?? view.courierAt };
      drawWay(route);
      drawCourier();
      drawTime();
    }));
    desk.onLeave(order.on("position", ({ at, arrivesAt }) => {
      view = { ...view, courierAt: at, arrivesAt };
      drawCourier();
      drawTime();
      drawWords();
    }));
    desk.onLeave(order.on("code", ({ code: fresh }) => {
      view = { ...view, code: fresh };
      draw();
    }));
    desk.onLeave(order.onPresence(() => {
      courierOnline = order.members.find(({ role }) => role === "courier")?.status !== "reconnecting";
      drawWords();
    }));
    desk.onLeave(order.onSnapshot((now, info) => {
      view = now;
      ahead = Date.parse(now.now) - Date.now();
      courierOnline = info.members.find(({ role }) => role === "courier")?.status !== "reconnecting";
      if (away && phone.client.state === "connected") {
        desk.wire.say(away.missed ? `Back. ${away.missed} missed, in order` : "Back. Nothing missed", "back");
        away = undefined;
      }
      drawWay(now.route);
      drawCourier();
      draw();
      if (first || info.historyGap) {
        loadEarlier().catch((error: unknown) => (problem.textContent = reasonOf(error)));
      }
      first = false;
    }));
    desk.onLeave(order.onClosed(() => {
      if (!desk.open()) return;
      if (lastOrder.get() === id) lastOrder.clear();
      problem.textContent = "The order is closed.";
    }));
  }
  desk.onLeave(phone.onState((state) => {
    if (state === "connected" || away) return;
    away = { since: Date.now(), missed: 0 };
    desk.wire.say("No signal");
    draw();
  }));
  desk.onLeave(desk.wire.watch(room, (name, data) => {
    if (name === "step") return (data as OrderStep).kind;
    if (name === "note") return `“${(data as OrderNote).text}”`;
    if (name === "position") return `${(data as { at: { lat: number; lng: number } }).at.lat.toFixed(4)}, ${(data as { at: { lat: number; lng: number } }).at.lng.toFixed(4)}`;
    if (name === "route") return `to the ${(data as CourierRoute).to}`;
    return "";
  }));
  desk.onLeave(() => {
    phone.leaveTunnel();
    document.body.classList.remove("away");
  });
  const clock = setInterval(() => {
    drawTime();
    if (away) drawWords();
  }, 1000);
  desk.onLeave(() => clearInterval(clock));

  if (!stage) return;
  const traffic = await Traffic.open(phone, stage, { hide: () => view.courier ?? undefined });
  desk.onLeave(() => traffic.close());
}
