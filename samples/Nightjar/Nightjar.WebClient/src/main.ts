import { connect, NotConnectedError, RejectedError } from "@grainwire/client";
import type { ClosedInfo, GrainWireClient, TypedRoom } from "@grainwire/client";
import "@fontsource/caveat/latin-600.css";
import "@fontsource/gloock/latin-400.css";
import "@fontsource/saira-semi-condensed/latin-400.css";
import "@fontsource/saira-semi-condensed/latin-500.css";
import "@fontsource/saira-semi-condensed/latin-600.css";
import "@fontsource/saira-semi-condensed/latin-700.css";
import { createDesk } from "./desk";
import { Heist } from "./heist";
import type { World } from "./heist";
import { alarms, howItWorks, howToPlay } from "./howto";
import type { Side } from "./howto";
import { NightjarRoom } from "./nightjar.contract";
import { createScene } from "./scene";
import type { Gallery } from "./scene";
import "./style.css";
import { icon } from "./symbols";
import { tipFor } from "./tips";

// The page around the two screens: it makes a heist or joins one, passes what the player does to the room, and shows
// what the room says. The rules are on the server. The commands, the events and their data are declared once, in
// Nightjar.Contracts/NightjarContract.cs, and building that project writes them into nightjar.contract.ts.

const $ = <E extends HTMLElement>(selector: string) => document.querySelector<E>(selector)!;
const body = document.body;
const stage = $<HTMLCanvasElement>("#stage");
const sheet = $("#sheet");
const lock = $<HTMLFormElement>("#lock");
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

let gallery: Gallery;
try {
  gallery = createScene(stage);
} catch (error) {
  sheet.innerHTML = `<div class="card"><h2>Nightjar needs WebGL</h2><p>This browser has it turned off, or has none.</p></div>`;
  sheet.hidden = false;
  throw error;
}

const desk = createDesk($("#hacker"), gallery, (name, on) => tell((r) => r.request("flip", { name, on })));
const dials = $("#dials");
let digits = [0, 0, 0];
let shownLock = "";

function fit(sharpness?: number): void {
  // The hacker sees the gallery through its cameras only, and the smallest picture is enough for those.
  if (side === "hacker") gallery.resize(320, 240, 1);
  else gallery.resize(innerWidth, innerHeight, sharpness);
}

const pointer = (e: MouseEvent): [number, number] => {
  const r = stage.getBoundingClientRect();
  return [((e.clientX - r.left) / r.width) * 2 - 1, 1 - ((e.clientY - r.top) / r.height) * 2];
};
stage.addEventListener("click", (e) => {
  const [x, z] = gallery.pick(...pointer(e));
  // A click on a wall means the floor in front of it, one far outside means nothing.
  if (Math.abs(x) < 9 && Math.abs(z) < 7) walk(x, z);
});
if (!still) {
  stage.addEventListener("pointermove", (e) => {
    if (e.pointerType === "mouse") gallery.nudge(...pointer(e));
  });
}

for (const button of document.querySelectorAll<HTMLButtonElement>("[data-go]")) {
  const [x, z] = button.dataset.go!.split(",").map(Number);
  button.addEventListener("click", () => walk(x!, z!));
}

function walk(x: number, z: number): void {
  if (side !== "agent" || heist.view.stage !== "playing" || heist.view.paused) return;
  gallery.mark(Math.max(-7.7, Math.min(7.7, x)), Math.max(-5.7, Math.min(5.7, z)), performance.now() / 1000);
  tell((r) => r.request("go", { x, z }));
}

function turnDial(i: number, digit: number): void {
  digits[i] = digit;
  dials.children[i]!.querySelector("b")!.textContent = String(digit);
  $("#told").textContent = "";
}

lock.addEventListener("submit", (e) => {
  e.preventDefault();
  tell(async (r) => {
    const { open } = await r.request("unlock", { digits });
    if (open || heist.view.stage !== "playing") return;
    $("#told").textContent = "It does not open, and the guards heard it.";
    lock.classList.remove("wrong");
    void lock.offsetWidth; // so that the same animation starts again
    lock.classList.add("wrong");
  });
});

/** Shows the lock from when the agent has read it. Its handle turns only while they stand there. */
function showLock(): void {
  const { lock: symbols, stage: now } = heist.view;
  lock.hidden = side !== "agent" || !symbols || now !== "playing";
  if (!symbols) return;
  if (shownLock !== symbols.join()) {
    shownLock = symbols.join();
    digits = [0, 0, 0];
    $("#told").textContent = "Only your partner knows the numbers.";
    dials.replaceChildren(
      ...symbols.map((symbol, i) => {
        const dial = document.createElement("button");
        dial.type = "button";
        dial.dataset.symbol = symbol;
        dial.setAttribute("aria-label", `Dial under the ${symbol}`);
        dial.innerHTML = `${icon(symbol)}<b>0</b>`;
        dial.addEventListener("click", () => turnDial(i, (digits[i]! + 1) % 10));
        dial.addEventListener("keydown", (e) => {
          if (!/^\d$/.test(e.key)) return;
          turnDial(i, Number(e.key));
          ((dials.children[i + 1] as HTMLElement | undefined) ?? $("#handle")).focus();
        });
        return dial;
      }),
    );
  }

  const handle = $<HTMLButtonElement>("#handle");
  const here = heist.atLock;
  if (handle.disabled === here) {
    handle.disabled = !here;
    handle.textContent = here ? "Turn the handle" : "Go back to the vault";
  }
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
  if (heist.view.stage !== "playing" || world.time - tipSince < 1.5) return;
  const tip = tipFor(side, heist, world, walked);
  if ($("#tip").textContent === tip) return;
  $("#tip").textContent = tip;
  tipSince = world.time;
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
    if (reading) return `${howItWorks()}<div class="row stay"><button class="main" id="read">Back</button></div>`;
    return `<h1>Nightjar</h1>
      <p>A museum at night and two thieves. The agent is in the gallery and sees the guard coming. The hacker has the cameras, the door and the code. Neither gets the vault open alone.</p>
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

  if (view.stage === "briefing") {
    const button = view.ready?.includes(side!) ? "" : `<button class="main" id="ready">I am ready</button>`;
    return `${howToPlay(side!)}<div class="row stay">${button}<p id="partner" role="status"></p></div>`;
  }

  if (view.paused) return `<h2>Your partner's connection is gone</h2><p>The heist stands still and waits a minute for them.</p>`;
  if (view.stage === "open") {
    // First they see the vault swing open.
    const wait = (view.openedAt ?? 0) + 2600 - heist.clock.time;
    if (wait > 0) {
      setTimeout(show, wait);
      return undefined;
    }

    const tries = view.tries === 0 ? "without an alarm" : view.tries === 1 ? "after one alarm" : `after ${view.tries} alarms`;
    return `<h2>The vault is open</h2><p>The nightjar is yours in <b id="took">${minutes(view.openedAt ?? 0)}</b>, ${tries}.</p>
      <div class="row"><button class="main" id="again">Play again</button><a class="plain" href="#/">Leave</a></div>
      <p>The next heist has another code and another round.</p>`;
  }

  if (reading) {
    return `${howToPlay(side!)}<div class="row stay"><button class="main" id="read">Back to the heist</button><p>It goes on while you read.</p></div>`;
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
    // An open sheet covers the screen, so nothing under it takes the keyboard.
    for (const screen of document.querySelectorAll<HTMLElement>("main")) screen.inert = !!next;
  }

  const banner = $("#banner");
  banner.hidden = view.stage !== "alarm" || (!!next && !reading);
  const why = view.alarm && side && alarms[view.alarm.cause]?.[side];
  if (why && banner.dataset.shown !== why.join()) {
    banner.dataset.shown = why.join();
    banner.replaceChildren(
      Object.assign(document.createElement("b"), { textContent: `${why[0]} You start again from the entrance.` }),
      why[1],
    );
  }

  const status = document.querySelector("#partner");
  if (status && status.textContent !== partner()) status.textContent = partner();
  $("#coach").hidden = view.stage !== "playing" || !!next || !side;
  showLock();
  if (side === "hacker") desk.sync(view, clock.time, event);
}

sheet.addEventListener("click", (e) => {
  const target = e.target as HTMLElement;
  if (target.dataset.make) make(target.dataset.make as Side);
  if (target.id === "ready") tell((r) => r.request("ready"));
  if (target.id === "help-home") read(true);
  if (target.id === "read") read(false);
  if (target.id === "again") tell((r) => r.request("again"));
  if (target.id === "copy") void copyLink(target);
});

/** Opens or closes the instructions, and leaves the keyboard where they were opened. */
function read(open: boolean): void {
  reading = open;
  show();
  (open ? $("#read") : (document.querySelector<HTMLElement>("#help-home") ?? $("#help"))).focus({ preventScroll: true });
}

$("#help").addEventListener("click", () => read(true));
addEventListener("keydown", (e) => {
  if (e.key === "Escape" && reading) read(false);
});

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
  // One line of advice for both sides, on the part of the screen that has room for it.
  $(side === "hacker" ? ".big" : "#agent").append($("#coach"));
  room.onPresence(() => show());
  room.onClosed((closed) => {
    if (here()) end("The heist is over", whyClosed(closed));
  });
  heist.follow(room, (event) => {
    if (event === "agent" && heist.view.agent.pace > 0) walked = true;
    if (event === "alarm") $("#told").textContent = "";
    show(event);
  });
  show();
}

function end(title: string, why: string): void {
  ended = [title, why];
  room = undefined;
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
let began = 0;
const times: number[] = [];

/** Makes the picture less sharp on a computer that is too slow for it, by the usual time of a frame. */
function tune(now: number, ms: number): void {
  // Neither the start nor one long pause says anything about the computer.
  if (side === "hacker" || now - began < 4000 || ms > 250) return;
  times.push(ms);
  if (times.length < 90) return;
  const usual = times.sort((a, b) => a - b)[45]!;
  times.length = 0;
  const sharpness = gallery.scale();
  const next = usual > 30 ? Math.max(0.65, sharpness - 0.12) : usual < 14 ? Math.min(1, sharpness + 0.06) : sharpness;
  if (next !== sharpness) fit(next);
}

function draw(now: number): void {
  const ms = last ? now - last : 16;
  last = now;
  began ||= now;
  tune(now, ms);
  const dt = Math.min(0.05, ms / 1000);
  const at = performance.timeOrigin + performance.now();
  const world = heist.world(now / 1000);
  gallery.update(dt, world);
  if (side === "hacker") desk.draw(dt, world, heist.view);
  else gallery.render();
  if (side === "agent") showLock();
  if (side) showTip(side, world);
  if (debug) {
    const { x, z } = world.agent;
    const text = $("#debug");
    text.textContent = `clock ${(world.clock / 1000).toFixed(2)} s\nagent ${x.toFixed(2)}, ${z.toFixed(2)}\nframe ${ms.toFixed(0)} ms, sharpness ${gallery.scale().toFixed(2)}`;
    // For a test that compares two browsers: what the heist's clock read at which time of day.
    Object.assign(text.dataset, { clock: world.clock, x, z, at });
  }
}

function loop(now: number): void {
  // The first pictures take a slow computer seconds. A player who comes by the link gets their seat before that.
  if (room || ended !== undefined || body.dataset.screen === "home") draw(now);
  requestAnimationFrame(loop);
}

$("#debug").hidden = !debug;
addEventListener("resize", () => fit());
addEventListener("hashchange", () => void route());
void route().then(() => gallery.warm());
requestAnimationFrame(loop);
