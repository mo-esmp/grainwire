// Writes the site's docs pages from Markdown files, which stay the only source: the ones of GrainWire in /docs, the
// READMEs of its clients and its changelog, and the ones of MqttWire, copied into site/mqttwire (scripts/mqttwire.mjs).
// Runs before every dev, typecheck and build. What it writes is ignored by git.
import { mkdir, readFile, rm, writeFile } from "node:fs/promises";
import { existsSync, statSync } from "node:fs";
import path from "node:path";
import { fileURLToPath } from "node:url";
import { pages, wirePages } from "./docs-pages.mjs";

const site = path.resolve(path.dirname(fileURLToPath(import.meta.url)), "..");
const root = path.dirname(site);
const out = path.join(site, "src/content/docs/docs");
const copy = path.join(site, "mqttwire");
const { ref, files } = JSON.parse(await readFile(path.join(copy, "source.json"), "utf8"));

/** Whether a path of the repository is a file or a folder: "blob" or "tree" in GitHub's addresses, or null. */
const kinds = {
  grainwire: (file) => (existsSync(path.join(root, file)) ? (statSync(path.join(root, file)).isDirectory() ? "tree" : "blob") : null),
  mqttwire: (file) => (files.includes(file) ? "blob" : files.some((other) => other.startsWith(`${file}/`)) ? "tree" : null),
};
const products = [
  { github: "https://github.com/mo-esmp/grainwire", from: root, at: "/docs/", branch: "main", pages, kind: kinds.grainwire },
  { github: "https://github.com/mo-esmp/mqttwire", from: copy, at: "/docs/mqttwire/", branch: ref, pages: wirePages, kind: kinds.mqttwire },
];

/** The page of the site that a file of a repository is, or undefined. */
function pageOf(product, file) {
  const page = product.pages.find((other) => other.source === file);
  return page && `${product.at}${page.slug}/`;
}

/** A link of a file in a repository, as a page of the site when there is one, and as a file on GitHub otherwise. */
function rewrite(target, source, product) {
  for (const other of products) {
    // The two repositories link to each other's files on GitHub.
    const [, file, suffix = ""] = new RegExp(`^${other.github}/blob/main/([^#]+)(#.*)?$`, "i").exec(target) ?? [];
    const page = file && pageOf(other, file);
    if (page) return page + suffix;
  }

  if (/^([a-z]+:|#|\/)/i.test(target)) return target;
  const [file, anchor] = target.split("#");
  const repoPath = path.posix.normalize(path.posix.join(path.posix.dirname(source), file)).replace(/\/$/, "");
  const suffix = anchor ? `#${anchor}` : "";
  const page = pageOf(product, repoPath);
  if (page) return page + suffix;

  const kind = repoPath.startsWith("..") ? null : product.kind(repoPath);
  if (!kind) throw new Error(`${source} links to ${target}, which does not exist.`);
  return `${product.github}/${kind}/${product.branch}/${repoPath}${suffix}`;
}

function convert(markdown, page, product) {
  const lines = markdown.replace(/^\uFEFF/, "").replaceAll("\r\n", "\n").split("\n");
  if (!lines[0].startsWith("# ")) throw new Error(`${page.source} does not start with a heading.`);
  let fence = "";
  let rust = false;
  const body = lines.slice(1).flatMap((line) => {
    const mark = /^\s*(`{3,}|~{3,})/.exec(line)?.[1];
    if (mark && !fence) {
      fence = mark;
      // An example that Rust's own tools also run: they read what follows the comma, and hide the lines that start with #.
      rust = /^\s*[`~]+rust\b/.test(line);
      return rust ? line.replace(/rust.*/, "rust") : line;
    }
    if (mark && mark.startsWith(fence)) fence = "";
    if (rust && fence && /^#( |$)/.test(line)) return [];
    if (mark || fence) return line;
    // Inline code is left alone: a link in it is an example.
    return line.replace(/(`+)(?!`).*?[^`]\1(?!`)|\]\(([^)\s]+)\)/g, (all, _ticks, target) => (target ? `](${rewrite(target, page.source, product)})` : all));
  });

  const front = [
    "---",
    `title: ${JSON.stringify(page.title)}`,
    `description: ${JSON.stringify(page.description)}`,
    `editUrl: ${product.github}/edit/main/${page.source}`,
    "---",
  ];
  return `${front.join("\n")}\n${body.join("\n")}`;
}

await rm(out, { recursive: true, force: true });
for (const product of products) {
  const folder = path.join(out, product.at.replace(/^\/docs\//, ""));
  await mkdir(folder, { recursive: true });
  for (const page of product.pages) {
    const markdown = await readFile(path.join(product.from, page.source), "utf8");
    const file = path.join(folder, `${page.slug}.md`);
    await mkdir(path.dirname(file), { recursive: true });
    await writeFile(file, convert(markdown, page, product));
  }
}

// The start page of MqttWire's docs is written here, and says which version they are of.
const start = await readFile(path.join(site, "src/content/mqttwire.md"), "utf8");
await writeFile(path.join(out, "mqttwire/index.md"), start.replaceAll("{version}", ref.replace(/^v/, "")).replaceAll("{ref}", ref));
console.log(`Wrote ${pages.length} docs pages of GrainWire and ${wirePages.length} of MqttWire ${ref}.`);
