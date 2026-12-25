// The tests of check-conformance.mjs: node --test clients/check-conformance.test.mjs

import assert from "node:assert/strict";
import { spawnSync } from "node:child_process";
import { mkdirSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { dirname, join } from "node:path";
import { after, describe, it } from "node:test";
import { fileURLToPath } from "node:url";

const script = fileURLToPath(new URL("check-conformance.mjs", import.meta.url));
const document = readFileSync(new URL("../docs/client-conformance.md", import.meta.url), "utf8");
const numbers = [...document.matchAll(/^\| (C\d+) \|/gm)].map((match) => match[1]);
const folder = mkdtempSync(join(tmpdir(), "conformance-"));
after(() => rmSync(folder, { recursive: true }));

/** One passed test for each number of the document, and one that has none. */
const complete = [...numbers.map((number) => ({ number, outcome: "passed" })), { number: undefined, outcome: "skipped" }];

const formats = {
  "Vitest": {
    file: "results.json",
    write: (tests) => {
      const assertionResults = tests.map(({ number, outcome }) => {
        const title = number ? `${number}: does what it must` : "does something of its own, unlike C01";
        return { ancestorTitles: ["a room"], title, fullName: `a room ${title}`, status: outcome };
      });
      return JSON.stringify({ testResults: [{ assertionResults }] });
    },
  },
  "dart test": {
    file: "results.jsonl",
    write: (tests) => {
      const events = tests.flatMap(({ number, outcome }, id) => {
        const name = number ? `a room ${number}: does what it must` : "a room does something of its own, unlike C01";
        return [
          { type: "testStart", test: { id, name } },
          { type: "testDone", testID: id, result: outcome === "failed" ? "failure" : "success", skipped: outcome === "skipped", hidden: false },
        ];
      });
      return events.map((event) => `${JSON.stringify(event)}\n`).join("");
    },
  },
  "go test": {
    file: "go.jsonl",
    write: (tests) => {
      const actions = { passed: "pass", skipped: "skip", failed: "fail" };
      const events = tests.flatMap(({ number, outcome }) => {
        const Test = number ? `Test_${number}_does_what_it_must` : "Test_does_something_of_its_own_unlike_C01";
        return [
          { Action: "run", Test },
          { Action: "output", Test, Output: "=== RUN   Test_C999_printed_by_a_test\n" },
          { Action: actions[outcome], Test, Elapsed: 0.1 },
        ];
      });
      return [{ Action: "start" }, ...events, { Action: "pass" }].map((event) => `${JSON.stringify(event)}\n`).join("");
    },
  },
  "cargo test": {
    file: "results.txt",
    write: (tests) => {
      const outcomes = { passed: "ok", skipped: "ignored, it needs a server", failed: "FAILED" };
      const lines = tests.map(({ number, outcome }) => {
        const name = number ? `${number.toLowerCase()}_does_what_it_must` : "does_something_of_its_own_unlike_c01_";
        return `test tests::rooms::${name} ... ${outcomes[outcome]}`;
      });
      return ["running 3 tests", ...lines, "test src/lib.rs - (line 8) - compile ... ok", "", "test result: ok."].join("\n");
    },
  },
  "dotnet test": {
    file: "results.trx",
    write: (tests) => {
      const outcomes = { passed: "Passed", skipped: "NotExecuted", failed: "Failed" };
      const results = tests.map(({ number, outcome }) => {
        const method = number ? `${number}_Does_what_it_must` : "Does_something_of_its_own_unlike_C01";
        return `<UnitTestResult executionId="1" testName="GrainWire.Tests.Client.RoomTests.${method}(name: &quot;C99_x&quot;)" outcome="${outcomes[outcome]}" />`;
      });
      return `<TestRun><Results>${results.join("\n")}</Results></TestRun>`;
    },
  },
  "Gradle": {
    file: "gradle-results/TEST-dev.grainwire.RoomTest.xml",
    // The run is the folder, which can have more files.
    argument: "gradle-results",
    write: (tests) => {
      const contents = { passed: "", skipped: "<skipped/>", failed: '<failure message="no"><![CDATA[at </testcase>]]></failure>' };
      const cases = tests.map(({ number, outcome }) => {
        const name = number ? `${number} does what it must()` : "does something of its own, unlike C01()";
        const start = `<testcase name="${name}" classname="dev.grainwire.RoomTest" time="0.1"`;
        return outcome === "passed" ? `${start}/>` : `${start}>${contents[outcome]}</testcase>`;
      });
      const output = '<system-out><![CDATA[<testcase name="C999 printed by a test"/>]]></system-out>';
      return `<testsuite name="dev.grainwire.RoomTest">${cases.join("\n")}${output}</testsuite>`;
    },
  },
  "pytest": {
    file: "pytest.xml",
    write: (tests) => {
      const contents = {
        skipped: '<skipped type="pytest.skip" message="why">test_rooms.py:1: why</skipped>',
        failed: '<failure message="assert 1 == 2">def test_C999_x(): &lt;testcase name="test_C999_x"/&gt;</failure>',
      };
      const cases = tests.map(({ number, outcome }) => {
        const name = number ? `test_${number}_does_what_it_must[&quot;C99&quot; - a &gt; b]` : "test_does_something_of_its_own_unlike_C01";
        const start = `<testcase classname="tests.test_rooms" name="${name}" time="0.001"`;
        return outcome === "passed" ? `${start} />` : `${start}>${contents[outcome]}</testcase>`;
      });
      return `<testsuites name="pytest tests"><testsuite name="pytest" tests="1">${cases.join("")}</testsuite></testsuites>`;
    },
  },
  "Swift Testing": {
    file: "results-swift-testing.xml",
    write: (tests) => {
      const contents = { skipped: "<skipped>why</skipped>", failed: '<failure message="Expectation failed: false (error)" />' };
      const cases = tests.map(({ number, outcome }) => {
        // The names are not escaped, and a test with cases has their parameters behind its name.
        const name = number ? `\`${number} gives "a" & <b> what it must\`(trace:count:)` : "`does something of its own, unlike C01`()";
        const start = `<testcase classname="GrainWireTests.RoomTests" name="${name}"`;
        if (outcome === "skipped") return `${start} >\n${contents.skipped}\n</testcase>`;
        return outcome === "passed" ? `${start} time="0.1" />` : `${start} time="0.1" >\n${contents.failed}\n</testcase>`;
      });
      return `<testsuites>\n<testsuite name="TestResults">\n${cases.join("\n")}\n</testsuite>\n</testsuites>`;
    },
  },
};

function check(...files) {
  const { status, stderr } = spawnSync(process.execPath, [script, ...files], { encoding: "utf8" });
  return { status, stderr };
}

for (const [name, { file, argument = file, write }] of Object.entries(formats)) {
  describe(`the results of ${name}`, () => {
    const run = (tests) => {
      const path = join(folder, file);
      mkdirSync(dirname(path), { recursive: true });
      writeFileSync(path, write(tests));
      return check(join(folder, argument));
    };

    it("pass when a test passed for every number", () => {
      assert.deepEqual(run(complete), { status: 0, stderr: "" });
    });

    it("fail when the only test of a number is gone", () => {
      const { status, stderr } = run(complete.filter(({ number }) => number !== "C26"));
      assert.equal(status, 1);
      assert.match(stderr, /no test ran for C26\./);
    });

    for (const outcome of ["skipped", "failed"]) {
      it(`fail when the only test of a number was ${outcome}`, () => {
        const { status, stderr } = run(complete.map((test) => (test.number === "C26" ? { ...test, outcome } : test)));
        assert.equal(status, 1);
        assert.match(stderr, /did not pass, so C26 is not checked/);
      });
    }

    it("fail when one of two tests of a number was skipped", () => {
      const { status, stderr } = run([...complete, { number: "C28", outcome: "skipped" }]);
      assert.equal(status, 1);
      assert.match(stderr, /did not pass, so C28 is not checked/);
    });

    it("fail when a test has a number the document does not have", () => {
      const { status, stderr } = run([...complete, { number: "C999", outcome: "passed" }]);
      assert.equal(status, 1);
      assert.match(stderr, /has C999, which docs\/client-conformance\.md does not have/);
    });

    it("fail when no test ran", () => {
      assert.equal(run([]).status, 1);
    });
  });
}

it("checks every file by itself", () => {
  const [whole, partial] = [join(folder, "whole.trx"), join(folder, "partial.trx")];
  writeFileSync(whole, formats["dotnet test"].write(complete));
  writeFileSync(partial, formats["dotnet test"].write(complete.slice(1)));
  const { status, stderr } = check(whole, partial);
  assert.equal(status, 1);
  assert.match(stderr, /partial\.trx: no test ran for C01\./);
});

it("does not count a Go test that was cut off, or one with a failed test in it", () => {
  const file = join(folder, "cut-off.jsonl");
  const events = [
    { Action: "run", Test: "Test_C01_is_cut_off" },
    { Action: "run", Test: "Test_C02_has_a_table" },
    { Action: "skip", Test: "Test_C02_has_a_table/one_row" },
    { Action: "pass", Test: "Test_C02_has_a_table" },
  ];
  writeFileSync(file, formats["go test"].write(complete.slice(2)) + events.map((event) => JSON.stringify(event)).join("\n"));
  const { stderr } = check(file);
  assert.match(stderr, /did not pass, so C01 is not checked/);
  assert.match(stderr, /one_row" did not pass, so C02 is not checked/);
});

it("reads the files of a folder as one run", () => {
  const run = join(folder, "two-classes");
  mkdirSync(run);
  writeFileSync(join(run, "TEST-One.xml"), formats["Gradle"].write(complete.slice(0, 10)));
  assert.match(check(run).stderr, /no test ran for/);
  writeFileSync(join(run, "TEST-Two.xml"), formats["Gradle"].write(complete.slice(10)));
  assert.deepEqual(check(run), { status: 0, stderr: "" });
});

it("fails without results", () => {
  assert.equal(check().status, 1);
});
