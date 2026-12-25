// Checks, from the results of a client's test run, that a test ran and passed for every number in
// docs/client-conformance.md. A test has its numbers at the start of its name: "C07: repairs a gap", or
// C07_Repairs_a_gap in C#, test_C07_repairs_a_gap in Python, Test_C07_repairs_a_gap in Go, c07_repairs_a_gap in Rust,
// or `C07 repairs a gap` in Kotlin and Swift: Kotlin's names cannot have a colon. In a client whose tests are grouped,
// the name of the group can have them.
//
//   node clients/check-conformance.mjs <results>...
//
// Each argument has the results of one whole run: a .json file of Vitest's JSON reporter, a .trx file of dotnet
// test, a .jsonl file of dart test (--file-reporter json:<file>.jsonl) or of go test (-json), a .xml file of Swift
// Testing (swift test --xunit-output <name>.xml writes <name>-swift-testing.xml) or of pytest (--junit-xml
// <file>.xml), a .txt file with what cargo test prints, or a folder of Gradle's TEST-*.xml files, one for each class (build/test-results/test).
// A number fails when no test has it, and also when one of its tests was skipped or failed.

import { readdirSync, readFileSync, statSync } from "node:fs";
import { extname, join } from "node:path";

/** What reads the results in a file, by its extension: a list of `{ name, numbers, passed }`, one for each test. */
const readers = { ".json": vitest, ".jsonl": jsonl, ".trx": dotnet, ".txt": cargo, ".xml": xml };

const document = readFileSync(new URL("../docs/client-conformance.md", import.meta.url), "utf8");
const numbers = [...document.matchAll(/^\| (C\d+) \|/gm)].map((match) => match[1]);
const runs = process.argv.slice(2);
const problems = [];

if (runs.length === 0) problems.push("Name the test results: node clients/check-conformance.mjs <results>...");
if (numbers.length === 0) problems.push("docs/client-conformance.md has no numbers.");
for (const number of new Set(numbers.filter((number, index) => numbers.indexOf(number) !== index))) {
  problems.push(`docs/client-conformance.md has ${number} twice.`);
}

for (const file of runs) {
  const tests = testsOf(file);
  if (!tests) {
    problems.push(`${file}: not a kind of test results this check can read (${Object.keys(readers).join(", ")}, or a folder).`);
    continue;
  }

  const found = new Set();
  for (const test of tests) {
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

console.log(`Each of ${numbers.length} numbers has passed in ${runs.join(", ")}.`);

function testsOf(path) {
  if (!statSync(path).isDirectory()) return readers[extname(path)]?.(readFileSync(path, "utf8"));
  const files = readdirSync(path).filter((file) => /^TEST-.*\.xml$/.test(file));
  return files.flatMap((file) => gradle(readFileSync(join(path, file), "utf8")));
}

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

function jsonl(text) {
  const events = text.split("\n").filter((line) => line.startsWith("{")).map((line) => JSON.parse(line));
  return events.some((event) => event.Action) ? go(events) : dart(events);
}

/** A test that ran and has no end was cut off. The tests in a test have its name in front of theirs. */
function go(events) {
  const tests = new Map();
  for (const { Action: action, Test: name } of events) {
    if (name && ["run", "pass", "fail", "skip"].includes(action)) tests.set(name, action === "pass");
  }

  return [...tests].map(([name, passed]) => ({
    name,
    numbers: /^Test_(C\d+(?:_C\d+)*)_/.exec(name)?.[1].split("_") ?? [],
    passed,
  }));
}

/** "test rooms::c07_repairs_a_gap ... ok", a line for each test. */
function cargo(text) {
  return [...text.matchAll(/^test (.+) \.\.\. (ok|ignored|FAILED)/gm)].map(([, name, outcome]) => ({
    name,
    numbers: /(?:^|::)(c\d+(?:_c\d+)*)_\w*$/.exec(name)?.[1].toUpperCase().split("_") ?? [],
    passed: outcome === "ok",
  }));
}

function dart(events) {
  const names = new Map();
  const tests = [];
  for (const event of events) {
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

function gradle(text) {
  return testcases(text).map((test) => ({ ...test, numbers: /^(C\d+(?:, C\d+)*) /.exec(test.name)?.[1].split(", ") ?? [] }));
}

function xml(text) {
  return /<testsuite name="pytest"/.test(text) ? pytest(text) : swift(text);
}

function pytest(text) {
  return testcases(text).map((test) => ({ ...test, numbers: /^test_(C\d+(?:_C\d+)*)_/.exec(test.name)?.[1].split("_") ?? [] }));
}

/** The names of the tests in a file of JUnit's format, and whether they passed. */
function testcases(text) {
  // What a test printed, and the stack trace of a failure, can have anything in it.
  const elements = text.replace(/<!\[CDATA\[[\s\S]*?\]\]>/g, "");
  return [...elements.matchAll(/<testcase\s([^>]*?)(?:\/>|>([\s\S]*?)<\/testcase>)/g)].map(([, attributes, content = ""]) => ({
    name: /(?:^|\s)name="([^"]*)"/.exec(attributes)[1],
    passed: !/<(?:failure|error|skipped)\b/.test(content),
  }));
}

function swift(text) {
  // Swift Testing writes the name of a test as it is, so it can have a quote or a < in it. Its parameters come behind it.
  const element = /<testcase classname="[^"]*" name="(.*?)"(?: time="[^"]*")? ?(?:\/>|>([\s\S]*?)<\/testcase>)/g;
  return [...text.matchAll(element)].map(([, name, content = ""]) => ({
    name,
    numbers: /^`(C\d+(?:, C\d+)*) /.exec(name)?.[1].split(", ") ?? [],
    passed: !/<(?:failure|error|skipped)\b/.test(content),
  }));
}
