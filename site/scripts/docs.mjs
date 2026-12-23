// Writes the site's docs pages from the Markdown files in /docs and the changelog, which stay the only source.
// Runs before every dev, typecheck and build. What it writes is ignored by git.
import { mkdir, readFile, rm, writeFile } from "node:fs/promises";
import { existsSync, statSync } from "node:fs";
import path from "node:path";
import { fileURLToPath } from "node:url";
import { pages } from "./docs-pages.mjs";

const root = path.resolve(path.dirname(fileURLToPath(import.meta.url)), "../..");
const out = path.join(root, "site/src/content/docs/docs");
const github = "https://github.com/mo-esmp/grainwire";
const bySource = new Map(pages.map((page) => [page.source, page]));

/** A link of a file in the repository, as a page of the site when there is one, and as a file on GitHub otherwise. */
function rewrite(target, source) {
  if (/^([a-z]+:|#|\/)/i.test(target)) return target;
  const [file, anchor] = target.split("#");
  const repoPath = path.posix.normalize(path.posix.join(path.posix.dirname(source), file));
  const suffix = anchor ? `#${anchor}` : "";
  const page = bySource.get(repoPath);
  if (page) return `/docs/${page.slug}/${suffix}`;

  const onDisk = path.join(root, repoPath);
  if (repoPath.startsWith("..") || !existsSync(onDisk)) throw new Error(`${source} links to ${target}, which does not exist.`);
  return `${github}/${statSync(onDisk).isDirectory() ? "tree" : "blob"}/main/${repoPath.replace(/\/$/, "")}${suffix}`;
}

function convert(markdown, page) {
  const lines = markdown.replace(/^\uFEFF/, "").replaceAll("\r\n", "\n").split("\n");
  if (!lines[0].startsWith("# ")) throw new Error(`${page.source} does not start with a heading.`);
  let fence = "";
  const body = lines.slice(1).map((line) => {
    const mark = /^\s*(`{3,}|~{3,})/.exec(line)?.[1];
    if (mark && !fence) fence = mark;
    else if (mark && mark.startsWith(fence)) fence = "";
    if (mark || fence) return line;
    // Inline code is left alone: a link in it is an example.
    return line.replace(/(`+)(?!`).*?[^`]\1(?!`)|\]\(([^)\s]+)\)/g, (all, _ticks, target) => (target ? `](${rewrite(target, page.source)})` : all));
  });

  const front = [
    "---",
    `title: ${JSON.stringify(page.title)}`,
    `description: ${JSON.stringify(page.description)}`,
    `editUrl: ${github}/edit/main/${page.source}`,
    "---",
  ];
  return `${front.join("\n")}\n${body.join("\n")}`;
}

await rm(out, { recursive: true, force: true });
await mkdir(out, { recursive: true });
for (const page of pages) {
  const markdown = await readFile(path.join(root, page.source), "utf8");
  await writeFile(path.join(out, `${page.slug}.md`), convert(markdown, page));
}
console.log(`Wrote ${pages.length} docs pages.`);
