// The MessagePack form of the protocol's messages. See docs/protocol.md.
//
// Both functions stand in for a function of `JSON`, so that a message means the same in either format: `decode` for
// `JSON.parse`, `encode` for `JSON.stringify`.

const TWO_POW_32 = 0x1_0000_0000;
const TWO_POW_63 = 2 ** 63;
const TWO_POW_64 = 2 ** 64;

// Not fatal, like the decoder of the JSON path: a broken string shows U+FFFD. ignoreBOM keeps a U+FEFF at the start of
// a string, which JSON.parse keeps too.
const textDecoder = new TextDecoder("utf-8", { ignoreBOM: true });
const textEncoder = new TextEncoder();

/**
 * Reads one MessagePack value and gives what `JSON.parse` gives for its JSON form: a 64-bit integer as the nearest
 * number, the last of a repeated key, a key `__proto__` as an ordinary property.
 *
 * @throws Error when the bytes are not exactly one value, or hold what JSON has no form for: binary data, an extension
 * type, a map key that is not a string, NaN or an infinity.
 */
export function decode(bytes: Uint8Array): unknown {
  const decoder = new Decoder(bytes);
  const value = decoder.read();
  decoder.end();
  return value;
}

/**
 * Writes a value as MessagePack by the rules of `JSON.stringify`: `toJSON` is called, boxed primitives are unwrapped,
 * `undefined`, functions and symbols are left out of objects and are nil in arrays, and so are NaN and the infinities
 * anywhere. Getters and `toJSON` run in the same order: a value is written before the next one is read. A number that
 * `JSON.stringify` spells as a whole number of up to 64 bits becomes that integer in its smallest form, any other number a
 * float 64.
 *
 * @throws TypeError for a bigint, a cycle, and a value `JSON.stringify` returns `undefined` for.
 */
export function encode(value: unknown): Uint8Array {
  const encoder = new Encoder();
  const resolved = resolve(value, "");
  if (isLeftOut(resolved)) {
    throw new TypeError(`A value of type ${typeof resolved} has no MessagePack form.`);
  }

  encoder.write(resolved);
  return encoder.finish();
}

class Decoder {
  private readonly view: DataView;
  private position = 0;

  constructor(private readonly bytes: Uint8Array) {
    this.view = new DataView(bytes.buffer, bytes.byteOffset, bytes.byteLength);
  }

  end(): void {
    if (this.position !== this.bytes.length) {
      throw new Error("MessagePack: there are bytes after the value.");
    }
  }

  read(): unknown {
    const code = this.view.getUint8(this.take(1));
    if (code <= 0x7f) {
      return code;
    }
    if (code >= 0xe0) {
      return code - 0x100;
    }
    if (code <= 0x8f) {
      return this.readMap(code & 0x0f);
    }
    if (code <= 0x9f) {
      return this.readArray(code & 0x0f);
    }
    if (code <= 0xbf) {
      return this.readText(code & 0x1f);
    }

    switch (code) {
      case 0xc0:
        return null;
      case 0xc2:
        return false;
      case 0xc3:
        return true;
      case 0xca:
        return shortestOfFloat32(finite(this.view.getFloat32(this.take(4))));
      case 0xcb:
        return finite(this.view.getFloat64(this.take(8)));
      case 0xcc:
        return this.readUint8();
      case 0xcd:
        return this.readUint16();
      case 0xce:
        return this.readUint32();
      case 0xcf: {
        const high = this.readUint32();
        return high * TWO_POW_32 + this.readUint32();
      }
      case 0xd0:
        return this.view.getInt8(this.take(1));
      case 0xd1:
        return this.view.getInt16(this.take(2));
      case 0xd2:
        return this.view.getInt32(this.take(4));
      case 0xd3: {
        const high = this.view.getInt32(this.take(4));
        return high * TWO_POW_32 + this.readUint32();
      }
      case 0xd9:
        return this.readText(this.readUint8());
      case 0xda:
        return this.readText(this.readUint16());
      case 0xdb:
        return this.readText(this.readUint32());
      case 0xdc:
        return this.readArray(this.readUint16());
      case 0xdd:
        return this.readArray(this.readUint32());
      case 0xde:
        return this.readMap(this.readUint16());
      case 0xdf:
        return this.readMap(this.readUint32());
      default:
        throw new Error(`MessagePack: a value of format 0x${code.toString(16)} has no JSON form.`);
    }
  }

  private readArray(count: number): unknown[] {
    this.expect(count);
    const array: unknown[] = [];
    for (let i = 0; i < count; i++) {
      array.push(this.read());
    }
    return array;
  }

  private readMap(count: number): Record<string, unknown> {
    this.expect(count * 2);
    const map: Record<string, unknown> = {};
    for (let i = 0; i < count; i++) {
      const key = this.readKey();
      const value = this.read();
      if (key === "__proto__") {
        // An assignment would set the object's prototype to what a peer sent.
        Object.defineProperty(map, key, { value, writable: true, enumerable: true, configurable: true });
      } else {
        map[key] = value;
      }
    }
    return map;
  }

  private readKey(): string {
    const code = this.view.getUint8(this.take(1));
    if (code >= 0xa0 && code <= 0xbf) {
      return this.readText(code & 0x1f);
    }

    switch (code) {
      case 0xd9:
        return this.readText(this.readUint8());
      case 0xda:
        return this.readText(this.readUint16());
      case 0xdb:
        return this.readText(this.readUint32());
      default:
        throw new Error("MessagePack: a map key is not a string.");
    }
  }

  private readText(length: number): string {
    const start = this.take(length);
    return textDecoder.decode(this.bytes.subarray(start, start + length));
  }

  private readUint8(): number {
    return this.view.getUint8(this.take(1));
  }

  private readUint16(): number {
    return this.view.getUint16(this.take(2));
  }

  private readUint32(): number {
    return this.view.getUint32(this.take(4));
  }

  /** Moves past `length` bytes and returns where they start. */
  private take(length: number): number {
    this.expect(length);
    const start = this.position;
    this.position += length;
    return start;
  }

  /** Throws unless `length` more bytes are there. Each value takes at least one, so it checks a count as well. */
  private expect(length: number): void {
    if (length > this.bytes.length - this.position) {
      throw new Error("MessagePack: the value is cut short.");
    }
  }
}

function finite(value: number): number {
  if (!Number.isFinite(value)) {
    throw new Error("MessagePack: NaN and the infinities have no JSON form.");
  }
  return value;
}

/**
 * The number that the JSON form of a float 32 reads as: 0.1, where the float itself is 0.10000000149011612. For the few
 * floats with more than one shortest form the last digit can differ from the one .NET writes; both give the same float.
 * No gateway sends a float 32.
 */
function shortestOfFloat32(value: number): number {
  for (let digits = 1; digits < 9; digits++) {
    const candidate = Number(value.toPrecision(digits));
    if (Math.fround(candidate) === value) {
      // -0 has to stay -0, and === does not tell the two apart.
      return value === 0 ? value : candidate;
    }
  }
  return Number(value.toPrecision(9));
}

/**
 * The first steps of `JSON.stringify` for one value: `toJSON`, called once with the key the value is under, then the
 * unwrapping of a boxed primitive.
 */
function resolve(value: unknown, key: string): unknown {
  let resolved = value;
  if ((typeof value === "object" && value !== null) || typeof value === "function" || typeof value === "bigint") {
    const toJSON: unknown = (value as { toJSON?: unknown }).toJSON;
    if (typeof toJSON === "function") {
      resolved = toJSON.call(value, key) as unknown;
    }
  }

  if (typeof resolved === "object" && resolved !== null) {
    if (resolved instanceof Number) {
      return Number(resolved);
    }
    if (resolved instanceof String) {
      return String(resolved);
    }
    if (resolved instanceof Boolean || resolved instanceof BigInt) {
      return resolved.valueOf();
    }
  }
  return resolved;
}

function isLeftOut(resolved: unknown): boolean {
  return resolved === undefined || typeof resolved === "function" || typeof resolved === "symbol";
}

class Encoder {
  private bytes = new Uint8Array(256);
  private view = new DataView(this.bytes.buffer);
  private length = 0;

  /** The objects and arrays being written, to find a cycle. */
  private readonly open = new Set<object>();

  finish(): Uint8Array {
    return this.bytes.slice(0, this.length);
  }

  /** Writes what `resolve` returned. What an object would leave out is nil here, as it is in an array. */
  write(value: unknown): void {
    switch (typeof value) {
      case "string":
        this.writeText(value);
        return;
      case "number":
        this.writeNumber(value);
        return;
      case "boolean":
        this.writeByte(value ? 0xc3 : 0xc2);
        return;
      case "bigint":
        throw new TypeError("A bigint has no JSON form, and so none in a message.");
      case "object":
        if (value !== null) {
          this.writeObject(value);
          return;
        }
        break;
    }
    this.writeByte(0xc0);
  }

  private writeObject(value: object): void {
    if (this.open.has(value)) {
      throw new TypeError("A value that contains itself cannot be written.");
    }

    this.open.add(value);
    if (Array.isArray(value)) {
      const count = value.length;
      this.writeArrayHeader(count);
      for (let i = 0; i < count; i++) {
        this.write(resolve(value[i], String(i)));
      }
    } else {
      // The number of entries comes first, and what the values turn out to be decides which there are. They cannot all
      // be read before any is written: a getter can change an object that an earlier one returned. So this is room
      // for the header of up to 15 entries, whose number is known at the end.
      const start = this.reserve(1);
      let count = 0;
      for (const key of Object.keys(value)) {
        const resolved = resolve((value as Record<string, unknown>)[key], key);
        if (!isLeftOut(resolved)) {
          this.writeText(key);
          this.write(resolved);
          count++;
        }
      }
      this.closeMap(start, count);
    }
    this.open.delete(value);
  }

  /** Writes the header of a finished map at `start`, and moves its entries up when the header needs more than a byte. */
  private closeMap(start: number, count: number): void {
    if (count <= 15) {
      this.view.setUint8(start, 0x80 | count);
      return;
    }

    const end = this.length;
    const extra = count <= 0xffff ? 2 : 4;
    this.reserve(extra);
    this.bytes.copyWithin(start + 1 + extra, start + 1, end);
    if (extra === 2) {
      this.view.setUint8(start, 0xde);
      this.view.setUint16(start + 1, count);
    } else {
      this.view.setUint8(start, 0xdf);
      this.view.setUint32(start + 1, count);
    }
  }

  private writeArrayHeader(count: number): void {
    if (count <= 15) {
      this.writeByte(0x90 | count);
    } else if (count <= 0xffff) {
      this.writeUint16(0xdc, count);
    } else {
      this.writeUint32(0xdd, count);
    }
  }

  private writeNumber(value: number): void {
    if (!Number.isFinite(value)) {
      this.writeByte(0xc0);
    } else if (!Number.isSafeInteger(value)) {
      const start = this.reserve(9);
      if (Number.isInteger(value) && value > -TWO_POW_63 && value < TWO_POW_64) {
        // JSON.stringify writes digits here, and a room that reads a long takes nothing else: a gateway gives it the
        // 1.7E+18 of a float. The digits count, not the number's exact value, which they can differ from: 2^63 is
        // spelled 9223372036854776000. So -(2^63) itself, whose digits are below what an int 64 holds, stays a float.
        const integer = BigInt(String(value));
        if (value < 0) {
          this.view.setUint8(start, 0xd3);
          this.view.setBigInt64(start + 1, integer);
        } else {
          this.view.setUint8(start, 0xcf);
          this.view.setBigUint64(start + 1, integer);
        }
      } else {
        this.view.setUint8(start, 0xcb);
        this.view.setFloat64(start + 1, value);
      }
    } else if (value >= 0) {
      if (value <= 0x7f) {
        this.writeByte(value);
      } else if (value <= 0xff) {
        this.writeUint8(0xcc, value);
      } else if (value <= 0xffff) {
        this.writeUint16(0xcd, value);
      } else if (value < TWO_POW_32) {
        this.writeUint32(0xce, value);
      } else {
        this.writeUint64(0xcf, value);
      }
    } else if (value >= -0x20) {
      this.writeByte(value);
    } else if (value >= -0x80) {
      this.writeUint8(0xd0, value);
    } else if (value >= -0x8000) {
      this.writeUint16(0xd1, value);
    } else if (value >= -0x8000_0000) {
      this.writeUint32(0xd2, value);
    } else {
      this.writeUint64(0xd3, value);
    }
  }

  private writeText(text: string): void {
    // A UTF-16 unit takes at most 3 bytes of UTF-8. Most text is ASCII, so the header is first put down for one byte a
    // unit, and the text moves only when it turns out to need a wider one.
    const start = this.reserve(5 + 3 * text.length);
    const guess = textHeaderLength(text.length);
    const { written } = textEncoder.encodeInto(text, this.bytes.subarray(start + guess));
    const header = textHeaderLength(written);
    if (header !== guess) {
      this.bytes.copyWithin(start + header, start + guess, start + guess + written);
    }

    this.length = start;
    if (header === 1) {
      this.writeByte(0xa0 | written);
    } else if (header === 2) {
      this.writeUint8(0xd9, written);
    } else if (header === 3) {
      this.writeUint16(0xda, written);
    } else {
      this.writeUint32(0xdb, written);
    }
    this.length = start + header + written;
  }

  // The setters of a DataView keep the low bits of what they are given, so these write negative numbers too.

  private writeByte(value: number): void {
    const start = this.reserve(1);
    this.view.setUint8(start, value);
  }

  private writeUint8(code: number, value: number): void {
    const start = this.reserve(2);
    this.view.setUint8(start, code);
    this.view.setUint8(start + 1, value);
  }

  private writeUint16(code: number, value: number): void {
    const start = this.reserve(3);
    this.view.setUint8(start, code);
    this.view.setUint16(start + 1, value);
  }

  private writeUint32(code: number, value: number): void {
    const start = this.reserve(5);
    this.view.setUint8(start, code);
    this.view.setUint32(start + 1, value);
  }

  private writeUint64(code: number, value: number): void {
    const start = this.reserve(9);
    this.view.setUint8(start, code);
    this.view.setUint32(start + 1, Math.floor(value / TWO_POW_32));
    this.view.setUint32(start + 5, value);
  }

  /** Makes room for `size` more bytes, counts them as written, and returns where they start. */
  private reserve(size: number): number {
    const start = this.length;
    const needed = start + size;
    if (needed > this.bytes.length) {
      const larger = new Uint8Array(Math.max(needed, this.bytes.length * 2));
      larger.set(this.bytes.subarray(0, start));
      this.bytes = larger;
      this.view = new DataView(larger.buffer);
    }
    this.length = needed;
    return start;
  }
}

function textHeaderLength(byteCount: number): number {
  return byteCount <= 31 ? 1 : byteCount <= 0xff ? 2 : byteCount <= 0xffff ? 3 : 5;
}
