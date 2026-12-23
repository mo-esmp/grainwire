import * as THREE from "three";
import { Stage } from "./stage";
import { views } from "./views";
import { DataField, STRUCK } from "./world";
import { HEIGHT, RADIUS } from "./silos";

declare global {
  interface Window {
    /** For the tests and for scripts/pictures.mjs, on a page opened with #test. */
    scene: { stage: Stage; field: DataField };
  }
}

/** Where the label of a silo is: at the top of its front. */
const LABEL = new THREE.Vector3(0, HEIGHT - 1.9, RADIUS);

/** Starts the scene behind a page: its canvas, its camera places, and the buttons that act on it. */
export async function start(name: string): Promise<void> {
  // The digits are painted once, so the font has to be there.
  await Promise.race([document.fonts.load('600 58px "JetBrains Mono"'), new Promise((resolve) => setTimeout(resolve, 1500))]).catch(() => {});

  const stops = [...document.querySelectorAll<HTMLElement>("[data-stop]")];
  const stage = new Stage(document.querySelector<HTMLCanvasElement>("#view")!, stops, views[name]!);
  const field = new DataField(stage);
  const buttons = name === "home" ? home(stage, field) : [];
  if (name === "features") trouble(stage, field);
  // Each move of the chess demo sends a wave over the field, from the room behind the boards.
  if (name === "built-with") document.addEventListener("match", () => field.ripple(9, -13, 26));
  field.stopped = name === "is-it-for-you";
  field.asleep = name === "404";
  stage.start(field);
  for (const button of buttons) button.disabled = false;
  document.body.classList.add("ready");
  if (location.hash === "#test") window.scene = { stage, field };
}

/** The features page: a server fails while the visitor reads what happens then, and is back when they go on. */
function trouble(stage: Stage, field: DataField): void {
  field.placed = () => {
    const away = Math.abs(stage.at - 5);
    if (field.stopped ? away > 0.6 : away < 0.15) field.strike();
  };
}

/** The home page: send an event through a room, and strike a silo. Returns the buttons for it. */
function home(stage: Stage, field: DataField): HTMLButtonElement[] {
  const element = <T extends HTMLElement>(id: string) => document.getElementById(id) as T;
  const send = element<HTMLButtonElement>("send");
  const strike = element<HTMLButtonElement>("strike");
  const packet = element("pin-packet");
  const servers = [...document.querySelectorAll<HTMLElement>(".pin.server")];
  const text = (target: HTMLElement, value: string) => {
    if (target.textContent !== value) target.textContent = value;
  };

  let travelling = false;
  field.travelled = (step, count) => {
    travelling = step === "command" || step === "event";
    send.disabled = step !== "done";
    text(packet, step === "command" ? "command: move e2 e4" : `event ${count}: moved`);
    text(element("say-room"), {
      command: "One player’s move goes to the room’s grain as a command.",
      commit: "The grain checks the move, applies it and commits it.",
      event: `Only then event ${count} leaves.`,
      done: `Everyone in the room has event ${count}, in the same order.`,
    }[step]);
  };
  field.changed = (state) => {
    text(strike, state === "back" ? "Strike a silo" : "Bring it back");
    text(element("say-servers"), {
      struck: "Direct hit. Server 2 is gone, and its three rooms are dark.",
      moved: "Its rooms carry on from the other silos, from their last save.",
      back: "Server 2 is back, and takes its rooms again.",
    }[state]);
  };
  document.addEventListener("trial", ({ detail }) => {
    if (detail === "check" || detail === "change") field.work("run");
    if (detail === "commit") field.work("send");
    if (detail === "reject") field.work("refuse");
  });
  send.onclick = () => field.send();
  strike.onclick = () => field.strike();
  field.siloTapped = () => {
    if (Math.abs(stage.at - 2) < 0.6) field.strike();
  };

  const point = new THREE.Vector3();
  let greeted = false;
  field.placed = () => {
    // The silo comes back when the visitor leaves it, so that no one finds it dark.
    if (field.stopped && Math.abs(stage.at - 2) > 0.6) field.strike();
    if (!greeted && stage.time > 3) {
      greeted = true;
      field.ripple(0, -6, 30);
    }
    stage.pin(packet, point.copy(field.packet).setY(field.packet.y + 0.6), travelling && Math.abs(stage.at - 1) < 0.5);
    for (const [i, pin] of servers.entries()) {
      const down = i === STRUCK && field.stopped;
      const rooms = field.load(i);
      text(pin, down ? `server ${i + 1}: down` : `server ${i + 1}: ${rooms} rooms`);
      pin.classList.toggle("down", down);
      stage.pin(pin, point.copy(field.silos[i]!.root.position).add(LABEL), Math.abs(stage.at - 2) < 0.4);
    }
  };
  return [send, strike];
}
