// The strip at the edge that shows what the room sends to this phone, as it arrives.

import type { EventMeta, Room } from "@grainwire/client";
import { h } from "./dom";

const MOST = 9;

export class Wire {
  private readonly list = h("ol", null);
  private last: { key: string; count: number; line: HTMLLIElement } | undefined;

  constructor(private readonly root: HTMLElement) {
    const button = h("button", { type: "button", className: "fold", attr: { "aria-expanded": "true" } }, "On the wire");
    button.onclick = () => {
      const folded = root.classList.toggle("folded");
      button.setAttribute("aria-expanded", String(!folded));
    };
    if (innerWidth < 1100) button.click();
    root.append(button, h("p", { className: "what" }, "Each line is a message from the order’s room to this phone."), this.list);
    root.hidden = true;
  }

  /** Shows what a room sends until the returned function is called. */
  watch(room: Pick<Room<unknown>, "onAny" | "onSnapshot">, describe: (name: string, data: unknown) => string): () => void {
    this.root.hidden = false;
    this.list.replaceChildren();
    this.last = undefined;
    const stops = [
      room.onSnapshot(() => this.add("snapshot", "how it stands now", "snapshot")),
      room.onAny((name, data, meta) => this.add(name, describe(name, data), kindOf(name, meta), meta.h)),
    ];
    return () => {
      for (const stop of stops) stop();
      this.root.hidden = true;
    };
  }

  /** A line that says what the phone did, such as going into a tunnel. */
  say(text: string, kind = "gone"): void {
    this.add(text, "", kind);
  }

  private add(name: string, text: string, kind: string, h_?: number): void {
    const key = `${name} ${kind}`;
    // The same thing again and again, such as positions, is one line that counts.
    if (this.last?.key === key && kind === "live") {
      this.last.count++;
      this.last.line.querySelector("small")!.textContent = `${text} · ${this.last.count} so far`;
      this.last.line.classList.remove("beat");
      void this.last.line.offsetWidth;
      this.last.line.classList.add("beat");
      return;
    }
    const line = h("li", { className: `${kind} beat` }, h("b", null, name), h("i", null, LABEL[kind] ?? ""), h("small", null, h_ ? `#${h_} ${text}` : text));
    this.last = { key, count: 1, line };
    this.list.append(line);
    while (this.list.children.length > MOST) this.list.firstElementChild!.remove();
  }
}

const LABEL: Record<string, string> = { live: "not kept", kept: "kept", private: "kept, private", missed: "missed, sent again", snapshot: "snapshot" };

function kindOf(name: string, meta: EventMeta): string {
  if (meta.replayed) return "missed";
  if (meta.h === undefined) return "live";
  return name === "note" ? "private" : "kept";
}
