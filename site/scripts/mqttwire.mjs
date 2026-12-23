// Copies the docs of MqttWire at a tag or commit into site/mqttwire, from its own repository:
//   npm run mqttwire -- v0.1.0-preview.7
// The site is built from the copy, so a build needs no other repository, and a change there cannot break one here.
import { execFileSync } from "node:child_process";
import { cp, mkdir, mkdtemp, rm, writeFile } from "node:fs/promises";
import { tmpdir } from "node:os";
import path from "node:path";
import { fileURLToPath } from "node:url";
import { wirePages } from "./docs-pages.mjs";

const ref = process.argv[2];
if (!ref || ref.startsWith("-")) throw new Error("Name the tag of MqttWire to copy the docs of, such as v0.1.0-preview.7.");

const out = path.resolve(path.dirname(fileURLToPath(import.meta.url)), "../mqttwire");
const clone = await mkdtemp(path.join(tmpdir(), "mqttwire-"));
const git = (...args) => execFileSync("git", ["-C", clone, ...args], { encoding: "utf8" }).trim();
try {
  git("init", "--quiet");
  git("fetch", "--quiet", "--depth", "1", "https://github.com/mo-esmp/mqttwire", ref);
  git("-c", "core.autocrlf=false", "checkout", "--quiet", "FETCH_HEAD");

  await rm(out, { recursive: true, force: true });
  for (const { source } of wirePages) {
    await mkdir(path.dirname(path.join(out, source)), { recursive: true });
    await cp(path.join(clone, source), path.join(out, source));
  }

  // The names of the other files are kept, so that the build can tell a link to one of them from a broken link.
  const files = git("ls-tree", "-r", "--name-only", "HEAD").split("\n").filter((file) => /^(docs|samples)\//.test(file) || !file.includes("/"));
  await writeFile(path.join(out, "source.json"), `${JSON.stringify({ ref, commit: git("rev-parse", "HEAD"), files }, null, 2)}\n`);
  console.log(`Copied ${wirePages.length} files of MqttWire ${ref}.`);
} finally {
  await rm(clone, { recursive: true, force: true });
}
