// Small helpers to build the page. Whatever people typed goes in as text, never as markup.

type Child = Node | string | false | null | undefined;
type Props<K extends keyof HTMLElementTagNameMap> = Partial<Omit<HTMLElementTagNameMap[K], "style" | "dataset">> & { data?: Record<string, string>; attr?: Record<string, string> };

/** Makes an element: its properties, then what is in it. */
export function h<K extends keyof HTMLElementTagNameMap>(tag: K, props: Props<K> | null, ...children: Child[]): HTMLElementTagNameMap[K] {
  const element = document.createElement(tag);
  const { data, attr, ...rest } = props ?? {};
  Object.assign(element, rest);
  Object.assign(element.dataset, data);
  for (const [name, value] of Object.entries(attr ?? {})) element.setAttribute(name, value);
  fill(element, ...children);
  return element;
}

/** Puts something else into an element. What is null, undefined or false is left out. */
export function fill(element: Element, ...children: Child[]): void {
  element.replaceChildren(...children.filter((child): child is Node | string => child !== false && child !== null && child !== undefined));
}

export const euros = (cents: number) => `€${(cents / 100).toFixed(2)}`;

/** A name as people write it: the first letter large, without the part that makes it unique ("ada-k3f9" is Ada). */
export function nameOf(player: string): string {
  const name = player.replace(/^guest-/, "").replace(/-[a-z0-9]{4}$/, "");
  return name.charAt(0).toUpperCase() + name.slice(1);
}

/** What went wrong, in words for a reader. */
export const reasonOf = (error: unknown) => (error instanceof Error ? error.message : String(error));
