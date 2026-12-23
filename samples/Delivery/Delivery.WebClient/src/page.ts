import type { Phone } from "./phone";
import type { Stage } from "./map/stage";
import type { Wire } from "./wire";

/** What a page gets to work with, until the visitor opens another one. */
export interface Desk {
  panel: HTMLElement;
  /** The map, or nothing in a browser that cannot draw it. The pages work without it. */
  stage: Stage | undefined;
  wire: Wire;
  /** Connects as someone, or takes the connection there is when it is already theirs. */
  phone: (name: string) => Promise<Phone>;
  /** False once the visitor has opened another page. What finishes after that must not be shown. */
  open: () => boolean;
  /** Runs when the visitor leaves the page, or at once when they already have. */
  onLeave: (work: () => void) => void;
}

export type Page = (desk: Desk, id: string) => Promise<void>;
