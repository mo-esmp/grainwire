// Checks, from the results of a client's test run, that a test ran and passed for every number in
// docs/client-conformance.md. A test has its numbers at the start of its name: "C07: repairs a gap", or
// C07_Repairs_a_gap in C#; in a client whose tests are grouped, the name of the group can have them.
//
//   node clients/check-conformance.mjs <results>...
//
// Each file has the results of one whole run: a .json file of Vitest's JSON reporter, a .trx file of dotnet
// test, or a .jsonl file of dart test (--file-reporter json:<file>.jsonl).
// A number fails when no test has it, and also when one of its tests was skipped or failed.

import { readFileSync } from "node:fs";
import { extname } from "node:path";

/** What reads the results in a file, by its extension: a list of `{ name, numbers, passed }`, one for each test. */
const readers = { ".json": vitest, ".jsonl": dart, ".trx": dotnet };

const document = readFileSync(new URL("../docs/client-conformance.md", import.meta.url), "utf8");
const numbers = [...document.matchAll(/^\| (C\d+) \|/gm)].map((match) => match[1]);
const files = process.argv.slice(2);
const problems = [];

if (files.length === 0) problems.push("Name the files with the test results: node clients/check-conformance.mjs <results>...");
if (numbers.length === 0) problems.push("docs/client-conformance.md has no numbers.");
for (const number of new Set(numbers.filter((number, index) => numbers.indexOf(number) !== index))) {
  problems.push(`docs/client-conformance.md has ${number} twice.`);
}

for (const file of files) {
  const read = readers[extname(file)];
  if (!read) {
    problems.push(`${file}: not a kind of test results this check can read (${Object.keys(readers).join(", ")}).`);
    continue;
  }

  const found = new Set();
  for (const test of read(readFileSync(file, "utf8"))) {
    for (const number of test.numbers) {
      found.add(number);
      if (!numbers.includes(number)) problems.push(`${file}: "${test.name}" has ${number}, which docs/client-conformance.md does not have.`);
      else if (!test.passed) problems.push(`${file}: "${test.name}" did not pass, so ${number} is not checked.`);
    }
  }

  const missing = numbers.filter((number) => !found.has(number));
  if (missing.length > 0) problems.push(`${file}: no test ran for ${missing.join(", ")}.`);
}

if (problems.length > 0) {
  console.error(problems.join("\n"));
  process.exit(1);
}

console.log(`Each of ${numbers.length} numbers has passed in ${files.join(", ")}.`);

function vitest(text) {
  return JSON.parse(text).testResults.flatMap((file) =>
    file.assertionResults.map((test) => ({
      name: test.fullName,
      numbers: [...test.ancestorTitles, test.title].flatMap(numbersOfTitle),
      passed: test.status === "passed",
    })),
  );
}

/** "C07: repairs a gap", or "C07, C08: ...". */
function numbersOfTitle(title) {
  return /^(C\d+(?:, C\d+)*): /.exec(title)?.[1].split(", ") ?? [];
}

function dotnet(text) {
  return [...text.matchAll(/<UnitTestResult\s[^>]*>/g)].map(([result]) => {
    // The full name of the method, with the arguments of a theory behind it.
    const name = /\stestName="([^"]*)"/.exec(result)[1];
    const method = name.split("(")[0].split(".").at(-1);
    return {
      name,
      numbers: /^(C\d+(?:_C\d+)*)_/.exec(method)?.[1].split("_") ?? [],
      passed: /\soutcome="Passed"/.test(result),
    };
  });
}

function dart(text) {
  const names = new Map();
  const tests = [];
  for (const line of text.split("\n")) {
    if (line === "") continue;
    const event = JSON.parse(line);
    if (event.type === "testStart") names.set(event.test.id, event.test.name);
    if (event.type !== "testDone" || event.hidden) continue;
    // The names of the groups come first, with a space between.
    const name = names.get(event.testID);
    tests.push({
      name,
      numbers: [...name.matchAll(/(?:^| )(C\d+(?:, C\d+)*): /g)].flatMap(([, list]) => list.split(", ")),
      passed: event.result === "success" && !event.skipped,
    });
  }

  return tests;
}
