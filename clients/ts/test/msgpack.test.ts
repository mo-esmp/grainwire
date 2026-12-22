import { readFileSync, readdirSync } from "node:fs";
import { fileURLToPath } from "node:url";
import * as reference from "@msgpack/msgpack";
import fc from "fast-check";
import { describe, expect, it } from "vitest";
import { decode, encode } from "../src/msgpack.js";

// The same files the .NET tests read (docs/protocol-golden/msgpack).
const directory = fileURLToPath(new URL("../../../docs/protocol-golden/", import.meta.url));

interface ValueExample {
  json?: unknown;
  /** JSON text, where its spelling matters or a JSON file cannot show it. */
  jsonText?: string;
  msgpack: string;
  canonical: boolean;
  note: string;
}

interface RefusedExample {
  msgpack: string;
  why: "malformed" | "not-json";
  note: string;
}

function read(name: string): string {
  return readFileSync(directory + name, "utf8");
}

function hex(bytes: Uint8Array): string {
  return Buffer.from(bytes).toString("hex");
}

function bytes(text: string): Uint8Array {
  return new Uint8Array(Buffer.from(text, "hex"));
}

function parsed(example: ValueExample): unknown {
  return example.jsonText === undefined ? example.json : (JSON.parse(example.jsonText) as unknown);
}

const messages = readdirSync(directory).filter((name) => name.endsWith(".json")).map((name) => name.slice(0, -5));
const values = JSON.parse(read("msgpack/values.json")) as ValueExample[];
const refused = JSON.parse(read("msgpack/refused.json")) as RefusedExample[];

describe("the example files", () => {
  it("have the bytes of all 18 messages", () => {
    expect(messages).toHaveLength(18);
  });

  it.each(messages)("%s reads as its JSON and is written as its bytes", (name) => {
    const message = JSON.parse(read(`${name}.json`)) as unknown;
    const expected = read(`msgpack/${name}.hex`).trimEnd();
    expect(decode(bytes(expected))).toStrictEqual(message);
    expect(hex(encode(message))).toBe(expected);
    expect(reference.decode(bytes(expected))).toStrictEqual(message);
  });

  it("have values that read as JSON.parse reads them", () => {
    for (const example of values) {
      // The one difference: a whole number has no sign when it is 0, where JSON.parse gives -0 for "-0".
      const expected = example.jsonText === "-0" && example.msgpack === "00" ? 0 : parsed(example);
      expect(decode(bytes(example.msgpack)), example.note).toStrictEqual(expected);
    }
  });

  it("have values that are written as their bytes, as far as a number of JavaScript tells them apart", () => {
    // JSON.parse has forgotten how a number was spelled, that a key came twice, and what is beyond 2^53. Those are
    // written as what is left of them.
    const written = new Map([
      ["1.0", "01"],
      ["1e2", "64"],
      ["1E2", "64"],
      ["-0.0", "00"],
      ["-9223372036854775808", "cbc3e0000000000000"],
      ["9223372036854775807", "cb43e0000000000000"],
      ["9223372036854775808", "cb43e0000000000000"],
      ["18446744073709551615", "cb43f0000000000000"],
      ['{"a":1,"a":2}', "81a16102"],
    ]);
    for (const example of values.filter((value) => value.canonical)) {
      const expected = written.get(example.jsonText ?? "") ?? example.msgpack;
      written.delete(example.jsonText ?? "");
      expect(hex(encode(parsed(example))), example.note).toBe(expected);
    }
    expect([...written.keys()]).toEqual([]);
  });

  it("have what is refused, which throws, except what only a gateway is strict about", () => {
    // A browser reads text and depth as it does in JSON: it shows U+FFFD for bytes that are not UTF-8, and JSON.parse
    // has no limit of 64 levels. A gateway sends neither.
    const lenient = new Map<string, unknown>([
      ["a string that is not UTF-8", "\ufffd"],
      ["a string that is not UTF-8: a broken sequence", "\ufffd("],
      ["a string that is not UTF-8: half of a surrogate pair", "\ufffd\ufffd\ufffd"],
      ["a key that is not UTF-8", { "\ufffd": 1 }],
      ["65 levels", JSON.parse("[".repeat(65) + "]".repeat(65))],
    ]);
    for (const example of refused) {
      if (lenient.has(example.note)) {
        expect(decode(bytes(example.msgpack)), example.note).toStrictEqual(lenient.get(example.note));
        lenient.delete(example.note);
      } else {
        expect(() => decode(bytes(example.msgpack)), example.note).toThrow(/^MessagePack: /);
      }
    }
    expect([...lenient.keys()]).toEqual([]);
  });
});

describe("decode", () => {
  it("throws for bytes after the value", () => {
    expect(() => decode(bytes("c0c0"))).toThrow("bytes after the value");
  });

  it("reads a view of a larger buffer", () => {
    expect(decode(bytes("ffff93cd0100a161cb3fe0000000000000ffff").subarray(2, -2))).toEqual([256, "a", 0.5]);
  });

  it("makes an own property of the key __proto__ and leaves the prototype alone", () => {
    const text = '{"__proto__":{"polluted":true},"a":1}';
    const value = decode(encode(JSON.parse(text))) as Record<string, unknown>;
    expect(Object.getPrototypeOf(value)).toBe(Object.prototype);
    expect(Object.getOwnPropertyDescriptor(value, "__proto__")).toEqual({
      value: { polluted: true }, writable: true, enumerable: true, configurable: true,
    });
    expect(value["polluted"]).toBeUndefined();
    expect(JSON.stringify(value)).toBe(text);
  });

  it("reads 64-bit integers as JSON.parse reads their digits", () => {
    const boundaries = [0n, 1n, 2n ** 32n, 2n ** 53n - 1n, 2n ** 53n, 2n ** 53n + 1n, 2n ** 53n + 3n, 2n ** 63n - 513n, 2n ** 63n - 512n, 2n ** 63n - 1n];
    const check = (integer: bigint): void => {
      const buffer = new DataView(new ArrayBuffer(9));
      if (integer >= -(2n ** 63n) && integer < 2n ** 63n) {
        buffer.setUint8(0, 0xd3);
        buffer.setBigInt64(1, integer);
        expect(decode(new Uint8Array(buffer.buffer))).toBe(JSON.parse(integer.toString()));
      }
      if (integer >= 0n) {
        buffer.setUint8(0, 0xcf);
        buffer.setBigUint64(1, integer);
        expect(decode(new Uint8Array(buffer.buffer))).toBe(JSON.parse(integer.toString()));
      }
    };
    for (const boundary of boundaries) {
      check(boundary);
      check(-boundary - 1n);
      check(2n ** 64n - 1n - boundary);
    }
    fc.assert(fc.property(fc.bigInt(-(2n ** 63n), 2n ** 64n - 1n), check));
  });
});

describe("encode", () => {
  // What JSON.stringify returns undefined for, or throws for, encode throws for.
  const agrees = (value: unknown): void => {
    let text: string | undefined;
    try {
      text = JSON.stringify(value) as string | undefined;
    } catch {
      text = undefined;
    }
    if (text === undefined) {
      expect(() => encode(value)).toThrow(TypeError);
    } else {
      expect(decode(encode(value))).toStrictEqual(JSON.parse(text));
    }
  };

  it("means what JSON.stringify means, for any value", () => {
    const leaf = fc.oneof(
      fc.constantFrom(undefined, null, -0, 0, NaN, Infinity, -Infinity, 2 ** 53, -(2 ** 53), 2 ** 64, 1e21, 0.1),
      fc.constantFrom(() => 1, Symbol("s"), 1n, new Number(-0), new String("é"), new Boolean(false), Object(1n) as unknown),
      fc.date({ noInvalidDate: false }),
      fc.maxSafeInteger(),
      fc.double(),
      fc.string({ unit: "binary" }),
    );
    const { tree } = fc.letrec<{ tree: unknown; node: unknown }>((tie) => ({
      tree: fc.oneof({ depthSize: "small" }, leaf, tie("node")),
      node: fc.oneof(
        fc.array(tie("tree")),
        fc.sparseArray(tie("tree"), { maxLength: 20 }),
        fc.dictionary(fc.string({ unit: "binary" }), tie("tree")),
        tie("tree").map((inner) => ({ hidden: 1, toJSON: () => inner })),
      ),
    }));
    fc.assert(fc.property(tree, agrees), { numRuns: 1000 });
    const anything = fc.anything({ withBoxedValues: true, withDate: true, withNullPrototype: true, withSparseArray: true, withMap: true, withSet: true, withTypedArray: true, withBigInt: true });
    fc.assert(fc.property(anything, agrees), { numRuns: 1000 });
  });

  it("calls toJSON once for each value, with its key", () => {
    const calls: string[] = [];
    const value = {
      toJSON(key: string): unknown {
        calls.push(key);
        // What it returns is not asked again.
        return { toJSON: () => "never", n: 1 };
      },
    };
    expect(decode(encode({ a: value, b: [value, value] }))).toEqual({ a: { n: 1 }, b: [{ n: 1 }, { n: 1 }] });
    expect(calls).toEqual(["a", "0", "1"]);
    calls.length = 0;
    encode(value);
    expect(calls).toEqual([""]);
  });

  it("calls the toJSON of a function and of a bigint", () => {
    const withToJSON = Object.assign(() => 1, { toJSON: () => "function" });
    agrees({ a: withToJSON });
    const prototype = BigInt.prototype as unknown as { toJSON?: () => string };
    prototype.toJSON = function (this: bigint) {
      return this.toString();
    };
    try {
      agrees([1n, Object(2n)]);
      expect(decode(encode(3n))).toBe("3");
    } finally {
      delete prototype.toJSON;
    }
  });

  it("throws a TypeError for a cycle, and none for an object that comes twice", () => {
    const array: unknown[] = [];
    array.push({ array });
    expect(() => encode(array)).toThrow(TypeError);
    const shared = { a: 1 };
    agrees([shared, shared, { shared }]);
  });

  it("writes U+FFFD for half of a surrogate pair, which UTF-8 has no form for", () => {
    expect(decode(encode("a\ud83d"))).toBe("a\ufffd");
  });

  it("writes strings and containers with the header their size needs", () => {
    for (const length of [0, 10, 11, 31, 32, 85, 86, 255, 256, 21845, 21846, 65535, 65536]) {
      for (const character of ["a", "é", "漢"]) {
        const text = character.repeat(length);
        const written = encode(text);
        expect(hex(written.subarray(0, 5))).toBe(hex(reference.encode(text).subarray(0, 5)));
        expect(decode(written) === text).toBe(true);
      }
    }
    for (const count of [15, 16, 65535, 65536]) {
      const array = new Array<number>(count).fill(1);
      const map = Object.fromEntries(array.map((one, i) => [`k${i}`, one]));
      expect(hex(encode(array)) === hex(reference.encode(array))).toBe(true);
      expect(hex(encode(map)) === hex(reference.encode(map))).toBe(true);
      expect(decode(encode([array, map]))).toEqual([array, map]);
    }
  });

  it("agrees with @msgpack/msgpack on JSON values, both ways", () => {
    fc.assert(
      fc.property(fc.jsonValue(), (generated) => {
        // The reference refuses the key __proto__, and JSON has no -0 once it is written.
        const text = JSON.stringify(generated).replaceAll("__proto__", "proto");
        const value = JSON.parse(text) as unknown;
        expect(reference.decode(encode(value))).toEqual(value);
        expect(decode(reference.encode(value))).toEqual(value);
        expect(hex(encode(value))).toBe(hex(reference.encode(value)));
      }),
      { numRuns: 500 },
    );
  });
});
