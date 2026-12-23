// Checks the built site: every link and picture inside it must lead to a page, a file and an anchor that exist.
// Links to other sites are not opened, except that a link to a file of this repository must name one that exists.
import { existsSync } from "node:fs";
import { readFile, readdir } from "node:fs/promises";
import path from "node:path";
import { fileURLToPath } from "node:url";

const root = path.resolve(path.dirname(fileURLToPath(import.meta.url)), "../..");
const dist = path.join(root, "site/dist");
const decode = (text) => text.replaceAll("&#38;", "&").replaceAll("&amp;", "&").replaceAll("&quot;", '"').replaceAll("&#39;", "'");

const pages = new Map();
for (const file of await readdir(dist, { recursive: true })) {
  if (!file.endsWith(".html")) continue;
  const html = (await readFile(path.join(dist, file), "utf8")).replace(/<script\b[\s\S]*?<\/script>/g, "");
  const url = `/${file.replaceAll(path.sep, "/")}`.replace(/index\.html$/, "");
  pages.set(url, {
    ids: new Set([...html.matchAll(/\sid="([^"]*)"/g)].map((match) => decode(match[1]))),
    links: [...html.matchAll(/\s(?:href|src)="([^"]*)"/g)].map((match) => decode(match[1])),
  });
}

const problems = new Set();
let checked = 0;
for (const [from, page] of pages) {
  for (const link of page.links) {
    if (from === "/404.html" && link === "https://grainwire.dev/404/") continue; // Starlight's canonical link of that page
    const file = /^https:\/\/github\.com\/mo-esmp\/grainwire\/(?:blob|tree|edit)\/main\/([^#?]+)/.exec(link)?.[1];
    if (file && !existsSync(path.join(root, decodeURIComponent(file)))) problems.add(`${from} links to ${link}, which is not in the repository.`);

    const url = new URL(link, `https://grainwire.dev${from}`);
    if (url.origin !== "https://grainwire.dev") continue;
    checked++;
    const target = pages.get(decodeURIComponent(url.pathname));
    if (!target && !(path.extname(url.pathname) && existsSync(path.join(dist, decodeURIComponent(url.pathname))))) problems.add(`${from} links to ${link}, which does not exist.`);
    else if (target && url.hash && url.hash !== "#_top" && !target.ids.has(decodeURIComponent(url.hash.slice(1)))) problems.add(`${from} links to ${link}, but the page has no such anchor.`);
  }
}

for (const problem of problems) console.error(problem);
console.log(`Checked ${checked} links on ${pages.size} pages: ${problems.size} broken.`);
process.exitCode = problems.size ? 1 : 0;
