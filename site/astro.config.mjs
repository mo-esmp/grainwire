import { defineConfig } from "astro/config";
import starlight from "@astrojs/starlight";
import { pages, wirePages } from "./scripts/docs-pages.mjs";

/** The menu of one product's docs. src/docs-menu.ts shows each page the one it belongs to. */
function menu(product, start, list) {
  const groups = [...new Set(list.map((page) => page.group))];
  return {
    label: product,
    items: [
      { label: "Overview", slug: start },
      ...groups.map((label) => ({
        label,
        items: list.filter((page) => page.group === label).map((page) => ({ label: page.label ?? page.title, slug: `${start}/${page.slug}` })),
      })),
    ],
  };
}

export default defineConfig({
  site: "https://grainwire.dev",
  trailingSlash: "always",
  integrations: [
    starlight({
      title: "GrainWire",
      disable404Route: true,
      logo: { src: "./src/assets/mark.svg", alt: "" },
      favicon: "/favicon.svg",
      social: [{ icon: "github", label: "GitHub", href: "https://github.com/mo-esmp/grainwire" }],
      customCss: ["./src/styles/fonts.css", "./src/styles/docs.css"],
      components: { SocialIcons: "./src/components/DocsLinks.astro", Sidebar: "./src/components/DocsMenu.astro" },
      routeMiddleware: "./src/docs-menu.ts",
      head: [{ tag: "meta", attrs: { property: "og:image", content: "https://grainwire.dev/og.png" } }],
      sidebar: [menu("GrainWire", "docs", pages), menu("MqttWire", "docs/mqttwire", wirePages)],
    }),
  ],
});
