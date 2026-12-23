import "@fontsource-variable/saira/wdth.css";
import { cityPage } from "./pages/city";
import { homePage } from "./pages/home";
import { kitchenPage } from "./pages/kitchen";
import { orderPage } from "./pages/order";
import { ridePage } from "./pages/ride";
import { h, reasonOf } from "./dom";
import { Stage } from "./map/stage";
import type { Desk, Page } from "./page";
import { Phone } from "./phone";
import { Wire } from "./wire";

declare global {
  interface Window {
    /** The map, for the browser tests, which click on places. */
    stage: Stage | undefined;
  }
}

const find = <T extends HTMLElement>(selector: string) => document.querySelector<T>(selector)!;
const panel = find("#panel");
const follow = find<HTMLButtonElement>("#follow");
const wire = new Wire(find("#wire"));

const PAGES: [pattern: RegExp, page: Page, tab: string][] = [
  [/^#\/order\/([\w.~-]{1,128})$/, orderPage, "#/"],
  [/^#\/ride$/, ridePage, "#/ride"],
  [/^#\/kitchen(?:\/([\w-]{1,40}))?$/, kitchenPage, "#/kitchen"],
  [/^#\/city$/, cityPage, "#/city"],
  [/^/, homePage, "#/"],
];

/** The connection there is, or the one that is on its way. A tab is one person at a time. */
let phone: { name: string; line: Promise<Phone> } | undefined;

function phoneOf(name: string): Promise<Phone> {
  if (phone?.name === name) return phone.line;
  void phone?.line.then((old) => old.close(), () => undefined);
  const line = Phone.open(name);
  phone = { name, line };
  line.catch(() => {
    if (phone?.line === line) phone = undefined;
  });
  return line;
}

const stage = Stage.open(find<HTMLCanvasElement>("#map"), find("#labels")).then((opened) => {
  window.stage = opened;
  opened.onHeld = (held) => (follow.hidden = !held);
  follow.onclick = () => opened.release();
  document.body.classList.add("drawn");
  return opened;
}, (error: unknown) => {
  console.error(error);
  document.body.classList.add("no-map");
  return undefined;
});

let turn = 0;
let leave: () => void = () => undefined;

async function route(): Promise<void> {
  leave();
  const mine = ++turn;
  const work: (() => void)[] = [];
  const open = () => mine === turn;
  leave = () => {
    for (const each of work.splice(0).reverse()) each();
  };
  const [match, page, tab] = PAGES.map(([pattern, each, name]) => [pattern.exec(location.hash), each, name] as const).find(([found]) => found)!;
  for (const link of document.querySelectorAll<HTMLAnchorElement>("nav a")) {
    if (link.getAttribute("href") === tab) link.setAttribute("aria-current", "page");
    else link.removeAttribute("aria-current");
  }
  panel.replaceChildren(h("p", { className: "wait" }, "One moment…"));
  panel.scrollTop = 0;
  follow.hidden = true;
  const drawn = await stage;
  if (!open()) return;
  const desk: Desk = {
    panel, stage: drawn, wire, open, phone: phoneOf,
    onLeave: (each) => {
      if (open()) work.push(each);
      else each();
    },
  };
  if (drawn) desk.onLeave(() => (drawn.onPick = undefined));
  try {
    await page(desk, match![1] ?? "");
  } catch (error) {
    if (!open()) return;
    leave();
    const again = h("button", { type: "button", className: "main" }, "Try again");
    again.onclick = () => void route();
    panel.replaceChildren(h("h1", null, "That did not work"), h("p", null, reasonOf(error)), again);
  }
}

addEventListener("hashchange", () => void route());
void route();
