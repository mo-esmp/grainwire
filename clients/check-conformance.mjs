// Checks that every client has a test for every number in docs/client-conformance.md, and that no test names a number
// the document does not have. A test names its numbers in a comment: "Conformance: C07" or "Conformance: C07, C08".
//
//   node clients/check-conformance.mjs

import { readdirSync, readFileSync } from "node:fs";
import { join } from "node:path";
import { fileURLToPath } from "node:url";

/** Every client, and the folder its tests are in. A new client is added here with its first tests. */
const clients = {
  "@grainwire/client": "clients/ts/test",
  "GrainWire.Client": "tests/GrainWire.Tests/Client",
};

const root = fileURLToPath(new URL("..", import.meta.url));
const document = readFileSync(join(root, "docs/client-conformance.md"), "utf8");
const numbers = [...document.matchAll(/^\| (C\d+) \|/gm)].map((match) => match[1]);
const problems = [];

if (numbers.length === 0) problems.push("docs/client-conformance.md has no numbers.");
for (const number of new Set(numbers.filter((number, index) => numbers.indexOf(number) !== index))) {
  problems.push(`docs/client-conformance.md has ${number} twice.`);
}

for (const [client, folder] of Object.entries(clients)) {
  const tested = new Set();
  for (const file of readdirSync(join(root, folder), { recursive: true, withFileTypes: true })) {
    if (!file.isFile()) continue;
    const text = readFileSync(join(file.parentPath, file.name), "utf8");
    for (const [, list] of text.matchAll(/Conformance: (C\d+(?:, C\d+)*)/g)) {
      for (const number of list.split(", ")) {
        tested.add(number);
        if (!numbers.includes(number)) problems.push(`${client}: ${file.name} names ${number}, which docs/client-conformance.md does not have.`);
      }
    }
  }

  const missing = numbers.filter((number) => !tested.has(number));
  if (missing.length > 0) problems.push(`${client} has no test for ${missing.join(", ")}.`);
}

if (problems.length > 0) {
  console.error(problems.join("\n"));
  process.exit(1);
}

console.log(`${Object.keys(clients).length} clients have a test for each of ${numbers.length} numbers.`);
