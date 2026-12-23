// A phone: one connection to the server, with a switch that takes it into a tunnel.

import type { ConnectionState, EventMeta } from "@grainwire/client";
import { connect, GrainWireClient } from "@grainwire/client";

export interface Notice {
  name: string;
  data: unknown;
  meta: EventMeta;
}

export class Phone {
  client!: GrainWireClient;
  private readonly sockets = new Set<WebSocket>();
  private readonly listeners = new Set<(notice: Notice) => void>();
  private readonly heard: Notice[] = [];
  /** True while the phone is in a tunnel: it has no network, and the server is not told. */
  inTunnel = false;

  private constructor(readonly name: string) {}

  static async open(name: string): Promise<Phone> {
    const phone = new Phone(name);
    phone.client = await connect({
      url: `${location.protocol === "https:" ? "wss" : "ws"}://${location.host}/mqtt`,
      // The development sign-in takes the user name as the player. A real app sends a token.
      username: name,
      // Out of the tunnel, the phone should be back at once.
      maxReconnectDelayMs: 1500,
      mqtt: {
        createWebsocket: (url: string, protocols: string[]) => phone.dial(url, protocols),
      },
      onUserChannel: (user) => user.onAny((name, data, meta) => phone.hear({ name, data, meta })),
    });
    return phone;
  }

  /** Cuts the connection as a tunnel does: without a word to the server. */
  enterTunnel(): void {
    this.inTunnel = true;
    for (const socket of this.sockets) socket.close();
  }

  leaveTunnel(): void {
    this.inTunnel = false;
  }

  onState(listener: (state: ConnectionState) => void): () => void {
    return this.client.onStateChange(listener);
  }

  /** Listens to the notices for this person, those from before included. */
  onNotice(listener: (notice: Notice) => void): () => void {
    this.listeners.add(listener);
    for (const notice of [...this.heard]) listener(notice);
    return () => this.listeners.delete(listener);
  }

  close(): void {
    void this.client.close();
  }

  private hear(notice: Notice): void {
    this.heard.push(notice);
    if (this.heard.length > 100) this.heard.shift();
    for (const listener of this.listeners) listener(notice);
  }

  private dial(url: string, protocols: string[]): WebSocket {
    const socket = new WebSocket(url, protocols);
    this.sockets.add(socket);
    socket.addEventListener("close", () => this.sockets.delete(socket));
    // Without a network a phone reaches nothing, so the connection ends before it begins.
    if (this.inTunnel) socket.close();
    return socket;
  }
}

/** An id for this browser that starts with a name. The same one after a reload, so an order is still yours. */
export function identity(name: string): string {
  const key = `gracht.${name}`;
  let id = localStorage.getItem(key);
  if (!id) {
    id = `${name}-${[...crypto.getRandomValues(new Uint8Array(4))].map((byte) => (byte % 36).toString(36)).join("")}`;
    localStorage.setItem(key, id);
  }
  return id;
}
