// What the agent has before them: the memo, a coat, a painting from close by, the vault's lock, the Lark, or a shutter. Over
// it stands what they know already and still need.
import type { TypedRoom } from "@grainwire/client";
import { Things } from "./heist";
import type { HeistView, NightjarRoom } from "./nightjar.contract";
import { paint, shapeOf, titleOf, wordsFor } from "./paintings";
import { icon } from "./symbols";

/** What the agent does with it. */
export interface Deeds {
  /** Uses what is there. True when it was the right thing. */
  use: () => Promise<boolean>;
  unlock: (digits: number[]) => Promise<boolean>;
  /** Runs something that the server may refuse, and tells the player why. */
  tell: (act: (room: TypedRoom<NightjarRoom>) => Promise<unknown>) => void;
  /** A dial of the lock was turned. */
  turned: () => void;
}

const element = <K extends keyof HTMLElementTagNameMap>(tag: K, props: Partial<HTMLElementTagNameMap[K]> = {}) =>
  Object.assign(document.createElement(tag), props);
const words = (text: string) => element("p", { textContent: text });

/** The panel in the corner of the agent's screen. */
export function createHand(root: HTMLElement, { use, unlock, tell, turned }: Deeds) {
  const form = root.querySelector<HTMLFormElement>("#hand")!;
  const known = root.querySelector<HTMLElement>("#known")!;
  let digits = [0, 0, 0];
  let shown = "";
  let shownKnown = "";
  let act: (() => Promise<boolean>) | undefined;
  /** What happened at a thing, for as long as the agent stands there. */
  let told = "";

  form.addEventListener("submit", (e) => {
    e.preventDefault();
    const doing = act;
    if (!doing) return;
    tell(async () => {
      if (await doing()) return;
      const small = form.querySelector("small");
      if (!small) return;
      small.textContent = told;
      form.classList.remove("wrong");
      void form.offsetWidth; // so that the same animation starts again
      form.classList.add("wrong");
    });
  });

  const button = (text: string) => element("button", { textContent: text, className: "deed" });
  const note = (text = "") => {
    const small = element("small", { textContent: text });
    small.setAttribute("role", "status");
    return small;
  };

  function turnDial(dials: HTMLElement, i: number, digit: number): void {
    digits[i] = digit;
    turned();
    dials.children[i]!.querySelector("b")!.textContent = String(digit);
    form.querySelector("small")!.textContent = "";
  }

  function lock(symbols: readonly string[]): Node[] {
    const dials = element("div", { id: "dials" });
    dials.append(
      ...symbols.map((symbol, i) => {
        const dial = element("button", { type: "button", innerHTML: `${icon(symbol)}<b>${digits[i]}</b>` });
        dial.dataset.symbol = symbol;
        dial.setAttribute("aria-label", `Dial under the ${symbol}`);
        dial.addEventListener("click", () => turnDial(dials, i, (digits[i]! + 1) % 10));
        dial.addEventListener("keydown", (e) => {
          if (!/^\d$/.test(e.key)) return;
          turnDial(dials, i, Number(e.key));
          ((dials.children[i + 1] as HTMLElement | undefined) ?? form.querySelector<HTMLElement>(".deed"))?.focus();
        });
        return dial;
      }),
    );
    return [words("Vault lock"), dials, button("Turn the handle"), note("Only your partner knows the numbers.")];
  }

  /** What is in the panel at a thing, or nothing. */
  function contents({ hands, done, stage, escape }: HeistView): Node[] {
    const at = hands?.at;
    if (!hands || !at) return [];
    if (stage === "escape") {
      if (!hands.plate) return [];
      const plate = element("div", { id: "plate", innerHTML: hands.plate.map(icon).join("") });
      plate.dataset.symbols = hands.plate.join(" ");
      plate.setAttribute("role", "img");
      plate.setAttribute("aria-label", hands.plate.join(", then "));
      return [words(`Shutter ${(escape?.open ?? 0) + 1} of 4`), plate, note(`Say it out loud: ${hands.plate.join(", then ")}.`)];
    }

    if (stage !== "playing") return [];
    if (at === Things.memo) {
      return [
        words("The memo on the counter"),
        element("blockquote", { textContent: `The key card for the gallery is in the coat of ${hands.memo}.` }),
      ];
    }

    if (at.startsWith("coat-")) {
      if (done.includes("card")) return [];
      act = use;
      told = "Only a handkerchief. And the hangers rattled.";
      return [words(`Coat number ${hands.tickets[Number(at.slice(5))]}`), button("Search the pockets"), note()];
    }

    if (at === Things.door && !done.includes("door")) {
      return [words("The gallery's door"), note("Locked. It wants a key card, and one of the coats has it.")];
    }

    if (at.startsWith("picture-")) {
      const picture = hands.pictures[Number(at.slice(8))]!;
      const canvas = element("canvas", { height: 380, width: Math.round(380 * shapeOf(picture)) });
      paint(canvas.getContext("2d")!, canvas.width, canvas.height, picture);
      canvas.setAttribute("role", "img");
      canvas.setAttribute("aria-label", wordsFor(picture).join(", "));
      if (done.includes("fake")) return [words(titleOf(picture)), canvas];
      act = use;
      told = "Nothing behind it. This one is real, and somebody heard you.";
      return [words(titleOf(picture)), canvas, button("Look behind it"), note()];
    }

    if (at === Things.lock && !done.includes("vault")) {
      if (!hands.symbols)
        return [words("Vault lock"), note("Three dials for three symbols, but which? They are behind the fake painting.")];
      act = () => unlock(digits);
      told = "It does not open, and the guards heard it.";
      return lock(hands.symbols);
    }

    if (at === Things.lark && !done.includes("lark")) {
      act = use;
      return [words("The Lark, a clockwork bird of gold"), button("Take it"), note("Every shutter will come down. Be ready to run.")];
    }

    return [];
  }

  /** What to keep in mind on the way to the next thing. */
  function reminder({ hands, done, stage }: HeistView): string {
    if (!hands || stage !== "playing") return "";
    if (hands.memo && !done.includes("card")) return `Find the coat of <b>${hands.memo}</b>`;
    if (done.includes("card") && !done.includes("door")) return "You have the <b>key card</b>";
    if (hands.symbols && !done.includes("vault")) return `For the vault: ${hands.symbols.map(icon).join("")}`;
    return "";
  }

  return {
    /** Shows what the agent stands at. */
    show(view: HeistView): void {
      const { hands, done, stage, escape } = view;
      const key = JSON.stringify([hands, done, stage, escape?.open]);
      if (key !== shown) {
        shown = key;
        act = undefined;
        told = "";
        const next = contents(view);
        form.replaceChildren(...next);
        form.hidden = next.length === 0;
        form.dataset.at = hands?.at ?? "";
        form.classList.remove("wrong");
      }

      const now = reminder(view);
      if (now !== shownKnown) {
        shownKnown = now;
        known.innerHTML = now;
        known.hidden = !now;
      }
    },

    /** Turns the dials back: for a new scene, which may be a new heist. */
    forget(): void {
      digits = [0, 0, 0];
      shown = "";
    },
  };
}
