import { defineRouteMiddleware } from "@astrojs/starlight/route-data";
import type { StarlightRouteData } from "@astrojs/starlight/route-data";

type Entry = StarlightRouteData["sidebar"][number];
type Link = Extract<Entry, { type: "link" }>;

function links(entries: Entry[]): Link[] {
  return entries.flatMap((entry) => (entry.type === "link" ? [entry] : links(entry.entries)));
}

/**
 * Each page of the docs shows the menu of its own product. astro.config.mjs has one group for each, by name, and the
 * links to the page before and after stay inside it. src/components/DocsMenu.astro has the links between the two.
 */
export const onRequest = defineRouteMiddleware((context) => {
  const route = context.locals.starlightRoute;
  const product = /^docs\/mqttwire(\/|$)/.test(route.id) ? "MqttWire" : "GrainWire";
  const group = route.sidebar.find((entry) => entry.type === "group" && entry.label === product);
  if (group?.type !== "group") {
    return;
  }

  route.sidebar = group.entries;
  const own = new Set(links(group.entries).map((link) => link.href));
  const { prev, next } = route.pagination;
  route.pagination = { prev: prev && own.has(prev.href) ? prev : undefined, next: next && own.has(next.href) ? next : undefined };
});
