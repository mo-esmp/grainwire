import { connect, NotConnectedError, RejectedError } from "@grainwire/client";
import type { ClosedInfo, GrainWireClient, TypedRoom } from "@grainwire/client";
import "@fontsource/caveat/latin-600.css";
import "@fontsource/gloock/latin-400.css";
import "@fontsource/saira-semi-condensed/latin-400.css";
import "@fontsource/saira-semi-condensed/latin-500.css";
import "@fontsource/saira-semi-condensed/latin-600.css";
import "@fontsource/saira-semi-condensed/latin-700.css";
import { createDesk, secondsLeft } from "./desk";
import { createHand } from "./hand";
import { Heist, roomOf, Shutters, Things } from "./heist";
import type { RoomName, World } from "./heist";
import { alarms, howItWorks, howToPlay, settings, steps } from "./howto";
import type { Side } from "./howto";
import { NightjarRoom } from "./nightjar.contract";
import { createScene } from "./scene";
import type { Museum } from "./scene";
import { createSound } from "./sound";
import { createStory, onShow } from "./story";
import type { Story } from "./story";
import "./style.css";
import { tipFor } from "./tips";

// The page around the two screens: it makes a heist or joins one, passes what the player does to the room, and shows
// what the room says. The rules are on the server. The commands, the events and their data are declared once, in
// Nightjar.Contracts/NightjarContract.cs, and building that project writes them into nightjar.contract.ts.

const $ = <E extends HTMLElement>(selector: string) => document.querySelector<E>(selector)!;
const body = document.body;
const stage = $<HTMLCanvasElement>("#stage");
const sheet = $("#sheet");
const still = matchMedia("(prefers-reduced-motion: reduce)").matches;
const debug = new URLSearchParams(location.search).has("debug");

let client: GrainWireClient | undefined;
let room: TypedRoom<NightjarRoom> | undefined;
let heist = new Heist();
let side: Side | undefined;
/** Set between the button that makes a heist and the join that creates its room. */
let making: { id: string; role: Side } | undefined;
/** Why there is nothing to play any more: a headline and the reason. */
let ended: [title: string, why: string] | undefined;
/** Whether the page with the instructions is open over the first page or over a heist. */
let reading = false;
/** Whether the agent has found out how to walk. */
let walked = false;
/** The introduction, while it runs. */
let story: Story | undefined;

// ---------------------------------------------------------------- who you are

const randomHex = (bytes: number) =>
  Array.from(crypto.getRandomValues(new Uint8Array(bytes)), (b) => b.toString(16).padStart(2, "0")).join("");

/**
 * The secret this player sits down with. It is kept for the tab, so a reload finds the seat again, and two tabs of one
 * browser are two players.
 */
function secret(): string {
  let value = sessionStorage.getItem("nightjar.secret");
  if (!value) sessionStorage.setItem("nightjar.secret", (value = randomHex(32)));
  return value;
}

// ---------------------------------------------------------------- the two screens

let museum: Museum;
try {
  museum = createScene(stage);
} catch (error) {
  sheet.innerHTML = `<div class="card"><h2>Nightjar needs WebGL</h2><p>This browser has it turned off, or has none.</p></div>`;
  sheet.hidden = false;
  throw error;
}

const sound = createSound();
const desk = createDesk($("#hacker"), museum, {
  flip(name, on) {
    sound.cue("press");
    tell((r) => r.request("flip", { name, on }));
  },
  breaker(number) {
    sound.cue("press");
    tell((r) => r.request("breaker", { number }));
  },
});
const hand = createHand($("#low"), {
  async use() {
    const at = heist.at;
    const { right } = await room!.request("use");
    if (!right) sound.cue(at?.startsWith("coat") ? "hangers" : "knock");
    return right;
  },
  async unlock(digits) {
    const { open } = await room!.request("unlock", { digits });
    if (!open) sound.cue("stuck");
    return open;
  },
  tell: (act) => tell(act),
  turned: () => sound.cue("dial"),
});

// ---------------------------------------------------------------- sound and picture

const SIMPLE = "nightjar.simple";
/** What the player chose for the picture. Without a choice, a computer that is too slow gets the simple one. */
let simple = localStorage.getItem(SIMPLE) === "yes";
let chosen = localStorage.getItem(SIMPLE) !== null;
museum.simplify(simple);

function simplify(on: boolean): void {
  simple = on;
  museum.simplify(on);
  fit(1);
  showSettings();
  void prepare();
}

// Any click or key lets the page make a sound: the first one is on the first page, or on the introduction.
for (const event of ["pointerup", "click", "keydown"]) {
  addEventListener(event, () => {
    sound.wake();
    $("#story small").hidden = sound.isAwake;
  });
}

/** Puts the button and the two settings, where they are on the page, in step with what is set. */
function showSettings(): void {
  $("#mute").setAttribute("aria-pressed", String(sound.volume > 0));
  const volume = document.querySelector<HTMLInputElement>("#volume");
  if (volume) volume.value = String(sound.volume);
  const picture = document.querySelector<HTMLInputElement>("#simple");
  if (picture) picture.checked = simple;
}
$("#mute").addEventListener("click", () => {
  sound.toggle();
  showSettings();
});

function fit(sharpness?: number): void {
  // The hacker sees the gallery through its cameras only, and the smallest picture is enough for those.
  if (body.dataset.screen === "hacker") museum.resize(320, 240, 1);
  else museum.resize(innerWidth, innerHeight, sharpness);
}

const pointer = (e: MouseEvent): [number, number] => {
  const r = stage.getBoundingClientRect();
  return [((e.clientX - r.left) / r.width) * 2 - 1, 1 - ((e.clientY - r.top) / r.height) * 2];
};
stage.addEventListener("click", (e) => {
  const { name, x, z } = museum.pick(...pointer(e));
  if (name) return goTo(name);
  // A click beyond a wall means the floor in front of it. The ways out have names of their own.
  const [x0, z0, x1, z1] = floors[shownRoom] ?? [x, z, x, z];
  goTo(`walk:${Math.max(x0, Math.min(x1, x))},${Math.max(z0, Math.min(z1, z))}`);
});
stage.addEventListener("pointermove", (e) => {
  if (e.pointerType !== "mouse") return;
  const [x, y] = pointer(e);
  if (!still) museum.nudge(x, y);
  stage.style.cursor = side === "agent" && museum.pick(x, y).name ? "pointer" : "";
});

/** The free floor of each room: x and z from, x and z to. */
const floors: Partial<Record<RoomName, [number, number, number, number]>> = {
  cloakroom: [8.3, 0.9, 13.5, 5.7],
  hall: [-7.7, 6.3, 13.5, 11.1],
  gallery: [-7.7, -5.7, 7.7, 5.7],
  vault: [-11.7, 2, -8.3, 5.7],
};

/** Where the keyboard can go in each room. On the way out there is only the next shutter. */
const places: Partial<Record<RoomName, [name: string, text: string][]>> = {
  cloakroom: [
    [Things.memo, "the memo"],
    ...[0, 1, 2, 3, 4, 5, 6, 7].map((i): [string, string] => [Things.coat(i), `coat ${i}`]),
    ["walk:11,6.9", "the lobby"],
  ],
  hall: [
    ["walk:13.3,9.3", "the lobby desk"],
    ["walk:5.4,10.8", "the east pillars"],
    ["walk:-1.9,10.8", "the west pillars"],
    [Things.door, "the gallery's door"],
    ["walk:11,5.2", "the cloakroom"],
  ],
  gallery: [
    ["walk:0.9,5.2", "the entrance"],
    ["walk:4.4,5.4", "the crates"],
    [Things.picture(0), "the harbour"],
    [Things.picture(1), "the lady"],
    [Things.picture(2), "the hills"],
    [Things.picture(3), "the fruit"],
    [Things.lock, "the vault"],
    ["walk:0,6.9", "the main hall"],
  ],
  vault: [
    [Things.lark, "the Lark"],
    ["walk:-6.9,3.4", "the gallery"],
  ],
};

let shownRoom: RoomName = "gallery";
let shownShutter: number | undefined;
/** The shutter that is in the way now, if the shutters are down. */
const nextShutter = () => (heist.view.stage === "escape" ? heist.view.escape?.open : undefined);
/** Turns both screens to the room the agent is in now. */
function showRoom(room: RoomName): void {
  shownRoom = room;
  shownShutter = nextShutter();
  if (side === "hacker") desk.turnTo(room);
  const nav = $("#places");
  const focused = nav.contains(document.activeElement);
  const ways: [name: string, text: string][] =
    shownShutter === undefined ? (places[room] ?? []) : shownShutter < Shutters ? [[Things.shutter(shownShutter), "the next shutter"]] : [];
  nav.replaceChildren(
    ...ways.map(([name, text]) => {
      const coat = /^coat-(\d)$/.exec(name)?.[1];
      const number = coat && heist.view.hands?.tickets[Number(coat)];
      const button = document.createElement("button");
      button.dataset.go = name;
      button.textContent = `Walk to ${number ? `coat ${number}` : text}`;
      button.addEventListener("click", () => goTo(name));
      return button;
    }),
  );
  if (focused) nav.querySelector("button")?.focus();
}

/** Sends the agent to a thing by its name, or to a place: "walk:x,z". The server finds the way, and the mark shows its end. */
function goTo(name: string): void {
  const { stage, paused } = heist.view;
  if (side !== "agent" || (stage !== "playing" && stage !== "escape") || paused) return;
  const [x = 0, z = 0] = name.startsWith("walk:") ? name.slice(5).split(",").map(Number) : [];
  tell((r) => r.request("go", { x, z, thing: name.startsWith("walk:") ? null : name }));
}

// ---------------------------------------------------------------- what is said over them

let toastTimer: ReturnType<typeof setTimeout> | undefined;
function toast(text: string, seconds = 3): void {
  const element = $("#toast");
  element.textContent = text;
  element.hidden = false;
  clearTimeout(toastTimer);
  toastTimer = setTimeout(() => (element.hidden = true), seconds * 1000);
}

let tipSince = 0;
/** Shows what to do next. A tip stays long enough to be read, whatever happens meanwhile. */
function showTip(side: Side, world: World): void {
  if ((heist.view.stage !== "playing" && heist.view.stage !== "escape") || world.time - tipSince < 1.5) return;
  const tip = tipFor(side, heist, world, walked);
  if ($("#tip").textContent === tip) return;
  $("#tip").textContent = tip;
  tipSince = world.time;
}

/** The time that is left on the way out. The hacker has it in the line over the map as well. */
function showCountdown(world: World): void {
  const element = $("#countdown");
  const on = heist.view.stage === "escape" && !heist.view.paused;
  if (element.hidden === on) element.hidden = !on;
  if (!on) return;
  const left = secondsLeft(heist.view, world.clock);
  const text = minutes(left * 1000);
  if (element.textContent !== text) element.textContent = text;
  element.classList.toggle("soon", left <= 20);
}

/** Sends the room something. What it refuses is told to the player; nothing else has to happen, because nothing changed. */
function tell(act: (room: TypedRoom<NightjarRoom>) => Promise<unknown>): void {
  if (!room) return;
  act(room).catch((error: unknown) => {
    // Without a connection the page says so already.
    if (error instanceof RejectedError) toast(error.reason ?? "That is not possible now.");
    else if (!(error instanceof NotConnectedError)) console.warn(error);
  });
}

const minutes = (ms: number) => `${Math.floor(ms / 60_000)}:${String(Math.floor(ms / 1000) % 60).padStart(2, "0")}`;

/** The words over the screen, or undefined while the heist is on. */
function words(): string | undefined {
  if (ended !== undefined) return `<h2>${ended[0]}</h2><p>${ended[1]}</p><div class="row"><a class="main" href="#/">New heist</a></div>`;
  if (body.dataset.screen === "home") {
    if (reading) return `${howItWorks()}${settings}<div class="row stay"><button class="main" id="read">Back</button></div>`;
    return `<h1>Nightjar</h1>
      <p>A museum at night and two thieves. The agent is inside and sees what is there. The hacker has the map, the switches and the papers. Neither gets the golden Lark out alone.</p>
      <p>Call each other: talking is the game.</p>
      <div class="row"><button class="main" data-make="agent">Be the agent</button><button class="main" data-make="hacker">Be the hacker</button><button class="plain" id="help-home">How to play</button></div>`;
  }

  if (!room) return `<h2>Finding the heist…</h2>`;
  if (client?.state !== "connected") return `<h2>Your connection is gone</h2><p>Trying again. Your place is kept for a minute.</p>`;
  const { view } = heist;
  if (view.stage === "waiting") {
    return `<h2>Send this link to your partner</h2>
      <div class="row"><input id="link" readonly aria-label="Link for your partner" value="${location.origin}${location.pathname}#${location.hash.slice(1)}" /><button class="main" id="copy">Copy link</button></div>
      <p>Call each other before you start: the game has no voice chat. While you wait, read what you will do.</p>${howToPlay(side!)}`;
  }

  if (story && view.stage === "briefing") return undefined;
  if (view.stage === "briefing") {
    const button = view.ready?.includes(side!) ? "" : `<button class="main" id="ready">I am ready</button>`;
    return `${howToPlay(side!)}${settings}<div class="row stay">${button}<p id="partner" role="status"></p></div>`;
  }

  if (view.paused) return `<h2>Your partner's connection is gone</h2><p>The heist stands still and waits a minute for them.</p>`;
  if (view.stage === "won" || view.stage === "lost") {
    // First they see how it ended.
    const wait = (view.overAt ?? 0) + 1200 - heist.clock.time;
    if (wait > 0) {
      setTimeout(show, wait);
      return undefined;
    }

    if (view.stage === "lost") {
      return `<h2>The police were faster</h2><p>The street was one minute and a half away. You still have the Lark in your hands: try the way out again, with other symbols on the shutters.</p>
        <div class="row"><button class="main" id="retry">Try the way out again</button><button class="plain" id="again">New heist</button></div>`;
    }

    const tries = view.tries === 0 ? "without an alarm" : view.tries === 1 ? "at the second try" : `after ${view.tries} failed tries`;
    return `<h2>The Lark is yours</h2><p>Out of the museum in <b id="took">${minutes(view.overAt ?? 0)}</b>, ${tries}.</p>
      <div class="row"><button class="main" id="again">Play again</button><a class="plain" href="#/">Leave</a></div>
      <p>The next heist has another coat, another fake, other codes and other rounds.</p>`;
  }

  if (reading) {
    return `${howToPlay(side!)}${settings}<div class="row stay"><button class="main" id="read">Back to the heist</button><p>It goes on while you read.</p></div>`;
  }

  return undefined;
}

/** What the other one does while the two read how to play. */
function partner(): string {
  if (room?.members.some((member) => member.status !== "online")) return "Your partner's connection is gone. Waiting for them…";
  const { ready = [] } = heist.view;
  if (ready?.includes(side!)) return "The heist begins when your partner is ready.";
  return ready?.length ? "Your partner is ready." : "Your partner is here and reads this too.";
}

let shownWords: string | undefined;
/** Puts the page in step with the heist. */
function show(event = ""): void {
  const { view, clock } = heist;
  body.dataset.stage = view.stage;
  body.classList.toggle("alarm", view.stage === "alarm");

  const next = words();
  if (next !== shownWords) {
    shownWords = next;
    sheet.innerHTML = next ? `<div class="card">${next}</div>` : "";
    sheet.hidden = !next;
    sheet.classList.toggle("wide", !!next?.includes("steps"));
    sheet.scrollTop = 0;
    showSettings();
    // An open sheet covers the screen, so nothing under it takes the keyboard.
    for (const screen of document.querySelectorAll<HTMLElement>("main")) screen.inert = !!next || !!story;
  }

  const banner = $("#banner");
  banner.hidden = view.stage !== "alarm" || (!!next && !reading);
  const why = view.alarm && side && alarms[view.alarm.cause]?.[side];
  if (why && banner.dataset.shown !== why.join()) {
    banner.dataset.shown = why.join();
    banner.replaceChildren(
      Object.assign(document.createElement("b"), { textContent: `${why[0]} You start again from the door of this room.` }),
      why[1],
    );
  }

  const status = document.querySelector("#partner");
  if (status && status.textContent !== partner()) status.textContent = partner();
  $("#coach").hidden = (view.stage !== "playing" && view.stage !== "escape") || !!next || !side;
  if (side === "agent") hand.show(view);
  museum.dress(heist.hasBegun ? view.hands : onShow);
  if (side === "hacker") desk.sync(view, clock.time, event);
}

sheet.addEventListener("click", (e) => {
  const target = e.target as HTMLElement;
  if (target.dataset.make) make(target.dataset.make as Side);
  if (target.id === "ready") tell((r) => r.request("ready"));
  if (target.id === "help-home") read(true);
  if (target.id === "read") read(false);
  if (target.id === "again") tell((r) => r.request("again"));
  if (target.id === "retry") tell((r) => r.request("retry"));
  if (target.id === "copy") void copyLink(target);
});
sheet.addEventListener("input", (e) => {
  const target = e.target as HTMLInputElement;
  if (target.id === "volume") {
    sound.volume = target.valueAsNumber;
    showSettings();
  }

  if (target.id === "simple") {
    chosen = true;
    localStorage.setItem(SIMPLE, target.checked ? "yes" : "no");
    simplify(target.checked);
  }
});
// A slider that is let go says how loud that is.
sheet.addEventListener("change", (e) => {
  if ((e.target as HTMLElement).id === "volume") sound.cue("ready");
});

/** Opens or closes the instructions, and leaves the keyboard where they were opened. */
function read(open: boolean): void {
  reading = open;
  show();
  (open ? $("#read") : (document.querySelector<HTMLElement>("#help-home") ?? $("#help"))).focus({ preventScroll: true });
}

$("#help").addEventListener("click", () => read(true));
addEventListener("keydown", (e) => {
  if (e.key !== "Escape") return;
  if (story) story.end();
  else if (reading) read(false);
});

/** The introduction, for a player who has not seen it at this link. */
function tellStory(id: string): void {
  if (story || heist.view.stage !== "briefing" || sessionStorage.getItem("nightjar.story") === id) return;
  body.dataset.screen = "story";
  fit();
  story = createStory($("#story"), side!, sound.cue, still, () => {
    sessionStorage.setItem("nightjar.story", id);
    story = undefined;
    if (body.dataset.screen !== "story") return; // the page has gone somewhere else
    body.dataset.screen = side!;
    fit();
    show();
    sheet.querySelector<HTMLElement>("#ready")?.focus({ preventScroll: true });
  });
}

async function copyLink(button: HTMLElement): Promise<void> {
  const link = $<HTMLInputElement>("#link");
  link.select();
  try {
    await navigator.clipboard.writeText(link.value);
    button.textContent = "Copied";
  } catch {
    // Without https a page may not write there. The link is selected, so the keyboard does it.
    button.textContent = "Press Ctrl+C";
  }
}

// ---------------------------------------------------------------- making and joining a heist

function make(role: Side): void {
  making = { id: randomHex(16), role };
  location.hash = `#/h/${making.id}`;
}

async function route(): Promise<void> {
  const id = /^#\/h\/([A-Za-z0-9_-]+)$/.exec(location.hash)?.[1];
  const old = room;
  room = undefined;
  side = undefined;
  ended = undefined;
  reading = walked = false;
  heist = new Heist();
  body.dataset.screen = id ? "joining" : "home";
  story?.end();
  fit();
  show();
  if (old && !old.closed) await old.leave().catch(() => {});
  if (id) await join(id, making?.id === id ? making.role : undefined);
}

async function join(id: string, role: Side | undefined): Promise<void> {
  const here = () => location.hash === `#/h/${id}`;
  try {
    if (!client) {
      client = await connect({ url: `${location.protocol === "https:" ? "wss" : "ws"}://${location.host}/mqtt`, token: secret() });
      client.onStateChange((state) => {
        // The heist may stand still by now. The snapshot after the reconnect says what its clock reads.
        if (state !== "connected") heist.clock.stop(heist.clock.time);
        show();
      });
    }

    const joined = await client.join(NightjarRoom, id, { create: role !== undefined, options: { role } });
    making = undefined;
    if (!here()) return void joined.leave().catch(() => {});
    side = joined.you?.role === "hacker" ? "hacker" : "agent";
    room = joined;
  } catch (error) {
    if (here()) end("You are not in", whyNot(error));
    return;
  }

  body.dataset.screen = side;
  fit();
  $("#countdown").hidden = true;
  // One line of advice for both sides, on the part of the screen that has room for it.
  $(side === "hacker" ? ".big" : "#agent").append($("#coach"));
  room.onPresence(() => show());
  room.onClosed((closed) => {
    if (here()) end("The heist is over", whyClosed(closed));
  });
  heist.follow(room, (event) => {
    const { agent, done } = heist.view;
    if (event === "agent" && agent.pace > 0) {
      walked = true;
      const { x, z } = agent.path.at(-1)!;
      museum.mark(x, z, performance.now() / 1000);
    }
    if (event === "done") {
      toast(steps[done.at(-1)!]![side!], 5);
      if (side === "hacker") desk.turnTo(shownRoom); // what is asked for next may be on another paper
    }
    if (event === "briefing") tellStory(id);
    sound.changed(event, side!, heist.view);
    if (event === "scene" || event === "snapshot") {
      hand.forget();
      const { x, z } = agent.path[0]!;
      showRoom(roomOf(x, z));
    }
    show(event);
  });
  const { x, z } = heist.view.agent.path[0]!;
  showRoom(roomOf(x, z));
  tellStory(id);
  show();
}

function end(title: string, why: string): void {
  ended = [title, why];
  room = undefined;
  story?.end();
  show();
}

function whyNot(error: unknown): string {
  if (error instanceof Error && "code" in error && error.code === "room-not-found") return "There is no heist at this link any more.";
  if (error instanceof RejectedError) return "This heist has its two players already.";
  console.warn(error);
  return "The server does not answer. Try again in a moment.";
}

const whyClosed = ({ reason }: ClosedInfo) =>
  reason === "closed" ? "Your partner has left." : reason === "removed" ? "You were away for too long." : "The server has lost it.";

// ---------------------------------------------------------------- drawing

let last = 0;
/** Since when the frames say something about the computer: while the shaders are built, every computer is slow. */
let tuning = Infinity;
const times: number[] = [];
/** The time of a frame from which on the computer is too slow. A phone that saves power draws one every 33 ms at best. */
const SLOW = 40;

/** Builds the shaders for the picture as it is set, and judges the computer only when they are there. */
async function prepare(): Promise<void> {
  tuning = Infinity;
  await museum.warm();
  tuning = performance.now() + 4000;
}

/** Makes the picture less sharp on a computer that is too slow for it, by the usual time of a frame. */
function tune(now: number, ms: number): void {
  if (body.dataset.screen === "hacker" || now < tuning) return;
  times.push(ms);
  // A very slow computer would take minutes for as many frames as a fast one draws in a moment.
  if (times.length < 90 && (times.length < 10 || now - tuning < 3000)) return;
  const usual = times.sort((a, b) => a - b)[times.length >> 1]!;
  times.length = 0;
  tuning = now;
  const sharpness = museum.scale();
  if (usual > SLOW && sharpness <= 0.65 && !simple && !chosen) {
    simplify(true);
    if (side) toast("The picture is simpler now, so that it runs smoothly. You can change it under How to play.", 6);
    return;
  }

  const next = usual > SLOW ? Math.max(0.65, sharpness - 0.12) : usual < 20 ? Math.min(1, sharpness + 0.06) : sharpness;
  if (next !== sharpness) fit(next);
}

function draw(now: number): void {
  const ms = last ? now - last : 16;
  last = now;
  tune(now, ms);
  const dt = Math.min(0.05, ms / 1000);
  const at = performance.timeOrigin + performance.now();
  const calm = heist.world(now / 1000);
  const world = story?.world(calm) ?? calm;
  museum.update(dt, world);
  sound.frame(side, world, heist.view);
  if (body.dataset.screen === "hacker") desk.draw(dt, world, heist.view);
  else museum.render();
  if (side && heist.hasBegun) {
    if (world.room !== shownRoom || nextShutter() !== shownShutter) showRoom(world.room);
    showTip(side, world);
    showCountdown(world);
  }
  if (debug) {
    const { x, z } = world.agent;
    const text = $("#debug");
    text.textContent = `clock ${(world.clock / 1000).toFixed(2)} s\nagent ${x.toFixed(2)}, ${z.toFixed(2)}\nframe ${ms.toFixed(0)} ms, sharpness ${museum.scale().toFixed(2)}`;
    // For the tests: what the heist's clock read at which time of day, and who is where.
    const guards = world.guards.map((guard) => guard.room).join(" ");
    Object.assign(text.dataset, {
      clock: world.clock,
      x,
      z,
      at,
      guards,
      room: world.room,
      looped: world.looped,
      heard: sound.heard.join(" "),
      shaders: museum.gl.info.programs?.length,
    });
  }
}

/**
 * The least time between two pictures, in milliseconds. Many screens ask for 120 a second, and nobody sees the difference
 * from 60 here. On the hacker's desk and behind the first page little moves, and about 30 are enough.
 */
const pause = () => (side === "agent" || story ? 9 : 26);

function loop(now: number): void {
  // The first pictures take a slow computer seconds. A player who comes by the link gets their seat before that.
  if (now - last > pause() && (room || ended !== undefined || body.dataset.screen === "home")) draw(now);
  requestAnimationFrame(loop);
}

$("#debug").hidden = !debug;
showSettings();
addEventListener("resize", () => fit());
addEventListener("hashchange", () => void route());
void route().then(prepare);
requestAnimationFrame(loop);
