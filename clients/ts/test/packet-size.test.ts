import { createHash } from "node:crypto";
import { createServer } from "node:http";
import type { Server } from "node:http";
import type { AddressInfo } from "node:net";
import type { Duplex } from "node:stream";
import { afterEach, beforeEach, describe, expect, it } from "vitest";
import { connect, ConnectError } from "../src/index.js";
import type { ConnectionState, ConnectOptions, GrainWireClient } from "../src/index.js";
import { largestPacket, PacketSizes } from "../src/packet-size.js";

/** An MQTT packet's type and length, and as many zero bytes as the length says. */
function packet(size: number): Uint8Array {
  const bytes = [0x30];
  let lengthBytes = 1;
  while (size - 1 - lengthBytes >= 128 ** lengthBytes) lengthBytes++;
  for (let left = size - 1 - lengthBytes, i = 0; i < lengthBytes; i++, left = Math.floor(left / 128)) {
    bytes.push((left % 128) | (i < lengthBytes - 1 ? 0x80 : 0));
  }

  const whole = new Uint8Array(size);
  whole.set(bytes);
  return whole;
}

describe("PacketSizes", () => {
  it("lets packets up to the largest size through, however they are cut", () => {
    const stream = new Uint8Array(Buffer.concat([packet(2), packet(300), packet(2), packet(4_096), packet(129), packet(4_096)]));
    for (const cut of [1, 2, 3, 7, 4_096, stream.length]) {
      const sizes = new PacketSizes(4_096);
      for (let at = 0; at < stream.length; at += cut) expect(sizes.tooLarge(stream.subarray(at, at + cut))).toBeUndefined();
    }
  });

  it("finds a larger one before anything of it but its length is there", () => {
    const sizes = new PacketSizes(4_096);
    expect(sizes.tooLarge(packet(4_096))).toBeUndefined();
    const larger = packet(4_097);
    expect(sizes.tooLarge(larger.subarray(0, 1))).toBeUndefined();
    expect(sizes.tooLarge(larger.subarray(1, 2))).toBeUndefined();
    expect(sizes.tooLarge(larger.subarray(2, 3))).toBe(4_097);
  });

  it("knows the largest packet there is", () => {
    expect(new PacketSizes(largestPacket).tooLarge(new Uint8Array([0x30, 0xff, 0xff, 0xff, 0x7f]))).toBeUndefined();
    expect(new PacketSizes(largestPacket - 1).tooLarge(new Uint8Array([0x30, 0xff, 0xff, 0xff, 0x7f]))).toBe(largestPacket);
  });
});

/** One connection to the server below: what the client sent, as MQTT packets, and a way to send it bytes. */
class Connection {
  readonly packets: Buffer[] = [];
  closed = false;
  private frames = Buffer.alloc(0);
  private stream = Buffer.alloc(0);

  constructor(private readonly socket: Duplex) {
    socket.on("data", (bytes: Buffer) => this.read(bytes));
    socket.on("end", () => (this.closed = true));
    socket.on("error", () => (this.closed = true));
  }

  /** Sends bytes as one WebSocket message. */
  send(bytes: Uint8Array): void {
    const header = Buffer.alloc(10);
    header[0] = 0x82;
    header[1] = 127;
    header.writeBigUInt64BE(BigInt(bytes.length), 2);
    this.socket.write(Buffer.concat([header, bytes]));
  }

  end(): void {
    this.socket.destroy();
  }

  /** Takes the client's frames apart, which are masked, and then the MQTT packets in them, which are all short. */
  private read(bytes: Buffer): void {
    this.frames = Buffer.concat([this.frames, bytes]);
    for (;;) {
      if (this.frames.length < 6) break;
      const short = this.frames[1]! & 0x7f;
      const start = short === 126 ? 8 : 6;
      if (this.frames.length < start) break;
      const length = short === 126 ? this.frames.readUInt16BE(2) : short;
      if (this.frames.length < start + length) break;
      const mask = this.frames.subarray(start - 4, start);
      const data = this.frames.subarray(start, start + length).map((byte, i) => byte ^ mask[i % 4]!);
      if ((this.frames[0]! & 0x0f) === 2) this.stream = Buffer.concat([this.stream, data]);
      this.frames = this.frames.subarray(start + length);
    }

    while (this.stream.length >= 2 && this.stream.length >= 2 + this.stream[1]!) {
      const size = 2 + this.stream[1]!;
      this.packets.push(this.stream.subarray(0, size));
      this.stream = this.stream.subarray(size);
    }
  }
}

async function until(condition: () => boolean, what: string): Promise<void> {
  const deadline = Date.now() + 10_000;
  while (!condition()) {
    if (Date.now() > deadline) throw new Error(`Timed out waiting for: ${what}`);
    await new Promise((resolve) => setTimeout(resolve, 5));
  }
}

describe("the largest message a client accepts", () => {
  let server: Server;
  let client: GrainWireClient | undefined;
  const connections: Connection[] = [];

  beforeEach(async () => {
    connections.length = 0;
    server = createServer();
    server.on("upgrade", (request, socket) => {
      const accept = createHash("sha1").update(`${request.headers["sec-websocket-key"]}258EAFA5-E914-47DA-95CA-C5AB0DC85B11`).digest("base64");
      socket.write(`HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Accept: ${accept}\r\nSec-WebSocket-Protocol: mqtt\r\n\r\n`);
      connections.push(new Connection(socket));
    });
    await new Promise<void>((resolve) => server.listen(0, "127.0.0.1", resolve));
  });

  afterEach(async () => {
    await client?.close();
    client = undefined;
    for (const connection of connections) connection.end();
    await new Promise((resolve) => server.close(resolve));
  });

  function connecting(options: Partial<ConnectOptions> = {}): Promise<GrainWireClient> {
    return connect({ url: `ws://127.0.0.1:${(server.address() as AddressInfo).port}/mqtt`, clientId: "c1", reconnectDelayMs: 10, ...options });
  }

  /** The connection with this number, once it has sent its CONNECT. */
  async function arrived(number: number): Promise<Connection> {
    await until(() => (connections[number - 1]?.packets.length ?? 0) > 0, `connection ${number}`);
    return connections[number - 1]!;
  }

  /** Accepts a connection and its subscription to the inbox. */
  async function accept(connection: Connection): Promise<void> {
    connection.send(new Uint8Array([0x20, 3, 0, 0, 0]));
    await until(() => connection.packets.length > 1, "the subscription");
    const subscribe = connection.packets[1]!;
    connection.send(new Uint8Array([0x90, 4, subscribe[2]!, subscribe[3]!, 0, 0]));
  }

  it("C42: is announced, and a larger one ends the connection as soon as its length is there", async () => {
    const opening = connecting({ maxIncomingMessageBytes: 4_096 });
    const first = await arrived(1);
    // The Maximum Packet Size property of the CONNECT.
    expect(first.packets[0]!.includes(Buffer.from([0x27, 0, 0, 0x10, 0]))).toBe(true);
    await accept(first);
    client = await opening;
    const states: ConnectionState[] = [];
    client.onStateChange((state) => states.push(state));

    // One of exactly that size, which the client acknowledges.
    const exact = packet(4_096);
    exact[0] = 0x32; // QoS 1
    exact.set([0, 1, 0x61, 0, 9, 0], 3); // the topic "a", packet id 9 and no properties
    first.send(exact);
    await until(() => first.packets.some((sent) => sent[0] === 0x40 && sent[3] === 9), "the acknowledgement");

    // Of a larger one only the start arrives.
    first.send(packet(4_097).subarray(0, 100));
    await accept(await arrived(2));
    await until(() => states.length === 2, "the new connection");
    expect(states).toEqual(["reconnecting", "connected"]);
    await until(() => first.closed, "the end of the first connection");
  });

  it("C42: is 1 MiB unless the app chooses otherwise, and a server that goes over it at once cannot be connected to", async () => {
    const opening = connecting();
    const refused = expect(opening).rejects.toThrow(new ConnectError("The server sent a message of 1048577 bytes, and maxIncomingMessageBytes is 1048576.", undefined));
    const first = await arrived(1);
    expect(first.packets[0]!.includes(Buffer.from([0x27, 0, 0x10, 0, 0]))).toBe(true);
    first.send(packet(1_048_577).subarray(0, 4));
    await refused;
  });

  it("is checked when the client is created", async () => {
    for (const bytes of [4_095, 268_435_461, 5_000.5, Number.NaN]) {
      await expect(connecting({ maxIncomingMessageBytes: bytes })).rejects.toThrow(new RangeError("maxIncomingMessageBytes must be a whole number from 4096 to 268435460."));
    }

    expect(connections).toEqual([]);
  });
});
