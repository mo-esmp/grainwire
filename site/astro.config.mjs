import { defineConfig } from "astro/config";
import starlight from "@astrojs/starlight";
import { pages } from "./scripts/docs-pages.mjs";

const groups = [...new Set(pages.map((page) => page.group))];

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
      components: { SocialIcons: "./src/components/DocsLinks.astro" },
      head: [{ tag: "meta", attrs: { property: "og:image", content: "https://grainwire.dev/og.png" } }],
      sidebar: [
        { label: "Overview", slug: "docs" },
        ...groups.map((label) => ({
          label,
          items: pages.filter((page) => page.group === label).map((page) => ({ label: page.title, slug: `docs/${page.slug}` })),
        })),
      ],
    }),
  ],
});
