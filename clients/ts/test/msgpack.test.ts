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
    // written as what is left of them: 2^63 as the 9223372036854776000 that JSON.stringify makes of it, and -(2^63) and
    // 2^64 as floats, since what JSON.stringify makes of them is just outside of 64 bits.
    const written = new Map([
      ["1.0", "01"],
      ["1e2", "64"],
      ["1E2", "64"],
      ["-0.0", "00"],
      ["-9223372036854775808", "cbc3e0000000000000"],
      ["9223372036854775807", "cf80000000000000c0"],
      ["9223372036854775808", "cf80000000000000c0"],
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

  it("reads and writes a property before it reads the next one, as JSON.stringify does", () => {
    // Both getters change and return the same object.
    const make = (): unknown => {
      const point = { x: 0 };
      const next = (): unknown => {
        point.x++;
        return point;
      };
      return {
        get start() {
          return next();
        },
        get end() {
          return next();
        },
      };
    };
    expect(decode(encode(make()))).toEqual(JSON.parse(JSON.stringify(make())));
    expect(decode(encode(make()))).toEqual({ start: { x: 1 }, end: { x: 2 } });

    // A getter that changes, adds and removes what comes after it. The names are those there were at the start.
    const changing = (): unknown => {
      const value: Record<string, unknown> = {
        get first() {
          value["second"] = "changed";
          value["added"] = "never seen";
          delete value["third"];
          return 1;
        },
        second: "as it was",
        third: "removed",
      };
      return value;
    };
    expect(decode(encode(changing()))).toEqual(JSON.parse(JSON.stringify(changing())));
    expect(decode(encode(changing()))).toEqual({ first: 1, second: "changed" });
  });

  it("reads and writes an element before it reads the next one, and the length once, as JSON.stringify does", () => {
    const make = (change: (array: unknown[]) => void): unknown => {
      const array: unknown[] = [0, { x: 1 }, "last"];
      Object.defineProperty(array, 0, {
        enumerable: true,
        get: () => {
          change(array);
          return "first";
        },
      });
      return array;
    };
    for (const change of [
      (array: unknown[]) => void ((array[1] as { x: number }).x = 2),
      (array: unknown[]) => void (array[2] = { toJSON: () => "changed" }),
      (array: unknown[]) => void array.push("never seen"),
      (array: unknown[]) => void (array.length = 1),
    ]) {
      expect(decode(encode(make(change)))).toEqual(JSON.parse(JSON.stringify(make(change))));
    }
  });

  it("calls getters and toJSON in the order JSON.stringify does, each once", () => {
    const record = (write: (value: unknown) => unknown): string[] => {
      const calls: string[] = [];
      const node = (name: string, inner: Record<string, unknown> | unknown[] | undefined): object => ({
        toJSON(key: string) {
          calls.push(`toJSON of ${name} under ${key}`);
          return inner;
        },
      });
      const watched = (name: string, values: Record<string, unknown>): Record<string, unknown> => {
        const object = {};
        for (const [key, value] of Object.entries(values)) {
          Object.defineProperty(object, key, {
            enumerable: true,
            get: () => {
              calls.push(`${name}.${key}`);
              return value;
            },
          });
        }
        return object;
      };
      write(
        watched("root", {
          a: node("a", watched("a", { x: node("x", undefined), y: [node("y0", {}), node("y1", watched("y1", { z: 1 }))] })),
          b: undefined,
          c: node("c", [node("c0", undefined), watched("c1", { d: node("d", {}) })]),
        }),
      );
      return calls;
    };
    const expected = record(JSON.stringify);
    expect(expected).toHaveLength(14);
    expect(record(encode)).toEqual(expected);
  });

  it("lets the error of a getter or a toJSON through", () => {
    const fails = (): never => {
      throw new RangeError("not today");
    };
    for (const value of [{ a: 1, get b() { return fails(); } }, { a: { toJSON: fails } }, [{ toJSON: fails }]]) {
      expect(() => JSON.stringify(value)).toThrow(RangeError);
      expect(() => encode(value)).toThrow(RangeError);
    }
  });

  it("counts only the entries it writes, in maps of every header and maps inside them", () => {
    // Entries are left out in between, the last one often too, so the count is known only at the end.
    const make = (written: number, inner: (i: number) => unknown): Record<string, unknown> => {
      const map: Record<string, unknown> = {};
      for (let i = 0; i < written; i++) {
        map[`k${i}`] = inner(i);
        if (i % 2 === 0) map[`left out ${i}`] = i % 4 === 0 ? undefined : { toJSON: () => () => 1 };
      }
      return map;
    };
    const check = (value: Record<string, unknown>, written: number, header: string): void => {
      const encoded = encode(value);
      const expected = JSON.parse(JSON.stringify(value)) as Record<string, unknown>;
      expect(Object.keys(expected)).toHaveLength(written);
      expect(hex(encoded.subarray(0, header.length / 2))).toBe(header);
      // Whole bytes against the reference, which is given only what is left.
      expect(hex(encoded) === hex(reference.encode(expected))).toBe(true);
      expect(reference.decode(encoded)).toEqual(expected);
      expect(decode(encoded)).toEqual(expected);
    };
    check(make(0, () => 1), 0, "80");
    check(make(15, (i) => i), 15, "8f");
    check(make(16, (i) => i), 16, "de0010");
    check(make(65_535, (i) => i), 65_535, "deffff");
    check(make(65_536, (i) => i), 65_536, "df00010000");

    // Each map moves the wider headers of the ones inside it.
    check(make(20, () => make(17, () => make(16, (i) => `text ${i}`))), 20, "de0014");
    check(make(16, (i) => [make(i, () => i)]), 16, "de0010");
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

  it("writes a whole number beyond 2^53 as the integer JSON.stringify spells, as far as 64 bits go", () => {
    const written = (value: number): string => {
      expect(decode(encode(value))).toBe(value);
      return hex(encode(value));
    };
    const digits = (value: bigint): string => BigInt.asUintN(64, value).toString(16).padStart(16, "0");
    expect(written(2 ** 53 - 1)).toBe("cf001fffffffffffff");
    expect(written(2 ** 53)).toBe("cf0020000000000000");
    expect(written(2 ** 53 + 2)).toBe("cf0020000000000002");
    expect(written(-(2 ** 53))).toBe("d3ffe0000000000000");
    expect(written(1_700_000_000_000_000_000)).toBe("cf17979cfe362a0000");
    expect(written(2 ** 63)).toBe(`cf${digits(9223372036854776000n)}`);
    expect(written(2 ** 64 - 2048)).toBe(`cf${digits(18446744073709550000n)}`);
    expect(written(-(2 ** 63) + 1024)).toBe(`d3${digits(-9223372036854775000n)}`);
    // Spelled -9223372036854776000, 18446744073709552000 and so on, which 64 bits do not hold.
    expect(written(-(2 ** 63))).toBe("cbc3e0000000000000");
    expect(written(2 ** 64)).toBe("cb43f0000000000000");
    expect(written(1e21)).toBe("cb444b1ae4d6e2ef50");
    expect(written(-1e21)).toBe("cbc44b1ae4d6e2ef50");
    expect(hex(encode(-0))).toBe("00");
  });

  it("writes an integer for exactly the whole numbers that JSON.stringify spells as a 64-bit integer, with that value", () => {
    const whole = fc.oneof(
      fc.bigInt(-(2n ** 65n), 2n ** 65n).map(Number),
      fc.maxSafeInteger(),
      fc.double({ noNaN: true, noDefaultInfinity: true }).map(Math.trunc),
      fc.tuple(fc.integer({ min: 50, max: 71 }), fc.integer({ min: -4, max: 4 }), fc.constantFrom(1, -1)).map(([power, steps, sign]) => sign * (2 ** power + steps * 2 ** (power - 52))),
    );
    fc.assert(
      fc.property(whole, (value) => {
        const text = JSON.stringify(value);
        const spelled = /^-?\d+$/.test(text) ? BigInt(text) : undefined;
        const bytes = encode(value);
        if (spelled !== undefined && spelled >= -(2n ** 63n) && spelled < 2n ** 64n) {
          expect(bytes[0]).not.toBe(0xcb);
          expect(BigInt(reference.decode(bytes, { useBigInt64: true }) as number | bigint)).toBe(spelled);
        } else {
          expect(bytes[0]).toBe(0xcb);
        }
        expect(decode(bytes)).toBe(JSON.parse(text));
      }),
      { numRuns: 5000 },
    );
  });

  it("writes a nanosecond timestamp as the integer a room reads as a long", () => {
    // GatewayMessagePackTests.cs sends these bytes to a handler that takes a long.
    expect(hex(encode({ cmd: "ts", d: { at: 1_700_000_000_000_000_000 } }))).toBe("82a3636d64a27473a16481a26174cf17979cfe362a0000");
  });

  it("agrees with @msgpack/msgpack on JSON values, both ways", () => {
    fc.assert(
      fc.property(fc.jsonValue(), (generated) => {
        // The reference refuses the key __proto__, and JSON has no -0 once it is written.
        const text = JSON.stringify(generated).replaceAll("__proto__", "proto");
        const value = JSON.parse(text) as unknown;
        expect(reference.decode(encode(value))).toEqual(value);
        expect(decode(reference.encode(value))).toEqual(value);

        // The reference writes a whole number beyond 2^53 as a float, on purpose. This encoder does not.
        const small = JSON.parse(text, (_, inner: unknown) => (Number.isInteger(inner) && !Number.isSafeInteger(inner) ? 0.5 : inner)) as unknown;
        expect(hex(encode(small))).toBe(hex(reference.encode(small)));
      }),
      { numRuns: 500 },
    );
  });
});
