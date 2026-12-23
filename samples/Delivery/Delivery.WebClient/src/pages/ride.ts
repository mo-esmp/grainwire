// A courier's phone. It has no GPS here, so the page rides along the streets by itself, or to where the visitor clicks,
// and sends the position a phone would send.

import type { TypedRoom } from "@grainwire/client";
import type { GeoPoint, OrderNote, OrderView } from "../delivery.contract";
import { CityRoom, OrderRoom } from "../delivery.contract";
import { fill, h, nameOf, reasonOf } from "../dom";
import type { Spot } from "../map/city";
import { distance, Path } from "../map/city";
import { COLORS } from "../map/stage";
import type { Beacon, Rider } from "../map/things";
import type { Desk } from "../page";
import { identity } from "../phone";
import type { JobOffer, StreetRoute } from "../server";
import { routeBetween } from "../server";

const START: GeoPoint = { lat: 52.3739, lng: 4.8985 };

/** The job this browser is on, so that a page that was reloaded goes on with it. */
const lastJob = {
  get: () => localStorage.getItem("gracht.job"),
  set: (order: string) => localStorage.setItem("gracht.job", order),
  clear: () => localStorage.removeItem("gracht.job"),
};

export async function ridePage(desk: Desk): Promise<void> {
  const { panel, stage } = desk;
  const me = identity("robin");
  const phone = await desk.phone(me);
  const city = await phone.client.join(CityRoom, "amsterdam", { create: true, data: { role: "courier" } });
  desk.onLeave(() => void (city.closed || city.leave().catch(() => undefined)));
  if (!desk.open()) return;

  let at = START;
  let job: { room: TypedRoom<OrderRoom>; view: OrderView; notes: string[]; code: string } | undefined;
  let offer: JobOffer | undefined;
  let ride: { route: StreetRoute; path: Path; metres: number; speed: number; to: "shop" | "customer" | undefined } | undefined;
  let problem = "";

  const body = h("div", { className: "job", attr: { "aria-live": "polite" } });
  panel.replaceChildren(h("p", { className: "over" }, `${nameOf(me)}, on duty`), body);

  // ---- the map

  const way = stage?.way(COLORS.way);
  const rider: Rider | undefined = stage?.rider(at, COLORS.courier, 34, way);
  let marks: { beacon: Beacon; unlabel: () => void }[] = [];
  const mark = (point: GeoPoint, color: string, name: string, className: string) => {
    if (!stage) return;
    const beacon = stage.beacon(point, color);
    marks.push({ beacon, unlabel: stage.label(h("span", { className: `place ${className}` }, name), () => beacon.at, 130) });
  };
  const unmark = () => {
    for (const { beacon, unlabel } of marks) {
      stage!.remove(beacon);
      unlabel();
    }
    marks = [];
  };
  const markStops = (view: OrderView) => {
    unmark();
    if (view.status !== "on-the-way" && view.status !== "at-door") mark(view.shopAt, COLORS.shop, view.shopName, "shop");
    mark(view.door, COLORS.door, nameOf(view.customer), "home");
  };
  if (stage && way && rider) {
    desk.onLeave(stage.label(h("span", { className: "place courier" }, nameOf(me)), () => rider.at, 26));
    desk.onLeave(() => {
      unmark();
      stage.remove(rider);
      stage.remove(way);
    });
    stage.follow(() => ({ spots: [rider.at, ...marks.map(({ beacon }) => beacon.at)], ...(marks.length ? {} : { far: 900 }) }));
    stage.onPick = (spot) => void go(stage.city.point(spot));
  }

  // ---- riding

  const target = (): { to: "shop" | "customer"; place: GeoPoint } | undefined => {
    if (!job) return undefined;
    const has = job.view.status === "on-the-way" || job.view.status === "at-door";
    return has ? { to: "customer", place: job.view.door } : { to: "shop", place: job.view.shopAt };
  };
  let trip = 0;
  /** Rides to a place, and from there on to where the job is. */
  async function go(via?: GeoPoint): Promise<void> {
    const mine = ++trip;
    const aim = target();
    try {
      const legs: StreetRoute[] = [];
      if (via) legs.push(await routeBetween(at, via));
      if (aim) legs.push(await routeBetween(via ?? at, aim.place));
      if (mine !== trip || !desk.open() || legs.length === 0) return;
      const route: StreetRoute = {
        line: legs.flatMap(({ line }) => line), metres: legs.reduce((sum, leg) => sum + leg.metres, 0), seconds: legs.reduce((sum, leg) => sum + leg.seconds, 0),
      };
      const spots = route.line.map(spotOf);
      const path = new Path(spots);
      ride = { route, path, metres: 0, speed: path.length / Math.max(1, route.seconds), to: aim?.to };
      way?.set(spots);
      rider?.rerouted();
      if (aim && job) await job.room.request("route", { to: aim.to, line: route.line, seconds: route.seconds, delay: null });
    } catch (error) {
      problem = reasonOf(error);
    }
    draw();
  }
  /** Without a map the page still has to measure. */
  const spotOf = (point: GeoPoint): Spot => stage?.city.spot(point) ?? [(point.lng - START.lng) * 67_900, (START.lat - point.lat) * 111_320];
  const pointOf = (spot: Spot): GeoPoint => stage?.city.point(spot) ?? { lat: START.lat - spot[1] / 111_320, lng: START.lng + spot[0] / 67_900 };

  let last = performance.now();
  const tick = () => {
    // The page may sleep in a tab behind others, so it goes by the clock and not by the count.
    const seconds = Math.min(5, (performance.now() - last) / 1000);
    last = performance.now();
    const was = near();
    if (ride) {
      ride.metres = Math.min(ride.path.length, ride.metres + ride.speed * seconds);
      at = pointOf(ride.path.at(ride.metres));
      rider?.move(spotOf(at));
    }
    city.send("position", { at });
    if (job && ride && !job.room.closed) job.room.send("position", { at, seconds: Math.round((ride.path.length - ride.metres) / ride.speed) });
    if (ride && ride.metres >= ride.path.length) {
      ride = undefined;
      way?.set(undefined);
    }
    if (offer && Date.parse(offer.until) < Date.now()) offer = undefined;
    if (offer || was !== near()) draw();
  };
  const near = () => {
    const aim = target();
    return aim !== undefined && distance(spotOf(at), spotOf(aim.place)) < 120;
  };
  const timer = setInterval(tick, 1000);
  desk.onLeave(() => clearInterval(timer));

  // ---- jobs

  desk.onLeave(phone.onNotice(({ name, data, meta }) => {
    if (name !== "job-offered" || meta.replayed || job) return;
    offer = data as JobOffer;
    draw();
  }));
  const answer = async (take: boolean) => {
    const { order } = offer!;
    offer = undefined;
    problem = "";
    try {
      const room = await phone.client.join(OrderRoom, order);
      if (!desk.open()) {
        await room.leave();
        return;
      }
      if (!take) {
        await room.request("pass");
        draw();
        return;
      }
      await room.request("take");
      await start(room);
    } catch (error) {
      problem = reasonOf(error);
    }
    draw();
  };
  /** Rides for an order from here on. */
  async function start(room: TypedRoom<OrderRoom>): Promise<void> {
    const mine = { room, view: room.view!, notes: [] as string[], code: "" };
    job = mine;
    lastJob.set(room.id);
    desk.onLeave(() => void (room.closed || room.leave().catch(() => undefined)));
    markStops(mine.view);
    const end = (words: string) => {
      if (job !== mine) return;
      job = ride = undefined;
      trip++;
      lastJob.clear();
      way?.set(undefined);
      unmark();
      problem = words;
      if (!room.closed) void room.leave().catch(() => undefined);
    };
    // The view of someone who has only just taken the job is from before they did.
    let known = false;
    const look = () => {
      const { status, reason, courier } = mine.view;
      known ||= courier === me;
      if (status === "delivered") end("Delivered. Well done.");
      else if (status === "cancelled") end(`The order is off: ${reason ?? ""}`);
      else if (known && courier !== me) end("Your phone was silent for too long. Another courier has the job.");
      draw();
    };
    desk.onLeave(room.onSnapshot((view) => {
      mine.view = view;
      look();
    }));
    desk.onLeave(room.on("note", (note: OrderNote) => {
      if (note.from !== me) mine.notes.push(note.text);
      draw();
    }));
    desk.onLeave(room.on("step", (step, { replayed }) => {
      // What was missed is in the snapshot that comes right after it.
      if (replayed) return;
      mine.view = { ...mine.view, status: step.status, courier: step.courier, reason: step.text };
      if (step.kind === "picked-up") {
        // The shop has had its turn: the camera needs only the door from here on.
        markStops(mine.view);
        void go();
      }
      look();
    }));
    desk.onLeave(room.onClosed(() => {
      end("The order is over.");
      draw();
    }));
    if (job === mine) await go();
  }

  // ---- the panel

  let shown = "";
  function draw(): void {
    // Typing a code must not be interrupted by a new picture of the same thing.
    const key = JSON.stringify([offer?.order, offer && Math.ceil((Date.parse(offer.until) - Date.now()) / 1000), job?.view.status, job?.notes.length, near(), problem, job?.room.id]);
    if (key === shown) return;
    shown = key;
    const button = (name: string, work: () => Promise<unknown>, className = "main", disabled = false) => {
      const made = h("button", { type: "button", className, disabled }, name);
      made.onclick = async () => {
        made.disabled = true;
        problem = "";
        try {
          await work();
        } catch (error) {
          problem = reasonOf(error);
        }
        shown = "";
        draw();
      };
      return made;
    };
    const wrong = problem ? h("p", { className: "problem", attr: { role: "status" } }, problem) : null;
    if (offer) {
      const left = Math.max(0, Math.ceil((Date.parse(offer.until) - Date.now()) / 1000));
      fill(body, h("h1", null, `A job from ${offer.shopName}`), h("p", { className: "big" }, h("span", null, String(left), h("small", null, " s"))),
        h("p", null, "Take it, or it goes to the next courier."), h("div", { className: "acts" }, button("Take it", () => answer(true)), button("Pass", () => answer(false), "quiet")));
      return;
    }
    if (!job) {
      fill(body, h("h1", null, "Waiting for a job"), h("p", null, stage ? "It goes to a free courier near the shop. Click the map to ride closer to one." : "It goes to a free courier near the shop."), wrong);
      return;
    }
    const { view, room, notes } = job;
    const heard = notes.length ? h("div", { className: "heard" }, ...notes.map((note) => h("p", null, `${nameOf(view.customer)}: “${note}”`))) : null;
    const rest: (Node | string)[] = [];
    if (view.status === "cooking" || view.status === "ready") {
      rest.push(h("h1", null, near() ? (view.status === "ready" ? "The food is ready" : "Still cooking") : `Ride to ${view.shopName}`),
        button("I have the food", () => room.request("pick-up"), "main", !near() || view.status !== "ready"));
    } else if (view.status === "on-the-way") {
      rest.push(h("h1", null, `Bring it to ${nameOf(view.customer)}`), h("p", null, view.address), button("I am at the door", () => room.request("at-door"), "main", !near()));
    } else {
      const field = h("input", { type: "text", inputMode: "numeric", maxLength: 4, autocomplete: "off", attr: { "aria-label": "The customer’s code" } });
      field.value = job.code;
      field.oninput = () => (job!.code = field.value);
      rest.push(h("h1", null, "Ask for the code"), h("div", { className: "note" }, field, button("Hand over", async () => {
        const { delivered, triesLeft } = await room.request("hand-over", { code: field.value.trim() });
        if (!delivered) throw new Error(`That is not the code. ${triesLeft} tries left.`);
      }, "")));
    }
    fill(body, ...rest, heard, wrong, h("p", { className: "tip" }, stage && view.status !== "at-door" ? "Click the map to take another way." : ""));
  }
  draw();

  const open = lastJob.get();
  if (!open) return;
  try {
    const room = await phone.client.join(OrderRoom, open);
    if (!desk.open()) {
      await room.leave();
      return;
    }
    at = room.view!.courierAt ?? at;
    rider?.move(spotOf(at));
    await start(room);
  } catch {
    // The order is over, or someone else has the job by now.
    lastJob.clear();
  }
}
